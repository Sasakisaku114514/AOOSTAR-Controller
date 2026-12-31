using System.Text.Json;
using System.Text.Json.Serialization;

namespace AOOSTAR.Linux.Control;

internal sealed record StartupPolicy(int Version, uint User, bool RestorePower, FanStartup FanPolicy,
    int Power, int Watts, int Fan, int[]? Curve, Limits? ApprovedAt)
{
    internal static StartupPolicy Default(uint user) => new(1, user, true, FanStartup.Never, -1, 0, -1, null, null);

    internal void Validate(uint user)
    {
        if (Version != 1 || User != user || !Enum.IsDefined(FanPolicy) ||
            Power == -1 && Watts != 0 || Fan == -1 && (Curve != null || ApprovedAt != null) ||
            ApprovedAt is { Valid: false }) throw new ArgumentException("Invalid startup policy");
        if (Power != -1) NexControl.Target(Power, Watts);
        if (Fan != -1) NexControl.Curve(Fan, Curve);
    }
}

[JsonSourceGenerationOptions(RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(StartupPolicy))]
internal partial class PolicyJson : JsonSerializerContext;

internal sealed class ControlSession(Controller controller, uint user, string path)
{
    private StartupPolicy saved = StartupPolicy.Default(user);
    private bool powerSkipped, fanSkipped, storageError;
    private ControlReply Status() => controller.Execute(new("status"));
    private ControlReply Report(ControlReply result) => result with
    {
        Startup = new(saved.RestorePower, saved.FanPolicy, saved.Power, saved.Watts, saved.Fan,
            powerSkipped, fanSkipped, storageError)
    };

    internal void Start()
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 4096) throw new IOException("Oversized startup policy");
            var policy = JsonSerializer.Deserialize(file, PolicyJson.Default.StartupPolicy)
                ?? throw new JsonException();
            policy.Validate(user);
            saved = policy;
        }
        catch (FileNotFoundException) { return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            storageError = true;
            Console.Error.WriteLine("Skipped unreadable or incompatible startup policy.");
            return;
        }

        if (saved.RestorePower && saved.Power >= 0)
            powerSkipped = !controller.RestorePower(saved.Power, saved.Watts);
        if (saved.FanPolicy == FanStartup.Always)
            fanSkipped = TakeOver(0).Error != "";
        Console.WriteLine($"Startup: power={(!saved.RestorePower || saved.Power < 0 ? "unchanged" : powerSkipped ? "skipped" : "restored")}, " +
            $"fans={saved.FanPolicy}, fanSkipped={fanSkipped}.");
    }

    private ControlReply TakeOver(long confirmation)
    {
        var current = Status();
        if (current.Error.Length > 0) return current;
        int mode = saved.Fan < 0 ? NexControl.Tier(current.Limits) : saved.Fan;
        var request = new ControlRequest("fan", mode, Curve: saved.Curve, Confirm: confirmation);
        var result = controller.Execute(request);
        // Only reuse explicit consent for this curve at the same or a lower power envelope.
        if (result.Error == "confirm" && saved.ApprovedAt != null && result.Limits.Within(saved.ApprovedAt))
            result = controller.Execute(request with { Confirm = result.Revision });
        return result;
    }

    private ControlReply Save(StartupPolicy next, ControlReply result)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            next.Validate(user);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next, PolicyJson.Default.StartupPolicy);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
            saved = next;
            storageError = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            storageError = true;
            Console.Error.WriteLine("Could not save startup policy.");
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return Report(result);
    }

    internal ControlReply Execute(ControlRequest request)
    {
        if (request.Action is "boot-power" or "boot-fan" or "takeover" or "take")
        {
            var current = Status();
            if (request.Watts != 0 || request.Curve != null || request.Action is not ("takeover" or "take") && request.Confirm != 0)
                return Report(current with { Error = "invalid" });
            switch (request.Action)
            {
                case "boot-power" when request.Mode is 0 or 1:
                    powerSkipped = false;
                    return Save(saved with { RestorePower = request.Mode == 1 }, current);
                case "boot-fan" when Enum.IsDefined((FanStartup)request.Mode):
                    fanSkipped = false;
                    return Save(saved with { FanPolicy = (FanStartup)request.Mode }, current);
                case "takeover" when request.Mode == -1 && saved.FanPolicy != FanStartup.Never && current.Fan < 0:
                case "take" when request.Mode == -1 && current.Fan < 0:
                    var applied = TakeOver(request.Confirm);
                    if (applied.Error.Length != 0) return Report(applied);
                    fanSkipped = false;
                    var policy = request.Action == "takeover" ? FanStartup.Always : saved.FanPolicy;
                    return Save(saved with { FanPolicy = policy, Fan = applied.Fan,
                        ApprovedAt = controller.ConfirmedReduction ? applied.Limits : null }, applied);
                default:
                    return Report(current with { Error = "invalid" });
            }
        }

        var result = controller.Execute(request);
        if (result.Error != "") return Report(result);
        if (request.Action == "reset")
        {
            powerSkipped = fanSkipped = false;
            return Save(StartupPolicy.Default(user), result);
        }
        if (!controller.CanRemember) return Report(result);

        fanSkipped = false;
        var next = saved with { Fan = result.Fan, Curve = result.Curve?.ToArray(),
            ApprovedAt = controller.ConfirmedReduction ? result.Limits : null };
        if (request.Action == "power")
        {
            powerSkipped = false;
            next = next with { Power = request.Mode, Watts = request.Watts };
        }
        return Save(next, result);
    }
}
