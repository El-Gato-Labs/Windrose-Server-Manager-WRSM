using Microsoft.Extensions.FileProviders;
using System.Text.Json.Serialization;
using WRSM.Server.Alerts;
using WRSM.Server.Api;
using WRSM.Server.Audit;
using WRSM.Server.Backups;
using WRSM.Server.Config;
using WRSM.Server.Diagnostics;
using WRSM.Server.Operations;
using WRSM.Server.Security;
using WRSM.Server.StaticWeb;
using WRSM.Server.Updates;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server;

public sealed partial class Program
{
    public static WebApplication CreateApp(string[] args)
    {
        var configStore = CreateConfigStore();
        var config = configStore.LoadOrCreateAsync().GetAwaiter().GetResult();
        return CreateApp(args, config, configureBuilder: null, configStore);
    }

    public static WebApplication CreateApp(string[] args, WrsmConfig config)
    {
        return CreateApp(args, config, configureBuilder: null);
    }

    public static WebApplication CreateApp(
        string[] args,
        WrsmConfig config,
        Action<WebApplicationBuilder>? configureBuilder)
    {
        return CreateApp(args, config, configureBuilder, configStore: null);
    }

    private static WebApplication CreateApp(
        string[] args,
        WrsmConfig config,
        Action<WebApplicationBuilder>? configureBuilder,
        WrsmConfigStore? configStore)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });
        builder.Services.AddSingleton(config);
        if (configStore is not null)
        {
            builder.Services.AddSingleton(configStore);
        }

        builder.Services.AddSingleton<StaticWebOptions>();
        builder.Services.AddSingleton(new SessionStore(TimeSpan.FromHours(8)));
        builder.Services.AddSingleton<LoginRateLimiter>();
        builder.Services.AddSingleton<CsrfService>();
        builder.Services.AddSingleton<ILoopbackPeerIdentityResolver, WindowsLoopbackPeerIdentityResolver>();
        builder.Services.AddSingleton<LocalAccountGate>();
        builder.Services.AddSingleton(new AuditLog(Path.Combine(AppContext.BaseDirectory, "wrsm_data", "audit.jsonl")));
        builder.Services.AddSingleton(new ConfigFileBackupStore(Path.Combine(AppContext.BaseDirectory, "wrsm_data", "config-backups")));
        builder.Services.AddSingleton(_ =>
        {
            var store = new ServerOperationStore();
            store.SetWatchdogEnabled(config.Operations.Watchdog.Enabled);
            return store;
        });
        builder.Services.AddSingleton(WrsmPaths.Default);
        builder.Services.AddSingleton<DiagnosticsBundle>();
        builder.Services.AddSingleton<PlayerHistoryService>();
        builder.Services.AddSingleton<IStartupRegistration, WindowsStartupRegistration>();
        builder.Services.AddHttpClient<IAlertSender, WebhookAlertSender>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            // The default request logging writes the full URL, and a webhook URL is a credential.
            .RemoveAllLoggers();
        builder.Services.AddSingleton<AlertService>();
        builder.Services.AddHttpClient<IUpdateSources, UpdateSources>(client => client.Timeout = TimeSpan.FromSeconds(30));
        builder.Services.AddSingleton<UpdateCheckService>();
        builder.Services.AddSingleton<IServerProcessManager, WindowsServerProcessManager>();
        builder.Services.AddSingleton<RestoreRecoveryService>();
        // Registered ahead of every hosted service that can start the game, so an interrupted restore is repaired first.
        builder.Services.AddHostedService<RestoreRecoveryHostedService>();
        if (config.Alerts.RegisterHostedService)
        {
            // Ahead of the remaining hosted services, so a failure while they start is not missed.
            builder.Services.AddHostedService(services => services.GetRequiredService<AlertService>());
        }
        builder.Services.AddHttpClient<ISteamCmdArchiveDownloader, SteamCmdArchiveDownloader>();
        builder.Services.AddSingleton<ISteamCmdInstaller, SteamCmdInstaller>();
        builder.Services.AddSingleton<ServerOperationsService>();
        builder.Services.AddSingleton<ServerInventoryService>();
        builder.Services.AddSingleton<ServerMetricsService>();
        builder.Services.AddSingleton<IServerFolderOpener, ServerFolderOpener>();
        builder.Services.AddSingleton<IFolderPicker, WindowsFolderPicker>();
        builder.Services.AddSingleton<IWindrosePlusCommandCatalog, WindrosePlusCommandCatalog>();
        builder.Services.AddSingleton<CapabilityService>();
        builder.Services.AddSingleton<IWindrosePlusDataFiles, WindrosePlusDataFiles>();
        builder.Services.AddSingleton<PlayerPresenceService>();
        builder.Services.AddSingleton<IPlayerPresence>(services => services.GetRequiredService<PlayerPresenceService>());
        builder.Services.AddSingleton<ServerAnnouncer>();
        builder.Services.AddSingleton<RestartCountdownService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<RestartCountdownService>());
        builder.Services.AddSingleton<IWindroseStaticMapMarkerImporter, WindroseStaticMapMarkerImporter>();
        builder.Services.AddSingleton<IWindroseMapGenerationCoordinator, WindroseMapGenerationCoordinator>();
        builder.Services.AddSingleton<IWindroseCompanionLiveMapClient, WindroseCompanionLiveMapClient>();
        builder.Services.AddSingleton<ManualBackupService>();
        builder.Services.AddSingleton<IManualBackupRunner>(services => services.GetRequiredService<ManualBackupService>());
        builder.Services.AddSingleton<BackupRestoreService>();
        if (config.Operations.Watchdog.RegisterHostedService)
        {
            builder.Services.AddHostedService<WrsmWatchdogService>();
        }
        if (config.Backups.RegisterHostedService)
        {
            builder.Services.AddHostedService<ManualBackupScheduleService>();
        }
        if (config.Operations.ScheduledRestart.RegisterHostedService)
        {
            builder.Services.AddHostedService<ScheduledRestartService>();
        }
        if (config.LiveMapRelay.RegisterHostedService)
        {
            builder.Services.AddHostedService<WrsmLiveMapRelayService>();
        }
        if (config.Updates.RegisterHostedService)
        {
            builder.Services.AddHostedService(services => services.GetRequiredService<UpdateCheckService>());
        }
        builder.Services.AddHostedService<AppLaunchAutoStartService>();

        builder.Services.AddHttpClient<IWindrosePlusClient, WindrosePlusClient>(client =>
        {
            client.BaseAddress = new Uri(config.WindrosePlus.BaseUrl);
            client.Timeout = WindrosePlusTimeout.CommandTimeout(config);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectCallback = LoopbackConnector.ConnectAsync
        });

        configureBuilder?.Invoke(builder);

        var app = builder.Build();
        app.UseLocalRequestGuard();
        var staticOptions = app.Services.GetRequiredService<StaticWebOptions>();
        if (Directory.Exists(staticOptions.WebRoot))
        {
            var fileProvider = new PhysicalFileProvider(staticOptions.WebRoot);
            app.UseDefaultFiles(new DefaultFilesOptions
            {
                RequestPath = "/wrsm",
                FileProvider = fileProvider
            });
            app.UseStaticFiles(new StaticFileOptions
            {
                RequestPath = "/wrsm",
                FileProvider = fileProvider
            });
            app.Lifetime.ApplicationStopped.Register(fileProvider.Dispose);
        }

        app.MapAuthEndpoints();
        app.MapHealthEndpoints();
        app.MapStatusEndpoints();
        app.MapServerInventoryEndpoints();
        app.MapServerOperationEndpoints();
        app.MapRestartCountdownEndpoints();
        app.MapPlayerEndpoints();
        app.MapMapEndpoints();
        app.MapLogEndpoints();
        app.MapWorldEndpoints();
        app.MapConsoleEndpoints();
        app.MapConsoleStreamEndpoints();
        app.MapAnnouncementEndpoints();
        app.MapModEndpoints();
        app.MapBackupEndpoints();
        app.MapSettingsEndpoints();
        app.MapCapabilityEndpoints();
        app.MapAlertEndpoints();
        app.MapUpdateEndpoints();
        app.MapDiagnosticsEndpoints();
        return app;
    }

    public static int Main(string[] args)
    {
        // Short-lived helper mode used to raise Ctrl+C on a game console. It must not load config or host the web UI.
        if (ConsoleCtrlHelper.IsHelperInvocation(args))
        {
            return ConsoleCtrlHelper.Run(args);
        }

        // Taken before anything reads or writes the configuration or the install, and held (on this thread) until exit.
        var configOverride = Environment.GetEnvironmentVariable("WRSM_CONFIG");
        using var instance = SingleInstanceGuard.TryAcquire(SingleInstanceGuard.MutexName(configOverride));
        if (instance is null)
        {
            Console.Error.WriteLine(SingleInstanceGuard.AlreadyRunningMessage(configOverride));
            return 1;
        }

        var configStore = CreateConfigStore();
        var config = configStore.LoadOrCreateAsync().GetAwaiter().GetResult();
        ValidateLocalOnlyBinding(config);
        var app = CreateApp(
            args,
            config,
            builder =>
            {
                LoopbackBinding.Configure(builder, config);
                builder.Logging.AddFilter<FileLoggerProvider>("Microsoft.AspNetCore", LogLevel.Warning);
                builder.Logging.AddFilter<FileLoggerProvider>("System.Net.Http", LogLevel.Warning);
                builder.Logging.AddProvider(new FileLoggerProvider(WrsmPaths.Default.LogDirectory));
            },
            configStore);
        return RunLoopbackOnly(app);
    }

    // Starts the host, then proves every address the server actually bound is on the loopback interface. The
    // explicit listener from LoopbackBinding.Configure should make a violation impossible, so a violation means
    // an unknown endpoint source got through and WRSM must not keep serving.
    private static int RunLoopbackOnly(WebApplication app)
    {
        try
        {
            app.Start();

            var exposed = LoopbackBinding.FindNonLoopbackAddresses(app.Urls);
            if (exposed.Count > 0)
            {
                app.Logger.LogCritical(
                    "WRSM is listening on non-loopback address(es) {Addresses} and will shut down. " +
                    "It must only listen on localhost; check Kestrel endpoint settings in the environment and appsettings.",
                    string.Join(", ", exposed));
                app.StopAsync().GetAwaiter().GetResult();
                return 1;
            }

            app.WaitForShutdown();
            return 0;
        }
        finally
        {
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    public static void ValidateLocalOnlyBinding(WrsmConfig config)
    {
        if (!IsLoopbackBindAddress(config.Server.BindAddress))
        {
            throw new InvalidOperationException(LoopbackBinding.NotLoopbackMessage);
        }
    }

    private static bool IsLoopbackBindAddress(string? bindAddress)
    {
        return LoopbackBinding.TryParseBindAddress(bindAddress, out _);
    }

    private static WrsmConfigStore CreateConfigStore()
    {
        var configPath = Environment.GetEnvironmentVariable("WRSM_CONFIG") ??
                         Path.Combine(AppContext.BaseDirectory, "wrsm.json");
        return new WrsmConfigStore(configPath);
    }
}
