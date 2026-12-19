namespace StalkerModLauncher.Services;

public static class WorkspaceFileStrategy
{
    internal const long MaxCopiedConfigBytes = 2L * 1024 * 1024;

    private static readonly HashSet<string> RootConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ini",
        ".cfg",
        ".toml",
        ".json"
    };

    private static readonly HashSet<string> McmConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ini",
        ".cfg",
        ".ltx",
        ".toml",
        ".json"
    };

    private static readonly HashSet<string> InjectorIniFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ReShade.ini",
        "ReShadePreset.ini",
        "enbseries.ini",
        "enblocal.ini",
        "dxgi.ini",
        "d3d9.ini",
        "d3d10.ini",
        "d3d11.ini",
        "opengl32.ini"
    };

    private static readonly string ScriptsPrefix =
        $"gamedata{Path.DirectorySeparatorChar}scripts{Path.DirectorySeparatorChar}";

    public static bool MustCopy(string relativePath)
    {
        var normalized = FileSystemSafety.NormalizeRelativePath(relativePath);
        return IsMandatoryCopy(normalized) || IsFrequentlyModifiedConfigPath(normalized);
    }

    public static bool MustCopy(
        string relativePath,
        string sourceFile,
        string workspaceFile,
        long? knownSourceLength = null,
        string? knownSourceVolume = null,
        string? knownWorkspaceVolume = null)
    {
        var normalized = FileSystemSafety.NormalizeRelativePath(relativePath);
        if (IsMandatoryCopy(normalized))
        {
            return true;
        }

        if (IsFrequentlyModifiedConfigPath(normalized) &&
            IsWithinConfigCopySizeLimit(sourceFile, knownSourceLength))
        {
            return true;
        }

        if (!normalized.StartsWith(ScriptsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var sourceVolume = knownSourceVolume ?? Path.GetPathRoot(Path.GetFullPath(sourceFile));
        var workspaceVolume = knownWorkspaceVolume ?? Path.GetPathRoot(Path.GetFullPath(workspaceFile));
        return !string.Equals(sourceVolume, workspaceVolume, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMandatoryCopy(string normalized)
    {
        var fileName = Path.GetFileName(normalized);
        return fileName.Equals("fsgame.ltx", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("AnomalyLauncher.cfg", StringComparison.OrdinalIgnoreCase) ||
               ProfileWritableGameFiles.Rules.Any(rule =>
                   rule.RelativePath.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsFrequentlyModifiedConfigPath(string normalized)
    {
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        var fileName = Path.GetFileName(normalized);
        var extension = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(extension))
        {
            return false;
        }

        if (!normalized.Contains(Path.DirectorySeparatorChar))
        {
            return RootConfigExtensions.Contains(extension);
        }

        if (extension.Equals(".ini", StringComparison.OrdinalIgnoreCase) &&
            (InjectorIniFileNames.Contains(fileName) ||
             normalized.StartsWith(@"enbseries\", StringComparison.OrdinalIgnoreCase) ||
             normalized.StartsWith(@"reshade\", StringComparison.OrdinalIgnoreCase) ||
             normalized.StartsWith(@"reshade-presets\", StringComparison.OrdinalIgnoreCase) ||
             IsBinDirectory(normalized)))
        {
            return true;
        }

        return (normalized.StartsWith(@"gamedata\configs\mcm\", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(@"gamedata\config\mcm\", StringComparison.OrdinalIgnoreCase)) &&
               McmConfigExtensions.Contains(extension);
    }

    private static bool IsBinDirectory(string normalized)
    {
        var separator = normalized.IndexOf(Path.DirectorySeparatorChar);
        if (separator <= 0)
        {
            return false;
        }

        var topDirectory = normalized[..separator];
        return topDirectory.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
               topDirectory.StartsWith("bin_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWithinConfigCopySizeLimit(string sourceFile, long? knownSourceLength = null)
    {
        if (knownSourceLength is { } length)
        {
            return length <= MaxCopiedConfigBytes;
        }

        try
        {
            var info = new FileInfo(sourceFile);
            return !info.Exists || info.Length <= MaxCopiedConfigBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
