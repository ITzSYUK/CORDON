using System.Runtime.InteropServices;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

internal static class WorkspaceMaterializer
{
    public static void DeleteWorkspaceContents(
        string workspaceDirectory,
        string allowedRoot,
        IProgress<string>? progress = null)
    {
        FileSystemSafety.EnsureNoDirectoryLinks(workspaceDirectory);
        try
        {
            FileSystemSafety.DeleteDirectoryContents(workspaceDirectory, allowedRoot);
            return;
        }
        catch (Exception ex) when (Directory.Exists(workspaceDirectory) &&
                                   (ex is UnauthorizedAccessException or IOException))
        {
            progress?.Report(Strings.Materializer_OldLinksFound);
        }

        var releasedFiles = DeleteReadOnlyWorkspaceFiles(workspaceDirectory);
        progress?.Report(LocalizedText.Format(Strings.Materializer_OldLinksReleasedFormat, releasedFiles));
        FileSystemSafety.DeleteDirectoryContents(workspaceDirectory, allowedRoot);
    }

    private const long LargeReadOnlyFallbackThresholdBytes = 1024L * 1024;

    internal static string? FindSameVolumeHardLinkSource(
        FileLayerPlan plan,
        string workspaceRoot,
        WorkspaceSourceSnapshot? snapshot,
        CancellationToken cancellationToken)
    {
        var workspaceVolume = Path.GetPathRoot(Path.GetFullPath(workspaceRoot));
        foreach (var layer in plan.SourceLayers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var volume = Path.GetPathRoot(layer.RootPath)!;
            if (!string.Equals(volume, workspaceVolume, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(layer.RootPath))
            {
                continue;
            }

            var files = snapshot is null
                ? WorkspaceSourceScanner.EnumerateEntries(layer.RootPath, plan.UsesAnomalyAppDataAlias)
                    .OfType<FileInfo>()
                    .Select(file => (FullPath: file.FullName, RelativePath: Path.GetRelativePath(layer.RootPath, file.FullName)))
                : (layer.Kind == FileLayerKind.BaseGame ? snapshot.Game : snapshot.Mods[layer.Id]).Files
                    .Select(file => (file.FullPath, file.RelativePath));
            foreach (var (fullPath, relativePath) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (FileLayerPlan.IsExcluded(layer, relativePath) ||
                    WorkspaceFileStrategy.MustCopy(relativePath, fullPath, Path.Combine(workspaceRoot, relativePath)) ||
                    (File.GetAttributes(fullPath) & FileAttributes.ReadOnly) != 0)
                {
                    continue;
                }

                return fullPath;
            }
        }

        return null;
    }

    internal static void ValidateHardLinkSupport(
        string? sameVolumeSourceFile,
        string workspaceRoot,
        Func<string, string, bool>? createHardLink = null,
        Func<string, string, bool>? createSymbolicLink = null)
    {
        if (string.IsNullOrWhiteSpace(sameVolumeSourceFile))
        {
            return;
        }

        var hardLinkProbe = createHardLink ?? TryCreateHardLink;
        var symlinkProbe = createSymbolicLink ?? ((target, source) => TryCreateSymbolicFileLink(target, source) && File.Exists(target));
        var testLink = Path.Combine(workspaceRoot, $".cordon-hl-{Guid.NewGuid():N}");
        try
        {
            if (hardLinkProbe(testLink, sameVolumeSourceFile) || symlinkProbe(testLink, sameVolumeSourceFile))
            {
                return;
            }

            throw CreateLinkFailureException(sameVolumeSourceFile, testLink);
        }
        finally
        {
            FileSystemSafety.DeleteFileSafely(testLink);
        }
    }

    internal static string[] FindCrossVolumeLinkSources(
        FileLayerPlan plan,
        string workspaceRoot,
        WorkspaceSourceSnapshot? snapshot,
        CancellationToken cancellationToken)
    {
        var workspaceVolume = Path.GetPathRoot(Path.GetFullPath(workspaceRoot));
        var samples = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in plan.SourceLayers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var volume = Path.GetPathRoot(layer.RootPath)!;
            if (string.Equals(volume, workspaceVolume, StringComparison.OrdinalIgnoreCase) ||
                samples.ContainsKey(volume) || !Directory.Exists(layer.RootPath))
                continue;

            var files = snapshot is null
                ? WorkspaceSourceScanner.EnumerateEntries(layer.RootPath, plan.UsesAnomalyAppDataAlias)
                    .OfType<FileInfo>()
                    .Select(file => (FullPath: file.FullName, RelativePath: Path.GetRelativePath(layer.RootPath, file.FullName)))
                : (layer.Kind == FileLayerKind.BaseGame ? snapshot.Game : snapshot.Mods[layer.Id]).Files
                    .Select(file => (file.FullPath, file.RelativePath));
            foreach (var (fullPath, relativePath) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (FileLayerPlan.IsExcluded(layer, relativePath) ||
                    WorkspaceFileStrategy.MustCopy(relativePath, fullPath, Path.Combine(workspaceRoot, relativePath)) ||
                    (File.GetAttributes(fullPath) & FileAttributes.ReadOnly) != 0)
                    continue;

                samples.Add(volume, fullPath);
                break;
            }
        }
        return samples.Values.ToArray();
    }

