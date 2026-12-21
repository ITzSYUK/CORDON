using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.ComponentModel;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Services;

namespace StalkerModLauncher.ViewModels;

public sealed partial class MainViewModel
{
    private bool _isLoadingProfiles;

    private async Task LoadAsync()
    {
        try
        {
            try
            {
                if (await _settingsStore.TryImportRoamingSettingsAsync())
                {
                    Log(LocalizedText.Format(Strings.Log_SettingsImportedAutomaticallyFormat, _paths.SettingsImportFile));
                }
            }
            catch (Exception ex)
            {
                Log(LocalizedText.Format(Strings.Log_AutomaticSettingsImportFailedFormat, ex.Message), LauncherLogLevel.ErrorsOnly);
                _dialogService.ShowError(Strings.Settings_ImportAppDataFailed, ex.Message);
            }

            var loadResult = await _settingsStore.LoadWithRecoveryAsync();
            var settings = loadResult.Settings;
            _uiLanguage = settings.UiLanguage;
            _lastBrowsedGamePath = settings.LastBrowsedGamePath;
            _lastMo2SourcePath = settings.LastMo2SourcePath;
            _isPdaInterfaceEnabled = settings.IsPdaInterfaceEnabled;
            _useNewPdaInterface = settings.UseNewPdaInterface;
            _showTrayIcon = settings.ShowTrayIcon;
            _startWithWindows = settings.StartWithWindows;
            _startMinimizedToTrayOnWindowsStartup = settings.StartMinimizedToTrayOnWindowsStartup;
            _minimizeToTrayOnClose = settings.MinimizeToTrayOnClose;
            _autoCheckForUpdates = settings.AutoCheckForUpdates;
            _showUpdateNotifications = settings.ShowUpdateNotifications;
            _logLevel = settings.LogLevel;
            _applicationLogService.Level = settings.LogLevel;
            OnPropertyChanged(nameof(IsPdaInterfaceEnabled));
            OnPropertyChanged(nameof(UseNewPdaInterface));
            OnPropertyChanged(nameof(ShowTrayIcon));
            OnPropertyChanged(nameof(StartWithWindows));
            OnPropertyChanged(nameof(StartMinimizedToTrayOnWindowsStartup));
            OnPropertyChanged(nameof(MinimizeToTrayOnClose));
            OnPropertyChanged(nameof(AutoCheckForUpdates));
            OnPropertyChanged(nameof(ShowUpdateNotifications));
            OnPropertyChanged(nameof(LogLevel));
            OnPropertyChanged(nameof(UiLanguage));
            OnPropertyChanged(nameof(GameInstallPath));
            ActivityLog.Load([], settings.IsLogVisible);

            if (_startWithWindows)
            {
                try
                {
                    _startupRegistrationService.Configure(true, _startMinimizedToTrayOnWindowsStartup);
                }
                catch (Exception ex)
                {
                    Log(LocalizedText.Format(Strings.Log_StartupRefreshFailedFormat, ex.Message), LauncherLogLevel.ErrorsOnly);
                }
            }

            if (!string.IsNullOrWhiteSpace(settings.DiscordClientId))
            {
                _launchCoordinator.ConfigureDiscord(
                    settings.DiscordClientId,
                    message => Log(message, LauncherLogLevel.ErrorsOnly));
            }

            LoadProfiles(settings.Profiles);

            SelectedProfile = Profiles.FirstOrDefault(profile => profile.SettingsLoadError.Length == 0) ?? Profiles.FirstOrDefault();
            RefreshValidation();
            Log(Strings.Log_SettingsLoaded);

            if (loadResult.Recovery is not null)
            {
                ReportSettingsRecovery(loadResult.Recovery);
            }
            var unavailable = Profiles.Where(profile => profile.SettingsLoadError.Length > 0).ToArray();
            if (unavailable.Length > 0)
            {
                var details = string.Join(Environment.NewLine + Environment.NewLine,
                    unavailable.Select(profile => profile.Name + Environment.NewLine + profile.SettingsLoadError));
                Log(details, LauncherLogLevel.ErrorsOnly);
                _dialogService.ShowError(Strings.Settings_ProfilesUnavailable,
                    LocalizedText.Format(Strings.Settings_ProfilesUnavailableFormat, Environment.NewLine, details));
            }
        }
        catch (SettingsPersistenceException ex)
        {
            Log(LocalizedText.Format(Strings.Log_SettingsLoadBlockedFormat, ex), LauncherLogLevel.ErrorsOnly);
            _dialogService.ShowError(
                Strings.Settings_Unavailable,
                $"{ex.Message}{Environment.NewLine}{Environment.NewLine}" +
                Strings.Settings_WriteBlocked);
        }
        catch (Exception ex)
        {
            Log(LocalizedText.Format(Strings.Log_SettingsLoadFailedFormat, ex.Message), LauncherLogLevel.ErrorsOnly);
        }
    }

