using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

internal sealed record LauncherUpdateRequest(
    int ParentProcessId,
    string TargetDirectory,
    string StagingDirectory,
    string ReadyEventName);

internal static class LauncherSelfUpdateService
{
    internal const string ExecutableFileName = "CORDON.exe";
    private const string LegacyExecutableFileName = "CORDON-Standalone.exe";
    private const string ApplyArgument = "--apply-launcher-update";
    private const string CleanupArgument = "--cleanup-launcher-updater";
    private const string ReadyEventPrefix = @"Local\CORDON-Update-Ready-";
    private const long MaximumUncompressedSize = 512L * 1024 * 1024;
    private const int MaximumFileCount = 32;
    private const long FreeSpaceMargin = 64L * 1024 * 1024;
    private static readonly TimeSpan UpdaterReadyTimeout = TimeSpan.FromSeconds(30);
    private const int FileReplacementRetryCount = 8;
    private static readonly TimeSpan InitialFileReplacementRetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly string[] RequiredCommonFiles =
    [
        "StalkerModLauncher.UsvfsX86Host.exe",
        "usvfs_x64.dll",
        "usvfs_proxy_x64.exe",
        "usvfs_x86.dll",
        "usvfs_proxy_x86.exe",
        "LICENSE.txt",
        "THIRD-PARTY-NOTICES.txt",
        "checksums.txt"
    ];

    public static void PrepareAndLaunch(string archivePath)
    {
        var launcherPath = Path.GetFullPath(Environment.ProcessPath
            ?? throw new InvalidOperationException(Strings.Startup_ExecutablePathMissing));
        var targetDirectory = Path.GetDirectoryName(launcherPath)
            ?? throw new InvalidOperationException(Strings.Update_LauncherDirectoryMissing);
        var stagingDirectory = Path.Combine(
            GetUpdateTempDirectory(targetDirectory),
            $"CORDON-Update-{Guid.NewGuid():N}");
        var updaterDirectory = Path.Combine(
            GetUpdateTempDirectory(targetDirectory),
            $"CORDON-Updater-{Guid.NewGuid():N}");
        var readyEventName = $"{ReadyEventPrefix}{Guid.NewGuid():N}";

        try
        {
            EnsureSufficientSpaceForUpdate(archivePath, targetDirectory, launcherPath);
            ExtractAndValidate(archivePath, stagingDirectory);
            Directory.CreateDirectory(updaterDirectory);
            var updaterPath = Path.Combine(updaterDirectory, "CORDON-Updater.exe");
            File.Copy(launcherPath, updaterPath);
            using var readyEvent = new EventWaitHandle(
                initialState: false,
                EventResetMode.ManualReset,
                readyEventName,
                out var createdNew);
            if (!createdNew)
            {
                throw new InvalidOperationException(Strings.Update_SignalFailed);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = updaterPath,
                UseShellExecute = false,
                WorkingDirectory = updaterDirectory
            };
            startInfo.ArgumentList.Add(ApplyArgument);
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add(targetDirectory);
            startInfo.ArgumentList.Add(stagingDirectory);
            startInfo.ArgumentList.Add(readyEventName);
            using var updater = Process.Start(startInfo)
                ?? throw new InvalidOperationException(Strings.Update_InstallerStartFailed);
            if (!readyEvent.WaitOne(UpdaterReadyTimeout))
            {
                throw new TimeoutException(Strings.Update_AcknowledgeTimeout);
            }
        }
        catch
        {
            TryDeleteDirectory(stagingDirectory);
            TryDeleteDirectory(updaterDirectory);
            throw;
        }
    }

