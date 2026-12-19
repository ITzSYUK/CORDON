using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public sealed record LauncherUpdateResult(
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    bool IsUpdateAvailable);

public sealed class LauncherUpdateService : IDisposable
{
    private const string GitHubRepository = "ITzSYUK/CORDON";

    public const string LatestReleasePageUrl =
        $"https://github.com/{GitHubRepository}/releases/latest";

    private const string LatestReleaseApiUrl =
        $"https://api.github.com/repos/{GitHubRepository}/releases/latest";

    private readonly HttpClient _httpClient;
    private readonly string _currentVersion;

    public LauncherUpdateService(
        HttpMessageHandler? httpMessageHandler = null,
        string? currentVersion = null)
    {
        _currentVersion = currentVersion ?? GetApplicationVersion();
        _httpClient = httpMessageHandler is null
            ? new HttpClient()
            : new HttpClient(httpMessageHandler, disposeHandler: false);
        _httpClient.Timeout = TimeSpan.FromSeconds(10);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"CORDON/{_currentVersion} (+https://github.com/{GitHubRepository})");
        _httpClient.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    public async Task<LauncherUpdateResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(LatestReleaseApiUrl, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var tagName = GetRequiredString(root, "tag_name");
        var releaseUrl = GetRequiredString(root, "html_url");
        ValidateReleaseUrl(releaseUrl);

        var current = ParseVersion(_currentVersion, Strings.Update_CurrentVersionValue);
        var latest = ParseVersion(tagName, Strings.Update_LatestTagValue);
        return new LauncherUpdateResult(
            _currentVersion,
            tagName.Trim(),
            releaseUrl,
            latest > current);
    }

    public void Dispose() => _httpClient.Dispose();

    private static string GetRequiredString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(property.GetString()))
        {
            throw new InvalidDataException(LocalizedText.Format(Strings.Update_MissingPropertyFormat, propertyName));
        }

        return property.GetString()!;
    }

    private static void ValidateReleaseUrl(string releaseUrl)
    {
        if (!Uri.TryCreate(releaseUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.StartsWith(
                $"/{GitHubRepository}/releases/",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(Strings.Update_UnexpectedReleaseUrl);
        }
    }

    internal static SemanticVersion ParseVersion(string value, string description)
    {
        var trimmed = value.Trim();
        var withoutPrefix = trimmed.TrimStart('v', 'V');
        var buildIndex = withoutPrefix.IndexOf('+');
        if (buildIndex >= 0)
        {
            withoutPrefix = withoutPrefix[..buildIndex];
        }

        var prereleaseIndex = withoutPrefix.IndexOf('-');
        var corePart = prereleaseIndex >= 0 ? withoutPrefix[..prereleaseIndex] : withoutPrefix;
        var prereleasePart = prereleaseIndex >= 0 ? withoutPrefix[(prereleaseIndex + 1)..] : string.Empty;
        if ((prereleaseIndex >= 0 && string.IsNullOrEmpty(prereleasePart)) ||
            !Version.TryParse(corePart, out var version))
        {
            throw new InvalidDataException(LocalizedText.Format(Strings.Update_InvalidValueFormat, description, value));
        }

        var normalizedCore = new Version(
            version.Major,
            version.Minor,
            Math.Max(version.Build, 0),
            Math.Max(version.Revision, 0));
        var identifiers = string.IsNullOrEmpty(prereleasePart)
            ? []
            : prereleasePart.Split('.', StringSplitOptions.None);
        if (identifiers.Any(string.IsNullOrEmpty))
        {
            throw new InvalidDataException(LocalizedText.Format(Strings.Update_InvalidValueFormat, description, value));
        }

        return new SemanticVersion(normalizedCore, identifiers);
    }

    internal readonly record struct SemanticVersion(Version Core, string[] PrereleaseIdentifiers)
        : IComparable<SemanticVersion>
    {
        public int CompareTo(SemanticVersion other)
        {
            var coreComparison = Core.CompareTo(other.Core);
            if (coreComparison != 0)
            {
                return coreComparison;
            }

            var hasPre = PrereleaseIdentifiers.Length > 0;
            var otherHasPre = other.PrereleaseIdentifiers.Length > 0;
            if (!hasPre && !otherHasPre)
            {
                return 0;
            }

            if (!hasPre)
            {
                return 1;
            }

            if (!otherHasPre)
            {
                return -1;
            }

            var commonLength = Math.Min(PrereleaseIdentifiers.Length, other.PrereleaseIdentifiers.Length);
            for (var index = 0; index < commonLength; index++)
            {
                var left = PrereleaseIdentifiers[index];
                var right = other.PrereleaseIdentifiers[index];
                var leftIsNumber = int.TryParse(left, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var leftNumber);
                var rightIsNumber = int.TryParse(right, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var rightNumber);
                int comparison;
                if (leftIsNumber && rightIsNumber)
                {
                    comparison = leftNumber.CompareTo(rightNumber);
                }
                else if (leftIsNumber || rightIsNumber)
                {
                    comparison = leftIsNumber ? -1 : 1;
                }
                else
                {
                    comparison = string.Compare(left, right, StringComparison.Ordinal);
                }

                if (comparison != 0)
                {
                    return comparison;
                }
            }

            return PrereleaseIdentifiers.Length.CompareTo(other.PrereleaseIdentifiers.Length);
        }

        public static bool operator >(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) > 0;
        public static bool operator <(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) < 0;
    }

    private static string GetApplicationVersion()
    {
        var assembly = typeof(LauncherUpdateService).Assembly;
        var informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        return informationalVersion?.Split('+')[0]
               ?? assembly.GetName().Version?.ToString(3)
               ?? "0.0.0";
    }
}
