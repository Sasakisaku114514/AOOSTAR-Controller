"""Serve one-second package averages. systemd opens the counter before dropping privileges."""

import os
from pathlib import Path
import select
import socket
import struct
import time

ZONE = Path("/sys/class/powercap/intel-rapl:0")
SECOND = 1_000_000_000


def now():
    return time.clock_gettime_ns(time.CLOCK_BOOTTIME)


def average(previous, current, limit, ns):
    if not SECOND <= ns <= 3 * SECOND or not (0 <= previous <= limit and 0 <= current <= limit):
        return None
    delta = current - previous
    if delta < 0:
        if previous < limit - limit // 10 or current > limit // 10:
            return None
        delta += limit
    mw = round(delta * 1_000_000 / ns)
    return mw if 0 <= mw <= 1_000_000 else None


def serve():
    if int(os.environ["LISTEN_PID"]) != os.getpid() or os.environ["LISTEN_FDS"] != "2":
        raise RuntimeError("Expected a systemd listener and a read-only counter")
    fds = {name: i for i, name in enumerate(os.environ["LISTEN_FDNAMES"].split(":"), 3)}
    listener = socket.socket(fileno=fds["listener"])
    owner = os.stat(listener.getsockname()).st_uid
    if (ZONE / "name").read_text().strip() != "package-0":
        raise RuntimeError("Not a package counter")
    limit = int((ZONE / "max_energy_range_uj").read_text())
    if limit <= 0:
        raise RuntimeError("Invalid counter range")

    def sample():
        return int(os.pread(fds["energy"], 64, 0)), now()

    last, start = sample()
    idle_until = start + 8 * SECOND
    result = None
    listener.setblocking(False)
    while now() < idle_until:
        if now() >= start + SECOND:
            value, end = sample()
            result = average(last, value, limit, end - start)
            last, start = value, end
        if result is None:
            time.sleep(max(0, (start + SECOND - now()) / SECOND))
            continue
        ready, _, _ = select.select([listener], [], [], max(0, (start + SECOND - now()) / SECOND))
        if not ready or now() >= start + SECOND:
            continue
        try:
            client, _ = listener.accept()
        except (BlockingIOError, ConnectionAbortedError):
            continue
        with client:
            client.setblocking(False)
            try:
                _, uid, _ = struct.unpack("3i", client.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
                if uid == owner:
                    client.sendall(f"v1 package-0 {result}\n".encode("ascii"))
                    idle_until = now() + 8 * SECOND
            except OSError:
                continue


if __name__ == "__main__":
    serve()
