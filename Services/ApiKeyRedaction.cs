using System.IO;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Instrumentation.AspNetCore;

namespace Coflnet.Sky.ModCommands.Services;

/// <summary>
/// The api key is part of the path on the ApiKey endpoints and must not reach logs or traces
/// </summary>
internal static class ApiKeyRedaction
{
    private static readonly Regex KeyInPath = new("(/ApiKey/(?:validate|info|deactivate)/)[^/]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string Redact(string path) => KeyInPath.Replace(path ?? "", "$1redacted");

    /// <summary>
    /// Redacts the path of request spans as soon as they start, so no processor or exporter sees the key
    /// </summary>
    internal static void RedactRequestSpans(this IServiceCollection services) =>
        services.Configure<AspNetCoreTraceInstrumentationOptions>(options =>
            options.EnrichWithHttpRequest = (span, request) => span.SetTag("url.path", Redact(request.Path)));

    /// <summary>
    /// Redacts requests with a key for everything after it, for the error handler which logs path, query and body
    /// </summary>
    internal static void RedactRequest(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            RedactRequest(context.Request);
            return next(context);
        });

    private static void RedactRequest(HttpRequest request)
    {
        var path = Redact(request.Path.Value);
        if (path == request.Path.Value)
            return;
        request.Path = path;
        request.QueryString = default;
        request.Body = Stream.Null;
    }
}
