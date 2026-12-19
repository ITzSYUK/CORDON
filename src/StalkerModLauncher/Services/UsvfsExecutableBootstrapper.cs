using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

internal static class UsvfsExecutableBootstrapper
{
    private const string LegacyBootstrapDirectoryName = "usvfs-bootstrap";
    public static void Clear(string profileWorkspace, string bootstrapRoot)
    {
        ClearManagedDirectory(bootstrapRoot, Path.GetDirectoryName(bootstrapRoot)!);

        var legacyBootstrapRoot = Path.Combine(
            profileWorkspace,
            "userdata",
            LegacyBootstrapDirectoryName);
        ClearManagedDirectory(legacyBootstrapRoot, profileWorkspace);
    }

    private static void ClearManagedDirectory(string bootstrapRoot, string allowedRoot)
    {
        FileSystemSafety.EnsureDirectoryInside(bootstrapRoot, allowedRoot);
        if (!Directory.Exists(bootstrapRoot))
        {
            return;
        }

        FileSystemSafety.DeleteDirectoryContents(bootstrapRoot, allowedRoot);
    }

    public static string Prepare(
        FileLayerPlan layerPlan,
        UsvfsLaunchTarget launchTarget,
        string bootstrapRoot,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        FileSystemSafety.EnsureRelativePath(launchTarget.ExecutableRelativePath, Strings.Safety_UsvfsExecutable);
        var executableDirectoryRelative = Path.GetDirectoryName(launchTarget.ExecutableRelativePath) ?? string.Empty;
        var selectedRelativeName = Path.GetFileName(launchTarget.ExecutableRelativePath);
        var files = CollectFinalDirectoryFiles(layerPlan, executableDirectoryRelative, selectedRelativeName, cancellationToken);

        var bootstrapDirectory = executableDirectoryRelative.Length == 0
            ? bootstrapRoot
            : Path.Combine(bootstrapRoot, executableDirectoryRelative);

        var bootstrapCacheRoot = Path.GetDirectoryName(bootstrapRoot)!;
        FileSystemSafety.EnsureDirectoryInside(bootstrapRoot, bootstrapCacheRoot);
        FileSystemSafety.DeleteDirectoryContents(bootstrapRoot, bootstrapCacheRoot);
        Directory.CreateDirectory(bootstrapDirectory);

        files[selectedRelativeName] = launchTarget.ExecutablePath;

        var stats = new WorkspaceBuildStats();
        foreach (var file in files.OrderBy(file => file.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            WorkspaceMaterializer.ReplaceFile(file.Value, bootstrapDirectory, file.Key, stats);
        }

        var executablePath = Path.Combine(bootstrapDirectory, selectedRelativeName);
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException(Strings.Error_UsvfsBootstrapMissing, executablePath);
        }

        progress?.Report(LocalizedText.Format(Strings.Progress_UsvfsBootstrapFormat, files.Count, bootstrapDirectory));
        ProfileWritableGameFileStore.RecordBootstrapState(bootstrapRoot);
        return executablePath;
    }

