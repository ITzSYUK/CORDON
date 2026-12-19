using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

internal static class ProfileDataConfigurator
{
    private const string LegacyManualDataMigrationMarkerFileName = ".stalker-launcher-manual-data-migrated";

    internal static string MissingFsgameMessage =>
        LocalizedText.Format(Strings.Fsgame_NotFoundHelpFormat, Environment.NewLine);

    public static string Configure(
        string gamePath,
        string currentWorkspace,
        string profileWorkspace,
        IProgress<string> progress,
        FileLayerPlan? layerPlan = null,
        bool usesMiseryClasses = false,
        CancellationToken cancellationToken = default)
    {
        var manualSource = layerPlan?.ManualFsgameSource;
        var selectedSource = layerPlan?.FindFsgameSource();
        if (layerPlan is not null && selectedSource is null)
            throw new FileNotFoundException(MissingFsgameMessage);
        var fsgamePath = selectedSource is null
            ? FindFileDirectory(currentWorkspace, "fsgame.ltx") is { } directory
                ? Path.Combine(directory, "fsgame.ltx")
                : null
            : FileSystemSafety.ResolvePathInside(
                currentWorkspace,
                selectedSource.RelativePath,
                Strings.Safety_ProfileFsgame);
        if (fsgamePath is null)
        {
            throw new FileNotFoundException(MissingFsgameMessage);
        }

        var fsgameDir = Path.GetDirectoryName(fsgamePath)!;
        var relativeDir = Path.GetRelativePath(currentWorkspace, fsgameDir);
        var workingDirectoryRelative = layerPlan?.UsesFsgameLaunchArgument == true || relativeDir == "."
            ? string.Empty
            : relativeDir;
        if (workingDirectoryRelative.Length > 0)
        {
            progress.Report(LocalizedText.Format(Strings.Progress_FsgameDetectedFormat, relativeDir));
        }

        var profileDataPath = layerPlan?.GameDataRoot ?? Path.Combine(profileWorkspace, "userdata");
        if (layerPlan is not null)
        {
            MigrateLegacyManualData(
                layerPlan,
                Path.Combine(profileWorkspace, "userdata", "overwrite"),
                progress);
        }
        var sourcePath = selectedSource?.FullPath ?? fsgamePath;
        WriteProfileFsgame(sourcePath, fsgamePath, profileDataPath, usesMiseryClasses);
        if (layerPlan?.UsesFsgameLaunchArgument == true)
        {
            var launchArgumentPath = FileSystemSafety.ResolvePathInside(
                currentWorkspace,
                layerPlan.FsgameLaunchRelativePath,
                Strings.Fsgame_ArgumentFile);
            if (!launchArgumentPath.Equals(fsgamePath, StringComparison.OrdinalIgnoreCase))
            {
                WriteProfileFsgame(sourcePath, launchArgumentPath, profileDataPath, usesMiseryClasses);
            }
        }
        if (manualSource is not null)
        {
            progress.Report(LocalizedText.Format(Strings.Fsgame_ManualUsingFormat, manualSource.FullPath));
        }
        Directory.CreateDirectory(profileDataPath);
        if (layerPlan?.UsesSharedGameData == true)
        {
            if (layerPlan.UsesAnomalyAppDataAlias)
            {
                AnomalyAppDataAlias.Prepare(currentWorkspace, layerPlan);
                AnomalyAppDataAlias.ArchiveLegacyUserFiles(profileWorkspace, profileDataPath);
            }
            progress.Report(LocalizedText.Format(Strings.ProfileData_SharedFormat, profileDataPath));
            return workingDirectoryRelative;
        }
        if (layerPlan is null)
        {
            EnsureProfileUserLtx(gamePath, profileDataPath, progress);
        }
        else
        {
            EnsureProfileUserLtx(layerPlan, profileDataPath, progress);
        }
        if (layerPlan is not null)
        {
            ProfileShaderCacheSeeder.Seed(layerPlan, profileDataPath, progress, cancellationToken);
            if (layerPlan.UsesAnomalyAppDataAlias)
            {
                AnomalyAppDataAlias.Prepare(currentWorkspace, layerPlan);
                AnomalyAppDataAlias.ArchiveLegacyUserFiles(profileWorkspace, profileDataPath);
            }
        }

        progress.Report(Strings.Progress_FsgameRewritten);
        return workingDirectoryRelative;
    }

