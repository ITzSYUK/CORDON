using System.Diagnostics;
using System.Media;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Services;
using StalkerModLauncher.Services.Fomod;

namespace StalkerModLauncher.ViewModels;

public sealed partial class MainViewModel
{
    private readonly HashSet<ModProfile> _profilesAddingMods = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ModProfile> _profilesRemovingMods = new(ReferenceEqualityComparer.Instance);
    private bool _isAddingDroppedMods;

    private void AddMods(ModProfile profile, IEnumerable<(string Path, string? Name)> sources)
    {
        var count = profile.Mods.Count;
        var existingPaths = GetModPaths(profile);
        _profilesAddingMods.Add(profile);
        try
        {
            foreach (var (path, name) in sources)
            {
                if (profile.IsStandalone && profile.Mods.Count >= 1) break;
                var normalized = NormalizeModPath(path);
                if (normalized is not null && !existingPaths.Add(normalized)) continue;
                ModListEditor.Add(profile, path, name);
            }
        }
        finally
        {
            _profilesAddingMods.Remove(profile);
            if (profile.Mods.Count != count)
            {
                ModsOnCollectionChanged(profile.Mods,
                    new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
                        System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
                if (ReferenceEquals(SelectedProfile, profile)) SelectedMod = profile.Mods.LastOrDefault();
            }
        }
    }

    public void AddDroppedMods(IEnumerable<string> paths) => _ = AddDroppedModsAsync(paths);

    internal async Task AddDroppedModsAsync(IEnumerable<string> paths)
    {
        if (_disposed || _isAddingDroppedMods || IsBuilding || !CanEditSelectedProfile || SelectedProfile is not { } profile) return;
        _isAddingDroppedMods = true;
        var pending = new List<(string Path, string? Name)>();
        var existingPaths = GetModPaths(profile);
        void FlushPending()
        {
            var batch = pending.ToArray();
            pending.Clear();
            AddMods(profile, batch);
        }
        try
        {
            foreach (var path in paths.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (_disposed || !Profiles.Contains(profile) || !ReferenceEquals(SelectedProfile, profile) ||
                    profile.IsStandalone && profile.Mods.Count >= 1)
                {
                    break;
                }

                var normalized = NormalizeModPath(path);
                if (normalized is not null && existingPaths.Contains(normalized)) continue;
                if (FomodDetector.TryLocate(path) is not null)
                {
                    FlushPending();
                    if (profile.IsStandalone && profile.Mods.Count >= 1) break;
                    if (!await InstallModPackageAsync(profile, path, fromFolder: true)) break;
                    existingPaths = GetModPaths(profile);
                }
                else
                {
                    pending.Add((path, null));
                    if (normalized is not null) existingPaths.Add(normalized);
                }
            }
            if (!_disposed && Profiles.Contains(profile))
            {
                FlushPending();
                RefreshValidation();
                _ = SaveAsync();
            }
        }
        catch (Exception ex)
        {
            if (!_disposed && Profiles.Contains(profile))
            {
                FlushPending();
            }

            Log(LocalizedText.Format(Strings.Log_ArchiveFailedFormat, ex.Message), LauncherLogLevel.ErrorsOnly);
            _dialogService.ShowError(Strings.Mod_InstallFailed, ex.Message);
        }
        finally
        {
            _isAddingDroppedMods = false;
        }
    }

    private static HashSet<string> GetModPaths(ModProfile profile) => profile.Mods
        .Select(mod => NormalizeModPath(mod.SourcePath))
        .OfType<string>()
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string? NormalizeModPath(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return null; }
    }

    public void MoveMod(ModEntry source, ModEntry target)
    {
        if (!CanEditSelectedProfile ||
            SelectedProfile is null ||
            !ModListEditor.Move(SelectedProfile, source, target))
        {
            return;
        }

        ModListEditor.SetGroup([source], target.GroupName);
        ModListEditor.PruneCollapsedGroups(SelectedProfile);
        SelectedMod = source;
        CreateFilteredModsView();
        RaiseCommandStates();
    }

    public void MoveModToEnd(ModEntry source)
    {
        MoveModsToEnd([source]);
    }

    public void MoveModToInsertionIndex(ModEntry source, int insertionIndex)
    {
        MoveModsToInsertionIndex([source], insertionIndex);
    }

    public void MoveModsToInsertionIndex(
        IReadOnlyList<ModEntry> sources,
        int insertionIndex,
        string? targetGroupName = null,
        bool preserveGroups = false)
    {
        if (!CanEditSelectedProfile ||
            SelectedProfile is null ||
            sources.Count == 0)
        {
            return;
        }

        var profile = SelectedProfile;
        var moved = false;
        var regrouped = false;
        if (!RunModReorder(profile, () =>
            {
                moved = ModListEditor.MoveManyToInsertionIndex(profile, sources, insertionIndex);
                regrouped = !preserveGroups && ModListEditor.SetGroup(sources, targetGroupName ?? string.Empty);
                return moved || regrouped;
            }))
        {
            return;
        }

        CompleteModReorder(profile, sources[^1], moved);
    }

    private bool RunModReorder(ModProfile profile, Func<bool> reorder)
    {
        _profilesReorderingMods.Add(profile);
        try
        {
            return reorder();
        }
        finally
        {
            _profilesReorderingMods.Remove(profile);
        }
    }