    public static UsvfsMappingPlan PrepareVirtualExecutables(
        UsvfsMappingPlan mappingPlan,
        UsvfsLaunchTarget launchTarget,
        string bootstrapRoot,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        var target = Path.GetFullPath(Path.Combine(mappingPlan.VirtualRoot, launchTarget.ExecutableRelativePath));
        var targetDirectory = Path.GetDirectoryName(target)!;
        var filesByDirectory = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var virtualRoot = Path.GetFullPath(mappingPlan.VirtualRoot);
        var directoryMappings = mappingPlan.Operations
            .Where(operation => operation.Kind == UsvfsMappingKind.DirectoryStatic && operation.Recursive)
            .ToArray();
        var explicitDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetDirectory };
        var explicitAncestorSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddDirectoryAncestors(explicitAncestorSet, targetDirectory, virtualRoot);
        foreach (var operation in mappingPlan.Operations)
        {
            if (operation.Kind == UsvfsMappingKind.File && IsLoaderOrExecutable(operation.DestinationPath))
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(operation.DestinationPath));
                if (!string.IsNullOrEmpty(dir) && explicitDirectories.Add(dir))
                {
                    AddDirectoryAncestors(explicitAncestorSet, dir, virtualRoot);
                }
            }
        }

        var mappingsByDest = new Dictionary<string, List<UsvfsMappingOperation>>(StringComparer.OrdinalIgnoreCase);
        var mappedAncestorSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var topSubdirProviders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var dirOp in directoryMappings)
        {
            var destRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dirOp.DestinationPath));
            if (!mappingsByDest.TryGetValue(destRoot, out var list))
            {
                list = [];
                mappingsByDest.Add(destRoot, list);
            }

            list.Add(dirOp);
            AddDirectoryAncestors(mappedAncestorSet, destRoot, virtualRoot);

            if (!Directory.Exists(dirOp.SourcePath))
            {
                continue;
            }

            try
            {
                foreach (var subDir in Directory.EnumerateDirectories(dirOp.SourcePath, "*", SearchOption.TopDirectoryOnly))
                {
                    var destSub = Path.Combine(destRoot, Path.GetFileName(subDir));
                    topSubdirProviders[destSub] = topSubdirProviders.GetValueOrDefault(destSub) + 1;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var overlappingDirectories = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        AddFile(target, launchTarget.ExecutablePath);
        foreach (var operation in mappingPlan.Operations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation.Kind == UsvfsMappingKind.File)
            {
                if (IsLoaderOrExecutable(operation.DestinationPath))
                    AddFile(operation.DestinationPath, operation.SourcePath);
                continue;
            }

            if (!operation.Recursive || !Directory.Exists(operation.SourcePath))
                continue;

            var sourceRoot = Path.TrimEndingDirectorySeparator(operation.SourcePath);
            var operationDestRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(operation.DestinationPath));
            var ancestorMappings = CollectAncestorMappings(mappingsByDest, operationDestRoot, virtualRoot, operation);
            var loaderFiles = new FileSystemEnumerable<string>(sourceRoot,
                (ref FileSystemEntry entry) => entry.ToFullPath(), LoaderEnumerationOptions)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    !entry.IsDirectory && IsLoaderOrExecutable(entry.FileName),
                ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Shortcut: recurse into depth >= 2 once the level-1 subtree is known to overlap.
                    if (entry.Directory.Length > sourceRoot.Length)
                        return true;

                    var entryName = entry.FileName;
                    var destination = Path.Join(operationDestRoot, entryName);
                    if (!overlappingDirectories.TryGetValue(destination, out var overlaps))
                    {
                        overlaps = Directory.Exists(destination) ||
                            explicitAncestorSet.Contains(destination) ||
                            mappedAncestorSet.Contains(destination) ||
                            topSubdirProviders.GetValueOrDefault(destination) > 1 ||
                            HasAncestorSourceDirectory(ancestorMappings, destination);
                        overlappingDirectories.Add(destination, overlaps);
                    }
                    return overlaps;
                }
            };
            foreach (var sourceFile in loaderFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = Path.GetRelativePath(operation.SourcePath, sourceFile);
                AddFile(Path.Combine(operation.DestinationPath, relativePath), sourceFile);
            }
        }

        var operations = mappingPlan.Operations.ToList();
        var stats = new WorkspaceBuildStats();
        var selectedImage = launchTarget.ExecutablePath;
        foreach (var (directory, files) in filesByDirectory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The physical game tree is the fallback beneath the planned mappings.
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    if (IsLoaderOrExecutable(file))
                        files.TryAdd(Path.GetFileName(file), file);
                }
            }

            if (directory.Equals(targetDirectory, StringComparison.OrdinalIgnoreCase))
                files[Path.GetFileName(target)] = selectedImage;

            var executableDirectories = files.Where(file => IsExecutable(file.Key))
                .Select(file => Path.GetDirectoryName(file.Value)!)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var loaders = files.Where(file => IsLoader(file.Key)).Select(file => Path.GetDirectoryName(file.Value)!).ToArray();
            if (!executableDirectories.Any(sourceDirectory => RequiresPhysicalNeighbors(sourceDirectory, loaders, files)))
                continue;

            var relativeDirectory = Path.GetRelativePath(mappingPlan.VirtualRoot, directory);
            foreach (var (name, original) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = relativeDirectory == "." ? name : Path.Combine(relativeDirectory, name);
                WorkspaceMaterializer.ReplaceFile(original, bootstrapRoot, relativePath, stats, forceIndependentCopy: true);
                var destination = Path.Combine(directory, name);
                var source = Path.GetFullPath(Path.Combine(bootstrapRoot, relativePath));
                if (destination.Equals(target, StringComparison.OrdinalIgnoreCase))
                {
                    selectedImage = source;
                }
                else if (IsExecutable(name))
                {
                    operations.Add(new UsvfsMappingOperation(UsvfsMappingKind.File, source, destination, launchTarget.SourceName, int.MaxValue));
                }
                else if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    // Register the staged DLL's reverse path without displacing writable or overwrite mappings.
                    operations.Add(new UsvfsMappingOperation(UsvfsMappingKind.File, source, destination, launchTarget.SourceName, int.MaxValue - 2));
                }
            }
        }

        // The selected EXE can be pinned to a layer below the ordinary winner.
        operations.Add(new UsvfsMappingOperation(UsvfsMappingKind.File, selectedImage, target, launchTarget.SourceName, int.MaxValue));
        if (stats.FileCount > 0)
            progress.Report(LocalizedText.Format(Strings.Progress_UsvfsBootstrapFormat, stats.FileCount, bootstrapRoot));
        return mappingPlan with { Operations = operations };

        void AddFile(string destination, string source)
        {
            var directory = Path.GetDirectoryName(destination)!;
            if (!filesByDirectory.TryGetValue(directory, out var files))
                filesByDirectory.Add(directory, files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
            files[Path.GetFileName(destination)] = source;
        }
    }

    private static void AddDirectoryAncestors(HashSet<string> ancestors, string path, string virtualRoot)
    {
        var current = Path.TrimEndingDirectorySeparator(path);
        while (!string.IsNullOrEmpty(current) && FileSystemSafety.IsDirectoryInside(current, virtualRoot))
        {
            ancestors.Add(current);
            current = Path.GetDirectoryName(current) ?? string.Empty;
        }
    }

    private static List<(string DestinationRoot, string SourceRoot)> CollectAncestorMappings(
        Dictionary<string, List<UsvfsMappingOperation>> mappingsByDest,
        string operationDestRoot,
        string virtualRoot,
        UsvfsMappingOperation currentOperation)
    {
        var result = new List<(string, string)>();
        var parent = Path.GetDirectoryName(operationDestRoot);
        while (!string.IsNullOrEmpty(parent) && FileSystemSafety.IsDirectoryInside(parent, virtualRoot))
        {
            if (mappingsByDest.TryGetValue(parent, out var list))
            {
                foreach (var other in list)
                {
                    if (!ReferenceEquals(other, currentOperation))
                    {
                        result.Add((parent, other.SourcePath));
                    }
                }
            }

            parent = Path.GetDirectoryName(parent);
        }

        return result;
    }

    private static bool HasAncestorSourceDirectory(
        List<(string DestinationRoot, string SourceRoot)> ancestorMappings,
        string destination)
    {
        foreach (var (destRoot, sourceRoot) in ancestorMappings)
        {
            var relative = Path.GetRelativePath(destRoot, destination);
            if (Directory.Exists(Path.Combine(sourceRoot, relative)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool RequiresPhysicalNeighbors(string directory, string[] loaderDirectories, Dictionary<string, string> files)
    {
        return loaderDirectories.Any(loaderDirectory => !FileSystemSafety.IsSameDirectory(directory, loaderDirectory)) ||
               Directory.EnumerateFiles(directory).Any(file => IsLoader(file) && !files.ContainsKey(Path.GetFileName(file)));
    }

    public static IEnumerable<UsvfsMappingOperation> GetPhysicalImageMappings(FileLayer baseGame, CancellationToken cancellationToken)
    {
        // Mapping the base tree at a second root otherwise redirects GetModuleFileName for its physical images.
        var images = new FileSystemEnumerable<string>(baseGame.RootPath,
            (ref FileSystemEntry entry) => entry.ToFullPath(), LoaderEnumerationOptions)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory &&
                (IsExecutable(entry.FileName) || entry.FileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)),
            ShouldRecursePredicate = (ref FileSystemEntry _) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return true;
            }
        };
        foreach (var image in images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new UsvfsMappingOperation(UsvfsMappingKind.File, image, image, FileLayerPlan.GetDisplayName(baseGame), baseGame.Order);
        }
    }

    private static bool IsLoaderOrExecutable(ReadOnlySpan<char> path) => IsExecutable(path) || IsLoader(path);

    private static bool IsExecutable(ReadOnlySpan<char> path) =>
        path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsLoader(ReadOnlySpan<char> path) =>
        path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase);

    private static EnumerationOptions LoaderEnumerationOptions { get; } = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static string PrepareAnomalyLauncher(
        FileLayerPlan layerPlan,
        UsvfsLaunchTarget launchTarget,
        string bootstrapRoot,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        FileSystemSafety.EnsureRelativePath(launchTarget.ExecutableRelativePath, Strings.Safety_UsvfsAnomalyLauncher);
        if (!string.IsNullOrEmpty(Path.GetDirectoryName(launchTarget.ExecutableRelativePath)))
        {
            throw new InvalidOperationException(LocalizedText.Format(
                Strings.Error_UsvfsAnomalyRootFormat,
                launchTarget.ExecutableRelativePath));
        }
        var launcherFileName = Path.GetFileName(launchTarget.ExecutableRelativePath);

        var bootstrapCacheRoot = Path.GetDirectoryName(bootstrapRoot)!;
        FileSystemSafety.EnsureDirectoryInside(bootstrapRoot, bootstrapCacheRoot);
        FileSystemSafety.DeleteDirectoryContents(bootstrapRoot, bootstrapCacheRoot);
        Directory.CreateDirectory(bootstrapRoot);

        var stats = new WorkspaceBuildStats();
        var rootFiles = CollectFinalDirectoryFiles(
            layerPlan,
            executableDirectoryRelative: string.Empty,
            launcherFileName,
            cancellationToken);
        foreach (var excludedFile in AnomalyLauncherExcludedRootFiles)
        {
            rootFiles.Remove(excludedFile);
        }

        MaterializeFiles(rootFiles, bootstrapRoot, string.Empty, stats, cancellationToken);

        var binFiles = CollectFinalDirectoryFiles(
            layerPlan,
            executableDirectoryRelative: "bin",
            selectedExecutableName: string.Empty,
            cancellationToken,
            includeAllExecutables: true);
        MaterializeFiles(binFiles, bootstrapRoot, "bin", stats, cancellationToken);

        foreach (var mutableFile in AnomalyLauncherMutableFiles)
        {
            var profileFile = ProfileWritableGameFileStore.GetStoredFilePath(
                Path.GetDirectoryName(layerPlan.UserData.RootPath)!, mutableFile);
            if (File.Exists(profileFile))
            {
                WorkspaceMaterializer.ReplaceFile(profileFile, bootstrapRoot, mutableFile, stats);
            }
        }

        var executablePath = Path.Combine(bootstrapRoot, launcherFileName);
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException(Strings.Error_UsvfsAnomalyBootstrapMissing, executablePath);
        }

        AnomalyAppDataAlias.Prepare(bootstrapRoot, layerPlan);
        progress?.Report(LocalizedText.Format(Strings.Progress_UsvfsAnomalyBootstrapFormat, stats.FileCount, bootstrapRoot));
        ProfileWritableGameFileStore.RecordBootstrapState(bootstrapRoot);
        return executablePath;
    }

    private static void MaterializeFiles(
        IReadOnlyDictionary<string, string> files,
        string bootstrapRoot,
        string directoryRelative,
        WorkspaceBuildStats stats,
        CancellationToken cancellationToken)
    {
        foreach (var file in files.OrderBy(file => file.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = directoryRelative.Length == 0
                ? file.Key
                : Path.Combine(directoryRelative, file.Key);
            WorkspaceMaterializer.ReplaceFile(file.Value, bootstrapRoot, relativePath, stats);
        }
    }

    private static Dictionary<string, string> CollectFinalDirectoryFiles(
        FileLayerPlan layerPlan,
        string executableDirectoryRelative,
        string selectedExecutableName,
        CancellationToken cancellationToken,
        bool includeAllExecutables = false)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in layerPlan.SourceLayers.Where(layer => Directory.Exists(layer.RootPath)))
        {
            var sourceDirectory = executableDirectoryRelative.Length == 0
                ? layer.RootPath
                : Path.Combine(layer.RootPath, executableDirectoryRelative);
            if (!Directory.Exists(sourceDirectory))
            {
                continue;
            }

            foreach (var sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = Path.GetRelativePath(layer.RootPath, sourceFile);
                if (FileLayerPlan.IsExcluded(layer, relativePath)) continue;
                var extension = Path.GetExtension(sourceFile);
                if (extension.Equals(".pdb", StringComparison.OrdinalIgnoreCase) ||
                    !includeAllExecutables &&
                    extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                    !Path.GetFileName(sourceFile).Equals(selectedExecutableName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                files[Path.GetFileName(sourceFile)] = sourceFile;
            }
        }

        return files;
    }

    private static IReadOnlyList<string> AnomalyLauncherMutableFiles { get; } =
    [
        "AnomalyLauncher.cfg",
        "commandline.txt",
        "launcherconfig.toml"
    ];

    private static IReadOnlyList<string> AnomalyLauncherExcludedRootFiles { get; } =
    [
        .. AnomalyLauncherMutableFiles,
        "fsgame.ltx"
    ];
}

