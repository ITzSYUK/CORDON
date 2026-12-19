using StalkerModLauncher.Models;

namespace StalkerModLauncher.Services;

public sealed class ModConflictAnalyzer
{
    private readonly EnumerationOptions _enumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public Task<IReadOnlyDictionary<string, ModConflictState>> AnalyzeAsync(
        IReadOnlyList<ModConflictInput> mods,
        CancellationToken cancellationToken = default)
    {
        return AnalyzeAsync(mods, null, cancellationToken);
    }

    public Task<IReadOnlyDictionary<string, ModConflictState>> AnalyzeAsync(
        FileLayerPlan plan,
        string? launchExecutableRelativePath,
        string? launchExecutableSourcePath,
        CancellationToken cancellationToken = default)
    {
        var mods = plan.Mods
            .Select(ModConflictInput.FromLayer)
            .ToArray();
        return AnalyzeAsync(mods, launchExecutableRelativePath, launchExecutableSourcePath, cancellationToken);
    }

    public Task<IReadOnlyDictionary<string, ModConflictState>> AnalyzeAsync(
        IReadOnlyList<ModConflictInput> mods,
        string? launchExecutableRelativePath,
        CancellationToken cancellationToken = default)
    {
        return AnalyzeAsync(mods, launchExecutableRelativePath, launchExecutableSourcePath: null, cancellationToken);
    }

    public Task<IReadOnlyDictionary<string, ModConflictState>> AnalyzeAsync(
        IReadOnlyList<ModConflictInput> mods,
        string? launchExecutableRelativePath,
        string? launchExecutableSourcePath,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyDictionary<string, ModConflictState>>(
            () => Analyze(mods, launchExecutableRelativePath, launchExecutableSourcePath, cancellationToken),
            cancellationToken);
    }

    private Dictionary<string, ModConflictState> Analyze(
        IReadOnlyList<ModConflictInput> mods,
        string? launchExecutableRelativePath,
        string? launchExecutableSourcePath,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, ModConflictState>(mods.Count, StringComparer.OrdinalIgnoreCase);
        var enabledMods = new List<ModConflictInput>(mods.Count);
        var hasExplicitOrder = false;
        foreach (var mod in mods)
        {
            if (!mod.IsEnabled)
            {
                result[mod.Id] = ModConflictState.Disabled;
                continue;
            }

            if (mod.Order.HasValue)
            {
                hasExplicitOrder = true;
            }

            enabledMods.Add(mod);
        }

        if (hasExplicitOrder && enabledMods.Count > 1)
        {
            enabledMods.Sort(static (left, right) => (left.Order ?? 0).CompareTo(right.Order ?? 0));
        }

        var fileCache = new Dictionary<string, HashSet<string>>(enabledMods.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var mod in enabledMods)
        {
            if (string.IsNullOrWhiteSpace(mod.SourcePath))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var files = ReadModFiles(mod.SourcePath, cancellationToken);
            if (mod.ExcludedFiles.Count > 0)
            {
                foreach (var excluded in mod.ExcludedFiles)
                {
                    files.Remove(FileSystemSafety.NormalizeRelativePath(excluded));
                }
            }

            fileCache[mod.Id] = files;
        }

        var normalizedExecutable = FileSystemSafety.NormalizeRelativePath(launchExecutableRelativePath);
        var executableProviderId = string.IsNullOrEmpty(normalizedExecutable)
            ? null
            : string.IsNullOrWhiteSpace(launchExecutableSourcePath)
                ? enabledMods
                    .LastOrDefault(mod => fileCache.GetValueOrDefault(mod.Id)?.Contains(normalizedExecutable) == true)
                    ?.Id
                : FindPinnedExecutableProvider(enabledMods, launchExecutableSourcePath, normalizedExecutable);

        var providersByPath = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < enabledMods.Count; index++)
        {
            if (!fileCache.TryGetValue(enabledMods[index].Id, out var files))
            {
                continue;
            }

            foreach (var relativePath in files)
            {
                if (!providersByPath.TryGetValue(relativePath, out var providers))
                {
                    providers = [];
                    providersByPath.Add(relativePath, providers);
                }

                providers.Add(index);
            }
        }

