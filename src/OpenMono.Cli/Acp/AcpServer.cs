using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenMono.Config;

namespace OpenMono.Acp;

public static class AcpServer
{
    public static WebApplication Build(AcpServerSettings settings, IServiceCollection services)
    {
        // The agent image sets ASPNETCORE_URLS=http://0.0.0.0:7475. Capture and
        // clear it before the host builder reads configuration so Kestrel cannot
        // add a wildcard endpoint beside the loopback listener.
        var previousUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", null);
        try
        {
            return BuildCore(settings, services);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", previousUrls);
        }
    }

    private static WebApplication BuildCore(AcpServerSettings settings, IServiceCollection services)
    {
        var inContainer = AcpContainerPortRelay.IsInContainer();
        // Inside a container the published port has to accept the docker-proxy
        // connection on the container IP. Kestrel itself stays on loopback; a
        // relay owns the public port. On the host, Kestrel binds the public port.
        var listenPort = inContainer ? AllocateLoopbackPort(settings.Port) : settings.Port;

        var builder = WebApplication.CreateBuilder();
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        foreach (var d in services)
            builder.Services.Add(d);

        builder.WebHost.PreferHostingUrls(false);
        builder.WebHost.ConfigureKestrel(o => o.ListenLocalhost(listenPort));

        builder.Services.AddSingleton(settings);

        // Fresh token every start, in this container's own token directory (never the
        // shared data dir): a restart rotates it, and other containers never see it.
        var token = AcpAuthToken.CreateForRun(settings.Port, settings.TokenDirectory,
            ResolveDataDirectory(services), OpenMono.Utils.Log.Info, OpenMono.Utils.Log.Warn);
        builder.Services.AddSingleton(token);

        var allowedPorts = new HashSet<int> { settings.Port, listenPort };
        if (int.TryParse(Environment.GetEnvironmentVariable("HOST_ACP_PORT"), out var hostPort)
            && hostPort is > 0 and <= 65535)
            allowedPorts.Add(hostPort);

        var app = builder.Build();
        var extraHosts = AcpRequestGuard.ParseAllowedHosts(
            settings.AllowedHosts,
            Environment.GetEnvironmentVariable(AcpRequestGuard.AllowedHostsEnvVar),
            OpenMono.Utils.Log.Warn);
        if (extraHosts.Count > 0)
            OpenMono.Utils.Log.Info($"ACP extra allowed hosts: {string.Join(", ", extraHosts.Order(StringComparer.OrdinalIgnoreCase))}");
        app.Use(async (ctx, next) =>
        {
            var rejection = AcpRequestGuard.Evaluate(ctx.Request, token, allowedPorts, extraHosts);
            if (rejection is { } rejected)
            {
                ctx.Response.StatusCode = rejected.Status;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                if (rejected.Status == StatusCodes.Status401Unauthorized)
                    ctx.Response.Headers.WWWAuthenticate = "Bearer";
                await ctx.Response.WriteAsync($"{{\"error\":\"{rejected.Error}\"}}", ctx.RequestAborted);
                return;
            }

            await next(ctx);
        });
        AcpEndpoints.Map(app);

        if (inContainer)
        {
            // Bind the public port now: a conflict fails startup instead of leaving a
            // server nobody outside the container can reach. Accepting starts once
            // the loopback listener is up.
            var relay = AcpContainerPortRelay.Bind(settings.Port, listenPort);
            app.Lifetime.ApplicationStarted.Register(relay.StartAccepting);
            app.Lifetime.ApplicationStopping.Register(relay.Dispose);
            app.Lifetime.ApplicationStopped.Register(relay.Dispose);
        }

        return app;
    }

    private static string ResolveDataDirectory(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(AppConfig)
                && descriptor.ImplementationInstance is AppConfig config
                && !string.IsNullOrWhiteSpace(config.DataDirectory))
                return config.DataDirectory;
        }

        return AcpAuthToken.DefaultDirectory();
    }

    private static int AllocateLoopbackPort(int avoid)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            if (port != 0 && port != avoid)
                return port;
        }

        throw new InvalidOperationException("Could not allocate a loopback port for the ACP server.");
    }
}
