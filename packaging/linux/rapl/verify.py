"""Check the installed RAPL integration with one ordinary desktop-user sample."""

import argparse
import json
import math
import os
from pathlib import Path
import stat
import subprocess
import sys


def run(*args):
    return subprocess.check_output(args, text=True, timeout=10).strip()


def require(condition, message):
    if not condition:
        raise ValueError(message)


def check(executable):
    uid = os.geteuid()
    require(uid != 0, "Run as the desktop account, without sudo.")
    counter = Path("/sys/class/powercap/intel-rapl:0/energy_uj")
    require(not os.access(counter, os.R_OK), "This account can already read the raw counter.")
    node = Path("/run/aoostar-rapl.sock").lstat()
    require(stat.S_ISSOCK(node.st_mode) and node.st_uid == uid and stat.S_IMODE(node.st_mode) == 0o600,
            "The socket must be private to this account.")
    state = run("systemctl", "show", "aoostar-rapl.socket", "-p", "UnitFileState", "-p", "ActiveState",
                "-p", "ActiveEnterTimestampMonotonic", "-p", "WantedBy")
    fields = dict(line.split("=", 1) for line in state.splitlines())
    require(fields["UnitFileState"] == "enabled" and fields["ActiveState"] == "active" and
            "sockets.target" in fields["WantedBy"].split(), "Socket is not active and enabled at boot.")

    sample = json.loads(run(executable, "--json"))
    require(sample["hardwareWrites"] is False, "Expected a read-only monitor.")
    packages = [r for r in sample["sensors"] if r.get("domain") == "CpuPackage"]
    require(len(packages) == 1 and packages[0]["channel"] == "aoostar-rapl/package-0/average_mw"
            and packages[0]["unit"] == "W", "Missing or ambiguous RAPL helper reading.")
    watts = packages[0]["value"]
    require(type(watts) in (int, float) and math.isfinite(watts) and 0 <= watts <= 1000,
            "Invalid power value.")
    boot = next(int(row.split()[1]) for row in Path("/proc/stat").read_text().splitlines()
                if row.startswith("btime "))
    return {
        "boot_unix": boot,
        "socket_started_s_after_boot": int(fields["ActiveEnterTimestampMonotonic"]) / 1_000_000,
        "socket_enabled": True,
        "socket_private": True,
        "counter_mode": oct(stat.S_IMODE(counter.stat().st_mode)),
        "monitor": sample["version"],
        "sampled_utc": sample["sampledUtc"],
        "package_w": watts,
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("monitor", nargs="?", default="aoostar-linux")
    args = parser.parse_args()
    try:
        print(json.dumps(check(args.monitor), indent=2))
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as exc:
        sys.exit(f"RAPL check failed: {exc}")