    internal static void MigrateLegacyManualData(
        FileLayerPlan layerPlan,
        string writeOverlayRoot,
        IProgress<string>? progress)
    {
        if (layerPlan.UsesSharedGameData || layerPlan.ManualFsgameSource is not { } source)
        {
            return;
        }

        var baseRoot = Path.GetFullPath(layerPlan.BaseGame.RootPath);
        var configuredRoot = ProfileAppDataSourceLocator.ResolveConfiguredRootFromFile(source.FullPath, baseRoot);
        if (FileSystemSafety.IsSameDirectory(configuredRoot, baseRoot) ||
            !FileSystemSafety.IsDirectoryInside(configuredRoot, baseRoot))
        {
            return;
        }

        var relativePath = Path.GetRelativePath(baseRoot, configuredRoot);
        var legacyRoot = FileSystemSafety.ResolvePathInside(
            writeOverlayRoot,
            relativePath,
            Strings.Safety_LegacyProfileData);
        if (!Directory.Exists(legacyRoot))
        {
            return;
        }

        var markerPath = Path.Combine(legacyRoot, LegacyManualDataMigrationMarkerFileName);
        if (File.Exists(markerPath))
        {
            return;
        }

        var result = GameDataCopyService.CopyMissingFromProfileOverwrite(legacyRoot, layerPlan.GameDataRoot);
        File.WriteAllText(markerPath, string.Empty);
        progress?.Report(
            LocalizedText.Format(Strings.ProfileData_MigratedFormat, result.Copied, result.Skipped));
    }

    internal static void ValidateFsgameDataPath(string profileDataPath)
    {
        if (profileDataPath.Contains(';'))
        {
            throw new InvalidDataException(
                LocalizedText.Format(Strings.Fsgame_DataPathSemicolonFormat, profileDataPath));
        }

        XRayTextEncoding.EnsurePathSupportedByConfig(profileDataPath);
    }

    internal static void WriteProfileFsgame(
        string sourcePath,
        string destinationPath,
        string profileDataPath,
        bool usesMiseryClasses = false)
    {
        ValidateFsgameDataPath(profileDataPath);
        var appDataDefinition = $"true | false| {profileDataPath}";
        WriteProfileFsgameDefinition(sourcePath, destinationPath, profileDataPath, appDataDefinition, usesMiseryClasses);
        if (!Path.GetFileName(destinationPath).Equals("fsgame.ltx", StringComparison.OrdinalIgnoreCase))
        {
            WriteProfileFsgameDefinition(
                sourcePath,
                Path.Combine(Path.GetDirectoryName(destinationPath)!, "fsgame.ltx"),
                profileDataPath,
                appDataDefinition,
                usesMiseryClasses);
        }
    }

    private static void WriteProfileFsgameDefinition(
        string sourcePath,
        string destinationPath,
        string profileDataPath,
        string appDataDefinition,
        bool usesMiseryClasses)
    {
        ValidateFsgameDataPath(profileDataPath);
        var (lines, appDataLineIndices) = ReadValidatedFsgame(sourcePath);
        var replacement = $"$app_data_root$ = {appDataDefinition}";
        foreach (var index in appDataLineIndices)
        {
            lines[index] = replacement;
        }
        if (usesMiseryClasses)
            lines = MiseryClassSupport.AddMissingAliases(lines);
        var writeEncoding = XRayTextEncoding.ResolveConfigWriteEncoding(lines, profileDataPath);
        var destinationDirectory = Path.GetDirectoryName(destinationPath)!;
        FileSystemSafety.EnsureNoDirectoryLinks(destinationDirectory);
        Directory.CreateDirectory(destinationDirectory);
        if (Path.Exists(destinationPath))
        {
            // The workspace entry can be a link to a read-only source. Recreate the entry
            // instead of ever writing through that link into the game or a mod folder.
            FileSystemSafety.DeleteFileSafely(destinationPath);
        }

        File.WriteAllLines(destinationPath, lines, writeEncoding);
    }

    internal static void ValidateFsgameSource(string sourcePath) => _ = ReadValidatedFsgame(sourcePath);

    private static (string[] Lines, int[] AppDataLineIndices) ReadValidatedFsgame(string sourcePath)
    {
        var lines = XRayTextEncoding.ReadAllLines(sourcePath);
        var indices = new List<int>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (TryGetFsgameAliasName(lines[i], out var aliasName) &&
                aliasName.Equals("$app_data_root$", StringComparison.OrdinalIgnoreCase))
            {
                indices.Add(i);
            }
        }

        if (indices.Count == 0)
        {
            throw new InvalidDataException(LocalizedText.Format(Strings.Fsgame_AppDataMissingFormat, sourcePath));
        }

