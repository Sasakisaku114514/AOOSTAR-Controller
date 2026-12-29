using AOOSTAR.Linux;
using System;

var monitor = new LinuxMonitor();
Snapshot snapshot = await monitor.ReadAsync();
Console.WriteLine(snapshot.ToJson());
