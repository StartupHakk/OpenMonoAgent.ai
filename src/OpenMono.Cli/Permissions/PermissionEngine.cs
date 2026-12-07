using System.Text.Json;
using System.Text.RegularExpressions;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Rendering;
using OpenMono.Tools;
using OpenMono.Utils;

namespace OpenMono.Permissions;

public sealed record PermissionDecision(bool Allowed, string? Reason = null);

public sealed record CapabilityDecision(
    bool Allowed,
    string? Reason = null,
    IReadOnlyList<Capability>? EvaluatedCapabilities = null);

public sealed class PermissionEngine
{

    internal const string PermissionDeniedOnce =
        "User denied this request. Ask the user how to proceed.";
    internal const string PermissionDeniedSession =
        "User denied all requests of this type for this session. Do not retry.";

    // Reason prefixes produced by policy rules rather than by a user answer.
    private static readonly string[] PolicyDenialPrefixes =
    [
        "Blocked binary:",
        "Protected path:",
        "Denied by session rule:",
        "Denied by permission rule",
        "Capability type ",
        "Tool is not permitted",
    ];

    /// <summary>
    /// Maps a denial reason from this engine onto the ACP <c>tool_end</c> error code:
    /// a policy rule refusal is <c>capability_blocked</c>; anything else (the user
    /// declined, or a sub-agent could not ask) is <c>permission_denied</c>.
    /// </summary>
    public static string DenialCode(string? reason) =>
        reason is not null && PolicyDenialPrefixes.Any(p => reason.StartsWith(p, StringComparison.Ordinal))
            ? OpenMono.Tools.ToolEndCodes.CapabilityBlocked
            : OpenMono.Tools.ToolEndCodes.PermissionDenied;

    private readonly AppConfig _config;
    private readonly IOutputSink _output;
    private readonly IInputReader _input;
    private readonly bool _nonInteractive;
    // Single session-scoped grant memory, shared across every engine in the
    // session (forked per sub-agent). Replaces _sessionAllowAll/_sessionDenyAll
    // and the capability type sets.
    private readonly PermissionStore _store;
    private int _consecutiveDenials;
    private int _totalDenials;

    /// <summary>Grant-store key for the one-shot elevated (sudo) HostExec seed.
    /// Separate from the plain tool key on purpose — see RequestPermissionAsync.</summary>
    public static string ElevatedGrantKey(string toolName) => toolName + ":elevated";

    // Capability type grants live in the store (TryResolveCapability);
    // pattern rules below stay engine-local.
    private readonly List<(string CapType, string Pattern, bool Allow)> _sessionCapRules = [];
    private readonly Stack<(string RunId, HashSet<string> Tools)> _playbookScopes = [];

    public PermissionEngine(AppConfig config, IOutputSink output, IInputReader input, bool nonInteractive = false, PermissionStore? store = null)
    {
        _config = config;
        _output = output;
        _input  = input;
        _nonInteractive = nonInteractive;
        _store = store ?? new PermissionStore();
    }

    public PermissionEngine CreateChildEngine(IOutputSink output, IInputReader input)
    {
        var child = new PermissionEngine(_config, output, input, nonInteractive: true, store: _store.Fork());
        child._sessionCapRules.AddRange(_sessionCapRules);
        foreach (var scope in _playbookScopes.Reverse())
            child._playbookScopes.Push(scope);
        return child;
    }

    public void PushPlaybookScope(string runId, IEnumerable<string> toolNames)
    {
        _playbookScopes.Push((runId, new HashSet<string>(toolNames, StringComparer.OrdinalIgnoreCase)));
    }

    public void PopPlaybookScope(string runId)
    {
        if (_playbookScopes.Count == 0 || _playbookScopes.Peek().RunId != runId)
            throw new InvalidOperationException(
                $"PopPlaybookScope('{runId}') does not match top of stack " +
                $"({(_playbookScopes.Count == 0 ? "empty" : _playbookScopes.Peek().RunId)}). " +
                "Scopes must be popped in LIFO order — check for a missing try/finally.");
        _playbookScopes.Pop();
    }