        return (lines, indices.ToArray());
    }

    private static bool TryGetFsgameAliasName(string line, out string aliasName)
    {
        var commentIndex = line.IndexOf(';');
        var content = commentIndex >= 0 ? line.AsSpan(0, commentIndex) : line.AsSpan();
        var assignment = content.IndexOf('=');
        if (assignment < 0)
        {
            aliasName = string.Empty;
            return false;
        }

        aliasName = content[..assignment].Trim().ToString();
        return aliasName.Length > 0;
    }

    private static readonly EnumerationOptions ShallowSafeDirectoryOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static string? FindFileDirectory(string searchRoot, string fileName)
    {
        if (!Directory.Exists(searchRoot))
        {
            return null;
        }

        var rootFile = Path.Combine(searchRoot, fileName);
        if (File.Exists(rootFile)) return searchRoot;

        var topDirectories = new List<string>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(searchRoot, "*", ShallowSafeDirectoryOptions))
            {
                topDirectories.Add(dir);
                if (File.Exists(Path.Combine(dir, fileName))) return dir;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        foreach (var dir in topDirectories)
        {
            try
            {
                foreach (var subDir in Directory.EnumerateDirectories(dir, "*", ShallowSafeDirectoryOptions))
                {
                    if (File.Exists(Path.Combine(subDir, fileName))) return subDir;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    public static void EnsureProfileUserLtx(string gamePath, string profileDataPath, IProgress<string>? progress)
    {
        EnsureProfileUserLtx(
            [(Strings.Layer_BaseGame, ProfileAppDataSourceLocator.EnumerateRoots(gamePath))],
            profileDataPath,
            progress);
    }

    public static void EnsureProfileUserLtx(
        FileLayerPlan layerPlan,
        string profileDataPath,
        IProgress<string>? progress)
    {
        var sources = layerPlan.SourceLayers
            .Reverse()
            .Select(layer => (
                FileLayerPlan.GetDisplayName(layer),
                ProfileAppDataSourceLocator.EnumerateRoots(layer)));
        EnsureProfileUserLtx(sources, profileDataPath, progress);
    }

    private static void EnsureProfileUserLtx(
        IEnumerable<(string SourceName, IEnumerable<string> Roots)> sources,
        string profileDataPath,
        IProgress<string>? progress)
    {
        var destination = Path.Combine(profileDataPath, "user.ltx");
        var candidates = sources
            .SelectMany(source => source.Roots.Select(root => new UserLtxSource(
                Path.Combine(root, "user.ltx"),
                source.SourceName)))
            .Where(source => File.Exists(source.Path))
            .ToArray();
        if (candidates.Length == 0)
        {
            return;
        }

        var selected = candidates[0];
        if (File.Exists(destination))
        {
            if (FilesAreEqual(selected.Path, destination))
            {
                progress?.Report(Strings.Progress_KeepingExistingUserLtx);
                return;
            }

            var stillMatchesLowerLayer = candidates
                .Skip(1)
                .Any(candidate => FilesAreEqual(candidate.Path, destination));
            if (!stillMatchesLowerLayer)
            {
                progress?.Report(Strings.Progress_KeepingModifiedUserLtx);
                return;
            }
        }

        try
        {
            FileSystemSafety.EnsureNoDirectoryLinks(profileDataPath);
            Directory.CreateDirectory(profileDataPath);
            var temporary = destination + $".launcher-{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(selected.Path, temporary, overwrite: false);
                FileSystemSafety.ClearReadOnlyAttribute(temporary);
                FileSystemSafety.PrepareOverwriteTarget(destination);
                File.Move(temporary, destination, overwrite: true);
                FileSystemSafety.ClearReadOnlyAttribute(destination);
            }
            finally
            {
                FileSystemSafety.DeleteFileSafely(temporary);
            }

            progress?.Report(LocalizedText.Format(Strings.Progress_UserLtxPreparedFormat, selected.SourceName, selected.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            progress?.Report(LocalizedText.Format(Strings.Progress_UserLtxCopyFailedFormat, selected.Path, ex.Message));
        }
    }

    internal static bool FilesAreEqual(string first, string second)
    {
        var firstInfo = new FileInfo(first);
        var secondInfo = new FileInfo(second);
        if (!firstInfo.Exists || !secondInfo.Exists || firstInfo.Length != secondInfo.Length)
        {
            return false;
        }

        const int bufferSize = 64 * 1024;
        using var firstStream = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize);
        using var secondStream = new FileStream(second, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize);
        var firstBuffer = new byte[bufferSize];
        var secondBuffer = new byte[bufferSize];
        while (true)
        {
            var firstRead = firstStream.Read(firstBuffer, 0, firstBuffer.Length);
            var secondRead = secondStream.Read(secondBuffer, 0, secondBuffer.Length);
            if (firstRead != secondRead)
            {
                return false;
            }

            if (firstRead == 0)
            {
                return true;
            }

            if (!firstBuffer.AsSpan(0, firstRead).SequenceEqual(secondBuffer.AsSpan(0, secondRead)))
            {
                return false;
            }
        }
    }

    private sealed record UserLtxSource(string Path, string SourceName);
}
