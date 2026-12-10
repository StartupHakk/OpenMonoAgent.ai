using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using OpenMono.Config;
using OpenMono.Cli.Git;
using OpenMono.HostBridge;
using OpenMono.Llm;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Acp;






public static class AcpEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/discovery", GetDiscovery);
        // Workspace trust status: READ-ONLY by design. Code running inside the agent's
        // container can read its ACP token, so no ACP route may grant, change or revoke
        // trust. Trust is granted host-side only (the interactive start-up prompt on the host,
        // `openmono config trust grant`, or an editor's native confirmation that writes the
        // host's trust store). Do not add POST/PUT/PATCH/DELETE here.
        app.MapGet("/api/v1/workspace/trust", GetWorkspaceTrust);
        app.MapGet("/api/v1/sessions", GetSessions);
        app.MapPost("/api/v1/sessions", PostSession);
        app.MapGet("/api/v1/sessions/{id}", GetSession);
        app.MapGet("/api/v1/sessions/{id}/messages", GetMessages);
        app.MapPost("/api/v1/sessions/{id}/turn", PostTurn);
        app.MapPost("/api/v1/sessions/{id}/host", ToggleHost);
        app.MapPost("/api/v1/sessions/{id}/git", SetGit);
        app.MapPost("/api/v1/sessions/{id}/thinking", SetThinking);
        app.MapGet("/api/v1/git", GetGitProfiles);
        app.MapGet("/api/v1/git/ssh-keys", ListGitSshKeys);
        app.MapPost("/api/v1/git/profiles", CreateGitProfile);
        app.MapPut("/api/v1/git/profiles/{name}/default", SetDefaultGitProfile);
        app.MapDelete("/api/v1/git/profiles/{name}", DeleteGitProfile);
        app.MapDelete("/api/v1/sessions/{id}", DeleteSession);

        app.MapGet("/api/v1/sessions/{id}/diffs", GetDiffs);
        app.MapGet("/api/v1/sessions/{id}/diffs/{toolCallId}", GetDiff);
        app.MapPost("/api/v1/sessions/{id}/diffs/undo", UndoDiff);
        app.MapPost("/api/v1/sessions/{id}/diffs/redo", RedoDiff);

        // Backend (inference endpoint) management — session-scoped hot-swap.
        app.MapGet("/api/v1/backends", GetBackends);
        app.MapPost("/api/v1/backends", PostBackend);
        app.MapDelete("/api/v1/backends/{name}", DeleteBackend);
        app.MapPut("/api/v1/backends/{name}/default", SetDefaultBackend);
        app.MapPost("/api/v1/sessions/{id}/backend", SetSessionBackend);

        // Flat per-session model menu (backends × advertised models) for the
        // extension's model picker.
        app.MapGet("/api/v1/models", ListModels);

        // Plan history for the session (newest first) — extension side drawer /
        // TUI /plans hydrate from here after reload.
        app.MapGet("/api/v1/sessions/{id}/plans", GetPlansAsync);

        // Context checkpoint/compaction thresholds, readable and changeable while the agent runs.
        AcpContextThresholdEndpoints.Map(app);
    }



    private static IResult GetWorkspaceTrust(AppConfig config) => Results.Ok(WorkspaceTrustView.Build(config));

    private static IResult GetDiscovery(AcpLockFileWriter lockfile, AppConfig config)
    {
        var uptime = (int)(DateTime.UtcNow - Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds;
        return Results.Ok(new
        {
            version = "1.0.0",
            agent_id = lockfile.AgentId,
            host_workspace = lockfile.HostWorkspace,
            container_workspace = lockfile.ContainerWorkspace,
            status = "ready",
            uptime_seconds = uptime,
            project_trust = WorkspaceTrustView.Summary(config),
        });
    }



    private static IResult GetSessions(AcpSessionStore store)
    {
        var digests = store.List()
            .Select(s => new SessionDigestDto
            {
                SessionId = s.Id,
                Title = string.IsNullOrEmpty(s.Title) ? s.FirstMessage : s.Title,
                StartedAt = s.StartedAt.ToString("o"),
                LastActivityAt = s.LastActivityAt.ToString("o"),
                TurnCount = s.TurnCount,
                Model = s.Model,
                MessageCount = s.MessageCount,
                Summary = s.LatestSummary,
            })
            .ToList();
        return Results.Ok(new SessionsEnvelope { Sessions = digests });
    }



    private static async Task<IResult> PostSession(HttpContext ctx, AcpSessionStore store, AppConfig config, BackendRegistry registry)
    {
        CreateSessionBody? body = null;
        try
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var raw = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (!string.IsNullOrWhiteSpace(raw))
                body = JsonSerializer.Deserialize<CreateSessionBody>(raw, JsonDefaults);
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new { error = "invalid_json", detail = ex.Message });
        }

        // A new session with no explicit backend follows the registry default, so
        // "set default" in the extension actually changes what new sessions use. The
        // backend is fixed BEFORE the session is created and synced, so its model and
        // window come from that backend (not the process default endpoint) — also when
        // the backend cannot be probed (e.g. it rejects the key).
        var backendName = body?.Backend;
        if (string.IsNullOrWhiteSpace(backendName)
            && !registry.DefaultName.Equals(BackendRegistry.DefaultBackendName, StringComparison.OrdinalIgnoreCase))
            backendName = registry.DefaultName;

        var session = store.Create(body?.Model, config, backendName: backendName);
        await store.EnsureBackendSyncedAsync(session, ctx.RequestAborted);

        return Results.Ok(new
        {
            session_id = session.Id,
            model = session.Model,
            active_backend = session.State.ActiveBackend,
        });
    }



    private static async Task<IResult> GetPlansAsync(
        string id, AcpSessionStore store, AppConfig config, CancellationToken ct)
    {
        var session = store.TryGet(id);
        if (session is null) return Results.NotFound();
        var plans = await BuildPlanHistoryAsync(session, config, ct);
        return Results.Ok(plans
            .Select(p => new
            {
                id = p.Id,
                path = p.Path,
                created_at = p.CreatedAtUtc,
                decided_at = p.DecidedAtUtc,
                status = p.Status.ToString(),
                content = p.Content,
                implementation_summary = p.ImplementationSummary,
            }));
    }

    /// <summary>
    /// Session plan history: the in-memory/persisted records, or — for sessions that
    /// predate plan persistence (resumed after upgrade, so Meta.Plans is empty) —
    /// reconstructed from the plan files under {workspace}/.openmono/plans that name
    /// this session. The newest backfilled plan becomes Pending (so its decision card
    /// is re-offered and the plan can be resumed); older ones are Superseded. The
    /// backfilled records are folded into session state so a later decision on the
    /// re-offered card passes the runner's stale-plan guard.
    /// </summary>
    internal static async Task<List<PlanRecord>> BuildPlanHistoryAsync(
        AcpSession session, AppConfig config, CancellationToken ct)
    {
        if (session.State.Meta.Plans.Count > 0)
            return session.State.Meta.Plans
                .OrderByDescending(p => p.CreatedAtUtc)
                .ToList();
        var backfilled = await BackfillPlansFromDiskAsync(session, config.WorkingDirectory, ct);
        if (backfilled.Count > 0 && session.State.Meta.Plans.Count == 0)
        {
            session.State.Meta.Plans.AddRange(backfilled);
            var pending = backfilled.FirstOrDefault(p => p.Status == PlanStatus.Pending);
            if (pending is not null)
            {
                session.State.Meta.LastPlanId = pending.Id;
                session.State.Meta.LastPlanContent = pending.Content;
                session.State.Meta.LastPlanPath = pending.Path;
            }
        }
        return backfilled;
    }

    private static async Task<List<PlanRecord>> BackfillPlansFromDiskAsync(
        AcpSession session, string workingDirectory, CancellationToken ct)
    {
        var result = new List<PlanRecord>();
        try
        {
            var dir = Path.Combine(workingDirectory, ".openmono", "plans");
            if (!Directory.Exists(dir)) return result;
            foreach (var path in Directory.GetFiles(dir, "*-plan.md"))
            {
                string content;
                try { content = await File.ReadAllTextAsync(path, ct); }
                catch { continue; }
                if (content.IndexOf($"Session: {session.Id}", StringComparison.Ordinal) < 0)
                    continue;
                var stamp = Path.GetFileName(path); // 20261117-223959-plan.md
                DateTime.TryParseExact(
                    stamp.Length >= 15 ? stamp[..15] : stamp,
                    "yyyyMMdd-HHmmss", null,
                    System.Globalization.DateTimeStyles.None, out var created);
                result.Add(new PlanRecord
                {
                    Id = "disk_" + StableDiskPlanId(path),
                    Content = content,
                    Path = Path.GetRelativePath(workingDirectory, path),
                    CreatedAtUtc = created,
                    Status = PlanStatus.Superseded,
                });
            }
        }
        catch
        {
            // Backfill is best-effort: an unreadable plans dir never fails the endpoint.
        }
        var ordered = result
            .OrderByDescending(p => p.CreatedAtUtc)
            .ToList();
        // A resumed session that never answered the last plan left it undecided;
        // there is no decision marker on disk, so treat the newest plan as still
        // awaiting its choice. Older plans are history.
        if (ordered.Count > 0)
            ordered[0].Status = PlanStatus.Pending;
        return ordered;
    }

    /// <summary>Stable plan id for a disk file: string.GetHashCode is randomized per
    /// process (ids would change across restarts, breaking the stale-plan guard),
    /// and Math.Abs(int.MinValue) throws. First 12 hex chars of SHA-256 instead.</summary>
    private static string StableDiskPlanId(string path)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
        return Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }

    private static async Task<IResult> GetSession(string id, AcpSessionStore store, AppConfig config, CancellationToken ct)
    {
        var session = store.TryGet(id);
        if (session is null) return Results.NotFound();
        await store.EnsureBackendSyncedAsync(session, ct);
        Log.Info($"[OMA_MODE] GET session={id}: plan_mode={session.PlanMode} (frontend is pulling current mode)");
        var thinkingProfile = store.ResolveReasoning(session.Model, session.State.ActiveBackend);
        var thinkingLevel = session.State.Meta.ThinkingLevel ?? thinkingProfile.DefaultLevel;
        var thinkingEnabled = session.State.Meta.ThinkingLevel is null
            ? thinkingProfile.DefaultEnabled && thinkingProfile.DefaultLevel != "off"
            : session.State.Meta.ThinkingEnabled;
        // Heal the host pairing first (once per session per process) so the
        // first GET after a restart already reports the true state.
        await EnsureHostRestoredAsync(session, store, ct);
        // Report the LIVE truth: a read must never advertise a host mode the
        // agent cannot execute right now.
        var hostLive = session.State.Meta.HostEnabled
            && HostGatewayRegistry.Get(session.Id) is { IsPaired: true };
        return Results.Ok(new
        {
            session_id = session.Id,
            model = session.Model,
            active_backend = session.State.ActiveBackend,
            context_window = session.State.ContextSizeOr(session.State.Meta.PersistedContextSize ?? config.Llm.ContextSize),
            git_profile = GitProfileSelection.Resolve(config.Git, session.State).ProfileName,
            started_at = session.StartedAt.ToString("o"),
            turn_count = session.TurnCount,
            plan_mode = session.PlanMode,
            host_enabled = hostLive,
            thinking_level = thinkingLevel,
            thinking_enabled = thinkingEnabled,
            thinking_levels = thinkingProfile.Levels,
            thinking_description = thinkingProfile.Kind != ReasoningKind.None ? ThinkingLevels.Describe(thinkingLevel) : "",
            thinking_source = store.ResolvedServerReasoning(session.Model, session.State.ActiveBackend)?.EffortSource ?? (thinkingProfile.Probed ? "probe" : "unprobed"),
            // true / false as reported by the server (/props modalities.vision); null = unknown.
            vision = store.ResolvedVision(session.Model, session.State.ActiveBackend),
            // Live window when this process resolved one, otherwise the window the session
            // last ran with (from its header); null when neither is known.
            context_size = session.State.EffectiveContext?.Size ?? session.State.Meta.PersistedContextSize,
            context_size_source = session.State.EffectiveContext is { } eff
                ? OpenMono.Utils.ContextResolver.SourceName(eff.Source)
                : session.State.Meta.PersistedContextSizeSource,
        });
    }



    private static IResult GetMessages(string id, AcpSessionStore store, int? limit = null, int? before = null)
    {
        var session = store.TryGet(id);
        if (session is null) return Results.NotFound();
        var projected = ProjectMessages(session.Messages);
        // Windowed history (paged "load earlier"): `before` is an exclusive upper
        // bound on PROJECTED indexes, `limit` the page size. No params = full
        // history, exactly the legacy contract older clients expect.
        var hasPaging = limit is > 0 || before is not null;
        if (!hasPaging)
            return Results.Ok(new MessagesEnvelope { Messages = projected });
        var end = before is >= 0 && before <= projected.Count ? before.Value : projected.Count;
        var start = limit is > 0 ? Math.Max(0, end - limit.Value) : 0;
        return Results.Ok(new MessagesEnvelope
        {
            Messages = projected.GetRange(start, end - start),
            HasMore = start > 0,
            Start = start,
        });
    }



    /// <summary>
    /// Host-mode toggle for a sandbox session (<c>{"action":"on"|"off"}</c>).
    /// The editor/extension equivalent of the TUI's <c>/host on|off</c>: on
    /// pairs with the host daemon and injects the standing orders, off revokes
    /// the pairing and strips them. Wire contract: 200 with
    /// <c>{ ok, host_enabled, run_as?, sudo?, error? }</c>; 404 unknown session;
    /// 400 malformed body or unknown action. Pairing failures are NOT 4xx —
    /// they come back as <c>ok:false</c> with a human-readable <c>error</c>
    /// so the client can render guidance (start the daemon, check the secret).
    /// </summary>
    private static async Task<IResult> ToggleHost(
        HttpContext ctx,
        string id,
        AcpSessionStore store,
        CancellationToken ct)
    {
        var session = store.TryGet(id);
        if (session is null) return Results.NotFound();

        string action;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            action = doc.RootElement.TryGetProperty("action", out var aEl) ? aEl.GetString() ?? "" : "";
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new { error = "invalid_json", detail = ex.Message });
        }

        action = action.Trim().ToLowerInvariant();
        if (action is not ("on" or "off"))
            return Results.BadRequest(new { error = "invalid_action", detail = "action must be \"on\" or \"off\"" });

        // Toggling while a turn streams must not yank the standing orders out
        // from under the model or unpair a gateway mid-exec — park the request;
        // PostTurn's finally applies it when the turn ends.
        if (!session.TurnLock.Wait(0))
        {
            session.PendingHostAction = action;
            var stillLive = session.State.Meta.HostEnabled
                && HostGatewayRegistry.Get(session.Id) is { IsPaired: true };
            Log.Info($"[HOSTGATEWAY] session {session.Id}: host '{action}' requested mid-turn — queued for end of turn");
            return Results.Ok(new { ok = true, queued = true, host_enabled = stillLive, pending_action = action });
        }
        try
        {
            var (ok2, hostEnabled2, runAs2, sudo2, error2) =
                await ApplyHostActionAsync(session, store, action, ct);
            if (ok2 is null)
                return Results.Ok(new { ok = false, host_enabled = hostEnabled2, error = error2 ?? "pairing failed" });
            return Results.Ok(new
            {
                ok = true,
                host_enabled = hostEnabled2,
                queued = false,
                run_as = runAs2,
                sudo = sudo2?.ToLowerInvariant(),
            });
        }
        finally
        {
            session.TurnLock.Release();
        }
    }

    /// <summary>
    /// Performs the actual host on/off for a session. The caller must hold the
    /// session's TurnLock (or have verified no turn is active) so pairing state
    /// cannot change while a turn executes. Returns (ok, host_enabled, run_as,
    /// sudo, error); ok=null means pairing failed with a readable error.
    /// </summary>
    private static async Task<(bool? Ok, bool HostEnabled, string? RunAs, string? Sudo, string? Error)>
        ApplyHostActionAsync(AcpSession session, AcpSessionStore store, string action, CancellationToken ct)
    {
        if (action == "on")
        {
            var gateway = HostGatewayRegistry.Get(session.Id);
            if (gateway is { IsPaired: true } && !await gateway.IsPairingLiveAsync(ct))
            {
                // Stale token (daemon restarted): the local flag says ON but
                // the daemon would reject every exec. Drop it and re-pair
                // below instead of no-opping on the dead pairing.
                HostGatewayRegistry.Unregister(session.Id);
                gateway.Dispose();
                gateway = null;
            }
            if (gateway is not { IsPaired: true })
            {
                var (paired, error) = await HostGatewayBootstrap.TryPairAsync(session.State, ct);
                if (paired is null)
                    return (null, false, null, null, error ?? "pairing failed");
                gateway = paired;
            }

            session.State.Meta.HostEnabled = true;
            store.Save(session);
            return (true, true, gateway.RunAs, gateway.Sudo.ToString(), null);
        }

        // off: idempotent — an unpaired session is already sandboxed.
        var existing = HostGatewayRegistry.Get(session.Id);
        if (existing is { IsPaired: true })
        {
            await existing.UnpairAsync(ct);
            HostGatewayRegistry.Unregister(session.Id);
            existing.Dispose();
        }
        session.State.Meta.HostEnabled = false;
        store.Save(session);
        return (true, false, null, null, null);
    }

    /// <summary>
    /// Host-state heal across restarts: Meta.HostEnabled persists in the session
    /// file but the live pairing lives only in this process's registry. A session
    /// resumed in a fresh agent process claims host ON while nothing is paired,
    /// so HostExec would be offered yet fail every exec. Re-pair it (only with a
    /// credential — never enter the interactive approval request mode unattended);
    /// if that's impossible, flip the flag OFF so the UI never advertises a host
    /// mode the agent cannot actually execute.
    /// Runs once per session per process, and again whenever the flag says ON
    /// but the pairing is gone (daemon restarted). Every flag change is
    /// broadcast as a host state_changed event, the same notification an
    /// explicit toggle raises.
    /// Returns the live host state. The caller must hold the session's TurnLock
    /// (or pass lockHeld:true); otherwise the lock is taken non-blockingly and a
    /// turn in flight makes the heal a no-op.
    /// </summary>
    internal static async Task<bool> EnsureHostRestoredAsync(
        AcpSession session,
        AcpSessionStore store,
        CancellationToken ct,
        Func<SessionState, CancellationToken, Task<HostGateway?>>? pair = null,
        bool lockHeld = false)
    {
        bool tookLock = false;
        if (!lockHeld)
        {
            tookLock = session.TurnLock.Wait(0);
            if (!tookLock)
                return session.State.Meta.HostEnabled
                    && HostGatewayRegistry.Get(session.Id) is { IsPaired: true };
        }
        try
        {
            var paired = HostGatewayRegistry.Get(session.Id) is { IsPaired: true };
            if (!session.State.Meta.HostEnabled)
                return paired;
            if (paired)
            {
                session.HostResumeChecked = true;
                return true;
            }
            if (session.HostResumeChecked)
                return false;
            session.HostResumeChecked = true;

            var gateway = await (pair ?? DefaultPairAsync)(session.State, ct);
            if (gateway is not null)
            {
                Log.Info($"[HOSTGATEWAY] resumed session {session.Id}: re-paired host gateway at {gateway.BaseUrl} run_as={gateway.RunAs}");
                session.State.Meta.HostEnabled = true;
                store.Save(session);
                store.RaiseHostStateChanged(session, true);
                return true;
            }

            Log.Warn($"[HOSTGATEWAY] resumed session {session.Id}: cannot re-pair host daemon (no credential or daemon down) — host mode turned OFF");
            session.State.Meta.HostEnabled = false;
            store.Save(session);
            store.RaiseHostStateChanged(session, false);
            return false;
        }
        finally
        {
            if (tookLock)
                session.TurnLock.Release();
        }
    }

    private static async Task<HostGateway?> DefaultPairAsync(SessionState state, CancellationToken ct) =>
        HostGatewayBootstrap.HasCredential()
            ? (await HostGatewayBootstrap.TryPairAsync(state, ct)).Gateway
            : null;

    /// <summary>
    /// Hot-swaps the git auth profile for a sandbox session (<c>{"profile":"&lt;name&gt;" | null}</c>).
    /// The editor/extension equivalent of the TUI's <c>/git &lt;name&gt;</c>: the named profile's
    /// credentials are layered onto every Bash child that session spawns afterwards
    /// (per-session, so concurrent ACP sessions never share a git identity), and
    /// <c>null</c> restores legacy host pass-through. Wire contract: 200 with
    /// <c>{ ok, git_profile, error? }</c>; 404 unknown session; 400 malformed body.
    /// An unknown profile name is NOT 4xx — it comes back as <c>ok:false</c> with a
    /// readable <c>error</c>, matching the /host endpoint's guidance style.
    /// </summary>
    private static async Task<IResult> SetGit(
        HttpContext ctx,
        string id,
        AcpSessionStore store,
        AppConfig config,
        CancellationToken ct)
    {
        var session = store.TryGet(id);
        if (session is null) return Results.NotFound();

        string? profileName = null;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            profileName = doc.RootElement.TryGetProperty("profile", out var pEl) ? pEl.GetString() : null;
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new { error = "invalid_json", detail = ex.Message });
        }

        if (string.IsNullOrWhiteSpace(profileName)) profileName = null;

        string? error = null;
        if (profileName is not null)
        {
            if (!config.Git.Profiles.TryGetValue(profileName, out var prof))
                error = $"git profile '{profileName}' not found (known: {string.Join(", ", config.Git.Profiles.Keys)})";
            else if (string.IsNullOrWhiteSpace(prof.Type) || (prof.Type != "ssh" && prof.Type != "https"))
                error = $"git profile '{profileName}' has invalid type '{prof.Type ?? ""}' (expected 'ssh' or 'https')";
        }

        if (error is not null)
            return Results.Ok(new { ok = false, git_profile = (string?)null, error });

        await (session.Settings ?? AcpSettings(session, store))
            .SetGitProfileAsync(profileName, touched: true, ct);
        Log.Info($"[OMA_MODE] git auth: session={id} profile={profileName ?? "(host pass-through)"}");
        return Results.Ok(new { ok = true, git_profile = (string?)profileName });
    }

    /// <summary>The session's settings pipeline (normally pre-attached by the store).</summary>
    internal static OpenMono.Session.SessionSettings AcpSettings(AcpSession session, AcpSessionStore store)
        => session.Settings ??= OpenMono.Session.SessionSettings.Attach(
            session.State, "acp", persist: _ => Task.Run(() => store.Save(session)),
            reasoningProfile: () => store.ResolveReasoning(session.State.Model, session.State.ActiveBackend));

    /// <summary>
    /// Lists the configured git auth profiles for the extension's git config page.
    /// Never exposes secret material: token values, token env-var <em>names</em>, and
    /// ssh key paths are all omitted — only the display fields the picker needs.
    /// Wire contract: 200 with <c>{ profiles: [{ name, type, host?, user?, email?,
    /// has_credential }], default }</c>.
    /// </summary>
    private static IResult GetGitProfiles(AppConfig config)
    {
        // Safe point: pick up preferences.json edits made by another process.
        UserPreferences.RefreshIfChanged(config);
        var list = config.Git.Profiles
            .Select(kv =>
            {
                var p = kv.Value;
                var hasCred = p.Type == "ssh"
                    ? !string.IsNullOrWhiteSpace(p.SshKey)
                    : !string.IsNullOrWhiteSpace(p.Token) || !string.IsNullOrWhiteSpace(p.TokenEnv);
                return new
                {
                    name = kv.Key,
                    // Friendly label; falls back to the derived id for pre-existing
                    // profiles that predate the label field, so nothing renders blank.
                    label = string.IsNullOrWhiteSpace(p.Label) ? kv.Key : p.Label,
                    type = p.Type,
                    host = p.Type == "https" ? p.Host : null,
                    user = p.User,
                    email = p.Email,
                    has_credential = hasCred,
                };
            })
            .OrderBy(p => p.label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Results.Ok(new { profiles = list, @default = config.Git.Default });
    }

    /// <summary>
    /// Lists private-key candidates under <c>~/.ssh</c> so the extension's add-profile
    /// form can offer a dropdown instead of a free-text path. Same filter as the TUI
    /// wizard (<see cref="GitProfileValidator.ListSshKeys"/>). Key <em>paths</em> are not
    /// secret (the directory is mounted read-only into the container); key contents never
    /// leave the filesystem. Wire contract: 200 with <c>{ keys: ["~/.ssh/&lt;name&gt;"] }</c>.
    /// </summary>
    private static IResult ListGitSshKeys()
        => Results.Ok(new { keys = GitProfileValidator.ListSshKeys() });

    /// <summary>
    /// Creates or edits a git auth profile from the extension's git panel —
    /// the ACP equivalent of the TUI <c>/git add</c> wizard. Persists through the
    /// same <see cref="ConfigStore.UpsertGitProfile"/> path, so the extension and the
    /// TUI share one source of truth (<c>settings.json</c>). Secret-free by design:
    /// SSH profiles store only a key path under <c>~/.ssh</c> (already mounted
    /// read-only into the container); HTTPS profiles store only the host + identity
    /// — never a token (the PAT is entered masked at run time, see the roadmap).
    ///
    /// Edit mode is signalled by a non-empty <c>id</c>: the storage id is fixed to it
    /// (a rename changes only the label, never the id — ids key the container mount and
    /// the <c>git-profiles/&lt;id&gt;/</c> key dir, so churning them would orphan both),
    /// and an omitted <c>ssh_key</c> / https <c>host</c> keeps what is already stored so
    /// an edit never has to re-pick the key file. Create mode keeps rejecting an
    /// existing id as a duplicate.
    /// Wire contract: 200 with <c>{ ok, name, label, error? }</c>; validation failures come
    /// back as <c>ok:false</c> with a readable <c>error</c> (matching the /git and
    /// /host guidance style rather than 4xx). Never echoes secret material.
    /// </summary>
    private static async Task<IResult> CreateGitProfile(
        HttpContext ctx,
        AppConfig config,
        CancellationToken ct)
    {
        CreateGitProfileBody? body;
        try
        {
            body = await ctx.Request.ReadFromJsonAsync<CreateGitProfileBody>(
                cancellationToken: ct);
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new { error = "invalid_json", detail = ex.Message });
        }

        if (body is null)
            return Results.BadRequest(new { error = "empty_body" });

        // The body "name" is now the user's friendly label (spaces allowed). The
        // storage id is derived from it by slug so the user never sees or types an id;
        // labels that slug-collide are treated as duplicates (see below). On an edit the
        // caller sends the id it is editing, so the id is fixed and only the label moves.
        var label = (body.Name ?? "").Trim();
        var editingId = (body.Id ?? "").Trim();
        var editing = editingId.Length > 0;
        var derivedId = GitProfileValidator.DeriveId(label);
        var name = editing ? editingId : derivedId;
        var type = (body.Type ?? "").Trim().ToLowerInvariant();
        var host = (body.Host ?? "").Trim();

        GitProfile? existing = null;
        string? error = null;
        // type is validated for creates AND edits: the previous chain put this
        // check behind `else if (editing)`, so an edit carrying a bogus type
        // wrote a corrupt profile into settings.json.
        if (type != "ssh" && type != "https")
            error = "type must be 'ssh' or 'https'";
        else if (!GitProfileValidator.IsValidLabel(label))
            error = "profile name needs at least one letter or number (max 64 chars)";
        else if (name.Length == 0)
            error = "profile name needs letters or numbers to identify it";
        else if (!GitProfileValidator.IsValidName(name))
            error = "profile name is too complex to identify — keep it under 33 letters/numbers";
        else if (editing)
        {
            if (!config.Git.Profiles.TryGetValue(editingId, out existing))
                error = $"no profile named \"{label}\" to edit";
            // Renaming onto another profile's id is a duplicate; renaming in place is not.
            else if (derivedId != editingId && config.Git.Profiles.ContainsKey(derivedId))
                error = $"a profile named \"{label}\" already exists";
        }
        else if (config.Git.Profiles.ContainsKey(name))
            error = $"a profile named \"{label}\" already exists";

        GitProfile? profile = null;
        if (error is null)
        {
            profile = new GitProfile { Label = label, Type = type, User = Trim(body.User), Email = Trim(body.Email) };

            if (type == "ssh")
            {
                var keyInput = (body.SshKey ?? "").Trim();
                if (keyInput.Length == 0 && existing is not null &&
                    string.Equals(existing.Type, "ssh", StringComparison.OrdinalIgnoreCase))
                {
                    // No new key picked on an ssh→ssh edit: keep the stored path. The UI
                    // never receives key paths, so it cannot resupply one on every edit.
                    profile.SshKey = existing.SshKey;
                }
                else
                {
                    var (normalized, keyError) = GitProfileValidator.NormalizeSshKey(keyInput);
                    if (normalized is null)
                        error = keyError;
                    else
                    {
                        profile.SshKey = normalized;
                        // A key passphrase is never stored. When the key is protected it is
                        // collected at use-time via the protected secret channel (mirrors
                        // sudo 'ask'), so this endpoint never sees or persists one.
                    }
                }
            }
            else // https — never stores a token; host defaults to github.com
            {
                if (host.Length == 0 && existing is not null &&
                    string.Equals(existing.Type, "https", StringComparison.OrdinalIgnoreCase))
                    host = existing.Host ?? GitProfileValidator.DefaultHost;
                else if (host.Length == 0)
                    host = GitProfileValidator.DefaultHost;
                if (!GitProfileValidator.IsValidHost(host))
                    error = "enter a plain hostname, e.g. github.com or gitlab.example.com";
                else
                    profile.Host = host;
            }
        }

        if (error is not null)
            return Results.Ok(new { ok = false, name = (string?)null, label = (string?)null, error });

        try
        {
            ConfigStore.UpsertGitProfile(config, name, profile!);
            if (body.SetDefault)
                ConfigStore.SetDefaultGitProfile(config, name);
        }
        catch (Exception ex)
        {
            return Results.Ok(new { ok = false, name = (string?)null, label = (string?)null, error = $"could not save preferences.json: {ex.Message}{ConfigStore.WriteFailureHint(ex)}" });
        }

        // Reflect in the live config so the picker + /git list update without a restart.
        config.Git.Profiles[name] = profile!;
        if (body.SetDefault)
            config.Git.Default = name;

        Log.Info($"git auth: profile '{name}' (\"{label}\", {type}) {(editing ? "updated" : "created")} via ACP");
        return Results.Ok(new { ok = true, name, label, error = (string?)null });
    }

    /// <summary>
    /// Points <c>git.default</c> (the profile new sessions/containers start with) at
    /// <paramref name="name"/> — the extension git panel's "Set default" button, so the
    /// default is changeable after create instead of only via the add-form checkbox.
    /// Guidance-style contract like the other /git routes: 200 with <c>{ ok, default, error? }</c>.
    /// </summary>
    private static IResult SetDefaultGitProfile(string name, AppConfig config)
    {
        if (!GitProfileValidator.IsValidName(name) || !config.Git.Profiles.ContainsKey(name))
            return Results.Ok(new { ok = false, @default = config.Git.Default, error = $"git profile '{name}' not found" });

        try
        {
            ConfigStore.SetDefaultGitProfile(config, name);
        }
        catch (Exception ex)
        {
            return Results.Ok(new { ok = false, @default = config.Git.Default, error = $"could not save preferences.json: {ex.Message}{ConfigStore.WriteFailureHint(ex)}" });
        }

        config.Git.Default = name;
        Log.Info($"git auth: default profile → '{name}' via ACP");
        return Results.Ok(new { ok = true, @default = name, error = (string?)null });
    }

    /// <summary>
    /// Removes a git auth profile (the extension git panel's ✕). Refuses while a live
    /// session references it — a running session must never be left pointing at a ghost
    /// profile. <see cref="ConfigStore.RemoveGitProfile"/> also drops <c>git.default</c>
    /// when it named this profile. Guidance-style contract: 200 with <c>{ ok, error? }</c>.
    /// </summary>
    private static IResult DeleteGitProfile(string name, AppConfig config, AcpSessionStore store)
    {
        if (!GitProfileValidator.IsValidName(name) || !config.Git.Profiles.ContainsKey(name))
            return Results.Ok(new { ok = false, error = $"git profile '{name}' not found" });

        var inUse = store.LiveGitProfileNames()
            .Any(p => string.Equals(p, name, StringComparison.Ordinal));
        if (inUse)
            return Results.Ok(new { ok = false, error = "an active session is using this profile — switch that session to another profile first" });

        try
        {
            ConfigStore.RemoveGitProfile(config, name);
        }
        catch (Exception ex)
        {
            return Results.Ok(new { ok = false, error = $"could not save preferences.json: {ex.Message}{ConfigStore.WriteFailureHint(ex)}" });
        }

        config.Git.Profiles.TryRemove(name, out _);
        if (string.Equals(config.Git.Default, name, StringComparison.Ordinal))
            config.Git.Default = null;

        Log.Info($"git auth: profile '{name}' removed via ACP");
        return Results.Ok(new { ok = true, error = (string?)null });
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();



    private static async Task PostTurn(
        HttpContext ctx,
        string id,
        AcpSessionStore store,
        AcpTurnRunnerFactory runners)
    {
        var session = store.TryGet(id);
        if (session is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // Align context window + model with the backend the session runs on
        // before the conversation loop is built.
        await store.EnsureBackendSyncedAsync(session, ctx.RequestAborted);

        // Parse the body before taking the turn lock: an abort must cancel the
        // in-flight turn without needing the lock (the lock is held by the turn
        // it is trying to stop, so requiring it would deadlock into 409).
        JsonDocument body;
        try
        {
            body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
        }
        catch (JsonException ex)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsJsonAsync(new { error = "invalid_json", detail = ex.Message }, ctx.RequestAborted);
            return;
        }

        using (body)
        {
            var root = body.RootElement;

            if (root.TryGetProperty("abort", out var abortEl) && abortEl.GetBoolean())
            {
                // Reusable turn-wide stop: cancels the registered turn CTS (LLM
                // stream + tool execution) and drops pending pauses. Works even
                // while a turn holds TurnLock.
                session.CancelTurn();
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                session.LastActivityAt = DateTime.UtcNow;
                // No store.Save here: the active turn still holds TurnLock and is
                // appending to session.Messages — saving now races it
                // ("Collection was modified"). The turn's own finally saves.
                return;
            }

            // Acquire the turn lock exactly once. A plan/build toggle must not
            // be refused mid-turn: applying it now would change the mode
            // banner under the streaming model and append the SwitchedTo*
            // notice to a Messages list the active turn is still writing to,
            // so a failed acquisition parks it (mirror of the PendingHostAction
            // pattern applied in this method's finally). The parked answer
            // carries the CURRENT (unchanged) mode plus queued:true so the UI
            // shows a pending pill instead of lying about the flip already
            // having happened. A failed acquisition for any other body keeps
            // the original 409 session_busy contract.
            if (!await session.TurnLock.WaitAsync(0, ctx.RequestAborted))
            {
                if (root.TryGetProperty("mode", out var queuedModeEl))
                {
                    session.PendingModeAction = queuedModeEl.GetString() ?? "";
                    Log.Info($"[OMA_MODE] TOGGLE session={id}: requested '{session.PendingModeAction}' mid-turn — queued for end of turn");
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        mode = session.PlanMode ? "plan" : "build",
                        queued = true,
                    }, ctx.RequestAborted);
                    return;
                }

                ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                await ctx.Response.WriteAsJsonAsync(new { error = "session_busy" }, ctx.RequestAborted);
                return;
            }

            // Everything after the lock is acquired runs inside the try so the
            // finally releases TurnLock even when the setup or the host heal
            // below throws (a client disconnect here used to wedge the session
            // in 409 session_busy until restart).
            // Tracks that THIS request's response became an SSE stream; the
            // finally's mode_changed push must never touch a JSON response.
            var sseStarted = false;
            void StartTurnSse() { StartSseResponse(ctx); sseStarted = true; }
            try
            {
                // Turn-wide CTS: linked to the SSE disconnect so a dropped connection
                // aborts the turn, and registered on the session so abort:true /
                // session delete can cancel it from outside the lock.
                using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                session.RegisterTurn(turnCts);
                var ct = turnCts.Token;

                // Host-state heal across restarts (see EnsureHostRestoredAsync).
                // PostTurn holds TurnLock here, so the heal runs without re-taking it.
                await EnsureHostRestoredAsync(session, store, ct, lockHeld: true);

                if (root.TryGetProperty("message", out var msgEl))
                {
                    var messageText = msgEl.GetString() ?? "";

                    // Parse the optional attachments array (sent by the VS Code extension
                    // when the user pastes/drops an image). Each attachment is
                    // { kind: "image", mime, data: <base64, no data: prefix>, name? }.
                    IReadOnlyList<ContentPart>? imageParts = null;
                    if (root.TryGetProperty("attachments", out var attEl) && attEl.ValueKind == JsonValueKind.Array)
                    {
                        var parts = new List<ContentPart>();
                        using var attArr = attEl.EnumerateArray();
                        foreach (var att in attArr)
                        {
                            if (att.TryGetProperty("kind", out var kindEl) && kindEl.GetString() == "image" &&
                                att.TryGetProperty("mime", out var mimeEl) &&
                                att.TryGetProperty("data", out var dataEl))
                            {
                                var mime = mimeEl.GetString() ?? "";
                                if (mime is "image/png" or "image/jpeg")
                                    parts.Add(new ImagePart($"data:{mime};base64,{dataEl.GetString()}"));
                            }
                        }
                        if (parts.Count > 0)
                            imageParts = parts;
                    }

                    StartTurnSse();
                    var runner = runners.Create(session, new SseWriter(ctx.Response.Body, ctx.RequestAborted));
                    if (imageParts is not null)
                        await runner.RunUserMessageAsync(messageText, imageParts, ct);
                    else
                        await runner.RunUserMessageAsync(messageText, ct);
                }
                else if (root.TryGetProperty("permission", out var permEl))
                {
                    StartTurnSse();
                    var runner = runners.Create(session, new SseWriter(ctx.Response.Body, ctx.RequestAborted));
                    await runner.ResumeWithPermissionAsync(permEl, ct);
                }
                else if (root.TryGetProperty("user_input", out var uinEl))
                {
                    StartTurnSse();
                    var runner = runners.Create(session, new SseWriter(ctx.Response.Body, ctx.RequestAborted));
                    await runner.ResumeWithUserInputAsync(uinEl, ct);
                }
                else if (root.TryGetProperty("secret", out var secEl))
                {
                    StartTurnSse();
                    var runner = runners.Create(session, new SseWriter(ctx.Response.Body, ctx.RequestAborted));
                    await runner.ResumeWithSecretAsync(secEl, ct);
                }
                else if (root.TryGetProperty("playbookPermission", out var pbkEl))
                {
                    StartTurnSse();
                    var runner = runners.Create(session, new SseWriter(ctx.Response.Body, ctx.RequestAborted));
                    await runner.ResumeWithPlaybookApprovalAsync(pbkEl, ct);
                }
                else if (root.TryGetProperty("plan_decision", out var pdEl))
                {
                    // Two shapes: legacy bare string (applies to the newest pending plan)
                    // or { id, decision } keyed to a specific plan card.
                    var (pdDecision, pdPlanId) = pdEl.ValueKind == JsonValueKind.Object
                        ? (pdEl.TryGetProperty("decision", out var dEl) ? dEl.GetString() ?? "keep" : "keep",
                           pdEl.TryGetProperty("id", out var iEl) ? iEl.GetString() : null)
                        : (pdEl.GetString() ?? "keep", (string?)null);
                    StartTurnSse();
                    var runner = runners.Create(session, new SseWriter(ctx.Response.Body, ctx.RequestAborted));
                    await runner.ResumeWithPlanDecisionAsync(pdDecision, pdPlanId, ct);
                }
                else if (root.TryGetProperty("toggle_mode", out var tmEl))
                {
                    StartTurnSse();
                    var runner = runners.Create(session, new SseWriter(ctx.Response.Body, ctx.RequestAborted));
                    await runner.ResumeWithToggleModeAsync(tmEl, ct);
                }
                else if (root.TryGetProperty("mode", out var modeEl))
                {
                    // Idle path: the lock is ours, so apply immediately. The
                    // mid-turn case never reaches here — it parked above and
                    // was applied in a previous turn's finally.
                    var mode = modeEl.GetString() ?? "";
                    var isPlanMode = mode.Equals("plan", StringComparison.OrdinalIgnoreCase);
                    var wasPlanMode = session.PlanMode;
                    session.PlanMode = isPlanMode;
                    Log.Info($"[OMA_MODE] TOGGLE session={id}: PlanMode {wasPlanMode} → {isPlanMode} (frontend requested '{mode}')");
                    // On an actual change, drop a one-time notice into the conversation so the
                    // agent's next turn registers the switch (not just the static per-turn banner).
                    if (wasPlanMode != isPlanMode)
                        session.Messages.Add(new OpenMono.Session.Message
                        {
                            Role = OpenMono.Session.MessageRole.User,
                            Content = isPlanMode ? ModeInstructions.SwitchedToPlan : ModeInstructions.SwitchedToBuild,
                        });
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    await ctx.Response.WriteAsJsonAsync(new { mode = isPlanMode ? "plan" : "build" }, ctx.RequestAborted);
                }
                else
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await ctx.Response.WriteAsJsonAsync(
                        new
                        {
                            error = "invalid_body",
                            detail = "body must contain `message` (optionally with `attachments`), `permission`, `playbookPermission`, `user_input`, `mode`, or `abort:true`",
                        },
                        ctx.RequestAborted);
                }
            }
            catch (InvalidOperationException ex)
            {
                if (ctx.Response.HasStarted)
                {
                    var writer = new SseWriter(ctx.Response.Body, ctx.RequestAborted);
                    await writer.WriteEventAsync("error", new { message = ex.Message });
                }
                else
                {
                    // Headers may have been set for SSE but no bytes ever went
                    // on the wire (HasStarted false) — the 400 JSON below becomes
                    // the whole response. Clear sseStarted so the finally's
                    // mode_changed push can't append an SSE frame to a JSON body.
                    sseStarted = false;
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await ctx.Response.WriteAsJsonAsync(new { error = "resume_error", detail = ex.Message }, ctx.RequestAborted);
                }
            }
            finally
            {
                // Release MUST happen even if the queued host action or the save
                // throws — otherwise the session is stuck in 409 session_busy
                // until a server restart.
                try
                {
                    session.ClearTurn();
                    // A host toggle parked mid-turn is applied now — the model is no
                    // longer streaming and the old pairing has no in-flight exec.
                    var pending = session.PendingHostAction;
                    session.PendingHostAction = null;
                    if (pending is not null)
                    {
                        Log.Info($"[HOSTGATEWAY] session {session.Id}: applying queued host '{pending}' at end of turn");
                        var (pOk, pEnabled, _, _, pErr) = await ApplyHostActionAsync(session, store, pending, CancellationToken.None);
                        if (pOk is null)
                            Log.Warn($"[HOSTGATEWAY] session {session.Id}: queued host '{pending}' failed — {pErr}");
                        // No SSE push: this turn's stream is ending anyway — the
                        // extension re-reads GET /sessions/{id} after done, which
                        // now reports the live host state.
                    }
                    // A mode toggle parked mid-turn that was NEVER applied at a
                    // tool-call seam (e.g. the turn made no tool calls, so there
                    // was no seam) lands here as the fallback. The conversation
                    // loop pops the same toggle at the seam when one exists, so
                    // Pop makes whichever site runs first the only one to apply
                    // it — no double-flip, no duplicate SwitchedTo* notice.
                    var pendingMode = session.PopPendingModeAction();
                    if (!string.IsNullOrEmpty(pendingMode))
                    {
                        var isPlan = pendingMode.Equals("plan", StringComparison.OrdinalIgnoreCase);
                        if (session.PlanMode != isPlan)
                        {
                            session.PlanMode = isPlan;
                            session.Messages.Add(new OpenMono.Session.Message
                            {
                                Role = OpenMono.Session.MessageRole.User,
                                Content = isPlan ? ModeInstructions.SwitchedToPlan : ModeInstructions.SwitchedToBuild,
                            });
                            Log.Info($"[OMA_MODE] session {session.Id}: applied queued mode '{pendingMode}' at end of turn");
                            // Push the flip on the turn's own response: the runner
                            // already wrote `done` but the handler hasn't returned,
                            // so the body stream is still open. The extension keeps
                            // reading past `done` until close, so it clears its
                            // pending pill the instant the mode is actually
                            // registered instead of waiting on a post-done poll.
                            // sseStarted (not HasStarted alone): the response must
                            // be the SSE stream THIS request opened, and bytes must
                            // have actually gone on the wire (a parked toggle can be
                            // popped while an error path is writing a plain JSON
                            // body — HasStarted would then append this SSE frame
                            // onto that JSON body).
                            if (sseStarted && ctx.Response.HasStarted)
                            {
                                try
                                {
                                    var w = new SseWriter(ctx.Response.Body, ctx.RequestAborted);
                                    await w.WriteEventAsync("mode_changed", new { mode = isPlan ? "plan" : "build" });
                                }
                                catch (Exception ex)
                                {
                                    Log.Warn($"[OMA_MODE] session {session.Id}: mode_changed push failed — {ex.Message}");
                                }
                            }
                        }
                        // Belt-and-braces for push-averse clients: they re-read
                        // GET /sessions/{id} after done, which reports plan_mode.
                    }
                    session.LastActivityAt = DateTime.UtcNow;
                    store.Save(session);
                }
                finally
                {
                    session.TurnLock.Release();
                }
            }
        }
    }



    private static IResult DeleteSession(string id, AcpSessionStore store)
    {
        var session = store.TryGet(id);
        if (session is null) return Results.NoContent();
        session.CancelTurn();
        // Wipe any use-time SSH passphrase held in memory for this session — session
        // end is a hard wipe boundary; nothing secret outlives the session.
        OpenMono.Cli.Git.SessionSecretRegistry.ClearSession(id);
        store.Delete(id);
        return Results.NoContent();
    }

    // ---- Per-session file diffs (staged under <DataDirectory>/sessions/<id>/diffs/) ----
    // The extension renders these in an in-memory diff provider; it never opens file://
    // paths into the user's repo. before = original project file, after = agent's change.

    private static IResult GetDiffs(string id, AcpSessionStore store)
    {
        if (store.TryGet(id) is null) return Results.NotFound();
        var stager = store.GetDiffStager(id);
        return Results.Ok(new DiffsEnvelope { Diffs = stager.List().Select(ToDiffDto).ToList() });
    }

    private static IResult GetDiff(string id, string toolCallId, AcpSessionStore store)
    {
        if (store.TryGet(id) is null) return Results.NotFound();
        var stager = store.GetDiffStager(id);
        var rec = stager.Get(toolCallId);
        if (rec is null) return Results.NotFound();
        var content = stager.GetContent(toolCallId);
        return Results.Ok(new
        {
            tool_call_id = toolCallId,
            file_path = rec.FilePath,
            is_creation = rec.IsCreation,
            status = rec.Status,
            before = content?.Before,
            after = content?.After,
        });
    }

    private static IResult UndoDiff(string id, AcpSessionStore store)
    {
        if (store.TryGet(id) is null) return Results.NotFound();
        var path = store.GetDiffStager(id).Undo();
        return Results.Ok(new { ok = path is not null, file_path = path ?? "" });
    }

    private static IResult RedoDiff(string id, AcpSessionStore store)
    {
        if (store.TryGet(id) is null) return Results.NotFound();
        var path = store.GetDiffStager(id).Redo();
        return Results.Ok(new { ok = path is not null, file_path = path ?? "" });
    }

    // ── Backend (inference endpoint) management ──────────────────────────────

    /// <summary>
    /// Refreshes the registry from <c>backends.json</c> when the file changed on disk
    /// (e.g. <c>openmono config set llm.endpoint</c> ran in another process), so the
    /// extension's Models page reflects the edit the next time it's opened.
    /// </summary>
    private static void TryReloadBackends(BackendRegistry registry, AppConfig config)
        => registry.ReloadIfChanged(OpenMono.Config.ConfigPaths.Backends(config.DataDirectory));

    /// <summary>
    /// Lists all configured inference backends. Returns names, endpoints, default
    /// models, and whether a key is currently stored in memory. Never exposes key values.
    /// </summary>
    private static IResult GetBackends(BackendRegistry registry, AppConfig config)
    {
        TryReloadBackends(registry, config);
        var list = registry.All
            .Select(b => new
            {
                name = b.Name,
                endpoint = b.Endpoint,
                nickname = b.Nickname,
                default_model = b.DefaultModel,
                provider_type = b.ProviderType,
                is_local = b.IsLocal,
                has_key = registry.HasKey(b.Name),
                // Per-backend web gateway: URL only; the key is write-only.
                web_gateway = b.WebGateway,
                has_web_gateway_key = registry.HasWebGatewayKey(b.Name),
            })
            .ToList();

        return Results.Ok(new
        {
            backends = list,
            web_gateway = string.IsNullOrWhiteSpace(config.Web.Gateway) ? null : config.Web.Gateway,
            has_web_gateway_key = registry.HasWebGatewayKey(null),
            default_backend = registry.DefaultName,
            default_model = registry.Get(registry.DefaultName)?.DefaultModel ?? config.Llm.Model,
        });
    }

    /// <summary>
    /// Flat model menu for a session: every configured backend probed for
    /// reachability and advertised models, with active/default markers. Wire
    /// contract mirrors the extension's model picker: 200 with
    /// <c>{ session_id, active_backend, active_model, default_backend, default_model,
    /// models: [{ backend, label, endpoint, model, is_offline, is_active, has_key,
    /// is_default, rendered }] }</c>; 404 unknown session.
    /// </summary>
    private static async Task<IResult> ListModels(
        HttpContext ctx,
        AcpSessionStore store,
        BackendRegistry registry,
        AppConfig config,
        CancellationToken ct)
    {
        // The session is OPTIONAL. With a session, rows carry that session's active
        // backend/model and clicking switches it. Without one (no session started, or
        // the extension shows the Models tab standalone) the registry default is the
        // "active" marker so the tab is identical in both states — only the click-to-
        // switch action differs, and the client gates that on having a session.
        var sessionId = ctx.Request.Query["session"].ToString();
        var session = string.IsNullOrWhiteSpace(sessionId) ? null : store.TryGet(sessionId);

        TryReloadBackends(registry, config);

        var backends = registry.All.ToList();
        var probes = await ModelCatalog.ProbeAsync(
            backends.Select(b => (b.Name, b.Endpoint, registry.GetKey(b.Name))), ct);

        // Live per-slot context windows (llama.cpp-style /slots). Fetched fresh here — never
        // cached — so the Models tab always shows the REAL context size one slot allows, and a
        // llama-server restart with a different --ctx-size shows up on the next tab load.
        var ctxByBackend = (await Task.WhenAll(backends.Select(async b => (b.Name,
            Slots: await ModelCatalog.ProbeContextWindowsAsync(
                b.Endpoint, registry.GetKey(b.Name), ct)))))
            .ToDictionary(x => x.Name, x => x.Slots, StringComparer.OrdinalIgnoreCase);

        var defaultBackend = registry.DefaultName ?? BackendRegistry.DefaultBackendName;
        var activeBackend = string.IsNullOrWhiteSpace(session?.State.ActiveBackend)
            ? defaultBackend
            : session!.State.ActiveBackend;
        // With no session the "active" model is the registry default's; with a session
        // it is the session's current model (blank means the backend default).
        var activeModel = string.IsNullOrWhiteSpace(session?.State.Model)
            ? (registry.Get(defaultBackend)?.DefaultModel ?? config.Llm.Model)
            : session!.State.Model;

        var rows = new List<object>();
        foreach (var b in backends)
        {
            var probe = probes.GetValueOrDefault(b.Name);
            var isOffline = probe is { Ok: false };
            var models = probe is { Models.Count: > 0 } ? probe.Models : (IReadOnlyList<string>)[];
            // One row per advertised model, or a single backend-default row.
            IReadOnlyList<string?> modelNames = models.Count > 0
                ? models.Select(m => (string?)m).ToList()
                : new[] { b.DefaultModel };

            foreach (var model in modelNames)
            {
                var isActive = string.Equals(b.Name, activeBackend, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(activeModel)
                        || model is null
                        || string.Equals(model, activeModel, StringComparison.OrdinalIgnoreCase));
                var isDefault = string.Equals(b.Name, registry.DefaultName, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(b.DefaultModel)
                        || model is null
                        || string.Equals(model, b.DefaultModel, StringComparison.OrdinalIgnoreCase));
                var label = string.IsNullOrWhiteSpace(b.Nickname) ? b.Name : b.Nickname!;
                var rendered = isOffline
                    ? $"[{label}] OFFLINE  {model ?? b.DefaultModel ?? "(no default model)"}  {b.Endpoint}"
                    : $"[{label}] {model ?? b.DefaultModel ?? "(no default model)"}  {b.Endpoint}{(registry.HasKey(b.Name) ? " [key]" : "")}";

                rows.Add(new
                {
                    backend = b.Name,
                    label,
                    endpoint = b.Endpoint,
                    model,
                    is_offline = isOffline,
                    is_active = isActive,
                    has_key = registry.HasKey(b.Name),
                    is_default = isDefault,
                    rendered,
                    context_window = ResolveContextWindow(
                        ctxByBackend.GetValueOrDefault(b.Name), model),
                });
            }
        }

        var defaultModel = registry.Get(defaultBackend)?.DefaultModel ?? config.Llm.Model;

        return Results.Ok(new
        {
            session_id = session?.Id ?? "",
            // Report the EFFECTIVE backend/model, not the raw (possibly unset) session fields —
            // a fresh session has neither, and the extension hides the model chip when both
            // arrive null, so the "Model:" card vanished until the first explicit pick.
            active_backend = activeBackend,
            active_model = activeModel,
            default_backend = registry.DefaultName,
            default_model = defaultModel,
            models = rows,
            // Non-null when the registry file could not be read/parsed — the rows above are
            // then only the in-memory seeded entries. Surfaced so the UI shows a warning
            // instead of a silently shortened list that looks complete.
            registry_error = registry.RegistryError,
            registry_backend_count = rows.Count,
        });
    }

    /// <summary>
    /// Picks the context size to show for one Models-tab row. The number comes straight from
    /// the backend's live <c>/slots</c> response (<c>n_ctx</c> per slot) — never a config value
    /// or a model-name guess. Null means the backend doesn't report it (no <c>/slots</c>), so
    /// the UI shows "unknown" instead of a fabricated size.
    /// </summary>
    private static int? ResolveContextWindow(
        IReadOnlyList<(string? Model, int NCtx)>? slots, string? model)
    {
        if (slots is null || slots.Count == 0) return null;
        // Slot model fields usually carry the .gguf file path; match case-insensitively by
        // containment in either direction ("qwen3" ⊂ "/models/qwen3-30b.gguf" and back).
        if (!string.IsNullOrWhiteSpace(model))
        {
            foreach (var (slotModel, nCtx) in slots)
            {
                if (nCtx > 0 && slotModel is not null
                    && (slotModel.Contains(model, StringComparison.OrdinalIgnoreCase)
                        || model.Contains(slotModel, StringComparison.OrdinalIgnoreCase)))
                    return nCtx;
            }
        }
        // Typical single-model server: slots carry no model field. If every slot agrees, that
        // is the size one slot allows; if they disagree there is no honest single number.
        var distinct = slots.Select(s => s.NCtx).Distinct().ToList();
        return distinct.Count == 1 ? distinct[0] : null;
    }

    /// <summary>
    /// Creates or updates a backend. The body may include <c>api_key</c>; if present it is
    /// stored in memory and in <c>backend-secrets.json</c> (never in <c>backends.json</c>).
    /// Wire contract: 200 with <c>{ ok, name, has_key }</c>; 400 malformed body.
    /// </summary>
    private static async Task<IResult> PostBackend(
        HttpContext ctx,
        BackendRegistry registry,
        LlmClientPool clientPool,
        AppConfig config,
        CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var root = doc.RootElement;

            var name = root.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
            var endpoint = root.TryGetProperty("endpoint", out var eEl) ? eEl.GetString() ?? "" : "";
            var apiKey = root.TryGetProperty("api_key", out var kEl) ? kEl.GetString() : null;
            var defaultModel = root.TryGetProperty("default_model", out var dmEl) ? dmEl.GetString() : null;
            var providerType = root.TryGetProperty("provider_type", out var ptEl) ? ptEl.GetString() ?? "openai-compat" : "openai-compat";
            var isLocal = root.TryGetProperty("is_local", out var ilEl) ? ilEl.GetBoolean() : false;
            var nickname = root.TryGetProperty("nickname", out var nkEl) ? nkEl.GetString() : null;
            int? contextSize = root.TryGetProperty("context_size", out var csEl)
                && csEl.ValueKind == JsonValueKind.Number && csEl.TryGetInt32(out var cs) && cs > 0
                ? cs
                : null;

            if (string.IsNullOrWhiteSpace(name))
                return Results.BadRequest(new { error = "invalid_name", detail = "name is required" });
            if (string.IsNullOrWhiteSpace(endpoint))
                return Results.BadRequest(new { error = "invalid_endpoint", detail = "endpoint is required" });
            if (BackendSecretsFile.IsWebGatewayKeyName(name, out _))
                return Results.BadRequest(new { error = "invalid_name", detail = $"name must not end with '{BackendSecretsFile.WebGatewaySuffix}'" });
            if (BackendWriteGuard.ReadOnly)
                return BackendsReadOnly(BackendHostCommands.Add(name, endpoint, defaultModel, withKey: !string.IsNullOrEmpty(apiKey)));

            // web_gateway / web_gateway_key: absent = keep what is stored (older clients
            // that do not know the fields must not wipe them); "" or null = clear.
            var existing = registry.Get(name);
            var webGateway = existing?.WebGateway;
            if (root.TryGetProperty("web_gateway", out var wgEl))
            {
                var raw = wgEl.ValueKind == JsonValueKind.String ? wgEl.GetString() : null;
                if (!WebGatewayUrl.TryNormalize(raw, out webGateway))
                    return Results.BadRequest(new { error = "invalid_web_gateway", detail = "web_gateway must be an absolute http(s) URL" });
            }
            var gatewayKeyPresent = root.TryGetProperty("web_gateway_key", out var wkEl);
            var gatewayKey = gatewayKeyPresent && wkEl.ValueKind == JsonValueKind.String ? wkEl.GetString() : null;

            registry.Add(new BackendDefinition
            {
                Name = name,
                Endpoint = endpoint,
                DefaultModel = defaultModel,
                ProviderType = providerType,
                IsLocal = isLocal,
                Nickname = string.IsNullOrEmpty(nickname) ? null : nickname,
                ContextSize = contextSize,
                WebGateway = webGateway,
            });

            if (!string.IsNullOrEmpty(apiKey))
            {
                registry.SetKey(name, apiKey);
            }
            if (gatewayKeyPresent)
                registry.SetWebGatewayKey(name, gatewayKey);

            // Invalidate any cached client so the new config takes effect on the next turn.
            clientPool.Invalidate(name);

            // Persist so the backend (and any supplied key) survives a restart.
            TrySaveBackends(registry, config);

            return Results.Ok(new
            {
                ok = true,
                name = name,
                endpoint = endpoint,
                has_key = registry.HasKey(name),
                web_gateway = webGateway,
                has_web_gateway_key = registry.HasWebGatewayKey(name),
            });
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new { error = "invalid_json", detail = ex.Message });
        }
    }

    /// <summary>
    /// Removes a backend and its in-memory key. 204 on success; 404 if unknown.
    /// </summary>
    private static IResult DeleteBackend(string name, BackendRegistry registry, LlmClientPool clientPool, AppConfig config)
    {
        if (BackendWriteGuard.ReadOnly) return BackendsReadOnly(BackendHostCommands.Remove(name));
        if (!registry.Has(name)) return Results.NotFound();
        registry.Remove(name);
        clientPool.Invalidate(name);
        TrySaveBackends(registry, config);
        return Results.NoContent();
    }

    /// <summary>
    /// Points the registry default (what a new session uses) at <paramref name="name"/>.
    /// Optional JSON body <c>{ "model": "..." }</c> also re-points that backend's default
    /// model. Wire contract mirrors the extension's setDefaultBackend: 200 with
    /// <c>{ ok, default_backend, default_model }</c>; 404 unknown backend.
    /// </summary>
    private static async Task<IResult> SetDefaultBackend(
        HttpContext ctx,
        string name,
        BackendRegistry registry,
        LlmClientPool clientPool,
        AppConfig config,
        CancellationToken ct)
    {
        if (!registry.Has(name))
            return Results.NotFound(new { error = "unknown_backend", detail = $"backend '{name}' not found" });

        string? model = null;
        try
        {
            if (ctx.Request.ContentLength is > 0)
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
                if (doc.RootElement.TryGetProperty("model", out var mEl)
                    && mEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(mEl.GetString()))
                    model = mEl.GetString();
            }
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new { error = "invalid_json", detail = ex.Message });
        }

        if (BackendWriteGuard.ReadOnly) return BackendsReadOnly(BackendHostCommands.Default(name, model));

        BackendDefinition def;
        try { def = registry.SetDefault(name, model); }
        catch (KeyNotFoundException) { return Results.NotFound(new { error = "unknown_backend" }); }

        // The default backend's client may have been built with the old default model.
        clientPool.Invalidate(def.Name);
        TrySaveBackends(registry, config);

        return Results.Ok(new
        {
            ok = true,
            default_backend = def.Name,
            default_model = def.DefaultModel,
        });
    }

    /// <summary>
    /// Persists the registry best-effort — definitions to <c>backends.json</c>, keys to
    /// <c>backend-secrets.json</c>. A write failure must not fail a live API request.
    /// </summary>
    /// <summary>
    /// 403 for a backend write inside the agent container (backends.json and
    /// backend-secrets.json are read-only there): names the exact host command.
    /// </summary>
    private static IResult BackendsReadOnly(string hostCommand)
        => Results.Json(new
        {
            error = "backends_read_only",
            detail = BackendWriteGuard.Message(hostCommand),
            host_command = hostCommand,
        }, statusCode: StatusCodes.Status403Forbidden);

    private static void TrySaveBackends(BackendRegistry registry, AppConfig config)
    {
        try
        {
            registry.SaveToFile(OpenMono.Config.ConfigPaths.Backends(config.DataDirectory));
        }
        catch (BackendSecretsUnreadableException ex)
        {
            Log.Error($"BackendRegistry: backends were not saved: {ex.Message}");
        }
        catch (Exception ex)
        {
            Log.Warn($"BackendRegistry: could not persist backends.json: {ex.Message}");
        }
    }

    /// <summary>
    /// Switches a session's active backend. The body may include <c>api_key</c>; if present
    /// it is stored in memory (a later registry save writes it to the secrets file, never
    /// to <c>backends.json</c>). The backend name must exist (or be "default").
    /// Wire contract: 200 with <c>{ ok, backend, has_key }</c>; 404 unknown session;
    /// 400 unknown backend.
    /// </summary>
    private static async Task<IResult> SetSessionBackend(
        HttpContext ctx,
        string id,
        AcpSessionStore store,
        AppConfig config,
        BackendRegistry registry,
        LlmClientPool clientPool,
        CancellationToken ct)
    {
        var session = store.TryGet(id);
        if (session is null) return Results.NotFound();

        string backendName;
        string? apiKey;
        string? requestedModel;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var root = doc.RootElement;

            backendName = root.TryGetProperty("backend", out var bEl) ? bEl.GetString() ?? "" : "";
            apiKey = root.TryGetProperty("api_key", out var kEl) ? kEl.GetString() : null;
            requestedModel = root.TryGetProperty("model", out var mEl) ? mEl.GetString() : null;
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new { error = "invalid_json", detail = ex.Message });
        }

        if (string.IsNullOrWhiteSpace(backendName))
            return Results.BadRequest(new { error = "invalid_backend", detail = "backend is required" });

        var name = backendName.Trim();

        // The backend must already exist (created via POST /api/v1/backends or seeded at
        // startup). Accepts a backend name or its nickname.
        var resolved = registry.Resolve(name);
        if (resolved is null)
            return Results.BadRequest(new { error = "unknown_backend", detail = $"backend '{name}' not found. Use GET /api/v1/backends to list." });
        name = resolved.Name;

        var def = registry.Get(name)!;

        // If a key was provided, store it in memory.
        if (!string.IsNullOrEmpty(apiKey))
        {
            registry.SetKey(name, apiKey);
        }

        // If no key is stored and the backend is not local, reject.
        if (!registry.HasKey(name) && !def.IsLocal)
        {
            return Results.Ok(new { ok = false, backend = name, has_key = false, error = "no_api_key" });
        }

        // No unconditional clientPool.Invalidate here: the pool rebuilds a cached
        // client itself when the endpoint/key signature actually changes, and
        // disposing a shared client while another session streams on it aborts
        // that session mid-turn.

        // Route backend + model through the settings pipeline: bumps the header
        // revision, write-throughs, and broadcasts state_changed to the live stream.
        var settings = session.Settings ?? AcpSettings(session, store);

        // With a per-backend key the server is remote: never send the default
        // backend's key there. (The probe itself has no model context, so the
        // config key is only ever appropriate for the default backend.)
        var isDefaultBackend = string.Equals(name, registry.DefaultName, StringComparison.OrdinalIgnoreCase);
        var apiKey2 = registry.GetKey(name)
            ?? (isDefaultBackend ? config.Llm.ApiKey : null);

        // An explicit model from the request wins (extension model picker). Staying on
        // the same backend keeps the session's model. Moving to another backend adopts
        // what that backend serves (its default_model when served, else the first model
        // it advertises, else its configured default_model) — never the previous
        // backend's model, which would be reported and sent to the wrong server.
        var currentBackend = string.IsNullOrWhiteSpace(session.State.ActiveBackend)
            ? registry.DefaultName
            : session.State.ActiveBackend;
        var sameBackend = string.Equals(currentBackend, name, StringComparison.OrdinalIgnoreCase);
        var newModel = !string.IsNullOrWhiteSpace(requestedModel)
            ? requestedModel
            : sameBackend && !string.IsNullOrWhiteSpace(session.State.Model)
                ? session.State.Model
                : await SessionBackendSync.PickServedModelAsync(def.Endpoint, apiKey2, def.DefaultModel, ct);

        // Re-probe reasoning capabilities for the new (endpoint, model) BEFORE the
        // switch so the pipeline's clamp step sees fresh data. Best-effort: a dead
        // endpoint just leaves the heuristic profile in place.
        var info = await ReasoningCapabilityCache.ProbeAsync(def.Endpoint, apiKey2, ct);
        if (info is not null)
            config.Capabilities.Set(def.Endpoint, newModel, info);
        else
            config.Capabilities.Invalidate(def.Endpoint, newModel);

        // One pipeline call for backend + model (revision bump, write-through,
        // state_changed broadcast). Because the new backend/model can advertise a
        // SMALLER context window than the session's current history, the pipeline
        // re-resolves this session's window against the new backend (with that
        // backend's key — never the process-global size) and, when the forward
        // estimate already exceeds the new window, marks the session for a pre-turn
        // fold (checkpoint, else compaction) on the next request. The new backend's
        // server-reported window wins; an explicitly configured llm.context_size caps it
        // (a backend's own context_size is only the fallback when the server reports nothing).
        await settings.ApplyBackendModelAsync(
            name,
            newModel,
            resolveWindow: async c =>
            {
                var resolver = OpenMono.Utils.ContextResolver.Shared;
                resolver.Invalidate(def.Endpoint, session.State.Model);
                return await resolver.ResolveForSessionAsync(session.State, registry, config, c);
            },
            fallbackContextSize: () => config.Llm.ContextSize,
            estimateForward: () => TokenEstimate.EstimatePayload(session.State.Messages),
            clampThinking: async c => await settings.ClampThinkingToCapabilitiesAsync(c),
            ct);
        // The backend switch already aligned the session with its backend; the
        // create/resume sync must not re-run against it.
        session.BackendSynced = true;

        var effective = session.State.EffectiveContext;
        var sessionWindow = session.State.ContextSizeOr(config.Llm.ContextSize);
        string? notice = session.State.Meta.PendingContextShrink == true
            ? $"Context window is now {sessionWindow} tokens; the conversation will be " +
              "checkpointed or compacted before the next request."
            : null;
        var pendingShrink = session.State.Meta.PendingContextShrink ?? false;
        // Refresh the live gauge now — otherwise the new window only appears on the
        // next turn's usage event.
        var tracker = session.State.Meta.TokenTracker;
        var (checkpointAt, compactAt) = OpenMono.Session.ContextBudget.Thresholds(
            sessionWindow, config, session.State.Meta.ToolDefTokens);
        session.CurrentEventSink?.Invoke("usage", new
        {
            input_tokens = tracker?.TotalPromptTokens ?? 0,
            output_tokens = tracker?.TotalCompletionTokens ?? 0,
            total_tokens = tracker?.TotalTokens ?? 0,
            context_tokens = tracker?.LastPromptTokens ?? 0,
            context_window = sessionWindow,
            context_source = OpenMono.Utils.ContextResolver.SourceName(effective?.Source ?? ContextSizeSource.Unknown),
            checkpoint_at_tokens = checkpointAt,
            compact_at_tokens = compactAt,
            pending_context_shrink = pendingShrink,
            notice = notice,
            gen_tps = tracker?.LastGenTokensPerSecond ?? 0,
            avg_tps = tracker?.AvgGenTokensPerSecond ?? 0,
        });

        // The model list is per-backend: re-seed the catalog so /model and the
        // suggestion overlay show the new backend's models.
        ModelCatalog.Set([session.State.Model ?? ""]);
        _ = ModelCatalog.RefreshAsync(def.Endpoint, registry.GetKey(name),
            fallback: [session.State.Model ?? ""], ct: CancellationToken.None);

        return Results.Ok(new
        {
            ok = true,
            backend = name,
            model = session.State.Model,
            has_key = registry.HasKey(name),
            context_window = sessionWindow,
            context_source = OpenMono.Utils.ContextResolver.SourceName(effective?.Source ?? ContextSizeSource.Unknown),
            checkpoint_at_tokens = checkpointAt,
            compact_at_tokens = compactAt,
            pending_context_shrink = pendingShrink,
            notice = notice,
        });
    }

    /// <summary>
    /// Set or cycle the session's thinking level (<c>{"level":"low"}</c> to set,
    /// <c>{}</c> or <c>{"cycle":true}</c> to advance). The REST equivalent of the
    /// TUI's <c>/think</c> — the extension calls this instead of injecting a fake
    /// <c>/think</c> turn. Validation/clamping to server-advertised levels happens
    /// in <see cref="OpenMono.Session.SessionSettings"/>; the change also flows to
    /// any live SSE stream as a <c>state_changed</c> event. Wire contract: 200 with
    /// <c>{ ok, level, enabled, levels, error? }</c>; 404 unknown session; 400 bad body.
    /// </summary>
    private static async Task<IResult> SetThinking(
        HttpContext ctx,
        string id,
        AcpSessionStore store,
        CancellationToken ct)
    {
        var session = store.TryGet(id);
        if (session is null) return Results.NotFound();

        string? level = null;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            if (doc.RootElement.TryGetProperty("level", out var lEl) && lEl.ValueKind == JsonValueKind.String)
                level = lEl.GetString();
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new { error = "invalid_json", detail = ex.Message });
        }

        var settings = session.Settings ?? AcpSettings(session, store);
        var result = string.IsNullOrEmpty(level)
            ? await settings.CycleThinkingAsync(ct: ct)
            : await settings.SetThinkingAsync(level!, ct);

        var profile = store.ResolveReasoning(session.State.Model, session.State.ActiveBackend);

        if (!result.Applied && result.Error is not null)
            return Results.Ok(new
            {
                ok = false,
                level = session.State.Meta.ThinkingLevel,
                enabled = session.State.Meta.ThinkingEnabled,
                levels = result.Levels,
                description = profile.Kind != ReasoningKind.None
                    ? ThinkingLevels.Describe(session.State.Meta.ThinkingLevel ?? "off")
                    : "",
                error = result.Error,
            });
        session.CurrentEventSink?.Invoke("thinking_changed", new
        {
            kind = "thinking",
            status = "changed",
            level = session.State.Meta.ThinkingLevel,
            enabled = session.State.Meta.ThinkingEnabled,
            levels = profile.Levels,
            description = profile.Kind != ReasoningKind.None
                ? ThinkingLevels.Describe(session.State.Meta.ThinkingLevel ?? "off")
                : "",
        });

        return Results.Ok(new
        {
            ok = true,
            level = session.State.Meta.ThinkingLevel,
            enabled = session.State.Meta.ThinkingEnabled,
            levels = result.Levels,
            description = profile.Kind != ReasoningKind.None
                ? ThinkingLevels.Describe(session.State.Meta.ThinkingLevel ?? "off")
                : "",
        });
    }

    private static DiffDto ToDiffDto(OpenMono.Session.DiffRecord r) => new()
    {
        ToolCallId = r.ToolCallId,
        FilePath = r.FilePath,
        IsCreation = r.IsCreation,
        Status = r.Status,
        Timestamp = r.Timestamp.ToString("o"),
    };



    private static void StartSseResponse(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers["Cache-Control"] = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
    }







    internal static List<HistoryMessageDto> ProjectMessages(IReadOnlyList<Message> messages)
    {
        var toolById = new Dictionary<string, Message>();
        foreach (var m in messages)
            if (m.Role == MessageRole.Tool && m.ToolCallId is { } id)
                toolById[id] = m;

        var result = new List<HistoryMessageDto>();
        foreach (var m in messages)
        {
            if (m.Role == MessageRole.Tool || m.Role == MessageRole.System) continue;
            // The plan-presented barrier is harness-internal (a User-role nudge to the
            // model). The extension shows the plan as a card, so replaying the raw
            // instructions as a chat message is pure noise.
            if (m.Role == MessageRole.User
                && m.Content is { Length: > 0 }
                && m.Content.StartsWith(ModeInstructions.PlanPresented, StringComparison.Ordinal))
                continue;
            // Harness-injected steering (guard nudges and stop notes, stream-reset notes,
            // session-state notices) is model context, not chat: skip it on replay. Messages
            // flagged IsInternal are exact; sessions written before the flag are matched by
            // their bracketed "[System: ...]" / "[SESSION STATE" text.
            if (InternalNotices.IsInternal(m))
                continue;

            var role = m.Role switch
            {
                MessageRole.System => "system",
                MessageRole.User => "user",
                MessageRole.Assistant => "assistant",
                _ => m.Role.ToString().ToLowerInvariant(),
            };

            List<HistoryToolCallDto>? toolCalls = null;
            if (m.Role == MessageRole.Assistant && m.ToolCalls is { Count: > 0 } calls)
            {
                toolCalls = new List<HistoryToolCallDto>(calls.Count);
                foreach (var call in calls)
                {
                    toolById.TryGetValue(call.Id, out var toolMsg);
                    toolCalls.Add(new HistoryToolCallDto
                    {
                        Id = call.Id,
                        Name = call.Name,
                        Summary = OpenMono.Tools.LocalToolExecutor.SummarizeToolCallForUi(call.Name, call.Arguments),
                        Command = OpenMono.Tools.LocalToolExecutor.ExtractExecCommand(call.Name, call.Arguments),
                        Ok = ToolResultLooksOk(toolMsg),
                        Preview = toolMsg?.Content,
                    });
                }
            }

            List<string>? images = null;
            if (m.ContentParts is { Count: > 0 })
            {
                foreach (var part in m.ContentParts)
                    if (part is ImagePart img && !string.IsNullOrEmpty(img.Url))
                        (images ??= new List<string>()).Add(img.Url);
            }

            result.Add(new HistoryMessageDto
            {
                Role = role,
                Content = m.Content ?? "",
                Timestamp = m.Timestamp.ToString("o"),
                ToolCalls = toolCalls,
                Thinking = m.ThinkingContent,
                Images = images,
                Model = m.Model,
            });
        }
        return result;
    }

    private static bool ToolResultLooksOk(Message? toolMsg)
    {
        if (toolMsg?.Content is null) return false;
        var content = toolMsg.Content;
        if (content.StartsWith("Permission denied", StringComparison.OrdinalIgnoreCase)) return false;
        if (content.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)) return false;
        if (content.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static string TruncateForUi(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var trimmed = s.Trim();
        if (trimmed.Length <= max) return trimmed;
        return trimmed[..max] + "...";
    }

    private static readonly JsonSerializerOptions JsonDefaults = new(JsonSerializerDefaults.Web);



    internal sealed record HistoryMessageDto
    {
        [JsonPropertyName("role")] public required string Role { get; init; }
        [JsonPropertyName("content")] public required string Content { get; init; }
        [JsonPropertyName("timestamp")] public required string Timestamp { get; init; }
        [JsonPropertyName("toolCalls")] public List<HistoryToolCallDto>? ToolCalls { get; init; }
        [JsonPropertyName("thinking")] public string? Thinking { get; init; }
        [JsonPropertyName("images")] public List<string>? Images { get; init; }
        [JsonPropertyName("model")] public string? Model { get; init; }
    }

    internal sealed record HistoryToolCallDto
    {
        [JsonPropertyName("id")] public required string Id { get; init; }
        [JsonPropertyName("name")] public required string Name { get; init; }
        [JsonPropertyName("summary")] public required string Summary { get; init; }
        [JsonPropertyName("ok")] public required bool Ok { get; init; }
        [JsonPropertyName("preview")] public string? Preview { get; init; }
        // Full command text for exec tools (Bash/HostExec), untruncated, so the
        // extension can show the exact command in the expanded card (code block)
        // rather than the truncated summary.
        [JsonPropertyName("command")] public string? Command { get; init; }
    }

    private sealed class MessagesEnvelope
    {
        [JsonPropertyName("messages")]
        public List<HistoryMessageDto> Messages { get; set; } = new();
        [JsonPropertyName("hasMore")]
        public bool HasMore { get; set; }
        [JsonPropertyName("start")]
        public int Start { get; set; }
    }

    private sealed class SessionsEnvelope
    {
        [JsonPropertyName("sessions")]
        public List<SessionDigestDto> Sessions { get; set; } = new();
    }

    internal sealed record DiffDto
    {
        [JsonPropertyName("tool_call_id")] public required string ToolCallId { get; init; }
        [JsonPropertyName("file_path")] public required string FilePath { get; init; }
        [JsonPropertyName("is_creation")] public bool IsCreation { get; init; }
        [JsonPropertyName("status")] public required string Status { get; init; }
        [JsonPropertyName("timestamp")] public required string Timestamp { get; init; }
    }

    private sealed class DiffsEnvelope
    {
        [JsonPropertyName("diffs")]
        public List<DiffDto> Diffs { get; set; } = new();
    }

    internal sealed record SessionDigestDto
    {
        [JsonPropertyName("session_id")] public required string SessionId { get; init; }
        [JsonPropertyName("title")] public required string Title { get; init; }
        [JsonPropertyName("started_at")] public required string StartedAt { get; init; }
        [JsonPropertyName("last_activity_at")] public required string LastActivityAt { get; init; }
        [JsonPropertyName("turn_count")] public int TurnCount { get; init; }
        [JsonPropertyName("model")] public string Model { get; init; } = "";
        [JsonPropertyName("message_count")] public int MessageCount { get; init; }
        [JsonPropertyName("summary")] public string? Summary { get; init; }
    }

    private sealed class CreateSessionBody
    {
        [JsonPropertyName("model")] public string? Model { get; set; }
        [JsonPropertyName("backend")] public string? Backend { get; set; }
    }

    private sealed class CreateGitProfileBody
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        /// <summary>Non-empty = edit this existing profile id (label-only rename; see
        /// <see cref="CreateGitProfile"/>). Absent/empty = create, id derived from name.</summary>
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("host")] public string? Host { get; set; }
        [JsonPropertyName("ssh_key")] public string? SshKey { get; set; }
        [JsonPropertyName("user")] public string? User { get; set; }
        [JsonPropertyName("email")] public string? Email { get; set; }
        [JsonPropertyName("set_default")] public bool SetDefault { get; set; }
    }
}
