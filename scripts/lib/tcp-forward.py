#!/usr/bin/env python3
"""Forward TCP connections from one address to another (no TLS, no parsing).

    tcp-forward.py <listen-host> <port> <target-host> [target-port]

Used to let agent containers reach a host service that listens on loopback only:
the service keeps 127.0.0.1, and this process listens on the docker bridge
gateway address (which is not the LAN) and relays to it. Bytes are copied as they
arrive, so streamed responses (SSE) are not buffered. Exits non-zero when it
cannot bind, so the caller can report it.
"""
import asyncio
import signal
import sys


async def pipe(reader, writer):
    try:
        while True:
            chunk = await reader.read(65536)
            if not chunk:
                break
            writer.write(chunk)
            await writer.drain()
    except (ConnectionError, asyncio.CancelledError):
        pass
    finally:
        try:
            writer.close()
        except Exception:
            pass


def main():
    if len(sys.argv) < 4:
        print(__doc__, file=sys.stderr)
        return 2
    listen_host, port, target_host = sys.argv[1], int(sys.argv[2]), sys.argv[3]
    target_port = int(sys.argv[4]) if len(sys.argv) > 4 else port

    async def handle(client_reader, client_writer):
        try:
            up_reader, up_writer = await asyncio.open_connection(target_host, target_port)
        except OSError:
            client_writer.close()
            return
        await asyncio.gather(
            pipe(client_reader, up_writer),
            pipe(up_reader, client_writer),
        )

    async def run():
        server = await asyncio.start_server(handle, listen_host, port)
        loop = asyncio.get_running_loop()
        stop = asyncio.Event()
        for sig in (signal.SIGTERM, signal.SIGINT):
            loop.add_signal_handler(sig, stop.set)
        async with server:
            await stop.wait()

    try:
        asyncio.run(run())
    except OSError as exc:
        print(f"tcp-forward: cannot listen on {listen_host}:{port}: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
