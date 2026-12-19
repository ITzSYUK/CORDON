using System.Security.Cryptography;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json.Serialization;
using StalkerModLauncher.Models;

using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

internal static class WorkspaceSourceScanner
{
    public static WorkspaceSourceSnapshot Capture(FileLayerPlan plan, CancellationToken cancellationToken)
    {
        var game = CaptureDirectory(plan.BaseGame.RootPath, cancellationToken, plan.UsesAnomalyAppDataAlias);
        var mods = new Dictionary<string, DirectorySnapshot>();
        foreach (var layer in plan.Mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(layer.RootPath))
            {
                throw new DirectoryNotFoundException(LocalizedText.Format(Strings.Error_ModFolderNotFoundFormat, layer.RootPath));
            }

            mods.Add(layer.Id, CaptureDirectory(layer.RootPath, cancellationToken, plan.UsesAnomalyAppDataAlias));
        }

        return new WorkspaceSourceSnapshot(game, mods);
    }

    public static WorkspaceBuildFingerprint CreateBuildFingerprint(
        string formatVersion,
        ModProfile profile,
        WorkspaceSourceSnapshot snapshot,
        FileLayerPlan plan)
    {
        var fingerprint = new WorkspaceBuildFingerprint
        {
            FormatVersion = formatVersion,
            ExecutableRelativePath = profile.ExecutableRelativePath,
            ExecutableSourcePath = profile.ExecutableSourcePath,
            FsgameSourcePath = profile.FsgameSourcePath,
            FsgameLaunchRelativePath = plan.UsesFsgameLaunchArgument ? plan.FsgameLaunchRelativePath : string.Empty,
            ProfileMode = profile.IsStandalone ? "standalone" : "overlay",
            WorkspacePath = Path.GetDirectoryName(plan.UserData.RootPath)!,
            Layers = plan.SourceLayers
                .Select(layer => new WorkspaceBuildLayerFingerprint
                {
                    Kind = layer.Kind.ToString(),
                    Id = layer.Id,
                    DisplayName = FileLayerPlan.GetDisplayName(layer),
                    RootPath = layer.RootPath,
                    Order = layer.Order
                })
                .ToList()
        };

        fingerprint.Sources.Add(CreateSourceFingerprint(
            plan.BaseGame,
            snapshot.Game,
            excludedFiles: []));
        foreach (var layer in plan.Mods)
        {
            var mod = layer.Mod!;
            if (snapshot.Mods.TryGetValue(layer.Id, out var modSnapshot))
            {
                fingerprint.Sources.Add(CreateSourceFingerprint(
                    layer,
                    modSnapshot,
                    mod.ExcludedFiles
                        .Select(FileSystemSafety.NormalizeRelativePath)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)));
            }
        }

        fingerprint.Signature = ComputeSignature(fingerprint);
        return fingerprint;
    }

    private static WorkspaceBuildSourceFingerprint CreateSourceFingerprint(
        FileLayer layer,
        DirectorySnapshot snapshot,
        IEnumerable<string> excludedFiles)
    {
        return new WorkspaceBuildSourceFingerprint
        {
            LayerId = layer.Id,
            DisplayName = FileLayerPlan.GetDisplayName(layer),
            RootPath = snapshot.RootPath,
            ExcludedFiles = excludedFiles.ToList(),
            Directories = snapshot.Directories.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            Files = snapshot.Files
                .Select(file => new WorkspaceBuildFileFingerprint
                {
                    RelativePath = file.RelativePath,
                    Length = file.Length,
                    LastWriteTimeUtcTicks = file.LastWriteTimeUtcTicks
                })
                .ToList()
        };
    }

    private static string ComputeSignature(WorkspaceBuildFingerprint fingerprint)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var pipe = "|"u8;
        var newLine = Encoding.UTF8.GetBytes(Environment.NewLine);
        var byteBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            AppendLine(fingerprint.FormatVersion);
            foreach (var layer in fingerprint.Layers)
            {
                AppendText(layer.Kind);
                hasher.AppendData(pipe);
                AppendInt(layer.Order);
                hasher.AppendData(pipe);
                AppendText(layer.Id);
                hasher.AppendData(pipe);
                AppendLine(layer.RootPath);
            }

            AppendLine(fingerprint.ExecutableRelativePath);
            AppendLine(fingerprint.ExecutableSourcePath);
            AppendLine(fingerprint.FsgameSourcePath);
            AppendLine(fingerprint.FsgameLaunchRelativePath);
            AppendLine(fingerprint.ProfileMode);
            AppendLine(fingerprint.WorkspacePath);

            foreach (var source in fingerprint.Sources)
            {
                AppendText(source.LayerId);
                hasher.AppendData(pipe);
                AppendLine(source.RootPath);
                foreach (var excluded in source.ExcludedFiles)
                {
                    hasher.AppendData("excluded|"u8);
                    AppendLine(excluded);
                }

                foreach (var directory in source.Directories)
                {
                    hasher.AppendData("directory|"u8);
                    AppendLine(directory);
                }

                foreach (var file in source.Files)
                {
                    AppendText(file.RelativePath);
                    hasher.AppendData(pipe);
                    AppendLong(file.Length);
                    hasher.AppendData(pipe);
                    AppendLong(file.LastWriteTimeUtcTicks);
                    hasher.AppendData(newLine);
                }
            }

            return Convert.ToHexString(hasher.GetHashAndReset());
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(byteBuffer);
        }

        void AppendText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
            if (maxBytes > byteBuffer.Length)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(byteBuffer);
                byteBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes);
            }

            var written = Encoding.UTF8.GetBytes(text, byteBuffer);
            hasher.AppendData(byteBuffer.AsSpan(0, written));
        }

        void AppendLine(string text)
        {
            AppendText(text);
            hasher.AppendData(newLine);
        }

        void AppendInt(int value)
        {
            Span<byte> buf = stackalloc byte[32];
            System.Buffers.Text.Utf8Formatter.TryFormat(value, buf, out var written);
            hasher.AppendData(buf[..written]);
        }

        void AppendLong(long value)
        {
            Span<byte> buf = stackalloc byte[32];
            System.Buffers.Text.Utf8Formatter.TryFormat(value, buf, out var written);
            hasher.AppendData(buf[..written]);
        }
    }

    private static DirectorySnapshot CaptureDirectory(string directoryPath, CancellationToken cancellationToken, bool skipAppData = false)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        var directories = new List<string>();
        var files = new List<SourceFileSnapshot>();
        var enumerable = new FileSystemEnumerable<ScannedEntry>(
            fullRoot,
            (ref FileSystemEntry entry) =>
            {
                var fullPath = entry.ToFullPath();
                return entry.IsDirectory
                    ? new ScannedEntry(fullPath, IsDirectory: true, 0, 0, IsReadOnly: false)
                    : new ScannedEntry(
                        fullPath,
                        IsDirectory: false,
                        entry.Length,
                        entry.LastWriteTimeUtc.Ticks,
                        (entry.Attributes & FileAttributes.ReadOnly) != 0);
            },
            SafeEnumerationOptions);
        if (skipAppData)
        {
            bool KeepEntry(ref FileSystemEntry entry) =>
                entry.Directory.Length != fullRoot.Length || !entry.FileName.Equals("appdata", StringComparison.OrdinalIgnoreCase);

            enumerable.ShouldIncludePredicate = KeepEntry;
            enumerable.ShouldRecursePredicate = KeepEntry;
        }

        foreach (var entry in enumerable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(fullRoot, entry.FullPath);
            if (entry.IsDirectory)
            {
                directories.Add(relativePath);
                continue;
            }

            files.Add(new SourceFileSnapshot(
                entry.FullPath,
                relativePath,
                entry.Length,
                entry.LastWriteTimeUtcTicks,
                entry.IsReadOnly));
        }

        return new DirectorySnapshot(
            fullRoot,
            directories,
            files.OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private readonly record struct ScannedEntry(
        string FullPath,
        bool IsDirectory,
        long Length,
        long LastWriteTimeUtcTicks,
        bool IsReadOnly);

    internal static IEnumerable<FileSystemInfo> EnumerateEntries(string root, bool skipAppData)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!skipAppData)
            return new DirectoryInfo(fullRoot).EnumerateFileSystemInfos("*", SafeEnumerationOptions);

        return new FileSystemEnumerable<FileSystemInfo>(fullRoot,
            (ref FileSystemEntry entry) => entry.ToFileSystemInfo(), SafeEnumerationOptions)
        {
            ShouldIncludePredicate = KeepEntry,
            ShouldRecursePredicate = KeepEntry
        };

        bool KeepEntry(ref FileSystemEntry entry) =>
            entry.Directory.Length != fullRoot.Length || !entry.FileName.Equals("appdata", StringComparison.OrdinalIgnoreCase);
    }

    private static EnumerationOptions SafeEnumerationOptions { get; } = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

}