        var providerDetails = new Dictionary<string, (string[] Ids, string[] Names)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relativePath, providers) in providersByPath)
        {
            if (providers.Count <= 1)
            {
                continue;
            }

            var ids = new string[providers.Count];
            var names = new string[providers.Count];
            for (var p = 0; p < providers.Count; p++)
            {
                var providerMod = enabledMods[providers[p]];
                ids[p] = providerMod.Id;
                names[p] = providerMod.Name;
            }

            providerDetails.Add(relativePath, (ids, names));
        }

        for (var index = 0; index < enabledMods.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var mod = enabledMods[index];
            var currentFiles = fileCache.GetValueOrDefault(mod.Id);
            if (currentFiles is null)
            {
                result[mod.Id] = ModConflictState.Disabled;
                continue;
            }

            var conflictingPaths = new List<string>();
            var hasWinningUniqueFile = currentFiles.Count == 0;
            foreach (var relativePath in currentFiles)
            {
                var providers = providersByPath[relativePath];
                if (providers.Count == 1)
                {
                    hasWinningUniqueFile = true;
                    continue;
                }

                conflictingPaths.Add(relativePath);
                if (providers[^1] <= index)
                {
                    hasWinningUniqueFile = true;
                }
            }

            if (conflictingPaths.Count > 1)
            {
                conflictingPaths.Sort(StringComparer.OrdinalIgnoreCase);
            }

            var conflicts = new List<ModConflictFileState>(conflictingPaths.Count);
            var overwrittenCount = 0;
            var overwrittenByCount = 0;
            var overwrittenCfgCount = 0;
            var overwrittenBinCount = 0;
            var overwrittenByCfgCount = 0;
            var overwrittenByBinCount = 0;
            var overwrittenModNames = new List<string>();
            var overwrittenModNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var overwrittenByModNames = new List<string>();
            var overwrittenByModNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var relatedIds = new List<string>();
            var relatedIdSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var relativePath in conflictingPaths)
            {
                var providers = providersByPath[relativePath];
                var finalProvider = providers[^1];
                var position = providers.BinarySearch(index);
                var (ids, names) = providerDetails[relativePath];
                var lowerIds = new ArraySegment<string>(ids, 0, position);
                var lowerNames = new ArraySegment<string>(names, 0, position);
                var higherIds = new ArraySegment<string>(ids, position + 1, ids.Length - position - 1);
                var higherNames = new ArraySegment<string>(names, position + 1, names.Length - position - 1);
                conflicts.Add(new ModConflictFileState(
                    relativePath,
                    lowerIds,
                    lowerNames,
                    higherIds,
                    higherNames,
                    enabledMods[finalProvider].Id,
                    enabledMods[finalProvider].Name));

                var isConfig = IsConfigurationFile(relativePath);
                var isBinary = !isConfig && IsBinaryFile(relativePath);
                if (lowerIds.Count > 0)
                {
                    overwrittenCount++;
                    if (isConfig) overwrittenCfgCount++;
                    else if (isBinary) overwrittenBinCount++;
                    foreach (var lowerName in lowerNames)
                    {
                        if (overwrittenModNameSet.Add(lowerName)) overwrittenModNames.Add(lowerName);
                    }

                    foreach (var lowerId in lowerIds)
                    {
                        if (relatedIdSet.Add(lowerId)) relatedIds.Add(lowerId);
                    }
                }

                if (higherIds.Count > 0)
                {
                    overwrittenByCount++;
                    if (isConfig) overwrittenByCfgCount++;
                    else if (isBinary) overwrittenByBinCount++;
                    foreach (var higherName in higherNames)
                    {
                        if (overwrittenByModNameSet.Add(higherName)) overwrittenByModNames.Add(higherName);
                    }

                    foreach (var higherId in higherIds)
                    {
                        if (relatedIdSet.Add(higherId)) relatedIds.Add(higherId);
                    }
                }
            }

            var isRedundant = !hasWinningUniqueFile && currentFiles.Count > 0;
            var conflictKind = isRedundant
                ? ModConflictKind.Redundant
                : (overwrittenCount > 0, overwrittenByCount > 0) switch
                {
                    (true, true) => ModConflictKind.Mixed,
                    (true, false) => ModConflictKind.Overwrite,
                    (false, true) => ModConflictKind.Overwritten,
                    _ => ModConflictKind.None
                };

            result[mod.Id] = new ModConflictState(
                conflictKind,
                overwrittenCount > 0,
                overwrittenCount,
                overwrittenModNames,
                overwrittenByCount,
                overwrittenByModNames,
                relatedIds,
                conflicts,
                string.Equals(mod.Id, executableProviderId, StringComparison.OrdinalIgnoreCase),
                overwrittenCfgCount,
                overwrittenBinCount,
                overwrittenByCfgCount,
                overwrittenByBinCount);
        }

        return result;
    }

    private static string[] DistinctProviderNames(IEnumerable<string> names)
    {
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? FindPinnedExecutableProvider(
        IReadOnlyList<ModConflictInput> mods,
        string launchExecutableSourcePath,
        string normalizedExecutable)
    {
        if (string.IsNullOrWhiteSpace(normalizedExecutable))
        {
            return null;
        }

        var pinnedRoot = Path.GetFullPath(launchExecutableSourcePath);
        return mods
            .Where(mod => mod.IsEnabled && Directory.Exists(mod.SourcePath))
            .FirstOrDefault(mod =>
            {
                if (!FileSystemSafety.IsSameDirectory(mod.SourcePath, pinnedRoot))
                {
                    return false;
                }

                try
                {
                    var candidatePath = FileSystemSafety.ResolvePathInside(
                        mod.SourcePath,
                        normalizedExecutable,
                        Resources.Strings.Safety_PinnedExecutable);
                    return File.Exists(candidatePath);
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            })
            ?.Id;
    }

    private static bool IsConfigurationFile(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() is ".ltx" or ".xml" or ".ini" or ".cfg" or ".script";
    }

    private static bool IsBinaryFile(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".dll";
    }

    private HashSet<string> ReadModFiles(string modPath, CancellationToken cancellationToken)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in Directory.EnumerateFiles(modPath, "*", _enumerationOptions))
            {
                cancellationToken.ThrowIfCancellationRequested();
                files.Add(Path.GetRelativePath(modPath, file));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // An inaccessible mod is handled by profile validation; conflict analysis stays best-effort.
        }

        return files;
    }

}

