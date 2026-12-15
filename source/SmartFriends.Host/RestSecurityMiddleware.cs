using System.Security.Cryptography;
using System.Text;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;

namespace SmartFriends.Host;

public sealed class RestSecurityMiddleware(RequestDelegate next, IOptions<RestConfiguration> options)
{
    private readonly RestConfiguration _configuration = options.Value;
    private readonly byte[] _configuredKeyHash = SHA256.HashData(Encoding.UTF8.GetBytes(options.Value.ApiKey));

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        if (IsHealthPath(path))
        {
            await next(context);
            return;
        }

        if (!_configuration.Enabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!HasValidApiKey(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return;
        }

        var legacySet = HttpMethods.IsGet(context.Request.Method)
            && path.StartsWithSegments("/set", StringComparison.OrdinalIgnoreCase);
        if (_configuration.ReadOnly && (legacySet || IsStateChangingMethod(context.Request.Method)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (legacySet && !_configuration.AllowLegacyGetCommands)
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "POST";
            return;
        }

        await next(context);
    }

    private bool HasValidApiKey(HttpRequest request)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var authorization)
            || !string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(authorization.Parameter)
            || authorization.Parameter.Length > 512)
        {
            return false;
        }

        var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(authorization.Parameter));
        return CryptographicOperations.FixedTimeEquals(_configuredKeyHash, candidateHash);
    }

    private static bool IsHealthPath(PathString path) =>
        path.Equals("/health/live", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/health/ready", StringComparison.OrdinalIgnoreCase);

    private static bool IsStateChangingMethod(string method) =>
        HttpMethods.IsPost(method)
        || HttpMethods.IsPut(method)
        || HttpMethods.IsPatch(method)
        || HttpMethods.IsDelete(method);
}
