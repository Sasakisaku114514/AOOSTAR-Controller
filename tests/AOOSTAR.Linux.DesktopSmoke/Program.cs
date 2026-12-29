using AOOSTAR.Linux;

// Screenshots use this separate test harness. No host readings are exported.
int samples = 0;
Task<Snapshot> Next(bool restart, CancellationToken token)
{
    token.ThrowIfCancellationRequested();
    Console.WriteLine($"Sample {++samples} restart={restart}");
    const long gib = 1L << 30;
    return Task.FromResult(new Snapshot(LinuxMonitor.Version, DateTimeOffset.UtcNow,
        "Ubuntu 24.04 LTS", "6.8.0-52-generic", "X64", false, "unconfirmed",
        "GEM12+ Pro", "2025-10-20", "AMD Ryzen 7 PRO 8845HS", 8, 16,
        samples % 2 == 0 ? 27.4 : 23.8, 32 * 1048576, 20 * 1048576,
        [
            new("k10temp", "hwmon1/temp1_input", "Tctl", 48.5, "°C"),
            new("amdgpu", "hwmon2/temp1_input", "edge", 41, "°C"),
            new("amdgpu", "hwmon2/power1_average", "PPT", 12.3, "W"),
            new("nvme", "hwmon3/temp1_input", "Composite", 36, "°C"),
            new("nct", "hwmon4/fan1_input", "CPU", 1620, "RPM")
        ],
        [new("card0", "1002:15bf", 14, 3 * gib / 4, 4 * gib)], 1, 0,
        new(960 * gib, 515 * gib, 420 * gib), ["card0-HDMI-A-1", "card0-DP-1"]));
}

double?[] history = [
    16, 17, 16, 18, 28, 26, 25, 24, 21, 28, 38, 36, 37, 33, 34, 32, 27, 25, 21, 23,
    17, 16, 15, 15, 13, 13, 18, 19, 23, 17, 15, 21, 23, 31, 36, 36, 33, 39, 44, 42,
    43, 44, 48, 49, 47, 32, 36, 29, 31, 28, 22, 23, 26, 28, 27, 35, 33, 26, 25
];
return Desktop.Run(Next, false, history);
