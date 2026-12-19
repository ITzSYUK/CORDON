using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class LauncherSelfUpdateServiceTests : IDisposable
{
    [Fact]
    public void DownloadUsesTheSingleFullReleaseArchive()
    {
        var uri = LauncherReleaseDownloadService.BuildDownloadUri(
            "https://github.com/ITzSYUK/CORDON/releases/tag/v1.5.5", "v1.5.5");

        Assert.Equal("https://github.com/ITzSYUK/CORDON/releases/download/v1.5.5/CORDON-v1.5.5-win-x64.zip", uri.AbsoluteUri);
        Assert.Throws<InvalidDataException>(() => LauncherReleaseDownloadService.BuildDownloadUri(
            "https://example.com/releases/tag/v1.5.5", "v1.5.5"));
    }

    [Fact]
    public void UpdateTemporaryFilesStayInLauncherData()
    {
        Assert.Equal(Path.Combine(_root, "Data", "CordonModLauncher", "Temp"),
            LauncherSelfUpdateService.GetUpdateTempDirectory(_root));
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"CORDON-UpdateTests-{Guid.NewGuid():N}");

    [Fact]
    public void ExtractAndValidateAcceptsReleaseAndChecksEveryFile()
    {
        var archivePath = CreateReleaseArchive();
        var stagingDirectory = Path.Combine(_root, "staging");

        LauncherSelfUpdateService.ExtractAndValidate(
            archivePath,
            stagingDirectory);

        Assert.True(File.Exists(Path.Combine(stagingDirectory, "CORDON.exe")));
        Assert.False(Directory.Exists(Path.Combine(stagingDirectory, "Data")));
    }

    [Fact]
    public void ExtractAndValidateRejectsDataDirectory()
    {
        var archivePath = CreateReleaseArchive(archive =>
        {
            var entry = archive.CreateEntry("Data/settings.json");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("do not replace");
        });

        var error = Assert.Throws<InvalidDataException>(() =>
            LauncherSelfUpdateService.ExtractAndValidate(
                archivePath,
                Path.Combine(_root, "staging-data")));

        Assert.Contains("Data", error.Message);
    }

    [Theory]
    [InlineData("CORDON.exe")]
    [InlineData("CORDON-Standalone.exe")]
    public void ApplyStagedFilesPreservesDataAndRemovesOldPackageExecutable(string previousExecutable)
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(_root, "apply-staging")).FullName;
        Directory.CreateDirectory(Path.Combine(target, "Data"));
        File.WriteAllText(Path.Combine(target, "Data", "settings.json"), "keep");
        File.WriteAllText(Path.Combine(target, previousExecutable), "old executable");
        File.WriteAllText(Path.Combine(target, "user-file.txt"), "keep too");
        File.WriteAllText(Path.Combine(staging, "CORDON.exe"), "new executable");
        File.WriteAllText(Path.Combine(staging, "usvfs_x64.dll"), "new runtime");

        LauncherSelfUpdateService.ApplyStagedFiles(
            staging,
            target);

        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "Data", "settings.json")));
        Assert.Equal("keep too", File.ReadAllText(Path.Combine(target, "user-file.txt")));
        Assert.Equal("new executable", File.ReadAllText(Path.Combine(target, "CORDON.exe")));
        Assert.False(File.Exists(Path.Combine(target, "CORDON-Standalone.exe")));
    }

    [Fact]
    public void VerifyArchiveChecksumRejectsChangedArchive()
    {
        Directory.CreateDirectory(_root);
        var archivePath = Path.Combine(_root, "release.zip");
        File.WriteAllText(archivePath, "download");
        var checksum = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath)));
        File.AppendAllText(archivePath, " changed");

        Assert.Throws<InvalidDataException>(() =>
            LauncherReleaseDownloadService.VerifyArchiveChecksum(
                checksum,
                archivePath));
    }

    [Fact]
    public void GetReleaseAssetSha256UsesGitHubAssetDigest()
    {
        using var document = System.Text.Json.JsonDocument.Parse(
            """{"tag_name":"v1.4.5","assets":[{"name":"CORDON-v1.4.5-win-x64.zip","digest":"sha256:333F37A1E87F56883E045CD06163EA294FB640936293A7E305220C4506FC81A0"}]}""");

        var hash = LauncherReleaseDownloadService.GetReleaseAssetSha256(
            document.RootElement,
            "v1.4.5",
            "CORDON-v1.4.5-win-x64.zip");

        Assert.Equal("333F37A1E87F56883E045CD06163EA294FB640936293A7E305220C4506FC81A0", hash);
    }

    [Fact]
    public void TryParseRequestRejectsInvalidPathsWithoutThrowing()
    {
        Assert.False(LauncherSelfUpdateService.TryParseRequest(
            ["--apply-launcher-update", "1", "invalid\0path", _root, ReadyEventName()],
            out _));
    }

    [Fact]
    public void TryParseRequestAcceptsOneTimeReadyEvent()
    {
        var eventName = ReadyEventName();

        Assert.True(LauncherSelfUpdateService.TryParseRequest(
            ["--apply-launcher-update", "1", _root, _root, eventName],
            out var request));

        Assert.Equal(eventName, request!.ReadyEventName);
    }

    [Fact]
    public async Task WaitForParentExitAsyncRejectsAlreadyExitedParent()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LauncherSelfUpdateService.WaitForParentExitAsync(int.MaxValue, _root, ReadyEventName()));
    }

    [Fact]
    public void CalculateRequiredFreeSpaceCombinesRequirementsOnOneVolume()
    {
        var required = LauncherSelfUpdateService.CalculateRequiredFreeSpace(
            _root,
            Path.Combine(_root, "staging"),
            stagingBytes: 100,
            backupBytes: 200,
            largestReplacementBytes: 300);
        var root = Path.GetPathRoot(Path.GetFullPath(_root))!;

        Assert.Equal(64L * 1024 * 1024 + 600, required[root]);
    }

    [Fact]
    public void ApplyStagedFilesRollsBackReplacedFilesWhenLateEntryFails()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "rollback-target")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(_root, "rollback-staging")).FullName;
        var existing = Path.Combine(target, LauncherSelfUpdateService.ExecutableFileName);
        File.WriteAllText(existing, "original launcher");
        File.WriteAllText(Path.Combine(staging, LauncherSelfUpdateService.ExecutableFileName), "updated launcher");
        File.WriteAllText(Path.Combine(staging, "zz_Data"), "forbidden file named Data after rename trick");
        File.Move(Path.Combine(staging, "zz_Data"), Path.Combine(staging, "Data"));

        Assert.Throws<InvalidDataException>(() =>
            LauncherSelfUpdateService.ApplyStagedFiles(staging, target));

        Assert.Equal("original launcher", File.ReadAllText(existing));
    }

    [Theory]
    [InlineData("..\\escape.exe")]
    [InlineData("CON")]
    public void ExtractAndValidateRejectsUnsafeEntryNames(string badEntryName)
    {
        var archivePath = CreateReleaseArchive(archive =>
        {
            var entry = archive.CreateEntry(badEntryName);
            using var writer = new StreamWriter(entry.Open());
            writer.Write("bad");
        });

        Assert.Throws<InvalidDataException>(() =>
            LauncherSelfUpdateService.ExtractAndValidate(archivePath, Path.Combine(_root, "unsafe-entry")));
    }

    [Fact]
    public void ExtractAndValidateEnforcesActualDecompressedByteLimit()
    {
        var archivePath = CreateReleaseArchive();

        Assert.Throws<InvalidDataException>(() =>
            LauncherSelfUpdateService.ExtractAndValidate(
                archivePath,
                Path.Combine(_root, "limit-bomb"),
                maximumUncompressedBytes: 32));
        Assert.False(Directory.Exists(Path.Combine(_root, "limit-bomb")));
    }

    [Fact]
    public void CleanupStaleUpdateArtifactsRemovesOldTempDirsPartialsAndDownloadedZips()
    {
        var appDir = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var tempDir = LauncherSelfUpdateService.GetUpdateTempDirectory(appDir);
        var oldUpdateDir = Directory.CreateDirectory(Path.Combine(tempDir, $"CORDON-Update-{Guid.NewGuid():N}")).FullName;
        var oldBackupDir = Directory.CreateDirectory(Path.Combine(tempDir, $"CORDON-Backup-{Guid.NewGuid():N}")).FullName;
        var downloadedZip = Path.Combine(appDir, "CORDON-v1.6.2-win-x64.zip");
        var partialZip = Path.Combine(appDir, "CORDON-v1.6.2-win-x64.zip.partial");
        var unrelatedZip = Path.Combine(appDir, "user-mod.zip");
        File.WriteAllText(downloadedZip, "zip");
        File.WriteAllText(partialZip, "partial");
        File.WriteAllText(unrelatedZip, "mod");

        LauncherSelfUpdateService.CleanupStaleUpdateArtifacts(appDir, deleteDownloadedPackages: true);

        Assert.False(Directory.Exists(oldUpdateDir));
        Assert.False(Directory.Exists(oldBackupDir));
        Assert.False(File.Exists(downloadedZip));
        Assert.False(File.Exists(partialZip));
        Assert.True(File.Exists(unrelatedZip));
    }

    [Theory]
    [InlineData("../v1.6.2")]
    [InlineData("v1.6.2?foo=1")]
    [InlineData("invalid-tag")]
    [InlineData("")]
    public void BuildDownloadUriRejectsInvalidReleaseTag(string releaseTag)
    {
        Assert.Throws<InvalidDataException>(() =>
            LauncherReleaseDownloadService.BuildDownloadUri(
                $"https://github.com/ITzSYUK/CORDON/releases/tag/{releaseTag}",
                releaseTag));
    }

    [Fact]
    public async Task DownloadAsyncVerifiesSha256ViaInjectedHttpHandler()
    {
        var payload = "valid-release-archive"u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(payload));
        var releaseJson = $$"""{"tag_name":"v1.6.2","assets":[{"name":"CORDON-v1.6.2-win-x64.zip","digest":"sha256:{{hash}}"}]}""";
        var downloadDir = Path.Combine(_root, "download-target");
        string? launchedPath = null;

        using var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri.Contains("/releases/tags/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, System.Text.Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
        });

        var result = await LauncherReleaseDownloadService.DownloadAsync(
            "https://github.com/ITzSYUK/CORDON/releases/tag/v1.6.2",
            "v1.6.2",
            handler,
            downloadDir,
            path => launchedPath = path);

        Assert.Equal(result, launchedPath);
        Assert.Equal(payload, File.ReadAllBytes(result));
    }

    [Fact]
    public async Task DownloadAsyncDeletesDownloadedFileWhenChecksumFails()
    {
        var payload = "corrupted-release-archive"u8.ToArray();
        var wrongHash = new string('0', 64);
        var releaseJson = $$"""{"tag_name":"v1.6.2","assets":[{"name":"CORDON-v1.6.2-win-x64.zip","digest":"sha256:{{wrongHash}}"}]}""";
        var downloadDir = Path.Combine(_root, "download-bad-target");

        using var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri.Contains("/releases/tags/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, System.Text.Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
        });

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LauncherReleaseDownloadService.DownloadAsync(
                "https://github.com/ITzSYUK/CORDON/releases/tag/v1.6.2",
                "v1.6.2",
                handler,
                downloadDir,
                _ => { }));

        Assert.Empty(Directory.EnumerateFileSystemEntries(downloadDir));
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(handler(request));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string CreateReleaseArchive(
        Action<ZipArchive>? addEntries = null)
    {
        Directory.CreateDirectory(_root);
        var archivePath = Path.Combine(_root, $"{Guid.NewGuid():N}.zip");
        var files = new Dictionary<string, byte[]>
        {
            [LauncherSelfUpdateService.ExecutableFileName] = "launcher"u8.ToArray(),
            ["StalkerModLauncher.UsvfsX86Host.exe"] = "host"u8.ToArray(),
            ["usvfs_x64.dll"] = "x64 dll"u8.ToArray(),
            ["usvfs_proxy_x64.exe"] = "x64 proxy"u8.ToArray(),
            ["usvfs_x86.dll"] = "x86 dll"u8.ToArray(),
            ["usvfs_proxy_x86.exe"] = "x86 proxy"u8.ToArray(),
            ["LICENSE.txt"] = "license"u8.ToArray(),
            ["THIRD-PARTY-NOTICES.txt"] = "notices"u8.ToArray()
        };

        var checksums = string.Join(
            Environment.NewLine,
            files.Select(file => $"{Convert.ToHexString(SHA256.HashData(file.Value))}  {file.Key}"));

        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        foreach (var file in files.Append(new KeyValuePair<string, byte[]>("checksums.txt", System.Text.Encoding.ASCII.GetBytes(checksums))))
        {
            var entry = archive.CreateEntry(file.Key);
            using var stream = entry.Open();
            stream.Write(file.Value);
        }

        addEntries?.Invoke(archive);
        return archivePath;
    }

    private static string ReadyEventName() => $"Local\\CORDON-Update-Ready-{Guid.NewGuid():N}";
}
