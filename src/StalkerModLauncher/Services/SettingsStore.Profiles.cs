using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public sealed partial class SettingsStore
{
    private const string DeletedProfileIdsKey = "DeletedProfileIds";
    private const string UnavailableProfileIdsKey = "UnavailableProfileIds";

    private async Task<SettingsFileLoadResult<AppSettings>> TryLoadSettingsFileAsync(
        string path,
        bool retryTransientLocks = false)
    {
        var file = await TryLoadFileAsync<JsonObject>(path, retryTransientLocks);
        if (file.Settings is null) return new(path, null, file.Error, file.Kind);
        try
        {
            if (file.Settings.Count == 0)
                return new(path, null, Strings.Settings_FileInvalid, SettingsFileLoadKind.Corrupted);
            var settings = file.Settings.Deserialize<AppSettings>(JsonOptions)!;
            if (settings.SchemaVersion > AppSettings.CurrentSchemaVersion)
                return new(path, null, LocalizedText.Format(Strings.Settings_SchemaUnsupportedFormat,
                    path, settings.SchemaVersion, AppSettings.CurrentSchemaVersion), SettingsFileLoadKind.Unsupported);
            if (settings.ProfileIds is { } ids)
            {
                if (ids.Any(string.IsNullOrWhiteSpace) ||
                    ids.Select(_paths.GetProfileFile).Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count)
                    return new(path, null, Strings.Settings_ProfileIndexInvalid, SettingsFileLoadKind.Corrupted);
            }
            else if (settings.SchemaVersion >= 10 && file.Settings.ContainsKey(nameof(AppSettings.SchemaVersion)) &&
                     file.Settings[nameof(AppSettings.Profiles)] is not JsonArray)
            {
                return new(path, null, Strings.Settings_ProfileIndexInvalid, SettingsFileLoadKind.Corrupted);
            }
            var paths = GetImportPaths(path);
            if (settings.ProfileIds is null)
            {
                foreach (var profile in settings.Profiles ?? [])
                {
                    if (profile is not null) ValidateStoredProfile(profile, paths);
                }
            }
            if (paths.IsPortable) TransformPaths(settings, value => { paths.FromStoredPath(value); return value; });
            return new(path, settings, null, SettingsFileLoadKind.Loaded);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or IOException or InvalidDataException or NotSupportedException)
        {
            return new(path, null, LocalizedText.Format(Strings.Settings_InvalidJsonFormat, ex.Message), SettingsFileLoadKind.Corrupted);
        }
    }

    private async Task<SettingsLoadResult> LoadProfilesAsync(AppSettings settings, AppPaths paths, bool restore = true)
    {
        var recovered = new List<RecoveredSettingsFile>();
        var usedBackup = false;
        if (settings.ProfileIds is { } ids)
        {
            if (ids.Any(string.IsNullOrWhiteSpace) ||
                ids.Select(paths.GetProfileFile).Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count)
                throw new SettingsPersistenceException(Strings.Settings_ProfileIndexInvalid);

            settings.Profiles = [];
            foreach (var id in ids)
            {
                var path = paths.GetProfileFile(id);
                var primary = await TryLoadProfileAsync(path, id, paths);
                var profile = primary.Settings;
                if (profile is null)
                {
                    var backup = await TryLoadProfileAsync(GetProfileBackupFile(path), id, paths);
                    ThrowIfUnavailable(primary, backup);
                    profile = backup.Settings;
                    if (profile is null)
                    {
                        var error = LocalizedText.Format(Strings.Settings_ProfileUnavailableFormat,
                            path, primary.Error ?? backup.Error ?? Strings.Settings_ProfileFilesMissing);
                        if (!restore) throw new SettingsPersistenceException(error);
                        var legacy = await TryLoadSettingsFileAsync(Path.Combine(paths.ConfigDirectory, "settings.legacy.json"));
                        var name = legacy.Settings?.Profiles?.FirstOrDefault(item => item is not null &&
                            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))?.Name;
                        profile = new ModProfile
                        {
                            Id = id,
                            Name = LocalizedText.Format(Strings.Profile_UnavailableNameFormat, string.IsNullOrWhiteSpace(name) ? id : name),
                            SettingsLoadError = error,
                            HasLaunchError = true,
                            LaunchErrorSummary = error
                        };
                    }
                    else
                    {
                        if (restore)
                        {
                            recovered.AddRange(PreserveInvalidFiles([primary, backup]));
                            await WriteAtomicAsync(path, JsonSerializer.SerializeToUtf8Bytes(profile, JsonOptions));
                        }
                        usedBackup = true;
                    }
                }
                settings.Profiles.Add(profile);
            }
        }

        settings.ProfileIds = null;
        AppSettingsNormalizer.Normalize(settings);
        if (paths.IsPortable) TransformPaths(settings, paths.FromStoredPath);
        return new SettingsLoadResult(settings,
            usedBackup ? new SettingsRecoveryInfo(SettingsRecoveryMode.Backup, recovered) : null);
    }

    private static async Task<SettingsFileLoadResult<ModProfile>> TryLoadProfileAsync(string path, string id, AppPaths paths)
    {
        var result = await TryLoadFileAsync<ModProfile>(path);
        if (result.Settings is not null && !string.Equals(result.Settings.Id, id, StringComparison.OrdinalIgnoreCase))
            return result with { Settings = null, Error = Strings.Settings_ProfileIndexInvalid, Kind = SettingsFileLoadKind.Corrupted };
        if (result.Settings is not null)
        {
            try { ValidateStoredProfile(result.Settings, paths); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException)
            {
                return result with { Settings = null, Error = ex.Message, Kind = SettingsFileLoadKind.Corrupted };
            }
        }
        return result;
    }

    private static void ValidateStoredProfile(ModProfile profile, AppPaths paths)
    {
        if (!double.IsFinite(profile.TotalPlaytimeSeconds) || profile.TotalPlaytimeSeconds < 0)
            throw new InvalidDataException(Strings.Settings_ProfilePlaytimeInvalid);
        try { _ = TimeSpan.FromSeconds(profile.TotalPlaytimeSeconds); }
        catch (OverflowException ex) { throw new InvalidDataException(Strings.Settings_ProfilePlaytimeInvalid, ex); }
        if (paths.IsPortable) TransformProfilePaths(profile, value => { paths.FromStoredPath(value); return value; });
    }

    private AppPaths GetImportPaths(string sourcePath)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(sourcePath))!);
        if (FileSystemSafety.IsSameDirectory(directory.FullName, _paths.ConfigDirectory)) return _paths;
        return (directory.Name.Equals("CordonModLauncher", StringComparison.OrdinalIgnoreCase) ||
                directory.Name.Equals("StalkerModLauncher", StringComparison.OrdinalIgnoreCase)) &&
               directory.Parent?.Name.Equals("Data", StringComparison.OrdinalIgnoreCase) == true
            ? new AppPaths(directory.FullName, Path.Combine(directory.FullName, "Workspaces"), directory.Parent.Parent!.FullName)
            : new AppPaths(directory.FullName, _paths.WorkspaceRoot);
    }

    private void PreserveLegacySettings(string path)
    {
        var backup = Path.Combine(_paths.ConfigDirectory, "settings.legacy.json");
        if (!File.Exists(backup)) File.Copy(path, backup);
    }

    private async Task<SettingsLoadResult> RecoverUnindexedProfilesAsync(AppPaths? sourcePaths = null, bool restore = true)
    {
        var paths = sourcePaths ?? _paths;
        var settings = new AppSettings();
        var damaged = new List<RecoveredSettingsFile>();
        if (!Directory.Exists(paths.ProfilesDirectory)) return new(settings, null);

        bool MatchesPath(ModProfile? profile, string path) => profile is not null &&
            !string.IsNullOrWhiteSpace(profile.Id) &&
            FileSystemSafety.IsSameDirectory(path, paths.GetProfileFile(profile.Id));

        var ids = new List<string>();
        var files = Directory.EnumerateFiles(paths.ProfilesDirectory, "profile-*.json")
            .Select(path => path.EndsWith(".backup.json", StringComparison.OrdinalIgnoreCase)
                ? path[..^".backup.json".Length] + ".json" : path)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        foreach (var path in files)
        {
            var primary = await TryLoadFileAsync<ModProfile>(path);
            var backup = new SettingsFileLoadResult<ModProfile>(GetProfileBackupFile(path), null, null);
            if (!MatchesPath(primary.Settings, path)) backup = await TryLoadFileAsync<ModProfile>(backup.Path);
            ThrowIfUnavailable(primary, backup);
            var profile = MatchesPath(primary.Settings, path) ? primary.Settings : backup.Settings;
            if (!MatchesPath(profile, path))
            {
                if (!restore) throw new SettingsPersistenceException(primary.Error ?? backup.Error ?? Strings.Settings_ProfileIndexInvalid);
                if (primary.Settings is not null)
                    primary = primary with { Kind = SettingsFileLoadKind.Corrupted, Error = Strings.Settings_ProfileIndexInvalid };
                if (backup.Settings is not null)
                    backup = backup with { Kind = SettingsFileLoadKind.Corrupted, Error = Strings.Settings_ProfileIndexInvalid };
                damaged.AddRange(PreserveInvalidFiles([primary, backup], removeOriginals: false));
                continue;
            }
            ids.Add(profile!.Id);
        }
        settings.ProfileIds = ids;
        var loaded = await LoadProfilesAsync(settings, paths, restore);
        damaged.AddRange(loaded.Recovery?.Files ?? []);
        return new(loaded.Settings, damaged.Count > 0 ? new SettingsRecoveryInfo(SettingsRecoveryMode.Defaults, damaged) : null);
    }

    private static readonly int[] TransientRetryDelaysMs = [25, 50, 100, 150, 200];

    private async Task SaveSnapshotCoreAsync(SettingsSaveSnapshot snapshot)
    {
        try
        {
            Directory.CreateDirectory(_paths.ConfigDirectory);
            await RecoverPendingSaveAsync(retryTransientLocks: true);
            var previous = await TryLoadSettingsFileAsync(_paths.SettingsFile, retryTransientLocks: true);
            if (previous.Kind == SettingsFileLoadKind.Missing)
                previous = await TryLoadSettingsFileAsync(_paths.SettingsBackupFile, retryTransientLocks: true);
            ThrowIfUnavailable(previous);
            if (previous.Kind == SettingsFileLoadKind.Corrupted)
                throw new SettingsPersistenceException(Strings.Settings_FileInvalid);

            var activeFiles = snapshot.Settings.Profiles
                .Select(profile => _paths.GetProfileFile(profile.Id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var previousIds = previous.Settings?.ProfileIds ?? previous.Settings?.Profiles?
                .Where(profile => profile is not null && !string.IsNullOrWhiteSpace(profile.Id))
                .Select(profile => profile.Id)
                .ToList() ?? [];
            var removedIds = previousIds.Where(id => !activeFiles.Contains(_paths.GetProfileFile(id))).ToArray();
            ValidateSnapshot(snapshot.Settings, snapshot.UnavailableProfileIds, removedIds);

            var pendingBytes = SerializePendingSnapshot(snapshot, removedIds);
            // Persist the journal before replacing any profile or the index.
            await WriteAtomicAsync(_paths.SettingsPendingFile, pendingBytes);
            await ApplySnapshotCoreAsync(snapshot, removedIds);
            await DeleteFileWithRetryAsync(_paths.SettingsPendingFile);
        }
        catch (SettingsPersistenceException ex)
        {
            if (!ex.IsTransientLock)
            {
                _writeBlockReason = ex.Message;
            }

            throw;
        }
        catch (InvalidDataException ex)
        {
            _writeBlockReason = ex.Message;
            throw new SettingsPersistenceException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!IsTransientFileAccessException(ex))
            {
                _writeBlockReason = ex.Message;
                throw new SettingsPersistenceException(ex.Message, ex);
            }

            throw new SettingsPersistenceException(ex.Message, ex, isTransientLock: true);
        }
    }

    private async Task RecoverPendingSaveAsync(bool retryTransientLocks = false)
    {
        var pending = await TryLoadFileAsync<JsonObject>(_paths.SettingsPendingFile, retryTransientLocks);
        if (pending.Kind == SettingsFileLoadKind.Missing) return;
        ThrowIfUnavailable(pending);
        var (settings, deletedIds, unavailableIds) = ValidatePendingSave(pending.Settings);

        await ApplySnapshotCoreAsync(new SettingsSaveSnapshot(settings, unavailableIds), deletedIds, replay: true);
        await DeleteFileWithRetryAsync(_paths.SettingsPendingFile);
    }

    internal string? ReadPendingUiLanguage()
    {
        if (!File.Exists(_paths.SettingsPendingFile)) return null;
        var pending = JsonNode.Parse(File.ReadAllBytes(_paths.SettingsPendingFile)) as JsonObject;
        return UiLanguage.Normalize(ValidatePendingSave(pending).Settings.UiLanguage);
    }

    private (AppSettings Settings, string[] DeletedIds, string[] UnavailableIds) ValidatePendingSave(JsonObject? pending)
    {
        try
        {
            if (pending is null || pending[nameof(AppSettings.Profiles)] is not JsonArray profiles ||
                profiles.Any(profile => profile is not JsonObject item || item[nameof(ModProfile.Id)] is not JsonValue id ||
                    !id.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text)) ||
                pending[nameof(AppSettings.SchemaVersion)] is not JsonValue version ||
                !version.TryGetValue<int>(out var schemaVersion) || schemaVersion != AppSettings.CurrentSchemaVersion)
                throw new SettingsPersistenceException(Strings.Settings_PendingSaveInvalid);
            var settings = pending.Deserialize<AppSettings>(JsonOptions)!;
            if (settings.ProfileIds is not null) throw new SettingsPersistenceException(Strings.Settings_PendingSaveInvalid);
            var deletedIds = ReadProfileIds(pending, DeletedProfileIdsKey);
            var unavailableIds = ReadProfileIds(pending, UnavailableProfileIdsKey);
            ValidateSnapshot(settings, unavailableIds, deletedIds);
            return (settings, deletedIds, unavailableIds);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new SettingsPersistenceException(Strings.Settings_PendingSaveInvalid, ex);
        }
    }

    private async Task ApplySnapshotCoreAsync(
        SettingsSaveSnapshot snapshot,
        string[] deletedIds,
        bool preserveSettingsBackup = false,
        bool replay = false)
    {
        var settings = snapshot.Settings;
        var unavailableFiles = snapshot.UnavailableProfileIds
            .Select(_paths.GetProfileFile).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var profileFiles = settings.Profiles.Select(profile => _paths.GetProfileFile(profile.Id)).ToArray();
        Directory.CreateDirectory(_paths.ProfilesDirectory);
        for (var index = 0; index < settings.Profiles.Count; index++)
        {
            var path = profileFiles[index];
            if (unavailableFiles.Contains(path)) continue;
            await WriteAtomicAsync(path, JsonSerializer.SerializeToUtf8Bytes(settings.Profiles[index], JsonOptions),
                GetProfileBackupFile(path), skipUnchanged: true);
        }

        var indexSnapshot = SerializeIndex(settings, settings.Profiles.Select(profile => profile.Id));
        await WriteAtomicAsync(_paths.SettingsFile, indexSnapshot,
            preserveSettingsBackup ? null : _paths.SettingsBackupFile,
            skipUnchanged: replay);
        if (deletedIds.Length > 0)
        {
            // Both indexes must stop referencing deleted profiles before their files disappear.
            var backup = await TryLoadSettingsFileAsync(_paths.SettingsBackupFile, retryTransientLocks: true);
            ThrowIfUnavailable(backup);
            if (backup.Settings is not null)
            {
                backup.Settings.Profiles = [];
                AppSettingsNormalizer.Normalize(backup.Settings);
                await WriteAtomicAsync(_paths.SettingsBackupFile,
                    SerializeIndex(backup.Settings, settings.Profiles.Select(profile => profile.Id)), skipUnchanged: true);
            }
            foreach (var id in deletedIds)
            {
                var path = _paths.GetProfileFile(id);
                FileSystemSafety.EnsureDirectoryInside(path, _paths.ProfilesDirectory);
                await DeleteFileWithRetryAsync(path);
                await DeleteFileWithRetryAsync(GetProfileBackupFile(path));
            }
        }
    }

    private void ValidateSnapshot(AppSettings settings, IReadOnlyList<string> unavailableIds, IReadOnlyList<string> deletedIds)
    {
        var activeFiles = settings.Profiles.Select(profile => _paths.GetProfileFile(profile.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unavailableFiles = unavailableIds
            .Select(_paths.GetProfileFile).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (activeFiles.Count != settings.Profiles.Count || !unavailableFiles.IsSubsetOf(activeFiles) ||
            deletedIds.Any(id => activeFiles.Contains(_paths.GetProfileFile(id))))
            throw new SettingsPersistenceException(Strings.Settings_ProfileIndexInvalid);
        foreach (var profile in settings.Profiles)
        {
            if (!unavailableFiles.Contains(_paths.GetProfileFile(profile.Id))) ValidateStoredProfile(profile, _paths);
        }
    }

    private static byte[] SerializePendingSnapshot(SettingsSaveSnapshot snapshot, string[] deletedIds)
    {
        var document = JsonSerializer.SerializeToNode(snapshot.Settings, JsonOptions)!.AsObject();
        document[DeletedProfileIdsKey] = JsonSerializer.SerializeToNode(deletedIds);
        if (snapshot.UnavailableProfileIds.Length > 0)
        {
            document[UnavailableProfileIdsKey] = JsonSerializer.SerializeToNode(snapshot.UnavailableProfileIds);
        }

        return JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
    }

    private static string[] ReadProfileIds(JsonObject document, string key)
    {
        if (!document.TryGetPropertyValue(key, out var node)) return [];
        if (node is not JsonArray ids || ids.Any(id => id is not JsonValue value ||
                !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text)))
            throw new SettingsPersistenceException(Strings.Settings_PendingSaveInvalid);
        return ids.Select(id => id!.GetValue<string>()).ToArray();
    }

    private static byte[] SerializeIndex(AppSettings settings, IEnumerable<string> ids)
    {
        var shallow = CloneAppSettings(settings, includeProfiles: false);
        shallow.ProfileIds = ids.ToList();
        var document = JsonSerializer.SerializeToNode(shallow, JsonOptions)!.AsObject();
        document.Remove(nameof(AppSettings.Profiles));
        return JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
    }

    private static string GetProfileBackupFile(string path) => Path.ChangeExtension(path, ".backup.json");

    private static async Task WriteAtomicAsync(string path, byte[] snapshot, string? backup = null, bool skipUnchanged = false)
    {
        if (skipUnchanged && File.Exists(path))
        {
            var existing = await ExecuteWithTransientRetryAsync(() => File.ReadAllBytesAsync(path));
            if (snapshot.AsSpan().SequenceEqual(existing)) return;
        }

        var tempPath = path + ".tmp";
        try
        {
            await ExecuteWithTransientRetryAsync(async () =>
            {
                await using (var stream = new FileStream(
                                 tempPath,
                                 FileMode.Create,
                                 FileAccess.Write,
                                 FileShare.None,
                                 bufferSize: 4096,
                                 useAsync: true))
                {
                    await stream.WriteAsync(snapshot);
                    await stream.FlushAsync();
                    stream.Flush(flushToDisk: true);
                }

                if (backup is not null && File.Exists(path)) File.Replace(tempPath, path, backup);
                else File.Move(tempPath, path, overwrite: true);
            });
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Preserve the original write failure instead of masking it during temp cleanup.
            }
        }
    }

    private static Task DeleteFileWithRetryAsync(string path) =>
        ExecuteWithTransientRetryAsync(() =>
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return Task.CompletedTask;
        });

    private static bool IsTransientFileAccessException(Exception ex) =>
        ex is UnauthorizedAccessException ||
        ex is IOException &&
        ex is not DirectoryNotFoundException &&
        ex is not DriveNotFoundException &&
        ex is not PathTooLongException &&
        ex is not EndOfStreamException &&
        ex is not FileNotFoundException;

    private static async Task<T> ExecuteWithTransientRetryAsync<T>(Func<Task<T>> operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (Exception ex) when (attempt < TransientRetryDelaysMs.Length && IsTransientFileAccessException(ex))
            {
                await Task.Delay(TransientRetryDelaysMs[attempt]);
            }
        }
    }

    private static async Task ExecuteWithTransientRetryAsync(Func<Task> operation) =>
        await ExecuteWithTransientRetryAsync(async () =>
        {
            await operation();
            return true;
        });
}