    private bool IsPreApprovedByPlaybookScope(string toolName) =>
        _playbookScopes.Any(scope => scope.Tools.Contains(toolName) || scope.Tools.Contains("*"));

    public async Task<CapabilityDecision> CheckCapabilitiesAsync(
        string toolName, IReadOnlyList<Capability> capabilities, CancellationToken ct,
        JsonElement? toolInput = null)
    {

        if (capabilities.Count == 0)
            return new(true, null, capabilities);

        if (_store.TryResolve(toolName) is { Allow: false })
            return new(false,
                $"{toolName} was denied for this session by the user. " +
                "This is an app-level block — NOT a file system permission issue. " +
                "Tell the user to start a new session and allow the tool when prompted. " +
                "Do NOT suggest chmod, chown, attrib, or any OS permission commands.",
                capabilities);

        foreach (var cap in capabilities)
        {
            var capType = cap.GetType().Name;

            if (_store.TryResolveCapability(capType) is { Allow: false })
                return new(false, $"Capability type {capType} denied for this session", capabilities);

            var denyReason = CheckCapabilityDenyRules(cap);
            if (denyReason is not null)
                return new(false, denyReason, capabilities);
        }

        if (IsPreApprovedByPlaybookScope(toolName))
            return new(true, null, capabilities);

        if (_store.TryResolve(toolName) is { Allow: true })
            return new(true, null, capabilities);

        var uncoveredCaps = new List<Capability>();
        foreach (var cap in capabilities)
        {
            var capType = cap.GetType().Name;

            if (_store.TryResolveCapability(capType) is { Allow: true })
                continue;

            if (CheckCapabilityAllowRules(cap))
                continue;

            if (IsAutoAllowedCapability(cap))
                continue;

            uncoveredCaps.Add(cap);
        }

        if (uncoveredCaps.Count == 0)
            return new(true, null, capabilities);

        return await PromptUserForCapabilitiesAsync(toolName, uncoveredCaps, capabilities, toolInput, ct);
    }

    public async Task<PermissionDecision> CheckAsync(
        string toolName, JsonElement input, PermissionLevel level, CancellationToken ct)
    {

        if (_config.Permissions.Tools.TryGetValue(toolName, out var rules))
        {
            var inputStr = input.ToString();

            if (rules.Deny.Any(pattern => MatchesPattern(inputStr, pattern)))
                return new(false, $"Denied by permission rule for {toolName}");
        }

        if (IsPreApprovedByPlaybookScope(toolName))
        {
            TrackAllow();
            return new(true);
        }

        // "allow-all never covers sudo": an elevated HostExec (as_root) skips
        // every remembered/AutoAllow/rules shortcut. The user must see the
        // ELEVATED card for THIS command every time; the password attempt
        // loop then runs inside the tool body (TUI) or the permission-resume
        // branch (ACP), never as a second card or pause.
        if (IsElevatedHostExec(toolName, input))
        {
            // The only grant that may cover an elevated call is the ONE-SHOT
            // grant the permission-resume path seeds right after the sudo
            // password was verified for this very execution. Session/allow-all
            // grants never cover sudo. The one-shot lives under its OWN key so
            // seeding/forgetting it can never clobber a plain (non-root)
            // session grant for the same tool, and a plain session grant can
            // never be mistaken for sudo consent.
            if (_store.TryResolve(ElevatedGrantKey(toolName)) is { Allow: true, Scope: GrantScope.Once })
                return new(true);

            var promptedElevated = await PromptUserAsync(toolName, input, ct);
            if (promptedElevated.Allowed) TrackAllow(); else TrackDenial();
            return promptedElevated;
        }

        if (_store.TryResolve(toolName) is { Allow: true })
        {
            TrackAllow();
            return new(true);
        }
        if (_store.TryResolve(toolName) is { Allow: false })
            return new(false,
                $"{toolName} was denied for this session by the user. " +
                "This is an app-level block — NOT a file system permission issue. " +
                "Tell the user to start a new session and allow the tool when prompted. " +
                "Do NOT suggest chmod, chown, attrib, or any OS permission commands.");

        if (level == PermissionLevel.AutoAllow)
        {
            TrackAllow();
            return new(true);
        }

        if (level == PermissionLevel.Deny)
            return new(false, "Tool is not permitted");

        if (rules is not null)
        {
            var inputStr = input.ToString();

            if (rules.Allow.Any(pattern => MatchesPattern(inputStr, pattern)))
            {
                TrackAllow();
                return new(true);
            }
        }

        var prompted = await PromptUserAsync(toolName, input, ct);
        if (prompted.Allowed) TrackAllow(); else TrackDenial();
        return prompted;
    }

