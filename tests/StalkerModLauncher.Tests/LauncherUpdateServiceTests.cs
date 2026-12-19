using System.Net;
using System.Net.Http;
using System.Text;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class LauncherUpdateServiceTests
{
    [Fact]
    public async Task CheckAsyncReturnsUpdateWhenLatestReleaseIsNewer()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(
            """{"tag_name":"v1.2.3","html_url":"https://github.com/ITzSYUK/CORDON/releases/tag/v1.2.3"}"""));
        var service = new LauncherUpdateService(handler, "1.2.2");

        var result = await service.CheckAsync();

        Assert.True(result.IsUpdateAvailable);
        Assert.Equal("1.2.2", result.CurrentVersion);
        Assert.Equal("v1.2.3", result.LatestVersion);
    }

    [Theory]
    [InlineData("v1.2.2")]
    [InlineData("v1.2.1")]
    public async Task CheckAsyncReturnsNoUpdateWhenReleaseIsNotNewer(string tagName)
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(
            $$"""{"tag_name":"{{tagName}}","html_url":"https://github.com/ITzSYUK/CORDON/releases/tag/{{tagName}}"}"""));
        var service = new LauncherUpdateService(handler, "1.2.2");

        var result = await service.CheckAsync();

        Assert.False(result.IsUpdateAvailable);
    }

    [Fact]
    public async Task CheckAsyncSendsHonestUserAgent()
    {
        string? userAgent = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            userAgent = request.Headers.UserAgent.ToString();
            Assert.Equal(
                "https://api.github.com/repos/ITzSYUK/CORDON/releases/latest",
                request.RequestUri?.ToString());
            return JsonResponse(
                """{"tag_name":"v1.2.2","html_url":"https://github.com/ITzSYUK/CORDON/releases/tag/v1.2.2"}""");
        });
        var service = new LauncherUpdateService(handler, "1.2.2");

        await service.CheckAsync();

        Assert.Contains("CORDON/1.2.2", userAgent);
        Assert.Contains("github.com/ITzSYUK/CORDON", userAgent);
    }

    [Fact]
    public async Task CheckAsyncRejectsUnexpectedReleaseUrl()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(
            """{"tag_name":"v1.2.3","html_url":"https://example.com/download"}"""));
        var service = new LauncherUpdateService(handler, "1.2.2");

        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync());
    }

    [Fact]
    public async Task CheckAsyncRejectsReleaseUrlFromFormerRepository()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(
            """{"tag_name":"v1.2.3","html_url":"https://github.com/ITzSYUK/StalkerModLauncher/releases/tag/v1.2.3"}"""));
        var service = new LauncherUpdateService(handler, "1.2.2");

        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync());
    }

    [Theory]
    [InlineData("1.6.2-rc1", "v1.6.2", true)]
    [InlineData("1.6.2-alpha.1", "v1.6.2-rc1", true)]
    [InlineData("1.6.2-rc.2", "v1.6.2-rc.10", true)]
    [InlineData("1.6.2", "v1.6.2-rc1", false)]
    [InlineData("1.6.2-rc1", "v1.6.2-rc1", false)]
    public async Task CheckAsyncComparesPrereleaseVersionsCorrectly(
        string currentVersion,
        string latestTag,
        bool expectedAvailable)
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(
            $$"""{"tag_name":"{{latestTag}}","html_url":"https://github.com/ITzSYUK/CORDON/releases/tag/{{latestTag}}"}"""));
        using var service = new LauncherUpdateService(handler, currentVersion);

        var result = await service.CheckAsync();

        Assert.Equal(expectedAvailable, result.IsUpdateAvailable);
    }

    private static Task<HttpResponseMessage> JsonResponse(string json)
    {
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }
}
