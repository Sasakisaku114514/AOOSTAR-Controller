#!/usr/bin/python3 -IS
"""Read-only NEX 395 installation preflight. Never opens the SMU or loads a module."""
import platform
import sys
from pathlib import Path


def require(ok, detail):
    if not ok:
        raise ValueError(detail)


def check(root):
    def value(key):
        return (root / key).read_text(encoding="ascii").strip()

    ident = [value("sys/class/dmi/id/" + key) for key in ("product_name", "board_name", "bios_version")]
    require(ident == ["HCAIMAX-MI2", "HCAIMAX-MI2", "1.03"], "unverified board or BIOS")
    names = {line.partition(":")[2].strip().upper() for line in value("proc/cpuinfo").splitlines()
             if line.startswith("model name")}
    require(names == {"AMD RYZEN AI MAX+ 395 W/ RADEON 8060S"}, "unverified processor")

    def find(name):
        matches = [p for p in (root / "sys/class/hwmon").glob("hwmon*")
                   if (p / "name").read_text().strip() == name]
        require(len(matches) == 1, f"expected one {name} hwmon device, found {len(matches)}")
        return matches[0]

    fans = find("it8613")
    require(fans.resolve().parent.parent == root / "sys/devices/platform/it87.2608",
            "unexpected fan controller address")
    temp = int((find("k10temp") / "temp1_input").read_text())
    require(0 < temp < 125000, "CPU temperature unavailable")
    for channel in (2, 3):
        def pwm(suffix):
            return int((fans / f"pwm{channel}{suffix}").read_text())

        rpm = int((fans / f"fan{channel}_input").read_text())
        require(0 < rpm < 12000, f"tachometer {channel} unavailable")
        require(pwm("_enable") == 2, f"fan {channel} is already under manual control")
        require(30 <= pwm("_auto_start") <= 255, "invalid automatic start duty")
        points = [pwm(f"_auto_point{i}_temp") for i in (1, 2, 3)]
        require(points == sorted(points), "automatic temperature points out of order")
        for part in ("", "_auto_channels_temp", "_auto_point1_temp_hyst", "_auto_slope"):
            pwm(part)
        print(f"Fan {channel}: {rpm} RPM, automatic")
    print(f"CPU: {temp / 1000:.1f} C. Fan prerequisites present. SMU check deferred to service startup.")


if __name__ == "__main__":
    try:
        require(sys.platform == "linux" and platform.machine() == "x86_64", "requires Linux x86-64")
        check(Path("/"))
    except (OSError, ValueError) as error:
        sys.exit(f"Control unavailable: {error}")
