using System.Diagnostics;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public interface IProfileLauncher
{
    Task<ProfileLaunchHandle> LaunchAsync(
        string gamePath,
        ModProfile profile,
        IProgress<string> progress,
        string? savedGamePath = null,
        CancellationToken cancellationToken = default);
}

public sealed class ProfileLauncher : IProfileLauncher
{
    private readonly Dictionary<LaunchBackendKind, IProfileLaunchBackend> _backends;
    private readonly ILaunchPlanExecutor _launchPlanExecutor;
    private readonly ProfileManager? _profileManager;

    public ProfileLauncher(
        IEnumerable<IProfileLaunchBackend> backends,
        ILaunchPlanExecutor? launchPlanExecutor = null,
        ProfileManager? profileManager = null)
    {
        _backends = backends.ToDictionary(backend => backend.Kind);

        _launchPlanExecutor = launchPlanExecutor ?? new LaunchPlanExecutor();
        _profileManager = profileManager;
    }

    public async Task<ProfileLaunchHandle> LaunchAsync(
        string gamePath,
        ModProfile profile,
        IProgress<string> progress,
        string? savedGamePath = null,
        CancellationToken cancellationToken = default)
    {
        if (profile.IsRunning || profile.IsPreparing)
            throw new InvalidOperationException(Strings.ProfileStorage_Busy);
        profile.IsPreparing = true;
        try
        {
            return await LaunchCoreAsync(gamePath, profile, progress, savedGamePath, cancellationToken);
        }
        catch (Exception ex) when (
            !profile.IsStandalone &&
            profile.LaunchBackendKind == LaunchBackendKind.VirtualFileSystem &&
            ex is not OperationCanceledException)
        {
            progress.Report(LocalizedText.Format(Strings.Launch_UsvfsFailedFormat, ex.Message));
            progress.Report(Strings.Launch_UsvfsNoAutoFallback);
            throw;
        }
        finally { profile.IsPreparing = false; }
    }

    private async Task<ProfileLaunchHandle> LaunchCoreAsync(
        string gamePath,
        ModProfile profile,
        IProgress<string> progress,
        string? savedGamePath,
        CancellationToken cancellationToken)
    {
        var backend = ResolveBackend(profile.IsStandalone ? LaunchBackendKind.Standalone : profile.LaunchBackendKind);
        progress.Report(LocalizedText.Format(Strings.Launch_BackendFormat, backend.Kind switch
        {
            LaunchBackendKind.VirtualFileSystem => Strings.Launch_ModeUsvfs,
            LaunchBackendKind.LinkedWorkspace => Strings.Launch_ModeWorkspace,
            _ => Strings.Profile_Standalone
        }));
        var snapshot = profile.CreateInspectionSnapshot();
        var context = await Task.Run(
            () => CreateBackendContext(gamePath, snapshot, progress) with { SavedGamePath = savedGamePath },
            cancellationToken);
        if (!profile.IsStandalone &&
            !string.IsNullOrWhiteSpace(snapshot.WorkspacePath) &&
            !string.Equals(profile.WorkspacePath, snapshot.WorkspacePath, StringComparison.Ordinal))
        {
            profile.WorkspacePath = snapshot.WorkspacePath;
        }

        context = context with { Profile = profile };
        var plan = await backend.PrepareAsync(context, progress, cancellationToken);
        try
        {
            if (savedGamePath is not null && backend.Kind != LaunchBackendKind.VirtualFileSystem)
                plan = SavedGameLaunch.ApplyToPhysicalPlan(plan, savedGamePath);

            progress.Report(LocalizedText.Format(Strings.Launch_ExecutableFormat, plan.ExecutablePath));
            var launch = await _launchPlanExecutor.StartAsync(plan, progress, cancellationToken);
            var completion = launch.Completion;
            if (plan.RuntimeCompletion is not null)
            {
                completion = plan.RuntimeCompletion();
            }
            else if (plan.RuntimeLease is not null && completion is null)
            {
                completion = WaitForProcessExitAsync(launch.Process);
            }

            if (plan.RuntimeLease is not null && completion is not null)
            {
                completion = DisposeRuntimeAfterCompletionAsync(completion, plan.RuntimeLease);
            }

            if (plan.PostExitCapture is not null)
            {
                var baseCompletion = completion ?? WaitForProcessExitAsync(launch.Process);
                completion = CaptureAfterExitAsync(baseCompletion, plan.PostExitCapture);
            }

            return ReferenceEquals(completion, launch.Completion) &&
                   (plan.ActiveProcessIds is null)
                ? launch
                : launch.WithCompletion(completion, plan.ActiveProcessIds);
        }
        catch
        {
            if (plan.RuntimeLease is not null)
            {
                await plan.RuntimeLease.DisposeAsync();
            }

            throw;
        }
    }

    private ProfileLaunchBackendContext CreateBackendContext(
        string gamePath,
        ModProfile profile,
        IProgress<string> progress)
    {
        if (profile.IsStandalone || _profileManager is null || string.IsNullOrWhiteSpace(gamePath))
        {
            return new ProfileLaunchBackendContext(gamePath, profile);
        }

        var workspace = _profileManager.EnsureProfileFolderPath(profile, progress);

        var fileLayerPlan = FileLayerPlan.CreateForProfile(gamePath, profile, workspace);
        var overlayManifest = profile.LaunchBackendKind == LaunchBackendKind.LinkedWorkspace
            ? OverlayManifestBuilder.BuildLinkedWorkspace(profile, fileLayerPlan, workspace)
            : OverlayManifestBuilder.BuildVirtualFileSystem(profile, fileLayerPlan, workspace);
        return new ProfileLaunchBackendContext(gamePath, profile, fileLayerPlan, overlayManifest);
    }

    private IProfileLaunchBackend ResolveBackend(LaunchBackendKind kind)
    {
        if (_backends.TryGetValue(kind, out var backend))
        {
            return backend;
        }

        throw new InvalidOperationException(kind == LaunchBackendKind.VirtualFileSystem
            ? Strings.Launch_UsvfsUnavailable
            : LocalizedText.Format(Strings.Launch_BackendUnavailableFormat, kind));
    }

    private static async Task<int> WaitForProcessExitAsync(Process process)
    {
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    private static async Task<int> DisposeRuntimeAfterCompletionAsync(
        Task<int> completion,
        IAsyncDisposable runtimeLease)
    {
        try
        {
            return await completion;
        }
        finally
        {
            try
            {
                await runtimeLease.DisposeAsync();
            }
            catch
            {
                // Runtime cleanup must not crash the launcher after the game exits.
            }
        }
    }

    private static async Task<int> CaptureAfterExitAsync(
        Task<int> completion,
        Func<Task> postExitCapture)
    {
        var exitCode = await completion.ConfigureAwait(false);
        await postExitCapture().ConfigureAwait(false);
        return exitCode;
    }
}