    private void CompleteModReorder(
        ModProfile profile,
        ModEntry? selectedMod,
        bool affectsOverlay)
    {
        ModListEditor.PruneCollapsedGroups(profile);
        RefreshFilteredModsView();

        if (selectedMod is not null &&
            profile.Mods.Contains(selectedMod) &&
            selectedMod.IsVisibleInModList &&
            !selectedMod.IsGroupCollapsed)
        {
            SelectedMod = selectedMod;
        }
        else
        {
            ClearHiddenOrCollapsedSelection(profile);
        }

        _validationCache.Remove(profile);
        _automaticExecutableRefreshTimes[profile] = DateTime.UtcNow;
        RefreshAutomaticExecutableSelection(profile, Strings.Log_ReasonModListChanged);
        if (affectsOverlay)
        {
            RecalculateModOverlayInfo();
        }

        RefreshValidation();
        _autoSave.Schedule();
        RaiseCommandStates();
    }

    public void MoveModsToStart(IReadOnlyList<ModEntry> sources)
    {
        MoveModsToBoundary(sources, moveToEnd: false, preserveGroups: false);
    }

    public void MoveModsToEnd(IReadOnlyList<ModEntry> sources)
    {
        MoveModsToBoundary(sources, moveToEnd: true, preserveGroups: false);
    }

