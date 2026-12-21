using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public static class ProfileReadinessService
{
    public static ValidationResult Validate(ModProfile? profile)
    {
        if (profile is null)
        {
            return GameInstallationValidator.Validate(string.Empty);
        }
        if (profile.SettingsLoadError.Length > 0)
            return new ValidationResult { IsValid = false, Summary = profile.SettingsLoadError, Messages = [profile.SettingsLoadError] };

        return profile.IsStandalone
            ? ValidateStandalone(profile)
            : ValidateOverlay(profile);
    }

    private static ValidationResult ValidateStandalone(ModProfile profile)
    {
        var enabledMods = profile.Mods.Where(mod => mod.IsEnabled).ToArray();
        var messages = new List<string>();
        if (!profile.IsEnabled)
        {
            messages.Add(Strings.Ready_ProfileDisabled);
        }

        if (enabledMods.Length != 1)
        {
            messages.Add(Strings.Ready_StandaloneModCount);
        }
        else if (!Directory.Exists(enabledMods[0].SourcePath))
        {
            messages.Add(LocalizedText.Format(Strings.Ready_ModFolderMissingFormat, enabledMods[0].Name));
        }

        var executableIsSafe = ValidateExecutablePath(profile, messages);
        var ready = profile.IsEnabled &&
                    enabledMods.Length == 1 &&
                    Directory.Exists(enabledMods[0].SourcePath) &&
                    executableIsSafe;
        return CreateResult(ready, ready ? Strings.Ready_Ready : string.Join(Environment.NewLine, messages), messages);
    }

    private static ValidationResult ValidateOverlay(ModProfile profile)
    {
        var gameValidation = GameInstallationValidator.Validate(profile.GameInstallPath);
        var messages = new List<string>();
        if (!gameValidation.IsValid)
        {
            messages.Add(string.IsNullOrWhiteSpace(profile.GameInstallPath)
                ? Strings.Main_SelectGame
                : $"{gameValidation.Summary} {profile.GameInstallPath}");
        }
        var enabledMods = profile.Mods.Where(mod => mod.IsEnabled).ToArray();
        var missingMods = enabledMods.Where(mod => !Directory.Exists(mod.SourcePath)).ToArray();
        if (!profile.IsEnabled)
        {
            messages.Add(Strings.Ready_ProfileDisabled);
        }

        foreach (var mod in missingMods)
        {
            messages.Add(LocalizedText.Format(Strings.Ready_ModFolderMissingFormat, mod.Name));
        }

        var overwriteExists = string.IsNullOrWhiteSpace(profile.Mo2OverwritePath) ||
                              Directory.Exists(profile.Mo2OverwritePath);
        if (!overwriteExists)
        {
            messages.Add(LocalizedText.Format(Strings.Ready_OverwriteMissingFormat, profile.Mo2OverwritePath));
        }

        List<FileLayer>? sourceLayers = null;
        if (!string.IsNullOrWhiteSpace(profile.GameInstallPath))
        {
            try
            {
                sourceLayers = FileLayerPlan.CreateSourceLayers(profile.GameInstallPath, profile);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                sourceLayers = null;
            }
        }

        var executableIsSafe = ValidateExecutablePath(profile, sourceLayers, messages);
        var exclusionsAreValid = ValidateExcludedFiles(profile, sourceLayers, enabledMods, messages);
        var fsgameIsValid = ValidateFsgamePath(profile, messages);
        var ready = gameValidation.IsValid &&
                    profile.IsEnabled &&
                    missingMods.Length == 0 &&
                    overwriteExists &&
                    exclusionsAreValid &&
                    fsgameIsValid &&
                    executableIsSafe;
        return CreateResult(ready, ready ? Strings.Ready_Ready : string.Join(Environment.NewLine, messages.Distinct()), messages);
    }

    private static bool ValidateExcludedFiles(
        ModProfile profile,
        IReadOnlyList<FileLayer>? sourceLayers,
        IReadOnlyList<ModEntry> enabledMods,
        List<string> messages)
    {
        var valid = true;
        var orderedMods = enabledMods.Where(mod => mod.ExcludedFiles.Count > 0).OrderBy(mod => mod.Order).ToArray();
        if (orderedMods.Length == 0)
        {
            return true;
        }

        FileLayer[]? existingLayers = null;
        foreach (var mod in orderedMods)
        {
            foreach (var excluded in mod.ExcludedFiles.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    FileSystemSafety.EnsureRelativePath(excluded, Strings.Safety_ExcludedModFile);
                    existingLayers ??= (sourceLayers ?? FileLayerPlan.CreateSourceLayers(profile.GameInstallPath, profile))
                        .Where(layer => Directory.Exists(layer.RootPath))
                        .ToArray();
                    var hasOtherProvider = existingLayers
                        .Any(layer => !ReferenceEquals(layer.Mod, mod) &&
                                      !FileLayerPlan.IsExcluded(layer, excluded) &&
                                      File.Exists(Path.Combine(layer.RootPath, excluded)));
                    if (!hasOtherProvider)
                    {
                        messages.Add(LocalizedText.Format(Strings.Ready_ExcludedProviderMissingFormat, mod.Name, excluded));
                        valid = false;
                    }
                }
                catch (Exception ex)
                {
                    messages.Add(ex.Message);
                    valid = false;
                }
            }
        }

        return valid;
    }

    private static bool ValidateExecutablePath(ModProfile profile, List<string> messages) =>
        ValidateExecutablePath(profile, sourceLayers: null, messages);

    private static bool ValidateExecutablePath(ModProfile profile, IReadOnlyList<FileLayer>? sourceLayers, List<string> messages)
    {
        try
        {
            FileSystemSafety.EnsureRelativePath(profile.ExecutableRelativePath, Strings.Safety_LaunchExecutable);
            if (profile.IsStandalone)
            {
                var enabledMods = profile.Mods
                    .Where(mod => mod.IsEnabled)
                    .ToArray();
                if (enabledMods.Length != 1 || !Directory.Exists(enabledMods[0].SourcePath))
                {
                    return true;
                }

                var standaloneExecutable = ProfileLaunchPlanResolver.ResolveExecutableSource(
                    profile,
                    [new LaunchExecutableSearchRoot(Path.GetFullPath(enabledMods[0].SourcePath), Strings.Profile_Standalone, 1)],
                    profile.ExecutableRelativePath,
                    allowPinnedSource: false,
                    allowDedicatedFallback: false);
                if (standaloneExecutable is { IsAvailable: true })
                {
                    return true;
                }

                messages.Add(
                    standaloneExecutable?.Reason ??
                    LocalizedText.Format(Strings.Ready_ExecutableMissingFormat, profile.ExecutableRelativePath));
                return false;
            }

            var roots = (sourceLayers ?? FileLayerPlan.CreateSourceLayers(profile.GameInstallPath, profile))
                .Select(layer => new LaunchExecutableSearchRoot(
                    layer.RootPath, FileLayerPlan.GetDisplayName(layer), layer.Order,
                    layer.Kind == FileLayerKind.BaseGame, layer.Mod))
                .ToArray();
            var executable = ProfileLaunchPlanResolver.ResolveExecutableSource(
                profile,
                roots,
                profile.ExecutableRelativePath,
                allowPinnedSource: true,
                allowDedicatedFallback: LaunchExecutableDetector.IsDedicatedExecutable(profile.ExecutableRelativePath));
            if (executable is { IsAvailable: true })
            {
                return true;
            }

            messages.Add(executable?.Reason ?? LocalizedText.Format(Strings.Ready_ExecutableMissingFormat, profile.ExecutableRelativePath));
            return false;
        }
        catch (Exception ex)
        {
            messages.Add(ex.Message);
            return false;
        }
    }

    private static bool ValidateFsgamePath(ModProfile profile, List<string> messages)
    {
        try
        {
            var source = FileLayerPlan.ResolveFsgameSource(profile);
            if (source is not null)
            {
                ProfileDataConfigurator.ValidateFsgameSource(source.FullPath);
                return true;
            }

            var relativePath = FileLayerPlan.ResolveFsgameLaunchArgument(profile.LaunchArguments);
            messages.Add(relativePath is null
                ? Strings.Ready_FsgameMissing
                : LocalizedText.Format(Strings.Ready_FsltxMissingFormat, relativePath));
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            messages.Add(ex.Message);
            return false;
        }
    }

    private static ValidationResult CreateResult(bool isValid, string summary, IReadOnlyList<string> messages)
    {
        return new ValidationResult { IsValid = isValid, Summary = summary, Messages = messages };
    }
}
