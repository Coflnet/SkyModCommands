using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Coflnet.Sky.ModCommands.MC;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Coflnet.Sky.ModCommands.Services;

public class ApiKeyRedactionTests
{
    private const string Key = "sk_test-key_1234567890";

    [TestCase("GET", "validate")]
    [TestCase("GET", "info")]
    [TestCase("POST", "deactivate")]
    public async Task KeyOfFailingRequestReachesNeitherLogsNorTraces(string method, string action)
    {
        var logs = new CapturingLogger();
        var spans = new CapturingProcessor();
        using var host = CreateHost(logs, spans);
        await host.StartAsync();
        var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.Single();

        using var client = new HttpClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), $"{address}/ApiKey/{action}/{Key}?key={Key}");
        if (method == "POST")
            request.Content = new StringContent(Key);
        using var response = await client.SendAsync(request);
        await host.StopAsync();

        var redacted = $"/ApiKey/{action}/redacted";
        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
            Assert.That(logs.Entries, Has.Some.Contains("unhandled exception"));
            Assert.That(logs.Entries, Has.None.Contains(Key));
            Assert.That(logs.Entries.Any(e => e.Contains($"Request: POST {redacted}")), Is.EqualTo(method == "POST"));
            Assert.That(spans.Tags, Has.Some.EqualTo($"url.path={redacted}"));
            Assert.That(spans.Tags, Has.None.Contains(Key));
            Assert.That(spans.EventTags, Has.Some.EqualTo($"path={redacted}"));
            Assert.That(spans.EventTags, Has.None.Contains(Key));
        });
    }

    [Test]
    public void OtherPathsAreNotChanged()
    {
        Assert.That(ApiKeyRedaction.Redact("/ApiKey/user/5"), Is.EqualTo("/ApiKey/user/5"));
    }

    /// <summary>
    /// Host with the logging, tracing and error handling of the service, on which creating the controller fails
    /// </summary>
    private static IHost CreateHost(CapturingLogger logs, CapturingProcessor spans)
    {
        var tracingConfig = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string> { ["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"] = "http://127.0.0.1:9" }).Build();
        return Host.CreateDefaultBuilder()
            .ConfigureLogging(Program.ConfigureLogging)
            .ConfigureLogging(logging => logging.AddProvider(logs))
            .ConfigureWebHostDefaults(web => web
                .UseUrls("http://127.0.0.1:0")
                .ConfigureServices(services =>
                {
                    Startup.AddTracing(services, tracingConfig);
                    services.AddOpenTelemetry().WithTracing(b => b.AddSource("api-key-test").AddProcessor(spans));
                    services.AddSingleton(new ActivitySource("api-key-test"));
                    services.AddSingleton<ApiKeyService>(_ => throw new InvalidOperationException("no session"));
                    services.AddControllers().AddApplicationPart(typeof(Startup).Assembly);
                })
                .Configure(app => app
                    .UseExceptionHandler(Startup.HandleErrors)
                    .UseRouting()
                    .UseEndpoints(endpoints => endpoints.MapControllers())))
            .Build();
    }

    private class CapturingProcessor : BaseProcessor<Activity>
    {
        public ConcurrentQueue<string> Tags { get; } = new();
        public ConcurrentQueue<string> EventTags { get; } = new();

        public override void OnEnd(Activity data)
        {
            if (data.Kind == ActivityKind.Client)
                return; // the request sent by the test itself
            Tags.Enqueue(data.DisplayName);
            foreach (var tag in data.TagObjects)
                Tags.Enqueue($"{tag.Key}={tag.Value}");
            foreach (var tag in data.Events.SelectMany(e => e.Tags))
                EventTags.Enqueue($"{tag.Key}={tag.Value}");
        }
    }

    /// <summary>
    /// Records each message together with its scopes, like the exporter does
    /// </summary>
    private class CapturingLogger : ILoggerProvider, ISupportExternalScope, ILogger
    {
        private IExternalScopeProvider scopes;
        public ConcurrentQueue<string> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => scopes = scopeProvider;
        public IDisposable BeginScope<TState>(TState state) => scopes.Push(state);
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            Entries.Enqueue(formatter(state, exception));
            scopes.ForEachScope((scope, entries) => entries.Enqueue(scope?.ToString()), Entries);
        }
    }
}
