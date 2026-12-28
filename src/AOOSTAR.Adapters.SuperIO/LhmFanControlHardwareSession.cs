using AOOSTAR.Adapters.Lhm;
using AOOSTAR.Infrastructure.Devices;
using LibreHardwareMonitor.Hardware;

namespace AOOSTAR.Adapters.SuperIO;

/// <summary>
/// 把 <see cref="ILhmDeviceSession"/> 桥到 <see cref="IFanControlHardwareSession"/>：
/// <b>本适配器唯一触碰 LibreHardwareMonitor 的地方</b>。
/// </summary>
/// <remarks>
/// <para>
/// <b>映射表只在这里注入（唯一注入点）</b>：provider 需要的是「这一路有没有转速反馈」，
/// 它从 <see cref="IFanControlChannel.TachIndex"/>/<see cref="IFanControlChannel.TachName"/> 读，
/// 不接收映射表本身。这样就不存在「两处必须注入同一张表」的隐形不变量——
/// 那条不变量一旦被违反，表现为「<c>TachName</c> 与 <c>TachIndex</c> 对不上」，
/// 只有在真机上才会发现。
/// </para>
/// <para>
/// <b>匹配每次都做，且分两步</b>：①按 <c>tree.HardwareName</c> 从候选表里挑芯片名相符的那一张；
/// ②再做<b>结构校验</b>——表里每个 tach 序号都必须真的存在对应的 <see cref="SensorType.Fan"/> 传感器，
/// 缺一个就<b>整表视为不匹配</b>（回到「全部不可写」）。
/// </para>
/// <para>
/// <b>为什么必须结构校验</b>：芯片名相同不等于接线相同。同一颗 IT8613E 在不同主板上，
/// <c>Control#2</c> 可能接的是另一个物理风扇，甚至那一路上根本没有风扇。只按芯片名匹配就下发，
/// 等于把控制写到「一台接线不同的机器」的错误通道上，而读回校验会因为读的是另一路而<b>照样通过</b>。
/// 宁可少开放控制，也不接受这种错误：因此这是 fail-closed 的整表拒绝，不是「跳过缺失的那一条」。
/// </para>
/// <para>
/// <b>不缓存匹配结果</b>：硬件对象可能被重建（驱动重载、唤醒重建），每次拿到 tree 都重新匹配，
/// 缓存会让能力清单停在旧硬件的映射上。
/// </para>
/// <para>
/// <b>不在这里收敛异常</b>：找不到控制硬件 → <c>ControlHardwareUnavailableException</c>；
/// 门忙 / 被抢占 → <see cref="DeviceAccessException"/>；<c>Update()</c> / <c>SetSoftware()</c> 的异常
/// 原样穿透。映射成 <see cref="AOOSTAR.Domain.ErrorCode"/> 是 provider 的职责——桥接层吞掉异常，
/// 写失败滑窗就没有东西可计数了（SDS §3.3 规则 5）。
/// </para>
/// </remarks>
public sealed class LhmFanControlHardwareSession : IFanControlHardwareSession
{
    private readonly ILhmDeviceSession _session;
    private readonly IReadOnlyList<SuperIoFanChannelMap> _maps;
    public Action<string>? RestoreTrace { get; init; }
    public bool GuardMacoFan { get; init; }

    /// <summary>按设备会话与 per-SKU 映射<b>注册表</b>创建桥接。</summary>
    /// <param name="session">LHM 设备会话（负责门与句柄生命周期）。</param>
    /// <param name="maps">
    /// 按实机身份选择的映射。未传或无匹配时不开放写入。
    /// 传空列表是合法的「什么都不认」——用于测试或「这台机器不该开放控制」的场景。
    /// <b>这是全系统唯一接收映射表的地方</b>：provider 只消费解析结果（<c>TachIndex</c>/<c>TachName</c>），
    /// 因此不需要「两处注入同一张表」。
    /// </param>
    public LhmFanControlHardwareSession(ILhmDeviceSession session, IReadOnlyList<SuperIoFanChannelMap>? maps = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        _session = session;
        _maps = maps ?? [];
    }

