using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

internal static class ProfileAppDataSourceLocator
{
    private static readonly string[] ConventionalRelativePaths =
    [
        "appdata",
        "userdata",
        "_appdata_",
        Path.Combine("bin", "_appdata_")
    ];

    public static IEnumerable<string> EnumerateRoots(FileLayer layer) =>
        EnumerateRoots(layer.RootPath);

    public static IEnumerable<string> EnumerateRoots(string layerRoot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var configuredRoot = TryResolveConfiguredRoot(layerRoot);
        if (configuredRoot is not null && Directory.Exists(configuredRoot) && seen.Add(configuredRoot))
        {
            yield return configuredRoot;
        }

        foreach (var relativePath in ConventionalRelativePaths)
        {
            var candidate = Path.GetFullPath(Path.Combine(layerRoot, relativePath));
            if (Directory.Exists(candidate) && seen.Add(candidate))
            {
                yield return candidate;
            }
        }
    }

    internal static string ResolveConfiguredRoot(string layerRoot)
    {
        var configDirectory = ProfileDataConfigurator.FindFileDirectory(layerRoot, "fsgame.ltx")
            ?? throw new FileNotFoundException(LocalizedText.Format(Strings.ProfileData_BaseFsgameMissingFormat, layerRoot));
        return ResolveConfiguredRootFromFile(Path.Combine(configDirectory, "fsgame.ltx"), layerRoot);
    }

    internal static string ResolveConfiguredRootFromFile(string configPath, string fsRoot) =>
        ResolveAlias(ReadAliases(configPath), "$app_data_root$", fsRoot);

    internal static Dictionary<string, string[]> ReadAliases(string configPath)
    {
        var aliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in XRayTextEncoding.ReadAllLines(configPath))
        {
            var content = line.Split(';', 2)[0];
            var assignment = content.IndexOf('=');
            if (assignment < 0) continue;
            aliases[content[..assignment].Trim()] = content[(assignment + 1)..]
                .Split('|', StringSplitOptions.TrimEntries);
        }
        return aliases;
    }

    internal static string ResolveAlias(
        IReadOnlyDictionary<string, string[]> aliases, string name, string fsRoot, string? appDataRoot = null)
    {
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return Resolve(name);

        string Resolve(string alias)
        {
            if (alias.Equals("$fs_root$", StringComparison.OrdinalIgnoreCase)) return Path.GetFullPath(fsRoot);
            if (appDataRoot is not null && alias.Equals("$app_data_root$", StringComparison.OrdinalIgnoreCase)) return appDataRoot;
            if (!visiting.Add(alias) || !aliases.TryGetValue(alias, out var parts) || parts.Length < 3)
            {
                throw new InvalidDataException(LocalizedText.Format(Strings.ProfileData_AliasInvalidFormat, alias));
            }

            var root = parts[2].Trim('"').Trim();
            if (!root.StartsWith('$') &&
                !Path.IsPathFullyQualified(root) &&
                !root.StartsWith(@"\\", StringComparison.Ordinal) &&
                !root.StartsWith("//", StringComparison.Ordinal))
            {
                root = root.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            if (string.IsNullOrWhiteSpace(root)) throw new InvalidDataException(LocalizedText.Format(Strings.ProfileData_AliasEmptyFormat, alias));
            var path = root.StartsWith('$') ? Resolve(root) : Path.GetFullPath(root, fsRoot);
            if (parts.Length > 3)
            {
                var subPath = parts[3].Trim('"').Trim().TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.IsNullOrWhiteSpace(subPath))
                {
                    path = Path.GetFullPath(subPath, path);
                }
            }
            visiting.Remove(alias);
            return path;
        }
    }

    private static string? TryResolveConfiguredRoot(string layerRoot)
    {
        try
        {
            return ResolveConfiguredRoot(layerRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return null;
        }
    }
}
