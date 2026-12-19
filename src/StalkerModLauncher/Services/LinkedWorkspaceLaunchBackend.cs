using System.Text;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public sealed class LinkedWorkspaceLaunchBackend : IProfileLaunchBackend
{
    private const string AutoLoadBeginMarker = "-- STALKER_MOD_LAUNCHER_AUTOLOAD_BEGIN";
    private const string AutoLoadEndMarker = "-- STALKER_MOD_LAUNCHER_AUTOLOAD_END";
    private readonly WorkspaceBuilder _workspaceBuilder;

    public LinkedWorkspaceLaunchBackend(WorkspaceBuilder workspaceBuilder)
    {
        _workspaceBuilder = workspaceBuilder;
    }

    public LaunchBackendKind Kind => LaunchBackendKind.LinkedWorkspace;

    public async Task<LaunchPlan> PrepareAsync(
        ProfileLaunchBackendContext context,
        IProgress<string> progress,
        CancellationToken cancellationToken = default)
    {
        var profile = context.Profile;
        var workspace = await _workspaceBuilder.BuildAsync(
            context.GamePath,
            profile,
            progress,
            context.FileLayerPlan,
            context.OverlayManifest,
            cancellationToken);
        profile.WorkspacePath = workspace.ProfileWorkspacePath;
        profile.ExecutableRelativePath = workspace.ExecutableRelativePath;
        profile.WorkingDirectoryRelative = workspace.WorkingDirectoryRelative;
        RemoveLegacyScriptAutoloadPatch(workspace, profile, progress);

        var plan = ProfileLaunchPlanResolver.CreatePreparedPlan(LaunchBackendKind.LinkedWorkspace, profile, workspace);
        return new LaunchPlan(
            plan.BackendKind,
            plan.ExecutablePath,
            plan.Arguments,
            plan.WorkingDirectory,
            postExitCapture: () => Task.Run(
                () => ProfileWritableGameFileStore.CaptureLinkedWorkspace(
                    workspace.ProfileWorkspacePath,
                    workspace.ProfileWorkspacePath,
                    includeLegacy: true,
                    progress)));
    }

    private static void RemoveLegacyScriptAutoloadPatch(WorkspaceBuildResult workspace, ModProfile profile, IProgress<string> progress)
    {
        if (profile.IsStandalone)
        {
            return;
        }

        var scriptRoot = string.IsNullOrWhiteSpace(profile.WorkingDirectoryRelative)
            ? workspace.WorkspaceRoot
            : Path.Combine(workspace.WorkspaceRoot, profile.WorkingDirectoryRelative);
        var scriptPath = Path.Combine(scriptRoot, "gamedata", "scripts", "ui_main_menu.script");
        if (!File.Exists(scriptPath))
        {
            return;
        }

        // Latin-1 preserves the original bytes around the ASCII markers.
        var text = Encoding.Latin1.GetString(File.ReadAllBytes(scriptPath));
        var cleanedText = RemoveAutoloadBlock(text);

        if (cleanedText == text)
        {
            return;
        }

        // Replace the workspace entry atomically because it can be linked to a source mod.
        var temporary = scriptPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, Encoding.Latin1.GetBytes(cleanedText));
            FileSystemSafety.PrepareOverwriteTarget(scriptPath);
            File.Move(temporary, scriptPath, overwrite: true);
        }
        finally
        {
            FileSystemSafety.DeleteFileSafely(temporary);
        }
        progress.Report(Strings.Progress_LegacySaveHookRemoved);
    }

    private static string RemoveAutoloadBlock(string text)
    {
        while (true)
        {
            var begin = text.IndexOf(AutoLoadBeginMarker, StringComparison.Ordinal);
            if (begin < 0)
            {
                return text;
            }

            var end = text.IndexOf(AutoLoadEndMarker, begin, StringComparison.Ordinal);
            if (end < 0)
            {
                return text[..begin];
            }

            end += AutoLoadEndMarker.Length;
            text = text.Remove(begin, end - begin);
        }
    }
}
