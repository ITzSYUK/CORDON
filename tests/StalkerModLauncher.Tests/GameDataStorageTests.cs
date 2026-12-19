using System.Runtime.InteropServices;
using System.Text;
using StalkerModLauncher.Models;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class GameDataStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "CordonDataTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task UsvfsSwitchesDataWithoutOverwritingEitherDirectoryAndDeletionKeepsSharedSaves()
    {
        var game = Path.Combine(_root, "game");
        Write(game, "bin/xr_3da.exe", "exe");
        Write(game, "fsgame.ltx", "$app_data_root$ = true | false | $fs_root$ | appdata");
        Write(game, "appdata/user.ltx", "shared settings");
        Write(game, "appdata/savedgames/shared.sav", "shared save");
        var paths = new AppPaths(Path.Combine(_root, "config"), Path.Combine(_root, "workspaces"), false);
        var builder = new WorkspaceBuilder(paths);
        var profile = new ModProfile { GameInstallPath = game };
        var progress = new Progress<string>();
        var first = await ProfileDataTestFixture.PrepareAsync(builder, game, profile);
        Write(profile.WorkspacePath, "userdata/user.ltx", "private settings");
        Write(profile.WorkspacePath, "userdata/savedgames/private.sav", "private save");
        profile.UseBaseGameData = true;
        var second = await ProfileDataTestFixture.PrepareAsync(builder, game, profile);
        Assert.Contains(Path.Combine(game, "appdata"), File.ReadAllText(Path.Combine(second.WorkspaceRoot, "fsgame.ltx")));
        Assert.Equal(Path.Combine(game, "appdata", "savedgames"), WorkspaceBuilder.GetSavedGamesPath(profile));
        Assert.Equal("shared settings", File.ReadAllText(Path.Combine(game, "appdata", "user.ltx")));
        Assert.False(File.Exists(Path.Combine(game, "appdata", "savedgames", "private.sav")));
        profile.UseBaseGameData = false;
        await ProfileDataTestFixture.PrepareAsync(builder, game, profile);
        Assert.Contains(Path.Combine(profile.WorkspacePath, "userdata"), File.ReadAllText(Path.Combine(first.WorkspaceRoot, "fsgame.ltx")));
        Assert.Equal("private settings", File.ReadAllText(Path.Combine(profile.WorkspacePath, "userdata", "user.ltx")));
        profile.UseBaseGameData = true;
        builder.DeleteProfileWorkspace(profile, game);
        Assert.Equal("shared save", File.ReadAllText(Path.Combine(game, "appdata", "savedgames", "shared.sav")));
        Assert.Equal("$app_data_root$ = true | false | $fs_root$ | appdata", File.ReadAllText(Path.Combine(game, "fsgame.ltx")));
    }

    [Fact]
    public async Task ManualFsgameOverridesLayerPriorityAndDifferentFsltxTargetInBothModes()
    {
        var game = Path.Combine(_root, "manual-game");
        var main = Path.Combine(_root, "manual-main");
        var patch = Path.Combine(_root, "manual-patch");
        Write(game, "bin_x64/xrEngine.exe", "exe");
        Write(game, "fsgame.ltx", "$app_data_root$ = true | false | game-data\n$source$ = game");
        Write(main, "bin_x64/fsgame_ogsr.ltx", "$app_data_root$ = true | false | $fs_root$ | main-data\n$source$ = manual");
        Write(patch, "fsgame.ltx", "$app_data_root$ = true | false | patch-data\n$source$ = patch");
        var selected = Path.Combine(main, "bin_x64", "fsgame_ogsr.ltx");
        var workspace = Path.Combine(_root, "workspaces", "manual-profile");
        Directory.CreateDirectory(workspace);
        var paths = new AppPaths(Path.Combine(_root, "config"), Path.Combine(_root, "workspaces"), false);
        var profile = new ModProfile
        {
            GameInstallPath = game,
            WorkspacePath = workspace,
            ExecutableRelativePath = @"bin_x64\xrEngine.exe",
            FsgameSourcePath = selected,
            LaunchArguments = "-fsltx fsgame_coc.ltx"
        };
        profile.Mods.Add(new ModEntry { Name = "Main", SourcePath = main, IsEnabled = true, Order = 1 });
        profile.Mods.Add(new ModEntry { Name = "Patch", SourcePath = patch, IsEnabled = true, Order = 2 });

        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var built = await new WorkspaceBuilder(paths).BuildAsync(game, profile, new Progress<string>(), layers);
        var workspaceFsgame = Path.Combine(built.WorkspaceRoot, "bin_x64", "fsgame_ogsr.ltx");
        var workspaceFallbackFsgame = Path.Combine(built.WorkspaceRoot, "bin_x64", "fsgame.ltx");
        var workspaceLaunchFsgame = Path.Combine(built.WorkspaceRoot, "fsgame_coc.ltx");
        Assert.Contains("$source$ = manual", File.ReadAllText(workspaceFsgame));
        Assert.Equal(File.ReadAllText(workspaceFsgame), File.ReadAllText(workspaceFallbackFsgame));
        Assert.Equal(File.ReadAllText(workspaceFsgame), File.ReadAllText(workspaceLaunchFsgame));
        Assert.Empty(built.WorkingDirectoryRelative);

        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
        Write(manifest.WriteOverlayRoot, "main-data/savedgames/legacy.sav", "legacy save");
        Write(manifest.WriteOverlayRoot, "bin_x64/fsgame.ltx", "legacy renamed config");
        var usvfsFsgame = UsvfsProfileDataPreparer.Prepare(layers, manifest, workspace)!;
        var migratedSave = Path.Combine(workspace, "userdata", "savedgames", "legacy.sav");
        var usvfsSelectedFsgame = Path.Combine(manifest.WriteOverlayRoot, "bin_x64", "fsgame_ogsr.ltx");
        Assert.Equal(Path.Combine(manifest.WriteOverlayRoot, "fsgame_coc.ltx"), usvfsFsgame);
        Assert.Contains("$source$ = manual", File.ReadAllText(usvfsFsgame));
        Assert.Equal(File.ReadAllText(usvfsFsgame), File.ReadAllText(usvfsSelectedFsgame));
        Assert.Equal("legacy save", File.ReadAllText(migratedSave));
        Assert.Equal(
            File.ReadAllText(usvfsSelectedFsgame),
            File.ReadAllText(Path.Combine(manifest.WriteOverlayRoot, "bin_x64", "fsgame.ltx")));
        Assert.Contains("main-data", File.ReadAllText(selected));
        Assert.Contains("patch-data", File.ReadAllText(Path.Combine(patch, "fsgame.ltx")));

        File.Delete(migratedSave);
        UsvfsProfileDataPreparer.Prepare(layers, manifest, workspace);
        Assert.False(File.Exists(migratedSave));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FsltxSelectsNamedFsgameForUsvfs(bool useBaseGameData)
    {
        var game = Path.Combine(_root, "fsltx-game");
        var patch = Path.Combine(_root, "fsltx-patch");
        var workspace = Path.Combine(_root, "workspaces", "fsltx-profile");
        Directory.CreateDirectory(workspace);
        Write(game, "bin/xrEngine.exe", "exe");
        Write(game, "fsgame_coc.ltx", "$app_data_root$ = true | false | $fs_root$ | base-data\n$source$ = game");
        Write(
            patch,
            "fsgame_coc.ltx",
            "$app_data_root$ = true | false | $fs_root$ | patch-data\n$source$ = patch");
        var patchFsgame = Path.Combine(patch, "fsgame_coc.ltx");
        var profile = new ModProfile
        {
            GameInstallPath = game,
            WorkspacePath = workspace,
            ExecutableRelativePath = @"bin\xrEngine.exe",
            LaunchArguments = "-nointro -fsltx fsgame_coc.ltx",
            UseBaseGameData = useBaseGameData
        };
        profile.Mods.Add(new ModEntry { Name = "Patch", SourcePath = patch, IsEnabled = true, Order = 1 });

        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        Assert.Equal(patchFsgame, layers.FindFsgameSource()?.FullPath);
        var paths = new AppPaths(Path.Combine(_root, "config"), Path.Combine(_root, "workspaces"), false);
        var built = await ProfileDataTestFixture.PrepareAsync(new WorkspaceBuilder(paths), game, profile);
        var workspaceFsgame = Path.Combine(built.WorkspaceRoot, "fsgame_coc.ltx");
        Assert.Contains("$source$ = patch", File.ReadAllText(workspaceFsgame));
        Assert.Contains(layers.GameDataRoot, File.ReadAllText(workspaceFsgame));
        Assert.Equal(File.ReadAllText(workspaceFsgame), File.ReadAllText(Path.Combine(built.WorkspaceRoot, "fsgame.ltx")));
        Assert.Empty(built.WorkingDirectoryRelative);

        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
        var usvfsFsgame = UsvfsProfileDataPreparer.Prepare(layers, manifest, workspace)!;
        Assert.Equal(Path.Combine(manifest.WriteOverlayRoot, "fsgame_coc.ltx"), usvfsFsgame);
        Assert.Equal(File.ReadAllText(usvfsFsgame), File.ReadAllText(Path.Combine(manifest.WriteOverlayRoot, "fsgame.ltx")));
        Assert.Contains("patch-data", File.ReadAllText(patchFsgame));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UsvfsOverridesRootOverwriteForSharedData(bool anomalyBootstrap)
    {
        var game = Path.Combine(_root, "game");
        var mod = Path.Combine(_root, "mod");
        var workspace = Path.Combine(_root, "workspace");
        Write(game, "fsgame.ltx", "$app_data_root$ = true | false | _appdata_");
        Write(game, "_appdata_/user.ltx", "existing");
        Write(mod, "_appdata_/user.ltx", "must not replace existing");
        var profile = new ModProfile { GameInstallPath = game, WorkspacePath = workspace, UseBaseGameData = true };
        profile.Mods.Add(new ModEntry { SourcePath = mod, IsEnabled = true, Order = 1 });
        var layers = FileLayerPlan.CreateForProfile(game, profile, workspace);
        var manifest = OverlayManifestBuilder.BuildVirtualFileSystem(profile, layers, workspace);
        var config = UsvfsProfileDataPreparer.Prepare(layers, manifest, workspace)!;
        var mapping = anomalyBootstrap
            ? UsvfsMappingPlanBuilder.BuildAnomalyLauncherBootstrap(layers, manifest, Path.Combine(workspace, "bootstrap"))
            : UsvfsMappingPlanBuilder.Build(layers, manifest);
        Assert.DoesNotContain(mapping.Operations, operation => operation.SourceName == "shared game data");
        Assert.Contains(Path.Combine(game, "_appdata_"), File.ReadAllText(config));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(game, "_appdata_", "user.ltx")));
        Assert.Equal(Path.Combine(workspace, "userdata", "overwrite"), manifest.WriteOverlayRoot);
        Assert.Equal(Path.Combine(game, "_appdata_", "screenshots"), Assert.Single(ProfileDataPathResolver.GetScreenshotDirectories(profile)));
    }

    [Fact]
    public void ResolvesAliasesAndRejectsUnknownOrCyclicPaths()
    {
        var game = Path.Combine(_root, "game");
        Write(game, "fsgame.ltx", "$data$ = true | false | $fs_root$ | common\n$app_data_root$ = true | false | $data$ | saves ; comment");
        Assert.Equal(Path.Combine(game, "common", "saves"), ProfileAppDataSourceLocator.ResolveConfiguredRoot(game));
        Write(game, "fsgame.ltx", "$app_data_root$ = true | false | $unknown$ | saves");
        Assert.Throws<InvalidDataException>(() => ProfileAppDataSourceLocator.ResolveConfiguredRoot(game));
        Write(game, "fsgame.ltx", "$app_data_root$ = true | false | $app_data_root$ | saves");
        Assert.Throws<InvalidDataException>(() => ProfileAppDataSourceLocator.ResolveConfiguredRoot(game));
    }

    [Fact]
    public void StandaloneDataDiscoveryResolvesConfiguredAliases()
    {
        var build = Path.Combine(_root, "standalone");
        Write(build, "fsgame.ltx", "$data$ = true | false | $fs_root$ | common\n$app_data_root$ = true | false | $data$ | saves");
        var profile = new ModProfile { IsStandalone = true };
        profile.Mods.Add(new ModEntry { SourcePath = build, IsEnabled = true });

        Assert.Contains(
            Path.Combine(build, "common", "saves", "screenshots"),
            ProfileDataPathResolver.GetScreenshotDirectories(profile));
    }

    [Fact]
    public void SharedDataRejectsOverlapWithModSource()
    {
        var game = Path.Combine(_root, "game-with-external-data");
        var mod = Path.Combine(_root, "mod-with-appdata");
        var sharedData = Path.Combine(mod, "appdata");
        Write(game, "fsgame.ltx", $"$app_data_root$ = true | false | {sharedData}");
        Directory.CreateDirectory(mod);
        var profile = new ModProfile { GameInstallPath = game, UseBaseGameData = true };
        profile.Mods.Add(new ModEntry { SourcePath = mod, IsEnabled = true });

        Assert.Throws<InvalidDataException>(() => ProfileDataPathResolver.GetGameDataRoot(profile));
    }

    [Fact]
    public void RootEnumerationFallsBackWhenConfiguredAliasIsInvalid()
    {
        var game = Path.Combine(_root, "game");
        Write(game, "fsgame.ltx", "$app_data_root$ = true | false | $unknown$");
        Write(game, "appdata/user.ltx", "settings");

        Assert.Equal(Path.Combine(game, "appdata"), Assert.Single(ProfileAppDataSourceLocator.EnumerateRoots(game)));
    }

    [Fact]
    public void IdentifiesOnlyVolumeRootsAsFileSystemRoots()
    {
        Assert.True(FileSystemSafety.IsFileSystemRoot(Path.GetPathRoot(_root)!));
        Assert.False(FileSystemSafety.IsFileSystemRoot(_root));
    }

    [Fact]
    public void ExplicitCopySkipsConflictsAndServiceStores()
    {
        var source = Path.Combine(_root, "source");
        var destination = Path.Combine(_root, "destination");
        Write(source, "user.ltx", "source settings");
        Write(destination, "user.ltx", "keep settings");
        Write(source, "savedgames/new.sav", "new save");
        Write(source, "overwrite/fsgame.ltx", "service config");
        Write(source, "writable-game-files/options.ltx", "service settings");
        var result = GameDataCopyService.CopyMissing(source, destination);
        Assert.Equal(1, result.Copied);
        Assert.Equal(3, result.Skipped);
        Assert.Equal("keep settings", File.ReadAllText(Path.Combine(destination, "user.ltx")));
        Assert.Equal("new save", File.ReadAllText(Path.Combine(destination, "savedgames", "new.sav")));
        Assert.False(Directory.Exists(Path.Combine(destination, "overwrite")));
        Assert.False(Directory.Exists(Path.Combine(destination, "writable-game-files")));
    }

    [Fact]
    public void ProfileOverwriteMigrationCopiesIntoParentWithoutRemovingSource()
    {
        var profileData = Path.Combine(_root, "userdata");
        var source = Path.Combine(profileData, "overwrite", "_appdata_");
        Write(source, "savedgames/legacy.sav", "legacy save");

        var result = GameDataCopyService.CopyMissingFromProfileOverwrite(source, profileData);

        Assert.Equal(1, result.Copied);
        Assert.Equal("legacy save", File.ReadAllText(Path.Combine(profileData, "savedgames", "legacy.sav")));
        Assert.True(File.Exists(Path.Combine(source, "savedgames", "legacy.sav")));
    }

    [Fact]
    public async Task InvalidSharedConfigIsReportedInsteadOfThrowingFromPreflight()
    {
        var game = Path.Combine(_root, "game");
        Write(game, "bin/xr_3da.exe", "exe");
        Write(game, "fsgame.ltx", "$app_data_root$ = true | false | $unknown$");
        var paths = new AppPaths(Path.Combine(_root, "config"), Path.Combine(_root, "workspaces"), false);
        var manager = new ProfileManager(paths, new WorkspaceBuilder(paths));
        var profile = new ModProfile { GameInstallPath = game, UseBaseGameData = true };
        var report = await new LaunchPreflightService(manager).AnalyzeAsync(profile);
        Assert.False(report.CanLaunch);
        Assert.Contains(report.Checks, check => check.Title == "Данные игры" && check.Status == ProfileHealthStatus.Error);
        var health = await new ProfileHealthService(manager).AnalyzeAsync(profile);
        Assert.Contains(health.Checks, check => check.Title == "Данные игры" && check.Status == ProfileHealthStatus.Error);
    }

    [Fact]
    public void FsgameDuplicateAppDataRootRewritesAllDefinitionsAndIgnoresBackupAndComments()
    {
        var game = Path.Combine(_root, "dup-game");
        var onlyBackupAndComment = Path.Combine(game, "invalid_fsgame.ltx");
        Write(
            game,
            "invalid_fsgame.ltx",
            "; $app_data_root$ = true | false | commented_out\n$app_data_root_backup$ = true | false | keep_backup\n");
        Assert.Throws<InvalidDataException>(() => ProfileDataConfigurator.ValidateFsgameSource(onlyBackupAndComment));

        var source = Path.Combine(game, "fsgame.ltx");
        Write(
            game,
            "fsgame.ltx",
            "; $app_data_root$ = true | false | commented_out\n" +
            "$app_data_root_backup$ = true | false | keep_backup\n" +
            "$app_data_root$ = true | false | first_old ; inline comment\n" +
            "$game_data$ = false | true | $fs_root$ | gamedata\\\n" +
            "$app_data_root$ = true | false | second_old\n");

        var destination = Path.Combine(_root, "workspace", "current", "fsgame.ltx");
        var profileData = Path.Combine(_root, "workspace", "userdata");
        ProfileDataConfigurator.WriteProfileFsgame(source, destination, profileData);

        var written = File.ReadAllText(destination, XRayTextEncoding.Config);
        Assert.DoesNotContain("first_old", written);
        Assert.DoesNotContain("second_old", written);
        Assert.Contains("$app_data_root_backup$ = true | false | keep_backup", written);
        Assert.Contains("; $app_data_root$ = true | false | commented_out", written);
        Assert.Equal(profileData, ProfileAppDataSourceLocator.ResolveConfiguredRootFromFile(destination, game));
    }

    [Fact]
    public void WriteProfileFsgameAndDataPathResolverRejectSemicolonInDataPath()
    {
        var game = Path.Combine(_root, "semi-game");
        var source = Path.Combine(game, "fsgame.ltx");
        Write(game, "fsgame.ltx", "$app_data_root$ = true | false | appdata");
        var destination = Path.Combine(_root, "semi-out", "fsgame.ltx");
        var badDataPath = Path.Combine(_root, "bad;data", "userdata");

        Assert.Throws<InvalidDataException>(() =>
            ProfileDataConfigurator.WriteProfileFsgame(source, destination, badDataPath));

        var profile = new ModProfile
        {
            GameInstallPath = game,
            WorkspacePath = Path.Combine(_root, "bad;profile"),
            UseBaseGameData = false
        };
        Assert.Throws<InvalidDataException>(() => ProfileDataPathResolver.GetGameDataRoot(profile));
    }

    [Fact]
    public void ResolveAliasTrimsLeadingSeparatorsOnRelativeSegmentsAndPreservesRootedPaths()
    {
        var game = Path.Combine(_root, "alias-game");
        Write(game, "fsgame.ltx", "$app_data_root$ = true | false | \\savedgames\\");
        Assert.Equal(
            Path.Combine(game, "savedgames") + Path.DirectorySeparatorChar,
            ProfileAppDataSourceLocator.ResolveConfiguredRoot(game));

        Write(game, "fsgame.ltx", "$app_data_root$ = true | false | $fs_root$ | /appdata/");
        Assert.Equal(
            Path.Combine(game, "appdata") + Path.DirectorySeparatorChar,
            ProfileAppDataSourceLocator.ResolveConfiguredRoot(game));

        var externalRoot = @"D:\ExternalStalker\userdata\";
        Write(game, "fsgame.ltx", $"$app_data_root$ = true | false | {externalRoot}");
        Assert.Equal(externalRoot, ProfileAppDataSourceLocator.ResolveConfiguredRoot(game));
    }

    [Fact]
    public void XRayTextEncodingHandlesSystemAnsiFallbackUtf8BomAndRejectsUnencodablePaths()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp1251 = XRayTextEncoding.Config;
        var cp1252 = Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

        var germanEncoding = XRayTextEncoding.ResolveConfigWriteEncoding(
            ["$app_data_root$ = true | false| C:\\Users\\Müller\\userdata"],
            @"C:\Users\Müller\userdata",
            cp1252);
        Assert.Equal(1252, germanEncoding.CodePage);

        var cyrillicEncoding = XRayTextEncoding.ResolveConfigWriteEncoding(
            ["$app_data_root$ = true | false| D:\\Игры\\userdata"],
            @"D:\Игры\userdata",
            cp1252);
        Assert.Equal(1251, cyrillicEncoding.CodePage);

        Assert.Throws<InvalidDataException>(() => XRayTextEncoding.EnsurePathSupportedByConfig(
            @"C:\Users\日本語\userdata",
            cp1252));
        Assert.Throws<InvalidDataException>(() => XRayTextEncoding.EnsurePathSupportedByConfig(
            @"C:\Users\日本語\userdata",
            cp1251));

        var utf8BomSource = Path.Combine(_root, "utf8bom", "fsgame.ltx");
        Directory.CreateDirectory(Path.GetDirectoryName(utf8BomSource)!);
        File.WriteAllText(
            utf8BomSource,
            "$app_data_root$ = true | false | appdata\n; Кириллический комментарий\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var destination = Path.Combine(_root, "utf8bom-out", "fsgame.ltx");
        var dataPath = Path.Combine(_root, "utf8bom-data");
        ProfileDataConfigurator.WriteProfileFsgame(utf8BomSource, destination, dataPath);

        var lines = File.ReadAllLines(destination, XRayTextEncoding.Config);
        Assert.Contains($"; Кириллический комментарий", lines);
        Assert.Equal(dataPath, ProfileAppDataSourceLocator.ResolveConfiguredRootFromFile(destination, _root));
    }

    [Fact]
    public void WriteProfileFsgameAndWritableStoreHandleReadOnlyWithoutClearingHardLinkedSource()
    {
        var game = Path.Combine(_root, "ro-game");
        var sourceFsgame = Path.Combine(game, "fsgame.ltx");
        Write(game, "fsgame.ltx", "$app_data_root$ = true | false | appdata");
        File.SetAttributes(sourceFsgame, File.GetAttributes(sourceFsgame) | FileAttributes.ReadOnly);

        var current = Path.Combine(_root, "ro-profile", "current");
        var profileData = Path.Combine(_root, "ro-profile", "userdata");
        Directory.CreateDirectory(current);
        var linkedFsgame = Path.Combine(current, "fsgame.ltx");
        Assert.True(CreateHardLink(linkedFsgame, sourceFsgame, IntPtr.Zero));

        ProfileDataConfigurator.WriteProfileFsgame(sourceFsgame, linkedFsgame, profileData);
        Assert.True((File.GetAttributes(sourceFsgame) & FileAttributes.ReadOnly) != 0);
        Assert.Contains("appdata", File.ReadAllText(sourceFsgame));
        Assert.Contains(profileData, File.ReadAllText(linkedFsgame));

        var sourceModWritable = Path.Combine(game, "AnomalyLauncher.cfg");
        Write(game, "AnomalyLauncher.cfg", "source original");
        File.SetAttributes(sourceModWritable, File.GetAttributes(sourceModWritable) | FileAttributes.ReadOnly);
        var linkedWorkspaceWritable = Path.Combine(current, "AnomalyLauncher.cfg");
        Assert.True(CreateHardLink(linkedWorkspaceWritable, sourceModWritable, IntPtr.Zero));

        var storedWritable = ProfileWritableGameFileStore.GetStoredFilePath(
            Path.Combine(_root, "ro-profile"),
            "AnomalyLauncher.cfg");
        Write(Path.Combine(_root, "ro-profile", "userdata", "writable-game-files"), "AnomalyLauncher.cfg", "profile saved");
        File.SetAttributes(storedWritable, File.GetAttributes(storedWritable) | FileAttributes.ReadOnly);

        var snapshot = new OverlayWritableFileSnapshot("AnomalyLauncher.cfg", storedWritable, "test");
        ProfileWritableGameFileStore.RestoreToWorkspace(
            current,
            [snapshot],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            progress: null);

        Assert.True((File.GetAttributes(sourceModWritable) & FileAttributes.ReadOnly) != 0);
        Assert.Equal("source original", File.ReadAllText(sourceModWritable));
        Assert.Equal("profile saved", File.ReadAllText(linkedWorkspaceWritable));

        var roMod = Path.Combine(_root, "ro-mod");
        var roUserLtx = Path.Combine(profileData, "user.ltx");
        Write(game, "appdata/user.ltx", "base settings");
        Write(roMod, "appdata/user.ltx", "updated user settings");
        Write(profileData, "user.ltx", "base settings");
        File.SetAttributes(roUserLtx, File.GetAttributes(roUserLtx) | FileAttributes.ReadOnly);
        var roProfile = new ModProfile { GameInstallPath = game, WorkspacePath = Path.Combine(_root, "ro-profile") };
        roProfile.Mods.Add(new ModEntry { Name = "Mod", SourcePath = roMod, IsEnabled = true, Order = 1 });
        var roPlan = FileLayerPlan.CreateForProfile(game, roProfile, roProfile.WorkspacePath);
        ProfileDataConfigurator.EnsureProfileUserLtx(roPlan, profileData, progress: null);
        Assert.Equal("updated user settings", File.ReadAllText(roUserLtx));

        var overwriteFile = Path.Combine(profileData, "overwrite", "AnomalyLauncher.cfg");
        Write(Path.Combine(profileData, "overwrite"), "AnomalyLauncher.cfg", "new overwrite");
        File.SetAttributes(overwriteFile, File.GetAttributes(overwriteFile) | FileAttributes.ReadOnly);
        var manifest = OverlayManifestBuilder.BuildLinkedWorkspace(roProfile, roPlan, roProfile.WorkspacePath);
        ProfileWritableGameFileStore.Prepare(roPlan, manifest, roProfile.WorkspacePath, linkedWorkspace: true);
        Assert.False(File.Exists(overwriteFile));
        Assert.Equal("new overwrite", File.ReadAllText(storedWritable));
    }

    [Fact]
    public void BuiltInWritableAndShaderCacheRejectDirectoryLinksAndFindFileDirectorySkipsReparse()
    {
        var externalTarget = Path.Combine(_root, "external-target");
        Directory.CreateDirectory(externalTarget);
        Write(externalTarget, "fsgame.ltx", "$app_data_root$ = true | false | external");
        Write(externalTarget, "localization.ltx", "external");
        Write(externalTarget, "test.ps", "external-shader");

        var searchGame = Path.Combine(_root, "link-search-game");
        Directory.CreateDirectory(searchGame);
        var linkedDir = Path.Combine(searchGame, "linked_sub");
        CreateJunction(linkedDir, externalTarget);
        try
        {
            Assert.Null(ProfileDataConfigurator.FindFileDirectory(searchGame, "fsgame.ltx"));
        }
        finally
        {
            Directory.Delete(linkedDir, recursive: false);
        }

        var profileRoot = Path.Combine(_root, "linked-writable-profile");
        var current = Path.Combine(profileRoot, "current");
        Directory.CreateDirectory(Path.Combine(current, "gamedata"));
        var currentConfigsJunction = Path.Combine(current, "gamedata", "configs");
        CreateJunction(currentConfigsJunction, externalTarget);
        try
        {
            Assert.Throws<InvalidOperationException>(() =>
                ProfileWritableGameFileStore.CaptureFromWorkspace(current, profileRoot));
        }
        finally
        {
            Directory.Delete(currentConfigsJunction, recursive: false);
        }

        Directory.CreateDirectory(Path.Combine(profileRoot, "userdata", "overwrite", "gamedata"));
        var overwriteConfigsJunction = Path.Combine(profileRoot, "userdata", "overwrite", "gamedata", "configs");
        CreateJunction(overwriteConfigsJunction, externalTarget);
        var shaderGame = Path.Combine(_root, "shader-game");
        Write(shaderGame, "fsgame.ltx", "$app_data_root$ = true | false | appdata");
        Write(shaderGame, "appdata/shaders_cache/r4/test.ps", "cache");
        var shaderProfile = new ModProfile { GameInstallPath = shaderGame, WorkspacePath = profileRoot };
        var shaderPlan = FileLayerPlan.CreateForProfile(shaderGame, shaderProfile, profileRoot);
        var shaderManifest = OverlayManifestBuilder.BuildVirtualFileSystem(shaderProfile, shaderPlan, profileRoot);
        try
        {
            Assert.Throws<InvalidOperationException>(() =>
                ProfileWritableGameFileStore.Prepare(shaderPlan, shaderManifest, profileRoot));
        }
        finally
        {
            Directory.Delete(overwriteConfigsJunction, recursive: false);
        }

        var shaderDataRoot = Path.Combine(profileRoot, "userdata-shader-link");
        Directory.CreateDirectory(shaderDataRoot);
        var shaderCacheJunction = Path.Combine(shaderDataRoot, "shaders_cache");
        CreateJunction(shaderCacheJunction, externalTarget);
        try
        {
            Assert.Throws<InvalidOperationException>(() =>
                ProfileShaderCacheSeeder.Seed(shaderPlan, shaderDataRoot));
        }
        finally
        {
            Directory.Delete(shaderCacheJunction, recursive: false);
        }
    }

    private static void CreateJunction(string junctionPath, string targetPath)
    {
        var start = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private static void Write(string root, string relative, string contents)
    {
        var file = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, contents);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(_root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        }))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }

        Directory.Delete(_root, true);
    }
}
