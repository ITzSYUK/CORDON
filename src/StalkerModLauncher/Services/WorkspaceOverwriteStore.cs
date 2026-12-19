using System.Text.Json;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

internal static class WorkspaceOverwriteStore
{
    private const string BaselineFile = ".workspace-overwrite-baseline.json";
    private static readonly EnumerationOptions SafeFiles = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static void Capture(
        string workspace, string destination, IReadOnlyCollection<string> knownWritablePaths,
        CancellationToken cancellationToken)
    {
        var current = Path.Combine(workspace, "current");
        FileSystemSafety.EnsureNoDirectoryLinks(current);
        var manifest = WorkspaceManifestStore.Read(workspace);
        if (manifest?.Fingerprint is not { } fingerprint)
            return;
        if (fingerprint.Sources is not { Count: > 0 })
            throw new InvalidDataException(Strings.WorkspaceManifest_CacheUnreadable);

        var writablePaths = knownWritablePaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var originalFiles = new Dictionary<string, OriginalWorkspaceFile>(StringComparer.OrdinalIgnoreCase);
        var generatedFsgamePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(fingerprint.FsgameLaunchRelativePath))
        {
            generatedFsgamePaths.Add(fingerprint.FsgameLaunchRelativePath);
        }

        foreach (var layer in fingerprint.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var excluded = layer.ExcludedFiles.Select(FileSystemSafety.NormalizeRelativePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in layer.Files)
            {
                if (!excluded.Contains(file.RelativePath))
                {
                    originalFiles[file.RelativePath] = new OriginalWorkspaceFile(
                        Path.Combine(layer.RootPath, file.RelativePath),
                        file.Length,
                        file.LastWriteTimeUtcTicks);
                }
            }

            if (Path.IsPathFullyQualified(fingerprint.FsgameSourcePath) &&
                FileSystemSafety.IsDirectoryInside(fingerprint.FsgameSourcePath, layer.RootPath))
            {
                generatedFsgamePaths.Add(Path.GetRelativePath(layer.RootPath, fingerprint.FsgameSourcePath));
            }
        }

        var baseline = ReadBaseline(current);
        var updated = false;
        var overwrite = GetRoot(destination);
        foreach (var file in Directory.EnumerateFiles(current, "*", SafeFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(current, file);
            if (IsServiceFile(relative) ||
                writablePaths.Contains(relative) ||
                generatedFsgamePaths.Contains(relative))
                continue;
            var tracked = baseline.TryGetValue(relative, out var initialHash);
            if (!tracked &&
                originalFiles.TryGetValue(relative, out var original) &&
                !WasOriginalFileReplacedOrModified(file, relative, original))
                continue;

            var hash = ProfileWritableGameFileStore.Hash(file);
            if (tracked && hash == initialHash)
                continue;

            var stored = Resolve(overwrite, relative);
            FileSystemSafety.EnsureNoDirectoryLinks(Path.GetDirectoryName(stored)!);
            if (File.Exists(stored))
            {
                if (FileSystemSafety.IsLinkReparsePoint(stored))
                    throw new IOException(LocalizedText.Format(Strings.Copy_ThroughLinkForbiddenFormat, stored));

                var storedHash = ProfileWritableGameFileStore.Hash(stored);
                if (storedHash != hash && storedHash != initialHash)
                {
                    var backup = Path.Combine(destination, "diagnostics",
                        $"{Path.GetFileName(stored)}.conflict-{Guid.NewGuid():N}.bak");
                    ProfileWritableGameFileStore.CopyThroughTemporaryFile(stored, backup);
                }
                if (storedHash != hash)
                    ProfileWritableGameFileStore.CopyThroughTemporaryFile(file, stored);
            }
            else
            {
                ProfileWritableGameFileStore.CopyThroughTemporaryFile(file, stored);
            }
            baseline[relative] = hash;
            updated = true;
        }
        if (updated && FileSystemSafety.IsSameDirectory(workspace, destination))
            WriteBaseline(current, baseline);
    }

    public static bool NeedsRebuild(string current, string workspace, FileLayerPlan plan) =>
        ReadBaseline(current).Keys.Any(relative =>
            !CanRestore(relative, plan) || !File.Exists(Resolve(GetRoot(workspace), relative)));

