using StalkerModLauncher.Models;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class OverlayManifestBuilderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "StalkerModLauncherOverlayManifestTests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void BuildVirtualFileSystemCapturesOverlayDecisions()
    {
        var game = Path.Combine(_root, "game");
        var main = Path.Combine(_root, "main");
        var patch = Path.Combine(_root, "patch");
        var workspace = Path.Combine(_root, "workspace");
        CreateFile(game, "fsgame.ltx", "base fsgame");
        CreateFile(game, "bin/xr_3da.exe", "base exe");
        CreateFile(main, "gamedata/configs/system.ltx", "main system");
        var patchFsgame = CreateFile(patch, "fsgame.ltx", "patch fsgame");
        var patchExe = CreateFile(patch, "bin_x64/xrEngine.exe", "patch exe");
        CreateFile(patch, "gamedata/configs/system.ltx", "patch system");
        var profile = new ModProfile
        {
            GameInstallPath = game,
            ExecutableRelativePath = @"bin\missing.exe",
            LaunchArguments = "-nointro"
        };
        profile.Mods.Add(new ModEntry { Id = "main", Name = "Main", SourcePath = main, Order = 1 });
        profile.Mods.Add(new ModEntry { Id = "patch", Name = "Patch", SourcePath = patch, Order = 2 });

        var plan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(
            profile,
            plan,
            workspace,
            includeOverwrites: true);

        Assert.Equal(4, manifest.Layers.Count);
        Assert.Equal(patchExe, manifest.Executable?.FullPath);
        Assert.Equal(patchExe, manifest.LaunchPlan?.ExecutablePath);
        Assert.Contains(
            manifest.SystemFiles,
            file => file.RelativePath == "fsgame.ltx" && file.Source?.FullPath == patchFsgame);
        Assert.Contains(
            manifest.WritableFiles,
            file => file.RelativePath == Path.Combine("gamedata", "configs", "localization.ltx") &&
                    file.StoragePath.EndsWith(
                        Path.Combine("userdata", "writable-game-files", "gamedata", "configs", "localization.ltx"),
                        StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            manifest.WritableFiles,
            file => file.RelativePath == Path.Combine("gamedata", "configs", "axr_options.ltx") &&
                    file.StoragePath.EndsWith(
                        Path.Combine("userdata", "writable-game-files", "gamedata", "configs", "axr_options.ltx"),
                        StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            manifest.SystemFiles,
            file => file.RelativePath == Path.Combine("gamedata", "configs", "axr_options.ltx"));
        Assert.Contains(manifest.SystemFiles, file => file.RelativePath == "AnomalyLauncher.cfg");
        Assert.Contains(manifest.SystemFiles, file => file.RelativePath == "commandline.txt");
        Assert.Contains(manifest.SystemFiles, file => file.RelativePath == "launcherconfig.toml");
        Assert.EndsWith(Path.Combine("userdata", "overwrite"), manifest.WriteOverlayRoot);
        Assert.Contains(
            manifest.Overwrites,
            overwrite => overwrite.RelativePath == Path.Combine("gamedata", "configs", "system.ltx") &&
                         overwrite.ReplacedFile.SourceName == "мод: Main" &&
                         overwrite.ReplacingFile.SourceName == "мод: Patch");
    }

    [Fact]
    public void GetAllOverwrittenFilesMatchesPerLayerQueriesWithExclusions()
    {
        var game = Path.Combine(_root, "parity-game");
        var mod1 = Path.Combine(_root, "parity-mod1");
        var mod2 = Path.Combine(_root, "parity-mod2");
        var mod3 = Path.Combine(_root, "parity-mod3");
        var workspace = Path.Combine(_root, "parity-workspace");
        CreateFile(game, "fsgame.ltx", "base");
        CreateFile(game, "bin/xr_3da.exe", "exe");
        CreateFile(game, "gamedata/a.ltx", "base");
        CreateFile(mod1, "gamedata/a.ltx", "mod1");
        CreateFile(mod1, "gamedata/b.ltx", "mod1");
        CreateFile(mod2, "gamedata/a.ltx", "mod2");
        CreateFile(mod2, "gamedata/b.ltx", "mod2-excluded");
        CreateFile(mod3, "gamedata/b.ltx", "mod3");

        var profile = new ModProfile { GameInstallPath = game };
        profile.Mods.Add(new ModEntry { Id = "m1", Name = "M1", SourcePath = mod1, Order = 1 });
        profile.Mods.Add(new ModEntry { Id = "m2", Name = "M2", SourcePath = mod2, Order = 2, ExcludedFiles = [@"gamedata\b.ltx"] });
        profile.Mods.Add(new ModEntry { Id = "m3", Name = "M3", SourcePath = mod3, Order = 3 });

        var plan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var expected = plan.Mods.SelectMany(layer => plan.GetOverwrittenFiles(layer)).ToArray();
        var actual = plan.GetAllOverwrittenFiles();

        Assert.Equal(expected.Select(o => (o.RelativePath, o.ReplacedFile.SourceName, o.ReplacingFile.SourceName)),
            actual.Select(o => (o.RelativePath, o.ReplacedFile.SourceName, o.ReplacingFile.SourceName)));
    }

    private static string CreateFile(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