    internal static void ValidateLinkSupport(
        IReadOnlyList<string> crossVolumeFiles, string workspaceRoot, IProgress<string>? progress = null)
    {
        if (crossVolumeFiles.Count == 0) return;
        progress?.Report(Strings.Materializer_CheckingSymlinks);
        foreach (var sourceFile in crossVolumeFiles)
        {
            var testLink = Path.Combine(workspaceRoot, $".cordon-sl-{Guid.NewGuid():N}");
            try
            {
                if (!TryCreateSymbolicFileLink(testLink, sourceFile) || !File.Exists(testLink))
                {
                    throw CreateLinkFailureException(sourceFile, testLink);
                }
            }
            finally
            {
                FileSystemSafety.DeleteFileSafely(testLink);
            }
        }
    }

    public static void MirrorBaseGame(
        DirectorySnapshot source,
        string targetRoot,
        IReadOnlySet<string> localFiles,
        IProgress<string> progress,
        WorkspaceBuildStats stats,
        CancellationToken cancellationToken)
    {
        var createdDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRoot))
        };
        foreach (var relativePath in source.Directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureDirectoryCreated(Path.Combine(targetRoot, relativePath), createdDirectories);
        }

        var sourceVolume = Path.GetPathRoot(Path.GetFullPath(source.RootPath));
        var targetVolume = Path.GetPathRoot(Path.GetFullPath(targetRoot));
        var fileCount = 0;
        foreach (var file in source.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (localFiles.Contains(file.RelativePath)) continue;
            var targetFile = Path.Combine(targetRoot, file.RelativePath);
            EnsureDirectoryCreated(Path.GetDirectoryName(targetFile)!, createdDirectories);
            LinkFile(
                file.FullPath,
                targetFile,
                file.RelativePath,
                stats,
                knownLength: file.Length,
                knownIsReadOnly: file.IsReadOnly,
                knownSourceVolume: sourceVolume,
                knownWorkspaceVolume: targetVolume);

            if (++fileCount % 500 == 0)
            {
                progress.Report(LocalizedText.Format(Strings.Materializer_GameFilesFormat, fileCount));
            }
        }
    }

    public static void ApplyMod(
        string workspaceRoot,
        FileLayer layer,
        DirectorySnapshot source,
        IReadOnlySet<string> localFiles,
        IProgress<string> progress,
        WorkspaceBuildStats stats,
        CancellationToken cancellationToken)
    {
        progress.Report(LocalizedText.Format(Strings.Materializer_ConnectingModFormat, FileLayerPlan.GetDisplayName(layer)));
        var createdDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot))
        };
        foreach (var relativePath in source.Directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureDirectoryCreated(Path.Combine(workspaceRoot, relativePath), createdDirectories);
        }

        var excludedSet = FileLayerPlan.CreateExcludedSet(layer);
        var sourceVolume = Path.GetPathRoot(Path.GetFullPath(source.RootPath));
        var workspaceVolume = Path.GetPathRoot(Path.GetFullPath(workspaceRoot));
        foreach (var file in source.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (localFiles.Contains(file.RelativePath) ||
                (excludedSet is not null && excludedSet.Contains(FileSystemSafety.NormalizeRelativePath(file.RelativePath))))
            {
                continue;
            }

            FileSystemSafety.EnsureRelativePath(file.RelativePath, Strings.Safety_ModFile);
            var targetFile = Path.Combine(workspaceRoot, file.RelativePath);
            EnsureDirectoryCreated(Path.GetDirectoryName(targetFile)!, createdDirectories);
            if (Path.Exists(targetFile))
            {
                FileSystemSafety.DeleteFileSafely(targetFile);
            }

            LinkFile(
                file.FullPath,
                targetFile,
                file.RelativePath,
                stats,
                knownLength: file.Length,
                knownIsReadOnly: file.IsReadOnly,
                knownSourceVolume: sourceVolume,
                knownWorkspaceVolume: workspaceVolume);
        }

        progress.Report(LocalizedText.Format(Strings.Materializer_ModConnectedFormat, FileLayerPlan.GetDisplayName(layer), source.Files.Count, source.Directories.Count));
        if (source.Files.Count == 0)
        {
            progress.Report(LocalizedText.Format(Strings.Materializer_EmptyModFormat, FileLayerPlan.GetDisplayName(layer)));
        }
    }

    internal static void MaterializeResolvedWorkspace(
        string workspaceRoot,
        FileLayerPlan fileLayerPlan,
        WorkspaceSourceSnapshot sourceSnapshot,
        IReadOnlySet<string> localFiles,
        IProgress<string> progress,
        WorkspaceBuildStats stats,
        CancellationToken cancellationToken)
    {
        var (allDirectories, finalFiles) = ResolveFinalWorkspaceEntries(
            workspaceRoot,
            fileLayerPlan,
            sourceSnapshot,
            localFiles,
            progress,
            cancellationToken);

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var workspaceVolume = Path.GetPathRoot(fullRoot);
        var createdDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fullRoot };
        foreach (var relativeDir in allDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureDirectoryCreated(Path.Combine(fullRoot, relativeDir), createdDirectories);
        }

        var baseFileCount = 0;
        foreach (var resolved in finalFiles.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetFile = Path.Combine(fullRoot, resolved.File.RelativePath);
            EnsureDirectoryCreated(Path.GetDirectoryName(targetFile)!, createdDirectories);
            LinkFile(
                resolved.File.FullPath,
                targetFile,
                resolved.File.RelativePath,
                stats,
                knownLength: resolved.File.Length,
                knownIsReadOnly: resolved.File.IsReadOnly,
                knownSourceVolume: resolved.SourceVolume,
                knownWorkspaceVolume: workspaceVolume);

            if (resolved.Layer.Kind == FileLayerKind.BaseGame && ++baseFileCount % 500 == 0)
            {
                progress.Report(LocalizedText.Format(Strings.Materializer_GameFilesFormat, baseFileCount));
            }
        }
    }

    internal static void ApplyIncrementalWorkspace(
        string workspaceRoot,
        string currentWorkspace,
        string manifestFileName,
        FileLayerPlan fileLayerPlan,
        WorkspaceSourceSnapshot sourceSnapshot,
        WorkspaceBuildFingerprint previousFingerprint,
        HashSet<string>? preScannedDirs,
        Dictionary<string, FileAttributes>? preScannedFiles,
        IReadOnlySet<string> localFiles,
        IProgress<string> progress,
        WorkspaceBuildStats stats,
        CancellationToken cancellationToken)
    {
        var (currentDirs, currentFiles) = ResolveFinalWorkspaceEntries(
            currentWorkspace,
            fileLayerPlan,
            sourceSnapshot,
            localFiles,
            progress,
            cancellationToken);

        var previousDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previousFiles = new Dictionary<string, PreviousSourceFile>(currentFiles.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var source in previousFingerprint.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var dir in source.Directories)
            {
                previousDirs.Add(dir);
            }

            HashSet<string>? excluded = null;
            if (source.ExcludedFiles.Count > 0)
            {
                excluded = new HashSet<string>(source.ExcludedFiles.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var ex in source.ExcludedFiles)
                {
                    excluded.Add(FileSystemSafety.NormalizeRelativePath(ex));
                }
            }

            foreach (var file in source.Files)
            {
                if (localFiles.Contains(file.RelativePath) ||
                    (excluded is not null && excluded.Contains(FileSystemSafety.NormalizeRelativePath(file.RelativePath))))
                {
                    continue;
                }

                previousFiles[file.RelativePath] = new PreviousSourceFile(
                    source.RootPath,
                    file.Length,
                    file.LastWriteTimeUtcTicks);
            }
        }

        var (existingDirs, existingFiles) = preScannedDirs is not null && preScannedFiles is not null
            ? (preScannedDirs, preScannedFiles)
            : WorkspaceManifestStore.ScanExistingWorkspaceEntries(currentWorkspace, cancellationToken);

        File.Delete(Path.Combine(workspaceRoot, manifestFileName));

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentWorkspace));
        var workspaceVolume = Path.GetPathRoot(fullRoot);
        var releasedReadOnlyLinks = 0;

        foreach (var relativePath in previousFiles.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (currentFiles.ContainsKey(relativePath) || !existingFiles.TryGetValue(relativePath, out var attrs))
            {
                continue;
            }

            DeleteWorkspaceFileSafely(Path.Combine(fullRoot, relativePath), attrs, ref releasedReadOnlyLinks);
        }

        var removedDirectories = previousDirs
            .Where(dir => !currentDirs.Contains(dir) && existingDirs.Contains(dir))
            .OrderByDescending(dir => dir.Length);
        foreach (var relativeDir in removedDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullDir = Path.Combine(fullRoot, relativeDir);
            try
            {
                if (!Directory.EnumerateFileSystemEntries(fullDir).Any())
                {
                    Directory.Delete(fullDir, recursive: false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var createdDirectories = new HashSet<string>(existingDirs.Select(dir => Path.Combine(fullRoot, dir)), StringComparer.OrdinalIgnoreCase)
        {
            fullRoot
        };
        foreach (var relativeDir in currentDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureDirectoryCreated(Path.Combine(fullRoot, relativeDir), createdDirectories);
        }

        foreach (var (relativePath, resolved) in currentFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetFile = Path.Combine(fullRoot, relativePath);
            var existsOnDisk = existingFiles.TryGetValue(relativePath, out var existingAttrs);
            var matchesPrevious = existsOnDisk &&
                                  previousFiles.TryGetValue(relativePath, out var prev) &&
                                  prev.Length == resolved.File.Length &&
                                  prev.LastWriteTimeUtcTicks == resolved.File.LastWriteTimeUtcTicks &&
                                  string.Equals(prev.RootPath, resolved.Layer.RootPath, StringComparison.OrdinalIgnoreCase);

            var legacyReadOnlyHardLink = resolved.File.IsReadOnly &&
                                         existsOnDisk &&
                                         (existingAttrs & FileAttributes.ReparsePoint) == 0 &&
                                         (existingAttrs & FileAttributes.ReadOnly) != 0;

            if (matchesPrevious && !legacyReadOnlyHardLink)
            {
                RecordPreservedStat(
                    relativePath,
                    resolved,
                    targetFile,
                    workspaceVolume,
                    existingAttrs,
                    stats);
                continue;
            }

            if (existsOnDisk)
            {
                DeleteWorkspaceFileSafely(targetFile, existingAttrs, ref releasedReadOnlyLinks);
            }

            EnsureDirectoryCreated(Path.GetDirectoryName(targetFile)!, createdDirectories);
            LinkFile(
                resolved.File.FullPath,
                targetFile,
                relativePath,
                stats,
                knownLength: resolved.File.Length,
                knownIsReadOnly: resolved.File.IsReadOnly,
                knownSourceVolume: resolved.SourceVolume,
                knownWorkspaceVolume: workspaceVolume);
        }

        if (releasedReadOnlyLinks > 0)
        {
            progress.Report(LocalizedText.Format(Strings.Materializer_OldLinksReleasedFormat, releasedReadOnlyLinks));
        }
    }

    private static (HashSet<string> Directories, Dictionary<string, ResolvedSourceFile> Files) ResolveFinalWorkspaceEntries(
        string workspaceRoot,
        FileLayerPlan fileLayerPlan,
        WorkspaceSourceSnapshot sourceSnapshot,
        IReadOnlySet<string> localFiles,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        var allDirectories = new HashSet<string>(sourceSnapshot.Game.Directories, StringComparer.OrdinalIgnoreCase);
        var finalFiles = new Dictionary<string, ResolvedSourceFile>(sourceSnapshot.Game.Files.Count, StringComparer.OrdinalIgnoreCase);
        var baseVolume = Path.GetPathRoot(Path.GetFullPath(sourceSnapshot.Game.RootPath));
        foreach (var file in sourceSnapshot.Game.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!localFiles.Contains(file.RelativePath))
            {
                finalFiles[file.RelativePath] = new ResolvedSourceFile(fileLayerPlan.BaseGame, file, baseVolume);
            }
        }

        foreach (var layer in fileLayerPlan.Mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var displayName = FileLayerPlan.GetDisplayName(layer);
            progress.Report(LocalizedText.Format(Strings.Materializer_ConnectingModFormat, displayName));
            var modSnapshot = sourceSnapshot.Mods[layer.Id];
            foreach (var dir in modSnapshot.Directories)
            {
                allDirectories.Add(dir);
            }

            var excludedSet = FileLayerPlan.CreateExcludedSet(layer);
            var modVolume = Path.GetPathRoot(Path.GetFullPath(modSnapshot.RootPath));
            foreach (var file in modSnapshot.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (localFiles.Contains(file.RelativePath) ||
                    (excludedSet is not null && excludedSet.Contains(FileSystemSafety.NormalizeRelativePath(file.RelativePath))))
                {
                    continue;
                }

                FileSystemSafety.EnsureRelativePath(file.RelativePath, Strings.Safety_ModFile);
                finalFiles[file.RelativePath] = new ResolvedSourceFile(layer, file, modVolume);
            }

            progress.Report(LocalizedText.Format(Strings.Materializer_ModConnectedFormat, displayName, modSnapshot.Files.Count, modSnapshot.Directories.Count));
            if (modSnapshot.Files.Count == 0)
            {
                progress.Report(LocalizedText.Format(Strings.Materializer_EmptyModFormat, displayName));
            }
        }

        return (allDirectories, finalFiles);
    }

    private static void RecordPreservedStat(
        string relativePath,
        ResolvedSourceFile resolved,
        string targetFile,
        string? workspaceVolume,
        FileAttributes existingAttrs,
        WorkspaceBuildStats stats)
    {
        if (WorkspaceFileStrategy.MustCopy(
                relativePath,
                resolved.File.FullPath,
                targetFile,
                resolved.File.Length,
                resolved.SourceVolume,
                workspaceVolume))
        {
            stats.RecordRequiredLocal(relativePath, resolved.File.Length);
            return;
        }

        var isSymLink = (existingAttrs & FileAttributes.ReparsePoint) != 0;
        if (resolved.File.IsReadOnly)
        {
            stats.RecordReadOnly(
                relativePath,
                isSymLink ? WorkspaceFileKind.SymbolicLink : WorkspaceFileKind.LocalCopy,
                resolved.File.Length);
            return;
        }

        stats.Record(
            relativePath,
            isSymLink ? WorkspaceFileKind.SymbolicLink : WorkspaceFileKind.HardLink,
            resolved.File.Length);
    }

    private static void DeleteWorkspaceFileSafely(string targetFile, FileAttributes knownAttributes, ref int releasedReadOnlyLinks)
    {
        if ((knownAttributes & FileAttributes.ReadOnly) == 0)
        {
            FileSystemSafety.DeleteFileSafely(targetFile);
            return;
        }

        using var handle = CreateFile(FileSystemSafety.ToWin32LongPath(targetFile), 0x00010000, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        uint flags = 0x1 | 0x2 | 0x10;
        if (!SetFileInformationByHandle(handle, 21, ref flags, sizeof(uint)))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        releasedReadOnlyLinks++;
    }

    private static void EnsureDirectoryCreated(string directoryPath, HashSet<string> createdDirectories)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(directoryPath);
        if (createdDirectories.Add(trimmed))
        {
            Directory.CreateDirectory(trimmed);
        }
    }

    private readonly record struct ResolvedSourceFile(FileLayer Layer, SourceFileSnapshot File, string? SourceVolume);
    private readonly record struct PreviousSourceFile(string RootPath, long Length, long LastWriteTimeUtcTicks);

    public static void ReplaceFile(
        string sourceFile,
        string workspaceRoot,
        string relativePath,
        WorkspaceBuildStats stats,
        bool forceIndependentCopy = false)
    {
        FileSystemSafety.EnsureRelativePath(relativePath, Strings.Safety_WorkspaceFile);
        var targetFile = Path.Combine(workspaceRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
        if (Path.Exists(targetFile))
        {
            FileSystemSafety.DeleteFileSafely(targetFile);
        }

        LinkFile(sourceFile, targetFile, relativePath, stats, forceIndependentCopy);
    }

    private static void LinkFile(
        string sourceFile,
        string targetFile,
        string relativePath,
        WorkspaceBuildStats stats,
        bool forceIndependentCopy = false,
        long? knownLength = null,
        bool? knownIsReadOnly = null,
        string? knownSourceVolume = null,
        string? knownWorkspaceVolume = null)
    {
        var length = knownLength ?? new FileInfo(sourceFile).Length;
        if (forceIndependentCopy || WorkspaceFileStrategy.MustCopy(
                relativePath,
                sourceFile,
                targetFile,
                length,
                knownSourceVolume,
                knownWorkspaceVolume))
        {
            CopyIndependentFile(sourceFile, targetFile, relativePath, stats, length, isRequiredLocalFile: true);
            return;
        }

        // A hard link shares the ReadOnly attribute with the source file. The next
        // workspace rebuild would then be unable to remove the link without also
        // changing the user's mod. Prefer a symlink; use a small local copy only
        // when Windows does not permit symbolic links on this machine.
        var isReadOnly = knownIsReadOnly ?? (File.GetAttributes(sourceFile) & FileAttributes.ReadOnly) != 0;
        if (isReadOnly)
        {
            if (TryCreateSymbolicFileLink(targetFile, sourceFile) && File.Exists(targetFile))
            {
                stats.RecordReadOnly(relativePath, WorkspaceFileKind.SymbolicLink, length);
                return;
            }

            if (Path.Exists(targetFile))
            {
                FileSystemSafety.DeleteFileSafely(targetFile);
            }

            CopyIndependentFile(sourceFile, targetFile, relativePath, stats, length, isReadOnlySource: true);
            return;
        }

        if (TryCreateHardLink(targetFile, sourceFile))
        {
            stats.Record(relativePath, WorkspaceFileKind.HardLink, length);
            return;
        }

        if (TryCreateSymbolicFileLink(targetFile, sourceFile) && File.Exists(targetFile))
        {
            stats.Record(relativePath, WorkspaceFileKind.SymbolicLink, length);
            return;
        }

        FileSystemSafety.DeleteFileSafely(targetFile);
        throw CreateLinkFailureException(sourceFile, targetFile);
    }

    private static void CopyIndependentFile(
        string sourceFile,
        string targetFile,
        string relativePath,
        WorkspaceBuildStats stats,
        long length,
        bool isReadOnlySource = false,
        bool isRequiredLocalFile = false)
    {
        if (isReadOnlySource && length >= LargeReadOnlyFallbackThresholdBytes)
        {
            EnsureSufficientFreeSpaceForReadOnlyFallback(targetFile, relativePath, length);
        }

        File.Copy(sourceFile, targetFile, overwrite: false);
        FileSystemSafety.ClearReadOnlyAttribute(targetFile);

        if (isRequiredLocalFile)
        {
            stats.RecordRequiredLocal(relativePath, length);
        }
        else if (isReadOnlySource)
        {
            stats.RecordReadOnly(relativePath, WorkspaceFileKind.LocalCopy, length);
        }
        else
        {
            stats.Record(relativePath, WorkspaceFileKind.LocalCopy, length);
        }
    }

    private static int DeleteReadOnlyWorkspaceFiles(string workspaceDirectory)
    {
        const uint deleteAccess = 0x00010000;
        const uint shareReadWriteDelete = 7;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;
        const int fileDispositionInfoEx = 21;
        const uint deletePosixIgnoreReadOnly = 0x1 | 0x2 | 0x10;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        var releasedFiles = 0;
        foreach (var file in Directory.EnumerateFiles(workspaceDirectory, "*", options))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                // Delete the directory entry without changing attributes shared with other hard links.
                using var handle = CreateFile(FileSystemSafety.ToWin32LongPath(file), deleteAccess, shareReadWriteDelete, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
                if (handle.IsInvalid)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                var flags = deletePosixIgnoreReadOnly;
                if (!SetFileInformationByHandle(handle, fileDispositionInfoEx, ref flags, sizeof(uint)))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                releasedFiles++;
            }
        }

        return releasedFiles;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(
        string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, int informationClass, ref uint flags, uint size);

    internal static void EnsureSufficientFreeSpaceForReadOnlyFallback(
        string targetFile,
        string relativePath,
        long requiredBytes,
        Func<string, long?>? getAvailableFreeSpace = null)
    {
        if (requiredBytes <= 0)
        {
            return;
        }

        var root = Path.GetPathRoot(Path.GetFullPath(targetFile));
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        long? availableBytes;
        try
        {
            availableBytes = getAvailableFreeSpace is not null
                ? getAvailableFreeSpace(root)
                : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return;
        }

        if (availableBytes is { } available && available < requiredBytes)
        {
            throw new IOException(LocalizedText.Format(
                Strings.Materializer_InsufficientSpaceReadOnlyFallbackFormat,
                GetVolumeDisplayName(targetFile),
                relativePath,
                WorkspaceStatus.FormatSize(requiredBytes),
                WorkspaceStatus.FormatSize(available),
                Environment.NewLine));
        }
    }

    private static IOException CreateLinkFailureException(string sourceFile, string targetFile)
    {
        var sourceVolume = GetVolumeDisplayName(sourceFile);
        var workspaceVolume = GetVolumeDisplayName(targetFile);
        var reason = !string.Equals(sourceVolume, workspaceVolume, StringComparison.OrdinalIgnoreCase)
            ? LocalizedText.Format(Strings.Materializer_CrossDriveReasonFormat, sourceVolume, workspaceVolume)
            : LocalizedText.Format(Strings.Materializer_LinkReasonFormat, sourceVolume);

        return new IOException(LocalizedText.Format(Strings.Materializer_LinkFailureFormat, Environment.NewLine, reason, workspaceVolume));
    }

    private static string GetVolumeDisplayName(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        return string.IsNullOrWhiteSpace(root) ? Strings.Materializer_UnknownVolume : root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool TryCreateHardLink(string targetFile, string existingFile)
    {
        try
        {
            return CreateHardLink(
                FileSystemSafety.ToWin32LongPath(targetFile),
                FileSystemSafety.ToWin32LongPath(existingFile),
                IntPtr.Zero);
        }
        catch { return false; }
    }

    private static bool TryCreateSymbolicFileLink(string targetFile, string existingFile)
    {
        try
        {
            return CreateSymbolicLink(
                FileSystemSafety.ToWin32LongPath(targetFile),
                FileSystemSafety.ToWin32LongPath(existingFile),
                0x2);
        }
        catch { return false; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CreateSymbolicLink(string lpSymlinkFileName, string lpTargetFileName, int dwFlags);

}

internal sealed class WorkspaceBuildStats
{
    private readonly Dictionary<string, WorkspaceFileStat> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WorkspaceFileKind> _readOnlyFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _requiredLocalFiles = new(StringComparer.OrdinalIgnoreCase);

    public int FileCount => _files.Count;
    public int LinkedFiles => _files.Values.Count(file => file.Kind == WorkspaceFileKind.HardLink);
    public int SymbolicLinkedFiles => _files.Values.Count(file => file.Kind == WorkspaceFileKind.SymbolicLink);
    public int ProtectedCopies => _files.Values.Count(file => file.Kind == WorkspaceFileKind.LocalCopy);
    public int RequiredLocalFiles => _requiredLocalFiles.Count;
    public int ReadOnlyHandledFiles => _readOnlyFiles.Count;
    public int ReadOnlySymbolicLinkedFiles => _readOnlyFiles.Values.Count(kind => kind == WorkspaceFileKind.SymbolicLink);
    public int ReadOnlyCopiedFiles => _readOnlyFiles.Values.Count(kind => kind == WorkspaceFileKind.LocalCopy);
    public long LogicalSizeBytes => _files.Values.Sum(file => file.Length);
    public long PhysicalSizeBytes => _files.Values.Where(file => file.Kind == WorkspaceFileKind.LocalCopy).Sum(file => file.Length);

    public void Record(string relativePath, WorkspaceFileKind kind, long length)
    {
        _files[relativePath] = new WorkspaceFileStat(kind, length);
        _readOnlyFiles.Remove(relativePath);
        _requiredLocalFiles.Remove(relativePath);
    }

    public void RecordReadOnly(string relativePath, WorkspaceFileKind kind, long length)
    {
        _files[relativePath] = new WorkspaceFileStat(kind, length);
        _readOnlyFiles[relativePath] = kind;
        _requiredLocalFiles.Remove(relativePath);
    }

    public void RecordRequiredLocal(string relativePath, long length)
    {
        _files[relativePath] = new WorkspaceFileStat(WorkspaceFileKind.LocalCopy, length);
        _readOnlyFiles.Remove(relativePath);
        _requiredLocalFiles.Add(relativePath);
    }
}

internal enum WorkspaceFileKind { HardLink, SymbolicLink, LocalCopy }
internal sealed record WorkspaceFileStat(WorkspaceFileKind Kind, long Length);