    private void LoadProfiles(IEnumerable<ModProfile> profiles)
    {
        _isLoadingProfiles = true;
        try
        {
            Profiles.Clear();
            foreach (var profile in profiles)
            {
                _profileManager.EnsureDefaults(profile);
                Profiles.Add(profile);
            }
        }
        finally
        {
            _isLoadingProfiles = false;
            ProfilesOnCollectionChanged(Profiles, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    private Task SaveAsync() => _dataMigrationTask.IsCompleted ? SaveCoreAsync(throwOnFailure: false) : Task.CompletedTask;

    private Task SaveOrThrowAsync() => SaveCoreAsync(throwOnFailure: true);

    private async Task SaveCoreAsync(bool throwOnFailure)
    {
        _autoSave.Cancel();
        try
        {
            foreach (var profile in Profiles)
            {
                _profilesRenumberingMods.Add(profile);
                try
                {
                    ModListEditor.Renumber(profile);
                }
                finally
                {
                    _profilesRenumberingMods.Remove(profile);
                }
            }

            var lastBrowsedGamePath = _lastBrowsedGamePath;
            var lastMo2SourcePath = _lastMo2SourcePath;
            var profileSnapshots = Profiles.Select(profile => profile.CreateInspectionSnapshot()).ToList();
            var isLogVisible = ActivityLog.IsVisible;
            var isPdaInterfaceEnabled = IsPdaInterfaceEnabled;
            var useNewPdaInterface = UseNewPdaInterface;
            var showTrayIcon = ShowTrayIcon;
            var startWithWindows = StartWithWindows;
            var startMinimizedToTrayOnWindowsStartup = StartMinimizedToTrayOnWindowsStartup;
            var minimizeToTrayOnClose = MinimizeToTrayOnClose;
            var autoCheckForUpdates = AutoCheckForUpdates;
            var showUpdateNotifications = ShowUpdateNotifications;
            var logLevel = LogLevel;
            var uiLanguage = UiLanguage;

            await _settingsStore.UpdateAsync(existing => new AppSettings
            {
                LastBrowsedGamePath = lastBrowsedGamePath,
                LastMo2SourcePath = lastMo2SourcePath,
                Profiles = profileSnapshots,
                DontShowAboutOnStartup = existing.DontShowAboutOnStartup,
                IsLogVisible = isLogVisible,
                IsPdaInterfaceEnabled = isPdaInterfaceEnabled,
                UseNewPdaInterface = useNewPdaInterface,
                ShowTrayIcon = showTrayIcon,
                StartWithWindows = startWithWindows,
                StartMinimizedToTrayOnWindowsStartup = startMinimizedToTrayOnWindowsStartup,
                MinimizeToTrayOnClose = minimizeToTrayOnClose,
                AutoCheckForUpdates = autoCheckForUpdates,
                ShowUpdateNotifications = showUpdateNotifications,
                LogLevel = logLevel,
                UiLanguage = uiLanguage,
                DiscordClientId = existing.DiscordClientId
            });
            Log(Strings.Log_SettingsSaved);
        }
        catch (Exception ex)
        {
            Log(LocalizedText.Format(Strings.Log_SettingsSaveFailedFormat, ex.Message), LauncherLogLevel.ErrorsOnly);
            if (throwOnFailure)
            {
                throw;
            }
        }
    }

    public async Task SaveAboutPreferenceAsync(bool dontShowAgain)
    {
        await _settingsStore.UpdateAsync(settings =>
        {
            settings.DontShowAboutOnStartup = dontShowAgain;
            return settings;
        });
    }

    private void ProfilesOnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Keep collection notifications for WPF, but synchronize subscriptions only after the full load.
        if (_isLoadingProfiles) return;
        OnPropertyChanged(nameof(HasProfiles));
        OnPropertyChanged(nameof(CanImportSettings));
        ImportSettingsCommand.RaiseCanExecuteChanged();
        SynchronizeProfileSubscriptions();
    }

    private void SynchronizeProfileSubscriptions()
    {
        var currentProfiles = Profiles.ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var profile in _trackedProfiles.Where(profile => !currentProfiles.Contains(profile)).ToArray())
        {
            UntrackProfile(profile);
        }

        foreach (var profile in Profiles)
        {
            if (_trackedProfiles.Add(profile))
            {
                profile.PropertyChanged += ProfileOnPropertyChanged;
                SynchronizeModSubscriptions(profile);
            }
        }

        SynchronizeProfileFileWatchers();
        UpdateActiveProfileSessionState();
    }

    private void UntrackProfile(ModProfile profile)
    {
        profile.PropertyChanged -= ProfileOnPropertyChanged;
        if (_trackedModCollections.Remove(profile, out var collection))
        {
            collection.CollectionChanged -= ModsOnCollectionChanged;
            _modCollectionOwners.Remove(collection);
        }

        foreach (var mod in _modOwners.Where(pair => ReferenceEquals(pair.Value, profile)).Select(pair => pair.Key).ToArray())
        {
            mod.PropertyChanged -= ModOnPropertyChanged;
            _modOwners.Remove(mod);
        }

        _trackedProfiles.Remove(profile);
        _filteredModViews.Remove(profile);
        _validationCache.Remove(profile);
        _automaticExecutableRefreshTimes.Remove(profile);
    }

    private void SynchronizeModSubscriptions(ModProfile profile)
    {
        if (!_trackedModCollections.TryGetValue(profile, out var trackedCollection) ||
            !ReferenceEquals(trackedCollection, profile.Mods))
        {
            if (trackedCollection is not null)
            {
                trackedCollection.CollectionChanged -= ModsOnCollectionChanged;
                _modCollectionOwners.Remove(trackedCollection);
            }

            _trackedModCollections[profile] = profile.Mods;
            _modCollectionOwners[profile.Mods] = profile;
            profile.Mods.CollectionChanged += ModsOnCollectionChanged;
            _filteredModViews.Remove(profile);
        }

        var currentMods = profile.Mods.ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var mod in _modOwners
                     .Where(pair => ReferenceEquals(pair.Value, profile) && !currentMods.Contains(pair.Key))
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            mod.PropertyChanged -= ModOnPropertyChanged;
            _modOwners.Remove(mod);
        }

        foreach (var mod in profile.Mods)
        {
            if (_modOwners.TryAdd(mod, profile))
            {
                mod.PropertyChanged += ModOnPropertyChanged;
            }
        }
    }

