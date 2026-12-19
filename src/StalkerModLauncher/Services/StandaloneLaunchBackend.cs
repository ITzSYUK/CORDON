using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public sealed class StandaloneLaunchBackend : IProfileLaunchBackend
{
    public LaunchBackendKind Kind => LaunchBackendKind.Standalone;

    public Task<LaunchPlan> PrepareAsync(
        ProfileLaunchBackendContext context,
        IProgress<string> progress,
        CancellationToken cancellationToken = default)
    {
        if (!context.Profile.IsStandalone)
            throw new InvalidOperationException(Strings.Error_StandaloneBackendRequired);

        cancellationToken.ThrowIfCancellationRequested();
        var modRoot = context.Profile.Mods
            .FirstOrDefault(mod => mod.IsEnabled && Directory.Exists(mod.SourcePath))?.SourcePath
            ?? throw new InvalidOperationException(Strings.Error_StandaloneNoValidMod);
        var resolution = ProfileLaunchPlanResolver.PreviewStandalone(context.Profile, cancellationToken);
        if (!resolution.IsReady || resolution.Plan is null)
            throw new InvalidOperationException(resolution.Error ?? Strings.Error_StandaloneNoModHelp);

        var executableRelativePath = resolution.Executable!.RelativePath;
        var relative = Path.GetRelativePath(modRoot, resolution.Plan.WorkingDirectory);
        var workingDirectoryRelative = relative == "." ? string.Empty : relative;

        context.Profile.ExecutableRelativePath = executableRelativePath;
        context.Profile.WorkingDirectoryRelative = workingDirectoryRelative;
        progress.Report(LocalizedText.Format(Strings.Progress_StandaloneReadyFormat, context.Profile.Name));
        return Task.FromResult(resolution.Plan);
    }
}