    public static bool TryParseRequest(string[] arguments, out LauncherUpdateRequest? request)
    {
        request = null;
        if (arguments.Length != 5 ||
            !arguments[0].Equals(ApplyArgument, StringComparison.Ordinal) ||
            !int.TryParse(arguments[1], out var parentProcessId) ||
            parentProcessId <= 0 ||
            !IsReadyEventName(arguments[4]))
        {
            return false;
        }

        try
        {
            request = new LauncherUpdateRequest(
                parentProcessId,
                Path.GetFullPath(arguments[2]),
                Path.GetFullPath(arguments[3]),
                arguments[4]);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static async Task ApplyAsync(LauncherUpdateRequest request)
    {
        if (!IsOwnedTemporaryDirectory(request.StagingDirectory, "CORDON-Update-", request.TargetDirectory))
        {
            throw new InvalidOperationException(Strings.Update_TempFolderInvalid);
        }

        ValidateStagingDirectory(request.StagingDirectory);
        await WaitForParentExitAsync(
            request.ParentProcessId,
            request.TargetDirectory,
            request.ReadyEventName);
        ValidateStagingDirectory(request.StagingDirectory);
        ApplyStagedFiles(request.StagingDirectory, request.TargetDirectory);

        TryDeleteDirectory(request.StagingDirectory);
        var executablePath = Path.Combine(request.TargetDirectory, ExecutableFileName);
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = true,
            WorkingDirectory = request.TargetDirectory
        };
        startInfo.ArgumentList.Add(CleanupArgument);
        startInfo.ArgumentList.Add(Environment.ProcessPath!);
        using var launcher = Process.Start(startInfo)
            ?? throw new InvalidOperationException(Strings.Update_RestartFailed);
    }

    internal static async Task WaitForParentExitAsync(
        int parentProcessId,
        string targetDirectory,
        string readyEventName)
    {
        Process parent;
        try
        {
            parent = Process.GetProcessById(parentProcessId);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                Strings.Update_LauncherExitedEarly,
                ex);
        }

        using (parent)
        {
            var parentPath = parent.MainModule?.FileName
                ?? throw new InvalidOperationException(Strings.Update_ProcessCheckFailed);
            var parentFileName = Path.GetFileName(parentPath);
            if ((!parentFileName.Equals("CORDON.exe", StringComparison.OrdinalIgnoreCase) &&
                 !parentFileName.Equals("CORDON-Standalone.exe", StringComparison.OrdinalIgnoreCase)) ||
                Path.GetDirectoryName(Path.GetFullPath(parentPath)) is not { } parentDirectory ||
                !FileSystemSafety.IsSameDirectory(parentDirectory, targetDirectory))
            {
                throw new InvalidOperationException(Strings.Update_WrongLauncher);
            }

            using var readyEvent = EventWaitHandle.OpenExisting(readyEventName);
            readyEvent.Set();
            await parent.WaitForExitAsync();
        }
    }

    public static void ScheduleUpdaterCleanup(string[] arguments) =>
        ScheduleUpdaterCleanup(arguments, AppContext.BaseDirectory);

