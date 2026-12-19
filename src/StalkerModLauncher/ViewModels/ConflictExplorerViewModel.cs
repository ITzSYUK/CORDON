using System.Globalization;
using System.Windows.Input;
using StalkerModLauncher.Infrastructure;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Services;

namespace StalkerModLauncher.ViewModels;

public sealed class ConflictExplorerViewModel : ObservableObject, IDisposable
{
    private readonly ModProfile _profile;
    private readonly ModConflictAnalyzer _conflictAnalyzer;
    private readonly DialogService _dialogService;
    private readonly Func<Task> _persistAsync;
    private readonly Action _changed;
    private CancellationTokenSource? _refreshCancellation;
    private CancellationTokenSource? _searchDebounceCancellation;
    private ModEntry? _selectedMod;
    private string _searchText = string.Empty;
    private FinalFileFilter _finalFileFilter;
    private string _summary = Strings.Conflict_Analyzing;
    private bool _isBusy;
    private bool _isDisposed;
    private int _selectedTabIndex;
    private IReadOnlyList<ConflictFileEntry> _winningFiles = [];
    private IReadOnlyList<ConflictFileEntry> _losingFiles = [];
    private IReadOnlyList<ConflictFileEntry> _uniqueFiles = [];
    private IReadOnlyList<FinalFileEntry> _finalFiles = [];
    private IReadOnlyList<FinalFileEntry> _visibleFinalFiles = [];

    public ConflictExplorerViewModel(
        ModProfile profile,
        ModEntry? selectedMod,
        ModConflictAnalyzer conflictAnalyzer,
        DialogService dialogService,
        Func<Task> persistAsync,
        Action changed)
    {
        _profile = profile;
        _selectedMod = selectedMod ?? profile.Mods.FirstOrDefault();
        _selectedTabIndex = _selectedMod is null ? 1 : 0;
        _conflictAnalyzer = conflictAnalyzer;
        _dialogService = dialogService;
        _persistAsync = persistAsync;
        _changed = changed;

        ToggleFileCommand = new RelayCommand(
            parameter => _ = ToggleFileAsync(parameter as ConflictFileEntry),
            parameter => parameter is ConflictFileEntry { CanExclude: true } && !IsBusy);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        SelectTabCommand = new RelayCommand(SelectTab);
        _ = RefreshAsync();
    }

    public string ProfileName => _profile.Name;
    public IReadOnlyList<ModEntry> Mods => _profile.Mods.OrderBy(mod => mod.Order).ToArray();
    public IReadOnlyList<FinalFileFilterOption> FinalFileFilters { get; } =
    [
        new(FinalFileFilter.All, Strings.Conflict_FilterAll),
        new(FinalFileFilter.Conflicts, Strings.Conflict_FilterConflicts),
        new(FinalFileFilter.Binaries, Strings.ModFilter_Binaries),
        new(FinalFileFilter.Configuration, Strings.Conflict_FilterConfiguration)
    ];

    public IReadOnlyList<ConflictFileEntry> WinningFiles
    {
        get => _winningFiles;
        private set => SetProperty(ref _winningFiles, value);
    }

    public IReadOnlyList<ConflictFileEntry> LosingFiles
    {
        get => _losingFiles;
        private set => SetProperty(ref _losingFiles, value);
    }

    public IReadOnlyList<ConflictFileEntry> UniqueFiles
    {
        get => _uniqueFiles;
        private set => SetProperty(ref _uniqueFiles, value);
    }

    public IReadOnlyList<FinalFileEntry> FinalFiles
    {
        get => _finalFiles;
        private set => SetProperty(ref _finalFiles, value);
    }

    public IReadOnlyList<FinalFileEntry> VisibleFinalFiles
    {
        get => _visibleFinalFiles;
        private set => SetProperty(ref _visibleFinalFiles, value);
    }

    public ModEntry? SelectedMod
    {
        get => _selectedMod;
        set
        {
            if (SetProperty(ref _selectedMod, value))
            {
                _ = RefreshAsync();
                OnPropertyChanged(nameof(HasSelectedMod));
            }
        }
    }

