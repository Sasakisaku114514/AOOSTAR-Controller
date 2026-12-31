using AOOSTAR.Domain;
using AOOSTAR.Domain.Power;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Sockets;

namespace AOOSTAR.Linux;

internal sealed record Limits(int Stapm, int Slow, int Fast)
{
    internal bool Within(Limits cap) => Stapm <= cap.Stapm && Slow <= cap.Slow && Fast <= cap.Fast;
    internal bool Valid => Stapm is >= 40 and <= 120 && Slow >= Stapm && Slow <= 120 && Fast >= Slow && Fast <= 140;
}

internal sealed record ControlRequest(string Action, int Mode = -1, int Watts = 0,
    int[]? Curve = null, long Confirm = 0);
internal enum FanStartup { Ask, Always, Never }
internal sealed record StartupStatus(bool RestorePower, FanStartup FanPolicy, int Power, int Watts, int Fan,
    bool PowerSkipped, bool FanSkipped, bool StorageError);
internal sealed record ControlReply(int Fan, int Power, Limits Limits, int Duty, long Revision,
    string Error = "", int[]? Curve = null, bool CanRestore = false, StartupStatus? Startup = null);
[JsonSerializable(typeof(ControlRequest))]
[JsonSerializable(typeof(ControlReply))]
internal partial class ControlJson : JsonSerializerContext;

internal static class NexControl
{
    internal const string Endpoint = "/run/aoostar-control/control.sock";
    internal static readonly PowerDefaults Board = PowerDefaults.Catalog.First(x => x.PresetTable == "nex395");
    internal static Limits Target(int mode, int watts = 0)
    {
        if (mode == 3 && watts >= Board.HardMinW && watts <= Board.HardMaxW)
        {
            var c = Board.ResolveCustomTarget(new(watts, watts, watts));
            return new((int)c.StapmW!.Value, (int)c.PptSlowW!.Value, (int)c.PptFastW!.Value);
        }
        if (mode is < 0 or > 2 || watts != 0) throw new ArgumentException();
        var p = Board.Presets[mode];
        return new((int)p.StapmW, (int)p.PptSlowW, (int)p.PptFastW);
    }

    internal static int Tier(Limits watts) => Enumerable.Range(0, 3).First(i => watts.Within(Target(i)));
    internal static int Identify(Limits watts) => Enumerable.Range(0, 3).FirstOrDefault(i => Target(i) == watts, 3);
    internal static int[] Template(int mode) => FanCurvePresets.All[mode].Points
        .SelectMany(p => new[] { (int)p.TempC, (int)p.DutyPercent }).ToArray();

    internal static FanCurve Curve(int mode, int[]? points)
    {
        if (mode is >= 0 and <= 2 && points == null) return FanCurvePresets.All[mode].Curve;
        if (mode != 3 || points == null || points.Length % 2 != 0 ||
            points.Length / 2 is < FanCurve.MinPoints or > FanCurve.MaxPoints ||
            points[^2] != 100 || points[^1] != 100 || points[0] > 40)
            throw new ArgumentException();
        var pairs = points.Chunk(2).Select(p => new FanCurvePoint(p[0], p[1])).ToArray();
        if (pairs.Any(p => p.TempC is < 10 or > 100 || p.DutyPercent < 30) ||
            pairs.Zip(pairs.Skip(1)).Any(p => p.First.DutyPercent > p.Second.DutyPercent) ||
            !FanCurve.TryCreate(FanCurvePresets.ProductionLimits, FanCurvePresets.MaxSlopePerDegree, pairs, out var curve, out _))
            throw new ArgumentException();
        return curve!;
    }

    internal static bool NeedsConfirmation(int mode, FanCurve curve, Limits power)
    {
        int tier = Tier(power);
        if (mode != 3) return mode < tier;
        var compare = new FanCurveEvaluator(curve);
        return FanCurvePresets.All[tier].Points.Any(p => compare.Evaluate(p.TempC) < p.DutyPercent);
    }

    internal static async Task<ControlReply?> Call(ControlRequest request)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(request.Action == "status" ? 3 : 12));
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await client.ConnectAsync(new UnixDomainSocketEndPoint(Endpoint), deadline.Token);
            using var stream = new NetworkStream(client);
            await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(request, ControlJson.Default.ControlRequest), deadline.Token);
            client.Shutdown(SocketShutdown.Send);
            return await JsonSerializer.DeserializeAsync(stream, ControlJson.Default.ControlReply, deadline.Token);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or JsonException) { return null; }
    }
}
