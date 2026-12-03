using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using OpenMono.Panel;

namespace OpenMono.Acp;






public static class AcpServer
{
    public static WebApplication Build(AcpServerSettings settings, IServiceCollection services)
    {
        var builder = WebApplication.CreateBuilder();

        // Suppress noisy ASP.NET Core pipeline logs (request start/finish,
        // endpoint selection, result-writing). Keep Warning+ so real errors
        // still surface.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        foreach (var d in services)
            builder.Services.Add(d);











        builder.WebHost.ConfigureKestrel(o =>
        {
            if (settings.BindAllInterfaces) o.ListenAnyIP(settings.Port);
            else o.ListenLocalhost(settings.Port);
        });

        builder.Services.AddSingleton(settings);

        var app = builder.Build();
        app.UseMiddleware<LoopbackGuardMiddleware>();
        string? panelRoot = null;
        if (settings.ServePanel)
        {
            panelRoot = ResolvePanelRoot(settings);
            if (panelRoot is null)
                app.Logger.LogWarning("panel UI missing");
            else
            {
                var files = new PhysicalFileProvider(panelRoot);
                app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
                app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
            }
        }
        AcpEndpoints.Map(app);
        if (settings.ServePanel)
            PanelEndpoints.Map(app, panelRoot);
        return app;
    }

    private static string? ResolvePanelRoot(AcpServerSettings settings)
    {
        if (!string.IsNullOrEmpty(settings.PanelWebRoot)
            && File.Exists(Path.Combine(settings.PanelWebRoot, "index.html")))
            return settings.PanelWebRoot;
        var beside = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        return File.Exists(Path.Combine(beside, "index.html")) ? beside : null;
    }
}
