# HANDOFF — MCP SSE + OAuth support for OpenMono (session restart 2026-12-23)

## Context

- Repo: fork of OpenMonoAgent.ai, cloned at **`/tmp/openmono-fork`** (remote: `https://github.com/saltydog101/OpenMonoAgent.ai.git`, branch `main` at `3a815f2`).
- **WARNING: all work is uncommitted in that clone.** If `/tmp` was wiped, the changes are gone; redo from the plan below. Commit early next session.
- Goal: add remote MCP server support (Streamable HTTP + legacy SSE) **with OAuth 2.1/PKCE** (the MeroFoundry flow), replacing/going beyond PR https://github.com/StartupHakk/OpenMonoAgent.ai/pull/92 which had no OAuth. User decision: build fresh on `main`, do NOT merge PR #92's other content (playbook auto-routing, OKF spec, Rust tools, multi-model tiers).
- User also asked: **timeout must be configurable** — done (`timeout` per server, seconds, default 30, 0/negative = forever).
- Stack: .NET 10 (SDK 10.0.403), `dotnet build OpenMono.sln`, tests in `src/OpenMono.Tests` (xUnit + FluentAssertions + NSubstitute). `TreatWarningsAsErrors=true`, so watch analyzer warnings.

## What is done (all changes present, uncommitted)

New files:
- `src/OpenMono.Cli/Mcp/IMcpClient.cs` — transport interface.
- `src/OpenMono.Cli/Mcp/McpHttpStreamableClient.cs` — remote client: streamable HTTP (default, protocol 2025-03-26, `Mcp-Session-Id` handling) + legacy HTTP+SSE (`transport: "sse"`, protocol 2024-11-05, endpoint-event handshake, responses on stream). Configurable per-request timeout. Internal test seam: `ConnectAsync(config, HttpMessageHandler, ct)`.
- `src/OpenMono.Cli/Mcp/McpTokenProvider.cs` — OAuth: RFC 8414 + RFC 9728 discovery, RFC 7591 dynamic registration (native, no secret), PKCE S256, loopback `HttpListener` redirect, browser open, token cache `~/.openmono/mcp-oauth/<server>/token.json` (0600), refresh. Internal ctor seam takes a store dir for tests.
- `src/OpenMono.Tests/Mcp/FakeMcpHttpHandler.cs` + `src/OpenMono.Tests/Mcp/McpHttpStreamableClientTests.cs` — 18 tests.

Modified:
- `src/OpenMono.Cli/Mcp/McpClient.cs` — implements `IMcpClient`.
- `src/OpenMono.Cli/Mcp/McpServerManager.cs` — `McpServerConfig` gains `Url/Transport/Headers/BearerToken/TokenEnv/OAuth/TimeoutSeconds/IsRemote`; branches stdio vs remote.
- `src/OpenMono.Cli/Mcp/McpToolAdapter.cs` — takes `IMcpClient`.
- `src/OpenMono.Cli/Program.cs` — passes new fields (`TimeoutSeconds = kv.Value.Timeout ?? 30`).
- `src/OpenMono.Core/Config/AppConfig.cs` — `McpServerSettings`: `command` now optional; adds `url`, `transport`, `headers`, `bearer_token`, `token_env`, `oauth`, `timeout`. JSON is snake_case (`JsonOptions.Default`), so settings keys are exactly those names.
- `src/OpenMono.Core/Config/ProjectHeldFields.cs` — trust summary shows "connects to: <url> (OAuth sign-in)" for remote servers.
- `docs/CONFIG.md` — `mcp_servers` section rewritten (stdio vs remote, OAuth, timeout).

## Test status at handoff

- `dotnet build OpenMono.sln`: **succeeds, 0 warnings/errors**.
- `dotnet test --filter "FullyQualifiedName~Mcp"`: **13 passed, 5 failed**.
- The 5 failures are a TEST FIXTURE bug, not product code: `FakeMcpHttpHandler` (and the custom handlers in `SessionId_IsCapturedAndSentOnLaterRequests`, `JsonRpcError_IsSurfacedOnTheCall`, `ResponseArrivingAsSseStream_IsParsed`, `TokenEnv_TakesPrecedenceOverBearerToken`) hardcode response `"id":"1"`, but the client increments request ids (1, 2, 3...) so anything after the first request times out after 30s. **Fix: make the fake echo the request's `id` back** (parse `id` from the posted body; for notifications no response is needed). Failing tests: LegacySse_Transport..., ResponseArrivingAsSseStream_IsParsed, JsonRpcError_IsSurfacedOnTheCall, TokenEnv_TakesPrecedenceOverBearerToken, SessionId_IsCapturedAndSentOnLaterRequests.

## Remaining steps

1. Fix the fake-handler id echo; rerun `dotnet test --filter "FullyQualifiedName~Mcp"` until green.
2. Run the full suite `dotnet test src/OpenMono.Tests` (config/trust tests touch `McpServerSettings` — `Command` became nullable; check nothing else broke).
3. Optional but planned: tests for `McpTokenProvider` (discovery/registration/token-exchange against a fake handler — needs a handler seam on the provider; it currently builds its own `HttpClient`).
4. Optional: end-to-end smoke against a real streamable-HTTP MCP server if available.
5. Commit on a branch (e.g. `feat/mcp-remote-sse-oauth`) and push to the fork; open PR against StartupHakk/OpenMonoAgent.ai referencing #92. Ask the user before pushing.

## Key design decisions (keep)

- `url` present ⇒ remote; otherwise stdio. `transport` only meaningful with `url` (`"http"` default, `"sse"` legacy).
- Auth precedence for remote: `oauth: true` wins; else `token_env` over `bearer_token`; else anonymous.
- Timeout: per-server `timeout` seconds; default 30; ≤0 disables. Error message names the setting.
- Tokens cached per server name under `~/.openmono/mcp-oauth/`; delete dir to force re-sign-in.

## Environment notes

- The OpenMono agent itself runs on llama.cpp endpoints (this session's model server). After restarting llama.cpp, the agent reconnects; no repo-side changes needed for that.
- Working dir of the *agent container* is `/workspace` (a different repo: MeroFoundry backend — do not touch it for this task). The fork lives in `/tmp/openmono-fork`.