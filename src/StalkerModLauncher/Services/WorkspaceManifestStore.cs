using System.Text.Json;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Models;

namespace StalkerModLauncher.Services;

internal static class WorkspaceManifestStore
{
    private const string ManifestFileName = "build-manifest.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private static readonly EnumerationOptions WorkspaceScanOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static WorkspaceBuildManifest? Read(string workspaceRoot)
    {
        var path = Path.Combine(workspaceRoot, ManifestFileName);
        if (!File.Exists(path)) return null;
        FileSystemSafety.EnsureNoDirectoryLinks(workspaceRoot);
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<WorkspaceBuildManifest>(stream)
                ?? throw new InvalidDataException(Strings.WorkspaceManifest_CacheUnreadable);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Strings.WorkspaceManifest_CacheUnreadable, ex);
        }
    }

    public static string? TryGetCachedExecutable(
        string workspaceRoot,
        string currentWorkspace,
        ModProfile profile,
        WorkspaceBuildFingerprint buildFingerprint,
        FileLayerPlan fileLayerPlan,
        IReadOnlySet<string> deletedPaths,
        IProgress<string> progress,
        CancellationToken cancellationToken) =>
        TryInspectCache(
            workspaceRoot,
            currentWorkspace,
            profile,
            buildFingerprint,
            fileLayerPlan,
            deletedPaths,
            progress,
            cancellationToken).ExecutablePath;

    internal static WorkspaceCacheInspection TryInspectCache(
        string workspaceRoot,
        string currentWorkspace,
        ModProfile profile,
        WorkspaceBuildFingerprint buildFingerprint,
        FileLayerPlan fileLayerPlan,
        IReadOnlySet<string> deletedPaths,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(workspaceRoot, ManifestFileName);
        if (!Directory.Exists(currentWorkspace))
        {
            progress.Report(Strings.WorkspaceManifest_CurrentMissing);
            return new WorkspaceCacheInspection(null, null, null, null);
        }

        if (!File.Exists(manifestPath))
        {
            progress.Report(Strings.WorkspaceManifest_CacheMissing);
            return new WorkspaceCacheInspection(null, null, null, null);
        }

        try
        {
            WorkspaceBuildManifest? manifest;
            using (var stream = File.OpenRead(manifestPath))
            {
                manifest = JsonSerializer.Deserialize<WorkspaceBuildManifest>(stream);
            }

            if (!string.Equals(manifest?.Signature, buildFingerprint.Signature, StringComparison.Ordinal))
            {
                ReportFingerprintChanges(manifest?.Fingerprint, buildFingerprint, progress);
                return new WorkspaceCacheInspection(null, manifest, null, null);
            }

            var executablePath = Path.Combine(currentWorkspace, profile.ExecutableRelativePath);
            if (fileLayerPlan.UsesAnomalyAppDataAlias && new DirectoryInfo(Path.Combine(currentWorkspace, "appdata")).LinkTarget is null)
            {
                progress.Report(Strings.WorkspaceManifest_CacheMissing);
                return new WorkspaceCacheInspection(null, manifest, null, null);
            }
            if (!File.Exists(executablePath))
            {
                progress.Report(Strings.WorkspaceManifest_ExecutableMissing);
                return new WorkspaceCacheInspection(null, manifest, null, null);
            }

            var (existingDirectories, existingFiles) = ScanExistingWorkspaceEntries(currentWorkspace, cancellationToken);
            var excludedByLayerId = fileLayerPlan.SourceLayers.ToDictionary(
                layer => layer.Id,
                FileLayerPlan.CreateExcludedSet);
            var checkedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var checkedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in buildFingerprint.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var excludedSet = excludedByLayerId.GetValueOrDefault(source.LayerId);
                var missingEntry = source.Directories.FirstOrDefault(relativePath =>
                    checkedDirectories.Add(relativePath) && !existingDirectories.Contains(relativePath));
                if (missingEntry is null)
                {
                    foreach (var file in source.Files)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if ((excludedSet is null || !excludedSet.Contains(FileSystemSafety.NormalizeRelativePath(file.RelativePath))) &&
                            !deletedPaths.Contains(file.RelativePath) &&
                            checkedFiles.Add(file.RelativePath) &&
                            !existingFiles.ContainsKey(file.RelativePath))
                        {
                            missingEntry = file.RelativePath;
                            break;
                        }
                    }
                }

                if (missingEntry is not null)
                {
                    progress.Report(LocalizedText.Format(
                        Strings.WorkspaceManifest_RebuildReasonFormat,
                        LocalizedText.Format(Strings.Check_NotFoundFormat, Path.Combine(currentWorkspace, missingEntry))));
                    return new WorkspaceCacheInspection(null, manifest, existingDirectories, existingFiles);
                }
            }

            progress.Report(Strings.WorkspaceManifest_Current);
            return new WorkspaceCacheInspection(executablePath, manifest, existingDirectories, existingFiles);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            progress.Report(Strings.WorkspaceManifest_CacheUnreadable);
            return new WorkspaceCacheInspection(null, null, null, null);
        }
    }

    internal static (HashSet<string> Directories, Dictionary<string, FileAttributes> Files) ScanExistingWorkspaceEntries(
        string currentWorkspace,
        CancellationToken cancellationToken)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentWorkspace));
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, FileAttributes>(StringComparer.OrdinalIgnoreCase);
        var entries = new System.IO.Enumeration.FileSystemEnumerable<(string RelativePath, bool IsDirectory, FileAttributes Attributes)>(
            fullRoot,
            (ref System.IO.Enumeration.FileSystemEntry entry) =>
                (Path.GetRelativePath(fullRoot, entry.ToFullPath()), entry.IsDirectory, entry.Attributes),
            WorkspaceScanOptions);
        foreach (var (relativePath, isDirectory, attributes) in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (isDirectory)
            {
                directories.Add(relativePath);
            }
            else
            {
                files[relativePath] = attributes;
            }
        }

        return (directories, files);
    }

    public static void Write(
        string workspaceRoot,
        WorkspaceBuildFingerprint buildFingerprint,
        WorkspaceBuildStats stats)
    {
        var manifest = new WorkspaceBuildManifest
        {
            Signature = buildFingerprint.Signature,
            Fingerprint = buildFingerprint,
            BuiltAtUtc = DateTime.UtcNow,
            FileCount = stats.FileCount,
            HardLinkCount = stats.LinkedFiles,
            SymbolicLinkCount = stats.SymbolicLinkedFiles,
            LocalFileCount = stats.ProtectedCopies,
            LogicalSizeBytes = stats.LogicalSizeBytes,
            PhysicalSizeBytes = stats.PhysicalSizeBytes,
            HasStatistics = true
        };
        using var stream = File.Create(Path.Combine(workspaceRoot, ManifestFileName));
        JsonSerializer.Serialize(stream, manifest, JsonOptions);
    }

    private static void ReportFingerprintChanges(
        WorkspaceBuildFingerprint? previous,
        WorkspaceBuildFingerprint current,
        IProgress<string> progress)
    {
        var changes = DescribeFingerprintChanges(previous, current);
        progress.Report(LocalizedText.Format(Strings.WorkspaceManifest_RebuildReasonFormat, changes[0]));
        foreach (var change in changes.Skip(1))
        {
            progress.Report(LocalizedText.Format(Strings.WorkspaceManifest_AdditionalReasonFormat, change));
        }
    }

    internal static IReadOnlyList<string> DescribeFingerprintChanges(
        WorkspaceBuildFingerprint? previous,
        WorkspaceBuildFingerprint current)
    {
        if (previous is null)
        {
            return [Strings.WorkspaceManifest_DiagnosticFormatChanged];
        }

        var changes = new List<string>();
        if (!string.Equals(previous.FormatVersion, current.FormatVersion, StringComparison.Ordinal))
        {
            changes.Add(LocalizedText.Format(Strings.WorkspaceManifest_FormatChangedFormat, previous.FormatVersion, current.FormatVersion));
        }

        if (!string.Equals(
                previous.ExecutableRelativePath,
                current.ExecutableRelativePath,
                StringComparison.OrdinalIgnoreCase))
        {
            changes.Add(LocalizedText.Format(Strings.WorkspaceManifest_ExecutableChangedFormat, DisplayValue(previous.ExecutableRelativePath), DisplayValue(current.ExecutableRelativePath)));
        }

        if (!string.Equals(
                previous.ExecutableSourcePath,
                current.ExecutableSourcePath,
                StringComparison.OrdinalIgnoreCase))
        {
            changes.Add(LocalizedText.Format(Strings.WorkspaceManifest_SourceChangedFormat, DisplayValue(previous.ExecutableSourcePath, Strings.WorkspaceManifest_Auto), DisplayValue(current.ExecutableSourcePath, Strings.WorkspaceManifest_Auto)));
        }

        if (!string.Equals(previous.ProfileMode, current.ProfileMode, StringComparison.Ordinal))
        {
            changes.Add(LocalizedText.Format(Strings.WorkspaceManifest_ProfileModeChangedFormat, previous.ProfileMode, current.ProfileMode));
        }

        AddLayerChanges(previous.Layers, current.Layers, changes);
        AddSourceChanges(previous.Sources, current.Sources, changes);
        if (changes.Count == 0)
        {
            changes.Add(Strings.WorkspaceManifest_InputsChanged);
        }

        const int maximumReportedChanges = 6;
        if (changes.Count <= maximumReportedChanges)
        {
            return changes;
        }

        return
        [
            .. changes.Take(maximumReportedChanges),
            LocalizedText.Format(Strings.WorkspaceManifest_MoreChangesFormat, changes.Count - maximumReportedChanges)
        ];
    }

    private static void AddLayerChanges(
        IReadOnlyList<WorkspaceBuildLayerFingerprint> previous,
        IReadOnlyList<WorkspaceBuildLayerFingerprint> current,
        List<string> changes)
    {
        var previousIds = previous.Select(layer => layer.Id).ToArray();
        var currentIds = current.Select(layer => layer.Id).ToArray();
        if (!previousIds.ToHashSet(StringComparer.Ordinal).SetEquals(currentIds))
        {
            changes.Add(Strings.WorkspaceManifest_LayersChanged);
            return;
        }

        if (!previousIds.SequenceEqual(currentIds, StringComparer.Ordinal))
        {
            changes.Add(Strings.WorkspaceManifest_ModOrderChanged);
        }

        var previousById = previous.ToDictionary(layer => layer.Id, StringComparer.Ordinal);
        foreach (var layer in current)
        {
            if (!previousById.TryGetValue(layer.Id, out var oldLayer))
            {
                continue;
            }

            if (!string.Equals(oldLayer.RootPath, layer.RootPath, StringComparison.OrdinalIgnoreCase))
            {
                changes.Add(LocalizedText.Format(Strings.WorkspaceManifest_LayerPathChangedFormat, layer.DisplayName, oldLayer.RootPath, layer.RootPath));
            }
            else if (oldLayer.Order != layer.Order)
            {
                changes.Add(LocalizedText.Format(Strings.WorkspaceManifest_LayerPriorityChangedFormat, layer.DisplayName, oldLayer.Order, layer.Order));
            }
        }
    }

    private static void AddSourceChanges(
        IReadOnlyList<WorkspaceBuildSourceFingerprint> previous,
        IReadOnlyList<WorkspaceBuildSourceFingerprint> current,
        List<string> changes)
    {
        var previousSources = previous.ToDictionary(source => source.LayerId, StringComparer.Ordinal);
        foreach (var source in current)
        {
            if (!previousSources.TryGetValue(source.LayerId, out var oldSource))
            {
                continue;
            }

            if (!oldSource.ExcludedFiles.SequenceEqual(source.ExcludedFiles, StringComparer.OrdinalIgnoreCase))
            {
                changes.Add(LocalizedText.Format(Strings.WorkspaceManifest_ExclusionsChangedFormat, source.DisplayName));
            }

            AddFileChanges(oldSource, source, changes);
        }
    }

    private static void AddFileChanges(
        WorkspaceBuildSourceFingerprint previous,
        WorkspaceBuildSourceFingerprint current,
        List<string> changes)
    {
        var oldFiles = previous.Files.ToDictionary(file => file.RelativePath, StringComparer.OrdinalIgnoreCase);
        var newFiles = current.Files.ToDictionary(file => file.RelativePath, StringComparer.OrdinalIgnoreCase);
        foreach (var file in current.Files)
        {
            if (!oldFiles.TryGetValue(file.RelativePath, out var oldFile))
            {
                changes.Add(LocalizedText.Format(Strings.WorkspaceManifest_FileAddedFormat, current.DisplayName, file.RelativePath));
            }
            else if (oldFile.Length != file.Length ||
                     oldFile.LastWriteTimeUtcTicks != file.LastWriteTimeUtcTicks)
            {
                changes.Add(LocalizedText.Format(Strings.WorkspaceManifest_FileChangedFormat, current.DisplayName, file.RelativePath));
            }
        }

        foreach (var file in previous.Files)
        {
            if (!newFiles.ContainsKey(file.RelativePath))
            {
                changes.Add(LocalizedText.Format(Strings.WorkspaceManifest_FileRemovedFormat, current.DisplayName, file.RelativePath));
            }
        }
    }

    private static string DisplayValue(string value, string? emptyValue = null) =>
        string.IsNullOrWhiteSpace(value) ? emptyValue ?? Strings.WorkspaceManifest_NotSet : value;
}

internal sealed record WorkspaceCacheInspection(
    string? ExecutablePath,
    WorkspaceBuildManifest? Manifest,
    HashSet<string>? ExistingDirectories,
    Dictionary<string, FileAttributes>? ExistingFiles);

internal sealed class WorkspaceBuildManifest
{
    public string Signature { get; set; } = string.Empty;
    public WorkspaceBuildFingerprint? Fingerprint { get; set; }
    public DateTime BuiltAtUtc { get; set; }
    public bool HasStatistics { get; set; }
    public int FileCount { get; set; }
    public int HardLinkCount { get; set; }
    public int SymbolicLinkCount { get; set; }
    public int LocalFileCount { get; set; }
    public long LogicalSizeBytes { get; set; }
    public long PhysicalSizeBytes { get; set; }
}