    public static void Restore(
        string current, OverlayManifest manifest, FileLayerPlan plan, CancellationToken cancellationToken,
        WorkspaceBuildStats? stats = null)
    {
        var overwrite = manifest.WriteOverlayRoot;
        FileSystemSafety.EnsureNoDirectoryLinks(overwrite);
        var baseline = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(overwrite))
        {
            var writable = manifest.WritableFiles.Select(file => file.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(overwrite, "*", SafeFiles))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(overwrite, file);
                if (!CanRestore(relative, plan) || writable.Contains(relative) ||
                    manifest.Executable is { IsPinned: true } executable &&
                    relative.Equals(executable.RelativePath, StringComparison.OrdinalIgnoreCase))
                    continue;
                var target = Resolve(current, relative);
                var sourceLength = new FileInfo(file).Length;
                var hash = ProfileWritableGameFileStore.Hash(file);
                if (IsIdenticalLocalCopy(target, sourceLength, hash))
                {
                    baseline[relative] = hash;
                    stats?.RecordRequiredLocal(relative, sourceLength);
                    continue;
                }

                ProfileWritableGameFileStore.CopyThroughTemporaryFile(file, target);
                baseline[relative] = hash;
                stats?.RecordRequiredLocal(relative, sourceLength);
            }
        }
        if (baseline.Count > 0 || File.Exists(Path.Combine(current, BaselineFile)))
            WriteBaseline(current, baseline);
    }

    private static bool WasOriginalFileReplacedOrModified(
        string workspaceFile,
        string relativePath,
        OriginalWorkspaceFile original)
    {
        var hasWorkspaceIdentity = FileSystemSafety.TryGetFileIdentity(workspaceFile, out var workspaceIdentity);
        FileSystemSafety.FileIdentity sourceIdentity = default;
        var hasSourceIdentity = !string.IsNullOrWhiteSpace(original.SourcePath) &&
                                File.Exists(original.SourcePath) &&
                                FileSystemSafety.TryGetFileIdentity(original.SourcePath, out sourceIdentity);
        if (hasWorkspaceIdentity && hasSourceIdentity &&
            workspaceIdentity.VolumeSerialNumber == sourceIdentity.VolumeSerialNumber &&
            workspaceIdentity.FileIndex == sourceIdentity.FileIndex)
        {
            // Intact hard link to the source layer.
            return false;
        }

        var currentInfo = new FileInfo(workspaceFile);
        if (currentInfo.Length != original.Length)
        {
            return true;
        }

        var timestampChanged = currentInfo.LastWriteTimeUtc.Ticks != original.LastWriteTimeUtcTicks;
        if (!hasSourceIdentity)
        {
            return timestampChanged;
        }

        var isCopiedFile = WorkspaceFileStrategy.MustCopy(relativePath, original.SourcePath, workspaceFile);
        var expectedHardLinkBroken = hasWorkspaceIdentity &&
                                     workspaceIdentity.NumberOfLinks <= 1 &&
                                     !isCopiedFile &&
                                     (File.GetAttributes(original.SourcePath) & FileAttributes.ReadOnly) == 0;
        if (!timestampChanged && !expectedHardLinkBroken && !isCopiedFile)
        {
            return false;
        }

        return !string.Equals(
            ProfileWritableGameFileStore.Hash(workspaceFile),
            ProfileWritableGameFileStore.Hash(original.SourcePath),
            StringComparison.Ordinal);
    }

    private static bool IsIdenticalLocalCopy(string targetPath, long expectedLength, string expectedHash)
    {
        if (!File.Exists(targetPath) || FileSystemSafety.IsLinkReparsePoint(targetPath))
        {
            return false;
        }

        var targetInfo = new FileInfo(targetPath);
        if (targetInfo.Length != expectedLength)
        {
            return false;
        }

        if (FileSystemSafety.TryGetFileIdentity(targetPath, out var identity) && identity.NumberOfLinks > 1)
        {
            // Never assume an intact hard link is an independent local copy.
            return false;
        }

        return string.Equals(ProfileWritableGameFileStore.Hash(targetPath), expectedHash, StringComparison.Ordinal);
    }

    private readonly record struct OriginalWorkspaceFile(string SourcePath, long Length, long LastWriteTimeUtcTicks);

    private static bool CanRestore(string relative, FileLayerPlan plan) =>
        !IsServiceFile(relative) &&
        !(plan.UsesAnomalyAppDataAlias && AnomalyAppDataAlias.IsAppDataPath(relative)) &&
        !(plan.UsesSharedGameData && FileSystemSafety.IsDirectoryInside(
            Resolve(plan.BaseGame.RootPath, relative), plan.GameDataRoot)) &&
        !string.Equals(relative, plan.ManualFsgameSource?.RelativePath, StringComparison.OrdinalIgnoreCase) &&
        !(plan.UsesFsgameLaunchArgument &&
          relative.Equals(plan.FsgameLaunchRelativePath, StringComparison.OrdinalIgnoreCase));

    private static bool IsServiceFile(string relative) =>
        Path.GetFileName(relative).Equals("fsgame.ltx", StringComparison.OrdinalIgnoreCase) ||
        relative.Equals(BaselineFile, StringComparison.OrdinalIgnoreCase) ||
        relative.Equals(ProfileWritableGameFileStore.BaselineFileName, StringComparison.OrdinalIgnoreCase);

    private static string GetRoot(string workspace) =>
        Path.Combine(workspace, ProfileWritableGameFiles.DefaultOverwriteRootRelativePath);

    private static string Resolve(string root, string relative) =>
        FileSystemSafety.ResolvePathInside(root, relative, Strings.Safety_ProfileWritableFile);

    private static Dictionary<string, string> ReadBaseline(string current)
    {
        var path = Path.Combine(current, BaselineFile);
        if (!File.Exists(path))
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            return new Dictionary<string, string>(
                JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
                    ?? throw new InvalidDataException(Strings.Writable_BaselineInvalid),
                StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Strings.Writable_BaselineInvalid, ex);
        }
    }

    private static void WriteBaseline(string current, Dictionary<string, string> baseline) =>
        ProfileWritableGameFileStore.WriteBaselineFile(current, BaselineFile, baseline);
}
