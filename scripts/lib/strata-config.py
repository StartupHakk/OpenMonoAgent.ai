#!/usr/bin/env python3
"""Update the run config (strata-*.json) Strata reads at start.

    strata-config.py <config.json> [--host H] [--port N] [--parallel N] [--ctx N]

The API key is read from the OM_STRATA_KEY environment variable, never from argv
(the process list is readable by every user). The file is replaced atomically and
is always left mode 0600, because it holds that key. Only keys that differ are
rewritten. Prints one line naming what changed; the key's value is never printed.
"""
import argparse
import json
import os
import sys
import tempfile


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("path")
    ap.add_argument("--host", default="")
    ap.add_argument("--port", default="")
    ap.add_argument("--parallel", default="")
    ap.add_argument("--ctx", default="")
    ap.add_argument("--label", default="strata")
    a = ap.parse_args()
    key = os.environ.get("OM_STRATA_KEY", "")

    try:
        with open(a.path) as f:
            cfg = json.load(f)
    except Exception:
        return 0
    if not isinstance(cfg, dict):
        return 0

    changed = []
    if a.host and cfg.get("host") != a.host:
        old = cfg.get("host")
        cfg["host"] = a.host
        changed.append("host=" + a.host + (" (was " + str(old) + ")" if old else ""))
    if key and cfg.get("api_key") != key:
        cfg["api_key"] = key
        changed.append("api key")
    if a.port:
        try:
            if cfg.get("port") != int(a.port):
                cfg["port"] = int(a.port)
                changed.append("port=" + a.port)
        except ValueError:
            pass
    if a.parallel:
        try:
            if str(cfg.get("parallel")) != str(int(a.parallel)):
                cfg["parallel"] = int(a.parallel)
                changed.append("parallel=" + a.parallel)
        except ValueError:
            pass
    if a.ctx:
        args = cfg.get("args") or []
        for flag in ("--max-context", "--ctx-size"):
            if flag in args:
                i = args.index(flag)
                if i + 1 < len(args) and args[i + 1] != str(a.ctx):
                    args[i + 1] = str(a.ctx)
                    changed.append("context")
                break

    mode = os.stat(a.path).st_mode & 0o777
    tighten = bool(cfg.get("api_key")) and (mode & 0o077) != 0
    if not changed and not tighten:
        return 0

    # Atomic replace; mkstemp creates the temp file 0600, so the key is never
    # readable by others, not even briefly.
    directory = os.path.dirname(os.path.abspath(a.path))
    fd, tmp = tempfile.mkstemp(prefix=".strata-cfg.", dir=directory)
    try:
        with os.fdopen(fd, "w") as f:
            json.dump(cfg, f, indent=1)
        os.chmod(tmp, 0o600)
        os.replace(tmp, a.path)
    except Exception:
        try:
            os.unlink(tmp)
        except OSError:
            pass
        raise
    what = ", ".join(changed + (["mode 0600"] if tighten else []))
    print("[" + a.label + "] run config updated (" + what + "): " + a.path)
    return 0


if __name__ == "__main__":
    sys.exit(main())
