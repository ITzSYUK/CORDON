using System.Globalization;
using System.Text.Json;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public sealed partial class SettingsStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly AppPaths _paths;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private string? _writeBlockReason;
    private bool _disposed;

    public SettingsStore(AppPaths paths, TimeProvider? timeProvider = null)
    {
        _paths = paths;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool HasSettingsFile => AppPaths.HasSettingsFiles(_paths.ConfigDirectory);

    public event EventHandler<SettingsRecoveryInfo>? RecoveryCompleted;

    internal async Task<bool> TryImportRoamingSettingsAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _ioLock.WaitAsync();
        try { return await TryImportRoamingSettingsCoreAsync(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _writeBlockReason = ex.Message;
            throw new SettingsPersistenceException(ex.Message, ex);
        }
        finally { _ioLock.Release(); }
    }

    private Task<bool> TryImportRoamingSettingsCoreAsync() =>
        Task.FromResult(!_paths.IsPortable && TryMigrateLegacySettings());

    public async Task<AppSettings> LoadAsync()
    {
        var result = await LoadWithRecoveryAsync();
        if (result.Recovery is not null)
        {
            RecoveryCompleted?.Invoke(this, result.Recovery);
        }

        return result.Settings;
    }

    public async Task<SettingsLoadResult> LoadWithRecoveryAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _ioLock.WaitAsync();
        try
        {
            var result = await LoadCoreAsync();
            _writeBlockReason = null;
            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _writeBlockReason = ex.Message;
            throw new SettingsPersistenceException(ex.Message, ex);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var snapshot = CreateSaveSnapshot(settings);
        await _ioLock.WaitAsync();
        try
        {
            EnsureWritesAllowed();
            await SaveSnapshotCoreAsync(snapshot);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task ImportAsync(string sourcePath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!string.Equals(Path.GetExtension(sourcePath), ".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(Strings.Settings_JsonRequired);
        }

        await _ioLock.WaitAsync();
        try
        {
            EnsureWritesAllowed();
            await ImportCoreAsync(sourcePath);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task ImportCoreAsync(string sourcePath)
    {
        var sourcePaths = GetImportPaths(sourcePath);
        if (File.Exists(sourcePaths.SettingsPendingFile))
            throw new SettingsPersistenceException(Strings.Settings_ImportPending);
        var imported = await TryLoadSettingsFileAsync(sourcePath);
        if (imported.Settings is null)
        {
            if (imported.Kind is SettingsFileLoadKind.Unavailable or SettingsFileLoadKind.Unsupported)
                throw new SettingsPersistenceException(imported.Error ?? Strings.Settings_FileUnavailable);
            throw new InvalidDataException(imported.Error ?? Strings.Settings_FileInvalid);
        }

        var loaded = await LoadProfilesAsync(imported.Settings, sourcePaths, restore: false);
        if (!sourcePaths.IsPortable)
        {
            TransformPaths(loaded.Settings, path => ResolveImportedPath(path, sourcePaths.ConfigDirectory));
        }

        await SaveSnapshotCoreAsync(CreateSaveSnapshot(loaded.Settings));
    }

    private static string ResolveImportedPath(string path, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathFullyQualified(path))
        {
            return path;
        }

        if (Path.IsPathRooted(path))
        {
            throw new InvalidDataException(Strings.Portable_PathEscapes);
        }

        var fullPath = Path.GetFullPath(path, baseDirectory);
        if (!FileSystemSafety.IsDirectoryInside(fullPath, baseDirectory))
        {
            throw new InvalidDataException(Strings.Portable_PathEscapes);
        }

        return fullPath;
    }

    internal Task<IReadOnlyList<ModProfile>> ReadLegacyProfilesAsync() => ReadProfilesFromDirectoryAsync(_paths.LegacyConfigDirectory);

    private IEnumerable<string> AppDataDirectories => new[] { Path.GetDirectoryName(_paths.RoamingSettingsFile), _paths.LegacyConfigDirectory }
        .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);

    internal async Task<IReadOnlyList<ModProfile>> ReadAppDataProfilesAsync()
    {
        var profiles = new List<ModProfile>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in AppDataDirectories)
            profiles.AddRange((await ReadProfilesFromDirectoryAsync(directory)).Where(profile => ids.Add(profile.Id)));
        return profiles;
    }

    private async Task<IReadOnlyList<ModProfile>> ReadProfilesFromDirectoryAsync(string? directory)
    {
        if (directory is null || !AppPaths.HasSettingsFiles(directory)) return [];
        var sourcePaths = GetImportPaths(Path.Combine(directory, "settings.json"));
        return (await LoadMigrationSettingsAsync(sourcePaths)).Profiles;
    }

    private async Task<AppSettings> LoadMigrationSettingsAsync(AppPaths sourcePaths)
    {
        if (File.Exists(sourcePaths.SettingsPendingFile))
            throw new SettingsPersistenceException(Strings.Settings_ImportPending);
        var primary = await TryLoadSettingsFileAsync(sourcePaths.SettingsFile);
        var settings = primary.Settings;
        if (settings is null)
        {
            var backup = await TryLoadSettingsFileAsync(sourcePaths.SettingsBackupFile);
            ThrowIfUnavailable(primary, backup);
            settings = backup.Settings;
            if (settings is null)
            {
                var recovered = await RecoverUnindexedProfilesAsync(sourcePaths, restore: false);
                if (recovered.Settings.Profiles.Count == 0)
                    throw new SettingsPersistenceException(primary.Error ?? backup.Error ?? Strings.Settings_FileInvalid);
                return recovered.Settings;
            }
        }
        if (settings.ProfileIds is null)
        {
            var profiles = settings.Profiles ?? [];
            if (profiles.Any(p => p is null || string.IsNullOrWhiteSpace(p.Id)) ||
                profiles.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != profiles.Count)
                throw new SettingsPersistenceException(Strings.Settings_ProfileIndexInvalid);
        }
        var loaded = await LoadProfilesAsync(settings, sourcePaths, restore: false);
        return loaded.Settings;
    }

    public async Task<AppSettings> UpdateAsync(Func<AppSettings, AppSettings> update)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SettingsRecoveryInfo? recovery = null;
        AppSettings updated;
        await _ioLock.WaitAsync();
        try
        {
            EnsureWritesAllowed();
            SettingsLoadResult current;
            try
            {
                current = await LoadCoreAsync();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _writeBlockReason = ex.Message;
                throw new SettingsPersistenceException(ex.Message, ex);
            }

            recovery = current.Recovery;
            updated = update(current.Settings);
            await SaveSnapshotCoreAsync(CreateSaveSnapshot(updated));
        }
        finally
        {
            _ioLock.Release();
        }

        if (recovery is not null)
        {
            RecoveryCompleted?.Invoke(this, recovery);
        }

        return updated;
    }

    private async Task<SettingsLoadResult> LoadCoreAsync()
    {
        await TryImportRoamingSettingsCoreAsync();
        Directory.CreateDirectory(_paths.ConfigDirectory);
        await RecoverPendingSaveAsync();
        var primary = await TryLoadSettingsFileAsync(_paths.SettingsFile);
        if (primary.Settings is not null)
        {
            var legacy = primary.Settings.ProfileIds is null;
            var loaded = await LoadProfilesAsync(primary.Settings, _paths);
            if (legacy)
            {
                PreserveLegacySettings(_paths.SettingsFile);
                await SaveSnapshotCoreAsync(CreateSaveSnapshot(loaded.Settings));
            }
            return loaded;
        }

        var backup = await TryLoadSettingsFileAsync(_paths.SettingsBackupFile);
        ThrowIfUnavailable(primary, backup);
        if (backup.Settings is not null)
        {
            var legacy = backup.Settings.ProfileIds is null;
            var loaded = await LoadProfilesAsync(backup.Settings, _paths);
            if (legacy) PreserveLegacySettings(_paths.SettingsBackupFile);
            var damagedFiles = PreserveInvalidFiles([primary, backup]);
            await ApplySnapshotCoreAsync(CreateSaveSnapshot(loaded.Settings), [], preserveSettingsBackup: true);
            return new SettingsLoadResult(loaded.Settings, new SettingsRecoveryInfo(
                SettingsRecoveryMode.Backup, damagedFiles.Concat(loaded.Recovery?.Files ?? []).ToArray()));
        }

        var recoveredProfiles = await RecoverUnindexedProfilesAsync();
        var defaults = recoveredProfiles.Settings;
        var damaged = PreserveInvalidFiles([primary, backup]);
        damaged.AddRange(recoveredProfiles.Recovery?.Files ?? []);
        if (damaged.Count == 0 && defaults.Profiles.Count == 0)
            return new SettingsLoadResult(defaults, null);

        await SaveSnapshotCoreAsync(CreateSaveSnapshot(defaults));
        return new SettingsLoadResult(defaults, new SettingsRecoveryInfo(SettingsRecoveryMode.Defaults, damaged));
    }

    private static async Task<SettingsFileLoadResult<T>> TryLoadFileAsync<T>(
        string path,
        bool retryTransientLocks = false) where T : class
    {
        if (!File.Exists(path))
            return new SettingsFileLoadResult<T>(path, null, null);

        var maxAttempts = retryTransientLocks ? TransientRetryDelaysMs.Length + 1 : 1;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var stream = File.OpenRead(path);
                var value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions);
                return value is null
                    ? new SettingsFileLoadResult<T>(path, null, Strings.Settings_EmptyJson, SettingsFileLoadKind.Corrupted)
                    : new SettingsFileLoadResult<T>(path, value, null, SettingsFileLoadKind.Loaded);
            }
            catch (JsonException ex)
            {
                return new SettingsFileLoadResult<T>(path, null,
                    LocalizedText.Format(Strings.Settings_InvalidJsonFormat, ex.Message), SettingsFileLoadKind.Corrupted);
            }
            catch (IOException ex) when (attempt + 1 < maxAttempts && IsTransientFileAccessException(ex))
            {
                await Task.Delay(TransientRetryDelaysMs[attempt]);
            }
            catch (UnauthorizedAccessException) when (attempt + 1 < maxAttempts)
            {
                await Task.Delay(TransientRetryDelaysMs[attempt]);
            }
            catch (IOException ex)
            {
                return new SettingsFileLoadResult<T>(path, null,
                    LocalizedText.Format(Strings.Settings_ReadErrorFormat, ex.Message), SettingsFileLoadKind.Unavailable);
            }
            catch (UnauthorizedAccessException ex)
            {
                return new SettingsFileLoadResult<T>(path, null,
                    LocalizedText.Format(Strings.Settings_AccessDeniedFormat, ex.Message), SettingsFileLoadKind.Unavailable);
            }
        }
    }

    private List<RecoveredSettingsFile> PreserveInvalidFiles<T>(
        SettingsFileLoadResult<T>[] results, bool removeOriginals = true) where T : class
    {
        var invalidFiles = results
            .Where(result => result.Kind == SettingsFileLoadKind.Corrupted)
            .ToArray();
        if (invalidFiles.Length == 0)
        {
            return [];
        }

        var recoveryDirectory = Path.Combine(_paths.ConfigDirectory, "recovery");
        Directory.CreateDirectory(recoveryDirectory);
        var timestamp = _timeProvider.GetLocalNow().ToString(
            "yyyyMMdd-HHmmss",
            CultureInfo.InvariantCulture);
        var preserved = new List<RecoveredSettingsFile>(invalidFiles.Length);

        try
        {
            foreach (var result in invalidFiles)
            {
                var fileName = $"{Path.GetFileNameWithoutExtension(result.Path)}.corrupt-{timestamp}{Path.GetExtension(result.Path)}";
                var recoveryPath = GetUniquePath(recoveryDirectory, fileName);
                File.Copy(result.Path, recoveryPath);
                preserved.Add(new RecoveredSettingsFile(result.Path, recoveryPath, result.Error!));
            }

            foreach (var result in removeOriginals ? invalidFiles : [])
            {
                File.Delete(result.Path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SettingsPersistenceException(
                    Strings.Settings_DamagedBackupFailed,
                ex);
        }

        return preserved;
    }

    private static void ThrowIfUnavailable<T>(params SettingsFileLoadResult<T>[] results) where T : class
    {
        var unsupported = results.FirstOrDefault(result => result.Kind == SettingsFileLoadKind.Unsupported);
        if (unsupported is not null) throw new SettingsPersistenceException(unsupported.Error!);
        var unavailable = results.FirstOrDefault(result => result.Kind == SettingsFileLoadKind.Unavailable);
        if (unavailable is null)
        {
            return;
        }

        throw new SettingsPersistenceException(
            LocalizedText.Format(Strings.Settings_TemporarilyUnavailableFormat, unavailable.Path, unavailable.Error),
            innerException: null,
            isTransientLock: true);
    }

    private void EnsureWritesAllowed()
    {
        if (_writeBlockReason is not null)
        {
            throw new SettingsPersistenceException(
            LocalizedText.Format(Strings.Settings_WriteBlockedFormat, _writeBlockReason));
        }
    }

    private static string GetUniquePath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
        {
            return path;
        }

        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var suffix = 2; ; suffix++)
        {
            path = Path.Combine(directory, $"{name}-{suffix}{extension}");
            if (!File.Exists(path))
            {
                return path;
            }
        }
    }

    private SettingsSaveSnapshot CreateSaveSnapshot(AppSettings settings)
    {
        // Snapshot in C# only: never mutate the IDs or absolute paths observed by WPF.
        var unavailableIds = (settings.Profiles ?? [])
            .Where(profile => profile is not null && profile.SettingsLoadError.Length > 0)
            .Select(profile => profile.Id)
            .ToArray();
        var snapshot = CloneAppSettings(settings, includeProfiles: true);
        snapshot.ProfileIds = null;
        AppSettingsNormalizer.Normalize(snapshot);
        if (_paths.IsPortable)
        {
            TransformPaths(snapshot, _paths.ToStoredPath);
        }

        return new SettingsSaveSnapshot(snapshot, unavailableIds);
    }

    private static AppSettings CloneAppSettings(AppSettings source, bool includeProfiles) => new()
    {
        SchemaVersion = source.SchemaVersion,
        LastBrowsedGamePath = source.LastBrowsedGamePath,
        LastMo2SourcePath = source.LastMo2SourcePath,
        LegacyGameInstallPath = source.LegacyGameInstallPath,
        Profiles = includeProfiles
            ? (source.Profiles ?? []).Where(profile => profile is not null).Select(profile => profile.CreateInspectionSnapshot()).ToList()
            : [],
        ProfileIds = source.ProfileIds is null ? null : [.. source.ProfileIds],
        DontShowAboutOnStartup = source.DontShowAboutOnStartup,
        IsLogVisible = source.IsLogVisible,
        IsPdaInterfaceEnabled = source.IsPdaInterfaceEnabled,
        UseNewPdaInterface = source.UseNewPdaInterface,
        ShowTrayIcon = source.ShowTrayIcon,
        StartWithWindows = source.StartWithWindows,
        StartMinimizedToTrayOnWindowsStartup = source.StartMinimizedToTrayOnWindowsStartup,
        MinimizeToTrayOnClose = source.MinimizeToTrayOnClose,
        AutoCheckForUpdates = source.AutoCheckForUpdates,
        ShowUpdateNotifications = source.ShowUpdateNotifications,
        LogLevel = source.LogLevel,
        UiLanguage = source.UiLanguage,
        DiscordClientId = source.DiscordClientId
    };

    private sealed record SettingsSaveSnapshot(AppSettings Settings, string[] UnavailableProfileIds);

    private static void TransformPaths(AppSettings settings, Func<string, string> transform)
    {
        settings.LastBrowsedGamePath = transform(settings.LastBrowsedGamePath ?? string.Empty);
        settings.LastMo2SourcePath = transform(settings.LastMo2SourcePath ?? string.Empty);
        if (settings.LegacyGameInstallPath is not null) settings.LegacyGameInstallPath = transform(settings.LegacyGameInstallPath);
        foreach (var profile in settings.Profiles ?? [])
        {
            if (profile is not null) TransformProfilePaths(profile, transform);
        }
    }

    private static void TransformProfilePaths(ModProfile profile, Func<string, string> transform)
    {
        profile.GameInstallPath = transform(profile.GameInstallPath ?? string.Empty);
        profile.ExecutableSourcePath = transform(profile.ExecutableSourcePath ?? string.Empty);
        profile.FsgameSourcePath = transform(profile.FsgameSourcePath ?? string.Empty);
        profile.WorkspacePath = transform(profile.WorkspacePath ?? string.Empty);
        profile.ModInstallPath = transform(profile.ModInstallPath ?? string.Empty);
        profile.Mo2OverwritePath = transform(profile.Mo2OverwritePath ?? string.Empty);
        foreach (var mod in profile.Mods ?? [])
        {
            if (mod is not null) mod.SourcePath = transform(mod.SourcePath ?? string.Empty);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RecoveryCompleted = null;
        _ioLock.Dispose();
    }

    private sealed record SettingsFileLoadResult<T>(
        string Path,
        T? Settings,
        string? Error,
        SettingsFileLoadKind Kind = SettingsFileLoadKind.Missing);

    private enum SettingsFileLoadKind
    {
        Missing,
        Loaded,
        Corrupted,
        Unavailable,
        Unsupported
    }
}

public sealed class SettingsPersistenceException : IOException
{
    public SettingsPersistenceException(string message)
        : base(message)
    {
    }

    public SettingsPersistenceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal SettingsPersistenceException(string message, Exception? innerException, bool isTransientLock)
        : base(message, innerException)
    {
        IsTransientLock = isTransientLock;
    }

    internal bool IsTransientLock { get; }
}

public enum SettingsRecoveryMode
{
    Backup,
    Defaults
}

public sealed record RecoveredSettingsFile(
    string OriginalPath,
    string RecoveryPath,
    string Error);

public sealed record SettingsRecoveryInfo(
    SettingsRecoveryMode Mode,
    IReadOnlyList<RecoveredSettingsFile> Files);

public sealed record SettingsLoadResult(
    AppSettings Settings,
    SettingsRecoveryInfo? Recovery);
