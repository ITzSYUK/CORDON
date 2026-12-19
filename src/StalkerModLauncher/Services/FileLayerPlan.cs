using System.Text.RegularExpressions;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public sealed partial class FileLayerPlan
{
    private readonly FileLayer[] _sourceLayers;
    private string _automaticFsgameRelativePath = "fsgame.ltx";
    private bool _useWorkspaceFsgameSearch;

    private FileLayerPlan(IReadOnlyList<FileLayer> layers)
    {
        Layers = layers;
        BaseGame = layers.Single(layer => layer.Kind == FileLayerKind.BaseGame);
        UserData = layers.Single(layer => layer.Kind == FileLayerKind.UserData);
        Mods = layers
            .Where(layer => layer.Kind == FileLayerKind.Mod)
            .OrderBy(layer => layer.Order)
            .ToArray();
        _sourceLayers = [BaseGame, .. Mods];
    }

    public IReadOnlyList<FileLayer> Layers { get; }

    public FileLayer BaseGame { get; }

    public IReadOnlyList<FileLayer> Mods { get; }

    public FileLayer UserData { get; }
    public string GameDataRoot { get; private set; } = string.Empty;
    public bool UsesSharedGameData { get; private init; }
    internal bool UsesAnomalyAppDataAlias { get; private set; }
    internal ProfileFsgameSource? ManualFsgameSource { get; private set; }
    internal bool UsesFsgameLaunchArgument { get; private set; }
    internal string FsgameLaunchRelativePath => _automaticFsgameRelativePath;

    internal FileLayerPlan WithSnapshot(ModProfile snapshot)
    {
        var snapshotModsById = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in snapshot.Mods)
        {
            if (!string.IsNullOrEmpty(mod.Id))
            {
                snapshotModsById.TryAdd(mod.Id, mod);
            }
        }
        var clonedLayers = Layers
            .Select(layer =>
            {
                if (layer.Mod is null)
                {
                    return layer;
                }

                var modSnapshot = snapshotModsById.GetValueOrDefault(layer.Mod.Id) ?? new ModEntry
                {
                    Id = layer.Mod.Id,
                    Name = layer.Mod.Name,
                    SourcePath = layer.Mod.SourcePath,
                    Order = layer.Mod.Order,
                    IsEnabled = layer.Mod.IsEnabled,
                    ExcludedFiles = [.. layer.Mod.ExcludedFiles]
                };
                return layer with { Mod = modSnapshot };
            })
            .ToArray();

        return new FileLayerPlan(clonedLayers)
        {
            _automaticFsgameRelativePath = _automaticFsgameRelativePath,
            _useWorkspaceFsgameSearch = _useWorkspaceFsgameSearch,
            GameDataRoot = GameDataRoot,
            UsesSharedGameData = UsesSharedGameData,
            UsesAnomalyAppDataAlias = UsesAnomalyAppDataAlias,
            ManualFsgameSource = ManualFsgameSource,
            UsesFsgameLaunchArgument = UsesFsgameLaunchArgument
        };
    }

    public IReadOnlyList<FileLayer> SourceLayers => _sourceLayers;

    public IReadOnlyList<LaunchExecutableSearchRoot> CreateExecutableRoots()
    {
        return SourceLayers
            .Select(layer => new LaunchExecutableSearchRoot(
                layer.RootPath,
                GetDisplayName(layer),
                layer.Order,
                IsBaseGameRoot: layer.Kind == FileLayerKind.BaseGame,
                Mod: layer.Mod))
            .ToArray();
    }

    public FileLayerFile? FindFinalFile(string relativePath)
    {
        FileSystemSafety.EnsureRelativePath(relativePath, Strings.Safety_LayerFile);
        var normalizedRelativePath = NormalizeRelativePath(relativePath);
        for (var i = _sourceLayers.Length - 1; i >= 0; i--)
        {
            var layer = _sourceLayers[i];
            if (IsExcludedNormalized(layer.Mod, normalizedRelativePath))
            {
                continue;
            }

            var candidate = Path.Combine(layer.RootPath, normalizedRelativePath);
            if (File.Exists(candidate))
            {
                return new FileLayerFile(candidate, normalizedRelativePath, GetDisplayName(layer), layer);
            }
        }

        return null;
    }

    internal ProfileFsgameSource? FindFsgameSource()
    {
        if (ManualFsgameSource is not null)
        {
            return ManualFsgameSource;
        }

        return FindFinalFsgameSource(SourceLayers, _automaticFsgameRelativePath,
            _useWorkspaceFsgameSearch && !UsesFsgameLaunchArgument, UsesAnomalyAppDataAlias);
    }

    internal static ProfileFsgameSource? ResolveFsgameSource(ModProfile profile)
    {
        var relativePath = ResolveFsgameLaunchArgument(profile.LaunchArguments);
        var manualSource = ResolveManualFsgameSource(profile);
        if (manualSource is not null)
        {
            return manualSource;
        }

        var layers = CreateSourceLayers(profile.GameInstallPath, profile);
        var searchNested = relativePath is null && profile.LaunchBackendKind == LaunchBackendKind.LinkedWorkspace;
        return FindFinalFsgameSource(layers, relativePath ?? "fsgame.ltx", searchNested,
            searchNested && UsesAnomalyLauncher(profile.GameInstallPath, layers, profile.ExecutableRelativePath));
    }

    public IReadOnlyList<FileLayerFile> FindAllProviders(string relativePath) =>
        FindProviders(SourceLayers, relativePath).ToArray();

    private static IEnumerable<FileLayerFile> FindProviders(IEnumerable<FileLayer> layers, string relativePath)
    {
        FileSystemSafety.EnsureRelativePath(relativePath, Strings.Safety_LayerFile);
        return layers
            .Where(layer => Directory.Exists(layer.RootPath))
            .Where(layer => !IsExcluded(layer, relativePath))
            .Select(layer => new FileLayerFile(
                Path.Combine(layer.RootPath, relativePath),
                relativePath,
                GetDisplayName(layer),
                layer))
            .Where(source => File.Exists(source.FullPath));
    }

    public IReadOnlyList<FileLayerExecutableCandidate> GetExecutableCandidates(CancellationToken cancellationToken = default)
    {
        var candidates = new List<FileLayerExecutableCandidate>();
        foreach (var layer in SourceLayers.Where(layer => Directory.Exists(layer.RootPath)))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(layer.RootPath, "*.exe", SafeEnumerationOptions);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = Path.GetRelativePath(layer.RootPath, file);
                if (IsExcluded(layer, relativePath))
                {
                    continue;
                }

                candidates.Add(new FileLayerExecutableCandidate(
                    file,
                    relativePath,
                    GetDisplayName(layer),
                    layer));
            }
        }

        return candidates
            .OrderBy(candidate => candidate.Layer.Order)
            .ThenBy(candidate => candidate.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<FileLayerOverwrite> GetAllOverwrittenFiles(CancellationToken cancellationToken = default)
    {
        var currentProviders = new Dictionary<string, FileLayerFile>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(BaseGame.RootPath))
        {
            foreach (var baseFile in EnumerateLayerFiles(BaseGame, cancellationToken))
            {
                currentProviders[baseFile.RelativePath] = baseFile;
            }
        }

        var allOverwrites = new List<FileLayerOverwrite>();
        var modFiles = new List<FileLayerFile>();
        var modOverwrites = new List<FileLayerOverwrite>();
        foreach (var layer in Mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(layer.RootPath))
            {
                continue;
            }

            modFiles.Clear();
            modOverwrites.Clear();
            foreach (var replacingFile in EnumerateLayerFiles(layer, cancellationToken))
            {
                modFiles.Add(replacingFile);
                if (currentProviders.TryGetValue(replacingFile.RelativePath, out var replacedFile))
                {
                    modOverwrites.Add(new FileLayerOverwrite(replacingFile.RelativePath, replacedFile, replacingFile));
                }
            }

            foreach (var replacingFile in modFiles)
            {
                currentProviders[replacingFile.RelativePath] = replacingFile;
            }

            if (modOverwrites.Count > 1)
            {
                modOverwrites.Sort(static (left, right) =>
                    StringComparer.OrdinalIgnoreCase.Compare(left.RelativePath, right.RelativePath));
            }

            allOverwrites.AddRange(modOverwrites);
        }

        return allOverwrites.ToArray();
    }

    public IReadOnlyList<FileLayerOverwrite> GetOverwrittenFiles(FileLayer replacingLayer, CancellationToken cancellationToken = default)
    {
        if (replacingLayer.Kind is not FileLayerKind.Mod)
        {
            return [];
        }

        var previousFiles = new Dictionary<string, FileLayerFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in SourceLayers
                     .TakeWhile(layer => !ReferenceEquals(layer, replacingLayer))
                     .Where(layer => Directory.Exists(layer.RootPath)))
        {
            foreach (var file in EnumerateLayerFiles(layer, cancellationToken))
            {
                previousFiles[file.RelativePath] = file;
            }
        }

        var overwrites = new List<FileLayerOverwrite>();
        foreach (var replacingFile in EnumerateLayerFiles(replacingLayer, cancellationToken))
        {
            if (previousFiles.TryGetValue(replacingFile.RelativePath, out var replacedFile))
            {
                overwrites.Add(new FileLayerOverwrite(replacingFile.RelativePath, replacedFile, replacingFile));
            }
        }

        return overwrites
            .OrderBy(overwrite => overwrite.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<FileLayerOverwrite> GetOverwrittenFiles(ModEntry mod, CancellationToken cancellationToken = default)
    {
        var layer = Mods.FirstOrDefault(layer => ReferenceEquals(layer.Mod, mod) || layer.Id == mod.Id);
        return layer is null ? [] : GetOverwrittenFiles(layer, cancellationToken);
    }

    public static string GetDisplayName(FileLayer layer)
    {
        return layer.Kind switch
        {
            FileLayerKind.BaseGame => Strings.Layer_BaseGame,
            FileLayerKind.Mod => LocalizedText.Format(Strings.Layer_ModFormat, layer.Name),
            FileLayerKind.UserData => Strings.Layer_ProfileData,
            _ => layer.Name
        };
    }

    public static FileLayerPlan CreateForProfile(string gamePath, ModProfile profile, string workspaceRoot)
    {
        var plan = CreateForFileAnalysis(gamePath, profile, workspaceRoot);
        plan._useWorkspaceFsgameSearch = profile.LaunchBackendKind == LaunchBackendKind.LinkedWorkspace;
        plan.UsesAnomalyAppDataAlias = UsesAnomalyLauncher(gamePath, plan.SourceLayers, profile.ExecutableRelativePath);
        plan.ManualFsgameSource = ResolveManualFsgameSource(profile);
        if (ResolveFsgameLaunchArgument(profile.LaunchArguments) is { } relativePath)
        {
            plan._automaticFsgameRelativePath = relativePath;
            plan.UsesFsgameLaunchArgument = true;
        }

        var launchArgumentSource = plan.UsesFsgameLaunchArgument
            ? plan.FindFsgameSource() ?? throw new FileNotFoundException(
                LocalizedText.Format(Strings.Ready_FsltxMissingFormat, plan._automaticFsgameRelativePath))
            : null;
        plan.GameDataRoot = ProfileDataPathResolver.GetGameDataRoot(
            profile,
            workspaceRoot,
            gamePath,
            launchArgumentSource?.FullPath);
        if (plan.UsesAnomalyAppDataAlias && plan.FindFsgameSource() is { } fsgame &&
            AnomalyAppDataAlias.IsAppDataPath(fsgame.RelativePath))
            throw new InvalidOperationException(Strings.Error_AnomalyFsgameInAppData);
        return plan;
    }

    private static bool UsesAnomalyLauncher(string gamePath, IEnumerable<FileLayer> layers, string executablePath)
    {
        var executable = FindProviders(layers, executablePath).LastOrDefault();
        return executable is not null &&
               (AnomalyLauncherLocator.IsLauncherExecutable(executable.FullPath) ||
                AnomalyLauncherLocator.IsBaseGameLauncher(gamePath, executable.FullPath));
    }

    internal static FileLayerPlan CreateForFileAnalysis(string gamePath, ModProfile profile, string workspaceRoot)
    {
        if (profile.IsStandalone)
        {
            throw new InvalidOperationException(Strings.Error_StandaloneLayerPlanUnsupported);
        }

        var paths = AppPaths.Current;
        foreach (var source in new[] { gamePath }.Concat(profile.Mods.Where(mod => mod.IsEnabled).Select(mod => mod.SourcePath)))
            paths.ValidateSourceDirectory(source);
        if (!string.IsNullOrWhiteSpace(profile.Mo2OverwritePath)) paths.ValidateSourceDirectory(profile.Mo2OverwritePath);

        var layers = CreateSourceLayers(gamePath, profile);

        layers.Add(new FileLayer(
            FileLayerKind.UserData,
            "__userdata",
            Strings.Layer_ProfileWritableData,
            Path.Combine(Path.GetFullPath(workspaceRoot), "userdata"),
            int.MaxValue));

        return new FileLayerPlan(layers) { UsesSharedGameData = profile.UseBaseGameData };
    }

    internal static string? ResolveFsgameLaunchArgument(string? launchArguments, bool allowAbsolute = false)
    {
        if (string.IsNullOrWhiteSpace(launchArguments))
        {
            return null;
        }

        var match = FsltxArgumentRegex().Match(launchArguments);
        if (!match.Success)
        {
            return null;
        }

        var relativePath = (match.Groups["quoted"].Success
            ? match.Groups["quoted"].Value
            : match.Groups["plain"].Value).Trim();
        if (relativePath.Length == 0)
        {
            throw new InvalidOperationException(Strings.Fsgame_ArgumentPathRequired);
        }

        var absolute = allowAbsolute && Path.IsPathFullyQualified(relativePath);
        if (!absolute)
            FileSystemSafety.EnsureRelativePath(relativePath, Strings.Fsgame_ArgumentFile);
        if (!Path.GetExtension(relativePath).Equals(".ltx", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(LocalizedText.Format(Strings.Fsgame_ArgumentExtensionFormat, relativePath));
        }

        return absolute ? Path.GetFullPath(relativePath) : NormalizeRelativePath(relativePath);
    }

    [GeneratedRegex(
        @"(?:^|\s)-fsltx(?=$|\s|=)(?:(?:\s*=\s*|\s+)(?:""(?<quoted>[^""]*)""|(?<plain>\S+)))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FsltxArgumentRegex();

    private static ProfileFsgameSource? ResolveManualFsgameSource(ModProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.FsgameSourcePath))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(profile.FsgameSourcePath.Trim());
        if (!Path.GetExtension(fullPath).Equals(".ltx", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(Strings.Fsgame_ManualExtension);
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException(LocalizedText.Format(Strings.Fsgame_ManualMissingFormat, fullPath), fullPath);
        }

        var selection = ProfileExecutableSourceResolver.TryCreateSelection(profile, fullPath)
            ?? throw new InvalidOperationException(
                Strings.Fsgame_ManualOutsideLayers);
        return new ProfileFsgameSource(fullPath, selection.RelativePath, selection.SourceName);
    }

    internal static List<FileLayer> CreateSourceLayers(string gamePath, ModProfile profile)
    {
        var layers = new List<FileLayer>
        {
            new(
                FileLayerKind.BaseGame,
                "__base_game",
                Strings.Common_BaseGame,
                Path.GetFullPath(gamePath),
                0)
        };

        layers.AddRange(profile.Mods
            .Where(mod => mod.IsEnabled)
            .OrderBy(mod => mod.Order)
            .Select(mod => new FileLayer(
                FileLayerKind.Mod,
                mod.Id,
                mod.Name,
                Path.GetFullPath(mod.SourcePath),
                mod.Order,
                mod)));

        if (!string.IsNullOrWhiteSpace(profile.Mo2OverwritePath))
        {
            var overwrite = new ModEntry
            {
                Id = "__mo2_overwrite",
                Name = Strings.Layer_Mo2OverwriteFiles,
                SourcePath = Path.GetFullPath(profile.Mo2OverwritePath),
                IsEnabled = true,
                Order = profile.Mods.Count == 0 ? 1 : profile.Mods.Max(mod => mod.Order) + 1
            };
            layers.Add(new FileLayer(
                FileLayerKind.Mod,
                overwrite.Id,
                overwrite.Name,
                overwrite.SourcePath,
                overwrite.Order,
                overwrite));
        }

        return layers;
    }

    private static ProfileFsgameSource? FindFinalFsgameSource(
        IEnumerable<FileLayer> layers,
        string relativePath,
        bool searchNested,
        bool skipAppData)
    {
        FileSystemSafety.EnsureRelativePath(relativePath, Strings.Safety_ProfileFsgame);
        var available = layers
            .Where(layer => layer.Kind != FileLayerKind.UserData && Directory.Exists(layer.RootPath))
            .OrderBy(layer => layer.Order)
            .ToArray();
        var normalizedRelativePath = NormalizeRelativePath(relativePath);
        for (var i = available.Length - 1; i >= 0; i--)
        {
            var layer = available[i];
            if (IsExcludedNormalized(layer.Mod, normalizedRelativePath))
            {
                continue;
            }

            var fullPath = Path.Combine(layer.RootPath, normalizedRelativePath);
            if (File.Exists(fullPath) && (!searchNested || !FileSystemSafety.IsLinkReparsePoint(fullPath)))
            {
                return new ProfileFsgameSource(fullPath, normalizedRelativePath, GetDisplayName(layer));
            }
        }

        if (!searchNested)
            return null;

        return available
            .Reverse()
            .SelectMany(layer => EnumerateNestedFsgamePaths(layer.RootPath, skipAppData)
                .Where(path => !IsExcluded(layer, path))
                .Select(path => new ProfileFsgameSource(
                    Path.Combine(layer.RootPath, path), path, GetDisplayName(layer))))
            .OrderBy(source => source.RelativePath.Count(character => character == Path.DirectorySeparatorChar))
            .ThenBy(source => source.RelativePath, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static IEnumerable<string> EnumerateNestedFsgamePaths(string root, bool skipAppData)
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        IEnumerable<string> topDirectories;
        try
        {
            topDirectories = Directory.EnumerateDirectories(root, "*", options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var directory in topDirectories)
        {
            if (skipAppData && Path.GetFileName(directory).Equals("appdata", StringComparison.OrdinalIgnoreCase))
                continue;

            IEnumerable<string> subDirectories;
            try
            {
                subDirectories = Directory.EnumerateDirectories(directory, "*", options).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                subDirectories = [];
            }

            foreach (var candidate in new[] { directory }.Concat(subDirectories))
            {
                var file = new FileInfo(Path.Combine(candidate, "fsgame.ltx"));
                if (file.Exists && !FileSystemSafety.IsLinkReparsePoint(file.FullName))
                    yield return Path.GetRelativePath(root, file.FullName);
            }
        }
    }

    private static IEnumerable<FileLayerFile> EnumerateLayerFiles(FileLayer layer, CancellationToken cancellationToken)
    {
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(layer.RootPath, "*", SafeEnumerationOptions);
        }
        catch
        {
            yield break;
        }

        var excludedSet = CreateExcludedSet(layer);
        var displayName = GetDisplayName(layer);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(layer.RootPath, file);
            if (excludedSet is not null && excludedSet.Contains(NormalizeRelativePath(relativePath)))
            {
                continue;
            }

            yield return new FileLayerFile(
                file,
                relativePath,
                displayName,
                layer);
        }
    }

    internal static HashSet<string>? CreateExcludedSet(FileLayer layer) => CreateExcludedSet(layer.Mod);

    internal static HashSet<string>? CreateExcludedSet(ModEntry? mod)
    {
        if (mod is null || mod.ExcludedFiles.Count == 0)
        {
            return null;
        }

        var set = new HashSet<string>(mod.ExcludedFiles.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var excluded in mod.ExcludedFiles)
        {
            set.Add(NormalizeRelativePath(excluded));
        }

        return set;
    }

    public static bool IsExcluded(FileLayer layer, string relativePath)
        => IsExcluded(layer.Mod, relativePath);

    internal static bool IsExcluded(ModEntry? mod, string relativePath)
    {
        if (mod is null || mod.ExcludedFiles.Count == 0)
        {
            return false;
        }

        return IsExcludedNormalized(mod, NormalizeRelativePath(relativePath));
    }

    private static bool IsExcludedNormalized(ModEntry? mod, string normalizedRelativePath)
    {
        if (mod is null || mod.ExcludedFiles.Count == 0)
        {
            return false;
        }

        var cached = ExclusionCache.GetValue(mod.ExcludedFiles, static list => CreateCacheEntry(list));
        if (cached.Count != mod.ExcludedFiles.Count)
        {
            cached = CreateCacheEntry(mod.ExcludedFiles);
            ExclusionCache.AddOrUpdate(mod.ExcludedFiles, cached);
        }

        return cached.Paths.Contains(normalizedRelativePath);
    }

    private static CachedExcludedFiles CreateCacheEntry(IReadOnlyList<string> list)
    {
        var set = new HashSet<string>(list.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in list)
        {
            set.Add(NormalizeRelativePath(item));
        }

        return new CachedExcludedFiles(list.Count, set);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<string>, CachedExcludedFiles> ExclusionCache = new();

    private sealed record CachedExcludedFiles(int Count, HashSet<string> Paths);

    private static string NormalizeRelativePath(string path) =>
        FileSystemSafety.NormalizeRelativePath(path);

    private static EnumerationOptions SafeEnumerationOptions { get; } = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };
}

internal sealed record ProfileFsgameSource(
    string FullPath,
    string RelativePath,
    string SourceName);