    /// <summary>
    /// Pauses execution and waits for user response to a permission request.
    /// Logs "Awaiting user response" and throws PendingUserResponseException to pause the agent.
    /// </summary>
    public async Task<(bool Approved, string Scope)> PauseForUserResponseAsync(
        IAcpUserInteraction? userInteraction,
        string toolName,
        string summary,
        bool dangerous,
        CancellationToken ct)
    {
        if (userInteraction is null)
            throw new InvalidOperationException("User interaction is not available for permission request");

        Utils.Log.Info($"Awaiting user response for {toolName}");
        return await userInteraction.RequestPermissionAsync(toolName, summary, dangerous, ct);
    }

    private string? CheckCapabilityDenyRules(Capability cap)
    {

        foreach (var (capType, pattern, allow) in _sessionCapRules)
        {
            if (!allow && cap.GetType().Name == capType && MatchesCapabilityPattern(cap, pattern))
                return $"Denied by session rule: {cap.Summary}";
        }

        return cap switch
        {
            FileWriteCap fw when IsProtectedPath(fw.Path) =>
                $"Protected path: {fw.Path}",
            ProcessExecCap pe when IsBlockedBinary(pe.Binary) =>
                $"Blocked binary: {pe.Binary}",
            VcsMutationCap vc when vc.Operation is "push" or "force-push" =>
                null,
            _ => null
        };
    }

    private bool CheckCapabilityAllowRules(Capability cap)
    {

        foreach (var (capType, pattern, allow) in _sessionCapRules)
        {
            if (allow && cap.GetType().Name == capType && MatchesCapabilityPattern(cap, pattern))
                return true;
        }

        return false;
    }

    private bool IsAutoAllowedCapability(Capability cap) => cap switch
    {

        FileReadCap fr when IsReadAutoAllowed(fr.Path) => true,

        MemoryCap mc when mc.Operation == "read" => true,

        ProcessExecCap pe when IsSafeReadOnlyCommand(pe) => true,

        _ => false
    };

    private bool IsReadAutoAllowed(string path)
    {
        var full = Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(_config.WorkingDirectory, path));

