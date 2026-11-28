# Review notes (build against `21301d0`)

Spencer's review commit `21301d0` is the authority when these documents disagree. The panel does not install OpenMono. The setup wizard is the three configure steps in [screens.md](screens.md).

## Resolved here

1. **Docker bind.** [PLAN.md](PLAN.md) section 3.2 says `--panel` does not change binding: Docker keeps `BindAllInterfaces`, and outside a container the listener is loopback. Section 7 rule 1 and the binding row in [control-panel-plan.md](control-panel-plan.md) section 10 still said the panel forces loopback inside a container. Those two sentences now follow section 3.2. The loopback guard checks `Host` and `Origin`. It does not check the peer address, so the extension on the Docker bridge keeps working.

2. **Three wizard steps.** [screens.md](screens.md) (updated in `21301d0`) is role, connect-and-test, project. [control-panel-plan.md](control-panel-plan.md) section 7.1 still numbered a separate Test step, which read like a fourth step after the install step had been removed. It now describes the same three steps. Test is the button on Connect.

3. **Role had no route.** The wizard saves `role`, and Finish sets `wizard_complete`, but [api.md](api.md) only specified `GET /api/v1/panel/bootstrap`. `PUT /api/v1/panel/bootstrap` writes those two fields. No existing route was renamed.

4. **Discovery version.** [api.md](api.md) says a panel task replaces the hardcoded discovery version. The extension test and `scripts/acp-smoke.sh` expect `1.0.0`. Discovery stays `1.0.0`. Bootstrap carries the `VERSION` file and the git revision.

5. **Where events are recorded.** [PLAN.md](PLAN.md) sketches `FanoutSink` as an `IAcpEventSink`. The turn runner and the permission forwarder both write through `SseWriter`, including `done`, `error`, and `permission_request`. The sink records at that writer, so a resumed `GET .../events` sees the same frames the extension sees. A sink that only wrapped `IAcpEventSink` would drop `done`.

6. **Not installed.** `openmono panel` (the bash command) exits with "OpenMono is not installed on this computer. Install it first, then start the panel." when it cannot find a source tree or a published agent binary. A running panel never offers Install. Jobs return `424` `cli_missing`.

7. **HTTP mapping lives in the CLI.** The folder sketch lists `PanelEndpointMapper` inside `OpenMono.Panel`. The dependency rule says that library must not reference Kestrel. The library is plain C#. `src/OpenMono.Cli/Panel/PanelEndpoints.cs` maps `/api/v1/panel/*`.

8. **`Panel` is already a Spectre.Console type.** Adding the `OpenMono.Panel` namespace makes an unqualified `Panel` inside `namespace OpenMono` resolve to that namespace. `TerminalRenderer` constructs `Spectre.Console.Panel` by its full name. A using-alias does not win over the enclosing namespace.