    private void ModsOnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (sender is not ObservableCollection<ModEntry> collection ||
            !_modCollectionOwners.TryGetValue(collection, out var profile))
        {
            return;
        }

        if (_profilesAddingMods.Contains(profile) ||
            _profilesRemovingMods.Contains(profile) ||
            e.Action == NotifyCollectionChangedAction.Move && _profilesReorderingMods.Contains(profile))
        {
            return;
        }

        SynchronizeModSubscriptions(profile);
        SynchronizeProfileFileWatchers();
        _validationCache.Remove(profile);
        _profilesRenumberingMods.Add(profile);
        try
        {
            ModListEditor.Renumber(profile);
        }
        finally
        {
            _profilesRenumberingMods.Remove(profile);
        }
        ModListEditor.UpdateViewGroupKeys(profile);

        _automaticExecutableRefreshTimes[profile] = DateTime.UtcNow;
        RefreshAutomaticExecutableSelection(profile, Strings.Log_ReasonModListChanged);
        if (ReferenceEquals(profile, SelectedProfile))
        {
            CreateFilteredModsView();
            RecalculateModOverlayInfo();
            RefreshValidation();
        }

        _autoSave.Schedule();
    }

    private void ProfileOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ModProfile profile)
        {
            return;
        }

        if (e.PropertyName is nameof(ModProfile.HasLaunchError)
            or nameof(ModProfile.LaunchErrorSummary)
            or nameof(ModProfile.ExecutableFileName)
            or nameof(ModProfile.LaunchModeLabel)
            or nameof(ModProfile.DrawerSummary))
        {
            return;
        }

        if (e.PropertyName == nameof(ModProfile.CollapsedModGroups) &&
            _profilesRemovingMods.Contains(profile))
        {
            return;
        }

        if (e.PropertyName == nameof(ModProfile.Badge))
        {
            _autoSave.Schedule();
            return;
        }

        if (e.PropertyName == nameof(ModProfile.Mods))
        {
            SynchronizeModSubscriptions(profile);
            SynchronizeProfileFileWatchers();
            _automaticExecutableRefreshTimes[profile] = DateTime.UtcNow;
            RefreshAutomaticExecutableSelection(profile, Strings.Log_ReasonModListReplaced);
            if (ReferenceEquals(profile, SelectedProfile))
            {
                CreateFilteredModsView();
                RecalculateModOverlayInfo();
            }
        }

        if (e.PropertyName is nameof(ModProfile.GameInstallPath)
            or nameof(ModProfile.IsStandalone)
            or nameof(ModProfile.LaunchArguments)
            or nameof(ModProfile.ExecutableSourcePath)
            or nameof(ModProfile.FsgameSourcePath)
            or nameof(ModProfile.Mo2OverwritePath))
        {
            _automaticExecutableRefreshTimes.Remove(profile);
            SynchronizeProfileFileWatchers();
        }

        if (e.PropertyName is nameof(ModProfile.IsRunning) or nameof(ModProfile.IsPreparing))
        {
            UpdateActiveProfileSessionState();
            if (ReferenceEquals(profile, SelectedProfile))
            {
                OnPropertyChanged(nameof(CanEditSelectedProfile));
                RaiseCommandStates();
            }

            return;
        }

        _validationCache.Remove(profile);
        if (ReferenceEquals(profile, SelectedProfile))
        {
            RefreshValidation();
        }

        _autoSave.Schedule();
    }

    private void ModOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ModEntry.HasOverlapsAbove)
            or nameof(ModEntry.ConflictKind)
            or nameof(ModEntry.OverwrittenFileCount)
            or nameof(ModEntry.OverwrittenModCount)
            or nameof(ModEntry.OverwrittenConfigurationCount)
            or nameof(ModEntry.OverwrittenBinaryCount)
            or nameof(ModEntry.OverwrittenByFileCount)
            or nameof(ModEntry.OverwrittenByModCount)
            or nameof(ModEntry.OverwrittenByBinaryCount)
            or nameof(ModEntry.ProvidesLaunchExecutable)
            or nameof(ModEntry.RelatedModIds)
            or nameof(ModEntry.IsConflictRelated)
            or nameof(ModEntry.OverlayDetails)
            or nameof(ModEntry.ConflictDisplay)
            or nameof(ModEntry.OverlaySummary)
            or nameof(ModEntry.HasOverlayInfo)
            or nameof(ModEntry.ViewGroupKey)
            or nameof(ModEntry.ShowsGroupHeader)
            or nameof(ModEntry.IsGroupCollapsed)
            or nameof(ModEntry.IsVisibleInModList)
            or nameof(ModEntry.GroupCountText))
        {
            return;
        }

        if (sender is not ModEntry changedMod || !_modOwners.TryGetValue(changedMod, out var profile))
        {
            return;
        }

        if (_profilesRemovingMods.Contains(profile))
        {
            return;
        }

        if (_profilesReorderingMods.Contains(profile) &&
            e.PropertyName is nameof(ModEntry.Order) or nameof(ModEntry.GroupName))
        {
            return;
        }

        if (_profilesTogglingMods.Contains(profile) && e.PropertyName == nameof(ModEntry.IsEnabled))
        {
            return;
        }

        if (e.PropertyName == nameof(ModEntry.GroupName))
        {
            if (ReferenceEquals(profile, SelectedProfile))
            {
                RefreshFilteredModsView(refresh: true);
            }
        }
        else if (e.PropertyName == nameof(ModEntry.IsEnabled) && ReferenceEquals(profile, SelectedProfile))
        {
            UpdateGroupHeaderCounts(profile);
        }

        _validationCache.Remove(profile);
        if (_profilesRenumberingMods.Contains(profile))
        {
            return;
        }

        var affectsOverlay = e.PropertyName is nameof(ModEntry.IsEnabled)
            or nameof(ModEntry.Order)
            or nameof(ModEntry.SourcePath)
            or nameof(ModEntry.Name)
            or nameof(ModEntry.ExcludedFiles);
        if (affectsOverlay)
        {
            if (e.PropertyName is nameof(ModEntry.SourcePath)
                or nameof(ModEntry.IsEnabled)
                or nameof(ModEntry.ExcludedFiles))
            {
                SynchronizeProfileFileWatchers();
            }

            _automaticExecutableRefreshTimes[profile] = DateTime.UtcNow;
            RefreshAutomaticExecutableSelection(profile, Strings.Log_ReasonModPriorityChanged);
        }

        if (ReferenceEquals(profile, SelectedProfile))
        {
            if (affectsOverlay)
            {
                RecalculateModOverlayInfo();
            }

            RefreshValidation();
        }

        _autoSave.Schedule();
    }

    private void ReportSettingsRecovery(SettingsRecoveryInfo recovery)
    {
        foreach (var file in recovery.Files)
        {
            Log(
                LocalizedText.Format(Strings.Log_SettingsRecoveryFormat, file.OriginalPath, file.RecoveryPath, file.Error),
                LauncherLogLevel.ErrorsOnly);
        }

        var message = recovery.Mode == SettingsRecoveryMode.Backup
            ? recovery.Files.Count > 0
                ? Strings.Settings_PrimaryRecoveredDamaged
                : Strings.Settings_PrimaryRecoveredMissing
            : Strings.Settings_RecoveryFailed;

        Log(message, LauncherLogLevel.ErrorsOnly);
        var preservedFiles = recovery.Files.Count == 0
            ? string.Empty
            : LocalizedText.Format(
                Strings.Settings_DamagedFilesFormat,
                Environment.NewLine,
                string.Join(Environment.NewLine, recovery.Files.Select(file => file.RecoveryPath)));
        DialogService.ShowInfo(
            Strings.Settings_RecoveryTitle,
            message + preservedFiles);
    }

    private void SettingsStoreOnRecoveryCompleted(object? sender, SettingsRecoveryInfo recovery)
    {
        _ = InvokeOnUiAsync(() => ReportSettingsRecovery(recovery));
    }

    private void RefreshAutomaticExecutableSelection(
        ModProfile profile,
        string reason,
        bool preferExistingRelativePath = false)
    {
        if (profile.IsStandalone ||
            !string.IsNullOrWhiteSpace(profile.ExecutableSourcePath))
        {
            return;
        }

        var selection = preferExistingRelativePath
            ? ProfileExecutableSourceResolver.TryResolveExistingAutomaticSelection(profile)
            : null;
        selection ??= ProfileExecutableSourceResolver.DetectAutomaticSelection(
            profile);
        if (selection is null ||
            profile.ExecutableRelativePath.Equals(selection.RelativePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        profile.ExecutableRelativePath = selection.RelativePath;
        Log(
            LocalizedText.Format(Strings.Log_ExecutableDetectedAfterFormat, reason, selection.RelativePath, selection.SourceName),
            LauncherLogLevel.Detailed);
    }

    private void UpdateActiveProfileSessionState()
    {
        var hasActive = Profiles.Any(profile => profile.IsRunning || profile.IsPreparing);
        _hasActiveProfileSession = hasActive;
        if (!hasActive && Interlocked.Exchange(ref _pendingWatcherRefreshAfterSession, 0) == 1)
        {
            _profileFileRefresh.Schedule();
        }
    }

    private void SynchronizeProfileFileWatchers()
    {
        lock (_fileWatcherSync)
        {
            if (_disposed)
            {
                return;
            }

            var fsgamePaths = Profiles
                .SelectMany(GetProfileFsgamePaths)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var targets = NormalizeWatchTargets(Profiles.SelectMany(GetProfileFileTargets));
            var requests = BuildWatchRequests(targets);
            var requestKeys = requests
                .Select(request => $"{request.IncludeSubdirectories}:{request.Path}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            _profileFsgamePaths = fsgamePaths;
            _watchedTargets = targets;

            if (requestKeys.SetEquals(_activeWatchRequestKeys))
            {
                return;
            }

            foreach (var watcher in _profileFileWatchers)
            {
                DisposeWatcher(watcher);
            }

            _profileFileWatchers.Clear();
            _activeWatchRequestKeys = requestKeys;

            foreach (var request in requests)
            {
                try
                {
                    var watcher = new FileSystemWatcher(request.Path)
                    {
                        IncludeSubdirectories = request.IncludeSubdirectories,
                        NotifyFilter = NotifyFilters.FileName |
                                       NotifyFilters.DirectoryName |
                                       NotifyFilters.LastWrite |
                                       NotifyFilters.Size
                    };
                    watcher.Changed += ProfileFileChanged;
                    watcher.Created += ProfileFilesChanged;
                    watcher.Deleted += ProfileFilesChanged;
                    watcher.Renamed += ProfileFilesRenamed;
                    watcher.Error += ProfileFileWatcherError;
                    watcher.EnableRaisingEvents = true;
                    _profileFileWatchers.Add(watcher);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    // Readiness still refreshes on profile selection when a location cannot be watched.
                }
            }
        }
    }

    private static string[] NormalizeWatchTargets(IEnumerable<string> targets)
    {
        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            if (string.IsNullOrWhiteSpace(target))
            {
                continue;
            }

            try
            {
                var fullPath = Path.GetFullPath(target.Trim())
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (fullPath.Length == 2 && fullPath[1] == ':')
                {
                    fullPath += Path.DirectorySeparatorChar;
                }

                if (seen.Add(fullPath))
                {
                    normalized.Add(fullPath);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Ignore invalid path strings while preserving other valid targets.
            }
        }

        return normalized.ToArray();
    }

    internal static IReadOnlyList<(string Path, bool IncludeSubdirectories)> BuildWatchRequests(IEnumerable<string> targets)
    {
        var normalizedTargets = NormalizeWatchTargets(targets);
        var existingDirectories = normalizedTargets
            .Where(Directory.Exists)
            .OrderBy(path => path.Length)
            .Aggregate(new List<string>(), (paths, path) =>
            {
                if (!paths.Any(parent =>
                        !FileSystemSafety.IsFileSystemRoot(parent) &&
                        FileSystemSafety.IsDirectoryInside(path, parent)))
                {
                    paths.Add(path);
                }

                return paths;
            });

        var merged = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        static void AddRequest(Dictionary<string, bool> map, string path, bool includeSubdirectories)
        {
            if (map.TryGetValue(path, out var existing))
            {
                map[path] = existing || includeSubdirectories;
            }
            else
            {
                map[path] = includeSubdirectories;
            }
        }

        static void AddNonRecursiveAncestors(Dictionary<string, bool> map, string path)
        {
            for (var ancestor = Directory.GetParent(path); ancestor is not null; ancestor = ancestor.Parent)
            {
                AddRequest(map, ancestor.FullName, false);
            }
        }

        foreach (var path in existingDirectories)
        {
            AddRequest(merged, path, !FileSystemSafety.IsFileSystemRoot(path));
            AddNonRecursiveAncestors(merged, path);
        }

        foreach (var target in normalizedTargets)
        {
            if (Directory.Exists(target))
            {
                continue;
            }

            foreach (var ancestor in GetWatchDirectories(target))
            {
                AddRequest(merged, ancestor, false);
                AddNonRecursiveAncestors(merged, ancestor);
            }
        }

        return merged
            .Select(pair => (pair.Key, pair.Value))
            .ToArray();
    }

    private static IEnumerable<string> GetProfileFileTargets(ModProfile profile)
    {
        yield return profile.GameInstallPath;
        yield return profile.Mo2OverwritePath;
        yield return profile.ExecutableSourcePath;
        yield return Path.GetDirectoryName(profile.FsgameSourcePath) ?? string.Empty;
        foreach (var mod in profile.Mods)
        {
            yield return mod.SourcePath;
        }
    }

    private static IReadOnlyList<string> GetProfileFsgamePaths(ModProfile profile)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(profile.FsgameSourcePath))
            {
                return [Path.GetFullPath(profile.FsgameSourcePath.Trim())];
            }

            var relativePath = FileLayerPlan.ResolveFsgameLaunchArgument(profile.LaunchArguments) ?? "fsgame.ltx";
            return new[] { profile.GameInstallPath }
                .Concat(profile.Mods.Where(mod => mod.IsEnabled).Select(mod => mod.SourcePath))
                .Append(profile.Mo2OverwritePath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.GetFullPath(Path.Combine(path, relativePath)))
                .ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            return [];
        }
    }

    internal static IReadOnlyList<string> GetWatchDirectories(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return [];
        }

        try
        {
            var fullPath = Path.GetFullPath(target.Trim());
            if (Directory.Exists(fullPath))
            {
                return [fullPath];
            }

            var parent = Directory.GetParent(fullPath);
            while (parent is not null && !Directory.Exists(parent.FullName))
            {
                parent = parent.Parent;
            }

            return parent is not null ? [parent.FullName] : [];
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return [];
        }
    }

    internal static bool ShouldProcessWatcherEvent(
        string? fullPath,
        string? oldFullPath,
        bool isContentChangeOnly,
        IReadOnlySet<string> fsgamePaths,
        IReadOnlyList<string> watchedTargets)
    {
        if (isContentChangeOnly)
        {
            return !string.IsNullOrWhiteSpace(fullPath) && fsgamePaths.Contains(fullPath);
        }

        return IsRelevantWatchPath(fullPath, watchedTargets) ||
               (!string.IsNullOrWhiteSpace(oldFullPath) && IsRelevantWatchPath(oldFullPath, watchedTargets));
    }

    private static bool IsRelevantWatchPath(string? path, IReadOnlyList<string> watchedTargets)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            for (var index = 0; index < watchedTargets.Count; index++)
            {
                var target = watchedTargets[index];
                if (FileSystemSafety.IsDirectoryInside(path, target) ||
                    FileSystemSafety.IsDirectoryInside(target, path))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        return false;
    }

    private void ScheduleWatcherRefresh()
    {
        if (_disposed)
        {
            return;
        }

        if (_hasActiveProfileSession)
        {
            Volatile.Write(ref _pendingWatcherRefreshAfterSession, 1);
            return;
        }

        _profileFileRefresh.Schedule();
    }

    private void ProfileFilesChanged(object sender, FileSystemEventArgs e)
    {
        if (ShouldProcessWatcherEvent(e.FullPath, null, isContentChangeOnly: false, _profileFsgamePaths, _watchedTargets))
        {
            ScheduleWatcherRefresh();
        }
    }

    private void ProfileFilesRenamed(object sender, RenamedEventArgs e)
    {
        if (ShouldProcessWatcherEvent(e.FullPath, e.OldFullPath, isContentChangeOnly: false, _profileFsgamePaths, _watchedTargets))
        {
            ScheduleWatcherRefresh();
        }
    }

    private void ProfileFileChanged(object sender, FileSystemEventArgs e)
    {
        if (ShouldProcessWatcherEvent(e.FullPath, null, isContentChangeOnly: true, _profileFsgamePaths, _watchedTargets))
        {
            ScheduleWatcherRefresh();
        }
    }

    private void ProfileFileWatcherError(object sender, ErrorEventArgs e) => ScheduleWatcherRefresh();

    private async Task RefreshProfileFileStateAsync()
    {
        if (_disposed)
        {
            return;
        }

        (ModProfile Profile, ModProfile Snapshot)[]? snapshots = null;
        CancellationTokenSource? cancellation = null;
        await InvokeOnUiAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (_hasActiveProfileSession)
            {
                Volatile.Write(ref _pendingWatcherRefreshAfterSession, 1);
                return;
            }

            SynchronizeProfileFileWatchers();
            var previous = Interlocked.Exchange(ref _profileFileRefreshCancellation, null);
            cancellation = new CancellationTokenSource();
            _profileFileRefreshCancellation = cancellation;
            previous?.Cancel();
            previous?.Dispose();

            snapshots = Profiles
                .Select(profile => (profile, profile.CreateInspectionSnapshot()))
                .ToArray();
        });

        if (_disposed || snapshots is null || cancellation is null)
        {
            return;
        }

        var token = cancellation.Token;
        try
        {
            var results = await Task.Run(() =>
            {
                var validated = new (ModProfile Profile, ValidationResult Result, DateTime CheckedAtUtc)[snapshots.Length];
                for (var index = 0; index < snapshots.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    validated[index] = (
                        snapshots[index].Profile,
                        ProfileReadinessService.Validate(snapshots[index].Snapshot),
                        DateTime.UtcNow);
                }

                return validated;
            }, token);

            await InvokeOnUiAsync(() =>
            {
                if (_disposed || token.IsCancellationRequested)
                {
                    return;
                }

                foreach (var (profile, result, checkedAtUtc) in results)
                {
                    if (!Profiles.Contains(profile))
                    {
                        continue;
                    }

                    _validationCache[profile] = (result, checkedAtUtc);
                    profile.HasLaunchError = !result.IsValid;
                    profile.LaunchErrorSummary = result.IsValid ? string.Empty : result.Summary;
                }

                RefreshValidation();
                RecalculateModOverlayInfo();
            });
        }
        catch (OperationCanceledException)
        {
            // A newer file-system refresh superseded or cancelled this pass.
        }
    }

    public async Task CleanupAsync()
    {
        _isClosing = true;
        try { await _dataMigrationTask; }
        catch
        {
            // The wizard reports the error; do not overwrite a partially imported store on exit.
            Dispose();
            return;
        }
        await SaveAsync();
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Profiles.CollectionChanged -= ProfilesOnCollectionChanged;
        _settingsStore.RecoveryCompleted -= SettingsStoreOnRecoveryCompleted;
        foreach (var profile in _trackedProfiles.ToArray())
        {
            UntrackProfile(profile);
        }

        lock (_fileWatcherSync)
        {
            foreach (var watcher in _profileFileWatchers)
            {
                DisposeWatcher(watcher);
            }

            _profileFileWatchers.Clear();
            _activeWatchRequestKeys.Clear();
        }

        if (_selectedProfile is not null)
        {
            _selectedProfile.PropertyChanged -= OnSelectedProfilePropertyChanged;
        }

        _autoSave.Dispose();
        _conflictAnalysisDebounce.Dispose();
        _profileFileRefresh.Dispose();
        var profileRefreshCancellation = Interlocked.Exchange(ref _profileFileRefreshCancellation, null);
        profileRefreshCancellation?.Cancel();
        profileRefreshCancellation?.Dispose();
        var conflictCancellation = Interlocked.Exchange(ref _conflictAnalysisCancellation, null);
        conflictCancellation?.Cancel();
        conflictCancellation?.Dispose();
        ResolveModArchiveInstallDestinationChoice(false);
        if (_ownsSharedServices)
        {
            _launchCoordinator.Dispose();
            _settingsStore.Dispose();
            _applicationLogService.Dispose();
        }
        ProfileCreationRequested = null;
        Mo2ImportRequested = null;
        ProfileImportRequested = null;
        ModScanSelectionRequested = null;
        ConflictExplorerRequested = null;
        LauncherUpdateInstallationRequested = null;
        StorageMigrationRequested = null;
        FomodInstallRequested = null;
    }

    private void DisposeWatcher(FileSystemWatcher watcher)
    {
        watcher.Changed -= ProfileFileChanged;
        watcher.Created -= ProfileFilesChanged;
        watcher.Deleted -= ProfileFilesChanged;
        watcher.Renamed -= ProfileFilesRenamed;
        watcher.Error -= ProfileFileWatcherError;
        watcher.Dispose();
    }
}
