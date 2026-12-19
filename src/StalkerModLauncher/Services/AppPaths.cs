using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public sealed class AppPaths
{
    public static AppPaths Current { get; } = new();
    private readonly bool _preferGameDriveWorkspace;

    public AppPaths(string? executableDirectory = null)
        : this(executableDirectory, useLocalSettings: true)
    {
    }

    internal AppPaths(string? executableDirectory, bool useLocalSettings, string? roamingConfigDirectory = null,
        string? legacyConfigDirectory = null)
        : this(
            roamingConfigDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CordonModLauncher"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StalkerModLauncher", "Workspaces"))
    {
        ExecutableDirectory = Path.GetFullPath(executableDirectory ?? AppContext.BaseDirectory);
        LegacyConfigDirectory = legacyConfigDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StalkerModLauncher");
        IsPortable = useLocalSettings;
        if (IsPortable)
        {
            ConfigDirectory = Path.Combine(ExecutableDirectory, "Data", "CordonModLauncher");
            WorkspaceRoot = Path.Combine(ConfigDirectory, "Workspaces");
            _preferGameDriveWorkspace = false;
            SettingsFile = Path.Combine(ConfigDirectory, "settings.json");
            SettingsBackupFile = Path.Combine(ConfigDirectory, "settings.backup.json");
        }
    }

    public AppPaths(string configDirectory, string workspaceRoot, bool preferGameDriveWorkspace = true)
    {
        ConfigDirectory = configDirectory;
        SettingsFile = Path.Combine(ConfigDirectory, "settings.json");
        SettingsBackupFile = Path.Combine(ConfigDirectory, "settings.backup.json");
        RoamingSettingsFile = SettingsFile;
        WorkspaceRoot = workspaceRoot;
        _preferGameDriveWorkspace = preferGameDriveWorkspace;
    }

    internal AppPaths(string configDirectory, string workspaceRoot, string executableDirectory)
        : this(configDirectory, workspaceRoot, preferGameDriveWorkspace: false)
    {
        ExecutableDirectory = executableDirectory;
        IsPortable = true;
    }

    public string ConfigDirectory { get; }
    public string SettingsFile { get; }
    public string SettingsBackupFile { get; }
    public string ProfilesDirectory => Path.Combine(ConfigDirectory, "profiles");
    internal string SettingsPendingFile => Path.Combine(ConfigDirectory, "settings.pending.json");
    internal string GetProfileFile(string profileId) => Path.Combine(
        ProfilesDirectory,
        ProfileManager.CreateWorkspaceDirectoryName(new Models.ModProfile { Id = profileId }) + ".json");
    internal string RoamingSettingsFile { get; }
    internal string? LegacyConfigDirectory { get; }
    internal string? SettingsImportFile => IsPortable && HasSettingsFiles(Path.GetDirectoryName(RoamingSettingsFile)!)
        ? RoamingSettingsFile
        : LegacyConfigDirectory is { } legacy ? Path.Combine(legacy, "settings.json") : null;
    internal static bool HasSettingsFiles(string directory) =>
        File.Exists(Path.Combine(directory, "settings.json")) || File.Exists(Path.Combine(directory, "settings.backup.json")) ||
        File.Exists(Path.Combine(directory, "settings.pending.json")) ||
        Directory.Exists(Path.Combine(directory, "profiles")) &&
        Directory.EnumerateFiles(Path.Combine(directory, "profiles"), "profile-*.json").Any();
    public string WorkspaceRoot { get; }
    public string ExecutableDirectory { get; } = AppContext.BaseDirectory;
    public bool IsPortable { get; }
    private string MigrationDecisionFile => Path.Combine(ConfigDirectory, "storage-migration-choice.txt");
    internal bool? MigrationDecision => ReadMigrationDecision();

    private bool? ReadMigrationDecision()
    {
        try
        {
            if (!File.Exists(MigrationDecisionFile))
            {
                return null;
            }

            using var stream = new FileStream(
                MigrationDecisionFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Trim().ToLowerInvariant() switch
            {
                "accepted" => true,
                "declined" => false,
                _ => null
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal void ClearMigrationDecision()
    {
        try
        {
            if (File.Exists(MigrationDecisionFile))
            {
                File.Delete(MigrationDecisionFile);
            }
        }
        catch (FileNotFoundException)
        {
        }
    }

    internal void SetMigrationDecision(bool accepted)
    {
        Directory.CreateDirectory(ConfigDirectory);
        var tempPath = MigrationDecisionFile + ".tmp";
        try
        {
            File.WriteAllText(tempPath, accepted ? "accepted" : "declined");
            File.Move(tempPath, MigrationDecisionFile, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Preserve the primary I/O exception when temp cleanup fails.
            }
        }
    }
    internal static bool IsStandaloneExecutable(string? path) =>
        string.Equals(Path.GetFileName(path), "CORDON-Standalone.exe", StringComparison.OrdinalIgnoreCase);
    public string CacheDirectory => IsPortable
        ? Path.Combine(ConfigDirectory, "Cache")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StalkerModLauncher");
    public string TempDirectory => IsPortable
        ? Path.Combine(ConfigDirectory, "Temp")
        : Path.Combine(Path.GetTempPath(), "StalkerModLauncher");

    public void EnsureStorageWritable()
    {
        if (!IsPortable) return;
        foreach (var directory in new[] { ConfigDirectory, CacheDirectory, TempDirectory })
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
    }

    internal string ToStoredPath(string path)
    {
        if (!IsPortable || string.IsNullOrWhiteSpace(path)) return path;
        return FileSystemSafety.IsDirectoryInside(path, ExecutableDirectory)
            ? Path.GetRelativePath(ExecutableDirectory, path)
            : Path.GetFullPath(path);
    }

    internal void ValidateSourceDirectory(string source)
    {
        if (!IsPortable) return;
        var managedMods = Path.Combine(ConfigDirectory, "Mods");
        if (FileSystemSafety.IsDirectoryInside(source, managedMods)) return;
        if (new[] { ConfigDirectory, WorkspaceRoot, CacheDirectory, TempDirectory }.Any(root =>
                FileSystemSafety.IsDirectoryInside(source, root) ||
                FileSystemSafety.IsDirectoryInside(root, source)))
        {
            throw new InvalidOperationException(Strings.Portable_SourceOverlap);
        }
    }

    internal string FromStoredPath(string path)
    {
        if (!IsPortable || string.IsNullOrWhiteSpace(path)) return path;
        if (Path.IsPathFullyQualified(path)) return path;
        if (Path.IsPathRooted(path)) throw new InvalidDataException(Strings.Portable_PathEscapes);
        var fullPath = Path.GetFullPath(path, ExecutableDirectory);
        if (!FileSystemSafety.IsDirectoryInside(fullPath, ExecutableDirectory))
            throw new InvalidDataException(Strings.Portable_PathEscapes);
        return fullPath;
    }

    public string GetPreferredWorkspaceRoot(string? gameInstallPath)
    {
        if (!_preferGameDriveWorkspace)
        {
            return WorkspaceRoot;
        }

        if (!string.IsNullOrWhiteSpace(gameInstallPath))
        {
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(gameInstallPath));
                if (!string.IsNullOrWhiteSpace(root))
                {
                    return Path.Combine(root, "StalkerModLauncher", "Workspaces");
                }
            }
            catch
            {
                return WorkspaceRoot;
            }
        }

        return WorkspaceRoot;
    }

    public IReadOnlyList<string> GetManagedWorkspaceRoots(string? gameInstallPath)
    {
        return new[] { WorkspaceRoot, GetPreferredWorkspaceRoot(gameInstallPath) }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public string GetDefaultModInstallPath(string? gameInstallPath)
    {
        var workspaceRoot = GetPreferredWorkspaceRoot(gameInstallPath);
        var launcherRoot = Directory.GetParent(workspaceRoot)?.FullName ?? workspaceRoot;
        return Path.Combine(launcherRoot, "Mods");
    }

    public string GetLegacyProfileModInstallPath(string profileId, string? gameInstallPath)
    {
        var workspaceRoot = GetPreferredWorkspaceRoot(gameInstallPath);
        var launcherRoot = Directory.GetParent(workspaceRoot)?.FullName ?? workspaceRoot;
        var safeProfileId = FileSystemSafety.SanitizeName(profileId);
        return Path.Combine(launcherRoot, "Mods", $"profile-{safeProfileId}");
    }
}