    public bool HasSelectedMod => SelectedMod is not null;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                ScheduleFinalFileFilter();
            }
        }
    }

    public FinalFileFilter SelectedFinalFileFilter
    {
        get => _finalFileFilter;
        set
        {
            if (SetProperty(ref _finalFileFilter, value))
            {
                ApplyFinalFileFilter();
            }
        }
    }

    public string Summary
    {
        get => _summary;
        private set => SetProperty(ref _summary, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommand.RaiseCanExecuteChanged();
                ToggleFileCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (SetProperty(ref _selectedTabIndex, value))
            {
                OnPropertyChanged(nameof(IsModConflictsTab));
                OnPropertyChanged(nameof(IsFinalTreeTab));
            }
        }
    }

    public bool IsModConflictsTab => SelectedTabIndex == 0;

    public bool IsFinalTreeTab => SelectedTabIndex == 1;

    public RelayCommand ToggleFileCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public ICommand SelectTabCommand { get; }

    private void SelectTab(object? parameter)
    {
        var index = parameter switch
        {
            int value => value,
            string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => SelectedTabIndex
        };
        if (index is 0 or 1)
        {
            SelectedTabIndex = index;
        }
    }

    public async Task RefreshAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _refreshCancellation, cancellation);
        var cancellationToken = cancellation.Token;
        if (previous is not null)
        {
            try
            {
                await previous.CancelAsync();
            }
            finally
            {
                previous.Dispose();
            }
        }

        if (_isDisposed || _refreshCancellation != cancellation || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            IsBusy = true;
            Summary = Strings.Conflict_Analyzing;
            var workspace = string.IsNullOrWhiteSpace(_profile.WorkspacePath)
                ? Path.Combine(AppPaths.Current.TempDirectory, "analysis", _profile.Id)
                : _profile.WorkspacePath;
            var profileSnapshot = _profile.CreateInspectionSnapshot();
            var finalTreeTask = Task.Run(() =>
            {
                var plan = FileLayerPlan.CreateForFileAnalysis(profileSnapshot.GameInstallPath, profileSnapshot, workspace);
                var executable = ProfileLaunchPlanResolver.ResolveLayeredExecutable(profileSnapshot, plan, cancellationToken);
                return FileLayerExplorerService.BuildFinalTreeAsync(plan, workspace, executable, cancellationToken);
            }, cancellationToken);
            var conflictTask = AnalyzeSelectedModAsync(cancellationToken);
            await Task.WhenAll(finalTreeTask, conflictTask);

            cancellationToken.ThrowIfCancellationRequested();
            if (_isDisposed || _refreshCancellation != cancellation) return;
            FinalFiles = await finalTreeTask;

            PopulateModFiles(await conflictTask);
            ApplyFinalFileFilter();
            Summary = LocalizedText.Format(Strings.Conflict_SummaryFormat, FinalFiles.Count, FinalFiles.Count(file => file.HasConflict));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_isDisposed && _refreshCancellation == cancellation)
                Summary = LocalizedText.Format(Strings.Conflict_AnalysisFailedFormat, ex.Message);
        }
        finally
        {
            if (!_isDisposed && _refreshCancellation == cancellation)
                IsBusy = false;
        }
    }

    private async Task<SelectedModAnalysis?> AnalyzeSelectedModAsync(CancellationToken cancellationToken)
    {
        if (SelectedMod is null || !Directory.Exists(SelectedMod.SourcePath))
        {
            return null;
        }

        var selected = SelectedMod;
        var inputs = _profile.Mods
            .OrderBy(mod => mod.Order)
            .Select(mod => new ModConflictInput(
                mod.Id,
                mod.Name,
                mod.SourcePath,
                mod.IsEnabled || ReferenceEquals(mod, selected),
                ReferenceEquals(mod, selected) ? [] : mod.ExcludedFiles))
            .ToArray();
        var states = await _conflictAnalyzer.AnalyzeAsync(inputs, cancellationToken);
        var state = states.GetValueOrDefault(selected.Id);
        var files = await Task.Run(
            () => Directory.EnumerateFiles(selected.SourcePath, "*", SafeEnumerationOptions)
                .Select(path => Path.GetRelativePath(selected.SourcePath, path))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            cancellationToken);
        return new SelectedModAnalysis(selected, state, files);
    }

    private void PopulateModFiles(SelectedModAnalysis? analysis)
    {
        var winning = new List<ConflictFileEntry>();
        var losing = new List<ConflictFileEntry>();
        var unique = new List<ConflictFileEntry>();
        if (analysis is null)
        {
            WinningFiles = winning;
            LosingFiles = losing;
            UniqueFiles = unique;
            return;
        }

        var conflicts = analysis.State?.Files.ToDictionary(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, ModConflictFileState>(StringComparer.OrdinalIgnoreCase);
        var excludedFiles = analysis.Mod.ExcludedFiles.Count > 0
            ? analysis.Mod.ExcludedFiles
                .Select(FileSystemSafety.NormalizeRelativePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        foreach (var relativePath in analysis.Files)
        {
            var isExcluded = excludedFiles is not null && excludedFiles.Contains(FileSystemSafety.NormalizeRelativePath(relativePath));
            if (!conflicts.TryGetValue(relativePath, out var conflict))
            {
                unique.Add(new ConflictFileEntry(relativePath, Strings.Conflict_UniqueFile, "—", false, isExcluded));
                continue;
            }

            if (conflict.LowerPriorityModNames.Count > 0)
            {
                winning.Add(new ConflictFileEntry(
                    relativePath,
                    Strings.Conflict_Winning,
                    string.Join(", ", conflict.LowerPriorityModNames),
                    true,
                    isExcluded));
            }

            if (conflict.HigherPriorityModNames.Count > 0)
            {
                losing.Add(new ConflictFileEntry(
                    relativePath,
                    Strings.Conflict_Losing,
                    string.Join(", ", conflict.HigherPriorityModNames),
                    true,
                    isExcluded));
            }
        }

        WinningFiles = winning;
        LosingFiles = losing;
        UniqueFiles = unique;
    }

    private async Task ToggleFileAsync(ConflictFileEntry? file)
    {
        if (file is null || SelectedMod is null || !file.CanExclude)
        {
            return;
        }

        var mod = SelectedMod;
        var wasExcluded = mod.ExcludedFiles.Contains(file.RelativePath, StringComparer.OrdinalIgnoreCase);
        if (wasExcluded)
        {
            mod.ExcludedFiles.RemoveAll(path => path.Equals(file.RelativePath, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            mod.ExcludedFiles.Add(file.RelativePath);
        }

        try
        {
            await _persistAsync();
            _changed();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            if (wasExcluded)
            {
                mod.ExcludedFiles.Add(file.RelativePath);
            }
            else
            {
                mod.ExcludedFiles.RemoveAll(path => path.Equals(file.RelativePath, StringComparison.OrdinalIgnoreCase));
            }

            _dialogService.ShowError(Strings.Conflict_ChangeFailed, ex.Message);
        }
    }

    private void ScheduleFinalFileFilter()
    {
        if (FinalFiles.Count <= 2000)
        {
            ApplyFinalFileFilter();
            return;
        }

        _ = DebounceFinalFileFilterAsync();
    }

    private async Task DebounceFinalFileFilterAsync()
    {
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _searchDebounceCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();
        try
        {
            await Task.Delay(120, cancellation.Token);
            var files = FinalFiles;
            var search = SearchText.Trim();
            var filter = SelectedFinalFileFilter;
            var visible = await Task.Run(() => FilterFinalFiles(files, search, filter, cancellation.Token), cancellation.Token);
            if (!_isDisposed && _searchDebounceCancellation == cancellation && !cancellation.IsCancellationRequested)
            {
                VisibleFinalFiles = visible;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ApplyFinalFileFilter()
    {
        var previous = Interlocked.Exchange(ref _searchDebounceCancellation, null);
        previous?.Cancel();
        previous?.Dispose();
        VisibleFinalFiles = FilterFinalFiles(FinalFiles, SearchText.Trim(), SelectedFinalFileFilter, CancellationToken.None);
    }

    private static FinalFileEntry[] FilterFinalFiles(
        IReadOnlyList<FinalFileEntry> finalFiles,
        string search,
        FinalFileFilter selectedFilter,
        CancellationToken cancellationToken)
    {
        var matches = new List<FinalFileEntry>();
        foreach (var file in finalFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (search.Length > 0 &&
                !file.RelativePath.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                !file.FinalProvider.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var include = selectedFilter switch
            {
                FinalFileFilter.Conflicts => file.HasConflict,
                FinalFileFilter.Binaries => file.IsBinary,
                FinalFileFilter.Configuration => file.IsConfiguration,
                _ => true
            };
            if (include)
            {
                matches.Add(file);
            }
        }

        return matches.ToArray();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        var debounce = Interlocked.Exchange(ref _searchDebounceCancellation, null);
        debounce?.Cancel();
        debounce?.Dispose();
        var cancellation = Interlocked.Exchange(ref _refreshCancellation, null);
        cancellation?.Cancel();
        cancellation?.Dispose();
    }

    private static EnumerationOptions SafeEnumerationOptions { get; } = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private sealed record SelectedModAnalysis(ModEntry Mod, ModConflictState? State, IReadOnlyList<string> Files);
}

public sealed record ConflictFileEntry(
    string RelativePath,
    string Status,
    string OtherMods,
    bool CanExclude,
    bool IsExcluded)
{
    public string ActionText => IsExcluded ? Strings.Conflict_Restore : Strings.Conflict_Exclude;
}

public enum FinalFileFilter
{
    All,
    Conflicts,
    Binaries,
    Configuration
}

public sealed record FinalFileFilterOption(FinalFileFilter Value, string Name);
