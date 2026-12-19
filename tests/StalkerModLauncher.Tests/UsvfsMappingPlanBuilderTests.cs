using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class UsvfsMappingPlanBuilderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "StalkerModLauncherUsvfsMappingTests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void BuildUsesPhysicalBaseGameAndMapsOnlyModsToVirtualRootInPriorityOrder()
    {
        var game = CreateDirectory("game");
        var firstMod = CreateDirectory("mod1");
        var patch = CreateDirectory("mod2");
        var workspace = CreateDirectory("workspace");
        var profile = new ModProfile
        {
            Name = "Layered",
            GameInstallPath = game
        };
        profile.Mods.Add(new ModEntry
        {
            Id = "mod1",
            Name = "Main mod",
            SourcePath = firstMod,
            IsEnabled = true,
            Order = 1
        });
        profile.Mods.Add(new ModEntry
        {
            Id = "mod2",
            Name = "Patch",
            SourcePath = patch,
            IsEnabled = true,
            Order = 2
        });
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);

        var plan = UsvfsMappingPlanBuilder.Build(layerPlan, manifest);

        Assert.Equal(Path.GetFullPath(game), plan.VirtualRoot);
        Assert.Equal(
            [Path.GetFullPath(firstMod), Path.GetFullPath(patch)],
            plan.Operations
                .Where(operation => operation.SourceName != Strings.Layer_ProfileOverwrite)
                .Select(operation => operation.SourcePath)
                .ToArray());
        Assert.DoesNotContain(
            plan.Operations,
            operation => string.Equals(operation.SourcePath, plan.VirtualRoot, StringComparison.OrdinalIgnoreCase));
        Assert.All(
            plan.Operations.Where(operation => operation.SourceName != Strings.Layer_ProfileOverwrite),
            operation => Assert.Equal(Path.GetFullPath(game), operation.DestinationPath));
    }

    [Fact]
    public void BuildAddsProfileOverwriteAsCreateTargetAtHighestPriority()
    {
        var game = CreateDirectory("game");
        var workspace = CreateDirectory("workspace");
        var profile = new ModProfile
        {
            Name = "Layered",
            GameInstallPath = game
        };
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);

        var plan = UsvfsMappingPlanBuilder.Build(layerPlan, manifest);

        var overwrite = Assert.Single(plan.Operations, operation => operation.SourceName == Strings.Layer_ProfileOverwrite);
        Assert.Equal(UsvfsMappingKind.DirectoryStatic, overwrite.Kind);
        Assert.Equal(Path.GetFullPath(manifest.WriteOverlayRoot), overwrite.SourcePath);
        Assert.Equal(Path.GetFullPath(game), overwrite.DestinationPath);
        Assert.True(overwrite.MonitorChanges);
        Assert.True(overwrite.CreateTarget);
    }

    [Fact]
    public void BuildMapsBaseGameWhenUsingSeparateBootstrapVirtualRoot()
    {
        var game = CreateDirectory("game");
        var mod = CreateDirectory("mod");
        var workspace = CreateDirectory("workspace");
        var virtualRoot = CreateDirectory("bootstrap-root");
        var profile = new ModProfile { Name = "Layered", GameInstallPath = game };
        profile.Mods.Add(new ModEntry
        {
            Id = "mod",
            Name = "Mod",
            SourcePath = mod,
            IsEnabled = true,
            Order = 1
        });
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);

        var plan = UsvfsMappingPlanBuilder.Build(layerPlan, manifest, virtualRoot);

        Assert.Equal(Path.GetFullPath(virtualRoot), plan.VirtualRoot);
        Assert.Equal(
            [Path.GetFullPath(game), Path.GetFullPath(mod), Path.GetFullPath(manifest.WriteOverlayRoot)],
            plan.Operations.Select(operation => operation.SourcePath).ToArray());
        Assert.All(plan.Operations, operation => Assert.Equal(Path.GetFullPath(virtualRoot), operation.DestinationPath));
    }

    [Fact]
    public void BuildDoesNotMapProfileUserdataWhenGameDataIsShared()
    {
        var game = CreateDirectory("shared-game");
        var workspace = CreateDirectory("shared-workspace");
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true| false| $fs_root$| userdata\\");
        var profile = new ModProfile
        {
            Name = "Shared data",
            GameInstallPath = game,
            UseBaseGameData = true
        };
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        Directory.CreateDirectory(Path.Combine(manifest.WriteOverlayRoot, "userdata", "savedgames"));
        File.WriteAllText(Path.Combine(manifest.WriteOverlayRoot, "fsgame.ltx"), "profile config");

        var plan = UsvfsMappingPlanBuilder.Build(layerPlan, manifest);

        var target = Assert.Single(plan.Operations, operation => operation.DestinationPath == Path.Combine(game, "userdata"));
        Assert.Equal(Path.Combine(game, "userdata"), Path.TrimEndingDirectorySeparator(target.SourcePath));
        Assert.True(target.CreateTarget);
        Assert.False(target.Recursive);
        var root = Assert.Single(plan.Operations, operation => operation.SourcePath == manifest.WriteOverlayRoot);
        Assert.True(root.CreateTarget);
        Assert.False(root.Recursive);
        Assert.Contains(plan.Operations, operation =>
            operation.DestinationPath.Equals(Path.Combine(game, "fsgame.ltx"), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildKeepsSiblingMappingsAroundNestedSharedData()
    {
        var game = CreateDirectory("nested-game");
        var mod = CreateDirectory("nested-mod");
        var workspace = CreateDirectory("nested-workspace");
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true| false| $fs_root$| configs\\shared\\");
        var profile = new ModProfile { GameInstallPath = game, UseBaseGameData = true };
        profile.Mods.Add(new ModEntry { SourcePath = mod, IsEnabled = true });
        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
        foreach (var root in new[] { mod, manifest.WriteOverlayRoot })
        {
            Directory.CreateDirectory(Path.Combine(root, "configs", "shared"));
            File.WriteAllText(Path.Combine(root, "configs", "shared", "stale.ltx"), "stale");
            File.WriteAllText(Path.Combine(root, "configs", "keep.ltx"), "sibling");
        }

        var plan = UsvfsMappingPlanBuilder.Build(layers, manifest);

        var shared = Path.Combine(game, "configs", "shared");
        var target = Assert.Single(plan.Operations, operation => FileSystemSafety.IsDirectoryInside(operation.DestinationPath, shared));
        Assert.Equal(shared, target.DestinationPath);
        Assert.Equal(shared, Path.TrimEndingDirectorySeparator(target.SourcePath));
        Assert.True(target.CreateTarget);
        Assert.False(target.Recursive);
        Assert.Equal(2, plan.Operations.Count(operation => operation.DestinationPath == Path.Combine(game, "configs", "keep.ltx")));
    }

    [Fact]
    public void BuildRestoresPreviousProviderForExcludedConflictFile()
    {
        var game = CreateDirectory("excluded-game");
        var first = CreateDirectory("excluded-first");
        var patch = CreateDirectory("excluded-patch");
        var workspace = CreateDirectory("excluded-workspace");
        File.WriteAllText(Path.Combine(game, "shared.ltx"), "base");
        var firstFile = Path.Combine(first, "shared.ltx");
        File.WriteAllText(firstFile, "first");
        File.WriteAllText(Path.Combine(patch, "shared.ltx"), "patch");
        var profile = new ModProfile { GameInstallPath = game };
        profile.Mods.Add(new ModEntry { Id = "first", Name = "First", SourcePath = first, Order = 1 });
        profile.Mods.Add(new ModEntry
        {
            Id = "patch",
            Name = "Patch",
            SourcePath = patch,
            Order = 2,
            ExcludedFiles = ["shared.ltx"]
        });
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);

        var plan = UsvfsMappingPlanBuilder.Build(layerPlan, manifest);

        var fallback = Assert.Single(
            plan.Operations,
            operation => operation.SourceName == LocalizedText.Format(
                Strings.Layer_ExcludedFallbackFormat,
                LocalizedText.Format(Strings.Layer_ModFormat, "First")));
        Assert.Equal(UsvfsMappingKind.File, fallback.Kind);
        Assert.Equal(Path.GetFullPath(firstFile), fallback.SourcePath);
        Assert.Equal(Path.Combine(Path.GetFullPath(game), "shared.ltx"), fallback.DestinationPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExclusionsRemainHiddenWhenFallbackDisappears(bool anomalyBootstrap)
    {
        var game = CreateDirectory("transition-game");
        var first = CreateDirectory("transition-first");
        var second = CreateDirectory("transition-second");
        var workspace = CreateDirectory("transition-workspace");
        const string relative = @"gamedata\configs\shared.ltx";
        foreach (var root in new[] { first, second })
        {
            Directory.CreateDirectory(Path.Combine(root, "gamedata", "configs"));
            File.WriteAllText(Path.Combine(root, relative), root);
            File.WriteAllText(Path.Combine(root, "gamedata", "configs", "keep.ltx"), "keep");
        }
        var profile = new ModProfile { GameInstallPath = game };
        var fallback = new ModEntry { SourcePath = first, Order = 1 };
        profile.Mods.Add(fallback);
        profile.Mods.Add(new ModEntry { SourcePath = second, Order = 2, ExcludedFiles = [relative] });
        foreach (var enabled in new[] { true, false })
        {
            fallback.IsEnabled = enabled;
            var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
            var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
            var plan = anomalyBootstrap
                ? UsvfsMappingPlanBuilder.BuildAnomalyLauncherBootstrap(layers, manifest, Path.Combine(workspace, "bootstrap"))
                : UsvfsMappingPlanBuilder.Build(layers, manifest);
            Assert.Equal(enabled, layers.FindFinalFile(relative) is not null);
            Assert.DoesNotContain(plan.Operations, op =>
                op.Kind == UsvfsMappingKind.DirectoryStatic &&
                FileSystemSafety.IsDirectoryInside(Path.Combine(second, relative), op.SourcePath));
            Assert.DoesNotContain(plan.Operations, op => op.SourcePath == Path.Combine(second, relative));
            Assert.Contains(plan.Operations, op => op.SourcePath == Path.Combine(second, "gamedata", "configs", "keep.ltx"));
            Assert.Equal(second, File.ReadAllText(Path.Combine(second, relative)));
        }
    }

    [Fact]
    public void BuildSkipsCyclicDirectoryJunctionInsideLayer()
    {
        var game = CreateDirectory("junction-game");
        var mod = CreateDirectory("junction-mod");
        var workspace = CreateDirectory("junction-workspace");
        Directory.CreateDirectory(Path.Combine(mod, "gamedata", "configs"));
        File.WriteAllText(Path.Combine(mod, "gamedata", "configs", "keep.ltx"), "ok");
        File.WriteAllText(Path.Combine(mod, "gamedata", "configs", "skip.ltx"), "skip");
        var loopPath = Path.Combine(mod, "gamedata", "configs", "loop");
        var junctionInfo = Directory.CreateSymbolicLink(loopPath, Path.Combine(mod, "gamedata"));
        try
        {
            Assert.True(junctionInfo.Exists);
            var profile = new ModProfile { GameInstallPath = game };
            profile.Mods.Add(new ModEntry
            {
                SourcePath = mod,
                Order = 1,
                ExcludedFiles = [Path.Combine("gamedata", "configs", "skip.ltx")]
            });
            var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
            var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);

            var plan = UsvfsMappingPlanBuilder.Build(layers, manifest);

            Assert.DoesNotContain(plan.Operations, op =>
                op.SourcePath.Contains("loop", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(loopPath))
            {
                Directory.Delete(loopPath);
            }
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string CreateDirectory(string relativePath)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(path);
        return path;
    }
}