    internal static void ScheduleUpdaterCleanup(string[] arguments, string baseDirectory)
    {
        var index = Array.FindIndex(arguments, argument =>
            argument.Equals(CleanupArgument, StringComparison.Ordinal));
        string? activeUpdaterDirectory = null;
        if (index >= 0 && index + 1 < arguments.Length)
        {
            try
            {
                var updaterPath = Path.GetFullPath(arguments[index + 1]);
                var updaterDirectory = Path.GetDirectoryName(updaterPath);
                if (Path.GetFileName(updaterPath).Equals("CORDON-Updater.exe", StringComparison.OrdinalIgnoreCase) &&
                    updaterDirectory is not null &&
                    IsOwnedTemporaryDirectory(updaterDirectory, "CORDON-Updater-", baseDirectory))
                {
                    activeUpdaterDirectory = updaterDirectory;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(2000);
                        TryDeleteDirectory(updaterDirectory);
                    });
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        CleanupStaleUpdateArtifacts(baseDirectory, activeUpdaterDirectory, deleteDownloadedPackages: index >= 0);
    }

    internal static void CleanupStaleUpdateArtifacts(
        string baseDirectory,
        string? activeUpdaterDirectory = null,
        bool deleteDownloadedPackages = false)
    {
        var updateTemp = GetUpdateTempDirectory(baseDirectory);
        if (Directory.Exists(updateTemp))
        {
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(updateTemp))
                {
                    var name = Path.GetFileName(directory);
                    if ((!name.StartsWith("CORDON-Update-", StringComparison.Ordinal) &&
                         !name.StartsWith("CORDON-Updater-", StringComparison.Ordinal) &&
                         !name.StartsWith("CORDON-Backup-", StringComparison.Ordinal)) ||
                        (activeUpdaterDirectory is not null && FileSystemSafety.IsSameDirectory(directory, activeUpdaterDirectory)))
                    {
                        continue;
                    }

                    TryDeleteDirectory(directory);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var fullBaseDirectory = Path.GetFullPath(baseDirectory);
        if (!Directory.Exists(fullBaseDirectory))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(fullBaseDirectory, "CORDON-*.zip*", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(file);
                if (fileName.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) ||
                    (deleteDownloadedPackages && fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                {
                    FileSystemSafety.DeleteFileSafely(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static void ExtractAndValidate(
        string archivePath,
        string stagingDirectory,
        long maximumUncompressedBytes = MaximumUncompressedSize)
    {
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            var files = GetValidatedArchiveFiles(archive, maximumUncompressedBytes);
            long totalActualBytes = 0;
            var buffer = new byte[81920];
            foreach (var entry in files)
            {
                var destination = FileSystemSafety.ResolvePathInside(
                    stagingDirectory,
                    entry.Name,
                    Strings.Safety_ModFile);
                using var input = entry.Open();
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    totalActualBytes += read;
                    if (totalActualBytes > maximumUncompressedBytes)
                    {
                        throw new InvalidDataException(Strings.Update_ArchiveInvalid);
                    }

                    output.Write(buffer, 0, read);
                }
            }

            ValidateStagingDirectory(stagingDirectory);
        }
        catch
        {
            TryDeleteDirectory(stagingDirectory);
            throw;
        }
    }

    internal static IReadOnlyDictionary<string, long> CalculateRequiredFreeSpace(
        string targetDirectory,
        string stagingDirectory,
        long stagingBytes,
        long backupBytes,
        long largestReplacementBytes)
    {
        if (stagingBytes < 0 || backupBytes < 0 || largestReplacementBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stagingBytes));
        }

        var requiredByRoot = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        AddRequiredSpace(requiredByRoot, targetDirectory, largestReplacementBytes);
        AddRequiredSpace(requiredByRoot, stagingDirectory, checked(stagingBytes + backupBytes));
        foreach (var root in requiredByRoot.Keys.ToArray())
        {
            requiredByRoot[root] = checked(requiredByRoot[root] + FreeSpaceMargin);
        }

        return requiredByRoot;
    }

    internal static void EnsureSpaceForDownload(string destinationDirectory, long archiveBytes)
    {
        if (archiveBytes < 0)
        {
            throw new InvalidDataException(Strings.Update_ArchiveSizeInvalid);
        }

        EnsureAvailableSpace(CalculateRequiredFreeSpace(
            destinationDirectory,
            destinationDirectory,
            stagingBytes: 0,
            backupBytes: 0,
            largestReplacementBytes: archiveBytes));
    }

    private static void EnsureSufficientSpaceForUpdate(
        string archivePath,
        string targetDirectory,
        string launcherPath)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var files = GetValidatedArchiveFiles(archive);
        var updaterCopyBytes = File.Exists(launcherPath) ? new FileInfo(launcherPath).Length : 0;
        var stagingBytes = checked(files.Sum(entry => entry.Length) + updaterCopyBytes);
        var backupBytes = files
            .Select(entry => Path.Combine(targetDirectory, entry.Name))
            .Where(File.Exists)
            .Sum(path => new FileInfo(path).Length);
        var obsoleteExecutable = Path.Combine(
            targetDirectory,
            LegacyExecutableFileName);
        if (File.Exists(obsoleteExecutable))
        {
            backupBytes = checked(backupBytes + new FileInfo(obsoleteExecutable).Length);
        }

        EnsureAvailableSpace(CalculateRequiredFreeSpace(
            targetDirectory,
            GetUpdateTempDirectory(targetDirectory),
            stagingBytes,
            backupBytes,
            files.Max(entry => entry.Length)));
    }

    private static ZipArchiveEntry[] GetValidatedArchiveFiles(
        ZipArchive archive,
        long maximumUncompressedBytes = MaximumUncompressedSize)
    {
        var files = archive.Entries.Where(entry => !string.IsNullOrEmpty(entry.Name)).ToArray();
        if (files.Length == 0 || files.Length > MaximumFileCount ||
            files.Any(entry => entry.Length < 0 || entry.CompressedLength < 0) ||
            files.Sum(entry => entry.Length) > maximumUncompressedBytes)
        {
            throw new InvalidDataException(Strings.Update_ArchiveInvalid);
        }

        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Replace('\\', '/').StartsWith("Data/", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(Strings.Update_DataFolderForbidden);
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                throw new InvalidDataException(Strings.Update_FoldersForbidden);
            }

            if (!entry.FullName.Equals(entry.Name, StringComparison.Ordinal) ||
                entry.Name.Equals("Data", StringComparison.OrdinalIgnoreCase) ||
                entry.Length > 0 && (entry.CompressedLength == 0 || entry.Length / entry.CompressedLength > 200))
            {
                throw new InvalidDataException(LocalizedText.Format(Strings.Update_EntryInvalidFormat, entry.FullName));
            }

            try
            {
                FileSystemSafety.EnsureRelativePath(entry.Name, Strings.Safety_ModFile);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidDataException(LocalizedText.Format(Strings.Update_EntryInvalidFormat, entry.FullName), ex);
            }
        }

        return files;
    }

    private static void EnsureAvailableSpace(IReadOnlyDictionary<string, long> requiredByRoot)
    {
        foreach (var (root, requiredBytes) in requiredByRoot)
        {
            var availableBytes = new DriveInfo(root).AvailableFreeSpace;
            if (availableBytes < requiredBytes)
            {
                throw new IOException(
                    LocalizedText.Format(Strings.Update_NoSpaceFormat, root, requiredBytes / 1024 / 1024, availableBytes / 1024 / 1024));
            }
        }
    }

    private static void AddRequiredSpace(
        Dictionary<string, long> requiredByRoot,
        string directory,
        long bytes)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(directory))
            ?? throw new InvalidOperationException(Strings.Update_VolumeMissing);
        requiredByRoot.TryGetValue(root, out var currentBytes);
        requiredByRoot[root] = checked(currentBytes + bytes);
    }

    private static bool IsReadyEventName(string value) =>
        value.StartsWith(ReadyEventPrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(value[ReadyEventPrefix.Length..], "N", out _);

    internal static void ValidateStagingDirectory(
        string stagingDirectory)
    {
        var files = Directory.GetFiles(stagingDirectory, "*", SearchOption.TopDirectoryOnly);
        if (Directory.GetDirectories(stagingDirectory).Length != 0)
        {
            throw new InvalidDataException(Strings.Update_FoldersForbidden);
        }

        foreach (var requiredFile in RequiredCommonFiles.Append(ExecutableFileName))
        {
            if (!File.Exists(Path.Combine(stagingDirectory, requiredFile)))
            {
                throw new InvalidDataException(LocalizedText.Format(Strings.Update_RequiredFileMissingFormat, requiredFile));
            }
        }

        var otherExecutable = LegacyExecutableFileName;
        if (File.Exists(Path.Combine(stagingDirectory, otherExecutable)))
        {
            throw new InvalidDataException(Strings.Update_WrongBuildType);
        }

        var checksums = ReadChecksums(Path.Combine(stagingDirectory, "checksums.txt"));
        var payloadFiles = files
            .Where(path => !Path.GetFileName(path).Equals("checksums.txt", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (checksums.Count != payloadFiles.Length)
        {
            throw new InvalidDataException(Strings.Update_ChecksumsIncomplete);
        }

        foreach (var path in payloadFiles)
        {
            var fileName = Path.GetFileName(path);
            if (!checksums.TryGetValue(fileName, out var expectedHash) ||
                !GetSha256(path).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(LocalizedText.Format(Strings.Update_FileChecksumMismatchFormat, fileName));
            }
        }
    }

    internal static void ApplyStagedFiles(
        string stagingDirectory,
        string targetDirectory)
    {
        var backupDirectory = Path.Combine(GetUpdateTempDirectory(targetDirectory), $"CORDON-Backup-{Guid.NewGuid():N}");
        var changedFiles = new List<(string Target, string? Backup)>();
        var keepBackup = false;
        Directory.CreateDirectory(backupDirectory);

        try
        {
            foreach (var source in Directory.GetFiles(stagingDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(source);
                if (fileName.Equals("Data", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(Strings.Update_DataChangeForbidden);
                }

                var target = Path.Combine(targetDirectory, fileName);
                var backup = File.Exists(target) ? Path.Combine(backupDirectory, fileName) : null;
                if (backup is not null)
                {
                    File.Copy(target, backup);
                }

                var replacement = target + $".cordon-new-{Guid.NewGuid():N}";
                try
                {
                    File.Copy(source, replacement);
                    RunWithRetry(() => File.Move(replacement, target, overwrite: true));
                }
                finally
                {
                    FileSystemSafety.DeleteFileSafely(replacement);
                }

                changedFiles.Add((target, backup));
            }

            var obsoleteExecutable = Path.Combine(
                targetDirectory,
                LegacyExecutableFileName);
            if (File.Exists(obsoleteExecutable))
            {
                var backup = Path.Combine(backupDirectory, Path.GetFileName(obsoleteExecutable));
                File.Copy(obsoleteExecutable, backup);
                RunWithRetry(() => File.Delete(obsoleteExecutable));
                changedFiles.Add((obsoleteExecutable, backup));
            }
        }
        catch (Exception updateError)
        {
            Exception? rollbackError = null;
            foreach (var (target, backup) in changedFiles.AsEnumerable().Reverse())
            {
                try
                {
                    if (backup is null)
                    {
                        RunWithRetry(() =>
                        {
                            if (File.Exists(target))
                            {
                                File.Delete(target);
                            }
                        });
                    }
                    else
                    {
                        var rollbackTemp = target + $".cordon-rollback-{Guid.NewGuid():N}";
                        try
                        {
                            File.Copy(backup, rollbackTemp, overwrite: true);
                            RunWithRetry(() => File.Move(rollbackTemp, target, overwrite: true));
                        }
                        finally
                        {
                            FileSystemSafety.DeleteFileSafely(rollbackTemp);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    rollbackError ??= ex;
                }
            }

            if (rollbackError is not null)
            {
                keepBackup = true;
                throw new AggregateException(
                    LocalizedText.Format(Strings.Update_RollbackIncompleteFormat, backupDirectory),
                    updateError,
                    rollbackError);
            }

            throw;
        }
        finally
        {
            if (!keepBackup)
            {
                TryDeleteDirectory(backupDirectory);
            }
        }
    }

    internal static IReadOnlyDictionary<string, string> ReadChecksums(string checksumPath)
    {
        var checksums = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(checksumPath))
        {
            var separator = line.IndexOf("  ", StringComparison.Ordinal);
            if (separator != 64 ||
                !line[..separator].All(Uri.IsHexDigit) ||
                Path.GetFileName(line[(separator + 2)..]) != line[(separator + 2)..] ||
                !checksums.TryAdd(line[(separator + 2)..], line[..separator]))
            {
                throw new InvalidDataException(Strings.Update_ChecksumFileInvalid);
            }
        }

        return checksums;
    }

    private static string GetSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static string GetUpdateTempDirectory(string targetDirectory) =>
        Path.Combine(Path.GetFullPath(targetDirectory), "Data", "CordonModLauncher", "Temp");

    private static void RunWithRetry(Action operation)
    {
        var delay = InitialFileReplacementRetryDelay;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                operation();
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < FileReplacementRetryCount)
            {
                Thread.Sleep(delay);
                delay = TimeSpan.FromMilliseconds(Math.Min(500, delay.TotalMilliseconds * 1.5));
            }
        }
    }

    private static bool IsOwnedTemporaryDirectory(string path, string prefix, string targetDirectory)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var parent = Path.GetDirectoryName(fullPath);
        var name = Path.GetFileName(fullPath);
        return parent is not null &&
               FileSystemSafety.IsSameDirectory(parent, GetUpdateTempDirectory(targetDirectory)) &&
               name.StartsWith(prefix, StringComparison.Ordinal) &&
               Guid.TryParseExact(name[prefix.Length..], "N", out _);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
