using System.Diagnostics;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class ProfileLauncherTests
{
    [Fact]
    public async Task LaunchAsyncUsesUsvfsBackendByDefault()
    {
        using var process = Process.GetCurrentProcess();
        var linkedBackend = new RecordingLaunchBackend(LaunchBackendKind.VirtualFileSystem);
        var executor = new RecordingLaunchPlanExecutor(process);
        var launcher = new ProfileLauncher([linkedBackend], executor);
        var profile = new ModProfile();

        var launchedProcess = await launcher.LaunchAsync("game", profile, new Progress<string>());

        Assert.Same(process, launchedProcess.Process);
        Assert.Same(profile, linkedBackend.Profile);
        Assert.Equal(LaunchBackendKind.VirtualFileSystem, executor.Plan?.BackendKind);
    }

    [Fact]
    public async Task LaunchAsyncRejectsUnavailableVirtualFileSystemWithoutChangingProfile()
    {
        using var process = Process.GetCurrentProcess();
        var linkedBackend = new RecordingLaunchBackend(LaunchBackendKind.Standalone);
        var executor = new RecordingLaunchPlanExecutor(process);
        var launcher = new ProfileLauncher([linkedBackend], executor);
        var profile = new ModProfile { LaunchBackendKind = LaunchBackendKind.VirtualFileSystem };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.LaunchAsync("game", profile, new ListProgress()));

        Assert.Contains("usvfs_x64.dll", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(LaunchBackendKind.VirtualFileSystem, profile.LaunchBackendKind);
        Assert.Null(linkedBackend.Profile);
        Assert.Null(executor.Plan);
    }

    [Fact]
    public async Task LaunchAsyncReportsSelectedBackend()
    {
        using var process = Process.GetCurrentProcess();
        var launcher = new ProfileLauncher(
            [new RecordingLaunchBackend(LaunchBackendKind.VirtualFileSystem)],
            new RecordingLaunchPlanExecutor(process));
        var progress = new ListProgress();

        await launcher.LaunchAsync("game", new ModProfile(), progress);

        Assert.Contains("Режим запуска: USVFS.", progress.Messages);
        Assert.Contains("Запуск: C:\\Game\\VirtualFileSystem.exe", progress.Messages);
    }

    [Fact]
    public async Task LaunchAsyncReportsVirtualFileSystemFailureWithoutSilentFallback()
    {
        using var process = Process.GetCurrentProcess();
        var linkedBackend = new RecordingLaunchBackend(LaunchBackendKind.LinkedWorkspace);
        var launcher = new ProfileLauncher(
            [linkedBackend, new ThrowingLaunchBackend(LaunchBackendKind.VirtualFileSystem)],
            new RecordingLaunchPlanExecutor(process));
        var profile = new ModProfile { LaunchBackendKind = LaunchBackendKind.VirtualFileSystem };
        var progress = new ListProgress();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.LaunchAsync("game", profile, progress));

        Assert.Equal("overlay setup failed", error.Message);
        Assert.Contains("Ошибка запуска USVFS: overlay setup failed", progress.Messages);
        Assert.Contains(Strings.Launch_UsvfsNoAutoFallback, progress.Messages);
        Assert.Equal(LaunchBackendKind.VirtualFileSystem, profile.LaunchBackendKind);
        Assert.Null(linkedBackend.Profile);
    }

    [Fact]
    public async Task LaunchAsyncPassesFileLayerPlanAndOverlayManifestToBackend()
    {
        using var process = Process.GetCurrentProcess();
        var root = Path.Combine(Path.GetTempPath(), "StalkerModLauncherProfileLauncherTests", Guid.NewGuid().ToString("N"));
        try
        {
            var game = Path.Combine(root, "game");
            var mod = Path.Combine(root, "mod");
            Directory.CreateDirectory(game);
            Directory.CreateDirectory(mod);
            var paths = new AppPaths(Path.Combine(root, "config"), Path.Combine(root, "workspaces"), false);
            var profileManager = new ProfileManager(paths, new NoopWorkspaceManager());
            var linkedBackend = new RecordingLaunchBackend(LaunchBackendKind.VirtualFileSystem);
            var launcher = new ProfileLauncher(
                [linkedBackend],
                new RecordingLaunchPlanExecutor(process),
                profileManager);
            var profile = new ModProfile
            {
                Name = "Layered profile",
                GameInstallPath = game
            };
            profile.Mods.Add(new ModEntry { Id = "mod", Name = "Patch", SourcePath = mod, Order = 1 });

            await launcher.LaunchAsync(game, profile, new Progress<string>());

            Assert.False(string.IsNullOrWhiteSpace(profile.WorkspacePath));
            Assert.NotNull(linkedBackend.Context?.FileLayerPlan);
            Assert.NotNull(linkedBackend.Context?.OverlayManifest);
            Assert.Equal(
                profile.WorkspacePath,
                Path.GetFullPath(Path.Combine(linkedBackend.Context.OverlayManifest.WriteOverlayRoot, "..", "..")));
            Assert.Equal(["__base_game", "mod", "__userdata"], linkedBackend.Context.FileLayerPlan.Layers.Select(layer => layer.Id));
            Assert.Equal(3, linkedBackend.Context.OverlayManifest.Layers.Count);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task LaunchAsyncDisposesRuntimeLeaseWhenProcessStartFails()
    {
        var runtimeLease = new RecordingRuntimeLease();
        var backend = new RuntimeLeaseLaunchBackend(runtimeLease);
        var launcher = new ProfileLauncher(
            [backend],
            new ThrowingLaunchPlanExecutor());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.LaunchAsync("game", new ModProfile(), new Progress<string>()));

        Assert.True(runtimeLease.IsDisposed);
    }

    [Fact]
    public async Task LaunchAsyncKeepsRuntimeLeaseUntilBackendSessionCompletes()
    {
        using var process = Process.GetCurrentProcess();
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtimeLease = new RecordingRuntimeLease();
        var launcher = new ProfileLauncher(
            [new RuntimeLeaseLaunchBackend(runtimeLease, completion.Task)],
            new RecordingLaunchPlanExecutor(process));

        var launch = await launcher.LaunchAsync("game", new ModProfile(), new Progress<string>());

        Assert.False(runtimeLease.IsDisposed);
        completion.SetResult(17);
        Assert.Equal(17, await launch.Completion!);
        Assert.True(runtimeLease.IsDisposed);
    }

    [Fact]
    public async Task UnregisteredWorkspaceDoesNotFallBackToUsvfs()
    {
        var backend = new RecordingLaunchBackend(LaunchBackendKind.VirtualFileSystem);
        var profile = new ModProfile { LaunchBackendKind = LaunchBackendKind.LinkedWorkspace };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ProfileLauncher([backend]).LaunchAsync("game", profile, new ListProgress()));
        Assert.Null(backend.Context);
        Assert.False(profile.IsPreparing);
        Assert.Empty(profile.WorkspacePath);
    }

    [Fact]
    public async Task StandaloneDoesNotRequireUsvfsAndUsesDirectBackend()
    {
        using var process = Process.GetCurrentProcess();
        var backend = new RecordingLaunchBackend(LaunchBackendKind.Standalone);
        var profile = new ModProfile { IsStandalone = true };
        var executor = new RecordingLaunchPlanExecutor(process);
        await new ProfileLauncher([backend], executor).LaunchAsync(string.Empty, profile, new ListProgress());
        Assert.Equal(LaunchBackendKind.Standalone, executor.Plan!.BackendKind);
        Assert.Null(backend.Context!.FileLayerPlan);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LaunchFromSaveAddsOneTimeArgumentsAndUsesOnlySaveFiles(bool standalone)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var game = Path.Combine(root, "game");
        Directory.CreateDirectory(game);
        try
        {
            File.WriteAllText(Path.Combine(game, "game.exe"), "engine\0.scop\0");
            File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | fallback");
            File.WriteAllLines(Path.Combine(game, "custom.ltx"),
            [
                "$app_data_root$ = true | false | appdata",
                "$slots$ = true | false | $app_data_root$ | slots",
                "$game_saves$ = true | false | $slots$ | campaign"
            ]);
            var profile = new ModProfile
            {
                IsStandalone = standalone,
                GameInstallPath = game,
                ExecutableRelativePath = "game.exe",
                LaunchArguments = "-nointro -fsltx custom.ltx",
                LaunchBackendKind = LaunchBackendKind.LinkedWorkspace
            };
            var paths = new AppPaths(Path.Combine(root, "config"), Path.Combine(root, "workspaces"), false);
            var builder = new WorkspaceBuilder(paths);
            var manager = new ProfileManager(paths, builder);
            if (standalone)
                profile.Mods.Add(new ModEntry { IsEnabled = true, SourcePath = game });
            else
                manager.EnsureProfileFolderPath(profile);

            var catalog = SavedGameCatalog.Preview(profile);
            var data = standalone ? Path.Combine(game, "appdata") : Path.Combine(profile.WorkspacePath, "userdata");
            var saves = Path.Combine(data, "slots", "campaign");
            Assert.Equal(saves, catalog.DirectoryPath);
            Directory.CreateDirectory(saves);
            var savePath = Path.Combine(saves, "Сталкер - quicksave.scop");
            File.WriteAllText(savePath, "save");
            File.WriteAllText(Path.ChangeExtension(savePath, ".dds"), "thumbnail");
            var wrongFormat = Path.ChangeExtension(savePath, ".sav");
            File.WriteAllText(wrongFormat, "save");
            var unrelated = Path.Combine(data, "savedgames", Path.GetFileName(savePath));
            Directory.CreateDirectory(Path.GetDirectoryName(unrelated)!);
            File.WriteAllText(unrelated, "save");
            using var process = Process.GetCurrentProcess();
            var executor = new RecordingLaunchPlanExecutor(process);
            var launcher = new ProfileLauncher(
                [new StandaloneLaunchBackend(), new LinkedWorkspaceLaunchBackend(builder)], executor, manager);
            Assert.Equal(savePath, Assert.Single(catalog.Enumerate()).FullName);
            await Assert.ThrowsAsync<FileNotFoundException>(() => launcher.LaunchAsync(game, profile, new ListProgress(), wrongFormat));
            await Assert.ThrowsAsync<FileNotFoundException>(() => launcher.LaunchAsync(game, profile, new ListProgress(), unrelated));
            Assert.Null(executor.Plan);
            await launcher.LaunchAsync(game, profile, new ListProgress(), savedGamePath: savePath);
            Assert.Equal("-nointro -fsltx custom.ltx -start server(Сталкер - quicksave/single/alife/load) client(localhost)", executor.Plan!.Arguments);
            Assert.Equal("-nointro -fsltx custom.ltx", profile.LaunchArguments);

            await launcher.LaunchAsync(game, profile, new ListProgress());
            Assert.Equal(profile.LaunchArguments, executor.Plan!.Arguments);
            var unsafePath = Path.Combine(saves, "unsafe)name.scop");
            File.WriteAllText(unsafePath, "save");
            Assert.Throws<InvalidDataException>(() => SavedGameLaunch.GetSaveName(catalog, unsafePath));
            Assert.Throws<FileNotFoundException>(() => SavedGameLaunch.GetSaveName(catalog, Path.Combine(saves, "missing.scop")));
            Assert.Throws<InvalidOperationException>(() => SavedGameLaunch.AppendArguments("-start server(existing)", "selected"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task LaunchAsyncPreservesTerminateDelegateAndIncludeRootProcessWhenWrappingCompletion()
    {
        var runtimeLease = new RecordingRuntimeLease();
        var completionSource = new TaskCompletionSource<int>();
        var terminatedCalled = false;
        using var process = Process.GetCurrentProcess();
        var launcher = new ProfileLauncher(
            [new RuntimeLeaseLaunchBackend(runtimeLease, completionSource.Task)],
            new CustomHandleExecutor(_ => new ProfileLaunchHandle(
                process,
                completion: Task.FromResult(0),
                activeProcessIds: () => [987654],
                terminate: () =>
                {
                    terminatedCalled = true;
                    return true;
                },
                includeRootProcess: false)));

        var handle = await launcher.LaunchAsync("game", new ModProfile(), new Progress<string>());
        Assert.Equal([987654], handle.GetActiveProcessIds());
        Assert.True(handle.TryTerminate());
        Assert.True(terminatedCalled);
        completionSource.SetResult(0);
        Assert.NotNull(handle.Completion);
        await handle.Completion!;
        Assert.True(runtimeLease.IsDisposed);
    }

    private sealed class CustomHandleExecutor(Func<LaunchPlan, ProfileLaunchHandle> factory) : ILaunchPlanExecutor
    {
        public ProfileLaunchHandle Start(LaunchPlan plan, IProgress<string>? progress = null) => factory(plan);
    }

    private sealed class RecordingLaunchBackend(LaunchBackendKind kind) : IProfileLaunchBackend
    {
        public LaunchBackendKind Kind { get; } = kind;
        public string? GamePath { get; private set; }
        public ModProfile? Profile { get; private set; }
        public ProfileLaunchBackendContext? Context { get; private set; }

        public Task<LaunchPlan> PrepareAsync(
            ProfileLaunchBackendContext context,
            IProgress<string> progress,
            CancellationToken cancellationToken = default)
        {
            Context = context;
            GamePath = context.GamePath;
            Profile = context.Profile;
            return Task.FromResult(new LaunchPlan(
                Kind,
                $"C:\\Game\\{Kind}.exe",
                "-nointro",
                "C:\\Game"));
        }
    }

    private sealed class ThrowingLaunchBackend(LaunchBackendKind kind) : IProfileLaunchBackend
    {
        public LaunchBackendKind Kind { get; } = kind;

        public Task<LaunchPlan> PrepareAsync(
            ProfileLaunchBackendContext context,
            IProgress<string> progress,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("overlay setup failed");
        }
    }

    private sealed class RecordingLaunchPlanExecutor(Process process) : ILaunchPlanExecutor
    {
        public LaunchPlan? Plan { get; private set; }

        public ProfileLaunchHandle Start(LaunchPlan plan, IProgress<string>? progress = null)
        {
            Plan = plan;
            return new ProfileLaunchHandle(process);
        }
    }

    private sealed class ListProgress : IProgress<string>
    {
        public List<string> Messages { get; } = [];

        public void Report(string value)
        {
            Messages.Add(value);
        }
    }

    private sealed class RuntimeLeaseLaunchBackend(
        IAsyncDisposable runtimeLease,
        Task<int>? completion = null) : IProfileLaunchBackend
    {
        public LaunchBackendKind Kind => LaunchBackendKind.VirtualFileSystem;

        public Task<LaunchPlan> PrepareAsync(
            ProfileLaunchBackendContext context,
            IProgress<string> progress,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new LaunchPlan(
                Kind,
                "C:\\Game\\VirtualFileSystem.exe",
                "-nointro",
                "C:\\Game",
                runtimeLease,
                runtimeCompletion: completion is null ? null : () => completion));
        }
    }

    private sealed class ThrowingLaunchPlanExecutor : ILaunchPlanExecutor
    {
        public ProfileLaunchHandle Start(LaunchPlan plan, IProgress<string>? progress = null)
        {
            throw new InvalidOperationException("Start failed.");
        }
    }

    private sealed class RecordingRuntimeLease : IAsyncDisposable
    {
        public bool IsDisposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoopWorkspaceManager : IProfileWorkspaceManager
    {
        public string EnsureProfileWorkspace(ModProfile profile, string gamePath, IProgress<string>? progress = null)
        {
            return string.IsNullOrWhiteSpace(profile.WorkspacePath)
                ? Path.Combine(Path.GetTempPath(), $"profile-{profile.Id}")
                : profile.WorkspacePath;
        }

        public void ValidateProfileWorkspaceDeletion(ModProfile profile, string gamePath) { }

        public void DeleteProfileWorkspace(ModProfile profile, string gamePath)
        {
        }

    }
}
