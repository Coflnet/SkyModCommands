using System;
using System.IO;
using System.Reflection;
using Coflnet.Sky.ModCommands.Services;
using Coflnet.Sky.Core;
using Coflnet.Sky.Commands.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Coflnet.OpenApi;
using Microsoft.OpenApi;
using Coflnet.Sky.Proxy.Client.Api;
using Prometheus;
using Coflnet.Sky.Api.Client.Api;
using StackExchange.Redis;
using Coflnet.Sky.Commands;
using Cassandra;
using System.Linq;
using System.Collections.Generic;
using Coflnet.Sky.Bazaar.Flipper.Client.Api;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Core.Services;
using Coflnet.Sky.ModCommands.Services.RealizedProfit;

namespace Coflnet.Sky.ModCommands;

public class Startup
{
    public Startup(IConfiguration configuration)
    {
        Configuration = configuration;
        HypixelContext.SetConfiguration(configuration);
    }

    public IConfiguration Configuration { get; }

    // This method gets called by the runtime. Use this method to add services to the container.
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddControllers().AddNewtonsoftJson();
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo { Title = "SkyModCommands", Version = "v1" });
            // Dictionary<string, object> values otherwise become a null-only schema (enum: [null]) that
            // openapi-generator turns into C# that does not compile.
            c.DocumentFilter<NullOnlySchemaDocumentFilter>();
            // Set the comments path for the Swagger JSON and UI.
            var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
            var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
            c.IncludeXmlComments(xmlPath);
        });

        // For common usages, see pull request #1233.
        var serverVersion = new MariaDbServerVersion(new Version(Configuration["MARIADB_VERSION"]));

        services.AddDbContext<HypixelContext>(
            dbContextOptions => dbContextOptions
                .UseMySql(Configuration["DB_CONNECTION"], serverVersion)
                .EnableSensitiveDataLogging() // <-- These two calls are optional but help
                .EnableDetailedErrors()       // <-- with debugging (remove for production).
        );
        services.AddHttpClient();
        services.AddSingleton<RewardLedgerClient>();
        services.AddSingleton<ExpertConfigCheckoutClient>();
        services.AddSingleton<AgreementManifestService>();
        services.AddHostedService(service =>
            service.GetRequiredService<AgreementManifestService>());
        services.AddHostedService<ModBackgroundService>();
        AddRealizedProfit(services);
        services.AddHostedService<ExpertConfigRefundService>();
        services.AddHostedService<MemoryDiagnosticsService>();
        services.AddHostedService<MuseumDonationCleanupService>();
        services.AddSingleton<BazaarFlipService>();
        services.AddHostedService(s => s.GetRequiredService<BazaarFlipService>());
        services.AddSingleton<IFleetApi, FleetApi>(s =>
            new FleetApi(s.GetRequiredService<IConfiguration>()["BAZAARFLIPPER_BASE_URL"]));
        services.AddKeyedSingleton<IConnectionMultiplexer>("bazaar", (sp, key) => {
            var options = ConfigurationOptions.Parse(Configuration["EVENTS_REDIS_HOST"] ?? "sky-event-broker-redis");
            options.AbortOnConnectFail = false;
            options.ConnectTimeout = 1000;
            options.AsyncTimeout = 1000;
            options.ConnectRetry = 0;
            return ConnectionMultiplexer.Connect(options);
        });
        services.AddHttpClient("BazaarOrders", client => {
            client.BaseAddress = new Uri(Configuration["BAZAAR_BASE_URL"].TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(3);
        });
        services.AddSingleton<BazaarSignalSubscriptionService>();
        services.AddHostedService(sp => sp.GetRequiredService<BazaarSignalSubscriptionService>());
        services.AddHostedService(s => s.GetRequiredService<FlipperService>());
        AddTracing(services, Configuration);
        services.AddOpenTelemetry().WithTracing(b => b.AddSource(BazaarOrderDisplay.SourceName));
        services.AddTransient<CounterService>();
        services.AddSingleton<ModeratorService>();
        services.AddSingleton<ChatService>();
        services.AddSingleton<ITutorialService, TutorialService>();
        services.AddSingleton<IFlipApi, FlipApi>(s => new FlipApi(Configuration["API_BASE_URL"]));
        services.AddSingleton<IMinionApiAsync>(s => new MinionApi(Configuration["API_BASE_URL"]));
        services.AddSingleton<PreApiService>();
        services.AddSingleton<CommandSyncService>();
        services.AddSingleton<IIsSold>(s => s.GetRequiredService<PreApiService>());
        services.AddSingleton<IFlipReceiveTracker>(s => s.GetRequiredService<FlipTrackingService>());
        services.AddSingleton<IFlipTrackingService>(s => s.GetRequiredService<FlipTrackingService>());
        services.AddSingleton(s => ConnectionMultiplexer.Connect(Configuration["MOD_REDIS_HOST"]));
        services.AddSingleton<IConnectionMultiplexer, IConnectionMultiplexer>(s => s.GetRequiredService<ConnectionMultiplexer>());
        services.AddSingleton<IBaseApi, BaseApi>(s => new BaseApi(Configuration["PROXY_BASE_URL"]));
        services.AddSingleton<ISellerHints, SellerHintService>();
        services.AddSingleton<IPetAuctionSource, PetAuctionSource>();
        services.AddSingleton<IProxyApi, ProxyApi>(s => new ProxyApi(Configuration["PROXY_BASE_URL"]));
        services.AddSingleton<DiscordBot.Client.Api.IMessageApi>(new DiscordBot.Client.Api.MessageApi(Configuration["DISCORD_BOT_BASE_URL"]));
        RegisterScyllaSession(services);
        services.AddHostedService(s => s.GetRequiredService<PreApiService>());
        services.AddSingleton<IAhActive, AhActiveService>();
        services.AddSingleton<CircumventTracker>();
        services.AddSingleton<ConfigStatsService>();
        services.AddSingleton<NecImportService>();
        services.AddSingleton<IBlockedService, BlockedService>();
        services.AddSingleton<IFlipDryRunDataSource, FlipDryRunDataSource>();
        services.AddSingleton<FlipDryRunService>();
        services.AddSingleton<Sniper.Client.Api.IAuctionApi, Sniper.Client.Api.AuctionApi>(s => new Sniper.Client.Api.AuctionApi(Configuration["SNIPER_BASE_URL"]));
        services.AddSingleton<McConnect.Api.IConnectApi, McConnect.Api.ConnectApi>(s => new McConnect.Api.ConnectApi(Configuration["MCCONNECT_BASE_URL"]));
        services.AddSingleton<PlayerDataAccess>();
        services.AddSingleton<HypixelItemService>();
        services.AddSingleton<IHypixelItemStore, HypixelItemService>(di => di.GetRequiredService<HypixelItemService>());
        services.AddSingleton<System.Net.Http.HttpClient>();
        services.AddSingleton<Coflnet.Sky.Indexer.Client.Api.IUserApi>(
            new Coflnet.Sky.Indexer.Client.Api.UserApi(
                Configuration["INDEXER_BASE_URL"]));
        services.AddSingleton<IPriceStorageService, PriceStorageService>();
        services.AddSingleton<DelayService>();
        services.AddSingleton<AltChecker>();
        services.AddSingleton<StayLoggedOutService>();
        services.AddSingleton<IInstanceSettingsService, InstanceSettingsService>();
        services.AddSingleton<LowballSerivce>();
        services.AddSingleton<IDelayExemptList, DelayExemptionList>();
        services.AddSingleton<IMuseumDonationService, MuseumDonationService>();
        services.AddSingleton<ApiKeyService>();
        services.AddSingleton<ProxyService>();
        services.AddSingleton<LowballOfferService>();
        services.AddSingleton<EmblemService>();
        services.AddSingleton<AutotipService>();
        services.AddSingleton<YoutuberService>();
        services.AddSingleton<TaskService>();
        services.AddSingleton<ActivityTrackingService>();
        services.AddSingleton<PlayerState.Client.Api.ITaskApi>(s =>
            new PlayerState.Client.Api.TaskApi(Configuration["PLAYERSTATE_BASE_URL"]));
        services.AddSingleton<PlayerState.Client.Api.IItemsApi>(s =>
            new PlayerState.Client.Api.ItemsApi(Configuration["PLAYERSTATE_BASE_URL"]));
        services.AddSingleton<RecommendationService>();
        services.AddSingleton<IMethodClaims, MethodClaims>();
        services.AddHostedService<ClaimListener>();
        services.AddSingleton<PlayerState.Client.Api.IRecommendationApi>(s =>
            new PlayerState.Client.Api.RecommendationApi(Configuration["PLAYERSTATE_BASE_URL"]));
        services.AddSingleton<RedisFlipMatchTracker>();
        services.AddSingleton<IFlipMatchTracker>(s => s.GetRequiredService<RedisFlipMatchTracker>());
        services.AddCoflService();
        services.AddHostedService(s => s.GetRequiredService<FilterStateService>());

        // warm critical downstream dependencies (redis + sky-settings http pool) before the
        // readiness probe passes, so fresh pods don't hand cold-start latency to the first
        // connections after a deploy.
        services.AddSingleton<WarmupState>();
        services.AddHostedService<StartupWarmupService>();
        services.AddHealthChecks().AddCheck<WarmupHealthCheck>("warmup");
    }

    // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
    public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        app.UseExceptionHandler(HandleErrors);
        app.UseSwagger();
        app.UseSwaggerUI(c =>
        {
            c.SwaggerEndpoint("/swagger/v1/swagger.json", "SkyModCommands v1");
            c.RoutePrefix = "api";
        });

        app.UseRouting();

        app.UseAuthorization();

        app.UseEndpoints(endpoints =>
        {
            endpoints.MapMetrics();
            endpoints.MapHealthChecks("/health/ready");
            endpoints.MapControllers();
        });
    }

    internal static void AddTracing(IServiceCollection services, IConfiguration configuration)
    {
        services.AddJaeger(configuration, 1, 1);
        services.RedactRequestSpans();
    }

    internal static void HandleErrors(IApplicationBuilder errorApp)
    {
        errorApp.RedactRequest();
        ErrorHandler.Add(errorApp, "modcommands");
    }

    private void AddRealizedProfit(IServiceCollection services)
    {
        services.AddSingleton(System.TimeProvider.System);
        services.AddSingleton<RealizedProfitQueue>();
        services.AddSingleton<IRealizedProfitStore, RealizedProfitStore>();
        services.AddSingleton<IRealizedProfitSources, RealizedProfitSources>();
        services.AddSingleton<RealizedProfitCollector>();
        services.AddSingleton<RealizedProfitTierService>();
        services.AddHostedService<RealizedProfitBackgroundService>();
        services.AddSingleton<RealizedProfitMetricsExporter>();
        services.AddHostedService<RealizedProfitMetricsService>();
        services.AddHttpClient(RealizedProfitSources.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
    }

    private void RegisterScyllaSession(IServiceCollection services)
    {
        services.AddSingleton<ISession>(p =>
        {
            Console.WriteLine("Connecting to Cassandra...");
            var builder = Cluster.Builder().AddContactPoints(Configuration["CASSANDRA:HOSTS"].Split(","))
                .WithLoadBalancingPolicy(new TokenAwarePolicy(new DCAwareRoundRobinPolicy()))
                .WithCredentials(Configuration["CASSANDRA:USER"], Configuration["CASSANDRA:PASSWORD"])
                .WithDefaultKeyspace(Configuration["CASSANDRA:KEYSPACE"]);

            Console.WriteLine("Connecting to servers " + Configuration["CASSANDRA:HOSTS"]);
            Console.WriteLine("Using keyspace " + Configuration["CASSANDRA:KEYSPACE"]);
            Console.WriteLine("Using replication class " + Configuration["CASSANDRA:REPLICATION_CLASS"]);
            Console.WriteLine("Using replication factor " + Configuration["CASSANDRA:REPLICATION_FACTOR"]);
            Console.WriteLine("Using user " + Configuration["CASSANDRA:USER"]);
            Console.WriteLine("Using password " + Configuration["CASSANDRA:PASSWORD"].Truncate(2) + "...");
            var certificatePaths = Configuration["CASSANDRA:X509Certificate_PATHS"];
            Console.WriteLine("Using certificate paths " + certificatePaths);
            Console.WriteLine("Using certificate password " + Configuration["CASSANDRA:X509Certificate_PASSWORD"].Truncate(2) + "...");
            var cassandraConfig = Configuration.GetSection("CASSANDRA");
            Console.WriteLine("Using Cassandra TLS mode " + CassandraTlsConfiguration.SelectMode(cassandraConfig));
            CassandraTlsConfiguration.Apply(builder, cassandraConfig);
            var cluster = builder.Build();
            var session = cluster.Connect(null);
            var defaultKeyspace = cluster.Configuration.ClientOptions.DefaultKeyspace;
            try
            {
                session.CreateKeyspaceIfNotExists(defaultKeyspace, new Dictionary<string, string>()
                {
                    {"class", Configuration["CASSANDRA:REPLICATION_CLASS"]},
                    {"replication_factor", Configuration["CASSANDRA:REPLICATION_FACTOR"]}
                });
                session.ChangeKeyspace(defaultKeyspace);
                Console.WriteLine("Created cassandra keyspace");
            }
            catch (UnauthorizedException)
            {
                Console.WriteLine("User unauthorized to create keyspace, trying to connect directly");
            }
            finally
            {
                session.ChangeKeyspace(defaultKeyspace);
            }
            return session;
        });
    }
}
