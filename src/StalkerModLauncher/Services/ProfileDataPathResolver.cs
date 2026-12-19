using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public static class ProfileDataPathResolver
{
    public static string GetGameDataRoot(ModProfile profile, string? workspacePath = null, string? gamePath = null)
    {
        string? automaticFsgameSourcePath = null;
        if (profile.UseBaseGameData &&
            !profile.IsStandalone &&
            string.IsNullOrWhiteSpace(profile.FsgameSourcePath))
        {
            try
            {
                if (FileLayerPlan.ResolveFsgameLaunchArgument(profile.LaunchArguments) is { } relativePath)
                {
                    automaticFsgameSourcePath = FileLayerPlan.ResolveFsgameSource(profile)?.FullPath
                        ?? throw new FileNotFoundException(
                LocalizedText.Format(Strings.Ready_FsltxMissingFormat, relativePath));
                }
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidDataException(ex.Message, ex);
            }
        }

        return GetGameDataRootCore(profile, workspacePath, gamePath, automaticFsgameSourcePath);
    }

    internal static string GetGameDataRoot(
        ModProfile profile,
        string workspacePath,
        string gamePath,
        string? automaticFsgameSourcePath)
    {
        return GetGameDataRootCore(profile, workspacePath, gamePath, automaticFsgameSourcePath);
    }

    private static string GetGameDataRootCore(
        ModProfile profile,
        string? workspacePath,
        string? gamePath,
        string? automaticFsgameSourcePath)
    {
        var workspace = workspacePath ?? profile.WorkspacePath;
        if (!profile.UseBaseGameData || profile.IsStandalone)
        {
            if (string.IsNullOrWhiteSpace(workspace))
            {
                return string.Empty;
            }

            var isolatedRoot = Path.Combine(workspace, "userdata");
            if (!profile.IsStandalone)
            {
                ProfileDataConfigurator.ValidateFsgameDataPath(isolatedRoot);
            }

            return isolatedRoot;
        }

        var baseGamePath = gamePath ?? profile.GameInstallPath;
        var root = ResolveConfiguredRoot(profile, baseGamePath, automaticFsgameSourcePath);
        for (var parent = new DirectoryInfo(root); parent is not null; parent = parent.Parent)
        {
            if (!FileSystemSafety.IsFileSystemRoot(parent.FullName) &&
                File.Exists(Path.Combine(parent.FullName, WorkspaceBuilder.RootMarkerFileName)))
                throw new InvalidDataException(LocalizedText.Format(Strings.ProfileData_ManagedRootFormat, root, parent.FullName));
        }
        if (!string.IsNullOrWhiteSpace(workspace) &&
            (FileSystemSafety.IsDirectoryInside(root, workspace) || FileSystemSafety.IsDirectoryInside(workspace, root)))
        {
            throw new InvalidDataException(Strings.ProfileData_OverlapsWorkspace);
        }
        if (!string.IsNullOrWhiteSpace(baseGamePath) && FileSystemSafety.IsDirectoryInside(baseGamePath, root))
        {
            throw new InvalidDataException(Strings.ProfileData_OverlapsGameRoot);
        }
        if (profile.Mods
            .Select(mod => mod.SourcePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Any(path => FileSystemSafety.IsDirectoryInside(path, root) ||
                         FileSystemSafety.IsDirectoryInside(root, path)))
        {
            throw new InvalidDataException(Strings.ProfileData_OverlapsMod);
        }
        ProfileDataConfigurator.ValidateFsgameDataPath(root);
        return root;
    }

    private static string ResolveConfiguredRoot(
        ModProfile profile,
        string baseGamePath,
        string? automaticFsgameSourcePath)
    {
        if (string.IsNullOrWhiteSpace(profile.FsgameSourcePath))
        {
            return string.IsNullOrWhiteSpace(automaticFsgameSourcePath)
                ? ProfileAppDataSourceLocator.ResolveConfiguredRoot(baseGamePath)
                : ProfileAppDataSourceLocator.ResolveConfiguredRootFromFile(automaticFsgameSourcePath, baseGamePath);
        }

        var configPath = Path.GetFullPath(profile.FsgameSourcePath.Trim());
        _ = ProfileExecutableSourceResolver.TryCreateSelection(profile, configPath)
            ?? throw new InvalidDataException(
                Strings.Fsgame_ManualOutsideLayers);
        return ProfileAppDataSourceLocator.ResolveConfiguredRootFromFile(configPath, baseGamePath);
    }

    public static IReadOnlyList<string> GetLogDirectories(ModProfile profile)
    {
        return GetDataRoots(profile)
            .Select(root => Path.Combine(root, "logs"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<string> GetSavedGameDirectories(ModProfile profile)
    {
        return GetDataRoots(profile)
            .Select(root => Path.Combine(root, "savedgames"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<string> GetScreenshotDirectories(ModProfile profile)
    {
        return GetDataRoots(profile)
            .Select(root => Path.Combine(root, "screenshots"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string[] GetDataRoots(ModProfile profile)
    {
        if (!profile.IsStandalone)
        {
            try
            {
                var root = GetGameDataRoot(profile);
                return string.IsNullOrWhiteSpace(root) ? [] : [root];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                // Preflight reports the invalid configuration; do not open an unrelated fallback folder.
                return [];
            }
        }

        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(profile.WorkspacePath))
        {
            roots.Add(Path.Combine(profile.WorkspacePath, "userdata"));
        }

        foreach (var modRoot in profile.Mods
                     .Where(mod => mod.IsEnabled && Directory.Exists(mod.SourcePath))
                     .Select(mod => Path.GetFullPath(mod.SourcePath)))
        {
            var configuredRoot = TryResolveFsgameAppDataRoot(profile, modRoot);
            if (configuredRoot is not null)
            {
                roots.Add(configuredRoot);
            }

            roots.Add(Path.Combine(modRoot, "appdata"));
            roots.Add(Path.Combine(modRoot, "userdata"));
            roots.Add(Path.Combine(modRoot, "_appdata_"));
            roots.Add(Path.Combine(modRoot, "bin", "_appdata_"));
            roots.Add(Path.Combine(modRoot, "bin_x64", "_appdata_"));
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? TryResolveFsgameAppDataRoot(ModProfile profile, string modRoot)
    {
        try
        {
            if (FileLayerPlan.ResolveFsgameLaunchArgument(profile.LaunchArguments, allowAbsolute: true) is { } argumentPath)
            {
                var workingDirectory = string.IsNullOrWhiteSpace(profile.WorkingDirectoryRelative)
                    ? modRoot
                    : Path.GetFullPath(profile.WorkingDirectoryRelative, modRoot);
                var candidates = Path.IsPathFullyQualified(argumentPath)
                    ? new[] { argumentPath }
                    : [Path.GetFullPath(argumentPath, workingDirectory), Path.GetFullPath(argumentPath, modRoot)];
                foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (File.Exists(candidate))
                    {
                        return ProfileAppDataSourceLocator.ResolveConfiguredRootFromFile(candidate, modRoot);
                    }
                }
            }

            return ProfileAppDataSourceLocator.ResolveConfiguredRoot(modRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or InvalidOperationException)
        {
            // Invalid fsgame.ltx should not prevent fallback path discovery.
            return null;
        }
    }
}
