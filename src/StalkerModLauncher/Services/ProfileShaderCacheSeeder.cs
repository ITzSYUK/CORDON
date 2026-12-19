using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

internal static class ProfileShaderCacheSeeder
{
    private static EnumerationOptions SafeEnumerationOptions { get; } = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static void Seed(
        FileLayerPlan layerPlan,
        string profileDataPath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sources = FindFinalCacheFiles(layerPlan, cancellationToken);
        if (sources.Count == 0)
        {
            return;
        }

        var destinationRoot = Path.Combine(profileDataPath, "shaders_cache");
        FileSystemSafety.EnsureNoDirectoryLinks(destinationRoot);
        var copied = 0;
        var failed = 0;

        foreach (var source in sources.Values.OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = FileSystemSafety.ResolvePathInside(
                destinationRoot,
                source.RelativePath,
                Strings.Safety_ProfileShaderCacheFile);

            try
            {
                var destinationDirectory = Path.GetDirectoryName(destination)!;
                FileSystemSafety.EnsureNoDirectoryLinks(destinationDirectory);
                if (Path.Exists(destination))
                {
                    if (FileSystemSafety.IsReparsePoint(destination))
                    {
                        throw new IOException(LocalizedText.Format(Strings.Copy_ThroughLinkForbiddenFormat, destination));
                    }

                    if (File.Exists(destination))
                    {
                        continue;
                    }
                }

                Directory.CreateDirectory(destinationDirectory);
                var temporary = destination + $".launcher-{Guid.NewGuid():N}.tmp";
                try
                {
                    File.Copy(source.FullPath, temporary, overwrite: false);
                    FileSystemSafety.ClearReadOnlyAttribute(temporary);
                    FileSystemSafety.PrepareOverwriteTarget(destination);
                    File.Move(temporary, destination, overwrite: true);
                    FileSystemSafety.ClearReadOnlyAttribute(destination);
                }
                finally
                {
                    FileSystemSafety.DeleteFileSafely(temporary);
                }

                copied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }

        if (copied > 0)
        {
            progress?.Report(LocalizedText.Format(Strings.Progress_ShaderCachePreparedFormat, copied));
        }

        if (failed > 0)
        {
            progress?.Report(LocalizedText.Format(Strings.Progress_ShaderCacheFailedFormat, failed));
        }
    }

    private static Dictionary<string, ShaderCacheSourceFile> FindFinalCacheFiles(
        FileLayerPlan layerPlan,
        CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, ShaderCacheSourceFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in layerPlan.SourceLayers.OrderBy(layer => layer.Order))
        {
            foreach (var cacheRoot in FindShaderCacheRoots(layer))
            {
                IEnumerable<string> cacheFiles;
                try
                {
                    cacheFiles = Directory.EnumerateFiles(cacheRoot, "*", SafeEnumerationOptions);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var cacheFile in cacheFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relativePath = Path.GetRelativePath(cacheRoot, cacheFile);
                    files[relativePath] = new ShaderCacheSourceFile(cacheFile, relativePath);
                }
            }
        }

        return files;
    }

    private static IEnumerable<string> FindShaderCacheRoots(FileLayer layer)
    {
        foreach (var appDataRoot in ProfileAppDataSourceLocator.EnumerateRoots(layer))
        {
            if (FileSystemSafety.IsReparsePoint(appDataRoot))
            {
                continue;
            }

            var cacheRoot = Path.Combine(appDataRoot, "shaders_cache");
            if (Directory.Exists(cacheRoot) && !FileSystemSafety.IsReparsePoint(cacheRoot))
            {
                yield return cacheRoot;
                yield break;
            }
        }
    }

    private sealed record ShaderCacheSourceFile(string FullPath, string RelativePath);
}
