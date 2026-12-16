using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using SmartFriends.Host;
using Xunit;

namespace SmartFriends.Integration.Tests;

public sealed class RestSecurityMiddlewareTests
{
    private const string ApiKey = "test-only-api-key-with-at-least-32-bytes";

    [Fact]
    public async Task MissingOrInvalidBearerKey_IsRejected()
    {
        foreach (var header in new[] { null, "Bearer wrong-key" })
        {
            var context = new DefaultHttpContext();
            context.Request.Method = HttpMethods.Get;
            context.Request.Path = "/list";
            if (header != null) context.Request.Headers.Authorization = header;
            var reachedNext = false;
            var middleware = CreateMiddleware(new RestConfiguration { ApiKey = ApiKey }, () => reachedNext = true);

            await middleware.InvokeAsync(context);

            Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
            Assert.False(reachedNext);
        }
    }

    [Fact]
    public async Task ReadOnlyMode_RejectsPostAndLegacyGetCommands()
    {
        var configuration = new RestConfiguration { ApiKey = ApiKey, ReadOnly = true, AllowLegacyGetCommands = true };

        var post = await SendAsync(configuration, HttpMethods.Post, "/set/42", authorized: true);
        var legacyGet = await SendAsync(configuration, HttpMethods.Get, "/set/42/switch/on", authorized: true);

        Assert.Equal(StatusCodes.Status403Forbidden, post.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, legacyGet.StatusCode);
        Assert.False(post.ReachedNext);
        Assert.False(legacyGet.ReachedNext);
    }

    [Fact]
    public async Task LegacyGetCommands_AreDisabledUnlessExplicitlyEnabled()
    {
        var disabled = await SendAsync(new RestConfiguration { ApiKey = ApiKey }, HttpMethods.Get,
            "/set/42/switch/on", authorized: true);
        var enabled = await SendAsync(new RestConfiguration { ApiKey = ApiKey, AllowLegacyGetCommands = true },
            HttpMethods.Get, "/set/42/switch/on", authorized: true);

        Assert.Equal(StatusCodes.Status405MethodNotAllowed, disabled.StatusCode);
        Assert.Equal("POST", disabled.AllowHeader);
        Assert.False(disabled.ReachedNext);
        Assert.Equal(StatusCodes.Status200OK, enabled.StatusCode);
        Assert.True(enabled.ReachedNext);
    }

    [Fact]
    public async Task DisabledRest_ReturnsNotFoundButHealthRemainsAnonymousAndMinimal()
    {
        var hidden = await SendAsync(new RestConfiguration { Enabled = false }, HttpMethods.Get, "/raw", authorized: false);
        var health = await SendAsync(new RestConfiguration { Enabled = false }, HttpMethods.Get, "/health/live", authorized: false);

        Assert.Equal(StatusCodes.Status404NotFound, hidden.StatusCode);
        Assert.False(hidden.ReachedNext);
        Assert.Equal(StatusCodes.Status200OK, health.StatusCode);
        Assert.True(health.ReachedNext);
    }

    [Fact]
    public async Task ProtocolDiagnosticsRequiresBearerAndRemainsAvailableInReadOnlyMode()
    {
        var anonymous = await SendAsync(new RestConfiguration { ApiKey = ApiKey }, HttpMethods.Get,
            "/diagnostics/protocol", authorized: false);
        var readOnly = await SendAsync(new RestConfiguration { ApiKey = ApiKey, ReadOnly = true }, HttpMethods.Get,
            "/diagnostics/protocol", authorized: true);

        Assert.Equal(StatusCodes.Status401Unauthorized, anonymous.StatusCode);
        Assert.False(anonymous.ReachedNext);
        Assert.Equal(StatusCodes.Status200OK, readOnly.StatusCode);
        Assert.True(readOnly.ReachedNext);
    }

    private static RestSecurityMiddleware CreateMiddleware(RestConfiguration configuration, Action reachedNext) =>
        new(_ =>
        {
            reachedNext();
            return Task.CompletedTask;
        }, Options.Create(configuration));

    private static async Task<(int StatusCode, bool ReachedNext, string? AllowHeader)> SendAsync(
        RestConfiguration configuration, string method, string path, bool authorized)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        if (authorized) context.Request.Headers.Authorization = $"Bearer {ApiKey}";
        var reachedNext = false;
        await CreateMiddleware(configuration, () => reachedNext = true).InvokeAsync(context);
        return (context.Response.StatusCode, reachedNext, context.Response.Headers.Allow);
    }
}