    /// <inheritdoc />
    /// <remarks>
    /// 「写 + 刷新 + 读回」必须在同一次门占用内完成，因此这里只暴露一个 op 入口而不是把
    /// <see cref="IFanControlHardware"/> 直接交出去（活句柄不能跨门使用，SDS §5.1）。
    /// </remarks>
    public Task<T> ExecuteAsync<T>(
        Func<IFanControlHardware, T> op,
        DeviceOpPriority priority,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(op);

        return _session.RunOnControlHardwareAsync(tree =>
        {
            if (!GuardMacoFan) return op(Adapt(tree));
            try { return MacoFanAccess.Execute(priority, ct, () => op(Adapt(tree))); }
            catch (DeviceAccessException ex)
            {
                try { RestoreTrace?.Invoke($"fan-isa:priority={priority}:code={ex.Code}"); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
                throw;
            }
        }, priority, ct);
    }

    /// <summary>把 LHM 硬件树包成不含 LHM 类型的抽象（每次门内调用新建，避免跨门缓存活句柄）。</summary>
    public async Task<StartupFanState> InspectStartupAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var state = await ExecuteAsync(InspectStartup, DeviceOpPriority.Fallback, ct).ConfigureAwait(false);
                if (state != StartupFanState.Unavailable) return state;
            }
            catch (Exception ex) when (ex is DeviceAccessException or ControlHardwareUnavailableException)
            {
                RestoreTrace?.Invoke("fan-startup:probe=" + ex.GetType().Name);
            }
            if (attempt < 2) await Task.Delay(150, ct).ConfigureAwait(false);
        }
        return StartupFanState.Unavailable;
    }

    internal static StartupFanState InspectStartup(IFanControlHardware hardware)
    {
        if (hardware.Channels.Count == 0 || hardware.Channels.Any(c => c.TachIndex is null))
            return StartupFanState.Unavailable;
        hardware.Refresh();
        var before = hardware.Channels.Select(c => c.CurrentPercent).ToArray();
        hardware.Refresh();
        var inherited = false;
        for (var i = 0; i < before.Length; i++)
        {
            var channel = hardware.Channels[i];
            var current = channel.CurrentPercent;
            if (channel.TachIndex is null || before[i] != current || current is not (null or >= 0 and <= 100))
                return StartupFanState.Unavailable;
            if (current.HasValue) inherited = true;
            else if (channel.Mode == FanChannelMode.Software) return StartupFanState.Unavailable;
        }
        return inherited ? StartupFanState.InheritedDuty : StartupFanState.Automatic;
    }

    private IFanControlHardware Adapt(LhmHardwareTree tree)
    {
        // 结构校验必须看**当前**的传感器集合，所以先刷新一次再说。
        //
        // 真机实测（2026-10-29，IT8613E）：LHM 的 Fan 传感器在第一次 Update() 之前根本没有进入
        // IHardware.Sensors（Update 时才会 ActivateSensor），于是「结构校验」在首帧看到的是
        // 「这台机器没有转速传感器」→ 整表被当成不匹配丢弃 → 首次探测报 writable=false、
        // 第二次却报 true（同一台机器、同一份配置）。这种「首帧少一路转速」的形态会被契约 16
        // （探测结果连续调用保持稳定）直接抓出来，但如果它没被抓到，用户看到的就是
        // 「有时候能手动控制、有时候不能」。
        tree.Hardware.Update();
        // RestoreAll also uses this view. Never expose an unverified board to default writes.
        if (tree.Hardware.HardwareType != HardwareType.SuperIO ||
            !SuperIoFanChannelMap.TryMatch(_maps, tree.HardwareName, out var candidate))
            throw new ControlHardwareUnavailableException("Unverified SuperIO or board");

        var nex = ReferenceEquals(candidate, SuperIoFanChannelMap.Nex395);

        // The linked channel retains both PWM handles for fallback even if a tach fails.
        return new LhmFanControlHardware(tree, candidate, Resolve(tree, candidate), nex, GuardMacoFan, RestoreTrace);
    }


    /// <summary>
    /// 为<b>这一次拿到的</b> tree 选出生效的映射：芯片名匹配 + 结构校验，任何一步不过都退回
    /// <see cref="SuperIoFanChannelMap.None"/>。
    /// </summary>
    /// <remarks>
    /// 刻意不缓存：硬件对象可能重建，缓存会把「上一台机器/上一版接线」的映射套到新 tree 上。
    /// </remarks>
    private static SuperIoFanChannelMap Resolve(LhmHardwareTree tree, SuperIoFanChannelMap candidate)
    {
        // fail-closed 结构校验：表里每个 tach 都必须在**这台机器**上真实存在对应的风扇传感器。
        // 缺一个就整表作废，不采用「跳过缺失项」——那会让其余通道继续按一张已被证伪的表下发，
        // 而证伪的前提恰恰是「这台机器的接线和证据里的不一样」。
        if (candidate.IsTrial || ReferenceEquals(candidate, SuperIoFanChannelMap.Nex395))
        {
            foreach (var (control, tach) in candidate.ControlToTach)
            {
                if (tree.Controls.Count(c => c.ControlIndex == control) != 1 ||
                    !tree.Hardware.Sensors.Any(s => s.SensorType == SensorType.Fan && s.Index == tach && s.Value is > 0 and < 6000))
                    return SuperIoFanChannelMap.None;
            }
        }

        return HasAllTachSensors(tree.Hardware, candidate)
            ? candidate
            : SuperIoFanChannelMap.None;
    }

    /// <summary>校验映射里的每个 tach 序号都有对应的 <see cref="SensorType.Fan"/> 传感器。</summary>
    private static bool HasAllTachSensors(IHardware hardware, SuperIoFanChannelMap map)
    {
        var present = new HashSet<int>();
        foreach (var sensor in hardware.Sensors)
        {
            if (sensor.SensorType == SensorType.Fan)
            {
                present.Add(sensor.Index);
            }
        }

        var required = map.ControlToTach;
        if (required is null)
        {
            // 未验证/畸形数据：当作「没有任何可确认的 tach」→ 整表不可用。
            return false;
        }

        foreach (var tach in required.Values)
        {
            if (!present.Contains(tach))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>一次门占用内的硬件视图；引用 LHM 活句柄，<b>只在 op 内部有效</b>。</summary>
    private sealed class LhmFanControlHardware : IFanControlHardware
    {
        private readonly LhmHardwareTree _tree;

        public LhmFanControlHardware(LhmHardwareTree tree, SuperIoFanChannelMap candidate, SuperIoFanChannelMap map, bool nex, bool guardMacoFan, Action<string>? restoreTrace)
        {
            _tree = tree;

            // map 已由 Resolve 做过「芯片名 + 结构」双重校验：这里拿到的要么是可信的表，
            // 要么是 None（全部通道不可写）。
            // Scope firmware restore to the same lanes as writes. Keep their handles
            // available for rollback if a tach drops out during manual operation.
            var physical = tree.Controls
                .Where(c => candidate.ControlToTach.ContainsKey(c.ControlIndex))
                .OrderBy(c => c.ControlIndex)
                .Select(c => (IFanControlChannel)new LhmFanControlChannel(c, map, tree, nex || candidate.IsTrial, guardMacoFan, restoreTrace));
            Channels = nex ? [new Nex395LinkedChannel(physical)] : physical.ToArray();
        }

        public string HardwareName => _tree.HardwareName;

        public IReadOnlyList<IFanControlChannel> Channels { get; }

        /// <summary>
        /// 刷新承载 <c>IControl</c> 的硬件对象<b>本身</b>。
        /// SuperIO 是子硬件，<c>Update()</c> 不会从父硬件向下传；读回值只在这个对象上刷新。
        /// </summary>
        public void Refresh() => _tree.Hardware.Update();
    }

    /// <summary>单个控制通道的 LHM 视图。</summary>
    private sealed class LhmFanControlChannel : IFanControlChannel
    {
        private readonly LhmControlChannel _source;
        private readonly bool _checkRestore;
        private readonly bool _guardMacoFan;
        private readonly Action<string>? _restoreTrace;
        private readonly IHardware _hardware;

        public LhmFanControlChannel(LhmControlChannel source, SuperIoFanChannelMap map, LhmHardwareTree tree, bool checkRestore, bool guardMacoFan, Action<string>? restoreTrace)
        {
            _source = source;
            _hardware = tree.Hardware;
            _checkRestore = checkRestore;
            _guardMacoFan = guardMacoFan;
            _restoreTrace = restoreTrace;

            if (map.TryGetTach(source.ControlIndex, out var tach))
            {
                TachIndex = tach;
                TachName = FindFanSensorName(tree.Hardware, tach);
            }
            else
            {
                TachIndex = null;
                TachName = string.Empty;
            }
        }

        public bool RollbackOnFailure => _checkRestore;
        public int ControlIndex => _source.ControlIndex;

        public string ControlName => _source.ControlName;

        public int? TachIndex { get; }

        public string TachName { get; }

        // Keep custom curves at or above the lowest duty used by the factory presets.
        public float MinSoftwareValue => _checkRestore ? Math.Max(30f, _source.MinSoftwareValue) : _source.MinSoftwareValue;

        public float MaxSoftwareValue => _source.MaxSoftwareValue;

        public FanChannelMode Mode => MapMode(_source.Control.ControlMode);

        /// <summary>
        /// 硬件读回的占空比（百分比）。<b>不是</b> <c>IControl.SoftwareValue</c>——后者是 LHM 自己缓存
        /// 「我写了多少」，拿它做写后校验等于「写完就报 Ok」（SDS §3.3 规则 2）。
        /// <c>null</c> = PWM 寄存器 bit7=1（固件自动模式），写入后即可读，属正常路径。
        /// </summary>
        public float? CurrentPercent => _source.Sensor.Value;

        public void SetSoftware(float percent)
        {
            // A previous process's PWM is usable for slope limiting, never as proof of automatic mode.
            if (_guardMacoFan) MacoFanAccess.CheckManualChannel(ControlIndex, TachIndex, CurrentPercent);
            _source.Control.SetSoftware(percent);
        }

        public void SetDefault()
        {
            var before = CurrentPercent;
            var mode = Mode;
            try
            {
                if (_guardMacoFan && mode != FanChannelMode.Software && before.HasValue)
                {
                    _hardware.Update();
                    var current = CurrentPercent;
                    if (current.HasValue)
                        Trace($"before={Duty(before)}:mode={mode}:final={Duty(current)}:reason=no-session-baseline");
                    MacoFanAccess.CheckBaseline(mode, current);
                }
                _source.Control.SetDefault();
                if (!_checkRestore) return;

                _hardware.Update();
                var first = CurrentPercent;
                // A busy ISA bus can leave the first update showing the old duty. Retry only the read.
                if (first.HasValue) _hardware.Update();
                var last = CurrentPercent;
                Trace($"before={Duty(before)}:mode={mode}:first={Duty(first)}:final={Duty(last)}:mode-after={Mode}");
                if (last.HasValue)
                    throw new InvalidOperationException("Fan control did not return to firmware.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace("failed=" + ex.GetType().Name);
                throw;
            }

            static string Duty(float? value) => value?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "null";
        }

        private void Trace(string detail)
        {
            try { _restoreTrace?.Invoke($"fan-restore:channel={ControlIndex}:{detail}"); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* Diagnostics must not affect rollback. */ }
        }

        private static FanChannelMode MapMode(ControlMode mode) => mode switch
        {
            ControlMode.Software => FanChannelMode.Software,
            ControlMode.Default => FanChannelMode.Default,

            // Undefined 及未来新增值一律落到 Undefined：不猜成 Default，否则「回退后是否真的交还固件」
            // 会被一个猜出来的 Default 判成功。
            _ => FanChannelMode.Undefined,
        };

        /// <summary>取同名硬件上 <c>SensorType.Fan</c> 且 Index 相同的传感器名；取不到用空串。</summary>
        private static string FindFanSensorName(IHardware hardware, int tachIndex)
        {
            foreach (var sensor in hardware.Sensors)
            {
                if (sensor.SensorType == SensorType.Fan && sensor.Index == tachIndex)
                {
                    return sensor.Name;
                }
            }

            return string.Empty;
        }
    }
}