        return PathGuard.Validate(full, _config.WorkingDirectory) is null;
    }

    private static bool IsSafeReadOnlyCommand(ProcessExecCap cap)
    {
        var safeReadOnlyCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ls", "cat", "head", "tail", "wc", "pwd", "whoami", "date", "echo",
            "which", "type", "file", "stat", "du", "df",
            "git status", "git log", "git diff", "git branch", "git show",
            "npm list", "npm view", "yarn list",
            "dotnet --version", "node --version", "python --version"
        };

        var fullCommand = cap.Args.Count > 0
            ? $"{cap.Binary} {cap.Args[0]}"
            : cap.Binary;

        return safeReadOnlyCommands.Contains(cap.Binary) ||
               safeReadOnlyCommands.Contains(fullCommand);
    }

    private bool IsProtectedPath(string path)
    {
        var protectedPaths = new[] { "/etc/", "/usr/", "/bin/", "/sbin/", "/System/", "/Library/" };
        return protectedPaths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsBlockedBinary(string binary)
    {
        var blockedBinaries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {

            "sudo", "su", "doas", "pkexec",

            "chmod", "chown", "chattr", "setfacl",
            "icacls", "takeown", "attrib",
        };
        return blockedBinaries.Contains(binary);
    }

    private static bool MatchesCapabilityPattern(Capability cap, string pattern)
    {
        var target = cap switch
        {
            FileReadCap fr => fr.Path,
            FileWriteCap fw => fw.Path,
            ProcessExecCap pe => pe.Binary,
            NetworkEgressCap ne => ne.Host,
            VcsMutationCap vc => vc.Repo,
            MemoryCap mc => mc.Namespace,
            AgentSpawnCap asc => asc.AgentType,
            _ => cap.Summary
        };
        return MatchesPattern(target, pattern);
    }

    private async Task<CapabilityDecision> PromptUserForCapabilitiesAsync(
        string toolName, List<Capability> uncoveredCaps, IReadOnlyList<Capability> allCaps,
        JsonElement? toolInput, CancellationToken ct)
    {
        if (_nonInteractive)
            return new(false,
                $"{toolName} needs approval that a sub-agent cannot request: " +
                string.Join(", ", uncoveredCaps.Select(c => c.Summary)) + ". " +
                "Allow this capability in the main session first, then re-run the sub-agent.",
                allCaps);

        if (uncoveredCaps.Count == 1 && uncoveredCaps[0].HasCustomPrompt)
        {
            var approved = await uncoveredCaps[0].PromptUserAsync(_input, toolName, ct);
            return approved ? new(true, null, allCaps) : new(false, PermissionDeniedOnce, allCaps);
        }

        // For exec-style tools the capability list alone is not enough to
        // decide — the user needs to see the exact command. Show it above the
        // capability bullets.
        var commandLine = toolInput is { } ti ? BuildToolSummary(toolName, ti) : null;
        var showCommand = commandLine is not null &&
                          (toolName.Equals("Bash", StringComparison.OrdinalIgnoreCase) ||
                           toolName.Equals("HostExec", StringComparison.OrdinalIgnoreCase));

        var capLines = uncoveredCaps.Count == 1
            ? uncoveredCaps[0].Summary
            : "requires:\n" + string.Join("\n", uncoveredCaps.Select(c => $"  - {c.Summary}"));

        var summary = showCommand
            ? (uncoveredCaps.Count == 1
                ? $"$ {commandLine}\n{capLines}"
                : $"$ {commandLine}\n{toolName} {capLines}")
            : (uncoveredCaps.Count == 1
                ? capLines
                : $"{toolName} {capLines}");

        var response = await _input.AskPermissionAsync(toolName, summary, ct);

        return response switch
        {
            PermissionResponse.Allow => new(true, null, allCaps),
            PermissionResponse.Deny => new(false, PermissionDeniedOnce, allCaps),
            PermissionResponse.AllowAll => AllowAllCapabilitiesForSession(toolName, uncoveredCaps, allCaps),
            PermissionResponse.DenyAll => DenyAllCapabilitiesForSession(toolName, allCaps),
            _ => new(false, "Unknown response", allCaps)
        };
    }

    private CapabilityDecision AllowAllCapabilitiesForSession(
        string toolName, List<Capability> caps, IReadOnlyList<Capability> allCaps)
    {
        _store.Remember(toolName, allow: true, GrantScope.Session);

        foreach (var cap in caps)
            _store.RememberCapability(cap.GetType().Name, allow: true, GrantScope.Session);
        return new(true, null, allCaps);
    }

    private CapabilityDecision DenyAllCapabilitiesForSession(string toolName, IReadOnlyList<Capability> allCaps)
    {
        _store.Remember(toolName, allow: false, GrantScope.Session);
        return new(false, PermissionDeniedSession, allCaps);
    }

    private async Task<PermissionDecision> PromptUserAsync(
        string toolName, JsonElement input, CancellationToken ct)
    {
        if (_nonInteractive)
            return new(false,
                $"{toolName} needs approval that a sub-agent cannot request. " +
                "Allow this tool in the main session first, then re-run the sub-agent.");

        var summary = BuildToolSummary(toolName, input);
        PermissionResponse response;
        if (IsElevatedHostExec(toolName, input))
        {
            var command = input.TryGetProperty("command", out var cmdEl)
                ? cmdEl.GetString() ?? summary
                : summary;
            response = await _input.AskElevatedPermissionAsync(toolName, summary, command, ct);
        }
        else
        {
            response = await _input.AskPermissionAsync(toolName, summary, ct);
        }

        return response switch
        {
            PermissionResponse.Allow => new(true),
            PermissionResponse.Deny => new(false, PermissionDeniedOnce),
            PermissionResponse.AllowAll => AllowAllForSession(toolName),
            PermissionResponse.DenyAll => DenyAllForSession(toolName),
            _ => new(false, "Unknown response")
        };
    }

    private PermissionDecision AllowAllForSession(string toolName)
    {
        _store.Remember(toolName, allow: true, GrantScope.Session);
        return new(true);
    }

    private PermissionDecision DenyAllForSession(string toolName)
    {
        _store.Remember(toolName, allow: false, GrantScope.Session);
        return new(false,
            $"{toolName} was denied for this session by the user. " +
            "This is an app-level block — NOT a file system permission issue. " +
            "Tell the user to start a new session and allow the tool when prompted. " +
            "Do NOT suggest chmod, chown, attrib, or any OS permission commands.");
    }

    private bool TrackDenial()
    {
        _consecutiveDenials++;
        _totalDenials++;
        if (_consecutiveDenials >= 3 || _totalDenials >= 20)
        {
            _consecutiveDenials = 0;
            _output.WriteInfo(
                $"[Permissions] {_totalDenials} denials this session — check your permission settings. Escalating to prompt.");
            return true;
        }
        return false;
    }

    private void TrackAllow() => _consecutiveDenials = 0;

    /// <summary>
    /// A HostExec call that asks for root (sudo). The elevated consent flow
    /// (distinct card + verified password) applies to these regardless of any
    /// remembered session grant — "allow-all never covers sudo".
    /// </summary>
    private static bool IsElevatedHostExec(string toolName, JsonElement input) =>
        string.Equals(toolName, "HostExec", StringComparison.OrdinalIgnoreCase) &&
        input.ValueKind == JsonValueKind.Object &&
        input.TryGetProperty("as_root", out var ar) &&
        ar.ValueKind == JsonValueKind.True;

    private static string BuildToolSummary(string toolName, JsonElement input)
    {
        if (toolName == "Bash" && input.TryGetProperty("command", out var cmd))
            return cmd.GetString() ?? input.ToString();

        if (toolName == "HostExec" && input.TryGetProperty("command", out var hostCmd))
        {
            var asRoot = input.TryGetProperty("as_root", out var ar) && ar.ValueKind == JsonValueKind.True;
            var bg = input.TryGetProperty("background", out var b) && b.ValueKind == JsonValueKind.True;
            var tag = (asRoot ? "sudo " : "") + (bg ? "(bg) " : "");
            return $"[host] {tag}{hostCmd.GetString() ?? input.ToString()}";
        }

        if ((toolName == "FileWrite" || toolName == "FileEdit") &&
            input.TryGetProperty("file_path", out var fp))
            return fp.GetString() ?? input.ToString();

        return input.ToString();
    }

    private static bool MatchesPattern(string value, string pattern)
    {
        if (pattern == "*") return true;

        var regexPattern = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*")
            .Replace("\\?", ".") + "$";

        return Regex.IsMatch(value, regexPattern, RegexOptions.IgnoreCase);
    }
}

public enum PermissionResponse
{
    Allow,
    Deny,
    AllowAll,
    DenyAll
}
