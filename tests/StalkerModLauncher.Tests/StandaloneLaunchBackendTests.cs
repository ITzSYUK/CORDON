using StalkerModLauncher.Models;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class StandaloneLaunchBackendTests
{
    [Fact]
    public async Task DirectLaunchUsesOriginalBuildAndDoesNotCreateProfileFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "SmlDirectTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var executable = Path.Combine(root, "game.exe");
            File.WriteAllText(executable, "fixture executable");
            File.WriteAllText(Path.Combine(root, "fsgame.ltx"), "$app_data_root$ = true | false | appdata");
            var profile = new ModProfile { IsStandalone = true, ExecutableRelativePath = "game.exe", LaunchArguments = " -test " };
            profile.Mods.Add(new ModEntry { SourcePath = root, IsEnabled = true });
            var plan = await new StandaloneLaunchBackend().PrepareAsync(new ProfileLaunchBackendContext(string.Empty, profile), new Progress<string>());
            Assert.Equal(LaunchBackendKind.Standalone, plan.BackendKind);
            Assert.Equal(executable, plan.ExecutablePath);
            Assert.Equal(root, plan.WorkingDirectory);
            Assert.Equal("-test", plan.Arguments);
            Assert.Null(plan.RuntimeLease);
            Assert.Empty(profile.WorkspacePath);
            Assert.Equal("$app_data_root$ = true | false | appdata", File.ReadAllText(Path.Combine(root, "fsgame.ltx")));
            Assert.Empty(Directory.EnumerateDirectories(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PrepareAsyncUsesFirstValidEnabledModAndPreservesProfileOnFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), "SmlStandaloneMulti-", Guid.NewGuid().ToString("N"));
        var firstMod = Path.Combine(root, "first");
        var secondMod = Path.Combine(root, "second");
        Directory.CreateDirectory(firstMod);
        Directory.CreateDirectory(secondMod);
        try
        {
            var executable = Path.Combine(firstMod, "bin", "xrEngine.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            File.WriteAllText(executable, "fixture executable");
            File.WriteAllText(Path.Combine(firstMod, "fsgame.ltx"), "$app_data_root$ = true | false | appdata");

            var profile = new ModProfile
            {
                IsStandalone = true,
                ExecutableRelativePath = @"bin\missing.exe",
                WorkingDirectoryRelative = "custom"
            };
            profile.Mods.Add(new ModEntry { Name = "First", SourcePath = firstMod, IsEnabled = true, Order = 1 });
            profile.Mods.Add(new ModEntry { Name = "Second", SourcePath = secondMod, IsEnabled = true, Order = 2 });

            var plan = await new StandaloneLaunchBackend().PrepareAsync(
                new ProfileLaunchBackendContext(string.Empty, profile),
                new Progress<string>());

            Assert.Equal(executable, plan.ExecutablePath);
            Assert.Equal(@"bin\xrEngine.exe", profile.ExecutableRelativePath);
            Assert.Equal(string.Empty, profile.WorkingDirectoryRelative);

            var failingProfile = new ModProfile
            {
                IsStandalone = true,
                ExecutableRelativePath = "keep-relative.exe",
                WorkingDirectoryRelative = "keep-dir"
            };
            failingProfile.Mods.Add(new ModEntry { Name = "Empty", SourcePath = secondMod, IsEnabled = true, Order = 1 });

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new StandaloneLaunchBackend().PrepareAsync(
                    new ProfileLaunchBackendContext(string.Empty, failingProfile),
                    new Progress<string>()));

            Assert.Equal("keep-relative.exe", failingProfile.ExecutableRelativePath);
            Assert.Equal("keep-dir", failingProfile.WorkingDirectoryRelative);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
