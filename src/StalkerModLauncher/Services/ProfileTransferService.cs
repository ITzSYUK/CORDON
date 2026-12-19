using System.Text.Json;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public static class ProfileTransferService
{
    private const long MaxProfileTransferBytes = 4L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static void Export(string filePath, ModProfile profile, AppPaths? paths = null)
    {
        paths ??= AppPaths.Current;
        var exported = ToExportedProfile(profile);
        var managedMods = Path.Combine(paths.ConfigDirectory, "Mods");
        string ToPortableModPath(string? path) => !string.IsNullOrWhiteSpace(path) &&
            FileSystemSafety.IsDirectoryInside(path, managedMods) ? paths.ToStoredPath(path) : path ?? string.Empty;
        exported.ExecutableSourcePath = ToPortableModPath(exported.ExecutableSourcePath);
        exported.FsgameSourcePath = ToPortableModPath(exported.FsgameSourcePath);
        foreach (var mod in exported.Mods)
        {
            mod.SourcePath = ToPortableModPath(mod.SourcePath);
        }

        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            FileSystemSafety.EnsureNoDirectoryLinks(directory);
            Directory.CreateDirectory(directory);
        }

        var tempPath = Path.Combine(directory ?? Path.GetTempPath(), $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(exported, JsonOptions));
            FileSystemSafety.PrepareOverwriteTarget(fullPath);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            FileSystemSafety.DeleteFileSafely(tempPath);
        }
    }

    public static ModProfile Import(string filePath, AppPaths? paths = null)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException(fileInfo.FullName, fileInfo.FullName);
        }

        if (fileInfo.Length > MaxProfileTransferBytes)
        {
            throw new InvalidDataException(Strings.Profile_ImportInvalid);
        }

        var json = File.ReadAllText(filePath);
        ExportedProfile? exported;
        try
        {
            exported = JsonSerializer.Deserialize<ExportedProfile>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Strings.Profile_ImportInvalid, ex);
        }

        if (exported is null || exported.Name is null || exported.Mods is null ||
            !Enum.IsDefined(exported.LaunchBackendKind) ||
            exported.CollapsedModGroups?.Any(name => name is null) == true ||
            exported.Mods.Any(mod => mod is null || mod.Name is null || mod.SourcePath is null ||
                                     mod.ExcludedFiles?.Any(path => path is null) == true))
        {
            throw new InvalidDataException(Strings.Profile_ImportInvalid);
        }

        var validation = ProfileSettingsValidator.Validate(exported.Name, exported.ExecutableRelativePath, _ => false);
        if (!validation.IsValid)
        {
            throw new InvalidDataException(string.Join(Environment.NewLine, validation.Messages));
        }

        ValidateImportedRelativePaths(exported);

        paths ??= AppPaths.Current;
        exported.ExecutableSourcePath = paths.FromStoredPath(exported.ExecutableSourcePath ?? string.Empty);
        exported.FsgameSourcePath = paths.FromStoredPath(exported.FsgameSourcePath ?? string.Empty);
        foreach (var mod in exported.Mods)
        {
            mod.SourcePath = paths.FromStoredPath(mod.SourcePath);
        }
        return ToModProfile(exported);
    }

    private static void ValidateImportedRelativePaths(ExportedProfile exported)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(exported.UsvfsExecutableOverrideRelativePath))
            {
                FileSystemSafety.EnsureRelativePath(
                    exported.UsvfsExecutableOverrideRelativePath,
                    Strings.Safety_UsvfsExecutable);
            }

            if (!string.IsNullOrWhiteSpace(exported.WorkingDirectoryRelative))
            {
                if (exported.WorkingDirectoryRelative.Trim() == ".")
                {
                    exported.WorkingDirectoryRelative = string.Empty;
                }
                else
                {
                    FileSystemSafety.EnsureRelativePath(
                        exported.WorkingDirectoryRelative,
                        Strings.Safety_UsvfsWorkingDirectory);
                }
            }

            foreach (var mod in exported.Mods)
            {
                foreach (var excluded in mod.ExcludedFiles ?? [])
                {
                    FileSystemSafety.EnsureRelativePath(excluded, Strings.Safety_ExcludedModFile);
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    internal static ExportedProfile ToExportedProfile(ModProfile profile)
    {
        return new ExportedProfile
        {
            Name = profile.Name,
            Description = profile.Description,
            Badge = profile.Badge,
            IsEnabled = profile.IsEnabled,
            IsDiscordStatusEnabled = profile.IsDiscordStatusEnabled,
            IsStandalone = profile.IsStandalone,
            UseBaseGameData = profile.UseBaseGameData,
            LaunchBackendKind = profile.LaunchBackendKind,
            ExecutableRelativePath = profile.ExecutableRelativePath,
            ExecutableSourcePath = profile.ExecutableSourcePath,
            FsgameSourcePath = profile.FsgameSourcePath,
            UsvfsExecutableOverrideRelativePath = profile.UsvfsExecutableOverrideRelativePath,
            LaunchArguments = profile.LaunchArguments,
            WorkingDirectoryRelative = profile.WorkingDirectoryRelative,
            GameInstallPath = profile.GameInstallPath,
            Mo2OverwritePath = profile.Mo2OverwritePath,
            CollapsedModGroups = [.. profile.CollapsedModGroups],
            Mods = profile.Mods.Select(mod => new ExportedMod
            {
                Name = mod.Name,
                SourcePath = mod.SourcePath,
                GroupName = mod.GroupName,
                IsEnabled = mod.IsEnabled,
                ExcludedFiles = [.. mod.ExcludedFiles],
                Order = mod.Order
            }).ToList()
        };
    }

    internal static ModProfile ToModProfile(ExportedProfile exported)
    {
        var profile = new ModProfile
        {
            Name = exported.Name.Trim(),
            Description = exported.Description ?? string.Empty,
            Badge = exported.Badge,
            IsEnabled = exported.IsEnabled,
            IsDiscordStatusEnabled = exported.IsDiscordStatusEnabled,
            IsStandalone = exported.IsStandalone,
            UseBaseGameData = exported.UseBaseGameData,
            LaunchBackendKind = exported.LaunchBackendKind,
            ExecutableRelativePath = exported.ExecutableRelativePath,
            ExecutableSourcePath = exported.ExecutableSourcePath ?? string.Empty,
            FsgameSourcePath = exported.FsgameSourcePath ?? string.Empty,
            UsvfsExecutableOverrideRelativePath = exported.UsvfsExecutableOverrideRelativePath ?? string.Empty,
            LaunchArguments = exported.LaunchArguments ?? string.Empty,
            WorkingDirectoryRelative = exported.WorkingDirectoryRelative ?? string.Empty,
            GameInstallPath = exported.GameInstallPath ?? string.Empty,
            Mo2OverwritePath = exported.Mo2OverwritePath ?? string.Empty,
            CollapsedModGroups = exported.CollapsedModGroups ?? []
        };

        foreach (var exportedMod in exported.Mods.OrderBy(mod => mod.Order))
        {
            profile.Mods.Add(new ModEntry
            {
                Name = exportedMod.Name,
                SourcePath = exportedMod.SourcePath,
                GroupName = exportedMod.GroupName ?? string.Empty,
                IsEnabled = exportedMod.IsEnabled,
                ExcludedFiles = exportedMod.ExcludedFiles ?? [],
                Order = profile.Mods.Count + 1
            });
        }

        return profile;
    }
}
