namespace AOOSTAR.Adapters.SuperIO;

/// <summary>
/// A02 uses one curve. Keep the first verified PWM as the protocol key, with
/// independent tachometers in the sensor stream. Only used inside one device gate.
/// </summary>
internal sealed class Nex395LinkedChannel : IFanControlChannel
{
    private readonly IFanControlChannel[] _fans;

    internal Nex395LinkedChannel(IEnumerable<IFanControlChannel> channels)
    {
        _fans = channels.Where(c => c.ControlIndex is 1 or 2).OrderBy(c => c.ControlIndex).ToArray();
    }

    private bool Complete => _fans is [{ ControlIndex: 1 }, { ControlIndex: 2 }];

    public bool RollbackOnFailure => true;
    public int ControlIndex => 1;
    public string ControlName => "NEX 395 PWM 1+2";
    public string TachName => "NEX 395 tach 1+2";
    public float MinSoftwareValue => _fans.Aggregate(30f, (min, fan) => Math.Max(min, fan.MinSoftwareValue));
    public float MaxSoftwareValue => _fans.Aggregate(100f, (max, fan) => Math.Min(max, fan.MaxSoftwareValue));

    public FanChannelMode Mode => _fans.Any(f => f.Mode == FanChannelMode.Software)
        ? FanChannelMode.Software
        : Complete && _fans.All(f => f.Mode == FanChannelMode.Default)
            ? FanChannelMode.Default
            : FanChannelMode.Undefined;

    // The same IT8613E PWM encoding is used on both outputs. Never treat a
    // single readback or the average of two divergent readings as confirmation.
    public float? CurrentPercent => Complete && _fans[0].CurrentPercent is float a &&
        float.IsFinite(a) && _fans[1].CurrentPercent == a ? a : null;

    private bool BothAutomatic => Complete && _fans.All(f => f.CurrentPercent is null)
        && Mode != FanChannelMode.Software;

    public int? TachIndex => Complete && _fans[0].TachIndex == 1 && _fans[1].TachIndex == 2 &&
        MinSoftwareValue < MaxSoftwareValue && (BothAutomatic || CurrentPercent.HasValue) ? 1 : null;

    public void SetSoftware(float percent)
    {
        if (TachIndex is null || !float.IsFinite(percent) || percent < MinSoftwareValue || percent > MaxSoftwareValue)
            throw new InvalidOperationException("NEX linked fan pair unavailable.");
        foreach (var fan in _fans)
            fan.SetSoftware(percent);
    }

    public void SetDefault()
    {
        // A lost tach must not prevent either PWM from returning to firmware.
        Exception? failure = null;
        foreach (var fan in _fans)
        {
            try { fan.SetDefault(); }
            catch (Exception ex) { failure ??= ex; }
        }
        if (failure is not null || !BothAutomatic)
            throw new InvalidOperationException("NEX linked firmware return incomplete.", failure);
    }
}
