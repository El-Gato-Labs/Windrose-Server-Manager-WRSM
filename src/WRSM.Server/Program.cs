using Microsoft.Extensions.FileProviders;
using System.Net;
using System.Text.Json.Serialization;
using WRSM.Server.Api;
using WRSM.Server.Audit;
using WRSM.Server.Backups;
using WRSM.Server.Config;
using WRSM.Server.Operations;
using WRSM.Server.Security;
using WRSM.Server.StaticWeb;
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
        builder.Services.AddSingleton(new AuditLog(Path.Combine(AppContext.BaseDirectory, "wrsm_data", "audit.jsonl")));
        builder.Services.AddSingleton(_ =>
        {
            var store = new ServerOperationStore();
            store.SetWatchdogEnabled(config.Operations.Watchdog.Enabled);
            return store;
        });
        builder.Services.AddSingleton<IServerProcessManager, WindowsServerProcessManager>();
        builder.Services.AddHttpClient<ISteamCmdArchiveDownloader, SteamCmdArchiveDownloader>();
        builder.Services.AddSingleton<ISteamCmdInstaller, SteamCmdInstaller>();
        builder.Services.AddSingleton<ServerOperationsService>();
        builder.Services.AddSingleton<ServerInventoryService>();
        builder.Services.AddSingleton<ServerMetricsService>();
        builder.Services.AddSingleton<IServerFolderOpener, ServerFolderOpener>();
        builder.Services.AddSingleton<IFolderPicker, WindowsFolderPicker>();
        builder.Services.AddSingleton<CapabilityService>();
        builder.Services.AddSingleton<IWindrosePlusDataFiles, WindrosePlusDataFiles>();
        builder.Services.AddSingleton<IWindroseStaticMapMarkerImporter, WindroseStaticMapMarkerImporter>();
        builder.Services.AddSingleton<IWindroseMapGenerationCoordinator, WindroseMapGenerationCoordinator>();
        builder.Services.AddSingleton<IWindroseCompanionLiveMapClient, WindroseCompanionLiveMapClient>();
        builder.Services.AddSingleton<ManualBackupService>();
        builder.Services.AddSingleton<IManualBackupRunner>(services => services.GetRequiredService<ManualBackupService>());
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

        builder.Services.AddHttpClient<IWindrosePlusClient, WindrosePlusClient>(client =>
        {
            client.BaseAddress = new Uri(config.WindrosePlus.BaseUrl);
            client.Timeout = WindrosePlusTimeout.CommandTimeout(config);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        configureBuilder?.Invoke(builder);

        var app = builder.Build();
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
        app.MapPlayerEndpoints();
        app.MapMapEndpoints();
        app.MapLogEndpoints();
        app.MapWorldEndpoints();
        app.MapConsoleEndpoints();
        app.MapAnnouncementEndpoints();
        app.MapModEndpoints();
        app.MapBackupEndpoints();
        app.MapSettingsEndpoints();
        app.MapCapabilityEndpoints();
        return app;
    }

    public static void Main(string[] args)
    {
        var configStore = CreateConfigStore();
        var config = configStore.LoadOrCreateAsync().GetAwaiter().GetResult();
        ValidateLocalOnlyBinding(config);
        CreateApp(args, config, configureBuilder: null, configStore).Run(CreateListenUrl(config));
    }

    public static void ValidateLocalOnlyBinding(WrsmConfig config)
    {
        if (!IsLoopbackBindAddress(config.Server.BindAddress))
        {
            throw new InvalidOperationException(
                "WRSM is a localhost-only admin tool. Set server.bindAddress to localhost, 127.0.0.1, or ::1.");
        }
    }

    private static bool IsLoopbackBindAddress(string? bindAddress)
    {
        if (string.IsNullOrWhiteSpace(bindAddress))
        {
            return false;
        }

        var host = bindAddress.Trim();
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
    }

    private static string CreateListenUrl(WrsmConfig config)
    {
        var bindAddress = config.Server.BindAddress.Trim();
        var host = bindAddress.Contains(':', StringComparison.Ordinal) ? $"[{bindAddress}]" : bindAddress;
        return $"http://{host}:{config.Server.Port}";
    }

    private static WrsmConfigStore CreateConfigStore()
    {
        var configPath = Environment.GetEnvironmentVariable("WRSM_CONFIG") ??
                         Path.Combine(AppContext.BaseDirectory, "wrsm.json");
        return new WrsmConfigStore(configPath);
    }
}