    public void MoveModsWithinGroupToBoundary(IReadOnlyList<ModEntry> sources, bool moveToEnd)
    {
        if (SelectedProfile is null || sources.Count == 0)
        {
            return;
        }

        var groupName = sources[0].GroupName;
        var groupMods = GetModGroupMods(groupName);
        if (groupName.Length == 0 || groupMods.Count == 0 ||
            sources.Any(mod => !mod.GroupName.Equals(groupName, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var insertionIndex = SelectedProfile.Mods.IndexOf(moveToEnd ? groupMods[^1] : groupMods[0]);
        MoveModsToInsertionIndex(
            sources,
            moveToEnd ? insertionIndex + 1 : insertionIndex,
            preserveGroups: true);
    }

    public void MoveModGroupToStart(string groupName) =>
        MoveModsToBoundary(GetModGroupMods(groupName), moveToEnd: false, preserveGroups: true);

    public void MoveModGroupToEnd(string groupName) =>
        MoveModsToBoundary(GetModGroupMods(groupName), moveToEnd: true, preserveGroups: true);

    public bool CanMoveModGroupByOffset(string groupName, int offset)
    {
        if (!CanEditSelectedProfile || SelectedProfile is null || offset is not (-1 or 1))
        {
            return false;
        }

        return TryGetModGroupBlockMove(SelectedProfile, groupName, offset, out _, out _);
    }

    public void MoveModGroupByOffset(string groupName, int offset)
    {
        if (!CanEditSelectedProfile || SelectedProfile is null || offset is not (-1 or 1))
        {
            return;
        }

        if (!TryGetModGroupBlockMove(SelectedProfile, groupName, offset, out var groupMods, out var insertionIndex))
        {
            return;
        }

        MoveModsToInsertionIndex(
            groupMods,
            insertionIndex,
            preserveGroups: true);
    }

    private static bool TryGetModGroupBlockMove(
        ModProfile profile,
        string groupName,
        int offset,
        out IReadOnlyList<ModEntry> groupMods,
        out int insertionIndex)
    {
        groupMods = [];
        insertionIndex = -1;
        if (string.IsNullOrWhiteSpace(groupName))
        {
            return false;
        }

        ModListEditor.UpdateViewGroupKeys(profile);
        var blocks = new List<(ModGroupKey Key, int StartIndex, int EndIndex)>();
        for (var index = 0; index < profile.Mods.Count; index++)
        {
            var key = profile.Mods[index].ViewGroupKey;
            if (blocks.Count > 0 && blocks[^1].Key == key)
            {
                var last = blocks[^1];
                blocks[^1] = (last.Key, last.StartIndex, index);
            }
            else
            {
                blocks.Add((key, index, index));
            }
        }

        var sourceIndex = blocks.FindIndex(block =>
            block.Key.IsGroup && block.Key.Name.Equals(groupName, StringComparison.OrdinalIgnoreCase));
        var targetIndex = sourceIndex + offset;
        if (sourceIndex < 0 || targetIndex < 0 || targetIndex >= blocks.Count)
        {
            return false;
        }

        var targetBlock = blocks[targetIndex];
        insertionIndex = offset < 0 ? targetBlock.StartIndex : targetBlock.EndIndex + 1;
        groupMods = profile.Mods
            .Where(mod => mod.GroupName.Equals(groupName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return groupMods.Count > 0;
    }

    private void MoveModsToBoundary(IReadOnlyList<ModEntry> sources, bool moveToEnd, bool preserveGroups)
    {
        if (!CanEditSelectedProfile || SelectedProfile is null || sources.Count == 0)
        {
            return;
        }

        var profile = SelectedProfile;
        var moved = false;
        var regrouped = false;
        if (!RunModReorder(profile, () =>
            {
                moved = moveToEnd
                    ? ModListEditor.MoveManyToEnd(profile, sources)
                    : ModListEditor.MoveManyToStart(profile, sources);
                regrouped = !preserveGroups && ModListEditor.SetGroup(sources, string.Empty);
                return moved || regrouped;
            }))
        {
            return;
        }

        CompleteModReorder(profile, sources[^1], moved);
    }

    public IReadOnlyList<string> GetModGroupNames() => SelectedProfile is null
        ? []
        : ModListEditor.GetGroupNames(SelectedProfile);

    public IReadOnlyList<ModEntry> GetModGroupMods(string groupName) => SelectedProfile?.Mods
        .Where(mod => mod.GroupName.Equals(groupName, StringComparison.OrdinalIgnoreCase))
        .ToArray() ?? [];

    public void SetModGroupEnabled(string groupName, bool enabled)
    {
        if (!CanEditSelectedProfile || SelectedProfile is null || string.IsNullOrWhiteSpace(groupName))
        {
            return;
        }

        var profile = SelectedProfile;
        var mods = GetModGroupMods(groupName).Where(mod => mod.IsEnabled != enabled).ToArray();
        if (mods.Length == 0)
        {
            return;
        }

        _profilesTogglingMods.Add(profile);
        try
        {
            foreach (var mod in mods)
            {
                mod.IsEnabled = enabled;
            }
        }
        finally
        {
            _profilesTogglingMods.Remove(profile);
        }

        UpdateGroupHeaderCounts(profile);
        _validationCache.Remove(profile);
        SynchronizeProfileFileWatchers();
        _automaticExecutableRefreshTimes[profile] = DateTime.UtcNow;
        RefreshAutomaticExecutableSelection(profile, Strings.Log_ReasonModPriorityChanged);
        RecalculateModOverlayInfo();
        RefreshValidation();
        _autoSave.Schedule();
    }

    public void SetSelectedModsEnabled(IReadOnlyList<ModEntry> mods, bool enabled)
    {
        if (!CanEditSelectedProfile || SelectedProfile is null || mods.Count == 0)
        {
            return;
        }

        var profile = SelectedProfile;
        var targets = mods.Where(mod => profile.Mods.Contains(mod) && mod.IsEnabled != enabled).ToArray();
        if (targets.Length == 0)
        {
            return;
        }

        _profilesTogglingMods.Add(profile);
        try
        {
            foreach (var mod in targets)
            {
                mod.IsEnabled = enabled;
            }
        }
        finally
        {
            _profilesTogglingMods.Remove(profile);
        }

        UpdateGroupHeaderCounts(profile);
        _validationCache.Remove(profile);
        SynchronizeProfileFileWatchers();
        _automaticExecutableRefreshTimes[profile] = DateTime.UtcNow;
        RefreshAutomaticExecutableSelection(profile, Strings.Log_ReasonModPriorityChanged);
        RecalculateModOverlayInfo();
        RefreshValidation();
        _autoSave.Schedule();
    }

    public bool CreateModGroup(IReadOnlyList<ModEntry> mods, string groupName)
    {
        if (!CanEditSelectedProfile || SelectedProfile is null)
        {
            return false;
        }

        var profile = SelectedProfile;
        var originalOrder = profile.Mods.ToArray();
        if (!RunModReorder(profile, () => ModListEditor.CreateGroup(profile, mods, groupName)))
        {
            return false;
        }

        var orderChanged = !profile.Mods.SequenceEqual(originalOrder);
        CompleteModReorder(profile, mods.LastOrDefault(profile.Mods.Contains) ?? SelectedMod ?? profile.Mods[0], orderChanged);
        return true;
    }

    public bool RenameModGroup(string oldName, string newName)
    {
        if (!CanEditSelectedProfile || SelectedProfile is null)
        {
            return false;
        }

        var profile = SelectedProfile;
        if (!RunModReorder(profile, () => ModListEditor.RenameGroup(profile, oldName, newName)))
        {
            return false;
        }

        RefreshFilteredModsView();
        _autoSave.Schedule();
        return true;
    }

    public void DeleteModGroup(string groupName)
    {
        if (!CanEditSelectedProfile || SelectedProfile is null)
        {
            return;
        }

        var profile = SelectedProfile;
        if (!RunModReorder(profile, () => ModListEditor.DeleteGroup(profile, groupName)))
        {
            return;
        }

        RefreshFilteredModsView();
        _autoSave.Schedule();
    }

    public void MoveModsToGroup(IReadOnlyList<ModEntry> mods, string groupName)
    {
        if (!CanEditSelectedProfile || SelectedProfile is null || mods.Count == 0)
        {
            return;
        }

        var profile = SelectedProfile;
        if (!RunModReorder(profile, () => ModListEditor.MoveToGroup(profile, mods, groupName)))
        {
            return;
        }

        CompleteModReorder(profile, mods[^1], affectsOverlay: true);
    }

    public bool IsModGroupCollapsed(string groupName) => SelectedProfile?.CollapsedModGroups.Any(
        name => name.Equals(groupName, StringComparison.OrdinalIgnoreCase)) == true;

    public void SetModGroupCollapsed(string groupName, bool collapsed)
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(groupName))
        {
            return;
        }

        var groups = SelectedProfile.CollapsedModGroups
            .Where(name => !name.Equals(groupName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (collapsed)
        {
            groups.Add(groupName);
        }

        SelectedProfile.CollapsedModGroups = groups;
        RefreshFilteredModsView(refresh: true);
        _autoSave.Schedule();
    }

    public void SetAllModGroupsCollapsed(bool collapsed)
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var target = collapsed ? GetModGroupNames().ToList() : [];
        if (new HashSet<string>(SelectedProfile.CollapsedModGroups, StringComparer.OrdinalIgnoreCase).SetEquals(target))
        {
            return;
        }

        SelectedProfile.CollapsedModGroups = target;
        RefreshFilteredModsView(refresh: true);
        _autoSave.Schedule();
    }

    private async Task ScanForModsAsync()
    {
        if (!CanEditSelectedProfile || SelectedProfile is not { IsStandalone: false } targetProfile)
        {
            return;
        }

        var folder = DialogService.PickFolder(Strings.Mod_ScanPickFolder);
        if (folder is null)
        {
            return;
        }

        try
        {
            IsBuilding = true;
            BuildProgressText = Strings.Mod_Scanning;
            RaiseCommandStates();
            var discovered = await ModScannerService.ScanFolderAsync(folder);

            if (discovered.Count == 0)
            {
                Log(Strings.Log_NoModsFound);
                _dialogService.ShowError(Strings.Mod_NotFoundTitle, Strings.Mod_NotFound);
                return;
            }

            var selectableMods = discovered.Select(SelectableMod.FromDiscovered).ToList();
            IReadOnlyList<SelectableMod>? selected;

            if (IsPdaInterfaceEnabled && ModScanSelectionRequested is not null)
            {
                var request = new ModScanSelectionEventArgs(selectableMods);
                ModScanSelectionRequested.Invoke(this, request);
                selected = await request.Completion;
            }
            else
            {
                var window = new Views.ScanResultsWindow();
                foreach (var mod in selectableMods)
                {
                    window.Mods.Add(mod);
                }

                selected = window.ShowDialog() == true
                    ? window.GetSelectedMods()
                    : null;
            }

            if (selected is not null)
            {
                Log(LocalizedText.Format(Strings.Log_ScanResultsFormat, selectableMods.Count, selected.Count));
                if (selected.Count == 0)
                {
                    Log(Strings.Log_NoModsSelected);
                    return;
                }

                if (_disposed ||
                    !Profiles.Contains(targetProfile) ||
                    targetProfile.IsStandalone ||
                    targetProfile.IsRunning ||
                    targetProfile.IsPreparing ||
                    targetProfile.SettingsLoadError.Length > 0)
                {
                    return;
                }

                var previousCount = targetProfile.Mods.Count;
                AddMods(targetProfile, selected.Select(mod => (mod.Path, (string?)mod.Name)));
                var added = targetProfile.Mods.Count - previousCount;

                RefreshValidation();
                _ = SaveAsync();
                Log(LocalizedText.Format(Strings.Log_ModsAddedFromScanFormat, added));
            }
        }
        catch (Exception ex)
        {
            Log(LocalizedText.Format(Strings.Log_ScanFailedFormat, ex.Message), LauncherLogLevel.ErrorsOnly);
            _dialogService.ShowError(Strings.Mod_ScanFailed, ex.Message);
        }
        finally
        {
            IsBuilding = false;
            BuildProgressText = string.Empty;
            RaiseCommandStates();
        }
    }

    private async Task AddModAsync()
    {
        if (!CanAddMod()) return;
        var selected = DialogService.PickFolder(Strings.Creation_PickMod);
        if (selected is not null) await AddModFolderAsync(selected);
    }

    internal async Task AddModFolderAsync(string selected)
    {
        if (SelectedProfile is not { } profile || !CanAddMod()) return;
        try
        {
            if (!Directory.Exists(selected))
                throw new DirectoryNotFoundException(LocalizedText.Format(Strings.Error_ModFolderNotFoundFormat, selected));
            if (FomodDetector.TryLocate(selected) is not null)
            {
                await InstallModPackageAsync(profile, selected, fromFolder: true);
                return;
            }
            SelectedMod = ModListEditor.Add(profile, selected);
            RefreshValidation();
            Log(LocalizedText.Format(Strings.Log_ModAddedFormat, selected));
            _ = SaveAsync();
        }
        catch (Exception ex)
        {
            Log(LocalizedText.Format(Strings.Log_ArchiveFailedFormat, ex.Message), LauncherLogLevel.ErrorsOnly);
            _dialogService.ShowError(Strings.Mod_InstallFailed, ex.Message);
        }
    }

    private async Task InstallModArchiveAsync()
    {
        if (SelectedProfile is not { } profile || !CanInstallModArchive())
        {
            return;
        }

        var archivePath = DialogService.PickFile(
            Strings.Mod_PickArchive,
            Strings.Mod_ArchiveFilter);
        if (archivePath is null)
        {
            return;
        }

        await InstallModPackageAsync(profile, archivePath, fromFolder: false);
    }

    private async Task<bool> InstallModPackageAsync(ModProfile profile, string sourcePath, bool fromFolder)
    {
        ModArchiveInstallDestination? destination = null;
        try
        {
            IsBuilding = true;
            IsInstallingModArchive = true;
            IsModArchiveInstallCompleted = false;
            IsModArchiveInstallProgressIndeterminate = true;
            ModArchiveInstallProgress = 0;
            var sourceName = Path.GetFileName(Path.TrimEndingDirectorySeparator(sourcePath));
            ModArchiveInstallProgressText = LocalizedText.Format(Strings.Mod_PreparingFormat, sourceName);
            BuildProgressText = ModArchiveInstallProgressText;
            RaiseCommandStates();

            var installRoot = string.IsNullOrWhiteSpace(profile.ModInstallPath)
                ? _paths.GetDefaultModInstallPath(profile.GameInstallPath)
                : profile.ModInstallPath;
            profile.ModInstallPath = ValidateModInstallPath(profile, installRoot);

            destination = fromFolder
                ? ModArchiveInstaller.PlanFomodFolderInstall(sourcePath, profile.ModInstallPath)
                : ModArchiveInstaller.PlanInstall(sourcePath, profile.ModInstallPath);
            if (destination.RequiresConfirmation && !await ConfirmModArchiveInstallDestinationAsync(destination))
            {
                Log(LocalizedText.Format(Strings.Log_ArchiveCancelledFormat, destination.PackagePath));
                return false;
            }

            IsInstallingModArchive = true;
            IsModArchiveInstallProgressIndeterminate = true;

            var progressTimer = Stopwatch.StartNew();
            var progress = new Progress<ModArchiveInstallProgress>(value =>
                UpdateModArchiveInstallProgress(value, sourceName, progressTimer.Elapsed));
            var result = fromFolder
                ? await ModArchiveInstaller.InstallFomodFolderAsync(
                    sourcePath, profile.ModInstallPath, progress,
                    fomodChooser: request => ChooseFomodOptions(request, profile),
                    packageDirectoryName: destination.PackageDirectoryName)
                : await ModArchiveInstaller.InstallAsync(
                    sourcePath, profile.ModInstallPath, destination.PackageDirectoryName, progress,
                    fomodChooser: request => ChooseFomodOptions(request, profile));
            var installedMod = ModListEditor.Add(profile, result.ModPath, result.ModName);

            if (ReferenceEquals(SelectedProfile, profile))
            {
                SelectedMod = installedMod;
                if (profile.IsStandalone)
                {
                    AutoDetectStandaloneExecutable();
                }

                RefreshValidation();
            }

            await SaveAsync();
            Log(LocalizedText.Format(Strings.Log_ArchiveInstalledFormat, sourcePath, result.ModPath));
            if (result.FomodApplied)
            {
                Log(LocalizedText.Format(Strings.Log_FomodAppliedFormat, result.FomodModuleName, result.FileCount));
            }

            var databaseNote = result.DatabaseArchivesRelocated
                ? Environment.NewLine + Strings.Mod_DatabaseNote
                : string.Empty;
            var details = LocalizedText.Format(Strings.Mod_FileCountFormat, result.FileCount, databaseNote);
            SystemSounds.Asterisk.Play();
            IsInstallingModArchive = false;
            InstalledModArchiveName = result.ModName;
            InstalledModArchivePath = result.ModPath;
            InstalledModArchiveDetails = details;
            IsModArchiveInstallCompleted = true;
            return true;
        }
        catch (OperationCanceledException)
        {
            Log(LocalizedText.Format(Strings.Log_ArchiveCancelledFormat, destination?.PackagePath ?? sourcePath));
            return false;
        }
        catch (Exception ex)
        {
            Log(LocalizedText.Format(Strings.Log_ArchiveFailedFormat, ex.Message), LauncherLogLevel.ErrorsOnly);
            _dialogService.ShowError(Strings.Mod_InstallFailed, ex.Message);
            return false;
        }
        finally
        {
            IsBuilding = false;
            IsInstallingModArchive = false;
            IsModArchiveInstallProgressIndeterminate = false;
            IsModArchiveInstallDestinationConflict = false;
            _modArchiveInstallDestinationChoice = null;
            ModArchiveInstallProgress = 0;
            ModArchiveInstallProgressText = string.Empty;
            BuildProgressText = string.Empty;
            RaiseCommandStates();
        }
    }

    private void UpdateModArchiveInstallProgress(
        ModArchiveInstallProgress progress,
        string archiveFileName,
        TimeSpan elapsed)
    {
        switch (progress.Stage)
        {
            case ModArchiveInstallStage.Inspecting:
                IsModArchiveInstallProgressIndeterminate = true;
                ModArchiveInstallProgress = 0;
                ModArchiveInstallProgressText = LocalizedText.Format(Strings.Mod_AnalyzingFormat, archiveFileName);
                break;

            case ModArchiveInstallStage.Extracting when progress.TotalBytes is > 0:
                IsModArchiveInstallProgressIndeterminate = false;
                ModArchiveInstallProgress = Math.Clamp(
                    progress.ExtractedBytes * 100d / progress.TotalBytes.Value,
                    0,
                    100);
                var remainingText = FormatArchiveInstallRemainingTime(progress, elapsed);
                ModArchiveInstallProgressText = LocalizedText.Format(
                    Strings.Mod_ExtractingPercentFormat,
                    archiveFileName,
                    ModArchiveInstallProgress,
                    WorkspaceStatus.FormatSize(progress.ExtractedBytes),
                    WorkspaceStatus.FormatSize(progress.TotalBytes.Value),
                    remainingText);
                break;

            case ModArchiveInstallStage.Extracting:
                IsModArchiveInstallProgressIndeterminate = true;
                ModArchiveInstallProgressText = LocalizedText.Format(
                    Strings.Mod_ExtractingSizeFormat,
                    archiveFileName,
                    WorkspaceStatus.FormatSize(progress.ExtractedBytes));
                break;

            case ModArchiveInstallStage.Finalizing:
                IsModArchiveInstallProgressIndeterminate = false;
                ModArchiveInstallProgress = 100;
                ModArchiveInstallProgressText = LocalizedText.Format(Strings.Mod_FinalizingFormat, archiveFileName);
                break;

            case ModArchiveInstallStage.Copying:
                IsModArchiveInstallProgressIndeterminate = true;
                ModArchiveInstallProgressText = LocalizedText.Format(Strings.Fomod_CopyingFormat, archiveFileName);
                break;
        }

        BuildProgressText = ModArchiveInstallProgressText;
    }

    public event EventHandler<FomodInstallerViewModel>? FomodInstallRequested;

    private FomodSelector.Selection? ChooseFomodOptions(FomodChoiceRequest request, ModProfile profile)
    {
        var app = App.Current;
        if (app is null)
        {
            throw new InvalidOperationException(Strings.Fomod_Title);
        }

        var wizard = app.Dispatcher.Invoke(() =>
        {
            var layerPlan = new Lazy<FileLayerPlan>(() => FileLayerPlan.CreateForProfile(
                profile.GameInstallPath, profile, _profileManager.GetProfileFolderPath(profile)!));
            string FileState(string path)
            {
                var relative = FomodMaterializer.NormalizeRelative(path);
                FileSystemSafety.EnsureRelativePath(relative, Strings.Safety_LayerFile);
                if (layerPlan.Value.FindFinalFile(relative) is not null) return "Active";
                return profile.Mods.Where(mod => !mod.IsEnabled).Any(mod =>
                    File.Exists(FileSystemSafety.ResolvePathInside(mod.SourcePath, relative, Strings.Safety_LayerFile))) ? "Inactive" : "Missing";
            }

            var viewModel = new FomodInstallerViewModel(request.Module, request.PackageRoot, FileState);
            if (!viewModel.HasChoices)
            {
                viewModel.InstallCommand.Execute(null);
            }
            else if (IsPdaInterfaceEnabled && FomodInstallRequested is not null)
            {
                FomodInstallRequested.Invoke(this, viewModel);
            }
            else
            {
                var window = new Views.FomodInstallerWindow(viewModel)
                {
                    Owner = app.Windows.OfType<System.Windows.Window>().FirstOrDefault(window => window.IsActive) ?? app.MainWindow
                };
                window.ShowDialog();
            }
            return viewModel;
        });
        return wizard.Completion.GetAwaiter().GetResult();
    }

    private async Task<bool> ConfirmModArchiveInstallDestinationAsync(ModArchiveInstallDestination destination)
    {
        IsInstallingModArchive = false;
        IsModArchiveInstallProgressIndeterminate = false;
        ModArchiveInstallDestinationConflictText = LocalizedText.Format(Strings.Mod_FolderExistsFormat, destination.ModName);
        ModArchiveInstallDestinationConflictAction = destination.PackagePath;
        IsModArchiveInstallDestinationConflict = true;
        var choice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _modArchiveInstallDestinationChoice = choice;
        try
        {
            return await choice.Task;
        }
        finally
        {
            IsModArchiveInstallDestinationConflict = false;
            _modArchiveInstallDestinationChoice = null;
        }
    }

    private void ResolveModArchiveInstallDestinationChoice(bool continueInstallation)
    {
        _modArchiveInstallDestinationChoice?.TrySetResult(continueInstallation);
    }

    private static string FormatArchiveInstallRemainingTime(
        ModArchiveInstallProgress progress,
        TimeSpan elapsed)
    {
        if (progress.TotalBytes is not > 0 ||
            progress.ExtractedBytes <= 0 ||
            progress.ExtractedBytes >= progress.TotalBytes.Value ||
            elapsed.TotalSeconds < 0.8)
        {
            return Strings.Common_EstimatingTime;
        }

        var remainingSeconds = elapsed.TotalSeconds *
                               (progress.TotalBytes.Value - progress.ExtractedBytes) /
                               progress.ExtractedBytes;
        if (!double.IsFinite(remainingSeconds) || remainingSeconds < 0)
        {
            return Strings.Common_EstimatingTime;
        }

        var remaining = TimeSpan.FromSeconds(Math.Min(remainingSeconds, TimeSpan.FromDays(99).TotalSeconds));
        if (remaining.TotalHours >= 1)
        {
            return LocalizedText.Format(Strings.Common_RemainingHoursFormat, (int)remaining.TotalHours, remaining.Minutes);
        }

        if (remaining.TotalMinutes >= 1)
        {
            return LocalizedText.Format(Strings.Common_RemainingMinutesFormat, (int)remaining.TotalMinutes, remaining.Seconds);
        }

        return LocalizedText.Format(Strings.Common_RemainingSecondsFormat, Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds)));
    }

    private bool CanInstallModArchive() => !IsBuilding && CanAddMod();

    private static string ValidateModInstallPath(ModProfile profile, string installRoot)
    {
        var fullInstallRoot = Path.GetFullPath(installRoot);
        if (!string.IsNullOrWhiteSpace(profile.GameInstallPath) &&
            FileSystemSafety.IsDirectoryInside(fullInstallRoot, profile.GameInstallPath))
        {
            throw new InvalidOperationException(Strings.Mod_FolderInsideGame);
        }

        if (!string.IsNullOrWhiteSpace(profile.WorkspacePath) &&
            (FileSystemSafety.IsDirectoryInside(fullInstallRoot, profile.WorkspacePath) ||
             FileSystemSafety.IsDirectoryInside(profile.WorkspacePath, fullInstallRoot)))
        {
            throw new InvalidOperationException(Strings.Mod_FolderOverlapsWorkspace);
        }

        if (profile.Mods.Any(mod =>
                !string.IsNullOrWhiteSpace(mod.SourcePath) &&
                FileSystemSafety.IsDirectoryInside(fullInstallRoot, mod.SourcePath)))
        {
            throw new InvalidOperationException(Strings.Mod_FolderInsideOtherMod);
        }

        return fullInstallRoot;
    }

    private void BrowseExecutable()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var initialPath = Directory.Exists(SelectedMod?.SourcePath) ? SelectedMod.SourcePath
            : !string.IsNullOrWhiteSpace(SelectedProfile.GameInstallPath) ? SelectedProfile.GameInstallPath
            : _lastBrowsedGamePath;
        var selected = DialogService.PickExecutable(Strings.Dialog_SelectLaunchExecutable, initialPath);
        if (selected is null)
        {
            return;
        }

        var selection = TryGetExecutableSelection(selected);
        if (selection is null)
        {
            _dialogService.ShowError(
                Strings.Dialog_InvalidExecutable,
                Strings.Dialog_ExecutableOutsideSources);
            return;
        }

        SelectedProfile.ExecutableRelativePath = selection.RelativePath;
        SelectedProfile.ExecutableSourcePath = !SelectedProfile.IsStandalone && selection.PinsSource
            ? selection.SourceRootPath
            : string.Empty;
        Log(!SelectedProfile.IsStandalone && selection.PinsSource
            ? LocalizedText.Format(Strings.Log_ExecutableSelectedSourceFormat, selection.RelativePath, selection.SourceName)
            : LocalizedText.Format(Strings.Log_ExecutableSelectedFormat, selection.RelativePath));
        RefreshValidation();
        _ = SaveAsync();
    }

    private void AutoDetectStandaloneExecutable()
    {
        var modRoot = SelectedProfile?.Mods
            .FirstOrDefault(m => m.IsEnabled && Directory.Exists(m.SourcePath))
            ?.SourcePath;

        if (modRoot is null)
        {
            return;
        }

        var currentExe = SelectedProfile!.ExecutableRelativePath;
        if (!string.IsNullOrWhiteSpace(currentExe) && File.Exists(Path.Combine(modRoot, currentExe)))
        {
            return;
        }

        var found = LaunchExecutableDetector.DetectBest(
            [new LaunchExecutableSearchRoot(modRoot, Strings.Profile_Standalone, 1, IsBaseGameRoot: true)],
            currentExe);

        if (found is null)
        {
            return;
        }

        SelectedProfile.ExecutableRelativePath = found.RelativePath;
        SelectedProfile.ExecutableSourcePath = string.Empty;
        Log(LocalizedText.Format(Strings.Log_StandaloneExeDetectedFormat, found.RelativePath));
    }

    public void RemoveMods(IReadOnlyList<ModEntry> mods)
    {
        if (!CanEditSelectedProfile || SelectedProfile is null || mods.Count == 0)
        {
            return;
        }

        var removed = RemoveModsCore(SelectedProfile, mods);
        if (removed > 0)
        {
            Log(LocalizedText.Format(Strings.Log_ModsRemovedFormat, removed));
            _ = SaveAsync();
        }
    }

    private void RemoveMod()
    {
        if (!CanEditSelectedProfile || SelectedProfile is null || SelectedMod is null)
        {
            return;
        }

        var removed = SelectedMod;
        if (RemoveModsCore(SelectedProfile, [removed]) > 0)
        {
            Log(LocalizedText.Format(Strings.Log_ModRemovedFormat, removed.Name));
            _ = SaveAsync();
        }
    }

    private int RemoveModsCore(ModProfile profile, IReadOnlyList<ModEntry> mods)
    {
        var removed = 0;
        _profilesRemovingMods.Add(profile);
        try
        {
            removed = ModListEditor.Remove(profile, mods);
        }
        finally
        {
            _profilesRemovingMods.Remove(profile);
            if (removed > 0)
            {
                ClearHiddenOrCollapsedSelection(profile);
                ModsOnCollectionChanged(profile.Mods,
                    new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
                        System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
            }
        }

        return removed;
    }

    private void MoveSelectedMod(int direction)
    {
        if (SelectedMod is not null)
        {
            MoveModByStep(SelectedMod, direction);
        }
    }

    private bool CanMoveSelectedMod(int direction)
    {
        return CanMoveModByStep(SelectedMod, direction);
    }

    private void RemoveInlineMod(ModEntry? mod)
    {
        if (mod is not null)
        {
            RemoveMods([mod]);
        }
    }

    private void MoveInlineMod(ModEntry? mod, int direction)
    {
        if (mod is not null)
        {
            MoveModByStep(mod, direction);
        }
    }

    private bool CanMoveInlineMod(ModEntry? mod, int direction)
    {
        return CanMoveModByStep(mod, direction);
    }

    private bool CanMoveModByStep(ModEntry? mod, int direction)
    {
        return CanEditSelectedProfile &&
               SelectedProfile is not null &&
               mod is not null &&
               TryGetStepMoveTarget(SelectedProfile, [mod], direction, out _, out _);
    }

    private void MoveModByStep(ModEntry mod, int direction)
    {
        MoveModsByStep([mod], direction);
    }

    public bool MoveModsByStep(IReadOnlyList<ModEntry> sources, int direction)
    {
        if (!CanEditSelectedProfile ||
            SelectedProfile is null ||
            sources.Count == 0)
        {
            return false;
        }

        var selectedSet = sources.Where(SelectedProfile.Mods.Contains).ToHashSet();
        var orderedSources = SelectedProfile.Mods.Where(selectedSet.Contains).ToArray();
        if (orderedSources.Length == 0 ||
            !TryGetStepMoveTarget(SelectedProfile, orderedSources, direction, out var insertionIndex, out var targetGroupName))
        {
            return false;
        }

        MoveModsToInsertionIndex(orderedSources, insertionIndex, targetGroupName, preserveGroups: false);
        return true;
    }

    private bool TryGetStepMoveTarget(
        ModProfile profile,
        IReadOnlyList<ModEntry> orderedSources,
        int direction,
        out int insertionIndex,
        out string targetGroupName)
    {
        insertionIndex = -1;
        targetGroupName = string.Empty;
        if (direction is not (-1 or 1) ||
            orderedSources.Count == 0 ||
            orderedSources.Any(mod => mod.IsGroupCollapsed))
        {
            return false;
        }

        var selectedSet = orderedSources.ToHashSet();
        var anchor = direction < 0 ? orderedSources[0] : orderedSources[^1];
        var currentIndex = profile.Mods.IndexOf(anchor);
        if (currentIndex < 0)
        {
            return false;
        }

        var filterActive = !string.IsNullOrWhiteSpace(ModSearchText) || SelectedModFilter != ModListFilter.All;
        if (filterActive)
        {
            for (var index = currentIndex + direction; index >= 0 && index < profile.Mods.Count; index += direction)
            {
                var candidate = profile.Mods[index];
                if (selectedSet.Contains(candidate) || !candidate.IsVisibleInModList)
                {
                    continue;
                }

                targetGroupName = candidate.GroupName;
                insertionIndex = direction < 0 ? index : index + 1;
                return true;
            }

            return false;
        }

        var neighborIndex = currentIndex + direction;
        while (neighborIndex >= 0 && neighborIndex < profile.Mods.Count && selectedSet.Contains(profile.Mods[neighborIndex]))
        {
            neighborIndex += direction;
        }

        if (neighborIndex < 0 || neighborIndex >= profile.Mods.Count)
        {
            return false;
        }

        var neighbor = profile.Mods[neighborIndex];
        if (neighbor.IsGroupCollapsed && neighbor.ViewGroupKey.IsGroup && neighbor.ViewGroupKey != anchor.ViewGroupKey)
        {
            var collapsedKey = neighbor.ViewGroupKey;
            var boundaryIndex = neighborIndex;
            while (boundaryIndex + direction >= 0 &&
                   boundaryIndex + direction < profile.Mods.Count &&
                   profile.Mods[boundaryIndex + direction].ViewGroupKey == collapsedKey)
            {
                boundaryIndex += direction;
            }

            targetGroupName = string.Empty;
            insertionIndex = direction < 0 ? boundaryIndex : boundaryIndex + 1;
            return true;
        }

        targetGroupName = neighbor.GroupName;
        insertionIndex = direction < 0 ? neighborIndex : neighborIndex + 1;
        return true;
    }

    private void OpenInlineModFolder(ModEntry? mod)
    {
        if (mod is null)
        {
            return;
        }

        try
        {
            DialogService.OpenFolder(mod.SourcePath);
        }
        catch (Exception ex)
        {
            Log(LocalizedText.Format(Strings.Log_OpenModFolderFailedFormat, ex.Message), LauncherLogLevel.ErrorsOnly);
        }
    }

    private bool CanAddMod()
    {
        if (IsBuilding || !CanEditSelectedProfile || SelectedProfile is null)
        {
            return false;
        }

        return !SelectedProfile.IsStandalone || SelectedProfile.Mods.Count < 1;
    }

    private void OpenSelectedModFolder()
    {
        if (SelectedMod is null)
        {
            return;
        }

        try
        {
            DialogService.OpenFolder(SelectedMod.SourcePath);
        }
        catch (Exception ex)
        {
            Log(LocalizedText.Format(Strings.Log_OpenModFolderFailedFormat, ex.Message), LauncherLogLevel.ErrorsOnly);
        }
    }
}
