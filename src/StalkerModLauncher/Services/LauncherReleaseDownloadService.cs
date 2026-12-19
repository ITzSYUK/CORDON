using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public static partial class LauncherReleaseDownloadService
{
    private const string GitHubRepository = "ITzSYUK/CORDON";
    private static readonly HttpClient DefaultHttpClient = CreateHttpClient(handler: null);

    [GeneratedRegex(@"^[vV]?\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z.-]+)?$")]
    private static partial Regex ReleaseTagPattern();

    public static Task<string> DownloadAsync(
        string releaseUrl,
        string releaseTag,
        CancellationToken cancellationToken = default) =>
        DownloadAsync(
            releaseUrl,
            releaseTag,
            httpMessageHandler: null,
            destinationDirectoryOverride: null,
            launchUpdater: null,
            cancellationToken);

    internal static async Task<string> DownloadAsync(
        string releaseUrl,
        string releaseTag,
        HttpMessageHandler? httpMessageHandler,
        string? destinationDirectoryOverride = null,
        Action<string>? launchUpdater = null,
        CancellationToken cancellationToken = default)
    {
        HttpClient? disposableClient = httpMessageHandler is null ? null : CreateHttpClient(httpMessageHandler);
        var client = disposableClient ?? DefaultHttpClient;
        try
        {
            using var downloadCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            downloadCancellation.CancelAfter(client.Timeout);
            cancellationToken = downloadCancellation.Token;
            var downloadUri = BuildDownloadUri(releaseUrl, releaseTag);
            var assetFileName = Path.GetFileName(downloadUri.LocalPath);
            var expectedHash = await GetReleaseAssetSha256Async(client, releaseTag, assetFileName, cancellationToken);
            var destinationDirectory = Path.GetFullPath(destinationDirectoryOverride ?? AppContext.BaseDirectory);
            Directory.CreateDirectory(destinationDirectory);

            var destinationPath = GetAvailablePath(destinationDirectory, assetFileName);
            var temporaryPath = destinationPath + ".partial";
            var downloadCompleted = false;

            try
            {
                using var response = await client.GetAsync(
                    downloadUri,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                response.EnsureSuccessStatusCode();
                var contentLength = response.Content.Headers.ContentLength
                    ?? throw new InvalidDataException(Strings.Update_ArchiveSizeMissing);
                LauncherSelfUpdateService.EnsureSpaceForDownload(destinationDirectory, contentLength);

                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using (var destination = new FileStream(
                                 temporaryPath,
                                 FileMode.CreateNew,
                                 FileAccess.Write,
                                 FileShare.None,
                                 bufferSize: 81920,
                                 useAsync: true))
                {
                    await CopyWithLimitAsync(source, destination, 512L * 1024 * 1024, cancellationToken);
                    await destination.FlushAsync(cancellationToken);
                }

                File.Move(temporaryPath, destinationPath);
                downloadCompleted = true;
                VerifyArchiveChecksum(expectedHash, destinationPath);
                (launchUpdater ?? LauncherSelfUpdateService.PrepareAndLaunch)(destinationPath);
                return destinationPath;
            }
            catch
            {
                FileSystemSafety.DeleteFileSafely(temporaryPath);

                if (downloadCompleted)
                {
                    FileSystemSafety.DeleteFileSafely(destinationPath);
                }

                throw;
            }
        }
        finally
        {
            disposableClient?.Dispose();
        }
    }

    internal static Uri BuildDownloadUri(string releaseUrl, string releaseTag)
    {
        if (string.IsNullOrWhiteSpace(releaseTag) ||
            !ReleaseTagPattern().IsMatch(releaseTag))
        {
            throw new InvalidDataException(Strings.Update_UnexpectedReleaseUrl);
        }

        if (!Uri.TryCreate(releaseUrl, UriKind.Absolute, out var releaseUri) ||
            releaseUri.Scheme != Uri.UriSchemeHttps ||
            !releaseUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !releaseUri.AbsolutePath.Equals(
                $"/{GitHubRepository}/releases/tag/{releaseTag}",
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(Strings.Update_UnexpectedReleaseUrl);
        }

        var fileName = $"CORDON-{releaseTag}-win-x64.zip";

        return new Uri($"https://github.com/{GitHubRepository}/releases/download/{releaseTag}/{fileName}");
    }

    internal static void VerifyArchiveChecksum(string expectedHash, string archivePath)
    {
        if (expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException(Strings.Update_ChecksumInvalid);
        }

        using var stream = File.OpenRead(archivePath);
        var actualHash = Convert.ToHexString(SHA256.HashData(stream));
        if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(Strings.Update_ChecksumMismatch);
        }
    }

    private static async Task<string> GetReleaseAssetSha256Async(
        HttpClient httpClient,
        string releaseTag,
        string assetFileName,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://api.github.com/repos/{GitHubRepository}/releases/tags/{Uri.EscapeDataString(releaseTag)}");
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return GetReleaseAssetSha256(document.RootElement, releaseTag, assetFileName);
    }

    internal static string GetReleaseAssetSha256(
        JsonElement release,
        string releaseTag,
        string assetFileName)
    {
        if (!release.TryGetProperty("tag_name", out var tagName) ||
            !string.Equals(tagName.GetString(), releaseTag, StringComparison.Ordinal) ||
            !release.TryGetProperty("assets", out var assets) ||
            assets.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException(Strings.Update_ReleaseDataIncomplete);
        }

        var asset = assets.EnumerateArray().SingleOrDefault(candidate =>
            candidate.TryGetProperty("name", out var name) &&
            string.Equals(name.GetString(), assetFileName, StringComparison.Ordinal));
        if (asset.ValueKind != JsonValueKind.Object ||
            !asset.TryGetProperty("digest", out var digest) ||
            digest.ValueKind != JsonValueKind.String ||
            !digest.GetString()!.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(LocalizedText.Format(Strings.Update_ShaMissingFormat, assetFileName));
        }

        var hash = digest.GetString()!["sha256:".Length..];
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException(LocalizedText.Format(Strings.Update_ShaInvalidFormat, assetFileName));
        }

        return hash;
    }

    private static async Task CopyWithLimitAsync(
        Stream source,
        Stream destination,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) != 0)
        {
            total += read;
            if (total > maximumBytes)
            {
                throw new InvalidDataException(Strings.Update_ArchiveTooLarge);
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static string GetAvailablePath(string directory, string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var candidate = Path.Combine(directory, fileName);
        var number = 1;

        while (File.Exists(candidate) || File.Exists(candidate + ".partial"))
        {
            candidate = Path.Combine(directory, $"{name} ({number++}){extension}");
        }

        return candidate;
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler? handler)
    {
        var client = handler is null
            ? new HttpClient()
            : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromMinutes(10);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CORDON release downloader");
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        return client;
    }
}
