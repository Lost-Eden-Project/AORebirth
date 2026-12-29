namespace ZoneEngine_New.Core.DebugMcp
{
    using System;
    using System.Globalization;

    using Microsoft.AspNetCore.Builder;
    using Microsoft.AspNetCore.Hosting;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Logging;

    using Utility.Config;

    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Metrics;
    using ZoneEngine_New.Core.Playfield;

    public sealed class DebugMcpHost : IAsyncDisposable
    {
        readonly WebApplication _app;

        DebugMcpHost(WebApplication app)
        {
            _app = app;
        }

        public static DebugMcpHost? Start(IServiceProvider zoneServices, IZoneLogger logger)
        {
            ArgumentNullException.ThrowIfNull(logger);
            DebugMcpSettings? settings = ConfigReadWrite.Instance.CurrentConfig == null
                ? null
                : ConfigReadWrite.Instance.CurrentConfig.DebugMcp;
            // Each zone instance needs its own debug port; 0 turns the server off for this one.
            if (World.ZoneInstanceOptions.CurrentOrNull?.DebugMcpPort == 0)
            {
                logger.Info("Debug MCP disabled for this instance (--debug-mcp-port 0).");
                return null;
            }

            if (settings != null && World.ZoneInstanceOptions.CurrentOrNull?.DebugMcpPort is int port)
                settings = new DebugMcpSettings { Enabled = settings.Enabled, ListenIP = settings.ListenIP, Port = port, AllowWrites = settings.AllowWrites };
            DebugMcpHost? host = Start(zoneServices, logger, settings);
            if (host == null)
            {
                logger.Info("Debug MCP disabled.");
            }
            return host;
        }

        public static DebugMcpHost? Start(IServiceProvider zoneServices, IZoneLogger logger, DebugMcpSettings? settings)
        {
            DebugMcpEndpoint? endpoint = DebugMcpOptions.Resolve(settings);
            if (endpoint == null)
                return null;

            ArgumentNullException.ThrowIfNull(zoneServices);
            ArgumentNullException.ThrowIfNull(logger);

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = Array.Empty<string>(),
                ContentRootPath = AppContext.BaseDirectory,
                ApplicationName = "ZoneEngine_New"
            });
            builder.Logging.ClearProviders();
            builder.Services.Configure<Microsoft.Extensions.Hosting.ConsoleLifetimeOptions>(options =>
            {
                options.SuppressStatusMessages = true;
            });
            builder.WebHost.UseUrls(
                "http://"
                + (endpoint.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                    ? "[" + endpoint.ListenIP + "]"
                    : endpoint.ListenIP)
                + ":"
                + endpoint.Port.ToString(CultureInfo.InvariantCulture));
            builder.Services.AddSingleton(zoneServices.GetRequiredService<PlayfieldManager>());
            builder.Services.AddSingleton<IPlayfieldMetricsRegistry>(zoneServices.GetRequiredService<IPlayfieldMetricsRegistry>());
            builder.Services.AddSingleton(zoneServices.GetRequiredService<Movement.Net.MovementService>());
            builder.Services.AddSingleton(endpoint);
            builder.Services.AddSingleton(zoneServices.GetRequiredService<Quests.Dungeons.QuestDungeonService>());
            builder.Services.AddSingleton(zoneServices.GetRequiredService<Knubot.KnubotCatalog>());
            builder.Services.AddSingleton(zoneServices.GetRequiredService<GameData.GameDataReloadRegistry>());
            builder.Services.AddSingleton(zoneServices.GetRequiredService<WorldSimulation.TeleportDestinationCatalog>());
            builder.Services.AddSingleton(zoneServices.GetRequiredService<GameData.IGameData>());
            builder.Services.AddMcpServer().WithHttpTransport().WithTools<ZoneDebugTools>().WithTools<ZoneDiagTools>().WithTools<KnubotDebugTools>()
                .WithTools<GameDataReloadTools>().WithTools<ZoneOverviewTools>().WithTools<DoorDebugTools>().WithTools<MovementDebugTools>();

            WebApplication app = builder.Build();
            app.MapMcp(DebugMcpOptions.Route);
            // Same snapshot as the zone_overview tool, as plain JSON for dashboards that do not speak MCP.
            PlayfieldManager overviewPlayfields = app.Services.GetRequiredService<PlayfieldManager>();
            IPlayfieldMetricsRegistry overviewMetrics = app.Services.GetRequiredService<IPlayfieldMetricsRegistry>();
            app.MapGet(ZoneOverview.Route, () => Microsoft.AspNetCore.Http.Results.Text(
                ZoneOverview.BuildJson(overviewPlayfields, overviewMetrics), "application/json"));
            try
            {
                app.StartAsync().GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                try
                {
                    app.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                }

                throw new StartupValidationException(
                    "Debug MCP failed to listen on "
                    + endpoint.ListenIP
                    + ":"
                    + endpoint.Port.ToString(CultureInfo.InvariantCulture)
                    + " ("
                    + exception.GetType().Name
                    + ").");
            }

            logger.Info("Debug MCP listening at " + endpoint.Url);
            return new DebugMcpHost(app);
        }

        public async System.Threading.Tasks.ValueTask DisposeAsync()
        {
            await _app.StopAsync().ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