public sealed record ModConflictInput(
    string Id,
    string Name,
    string SourcePath,
    bool IsEnabled,
    IReadOnlyList<string> ExcludedFiles,
    int? Order = null)
{
    public static ModConflictInput FromMod(ModEntry mod)
    {
        return new ModConflictInput(mod.Id, mod.Name, mod.SourcePath, mod.IsEnabled, mod.ExcludedFiles, mod.Order);
    }

    public static ModConflictInput FromLayer(FileLayer layer)
    {
        return new ModConflictInput(
            layer.Id,
            layer.Name,
            layer.RootPath,
            IsEnabled: true,
            layer.Mod?.ExcludedFiles ?? [],
            layer.Order);
    }
}

public sealed record ModConflictState(
    ModConflictKind ConflictKind,
    bool HasOverlapsAbove,
    int OverwrittenFileCount,
    IReadOnlyList<string> OverwrittenModNames,
    int OverwrittenByFileCount,
    IReadOnlyList<string> OverwrittenByModNames,
    IReadOnlyList<string> RelatedModIds,
    IReadOnlyList<ModConflictFileState> Files,
    bool ProvidesLaunchExecutable,
    int OverwrittenConfigurationCount,
    int OverwrittenBinaryCount,
    int OverwrittenByConfigurationCount,
    int OverwrittenByBinaryCount)
{
    public static ModConflictState Disabled { get; } = new(
        ModConflictKind.Disabled,
        false,
        0,
        [],
        0,
        [],
        [],
        [],
        false,
        0,
        0,
        0,
        0);
}

public sealed record ModConflictFileState(
    string RelativePath,
    IReadOnlyList<string> LowerPriorityModIds,
    IReadOnlyList<string> LowerPriorityModNames,
    IReadOnlyList<string> HigherPriorityModIds,
    IReadOnlyList<string> HigherPriorityModNames,
    string FinalProviderId,
    string FinalProviderName);
