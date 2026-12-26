using System.Text;
using OpenMono.Config;
using OpenMono.Mcp;
using OpenMono.Tools;

namespace OpenMono.Commands;

/// <summary>
/// Top-level <c>openmono mcp-check</c> subcommand: connect every configured MCP server,
/// list the tools it exposes, then exit. Non-interactive, no agent boot, no LLM calls.
///
/// <para>Uses:</para>
/// <list type="bullet">
/// <item>verifying a server's config (url, transport, oauth, token_env, timeout) without
/// starting a conversation — especially useful for OAuth servers, where the sign-in URL
/// is printed and the loopback listener captures the redirect;</item>
/// <item>smoke-testing a newly added server before trusting it in a real session;</item>
/// <item>CI or scripts that need "are my MCP servers reachable and healthy?" as an
/// exit code (0 = all connected, 1 = any failure).</item>
/// </list>
/// </summary>
public static class McpCheckCommand
{
    /// <summary>Run <c>openmono mcp-check [--config path] [server ...]</c>.</summary>
    public static async Task<(string Output, int Code)> RunAsync(string[] args)
    {
        string? configPath = null;
        var onlyServers = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config" or "-c" when i + 1 < args.Length:
                    configPath = args[++i];
                    break;
                case "--help" or "-h":
                    return (Usage, 0);
                default:
                    onlyServers.Add(args[i]);
                    break;
            }
        }

        var config = ConfigLoader.Load(configPath: configPath);
        if (config.McpServers.Count == 0)
            return ("no MCP servers configured in settings.json (mcp_servers is empty)", 0);

        var selected = config.McpServers
            .Where(kv => onlyServers.Count == 0 || onlyServers.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        if (selected.Count == 0)
            return ($"no MCP servers match: {string.Join(", ", onlyServers)}", 2);

        var output = new StringBuilder();
        var failed = 0;

        using var manager = new McpServerManager(msg => output.AppendLine(msg));
        var registry = new ToolRegistry();
        var configs = selected.Select(kv => new McpServerConfig
        {
            Name = kv.Key,
            Command = kv.Value.Command,
            Args = kv.Value.Args,
            Env = kv.Value.Env,
            Enabled = kv.Value.Enabled,
            Url = kv.Value.Url,
            Transport = kv.Value.Transport,
            Headers = kv.Value.Headers,
            BearerToken = kv.Value.BearerToken,
            TokenEnv = kv.Value.TokenEnv,
            OAuth = kv.Value.OAuth == true,
            TimeoutSeconds = kv.Value.Timeout ?? 30,
        });

        output.AppendLine($"connecting to {selected.Count} MCP server(s)...");
        await manager.InitializeAsync(configs, registry, CancellationToken.None);

        // Report which servers actually connected, by looking at the registered tools.
        var connected = new HashSet<string>(
            registry.All
                .Where(t => t.Name.StartsWith("mcp__", StringComparison.Ordinal))
                .Select(t => t.Name.Split("__")[1]),
            StringComparer.OrdinalIgnoreCase);

        foreach (var name in selected.Keys)
        {
            if (!connected.Contains(name))
            {
                output.AppendLine($"  ✗ {name}: failed");
                failed++;
            }
            else
            {
                var tools = registry.All.Where(t => t.Name.StartsWith($"mcp__{name}__", StringComparison.Ordinal)).ToList();
                output.AppendLine($"  ✓ {name}: {tools.Count} tool(s)");
                foreach (var tool in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
                    output.AppendLine($"      - {tool.Name}");
            }
        }

        output.AppendLine(failed == 0
            ? "all MCP servers connected"
            : $"{failed} of {selected.Count} MCP server(s) failed");

        return (output.ToString(), failed == 0 ? 0 : 1);
    }

    private const string Usage = """
openmono mcp-check [--config <path>] [server ...]

Connect every configured MCP server (or only the named ones), list the tools each
exposes, and exit. Non-interactive: no agent boot, no LLM calls. OAuth servers run
their sign-in flow here — the authorize URL is printed and the loopback listener
captures the redirect, exactly as in a real session.

Options:
  --config, -c <path>   use this settings file instead of ~/.openmono/settings.json
  server ...            check only these servers (by name); default is all enabled ones

Exit codes:
  0  every checked server connected
  1  at least one server failed
  2  bad usage (no such server)

Examples:
  openmono mcp-check                     check all configured servers
  openmono mcp-check merofoundry         check just one
  openmono mcp-check --config /tmp/test.json
""";
}