internal sealed record WorkspaceSourceSnapshot(
    DirectorySnapshot Game,
    IReadOnlyDictionary<string, DirectorySnapshot> Mods);

internal sealed record DirectorySnapshot(
    string RootPath,
    IReadOnlyList<string> Directories,
    IReadOnlyList<SourceFileSnapshot> Files);

internal sealed record SourceFileSnapshot(
    string FullPath,
    string RelativePath,
    long Length,
    long LastWriteTimeUtcTicks,
    bool IsReadOnly = false);

internal sealed class WorkspaceBuildFingerprint
{
    [JsonIgnore]
    public string Signature { get; set; } = string.Empty;
    public string FormatVersion { get; set; } = string.Empty;
    public string ExecutableRelativePath { get; set; } = string.Empty;
    public string ExecutableSourcePath { get; set; } = string.Empty;
    public string FsgameSourcePath { get; set; } = string.Empty;
    public string FsgameLaunchRelativePath { get; set; } = string.Empty;
    public string ProfileMode { get; set; } = string.Empty;
    public string WorkspacePath { get; set; } = string.Empty;
    public List<WorkspaceBuildLayerFingerprint> Layers { get; set; } = [];
    public List<WorkspaceBuildSourceFingerprint> Sources { get; set; } = [];
}

internal sealed class WorkspaceBuildLayerFingerprint
{
    public string Kind { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string RootPath { get; set; } = string.Empty;
    public int Order { get; set; }
}

internal sealed class WorkspaceBuildSourceFingerprint
{
    public string LayerId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string RootPath { get; set; } = string.Empty;
    public List<string> ExcludedFiles { get; set; } = [];
    public List<string> Directories { get; set; } = [];
    public List<WorkspaceBuildFileFingerprint> Files { get; set; } = [];
}

internal sealed class WorkspaceBuildFileFingerprint
{
    public string RelativePath { get; set; } = string.Empty;
    public long Length { get; set; }
    public long LastWriteTimeUtcTicks { get; set; }
}
