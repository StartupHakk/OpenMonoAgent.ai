using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenMono.Acp;
using OpenMono.Config;

namespace OpenMono.Panel;

public static class PanelEndpoints
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions HealthJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    public static void Map(WebApplication app, string? webRoot)
    {
        app.MapGet("/api/v1/panel/bootstrap", GetBootstrap);
        app.MapPut("/api/v1/panel/bootstrap", PutBootstrap);
        app.MapGet("/api/v1/panel/health", GetHealth);
        app.MapGet("/api/v1/panel/model", GetModel);
        app.MapPut("/api/v1/panel/model", PutModel);
        app.MapPost("/api/v1/panel/model/test", PostModelTest);
        app.MapGet("/api/v1/panel/project", GetProject);
        app.MapPut("/api/v1/panel/project", PutProject);
        app.MapPost("/api/v1/panel/agent/start", PostAgentStart);
        app.MapPost("/api/v1/panel/agent/stop", PostAgentStop);
        app.MapPost("/api/v1/panel/jobs", PostJob);
        app.MapGet("/api/v1/panel/jobs/{id}", GetJob);
        app.MapGet("/api/v1/panel/jobs/{id}/logs", GetJobLogs);
        app.MapGet("/api/v1/panel/logs", GetLogs);

        app.MapPost("/api/v1/panel/pairing/codes", NotReady);
        app.MapGet("/api/v1/panel/pairing/codes/{code}", NotReady);
        app.MapPost("/api/v1/panel/connection", NotReady);
        app.MapPost("/api/v1/panel/connection-card/reveal", NotReady);
        app.MapGet("/api/v1/panel/playbooks", NotReady);
        app.MapGet("/api/v1/panel/files", NotReady);
        app.MapGet("/api/v1/panel/files/content", NotReady);
        app.MapGet("/api/v1/panel/permissions", NotReady);
        app.MapPut("/api/v1/panel/permissions", NotReady);
        app.MapPost("/api/v1/panel/token/rotate", NotReady);

        app.MapFallback(async ctx =>
        {
            var path = ctx.Request.Path.Value ?? "";
            if (path.StartsWith("/api", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (Path.HasExtension(path) || webRoot is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var index = Path.Combine(webRoot, "index.html");
            if (!File.Exists(index))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.SendFileAsync(index);
        });
    }

    private static IResult NotReady()
        => Results.Json(new { error = "not_ready" }, Json, statusCode: StatusCodes.Status404NotFound);

    private static IResult GetBootstrap(PanelStateStore store, AppConfig config, PanelCommandRunner runner, AcpServerSettings settings)
    {
        var state = store.Load();
        if (state.Port != settings.Port)
        {
            state.Port = settings.Port;
            store.Save(state);
        }
        var (version, revision) = PanelVersion.Detect();
        return Results.Json(new BootstrapDto
        {
            Role = state.Role,
            Os = OsName(),
            Arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            Version = version,
            Revision = revision,
            Port = settings.Port,
            Bind = "loopback",
            Docker = DockerAvailable(),
            InferenceSupported = !OperatingSystem.IsWindows(),
            WizardComplete = state.WizardComplete,
            CliPresent = runner.CliPresent,
            DataDirectory = config.DataDirectory,
        }, Json);
    }

    private static async Task<IResult> PutBootstrap(HttpContext ctx, PanelStateStore store, PanelRuntime runtime, IPanelEnvironment env)
    {
        JsonElement root;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return Error(400, "invalid_json", ex.Message);
        }

        var state = store.Load();
        if (root.TryGetProperty("role", out var roleEl) && roleEl.ValueKind == JsonValueKind.String)
        {
            var role = (roleEl.GetString() ?? "").Trim().ToLowerInvariant();
            if (role is not ("agent" or "inference" or "full"))
                return Error(400, "invalid_body", "Role must be agent, inference, or full.");
            if (env.IsWindows && role is "inference" or "full")
                return Error(400, "not_on_windows", "The model runs on another computer.");
            state.Role = role;
        }

        if (root.TryGetProperty("wizard_complete", out var doneEl) && doneEl.ValueKind == JsonValueKind.True)
        {
            if (string.IsNullOrWhiteSpace(state.ProjectPath) || !runtime.LastTestOk)
                return Error(409, "wizard_incomplete", "Test the model and choose a project folder first.");
            state.WizardComplete = true;
        }

        store.Save(state);
        return GetBootstrap(store, ctx.RequestServices.GetRequiredService<AppConfig>(), ctx.RequestServices.GetRequiredService<PanelCommandRunner>(), ctx.RequestServices.GetRequiredService<AcpServerSettings>());
    }

    private static async Task<IResult> GetHealth(PanelHealthService health, AppConfig config, PanelRuntime runtime, CancellationToken ct)
    {
        var report = await health.ProbeAsync(config, runtime.Accepting, ct);
        return Results.Json(report, HealthJson);
    }

    private static IResult GetModel(AppConfig config) => Results.Json(PanelModelService.Read(config), Json);

    private static async Task<IResult> PutModel(HttpContext ctx, AppConfig config)
    {
        JsonElement root;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return Error(400, "invalid_json", ex.Message);
        }

        var update = new PanelModelUpdate
        {
            Source = StringProp(root, "source"),
            Endpoint = StringProp(root, "endpoint"),
            Model = StringProp(root, "model"),
            ApiKey = root.TryGetProperty("api_key", out var key) && key.ValueKind == JsonValueKind.String ? key.GetString() : null,
            ApiKeySpecified = root.TryGetProperty("api_key", out var present) && present.ValueKind == JsonValueKind.String,
        };
        try
        {
            return Results.Json(PanelModelService.Apply(config, update), Json);
        }
        catch (PanelInputException ex)
        {
            return Error(ex.Status, ex.Code, ex.Message);
        }
    }

    private static async Task<IResult> PostModelTest(PanelHealthService health, AppConfig config, PanelRuntime runtime, CancellationToken ct)
    {
        var result = await health.TestAsync(config, ct);
        runtime.NoteTest(result.Ok);
        return Results.Json(result, Json);
    }

    private static IResult GetProject(PanelStateStore store, IPanelEnvironment env)
        => Results.Json(PanelProjectService.Read(store.Load(), env.DockerAvailable), Json);

    private static async Task<IResult> PutProject(HttpContext ctx, PanelStateStore store, AppConfig config, IPanelEnvironment env)
    {
        JsonElement root;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return Error(400, "invalid_json", ex.Message);
        }

        var confirm = root.TryGetProperty("confirm_root", out var c) && c.ValueKind == JsonValueKind.True;
        try
        {
            var state = store.Load();
            var view = PanelProjectService.Apply(
                state,
                StringProp(root, "path"),
                StringProp(root, "mode"),
                confirm,
                env.DockerAvailable,
                env.HomeDirectory);
            store.Save(state);
            if (!string.IsNullOrWhiteSpace(state.ProjectPath))
                config.WorkingDirectory = state.ProjectPath;
            return Results.Json(view, Json);
        }
        catch (PanelInputException ex)
        {
            return Error(ex.Status, ex.Code, ex.Message);
        }
    }

    private static IResult PostAgentStart(PanelRuntime runtime, PanelStateStore store)
    {
        if (!runtime.TryStart(store.Load().WizardComplete))
            return Error(409, "wizard_incomplete", "Finish the setup steps first.");
        return Results.Json(new { accepting = true }, Json);
    }

    private static IResult PostAgentStop(PanelRuntime runtime, AcpSessionStore sessions)
    {
        runtime.Stop();
        sessions.CancelActiveTurns();
        return Results.Json(new { accepting = false }, Json);
    }

    private static async Task<IResult> PostJob(HttpContext ctx, PanelCommandRunner runner, AcpSessionStore sessions)
    {
        JsonElement root;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return Error(400, "invalid_json", ex.Message);
        }

        var command = StringProp(root, "command");
        var token = StringProp(root, "confirm_token");
        var ticket = runner.Start(command, token, sessions.AnyTurnBusy());
        ctx.Response.StatusCode = ticket.Status;
        return Results.Json(new JobTicketDto
        {
            Error = ticket.Error,
            Detail = ticket.Detail,
            JobId = ticket.Error == "job_busy" ? ticket.BusyJobId : ticket.JobId,
            Command = ticket.Command,
            State = ticket.State,
            ConfirmToken = ticket.ConfirmToken,
            ExpiresAt = ticket.ExpiresAt?.ToString("o"),
        }, Json, statusCode: ticket.Status);
    }

    private static IResult GetJob(string id, PanelCommandRunner runner)
    {
        var job = runner.Find(id);
        if (job is null)
            return Results.NotFound();
        return Results.Json(new
        {
            job_id = job.Id,
            command = job.Command,
            state = job.State,
            exit_code = job.ExitCode,
            started_at = job.StartedAt.ToString("o"),
            finished_at = job.FinishedAt?.ToString("o"),
        }, Json);
    }

    private static async Task GetJobLogs(HttpContext ctx, string id, PanelCommandRunner runner)
    {
        var job = runner.Find(id);
        if (job is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!TryAfter(ctx, out var after))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsJsonAsync(new { error = "invalid_after" }, Json, ctx.RequestAborted);
            return;
        }

        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers["Cache-Control"] = "no-cache";
        var writer = new SseWriter(ctx.Response.Body, ctx.RequestAborted);
        var cursor = after;
        try
        {
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                foreach (var line in job.ReadAfter(cursor))
                {
                    await writer.WriteExistingAsync(line.Seq, "log", JsonSerializer.Serialize(new
                    {
                        seq = line.Seq,
                        stream = line.Stream,
                        line = line.Line,
                    }));
                    cursor = line.Seq;
                }

                if (!job.IsRunning)
                {
                    await writer.WriteEventAsync("job", new { state = job.State, exit_code = job.ExitCode });
                    break;
                }

                var woke = await Task.Run(() => job.Wait(cursor, TimeSpan.FromSeconds(15), ctx.RequestAborted), ctx.RequestAborted);
                if (!woke && job.IsRunning)
                    await writer.WriteCommentAsync("ping");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static IResult GetLogs(HttpContext ctx, string? source, IPanelEnvironment env)
    {
        source ??= ctx.Request.Query["source"].ToString();
        if (source is not ("panel" or "agent" or "inference" or "tunnel"))
            return Error(400, "bad_source");
        if (env.IsWindows && source is "inference" or "tunnel")
            return Error(501, "not_on_windows", "Logs for the model computer are on that computer.");
        return Results.Text("", "text/event-stream");
    }

    private static bool TryAfter(HttpContext ctx, out long after)
    {
        after = 0;
        if (!ctx.Request.Query.ContainsKey("after"))
        {
            if (ctx.Request.Headers.TryGetValue("Last-Event-ID", out var last)
                && !string.IsNullOrEmpty(last.ToString()))
            {
                return long.TryParse(last.ToString(), out after) && after >= 0;
            }
            return true;
        }
        return long.TryParse(ctx.Request.Query["after"].ToString(), out after) && after >= 0;
    }

    private static string? StringProp(JsonElement root, string name)
        => root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static IResult Error(int status, string code, string? detail = null)
        => Results.Json(new { error = code, detail }, Json, statusCode: status);

    private static string OsName()
    {
        if (OperatingSystem.IsWindows()) return "windows";
        if (OperatingSystem.IsMacOS()) return "macos";
        return "linux";
    }

    private static bool DockerAvailable() => File.Exists("/var/run/docker.sock");

    private sealed class BootstrapDto
    {
        public required string Role { get; init; }
        public required string Os { get; init; }
        public required string Arch { get; init; }
        public required string Version { get; init; }
        public required string Revision { get; init; }
        public int Port { get; init; }
        public required string Bind { get; init; }
        public bool Docker { get; init; }
        public bool InferenceSupported { get; init; }
        public bool WizardComplete { get; init; }
        public bool CliPresent { get; init; }
        public required string DataDirectory { get; init; }
    }

    private sealed class JobTicketDto
    {
        public string? Error { get; init; }
        public string? Detail { get; init; }
        public string? JobId { get; init; }
        public string? Command { get; init; }
        public string? State { get; init; }
        public string? ConfirmToken { get; init; }
        public string? ExpiresAt { get; init; }
    }
}
