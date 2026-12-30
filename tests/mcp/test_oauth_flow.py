#!/usr/bin/env python3
"""Drive OpenMono's MCP OAuth flow against mock_mcp_server.py, headlessly.

The MCP client prints the authorize URL and then blocks on its loopback
listener, waiting for a browser to deliver the redirect. Normally a human
clicks through; here this script plays that browser:

  1. start the mock MCP server in "oauth" mode
  2. start `openmono` with a config that sets oauth: true for the mock
  3. read the authorize URL off the client's stdout
  4. fetch it, following the 302 to the client's loopback callback
  5. let the client finish the token exchange and connect

Then it checks the client authenticated (the mock counts requests and tool
calls) and prints a verdict. Exit code 0 means the flow worked.

Usage:
  python3 tests/mcp/test_oauth_flow.py [--keep]

--keep leaves the mock running for manual poking.
"""

import argparse
import json
import os
import re
import signal
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
MOCK = REPO_ROOT / "tests" / "mcp" / "mock_mcp_server.py"
CLI = REPO_ROOT / "src" / "OpenMono.Cli" / "bin" / "Release" / "net10.0" / "openmono"

AUTHORIZE_URL_RE = re.compile(r"(https?://\S*authorize\S*)")


def free_port() -> int:
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def wait_for_port(port: int, timeout: float = 10.0) -> bool:
    deadline = time.time() + timeout
    while time.time() < deadline:
        with socket.socket() as sock:
            sock.settimeout(0.5)
            if sock.connect_ex(("127.0.0.1", port)) == 0:
                return True
        time.sleep(0.1)
    return False


def fetch(url: str) -> str:
    """GET url following redirects; returns the final body."""
    with urllib.request.urlopen(url, timeout=10) as response:
        return response.read().decode(errors="replace")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keep", action="store_true", help="leave the mock running")
    parser.add_argument("--cli", default=str(CLI), help="path to the openmono binary")
    args = parser.parse_args()

    if not Path(args.cli).exists():
        print(f"FAIL: openmono binary not found at {args.cli}\n"
              f"      build first: dotnet build src/OpenMono.Cli -c Release", file=sys.stderr)
        return 2

    mock_port = free_port()
    home = Path(tempfile.mkdtemp(prefix="openmono-oauth-test-"))

    config = {
        "mcp_servers": {
            "mock-oauth": {
                "url": f"http://127.0.0.1:{mock_port}/mcp",
                "oauth": True,
                "timeout": 20,
            }
        }
    }
    config_path = home / "settings.json"
    config_path.write_text(json.dumps(config, indent=2))

    env = dict(os.environ)
    env["HOME"] = str(home)
    env["OPENMONO_DATA_DIR"] = str(home / "data")

    mock = subprocess.Popen(
        [sys.executable, str(MOCK), "--mode", "oauth", "--port", str(mock_port), "--verbose"],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )

    cli = None
    try:
        if not wait_for_port(mock_port):
            print("FAIL: mock server never came up", file=sys.stderr)
            return 1

        print(f"mock listening on 127.0.0.1:{mock_port}")

        cli = subprocess.Popen(
            [args.cli, "--config", str(config_path), "--classic", "--no-acp"],
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            env=env,
            bufsize=1,
        )

        # The client prints the authorize URL and then blocks on its loopback
        # listener. Grab the URL, then be the browser that opens it.
        authorize_url = None
        deadline = time.time() + 30
        while time.time() < deadline and authorize_url is None:
            line = cli.stdout.readline()
            if not line:
                break
            print(f"  [client] {line.rstrip()}")
            match = AUTHORIZE_URL_RE.search(line)
            if match:
                authorize_url = match.group(1)

        if authorize_url is None:
            print("FAIL: never saw an authorize URL on the client's stdout", file=sys.stderr)
            return 1

        print(f"\nacting as the browser: {authorize_url[:90]}...")
        try:
            body = fetch(authorize_url)
        except urllib.error.HTTPError as exc:
            print(f"FAIL: authorize request failed: {exc}", file=sys.stderr)
            return 1
        print(f"  [browser] redirect landed: {body.strip()[:80]}")

        # Let the client exchange the code and connect.
        deadline = time.time() + 30
        while time.time() < deadline:
            line = cli.stdout.readline()
            if not line:
                break
            print(f"  [client] {line.rstrip()}")
            if "Connected to mock-oauth" in line:
                break

        state = json.loads(fetch(f"http://127.0.0.1:{mock_port}/__test/state"))
        counts = state["counts"]
        print(f"\nmock counters: {json.dumps(counts)}")

        failures = []
        if counts.get("register", 0) < 1:
            failures.append("expected dynamic client registration")
        if counts.get("authorize", 0) < 1:
            failures.append("expected an authorize request")
        if counts.get("token_code", 0) < 1:
            failures.append("expected the authorization code to be exchanged")
        if counts.get("tokens_issued", 0) < 1:
            failures.append("expected a token to be issued")
        if counts.get("token_refresh", 0) != 0:
            failures.append(
                f"expected no token refresh during a fresh sign-in, saw {counts.get('token_refresh')}"
            )

        # The token cache lives under $HOME/.openmono/mcp-oauth/<server>/.
        token_file = home / ".openmono" / "mcp-oauth" / "mock-oauth" / "token.json"
        if not token_file.exists():
            failures.append(f"expected a cached token at {token_file}")
        else:
            print(f"token cache: {token_file} exists")
            mode = oct(token_file.stat().st_mode)[-3:]
            print(f"token cache permissions: {mode}")
            if mode not in ("600", "400"):
                failures.append(f"token cache is world/group readable ({mode}), expected 600")

        # A second run should reuse the cached token without a new sign-in.
        if not failures:
            authorize_before = counts.get("authorize", 0)
            cli2 = subprocess.Popen(
                [args.cli, "--config", str(config_path), "--classic", "--no-acp"],
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                text=True,
                env=env,
                bufsize=1,
            )
            reconnected = False
            deadline = time.time() + 30
            while time.time() < deadline:
                line = cli2.stdout.readline()
                if not line:
                    break
                if "Connected to mock-oauth" in line:
                    print(f"\nsecond run: {line.rstrip()}")
                    reconnected = True
                    break
            cli2.terminate()
            try:
                cli2.wait(timeout=5)
            except subprocess.TimeoutExpired:
                cli2.kill()

            if not reconnected:
                failures.append("second run did not reconnect from the cached token")
            else:
                state2 = json.loads(fetch(f"http://127.0.0.1:{mock_port}/__test/state"))
                if state2["counts"].get("authorize", 0) != authorize_before:
                    failures.append("second run re-ran sign-in instead of reusing the cached token")
                else:
                    print("second run reused the cached token (no new sign-in)")

        if failures:
            print("\nFAIL:", file=sys.stderr)
            for item in failures:
                print(f"  - {item}", file=sys.stderr)
            return 1

        print("\nPASS: OAuth 2.1 + PKCE flow completed end to end")
        return 0

    finally:
        if cli and cli.poll() is None:
            cli.terminate()
            try:
                cli.wait(timeout=5)
            except subprocess.TimeoutExpired:
                cli.kill()
        if not args.keep and mock.poll() is None:
            mock.send_signal(signal.SIGTERM)
            try:
                mock.wait(timeout=5)
            except subprocess.TimeoutExpired:
                mock.kill()


if __name__ == "__main__":
    sys.exit(main())