internal static class UsvfsBootstrapPathResolver
{
    private const string BootstrapDirectoryName = ".usvfs-bootstrap";

    public static void DeleteProfile(string profileWorkspace, string baseGameRoot, string profileId)
    {
        var profileRoot = GetBootstrapPath(profileWorkspace);
        FileSystemSafety.DeleteDirectoryContents(profileRoot, profileWorkspace);
        DeleteLegacySharedProfile(profileWorkspace, baseGameRoot, profileId);
    }

    public static string Resolve(string profileWorkspace)
    {
        var profileRoot = GetBootstrapPath(profileWorkspace);
        if (!IsAscii(profileRoot))
        {
            throw new InvalidOperationException(Strings.Error_UsvfsAsciiPath);
        }

        return profileRoot;
    }

    internal static string GetBootstrapPath(string profileWorkspace) => Path.Combine(
        Path.GetFullPath(profileWorkspace), BootstrapDirectoryName);

    public static void DeleteLegacySharedProfile(
        string profileWorkspace,
        string baseGameRoot,
        string profileId,
        bool preserveFiles = false,
        CancellationToken cancellationToken = default)
    {
        foreach (var legacyRoot in GetLegacySharedRoots(profileWorkspace, baseGameRoot))
        {
            var profileRoot = Path.Combine(legacyRoot, GetProfileKey(profileId));
            if (preserveFiles)
                UsvfsBootstrapFileStore.PreserveBeforeClear(profileRoot, profileWorkspace, cancellationToken);
            FileSystemSafety.DeleteDirectoryContents(profileRoot, legacyRoot);
            if (Directory.Exists(legacyRoot) &&
                !Directory.EnumerateFileSystemEntries(legacyRoot).Any())
            {
                Directory.Delete(legacyRoot);
            }
        }
    }

    private static IEnumerable<string> GetLegacySharedRoots(
        string profileWorkspace,
        string baseGameRoot)
    {
        var workspaceParent = Directory.GetParent(Path.GetFullPath(profileWorkspace))?.FullName;
        if (!string.IsNullOrWhiteSpace(workspaceParent))
        {
            yield return Path.Combine(workspaceParent, BootstrapDirectoryName);
        }

        if (!string.IsNullOrWhiteSpace(baseGameRoot))
        {
            var volumeRoot = Path.GetPathRoot(Path.GetFullPath(baseGameRoot));
            if (!string.IsNullOrWhiteSpace(volumeRoot))
            {
                var volumeCacheRoot = Path.Combine(
                    volumeRoot,
                    "StalkerModLauncher",
                    "UsvfsBootstrap");
                if (workspaceParent is null ||
                    !FileSystemSafety.IsSameDirectory(
                        volumeCacheRoot,
                        Path.Combine(workspaceParent, BootstrapDirectoryName)))
                {
                    yield return volumeCacheRoot;
                }
            }
        }
    }

    private static string GetProfileKey(string profileId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(profileId));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    private static bool IsAscii(string path) => path.All(character => character <= 0x7F);
}
