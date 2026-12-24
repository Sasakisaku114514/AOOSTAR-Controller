using AOOSTAR.Domain;

namespace AOOSTAR.Adapters.Mock;

/// <summary>
/// Mock 传感器的一帧脚本。<see cref="Next"/> 按顺序推进，脚本用尽后<b>保持最后一值</b>
/// （不循环——循环会让「同一个坏值反复出现」这种场景难以表达，且采样时序不可预测）。
/// </summary>
/// <remarks>
/// 脚本里允许出现 <c>null</c>（缺失）与 <c>double.NaN</c>（坏值）：这两种是目标机上真实存在的形态，
/// Mock 的价值就在于能把它们稳定复现出来。
/// </remarks>
public sealed class MockSensor
{
    private readonly double?[] _script;
    private int _cursor;

    /// <summary>按规范 ID、类别、单位与至少一帧脚本创建。</summary>
    /// <param name="id">规范 ID，必须是「小写点分」形态（由契约测试把关）。</param>
    /// <param name="kind">传感器类别。</param>
    /// <param name="unit">单位（<c>°C</c> / <c>W</c> / <c>rpm</c> / <c>%</c> …）。</param>
    /// <param name="script">逐帧取值；不允许空脚本（空脚本会让「按脚本产出」变成「什么都不产出」）。</param>
    public MockSensor(string id, SensorKind kind, string unit, params double?[] script)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(script);
        if (script.Length == 0)
        {
            throw new ArgumentException("脚本至少需要一帧。", nameof(script));
        }

        Id = new SensorId(id);
        Kind = kind;
        Unit = unit;
        _script = script;
    }

    /// <summary>规范 ID。</summary>
    public SensorId Id { get; }

    /// <summary>类别。</summary>
    public SensorKind Kind { get; }

    /// <summary>单位。</summary>
    public string Unit { get; }

    /// <summary>
    /// 该传感器的<b>能力</b>判定（不是读数状态）。置为 <see cref="CapabilityState.Unsupported"/>
    /// 可复现「能力清单里有这一项但硬件没有」的形态，读数将恒为 <c>null</c> + <c>NotSupported</c>。
    /// </summary>
    public CapabilityState Capability { get; set; } = CapabilityState.Supported;

    /// <summary>当前帧（不推进游标）。</summary>
    public double? Current => _script[Math.Min(_cursor, _script.Length - 1)];

    internal double? Next()
    {
        var value = _script[_cursor];
        if (_cursor < _script.Length - 1)
        {
            _cursor++;
        }

        return value;
    }

    internal void Rewind() => _cursor = 0;
}
