using System.Diagnostics;
using System.Windows.Threading;
using StalkerModLauncher.Models;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class UsvfsLaunchBackendTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "StalkerModLauncherUsvfsBackendTests",
        Guid.NewGuid().ToString("N"));
    private readonly string? _previousGateValue;

    public UsvfsLaunchBackendTests()
    {
        _previousGateValue = Environment.GetEnvironmentVariable(UsvfsFeatureGate.EnableEnvironmentVariable);
        Environment.SetEnvironmentVariable(UsvfsFeatureGate.EnableEnvironmentVariable, "1");
    }

    [Fact]
    public async Task PrepareAsyncBuildsVirtualLaunchPlanAndSessionStarter()
    {
        var game = CreateDirectory("game");
        var mod = CreateDirectory("mod");
        var workspace = CreateDirectory("workspace");
        var legacyUsvfsLog = Path.Combine(workspace, "userdata", "logs", "usvfs.log");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyUsvfsLog)!);
        File.WriteAllText(legacyUsvfsLog, "legacy diagnostics");
        File.WriteAllText(
            Path.Combine(game, "fsgame.ltx"),
            "$app_data_root$ = true | false | $fs_root$ | _appdata_\\");
        var selectedFsgame = Path.Combine(mod, "fsgame_coc.ltx");
        File.WriteAllText(selectedFsgame, "$app_data_root$ = true | false | $fs_root$ | _appdata_\\");
        Directory.CreateDirectory(Path.Combine(mod, "bin_x64"));
        CopyExecutable(Path.Combine(mod, "bin_x64", "xrEngine.exe"), WindowsExecutableArchitecture.X64);
        CreateUsvfsRuntimeFiles(game);

        var profile = new ModProfile
        {
            Id = "profile-usvfs",
            Name = "USVFS",
            GameInstallPath = game,
            ExecutableRelativePath = @"bin_x64\xrEngine.exe",
            FsgameSourcePath = selectedFsgame,
            WorkingDirectoryRelative = "previous-workspace-directory",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        profile.Mods.Add(new ModEntry
        {
            Id = "mod",
            Name = "Patch",
            SourcePath = mod,
            IsEnabled = true,
            Order = 1
        });
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var runtime = new RecordingUsvfsRuntime();
        var backend = new UsvfsLaunchBackend(runtime, game);

        var plan = await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        Assert.Equal(LaunchBackendKind.VirtualFileSystem, plan.BackendKind);
        Assert.Equal(Path.Combine(game, profile.ExecutableRelativePath), plan.ExecutablePath);
        Assert.False(Directory.Exists(Path.Combine(workspace, ".usvfs-bootstrap")));
        Assert.Equal(game, plan.WorkingDirectory);
        Assert.NotNull(plan.RuntimeLease);
        Assert.NotNull(plan.ProcessStarter);
        using var process = plan.ProcessStarter(plan, null);
        Assert.NotNull(runtime.Session.Request);
        Assert.True(runtime.Session.Request.StartFromVirtualPath);
        Assert.Equal(plan.ExecutablePath, runtime.Session.Request.ExecutablePath);
        Assert.Equal(plan.WorkingDirectory, runtime.Session.Request.WorkingDirectory);
        Assert.NotNull(runtime.MappingPlan);
        Assert.Equal(
            Path.Combine(workspace, "diagnostics", "usvfs.log"),
            runtime.Options?.DiagnosticLogPath);
        Assert.False(File.Exists(legacyUsvfsLog));
        Assert.Equal(
            "legacy diagnostics",
            File.ReadAllText(Path.Combine(workspace, "diagnostics", "usvfs.log")));
        Assert.Contains(runtime.MappingPlan.Operations, operation => operation.SourcePath == mod && operation.DestinationPath == game);
        Assert.Contains(runtime.MappingPlan.Operations, operation => operation.SourcePath == manifest.WriteOverlayRoot && operation.CreateTarget);
        Assert.Equal(Path.Combine(mod, profile.ExecutableRelativePath), runtime.MappingPlan.Operations.Last(
            operation => operation.DestinationPath == plan.ExecutablePath).SourcePath);
        Assert.Equal(game, runtime.MappingPlan.VirtualRoot);
        var selectedProfileFsgame = Path.Combine(manifest.WriteOverlayRoot, "fsgame_coc.ltx");
        var profileFsgame = Path.Combine(manifest.WriteOverlayRoot, "fsgame.ltx");
        Assert.True(File.Exists(selectedProfileFsgame));
        Assert.True(File.Exists(profileFsgame));
        Assert.Equal(File.ReadAllText(selectedProfileFsgame), File.ReadAllText(profileFsgame));
        Assert.Contains(Path.Combine(workspace, "userdata"), File.ReadAllText(selectedProfileFsgame));
    }

    [Fact]
    public async Task InvalidAsciiPathIsRejectedBeforePreparingUserData()
    {
        var game = CreateDirectory("ascii-game");
        var workspace = CreateDirectory(Path.Combine("Документы", "profile-test"));
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | $fs_root$ | appdata");
        CopyExecutable(Path.Combine(game, "AnomalyLauncher.exe"), WindowsExecutableArchitecture.X64);
        CopyExecutable(Path.Combine(game, "bin", "AnomalyDX11.exe"), WindowsExecutableArchitecture.X64);
        CreateX64RuntimeFiles(game);
        var profile = new ModProfile { GameInstallPath = game, WorkspacePath = workspace };
        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
        var runtime = new RecordingUsvfsRuntime();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new UsvfsLaunchBackend(runtime, game).PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layers, manifest), new Progress<string>()));

        Assert.Equal(StalkerModLauncher.Resources.Strings.Error_UsvfsAsciiPath, error.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace));
        Assert.Equal(workspace, profile.WorkspacePath);
        Assert.Null(runtime.MappingPlan);
    }

    [Fact]
    public async Task CyrillicWorkspaceIsAllowedWhenPhysicalBaseGameRootIsUsed()
    {
        var game = CreateDirectory("cyrillic-physical-game");
        var mod = CreateDirectory("cyrillic-physical-mod");
        var workspace = CreateDirectory(Path.Combine("Документы", "профиль-тест"));
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | $fs_root$ | appdata\\");
        CopyExecutable(Path.Combine(game, "bin_x64", "xrEngine.exe"), WindowsExecutableArchitecture.X64);
        Directory.CreateDirectory(Path.Combine(mod, "gamedata", "configs"));
        File.WriteAllText(Path.Combine(mod, "gamedata", "configs", "mod.ltx"), "ok=1");
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            GameInstallPath = game,
            WorkspacePath = workspace,
            ExecutableRelativePath = @"bin_x64\xrEngine.exe"
        };
        profile.Mods.Add(new ModEntry { Name = "Mod", SourcePath = mod, IsEnabled = true, Order = 1 });
        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
        var runtime = new RecordingUsvfsRuntime();

        var plan = await new UsvfsLaunchBackend(runtime, game).PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layers, manifest),
            new Progress<string>());

        Assert.Equal(Path.Combine(game, @"bin_x64\xrEngine.exe"), plan.ExecutablePath);
        Assert.NotNull(runtime.MappingPlan);
        await plan.RuntimeLease!.DisposeAsync();
    }

    [Fact]
    public async Task IsolatedBootstrapMaterializesCustomFsltxWithoutRootFsgame()
    {
        var game = CreateDirectory("custom-fsltx-game");
        var mod = CreateDirectory("custom-fsltx-mod");
        var workspace = CreateDirectory("custom-fsltx-workspace");
        Directory.CreateDirectory(Path.Combine(game, "configs"));
        File.WriteAllText(Path.Combine(game, "configs", "custom.ltx"), "$app_data_root$ = true | false | $fs_root$ | appdata\\");
        CopyExecutable(Path.Combine(game, "bin", "xr_3da.exe"), WindowsExecutableArchitecture.X64);
        Directory.CreateDirectory(Path.Combine(mod, "bin"));
        File.WriteAllBytes(Path.Combine(mod, "bin", "modloader.dll"), [1, 2, 3]);
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            GameInstallPath = game,
            WorkspacePath = workspace,
            ExecutableRelativePath = @"bin\xr_3da.exe",
            LaunchArguments = @"-fsltx configs\custom.ltx"
        };
        profile.Mods.Add(new ModEntry { Name = "Loader", SourcePath = mod, IsEnabled = true, Order = 1 });
        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
        var runtime = new RecordingUsvfsRuntime();

        var plan = await new UsvfsLaunchBackend(runtime, game).PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layers, manifest),
            new Progress<string>());

        var stagedCustom = Path.Combine(workspace, ".usvfs-bootstrap", "configs", "custom.ltx");
        Assert.True(File.Exists(stagedCustom));
        Assert.False(File.Exists(Path.Combine(workspace, ".usvfs-bootstrap", "fsgame.ltx")));
        await plan.RuntimeLease!.DisposeAsync();
    }

    [Fact]
    public async Task WorkingTreeWithSharedGameDataRedirectsAppDataToSharedRoot()
    {
        var game = CreateDirectory("shared-working-tree-game");
        var mod = CreateDirectory("shared-working-tree-mod");
        var workspace = CreateDirectory("shared-working-tree-workspace");
        Directory.CreateDirectory(Path.Combine(mod, "nested"));
        var manualFsgame = Path.Combine(mod, "nested", "fsgame.ltx");
        File.WriteAllText(manualFsgame, "$app_data_root$ = true | false | $fs_root$ | _appdata_\\");
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | $fs_root$ | _appdata_\\");
        Directory.CreateDirectory(Path.Combine(game, "bin_x64"));
        CopyExecutable(Path.Combine(mod, "custom_bin", "xrEngine.exe"), WindowsExecutableArchitecture.X64);
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            GameInstallPath = game,
            WorkspacePath = workspace,
            UseBaseGameData = true,
            FsgameSourcePath = manualFsgame,
            ExecutableRelativePath = @"custom_bin\xrEngine.exe"
        };
        profile.Mods.Add(new ModEntry { Name = "ModEngine", SourcePath = mod, IsEnabled = true, Order = 1 });
        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
        var runtime = new RecordingUsvfsRuntime();

        var plan = await new UsvfsLaunchBackend(runtime, game).PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layers, manifest),
            new Progress<string>());

        var sharedDataRoot = Path.Combine(game, "_appdata_");
        var workingTreeTarget = Path.Combine(workspace, ".usvfs-bootstrap", "working-tree", "_appdata_");
        Assert.Contains(runtime.MappingPlan!.Operations, op =>
            FileSystemSafety.IsSameDirectory(op.SourcePath, sharedDataRoot) &&
            FileSystemSafety.IsSameDirectory(op.DestinationPath, workingTreeTarget));
        await plan.RuntimeLease!.DisposeAsync();
    }

    [Fact]
    public async Task PrepareAsyncSnapshotsExcludedFilesAndProfileFields()
    {
        var game = CreateDirectory("snapshot-fields-game");
        var mod = CreateDirectory("snapshot-fields-mod");
        var workspace = CreateDirectory("snapshot-fields-workspace");
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | $fs_root$ | appdata\\");
        var baseExe = CopyExecutableAndReturnPath(Path.Combine(game, "bin_x64", "xrEngine.exe"), WindowsExecutableArchitecture.X64);
        var excludedModExe = CopyExecutableAndReturnPath(Path.Combine(mod, "bin_x64", "xrEngine.exe"), WindowsExecutableArchitecture.X64);
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            Id = "snapshot-fields",
            GameInstallPath = game,
            WorkspacePath = workspace,
            ExecutableRelativePath = @"bin_x64\xrEngine.exe"
        };
        var modEntry = new ModEntry
        {
            Id = "mod-1",
            Name = "Mod",
            SourcePath = mod,
            IsEnabled = true,
            Order = 1,
            ExcludedFiles = [@"bin_x64\xrEngine.exe"]
        };
        profile.Mods.Add(modEntry);
        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
        var runtime = new RecordingUsvfsRuntime();
        var backend = new UsvfsLaunchBackend(runtime, game);

        // Mutate live collections while PrepareAsync progress callback fires.
        var mutated = false;
        var progress = new InlineProgress<string>(_ =>
        {
            if (mutated) return;
            mutated = true;
            modEntry.ExcludedFiles.Clear();
            profile.FsgameSourcePath = @"C:\nonexistent\fsgame.ltx";
            profile.Mo2OverwritePath = @"C:\nonexistent\overwrite";
            profile.UseBaseGameData = !profile.UseBaseGameData;
        });

        var plan = await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layers, manifest),
            progress);

        Assert.Equal(baseExe, plan.ExecutablePath);
        Assert.NotEqual(excludedModExe, plan.ExecutablePath);
        await plan.RuntimeLease!.DisposeAsync();
    }

    private static string CopyExecutableAndReturnPath(string destination, WindowsExecutableArchitecture architecture)
    {
        CopyExecutable(destination, architecture);
        return destination;
    }

    [Fact]
    public async Task PrepareAsyncSeedsAndMigratesKnownWritableGameFiles()
    {
        var game = CreateDirectory("writable-game");
        var workspace = CreateDirectory("writable-workspace");
        File.WriteAllText(
            Path.Combine(game, "fsgame.ltx"),
            "$app_data_root$ = true | false | $fs_root$ | _appdata_\\");
        Directory.CreateDirectory(Path.Combine(game, "bin_x64"));
        CopyExecutable(Path.Combine(game, "bin_x64", "xrEngine.exe"), WindowsExecutableArchitecture.X64);
        CreateUsvfsRuntimeFiles(game);
        var configs = Path.Combine(game, "gamedata", "configs");
        Directory.CreateDirectory(configs);
        File.WriteAllText(Path.Combine(configs, "localization.ltx"), "language = rus");
        File.WriteAllText(Path.Combine(configs, "axr_options.ltx"), "base options");
        var overwriteOptions = Path.Combine(
            workspace,
            "userdata",
            "overwrite",
            "gamedata",
            "configs",
            "axr_options.ltx");
        Directory.CreateDirectory(Path.GetDirectoryName(overwriteOptions)!);
        File.WriteAllText(overwriteOptions, "profile options");
        var profile = new ModProfile
        {
            Id = "profile-writable",
            Name = "Anomaly",
            GameInstallPath = game,
            ExecutableRelativePath = @"bin_x64\xrEngine.exe",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var runtime = new RecordingUsvfsRuntime();
        var backend = new UsvfsLaunchBackend(runtime, game);

        await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        var writableRoot = Path.Combine(workspace, "userdata", "writable-game-files", "gamedata", "configs");
        var storedLocalization = Path.Combine(writableRoot, "localization.ltx");
        var storedOptions = Path.Combine(writableRoot, "axr_options.ltx");
        Assert.Equal("language = rus", File.ReadAllText(storedLocalization));
        Assert.Equal("profile options", File.ReadAllText(storedOptions));
        Assert.False(File.Exists(overwriteOptions));
        Assert.Equal("base options", File.ReadAllText(Path.Combine(configs, "axr_options.ltx")));
    }

    [Fact]
    public async Task PrepareAsyncBlocksLaunchWhenFsgameCannotIsolateProfileData()
    {
        var game = CreateDirectory("missing-app-data-root-game");
        var workspace = CreateDirectory("missing-app-data-root-workspace");
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$game_data$ = true | true | gamedata\\");
        Directory.CreateDirectory(Path.Combine(game, "bin_x64"));
        CopyExecutable(Path.Combine(game, "bin_x64", "xrEngine.exe"), WindowsExecutableArchitecture.X64);
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            Id = "profile-no-app-data-root",
            Name = "No app data root",
            GameInstallPath = game,
            ExecutableRelativePath = @"bin_x64\xrEngine.exe",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var backend = new UsvfsLaunchBackend(new RecordingUsvfsRuntime(), game);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>()));

        Assert.Contains("$app_data_root$", error.Message);
        Assert.Contains("запуск заблокирован", error.Message);
        Assert.False(File.Exists(Path.Combine(manifest.WriteOverlayRoot, "fsgame.ltx")));
    }

    [Fact]
    public async Task PrepareAsyncSeedsFinalLayerShaderCacheIntoProfileUserData()
    {
        var game = CreateDirectory("shader-cache-game");
        var mod = CreateDirectory("shader-cache-mod");
        var workspace = CreateDirectory("shader-cache-workspace");
        File.WriteAllText(
            Path.Combine(game, "fsgame.ltx"),
            "$app_data_root$ = true | false | $fs_root$ | appdata\\");
        Directory.CreateDirectory(Path.Combine(game, "bin_x64"));
        CopyExecutable(Path.Combine(game, "bin_x64", "xrEngine.exe"), WindowsExecutableArchitecture.X64);
        var baseCache = Path.Combine(game, "appdata", "shaders_cache", "r4", "pp_bloom.ps", "variant");
        var modCache = Path.Combine(mod, "appdata", "shaders_cache", "r4", "pp_bloom.ps", "variant");
        var profileCache = Path.Combine(workspace, "userdata", "shaders_cache", "r4", "pp_bloom.ps", "variant");
        Directory.CreateDirectory(Path.GetDirectoryName(baseCache)!);
        Directory.CreateDirectory(Path.GetDirectoryName(modCache)!);
        Directory.CreateDirectory(Path.GetDirectoryName(profileCache)!);
        File.WriteAllText(baseCache, "base cache");
        File.WriteAllText(modCache, "mod cache");
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            Id = "profile-shader-cache",
            Name = "Shader cache",
            GameInstallPath = game,
            ExecutableRelativePath = @"bin_x64\xrEngine.exe",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        profile.Mods.Add(new ModEntry
        {
            Id = "shader-cache-mod",
            Name = "Shader cache patch",
            SourcePath = mod,
            IsEnabled = true,
            Order = 1
        });
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var backend = new UsvfsLaunchBackend(new RecordingUsvfsRuntime(), game);

        await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        Assert.Equal(
            "mod cache",
            File.ReadAllText(profileCache));
        Assert.Equal("base cache", File.ReadAllText(baseCache));
        Assert.Equal("mod cache", File.ReadAllText(modCache));
    }

    [Fact]
    public async Task PrepareAsyncSeedsUserSettingsFromHighestPriorityModAppData()
    {
        var game = CreateDirectory("user-settings-game");
        var mod = CreateDirectory("user-settings-mod");
        var workspace = CreateDirectory("user-settings-workspace");
        File.WriteAllText(
            Path.Combine(game, "fsgame.ltx"),
            "$app_data_root$ = true | false | $fs_root$ | appdata\\");
        Directory.CreateDirectory(Path.Combine(game, "bin_x64"));
        Directory.CreateDirectory(Path.Combine(game, "appdata"));
        Directory.CreateDirectory(Path.Combine(mod, "appdata"));
        CopyExecutable(Path.Combine(game, "bin_x64", "xrEngine.exe"), WindowsExecutableArchitecture.X64);
        File.WriteAllText(Path.Combine(game, "appdata", "user.ltx"), "base settings");
        File.WriteAllText(Path.Combine(mod, "appdata", "user.ltx"), "fix settings");
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            Id = "profile-user-settings",
            Name = "User settings",
            GameInstallPath = game,
            ExecutableRelativePath = @"bin_x64\xrEngine.exe",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        profile.Mods.Add(new ModEntry
        {
            Id = "user-settings-fix",
            Name = "User settings fix",
            SourcePath = mod,
            IsEnabled = true,
            Order = 1
        });
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var backend = new UsvfsLaunchBackend(new RecordingUsvfsRuntime(), game);

        await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        Assert.Equal(
            "fix settings",
            File.ReadAllText(Path.Combine(workspace, "userdata", "user.ltx")));
        Assert.Equal("base settings", File.ReadAllText(Path.Combine(game, "appdata", "user.ltx")));
        Assert.Equal("fix settings", File.ReadAllText(Path.Combine(mod, "appdata", "user.ltx")));
    }

    [Fact]
    public async Task PrepareAsyncStartsAnomalyLauncherAndKeepsManualEngineOverride()
    {
        var game = CreateDirectory("anomaly-game");
        var mod = CreateDirectory("anomaly-mod");
        var patch = CreateDirectory("anomaly-patch");
        var workspace = CreateDirectory("profile-anomaly-workspace");
        File.WriteAllText(
            Path.Combine(game, "fsgame.ltx"),
            "$app_data_root$ = true | false | $fs_root$ | appdata\\" + Environment.NewLine +
            "$arch_dir_patches$ = false | true | $fs_root$ | patches\\");
        Directory.CreateDirectory(Path.Combine(game, "appdata"));
        File.WriteAllLines(Path.Combine(game, "AnomalyLauncher.cfg"), ["DX11", "AVX", "1"]);
        File.Copy(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "cmd.exe"),
            Path.Combine(mod, "AnomalyLauncher.exe"));
        File.WriteAllText(Path.Combine(game, "commandline.txt"), "-smap2048");
        Directory.CreateDirectory(Path.Combine(game, "bin"));
        Directory.CreateDirectory(Path.Combine(mod, "bin"));
        File.WriteAllText(Path.Combine(game, "bin", "runtime.dll"), "base-runtime");
        File.WriteAllText(Path.Combine(game, "bin", "AnomalyDX9.exe"), "unused-engine");
        var engine = Path.Combine(mod, "bin", "AnomalyDX11AVX.exe");
        File.WriteAllText(engine, string.Empty);
        var dx9AvxEngine = Path.Combine(mod, "bin", "AnomalyDX9AVX.exe");
        CopyExecutable(dx9AvxEngine, WindowsExecutableArchitecture.X64);
        File.WriteAllText(Path.Combine(mod, "bin", "AnomalyDX11.pdb"), "debug symbols");
        File.WriteAllText(Path.Combine(mod, "bin", "feature.dll"), "mod-feature");
        Directory.CreateDirectory(Path.Combine(mod, "db", "mods"));
        File.WriteAllText(Path.Combine(mod, "db", "mods", "engine-data.db0"), "engine data");
        Directory.CreateDirectory(Path.Combine(patch, "bin"));
        var patchEngine = Path.Combine(patch, "bin", "AnomalyDX9AVX.exe");
        File.Copy(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe"),
            patchEngine);
        CreateUsvfsRuntimeFiles(game);

        var profile = new ModProfile
        {
            Id = "profile-anomaly-usvfs",
            Name = "Anomaly",
            GameInstallPath = game,
            ExecutableRelativePath = "AnomalyLauncher.exe",
            LaunchArguments = "-dbg",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem,
            UseBaseGameData = true
        };
        profile.Mods.Add(new ModEntry
        {
            Id = "anomaly-engine",
            Name = "Anomaly engine",
            SourcePath = mod,
            IsEnabled = true,
            Order = 1
        });
        profile.Mods.Add(new ModEntry
        {
            Id = "anomaly-engine-patch",
            Name = "Anomaly engine patch",
            SourcePath = patch,
            IsEnabled = true,
            Order = 2
        });
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var runtime = new RecordingUsvfsRuntime();
        var backend = new UsvfsLaunchBackend(runtime, game);

        var plan = await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        Assert.EndsWith("AnomalyLauncher.exe", plan.ExecutablePath);
        Assert.All(plan.ExecutablePath, character => Assert.True(character <= 0x7F));
        Assert.True(FileSystemSafety.IsDirectoryInside(
            plan.ExecutablePath,
            Path.Combine(workspace, ".usvfs-bootstrap")));
        Assert.DoesNotContain(
            Path.Combine(workspace, "userdata"),
            plan.ExecutablePath,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Path.Combine(game, "appdata"), File.ReadAllText(Path.Combine(workspace, "userdata", "overwrite", "fsgame.ltx")));
        Assert.DoesNotContain(runtime.MappingPlan!.Operations, operation => operation.SourceName == "shared game data");
        Assert.Equal(WindowsExecutableArchitecture.X86, WindowsExecutableArchitectureDetector.Detect(plan.ExecutablePath));
        Assert.Equal("-dbg", plan.Arguments);
        var bootstrapRoot = Path.GetDirectoryName(plan.ExecutablePath)!;
        Assert.Equal(bootstrapRoot, plan.WorkingDirectory);
        Assert.Equal(bootstrapRoot, runtime.MappingPlan?.VirtualRoot);
        Assert.DoesNotContain(
            runtime.MappingPlan!.Operations,
            operation => FileSystemSafety.IsSameDirectory(operation.SourcePath, game));
        Assert.DoesNotContain(
            runtime.MappingPlan.Operations,
            operation => FileSystemSafety.IsSameDirectory(operation.SourcePath, mod));
        Assert.DoesNotContain(
            runtime.MappingPlan.Operations,
            operation => FileSystemSafety.IsSameDirectory(operation.SourcePath, Path.Combine(game, "bin")));
        Assert.DoesNotContain(
            runtime.MappingPlan.Operations,
            operation => FileSystemSafety.IsSameDirectory(operation.SourcePath, Path.Combine(mod, "bin")));
        Assert.Contains(
            runtime.MappingPlan.Operations,
            operation => FileSystemSafety.IsSameDirectory(operation.SourcePath, Path.Combine(mod, "db")));
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(mod, "AnomalyLauncher.exe")),
            File.ReadAllBytes(plan.ExecutablePath));
        Assert.Equal(
            File.ReadAllBytes(engine),
            File.ReadAllBytes(Path.Combine(bootstrapRoot, "bin", "AnomalyDX11AVX.exe")));
        Assert.Equal(
            File.ReadAllBytes(patchEngine),
            File.ReadAllBytes(Path.Combine(bootstrapRoot, "bin", "AnomalyDX9AVX.exe")));
        Assert.Equal(
            "base-runtime",
            File.ReadAllText(Path.Combine(bootstrapRoot, "bin", "runtime.dll")));
        Assert.Equal(
            "mod-feature",
            File.ReadAllText(Path.Combine(bootstrapRoot, "bin", "feature.dll")));
        Assert.False(File.Exists(Path.Combine(bootstrapRoot, "bin", "AnomalyDX11.pdb")));

        var bootstrapConfiguration = Path.Combine(bootstrapRoot, "AnomalyLauncher.cfg");
        File.WriteAllText(bootstrapConfiguration, "DX9\nNOAVX\n1");
        File.WriteAllText(Path.Combine(bootstrapRoot, "commandline.txt"), "-smap4096");
        Assert.Equal(["DX11", "AVX", "1"], File.ReadAllLines(Path.Combine(game, "AnomalyLauncher.cfg")));
        Assert.Equal("-smap2048", File.ReadAllText(Path.Combine(game, "commandline.txt")));

        profile.UsvfsExecutableOverrideRelativePath = @"bin\AnomalyDX9AVX.exe";
        var overridePlan = await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        Assert.EndsWith(Path.Combine("bin", "AnomalyDX9AVX.exe"), overridePlan.ExecutablePath);
        Assert.Equal(File.ReadAllBytes(patchEngine), File.ReadAllBytes(overridePlan.ExecutablePath));
        Assert.Equal("base-runtime", File.ReadAllText(Path.Combine(Path.GetDirectoryName(overridePlan.ExecutablePath)!, "runtime.dll")));
        Assert.Equal("mod-feature", File.ReadAllText(Path.Combine(Path.GetDirectoryName(overridePlan.ExecutablePath)!, "feature.dll")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(overridePlan.ExecutablePath)!, "AnomalyDX11AVX.exe")));
        Assert.Equal(
            "DX9\nNOAVX\n1",
            File.ReadAllText(Path.Combine(workspace, "userdata", "writable-game-files", "AnomalyLauncher.cfg")));
        Assert.Equal("-smap4096 -dbg", overridePlan.Arguments);
        Assert.DoesNotContain(runtime.MappingPlan!.Operations, operation => operation.SourceName == "shared game data");

        profile.UsvfsExecutableOverrideRelativePath = string.Empty;
        File.WriteAllText(Path.Combine(workspace, "userdata", "writable-game-files", "AnomalyLauncher.cfg"), "DX9\nAVX\n1");
        File.AppendAllText(Path.Combine(game, "fsgame.ltx"), "\n$game_saves$ = true | false | $app_data_root$ | slots\n");
        var saves = Path.Combine(layerPlan.GameDataRoot, "slots");
        Directory.CreateDirectory(saves);
        var savePath = Path.Combine(saves, "quicksave.scop");
        File.WriteAllText(savePath, "save");
        var saveContext = new ProfileLaunchBackendContext(game, profile, layerPlan, manifest, SavedGamePath: savePath);
        var savePlan = await backend.PrepareAsync(
            saveContext,
            new Progress<string>());

        Assert.EndsWith(Path.Combine("bin", "AnomalyDX9AVX.exe"), savePlan.ExecutablePath);
        Assert.Equal("-dbg -start server(quicksave/single/alife/load) client(localhost)", savePlan.Arguments);
        Assert.Equal("-dbg", profile.LaunchArguments);
        File.WriteAllText(Path.Combine(workspace, "userdata", "writable-game-files", "commandline.txt"), "-smap4096\n-load other");
        await Assert.ThrowsAsync<InvalidOperationException>(() => backend.PrepareAsync(saveContext, new Progress<string>()));
    }

    [Fact]
    public async Task PrepareAsyncStartsRenamedAnomalyLauncherThroughBootstrap()
    {
        var game = CreateDirectory("renamed-anomaly-game");
        var workspace = CreateDirectory("renamed-anomaly-workspace");
        var runtimeDirectory = CreateDirectory("renamed-anomaly-runtime");
        const string launcherName = "MyAnomalyLauncher.exe";
        File.WriteAllText(
            Path.Combine(game, "fsgame.ltx"),
            "$app_data_root$ = true | false | $fs_root$ | appdata\\");
        File.WriteAllText(Path.Combine(game, "AnomalyLauncher.cfg"), "DX11\nNOAVX\n1");
        File.Copy(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "cmd.exe"),
            Path.Combine(game, launcherName));
        Directory.CreateDirectory(Path.Combine(game, "bin"));
        CopyExecutable(Path.Combine(game, "bin", "AnomalyDX11.exe"), WindowsExecutableArchitecture.X64);
        CreateUsvfsRuntimeFiles(runtimeDirectory);

        var profile = new ModProfile
        {
            Id = "profile-renamed-anomaly-usvfs",
            Name = "Renamed Anomaly",
            GameInstallPath = game,
            ExecutableRelativePath = launcherName,
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var runtime = new RecordingUsvfsRuntime();
        var backend = new UsvfsLaunchBackend(runtime, runtimeDirectory);

        var plan = await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        Assert.EndsWith(launcherName, plan.ExecutablePath);
        Assert.True(FileSystemSafety.IsDirectoryInside(
            plan.ExecutablePath,
            Path.Combine(workspace, ".usvfs-bootstrap")));
        Assert.Equal(Path.GetDirectoryName(plan.ExecutablePath), plan.WorkingDirectory);
        Assert.Equal(Path.GetDirectoryName(plan.ExecutablePath), runtime.MappingPlan?.VirtualRoot);
    }

    [Fact]
    public async Task PrepareAsyncAllowsX86ExecutableWhenCrossArchitectureRuntimeIsPresent()
    {
        var game = CreateDirectory("x86-game");
        var workspace = CreateDirectory("x86-workspace");
        Directory.CreateDirectory(Path.Combine(game, "bin"));
        File.WriteAllText(
            Path.Combine(game, "fsgame.ltx"),
            "$app_data_root$ = true | false | $fs_root$ | appdata\\");
        var x86Executable = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "SysWOW64",
            "cmd.exe");
        Assert.True(File.Exists(x86Executable));
        File.Copy(x86Executable, Path.Combine(game, "bin", "Play.exe"));
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            Id = "profile-x86-usvfs",
            Name = "x86",
            GameInstallPath = game,
            ExecutableRelativePath = @"bin\Play.exe",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var backend = new UsvfsLaunchBackend(new RecordingUsvfsRuntime(), game);

        var plan = await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        Assert.Equal(LaunchBackendKind.VirtualFileSystem, plan.BackendKind);
        Assert.Equal(WindowsExecutableArchitecture.X86, WindowsExecutableArchitectureDetector.Detect(plan.ExecutablePath));
        Assert.Equal(Path.Combine(game, "bin", "Play.exe"), plan.ExecutablePath);
        Assert.Equal(game, plan.WorkingDirectory);
    }

    [Fact]
    public async Task PrepareAsyncUsesPhysicalRootForBaseExecutableWithoutModEngineFiles()
    {
        var game = CreateDirectory("physical-root-game");
        var mod = CreateDirectory("physical-root-mod");
        var workspace = CreateDirectory("physical-root-workspace");
        Directory.CreateDirectory(Path.Combine(game, "bin"));
        Directory.CreateDirectory(Path.Combine(mod, "gamedata"));
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | userdata\\");
        Directory.CreateDirectory(Path.Combine(game, "userdata"));
        File.WriteAllText(Path.Combine(game, "userdata", "user.ltx"), "base user settings");
        var executable = Path.Combine(game, "bin", "xrEngine.exe");
        File.Copy(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "cmd.exe"),
            executable);
        File.WriteAllText(Path.Combine(mod, "gamedata", "mod.txt"), "mod");
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            Id = "profile-physical-root",
            Name = "Physical root",
            GameInstallPath = game,
            ExecutableRelativePath = @"bin\xrEngine.exe",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        profile.Mods.Add(new ModEntry
        {
            Id = "data-mod",
            Name = "Data mod",
            SourcePath = mod,
            IsEnabled = true,
            Order = 1
        });
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var runtime = new RecordingUsvfsRuntime();
        var backend = new UsvfsLaunchBackend(runtime, game);

        var plan = await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        Assert.Equal(executable, plan.ExecutablePath);
        Assert.Equal(game, plan.WorkingDirectory);
        Assert.Equal(game, runtime.MappingPlan?.VirtualRoot);
        Assert.False(Directory.Exists(Path.Combine(workspace, ".usvfs-bootstrap")));
        Assert.DoesNotContain(
            runtime.MappingPlan!.Operations,
            operation => FileSystemSafety.IsSameDirectory(operation.SourcePath, game));
        Assert.Contains(
            runtime.MappingPlan.Operations,
            operation => FileSystemSafety.IsSameDirectory(operation.SourcePath, mod));
        Assert.Equal(
            "base user settings",
            File.ReadAllText(Path.Combine(workspace, "userdata", "user.ltx")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PrepareAsyncUsesPhysicalRootForXRayArchiveDirectoriesWithModEngine(bool hasLoaderFileInBase, bool pinWithForwardSlash)
    {
        var game = CreateDirectory("archive-root-game");
        var mod = CreateDirectory("archive-root-mod");
        var workspace = CreateDirectory("archive-root-workspace");
        Directory.CreateDirectory(Path.Combine(game, "patches"));
        Directory.CreateDirectory(Path.Combine(mod, "bin_x64"));
        File.WriteAllText(
            Path.Combine(game, "fsgame.ltx"),
            "$app_data_root$ = true | false | $fs_root$ | appdata\\" + Environment.NewLine +
            "$arch_dir_patches$ = false | true | $fs_root$ | patches\\");
        File.WriteAllText(Path.Combine(game, "patches", "xpatch_02.db"), "game patch");
        File.Copy(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "cmd.exe"),
            Path.Combine(mod, "bin_x64", "xrEngine.exe"));
        File.WriteAllText(Path.Combine(mod, "bin_x64", "engine_patch.dll"), "mod engine");
        if (hasLoaderFileInBase)
        {
            Directory.CreateDirectory(Path.Combine(game, "bin_x64"));
            File.WriteAllText(Path.Combine(game, "bin_x64", "engine_dependency.dll"), "base dependency");
        }
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            Id = "profile-archive-root",
            Name = "Archive root",
            GameInstallPath = game,
            ExecutableRelativePath = pinWithForwardSlash ? "bin_x64/xrEngine.exe" : @"bin_x64\xrEngine.exe",
            ExecutableSourcePath = pinWithForwardSlash ? mod : string.Empty,
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        profile.Mods.Add(new ModEntry
        {
            Id = "archive-engine-mod",
            Name = "Archive engine",
            SourcePath = mod,
            IsEnabled = true,
            Order = 1
        });
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var runtime = new RecordingUsvfsRuntime();
        var backend = new UsvfsLaunchBackend(runtime, game);

        var plan = await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        Assert.Equal(Path.GetFullPath(Path.Combine(game, profile.ExecutableRelativePath)), plan.ExecutablePath);
        var bootstrap = Path.Combine(workspace, ".usvfs-bootstrap");
        Assert.Equal(hasLoaderFileInBase, Directory.Exists(bootstrap));
        var imageRoot = hasLoaderFileInBase ? bootstrap : mod;
        Assert.Equal(Path.GetFullPath(Path.Combine(imageRoot, profile.ExecutableRelativePath)), runtime.MappingPlan?.Operations[^1].SourcePath);
        if (hasLoaderFileInBase)
        {
            Assert.Equal("base dependency", File.ReadAllText(Path.Combine(bootstrap, "bin_x64", "engine_dependency.dll")));
            Assert.Equal("mod engine", File.ReadAllText(Path.Combine(bootstrap, "bin_x64", "engine_patch.dll")));
        }
        Assert.Equal(game, plan.WorkingDirectory);
        Assert.Equal(game, runtime.MappingPlan?.VirtualRoot);
        Assert.True(File.Exists(Path.Combine(game, "patches", "xpatch_02.db")));
        Assert.DoesNotContain(
            runtime.MappingPlan!.Operations,
            operation => FileSystemSafety.IsSameDirectory(operation.SourcePath, game));
        Assert.Contains(
            runtime.MappingPlan.Operations,
            operation => FileSystemSafety.IsSameDirectory(operation.SourcePath, mod));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrepareAsyncUsesDirectoryOfEffectiveFsgame(bool excludeNestedFile)
    {
        var game = CreateDirectory("effective-fsgame-game");
        var mod = CreateDirectory("effective-fsgame-mod");
        var workspace = CreateDirectory("effective-fsgame-workspace");
        var profile = new ModProfile
        {
            GameInstallPath = game,
            ExecutableRelativePath = "xrEngine.exe",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        var settings = "$app_data_root$ = true | false | userdata" + Path.DirectorySeparatorChar;
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), settings);
        Directory.CreateDirectory(Path.Combine(game, "extra"));
        Directory.CreateDirectory(Path.Combine(mod, "extra"));
        File.WriteAllText(Path.Combine(mod, "extra", "fsgame.ltx"), settings);
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(mod, profile.ExecutableRelativePath));
        CreateUsvfsRuntimeFiles(game);
        var entry = new ModEntry { SourcePath = mod, Order = 1 };
        if (excludeNestedFile)
            entry.ExcludedFiles.Add(Path.Combine("extra", "fsgame.ltx"));
        profile.Mods.Add(entry);
        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
        var plan = await new UsvfsLaunchBackend(new RecordingUsvfsRuntime(), game)
            .PrepareAsync(new ProfileLaunchBackendContext(game, profile, layers, manifest), new Progress<string>());
        await using var runtimeLease = plan.RuntimeLease!;

        Assert.Equal(game, plan.WorkingDirectory);
        Assert.Equal(game, manifest.LaunchPlan?.WorkingDirectory);
        Assert.Contains(Path.Combine(workspace, "userdata"), File.ReadAllText(Path.Combine(manifest.WriteOverlayRoot, "fsgame.ltx")));
        Assert.False(File.Exists(Path.Combine(manifest.WriteOverlayRoot, "extra", "fsgame.ltx")));
    }

    [Fact]
    public async Task PrepareAsyncDoesNotOverwriteExistingProfileUserSettings()
    {
        var game = CreateDirectory("existing-user-game");
        var workspace = CreateDirectory(Path.Combine("StalkerModLauncher", "Workspaces", "profile-profile-existing-user"));
        Directory.CreateDirectory(Path.Combine(game, "bin_x64"));
        Directory.CreateDirectory(Path.Combine(game, "userdata"));
        Directory.CreateDirectory(Path.Combine(workspace, "userdata"));
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | userdata\\");
        File.WriteAllText(Path.Combine(game, "userdata", "user.ltx"), "base settings");
        File.WriteAllText(Path.Combine(workspace, "userdata", "user.ltx"), "profile settings");
        Directory.CreateDirectory(Path.Combine(workspace, "userdata", "savedgames"));
        File.WriteAllText(Path.Combine(workspace, "userdata", "savedgames", "old.sav"), "old save");
        File.Copy(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "cmd.exe"),
            Path.Combine(game, "bin_x64", "xrEngine.exe"));
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            Id = "profile-existing-user",
            Name = "Existing user",
            WorkspacePath = workspace,
            GameInstallPath = game,
            ExecutableRelativePath = @"bin_x64\xrEngine.exe",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        var paths = new AppPaths(Path.Combine(_root, "new-config"), Path.Combine(_root, "new-workspaces"), false);
        var manager = new ProfileManager(paths, new WorkspaceBuilder(paths));
        Assert.Equal(workspace, manager.EnsureProfileFolderPath(profile));
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var backend = new UsvfsLaunchBackend(new RecordingUsvfsRuntime(), game);

        await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        Assert.Equal(
            "profile settings",
            File.ReadAllText(Path.Combine(workspace, "userdata", "user.ltx")));
        Assert.Equal("old save", File.ReadAllText(Path.Combine(workspace, "userdata", "savedgames", "old.sav")));
        Assert.Contains(Path.Combine(workspace, "userdata"), File.ReadAllText(Path.Combine(manifest.WriteOverlayRoot, "fsgame.ltx")));
        Assert.Equal(workspace, profile.WorkspacePath);
        Assert.False(Directory.Exists(paths.WorkspaceRoot));
    }

    [Fact]
    public async Task PrepareAsyncKeepsBootstrapWhenModProvidesEngineDll()
    {
        var game = CreateDirectory("mod-engine-game");
        var mod = CreateDirectory("mod-engine-mod");
        var workspace = CreateDirectory("mod-engine-workspace");
        Directory.CreateDirectory(Path.Combine(game, "bin_x64"));
        Directory.CreateDirectory(Path.Combine(mod, "bin_x64"));
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | userdata\\");
        var executable = Path.Combine(game, "bin_x64", "xrEngine.exe");
        File.Copy(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "cmd.exe"),
            executable);
        File.WriteAllText(Path.Combine(mod, "bin_x64", "engine_patch.dll"), "patch");
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            Id = "profile-mod-engine",
            Name = "Mod engine",
            GameInstallPath = game,
            ExecutableRelativePath = @"bin_x64\xrEngine.exe",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        profile.Mods.Add(new ModEntry
        {
            Id = "engine-mod",
            Name = "Engine mod",
            SourcePath = mod,
            IsEnabled = true,
            Order = 1
        });
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var backend = new UsvfsLaunchBackend(new RecordingUsvfsRuntime(), game);

        var plan = await backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>());

        Assert.EndsWith(Path.Combine("bin_x64", "xrEngine.exe"), plan.ExecutablePath);
        Assert.DoesNotContain(
            Path.Combine(workspace, "userdata", "usvfs-bootstrap"),
            plan.ExecutablePath,
            StringComparison.OrdinalIgnoreCase);
        Assert.True(FileSystemSafety.IsDirectoryInside(
            plan.ExecutablePath,
            Path.Combine(workspace, ".usvfs-bootstrap")));
        Assert.Equal("patch", File.ReadAllText(Path.Combine(Path.GetDirectoryName(plan.ExecutablePath)!, "engine_patch.dll")));
    }

    [Fact]
    public async Task PrepareAsyncRejectsX86ExecutableWhenX86RuntimeIsMissing()
    {
        var game = CreateDirectory("x86-missing-runtime-game");
        var workspace = CreateDirectory("x86-missing-runtime-workspace");
        Directory.CreateDirectory(Path.Combine(game, "bin"));
        File.WriteAllText(
            Path.Combine(game, "fsgame.ltx"),
            "$app_data_root$ = true | false | $fs_root$ | appdata\\");
        var x86Executable = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "SysWOW64",
            "cmd.exe");
        Assert.True(File.Exists(x86Executable));
        File.Copy(x86Executable, Path.Combine(game, "bin", "Play.exe"));
        CreateX64RuntimeFiles(game);
        var profile = new ModProfile
        {
            Id = "profile-x86-missing-runtime",
            Name = "x86 missing runtime",
            GameInstallPath = game,
            ExecutableRelativePath = @"bin\Play.exe",
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        var layerPlan = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layerPlan, workspace);
        var backend = new UsvfsLaunchBackend(new RecordingUsvfsRuntime(), game);

        var error = await Assert.ThrowsAsync<FileNotFoundException>(() => backend.PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layerPlan, manifest),
            new Progress<string>()));

        Assert.Contains(UsvfsRuntimeFiles.X86DllFileName, error.Message);
        Assert.Contains(UsvfsRuntimeFiles.X86HostFileName, error.Message);
        Assert.Contains("32-битной игры", error.Message);
    }

    [Fact]
    public async Task PrepareAsyncRunsOnWorkerAndDeliversProgressToDispatcher()
    {
        var context = CreatePreparationContext();
        var runtime = new RecordingUsvfsRuntime();
        var backend = new UsvfsLaunchBackend(runtime, context.GamePath);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    var callerThread = Environment.CurrentManagedThreadId;
                    var progressThreads = new List<int>();
                    var plan = await backend.PrepareAsync(context,
                        new Progress<string>(_ => progressThreads.Add(Environment.CurrentManagedThreadId)));
                    await Dispatcher.Yield(DispatcherPriority.Background);

                    Assert.NotEqual(callerThread, runtime.CreationThreadId);
                    Assert.NotEmpty(progressThreads);
                    Assert.All(progressThreads, id => Assert.Equal(callerThread, id));
                    await plan.RuntimeLease!.DisposeAsync();
                    completion.SetResult();
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
                finally
                {
                    dispatcher.InvokeShutdown();
                }
            }));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
        thread.Join();
    }

    [Fact]
    public async Task PrepareAsyncUsesCapturedProfileSettingsAndModSources()
    {
        var context = CreatePreparationContext();
        var original = context.Profile;
        original.LaunchArguments = "-before";
        var runtime = new RecordingUsvfsRuntime();
        var backend = new UsvfsLaunchBackend(runtime, context.GamePath);
        var changed = false;
        var progress = new InlineProgress<string>(_ =>
        {
            if (changed)
            {
                return;
            }
            changed = true;
            original.Id = "changed";
            original.LaunchArguments = "-after";
            original.GameInstallPath = Path.Combine(_root, "missing-game");
            original.ExecutableRelativePath = @"bin\missing.exe";
            original.ExecutableSourcePath = Path.Combine(_root, "missing-mod");
            original.UsvfsExecutableOverrideRelativePath = @"bin\invalid.exe";
            original.Mods[0].IsEnabled = false;
            original.Mods.Clear();
        });

        var plan = await backend.PrepareAsync(context, progress);

        Assert.True(changed);
        Assert.Equal("-before", plan.Arguments);
        Assert.Equal("stalker_launcher_snapshot", runtime.Options!.InstanceName);
        Assert.Equal("-after", original.LaunchArguments);
        await plan.RuntimeLease!.DisposeAsync();
    }

    [Fact]
    public async Task PrepareAsyncAlreadyCanceledDoesNotWriteProfileDataOrCreateSession()
    {
        var context = CreatePreparationContext();
        var runtime = new RecordingUsvfsRuntime();
        var backend = new UsvfsLaunchBackend(runtime, context.GamePath);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.PrepareAsync(
            context, new Progress<string>(), cancellation.Token));

        Assert.Null(runtime.MappingPlan);
        Assert.False(Directory.Exists(context.OverlayManifest!.WriteOverlayRoot));
    }

    [Fact]
    public async Task PrepareAsyncCancellationDuringSessionCreationDisposesSession()
    {
        var context = CreatePreparationContext();
        using var cancellation = new CancellationTokenSource();
        var runtime = new RecordingUsvfsRuntime { OnCreateSession = cancellation.Cancel };
        var backend = new UsvfsLaunchBackend(runtime, context.GamePath);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.PrepareAsync(
            context, new Progress<string>(), cancellation.Token));

        Assert.NotNull(runtime.MappingPlan);
        Assert.True(runtime.Session.IsDisposed);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(UsvfsFeatureGate.EnableEnvironmentVariable, _previousGateValue);
        if (Directory.Exists(_root))
        {
            foreach (var directory in Directory.EnumerateDirectories(_root))
                AnomalyAppDataAlias.Detach(Path.Combine(directory, ".usvfs-bootstrap"));
            Directory.Delete(_root, recursive: true);
        }
    }

    private string CreateDirectory(string relativePath)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(path);
        return path;
    }

    [Theory]
    [InlineData(WindowsExecutableArchitecture.X64, false)]
    [InlineData(WindowsExecutableArchitecture.X86, false)]
    [InlineData(WindowsExecutableArchitecture.X64, true)]
    [InlineData(WindowsExecutableArchitecture.X86, true)]
    public async Task MissingVirtualWorkingDirectoryUsesProfileDirectory(WindowsExecutableArchitecture architecture, bool imageFromMod)
    {
        var game = CreateDirectory("virtual-cwd-game");
        var mod = CreateDirectory("virtual-cwd-mod");
        var workspace = CreateDirectory("virtual-cwd-workspace");
        var imageRoot = imageFromMod ? mod : game;
        Directory.CreateDirectory(Path.Combine(imageRoot, "bin"));
        CopyExecutable(Path.Combine(imageRoot, "bin", "xr_3da.exe"), architecture);
        Directory.CreateDirectory(Path.Combine(mod, "config"));
        var config = Path.Combine(mod, "config", "custom.ltx");
        File.WriteAllText(config, "$app_data_root$ = true | false | userdata\\");
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            GameInstallPath = game,
            FsgameSourcePath = config,
            ExecutableRelativePath = @"bin\xr_3da.exe"
        };
        profile.Mods.Add(new ModEntry { SourcePath = mod, IsEnabled = true, Order = 1 });
        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
        var x64 = new RecordingUsvfsRuntime();
        var x86 = new RecordingUsvfsRuntime();
        var plan = await new UsvfsLaunchBackend(x64, game, x86).PrepareAsync(
            new ProfileLaunchBackendContext(game, profile, layers, manifest), new Progress<string>());
        try
        {
            Assert.True(Directory.Exists(plan.WorkingDirectory));
            Assert.Contains(".usvfs-bootstrap", plan.WorkingDirectory, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(game, "config")));
            var selectedRuntime = imageFromMod || architecture == WindowsExecutableArchitecture.X86 ? x86 : x64;
            Assert.NotNull(selectedRuntime.MappingPlan);
            Assert.Null((selectedRuntime == x86 ? x64 : x86).MappingPlan);
            if (imageFromMod)
            {
                Assert.Equal(Path.Combine(game, profile.ExecutableRelativePath), plan.ExecutablePath);
                Assert.Equal(game, selectedRuntime.MappingPlan.VirtualRoot);
                var workingRoot = Path.GetDirectoryName(plan.WorkingDirectory)!;
                Assert.Contains(selectedRuntime.MappingPlan.Operations,
                    operation => operation.SourcePath == mod && operation.DestinationPath == workingRoot);
            }
        }
        finally { await plan.RuntimeLease!.DisposeAsync(); }
    }

    private ProfileLaunchBackendContext CreatePreparationContext()
    {
        var game = CreateDirectory("background-game");
        var mod = CreateDirectory("background-mod");
        var workspace = CreateDirectory("background-workspace");
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | $fs_root$ | appdata\\");
        Directory.CreateDirectory(Path.Combine(mod, "bin"));
        CopyExecutable(Path.Combine(mod, "bin", "XR_3DA.exe"), WindowsExecutableArchitecture.X64);
        CreateUsvfsRuntimeFiles(game);
        var profile = new ModProfile
        {
            Id = "snapshot",
            GameInstallPath = game,
            ExecutableRelativePath = @"bin\XR_3DA.exe",
            ExecutableSourcePath = mod,
            LaunchBackendKind = LaunchBackendKind.VirtualFileSystem
        };
        profile.Mods.Add(new ModEntry { Name = "Engine", SourcePath = mod, IsEnabled = true, Order = 1 });
        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        return new ProfileLaunchBackendContext(game, profile, layers,
            OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace));
    }

    [Fact]
    public async Task BootstrapLoaderHonorsExcludedModFile()
    {
        var context = CreatePreparationContext();
        var sourceDll = Path.Combine(context.GamePath, "bin", "test-loader.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceDll)!);
        File.WriteAllText(sourceDll, "base loader");
        var mod = context.Profile.Mods[0];
        File.WriteAllText(Path.Combine(mod.SourcePath, "bin", "test-loader.dll"), "excluded loader");
        mod.ExcludedFiles.Add(Path.Combine("bin", "test-loader.dll"));
        var plan = await new UsvfsLaunchBackend(new RecordingUsvfsRuntime(), context.GamePath)
            .PrepareAsync(context, new Progress<string>());
        try
        {
            Assert.Equal("base loader", File.ReadAllText(Path.Combine(Path.GetDirectoryName(plan.ExecutablePath)!, "test-loader.dll")));
        }
        finally { await plan.RuntimeLease!.DisposeAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExcludedEngineUsesBaseExecutableUnlessManuallyPinned(bool pinned)
    {
        var context = CreatePreparationContext();
        var relative = context.Profile.ExecutableRelativePath;
        var baseExe = Path.Combine(context.GamePath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(baseExe)!);
        CopyExecutable(baseExe, WindowsExecutableArchitecture.X64);
        File.AppendAllText(baseExe, "base engine");
        // Force a bootstrap so the test checks its physical EXE, not only the launch-plan.
        File.WriteAllText(Path.Combine(context.Profile.Mods[0].SourcePath, "bin", "loader.dll"), "loader");
        context.Profile.Mods[0].ExcludedFiles.Add(relative);
        if (!pinned) context.Profile.ExecutableSourcePath = string.Empty;
        var expected = pinned ? Path.Combine(context.Profile.Mods[0].SourcePath, relative) : baseExe;

        var runtime = new RecordingUsvfsRuntime();
        var plan = await new UsvfsLaunchBackend(runtime, context.GamePath)
            .PrepareAsync(context, new Progress<string>());
        try
        {
            var launchedImage = plan.ExecutablePath;
            if (pinned)
            {
                Assert.Equal(baseExe, plan.ExecutablePath);
                launchedImage = runtime.MappingPlan!.Operations.Last(
                    operation => operation.DestinationPath == baseExe).SourcePath;
            }
            else
            {
                Assert.Contains(".usvfs-bootstrap", plan.ExecutablePath, StringComparison.Ordinal);
            }
            Assert.Equal(File.ReadAllBytes(expected), File.ReadAllBytes(launchedImage));
        }
        finally { await plan.RuntimeLease!.DisposeAsync(); }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private static void CreateUsvfsRuntimeFiles(string directory)
    {
        CreateX64RuntimeFiles(directory);
        CopyExecutable(
            Path.Combine(directory, UsvfsRuntimeFiles.X86DllFileName),
            WindowsExecutableArchitecture.X86);
        CopyExecutable(
            Path.Combine(directory, UsvfsRuntimeFiles.X86ProxyFileName),
            WindowsExecutableArchitecture.X86);
        CopyExecutable(
            Path.Combine(directory, UsvfsRuntimeFiles.X86HostFileName),
            WindowsExecutableArchitecture.X86);
    }

    private static void CreateX64RuntimeFiles(string directory)
    {
        CopyExecutable(
            Path.Combine(directory, UsvfsRuntimeFiles.ControllerDllFileName),
            WindowsExecutableArchitecture.X64);
        CopyExecutable(
            Path.Combine(directory, UsvfsRuntimeFiles.X64ProxyFileName),
            WindowsExecutableArchitecture.X64);
    }

    private static void CopyExecutable(string destination, WindowsExecutableArchitecture architecture)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var systemDirectory = architecture == WindowsExecutableArchitecture.X86 ? "SysWOW64" : "System32";
        var source = Path.Combine(windows, systemDirectory, "cmd.exe");
        Assert.True(File.Exists(source));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
    }

    private sealed class RecordingUsvfsRuntime : IUsvfsRuntime
    {
        public UsvfsMappingPlan? MappingPlan { get; private set; }
        public UsvfsRuntimeOptions? Options { get; private set; }
        public int CreationThreadId { get; private set; }
        public Action? OnCreateSession { get; init; }
        public FakeUsvfsRuntimeSession Session { get; } = new();

        public IUsvfsRuntimeSession CreateSession(
            UsvfsMappingPlan mappingPlan,
            UsvfsRuntimeOptions options,
            IProgress<string>? progress = null)
        {
            MappingPlan = mappingPlan;
            Options = options;
            CreationThreadId = Environment.CurrentManagedThreadId;
            OnCreateSession?.Invoke();
            return Session;
        }

        public Task<UsvfsProcessLaunchResult> RunAsync(
            UsvfsMappingPlan mappingPlan,
            UsvfsProcessLaunchRequest launchRequest,
            UsvfsRuntimeOptions options,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class FakeUsvfsRuntimeSession : IUsvfsRuntimeSession
    {
        public bool IsDisposed { get; private set; }
        public UsvfsProcessLaunchRequest? Request { get; private set; }

        public Process StartProcess(
            UsvfsProcessLaunchRequest launchRequest,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Request = launchRequest;
            return Process.GetCurrentProcess();
        }

        public Task<int> GetExitCodeAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

        public IReadOnlyList<int> GetActiveProcessIds() => [];

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
