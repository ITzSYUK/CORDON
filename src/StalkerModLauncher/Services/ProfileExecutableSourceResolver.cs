using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public sealed record ProfileFileSourceRoot(
    string RootPath,
    string DisplayName,
    int Order,
    bool CanPinExecutableSource,
    bool IsBaseGameRoot = false,
    ModEntry? Mod = null);

public sealed record ProfileExecutableSelection(
    string RelativePath,
    string SourceRootPath,
    string SourceName,
    bool PinsSource);

public static class ProfileExecutableSourceResolver
{
    public static ProfileExecutableSelection? TryCreateSelection(
        ModProfile profile,
        string selectedPath,
        bool includeWorkspace = false)
    {
        var roots = GetSourceRoots(profile, includeWorkspace)
            .Where(root => Directory.Exists(root.RootPath))
            .OrderByDescending(root => root.RootPath.Length);

        foreach (var root in roots)
        {
            if (!FileSystemSafety.IsDirectoryInside(selectedPath, root.RootPath))
            {
                continue;
            }

            var relative = Path.GetRelativePath(root.RootPath, selectedPath);
            if (string.IsNullOrEmpty(relative) || relative == "." || Path.IsPathRooted(relative))
            {
                continue;
            }

            return new ProfileExecutableSelection(
                relative,
                root.CanPinExecutableSource ? Path.GetFullPath(root.RootPath) : string.Empty,
                root.DisplayName,
                root.CanPinExecutableSource);
        }

        return null;
    }

    public static ProfileExecutableSelection? DetectAutomaticSelection(
        ModProfile profile,
        CancellationToken cancellationToken = default)
    {
        var roots = GetSourceRoots(profile)
            .Where(root => Directory.Exists(root.RootPath))
            .ToList();
        var detected = LaunchExecutableDetector.DetectBest(
            roots.Select(root => new LaunchExecutableSearchRoot(
                root.RootPath,
                root.DisplayName,
                root.Order,
                root.IsBaseGameRoot,
                root.Mod)),
            requestedRelativePath: null,
            cancellationToken: cancellationToken);

        return detected is null
            ? null
            : new ProfileExecutableSelection(
                detected.RelativePath,
                string.Empty,
                detected.SourceName,
                PinsSource: false);
    }

    public static ProfileExecutableSelection? TryResolveExistingAutomaticSelection(ModProfile profile)
    {
        if (profile.IsStandalone || string.IsNullOrWhiteSpace(profile.ExecutableRelativePath))
        {
            return null;
        }

        try
        {
            FileSystemSafety.EnsureRelativePath(profile.ExecutableRelativePath, Strings.Safety_AutomaticExecutable);
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        var sourceRoots = GetSourceRoots(profile, includeWorkspace: false)
            .Where(root => Directory.Exists(root.RootPath))
            .ToArray();
        foreach (var root in sourceRoots.Where(root => root.IsBaseGameRoot))
        {
            var launcherPath = AnomalyLauncherLocator.TryFind(root.RootPath);
            if (launcherPath is not null && !FileLayerPlan.IsExcluded(root.Mod, Path.GetFileName(launcherPath)))
            {
                return new ProfileExecutableSelection(
                    Path.GetFileName(launcherPath),
                    string.Empty,
                    root.DisplayName,
                    PinsSource: false);
            }
        }

        foreach (var root in sourceRoots
                     .Select((root, index) => (Root: root, Index: index))
                     .OrderByDescending(item => item.Root.Order)
                     .ThenByDescending(item => item.Index)
                     .Select(item => item.Root))
        {
            var candidate = FileSystemSafety.ResolvePathInside(
                root.RootPath,
                profile.ExecutableRelativePath,
                Strings.Safety_AutomaticExecutable);
            if (File.Exists(candidate) && !FileLayerPlan.IsExcluded(root.Mod, profile.ExecutableRelativePath))
            {
                return new ProfileExecutableSelection(
                    profile.ExecutableRelativePath,
                    string.Empty,
                    root.DisplayName,
                    PinsSource: false);
            }
        }

        return null;
    }

    public static ProfileFileSourceRoot? FindPinnedSourceRoot(ModProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.ExecutableSourcePath))
        {
            return null;
        }

        var pinnedPath = Path.GetFullPath(profile.ExecutableSourcePath);
        return GetSourceRoots(profile, includeWorkspace: false)
            .Where(root => root.CanPinExecutableSource && Directory.Exists(root.RootPath))
            .FirstOrDefault(root => FileSystemSafety.IsSameDirectory(root.RootPath, pinnedPath));
    }

    public static string DescribePinnedSource(ModProfile profile)
    {
        var root = FindPinnedSourceRoot(profile);
        return root is null
            ? Strings.Executable_AutomaticPriority
            : LocalizedText.Format(Strings.Executable_ManualSourceFormat, root.DisplayName);
    }

    public static IReadOnlyList<ProfileFileSourceRoot> GetSourceRoots(ModProfile profile, bool includeWorkspace = false)
    {
        var roots = new List<ProfileFileSourceRoot>();
        if (!profile.IsStandalone && Directory.Exists(profile.GameInstallPath))
        {
            roots.Add(new ProfileFileSourceRoot(
                Path.GetFullPath(profile.GameInstallPath),
                Strings.Layer_BaseGame,
                0,
                true,
                IsBaseGameRoot: true));
        }

        roots.AddRange(profile.Mods
            .Where(mod => mod.IsEnabled && Directory.Exists(mod.SourcePath))
            .OrderBy(mod => mod.Order)
            .Select(mod => new ProfileFileSourceRoot(
                Path.GetFullPath(mod.SourcePath),
                LocalizedText.Format(Strings.Layer_ModFormat, mod.Name),
                mod.Order,
                true,
                IsBaseGameRoot: profile.IsStandalone,
                Mod: profile.IsStandalone ? null : mod)));

        if (!profile.IsStandalone &&
            !string.IsNullOrWhiteSpace(profile.Mo2OverwritePath) &&
            Directory.Exists(profile.Mo2OverwritePath))
        {
            roots.Add(new ProfileFileSourceRoot(
                Path.GetFullPath(profile.Mo2OverwritePath),
                LocalizedText.Format(Strings.Layer_ModFormat, Strings.Layer_Mo2OverwriteFiles),
                profile.Mods.Count == 0 ? 1 : profile.Mods.Max(mod => mod.Order) + 1,
                CanPinExecutableSource: true));
        }

        if (includeWorkspace && !string.IsNullOrWhiteSpace(profile.WorkspacePath))
        {
            var currentWorkspace = Path.Combine(profile.WorkspacePath, "current");
            if (Directory.Exists(currentWorkspace))
            {
                roots.Add(new ProfileFileSourceRoot(
                    Path.GetFullPath(currentWorkspace),
                    "workspace",
                    int.MaxValue,
                    false));
            }
        }

        return roots;
    }
}
