using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 悬浮框三行读数（M13-C）：CPU 温度 / 风扇 / CPU 功耗。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么有"按龄降级"</b>：<see cref="SensorSnapshot"/> 没有时间戳，采样失败时快照中枢的
/// <c>Last</c> 不会被覆盖（这正是时效提示要的语义）。悬浮框若只认"最近一帧"，
/// 一次读失败之后它会永远显示旧数，而且看起来完全正常——比显示 <c>--</c> 危险得多。
/// </para>
/// <para>
/// <b>风扇只取一路、不求和</b>：370 上通道 2 是 CPU 风扇、通道 3 是底部 SSD 风扇，
/// 两路不代表同一组叶片，加起来是个不存在的数。优先 <c>fan.rpm.2</c>（本机型 CPU 风扇的实测通道），
/// 缺失时取第一路<b>有效</b>转速——与 <see cref="FanReadings"/> 里"通道号不是契约"的裁决同源。
/// </para>
/// </remarks>
internal sealed class FloatingWidgetViewModel : ObservableObject
{
    /// <summary>快照可用的最大年龄（毫秒，SDS v1.1 修订 4：超过 3 s 三行全 <c>--</c>）。</summary>
    public const long MaxAgeMs = 3000;

    /// <summary>风扇首选通道（370 实机 CPU 风扇；见 <see cref="FanReadings.CpuChannel"/>）。</summary>
    private const int PreferredFanChannel = FanReadings.CpuChannel;

    private SensorSnapshot? _snapshot;
    private long _publishedAt;

    /// <summary>CPU 温度行（<c>cpu.temperature.package</c>）。</summary>
    public string CpuText { get; private set; } = SensorValueText.Missing;

    /// <summary>风扇行（优先 <c>fan.rpm.2</c>，缺失取第一路有效转速）。</summary>
    public string FanText { get; private set; } = SensorValueText.Missing;

    /// <summary>功耗行（<c>cpu.power.package</c>）。</summary>
    public string PowerText { get; private set; } = SensorValueText.Missing;

    /// <summary>接收一帧新快照（由 <see cref="Services.SnapshotHub.Updated"/> 驱动）。</summary>
    /// <param name="snapshot">本拍快照。</param>
    /// <param name="publishedAt">发布时刻（<c>Environment.TickCount64</c> 毫秒）。</param>
    public void Apply(SensorSnapshot snapshot, long publishedAt)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        _snapshot = snapshot;
        _publishedAt = publishedAt;
        Update(publishedAt);
    }

    /// <summary>
    /// 按"现在"重算三行（定时器每秒调一次：没有新帧时也要能降级成 <c>--</c>）。
    /// </summary>
    /// <param name="now">当前时刻（与 <see cref="Apply"/> 的 <c>publishedAt</c> 同一时钟）。</param>
    public void Update(long now)
    {
        if (_snapshot is not { } snapshot || now - _publishedAt > MaxAgeMs)
        {
            SetTexts(SensorValueText.Missing, SensorValueText.Missing, SensorValueText.Missing);
            return;
        }

        SetTexts(
            SensorValueText.Number(snapshot.Value(SensorIds.CpuTemperaturePackage), Units.Celsius, 0),
            SensorValueText.Number(ResolveFanRpm(snapshot), Units.Rpm, 0),
            SensorValueText.Number(snapshot.Value(SensorIds.CpuPowerPackage), Units.Watt, 1));
    }

    /// <summary>风扇转速：首选通道 2，缺失则第一路有效读数（<b>不求和</b>）。</summary>
    /// <param name="snapshot">本拍快照。</param>
    /// <returns>转速；一路都没有时为 <c>null</c>。</returns>
    private static double? ResolveFanRpm(SensorSnapshot snapshot)
    {
        var preferred = FanReadings.ChannelRpm(snapshot, PreferredFanChannel);
        if (preferred is { } rpm && double.IsFinite(rpm))
        {
            return rpm;
        }

        foreach (var (_, candidate) in FanReadings.Read(snapshot))
        {
            if (candidate is { } value && double.IsFinite(value))
            {
                return value;
            }
        }

        return null;
    }

    private void SetTexts(string cpu, string fan, string power)
    {
        // 逐字段比较：每秒一次的重算不该在数值没变时把整块界面重画一遍。
        if (CpuText != cpu)
        {
            CpuText = cpu;
            OnPropertyChanged(nameof(CpuText));
        }

        if (FanText != fan)
        {
            FanText = fan;
            OnPropertyChanged(nameof(FanText));
        }

        if (PowerText != power)
        {
            PowerText = power;
            OnPropertyChanged(nameof(PowerText));
        }
    }
}
