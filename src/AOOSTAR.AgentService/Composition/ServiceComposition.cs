using System.Text.Json;
using AOOSTAR.AgentService.Host;
using AOOSTAR.AgentService.Safety;
using AOOSTAR.AgentService.ServiceControl;
using AOOSTAR.Infrastructure.Storage;
using AOOSTAR.Adapters.Lhm;
using AOOSTAR.Adapters.Smu;
using AOOSTAR.Adapters.Smu.Detectors;
using AOOSTAR.Adapters.Smu.PawnIo;
using AOOSTAR.Adapters.SuperIO;
using AOOSTAR.Application.Control;
using AOOSTAR.Application.Diagnostics;
using AOOSTAR.Application.Lease;
using AOOSTAR.Application.Power;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Application.Safety;
using AOOSTAR.Application.State;
using AOOSTAR.Application.Telemetry;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;
using AOOSTAR.Infrastructure;
using AOOSTAR.Infrastructure.Audit;
using AOOSTAR.Infrastructure.Capability;
using AOOSTAR.Infrastructure.Devices;
using AOOSTAR.Infrastructure.Gpu;
using AOOSTAR.Infrastructure.Heartbeat;
using AOOSTAR.Infrastructure.Ipc;
using AOOSTAR.Infrastructure.Power;
using AOOSTAR.Infrastructure.Security;

namespace AOOSTAR.AgentService.Composition;

/// <summary>组合根的可覆盖项（测试与控制台模式用）。</summary>
public sealed record ServiceCompositionOptions
{
    /// <summary>生产默认。</summary>
    public static ServiceCompositionOptions Default { get; } = new();

    /// <summary>路径；<c>null</c> = <see cref="HostPaths.Default"/>。</summary>
    public HostPaths? Paths { get; init; }

    /// <summary>时钟；<c>null</c> = <see cref="TimeProvider.System"/>。</summary>
    public TimeProvider? Time { get; init; }

    /// <summary>诊断；<c>null</c> = 控制台诊断。</summary>
    public IHostDiagnostics? Diagnostics { get; init; }

    /// <summary>管道名覆盖；<c>null</c> = <see cref="ProtocolConstants.PipeName"/>。</summary>
    public string? PipeName { get; init; }

    /// <summary>
    /// 审计头存储覆盖；<c>null</c> = 生产实现 <see cref="RegistryAuditHeadStore"/>（注册表 <c>HKLM</c>）。
    /// </summary>
    /// <remarks>
    /// 存在的唯一理由是测试：验证「头缺失 + 链已有日志 → 服务仍能启动、写被拒绝」需要
    /// 构造一个读不到头的头存储，而测试进程不该去动本机 <c>HKLM\SOFTWARE\AOOSTARController\AuditHead</c>
    /// （既需要管理员，也会污染开发机的真实审计状态）。生产路径恒为 <c>null</c>。
    /// </remarks>
    public IAuditHeadStore? AuditHeadStore { get; init; }
}

/// <summary><b>唯一装配点</b>（SDS §5.4；M4-A / M4-B 的移交项全部在这里落地）。</summary>
/// <remarks>
/// <para>
/// 本类存在的唯一理由是「同一个依赖只被接线一次」。M4-A/M4-B 的移交项全是
/// <b>漏接线不会崩、只会静默失效</b> 的形态，因此每一条都在下面标出对应的移交项编号，
/// 并由 <see cref="VerifyWiringOrFailFast"/> 做一次点名核对。
/// </para>
/// <para>
/// 逐条对照（**改动本文件前先读这张表**）：
/// </para>
/// <list type="number">
/// <item><b>M4-B 移交项 1</b>：<c>new RequestDispatcher(...)</c> 必须传
/// <see cref="ILeaseCredentialSource"/>，生产 = <c>new LeaseServiceCredentialSource(leases)</c>。
/// 可空等于允许某装配点忘接线 → 同会话的第二条连接可以写硬件（M4-B 审核实测过这个漏洞）。</item>
/// <item><b>M4-B 移交项 2</b>：<c>PipeServer</c> 的 <c>time:</c> 必须传宿主时钟，
/// 否则 A4 的单连接寿命/预认证时长会用系统时钟 —— 行为正确但与 1 Hz tick 不同源，测试无法复现。</item>
/// <item><b>M4-B 移交项 3</b>：<c>ControlWorker</c> 的 <c>Action&lt;string&gt;? audit</c> 必须接到
/// <c>AuditWriter.Append(now, "service", op, result, code)</c>，否则状态迁移与回退失败不落审计链。</item>
/// <item><b>M4-A 移交项 1</b>：1 s tick 调 <c>LeaseService.EvaluateExpiry()</c> 并消费
/// <c>TryConsumeLost()</c> → 投一次 <c>LeaseLostEvent</c>（落在 <see cref="HostTick"/>）。</item>
/// <item><b>M4-A 移交项 2</b>：<c>write-unattributed:</c> 只进指标/日志，<b>不进持久审计链</b>——
/// 因此 <see cref="WriteFailureTracker"/> 的 <c>audit</c> 钩子接的是诊断，不是 <c>AuditWriter</c>。</item>
/// <item><b>M4-A 移交项 3</b>：<c>LeaseService</c> 的 <c>onLeaseChanged</c> 必须接到
/// <c>StateStore.UpdateLease</c>（否则 <c>state.get</c> 在 acquire 之后仍返回 <c>lease:null</c>），
/// 否则 <c>ControlWorker</c> 的构造期自检会直接抛。</item>
/// </list>
/// <para>
/// <b>为什么分派器每个端点重建</b>：见 <see cref="PipeServerEndpoint"/> 的注释 ——
/// <c>PipeServer.DisposeAsync</c> 会把注入的分派器（及其写队列）一起释放，
/// 而端点要能在管道故障后被替换掉。
/// </para>
/// </remarks>
public sealed class ServiceComposition : IAsyncDisposable
{
    /// <summary>手动控制的能力 id（SDS §3.3 规则 1 / §4.5）。</summary>
    /// <remarks>唯一定义在 <see cref="CapabilityFeatureIds"/>（M5 批次 1 审核修订 6），此处转发防字符串漂移。</remarks>
    public const string ManualFeatureId = CapabilityFeatureIds.ManualFeatureId;

    /// <summary>
    /// 看门狗回退的能力 id（M5 计划 §2.1 交付物 3）：Guardian 能力门控用它查
    /// <c>capability[FR-07.fan.fallback] == Supported</c>，只在 Supported 时才写硬件回退（§5.5 #70）。
    /// </summary>
    /// <remarks>唯一定义在 <see cref="CapabilityFeatureIds"/>（M5 批次 1 审核修订 6），此处转发防字符串漂移。</remarks>
    public const string FallbackFeatureId = CapabilityFeatureIds.FallbackFeatureId;

    private readonly LiveFacts _facts;
    private readonly IHostDiagnostics _diagnostics;
    private readonly ServiceAliveMutex _aliveMutex;
    private readonly MutableSuperIoModelSource _superIoModelSource;
    private readonly IVendorToolLock _vendorLock;
    private readonly IFaultInjector _faultInjector;

    private ServiceComposition(
        HostParts parts,
        IReadOnlyList<HostPart> wiring,
        LiveFacts facts,
        IHostDiagnostics diagnostics,
        ServiceAliveMutex aliveMutex,
        MutableSuperIoModelSource superIoModelSource,
        IVendorToolLock vendorLock,
        IFaultInjector faultInjector,
        AuditChainHealth auditHealth)
    {
        Parts = parts;
        Wiring = wiring;
        _facts = facts;
        _diagnostics = diagnostics;
        _aliveMutex = aliveMutex;
        _superIoModelSource = superIoModelSource;
        _vendorLock = vendorLock;
        _faultInjector = faultInjector;
        AuditHealth = auditHealth;
    }

    /// <summary>装配件（宿主直接消费）。</summary>
    public HostParts Parts { get; }

    /// <summary>装配自检用的清单（生产入口用它做 FailFast 核对）。</summary>
    public IReadOnlyList<HostPart> Wiring { get; }

    /// <summary>
    /// SuperIO 型号注入源（M5 批次 2/3 接线点）：provider 全开读到 SuperIO 硬件对象名后回填这里，
    /// <c>SuperIOPresent</c> 探测器据此复核（回填前恒为 null → 探测失败 → fail-closed）。
    /// </summary>
    public ISuperIoModelSource SuperIoModelSource => _superIoModelSource;

    /// <summary>厂商工具互斥锁：<b>组合根持有唯一实例</b>，风扇写与功耗写共用同一个句柄。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须唯一</b>：锁的语义是「本进程声明要写硬件」。若两处各建一个实例，第二次
    /// <c>TryAcquire</c> 会与自己的第一个句柄冲突（<c>FileShare.None</c>），表现为「本进程把自己锁在门外」——
    /// 控制环稳定只读。唯一实例 + 重入计数是唯一正确形态。
    /// </para>
    /// <para>
    /// 暴露出来是为了让宿主/诊断能读 <see cref="IVendorToolLock.UnavailableReason"/>：
    /// 「锁建立不起来」必须可观测，否则它只会表现为「功耗页点了没反应」。
    /// </para>
    /// </remarks>
    public IVendorToolLock VendorLock => _vendorLock;

    /// <summary>
    /// 故障注入器（仅诊断）：暴露它让排障与测试能回答「本会话注入了什么」——
    /// 若只能从管道行为反推，「数据是不是伪造的」就成了不可观测的事。
    /// </summary>
    public IFaultInjector FaultInjector => _faultInjector;

    /// <summary>
    /// 审计链健康状态（B7）：<c>IsAvailable=false</c> 表示「审计链不可用，写类 op 已被拒绝」，
    /// <see cref="AuditChainHealth.UnavailableReason"/> 带理由串（含
    /// <c>audit-head-missing-but-log-present:{chain}:seq={n}</c>）。
    /// </summary>
    public AuditChainHealth AuditHealth { get; }

    /// <summary>按选项装配全部组件。<b>不做任何硬件 IO</b>（打开设备发生在 <c>StartAsync</c>）。</summary>
    /// <exception cref="HostConfigurationException">settings.json 非法或审计目录不可用。</exception>
    public static ServiceComposition Build(ServiceCompositionOptions? options = null)
    {
        var o = options ?? ServiceCompositionOptions.Default;
        var paths = o.Paths ?? HostPaths.Default;
        var time = o.Time ?? TimeProvider.System;
        var diagnostics = o.Diagnostics ?? new FileDiagnostics(
            time,
            new ConsoleDiagnostics(time),
            Path.Combine(paths.LogDirectory, "agent-diagnostics.log"));

        // ── Alive 互斥体（M5）：构造即持有，随组合根 Dispose 释放；进程死亡时内核对象自动消失。
        // Global\ 前缀需要 SeCreateGlobalPrivilege：服务（LocalSystem）恒有，控制台模式与测试
        // 可能没有——回退到会话本地名（无前缀）保证「非特权环境也能跑起来」；
        // 回退只影响「同会话内其它进程能否看到」这条弱信号，且留诊断。
        //
        // 回退条件必须先区分 UAE 的两种来源（M5 批次 1 审核修订 5）：
        // ① 无 SeCreateGlobalPrivilege（Global 对象不存在，创建请求被拒）→ 真回退本地名；
        // ② Global 对象已存在但 ACL 拒绝打开（另一实例在运行 / 第三方占用）→ 此时静默回退
        //    本地名会造成「真实例持有 Global 名、本实例持有本地名」的双实例并存，语义错位，
        //    必须直接抛给服务入口 FailFast。
        // 用 GuardianAliveMutex.Exists 探测区分：它对 UAE 按在场处理（正好覆盖 ② 中
        // 「存在但连打开都被拒」的形态），对 WaitHandleCannotBeOpenedException 按缺席处理（= ①）。
        ServiceAliveMutex aliveMutex;
        try
        {
            aliveMutex = new ServiceAliveMutex();
        }
        catch (UnauthorizedAccessException)
        {
            if (GuardianAliveMutex.Exists(ServiceAliveMutex.GlobalMutexName))
            {
                throw new InvalidOperationException(
                    "已有服务实例在运行（" + ServiceAliveMutex.GlobalMutexName +
                    " 已存在但无权打开）：拒绝回退会话本地名（双实例是部署错误）。");
            }

            aliveMutex = new ServiceAliveMutex("AOOSTAR.AgentService.Alive");
            diagnostics.Warn("alive-mutex-fallback:local-name（Global\\ 需 SeCreateGlobalPrivilege）");
        }

        // 互斥体创建成功后，任何一步装配失败都必须先归还再抛：命名内核对象只要有存活句柄
        // 就不会被回收，泄漏的 Global\AOOSTAR.AgentService.Alive 会让同进程的下一次 Build
        // （配置错误 → 修复 → 重试，以及测试套件的并发用例）误判「已有服务实例在运行」。
        // 本方法同步执行，Dispose 在创建（持有）线程上调用，ReleaseMutex 成立。
        try
        {
            return BuildAfterAliveMutex(o, paths, time, diagnostics, aliveMutex);
        }
        catch
        {
            aliveMutex.Dispose();
            throw;
        }
    }

    /// <summary>Alive 互斥体已就位后的装配（<see cref="Build"/> 的后半段；异常由调用方归还互斥体）。</summary>
    private static ServiceComposition BuildAfterAliveMutex(
        ServiceCompositionOptions o,
        HostPaths paths,
        TimeProvider time,
        IHostDiagnostics diagnostics,
        ServiceAliveMutex aliveMutex)
    {
        var auditWriter = CreateAuditWriter(paths, o.AuditHeadStore);
        var audit = new ServiceAuditSink(auditWriter, diagnostics);

        var circuitBreaker = new CrashCircuitBreaker(
            paths.StartupCountDirectory,
            time,
            message => diagnostics.Warn(message));

        // ── 能力：探测器注册表（SDS v1.1 §18.7：补注册 SMU 两个探测器）。
        // 型号源未回填时探测恒失败 → 复核只会收紧、不会放宽（SDS §4.5 规则 4），方向安全。
        var superIoModelSource = new MutableSuperIoModelSource();

        // SMU 写通路的静态前提（三层硬闸 + 封印状态）在能力复核时只读判定；
        // G4/G5 的实测证据由 capability.json 的 state 承载，探测器只回答"能不能尝试"。
        var smuFamilyGate = new SmuFamilyGate();
        // 写门第二层（显式解锁）在服务进程内由"服务身份"承担：服务就是功耗写的生产主体，
        // 环境变量 AOOSTAR_ALLOW_SMU_WRITE 是给 PowerGate 之类的**诊断工具**防误写用的——
        // 服务启动早期温度/偏好可能一切就绪却因缺这个变量被拒（2026-11-04 V0.02 370 实测：
        // auto-done:NotSupported，审计 power-write-denied:env-gate）。
        // 防线不受损：编译期闸与型号闸（CPUID + ProductName 白名单，395 不在其中）仍在 provider 内生效。
        // 服务是功耗写的生产主体：解锁变量在本进程内视为已给（否则服务永远写不了）。
        // 但**紧急停写开关必须真的读环境**——它对服务与诊断工具一视同仁，是运维唯一的
        // "不卸载也能只读"手段（2026-11-13 审核 P1-4）。按变量名分流，不再无脑常量。
        var smuWriteGate = new SmuWriteGate(
            smuFamilyGate,
            name => ReadServiceWriteSwitch(name),
            channelCompiled: SmuWriteGate.IsChannelCompiled(),
            is64BitProcess: Environment.Is64BitProcess);
        var smuExecutor = PawnIoChannel.Create(
            new PawnIoModuleSource(),
            message => diagnostics.Info("smu:" + message));

        // 模块哈希/大小不符是 G1 No-Go：必须进审计链，不能只留在诊断日志里。
        if (!smuExecutor.IsModuleLoaded)
        {
            audit.TryAppend(time.GetUtcNow(), "power", "smu-module:" + smuExecutor.ModuleDetail, ErrorCode.NotSupported);
        }

        // 固件基线 store 全进程一份：provider（恢复目标）与 Service（确认闸）必须看到同一个
        // IsTrusted 缓存与同一个文件，两份实例会在 ACL 收紧判定上各记各的（M10-2 §8.8.3）。
        var powerBaseline = CreatePowerBaselineStore(diagnostics);

        // 2026-12-03：先解析一次本机白名单，供 provider 的硬夹与 gate 共用（避免两套真相）。
        // 7735U 行为 10–35 W；未命中/读不到即 null，provider 回落 30–70、gate 走只读。
        var powerDefaults = ResolvePowerDefaults();

        var smuProvider = new SmuPowerLimitProvider(
            new SmuMailbox(smuExecutor),
            smuWriteGate,
            time,
            audit: message => audit.TryAppend(time.GetUtcNow(), "power", message, ErrorCode.Ok),
            sealStore: PowerSealStore.Default,
            baselineStore: powerBaseline,
            defaults: powerDefaults);

        if (smuProvider.IsSealed)
            diagnostics.Info(smuProvider.TryReconcileStartupReduction()
                ? "power-reconcile:unchanged-reduction:samples=3:written=False"
                : "power-reconcile:held");

        var capabilities = new CapabilityBootstrap(
            paths,
            diagnostics,
            new RegistryTrustAnchorSource(),
            new DetectorRegistry(new IDetector[]
            {
                new SuperIoPresentDetector(superIoModelSource),
                new SmuFamilyGateDetector(smuFamilyGate),
                new SmuMailboxWritableDetector(
                    smuWriteGate,
                    () => smuProvider.IsSealed,
                    () => smuExecutor.IsModuleLoaded),

                // G5 证据未登记：本轮恒 Fail（SDS §18.7 "G5 后才可能 true"）。
                new SmuReadbackStableDetector(),
            }));

        // 启动即把「SMU 写入三要素」各记一行：闸 / 模块 / 封印。
        // 没有这三行时，"FR-05 声明 Supported 却只读"只能靠逐层猜
        // （2026-11-25 适配 Zen4 时实际卡在这里：能力档、白名单都对，就是写不了）。
        var gateVerdict = smuWriteGate.Evaluate();
        diagnostics.Info("smu-write-gate:"
            + (gateVerdict.Allowed ? "allowed:" : "denied:")
            + gateVerdict.Detail);
        diagnostics.Info("smu-module-loaded:" + smuExecutor.IsModuleLoaded);
        try
        {
            diagnostics.Info("smu-write-sealed:" + smuProvider.IsSealed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 封印状态读不出来不该拖垮启动；如实记一笔即可。
            diagnostics.Warn("smu-write-sealed:unreadable:" + ex.GetType().Name);
        }

        var settingsJson = ReadMachineSettings(paths, diagnostics);

        // ── 故障注入（M7 SDS §4/§6 的 fault=stale,rpm0,restorefail,loopfreeze，仅诊断）：
        // 由 machine settings 显式启用；没有 faultInjection 键时注入器不存在（纯透传）。
        // 启用/停用各落一条固定串审计，让「这条链上的数据是不是伪造的」永远可查。
        var faultInjector = CreateFaultInjector(settingsJson, audit, time);

        // ── GPU 适配器枚举（SDS #110）：构造不做 IO；LiveFacts 按 10 s 去抖惰性调用。
        string? detectedCpu = null;
        try
        {
            detectedCpu = MachineCatalog.DetectCpu(SmuFamilyGate.ReadProcessorName());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException
            or IOException or PlatformNotSupportedException or InvalidOperationException)
        {
            diagnostics.Warn("gpu:cpu-name-unavailable:" + ex.GetType().Name);
        }

        var gpuAdapterEnumerator = new GpuAdapterEnumerator();
        var facts = new LiveFacts(settingsJson, () => gpuAdapterEnumerator.Enumerate(detectedCpu), detectedCpu);
        var sessionMarker = new FileSessionStateMarker(paths.SessionStateFile, time, diagnostics);
        var heartbeat = new FileHeartbeatSink(new HeartbeatWriter(paths.HeartbeatFile));

        // ── 设备侧：门 → 会话 → 传感器 provider / 风扇桥接 / 功耗 stub。
        var gate = new DeviceAccessGate();
        var identity = smuFamilyGate.Evaluate();
        var fanModel = identity.FanModel;
        var session = new LhmDeviceSession(gate, fanModel, identity.PrimaryOnly);
        // WDDM 系统层温度：LHM 在本机两张 AMD 卡上都不产出温度（ADL 通道被驱动关掉），
        // 而任务管理器能显示——它走的是 D3DKMT 的内核性能数据，本类补的就是这条缺口。
        var sensorProvider = new LhmSensorProvider(gate, session, time, new NvmlGpuThermalSource(new WddmGpuThermalSource()));
        var fanMaps = SuperIoFanChannelMap.ForModel(fanModel, identity.PrimaryOnly);
        var fanHardware = new LhmFanControlHardwareSession(session, fanMaps) {
            RestoreTrace = diagnostics.Info,
            GuardMacoFan = fanModel == MachineModel.Maco,
        };
        var limits = new FanLimits(
            minPercent: FanLimits.MinAllowedPercent,
            maxPercent: 100.0,
            maxStepPerSecond: 5.0,
            staleTimeout: TimeSpan.FromSeconds(5));
        // ── 厂商工具互斥锁（SDS §8.4 / A-7：不共存，改为互斥）。
        // 这是本进程「要写硬件」的意图声明：所有写风扇 / 写功耗的路径都必须先拿到它。
        // 文件锁（不是 Mutex）：无属主、可跨线程释放、进程死亡由 OS 自动释放（M7 审核 P0-1）。
        var vendorLock = CreateVendorLock(diagnostics, audit, time);

        // ── 安全策略与关键温度监视器（M10-2 装配重排）：
        // 必须先于 power 门构造——温度闸的取数源（LiveFactsPowerTemperatureSource）同时引用
        // facts 与 temperatures，而 power 门把温度源注进 PowerLimitService。
        // 顺序倒过来 = 温度源构造时引用一个还不存在的监视器（编译不过，正好挡住回归）。
        var policy = SafetyPolicy.Default;
        var temperatures = new CriticalTemperatureMonitor(policy.CriticalSensors, policy);
        var powerTemperatureSource = new LiveFactsPowerTemperatureSource(facts, temperatures, policy, time);

        // ── 档位偏好存储（SDS v1.2 §8.6）：机器级文件，Service 写时机在硬件成功之后。
        var powerPresetStore = AOOSTAR.Infrastructure.Power.PowerPresetStore.Default;

        // 写路径统一套上互斥装饰器：控制环的 SetDutyAsync、回退执行器的 SetDefaultAsync、
        // 停机路径的 RestoreAllAsync 全部自动受管（不改进冻结名单里的 ControlWorker / DeviceAccessGate）。
        var fan = new VendorLockedFanControlProvider(
            new SuperIoFanControlProvider(fanHardware, limits) { MaintainCooling = true },
            vendorLock,

            // 常规写：与设备门的 WriteTimeout 同量级。控制环 1 Hz，抢锁不能吃掉一整拍。
            writeWait: TimeSpan.FromMilliseconds(200),

            // 回退：安全路径，值得多等一会儿；失败会升级成 FallbackFailedEvent 引来 Guardian。
            fallbackWait: TimeSpan.FromSeconds(1),
            audit: message => audit.TryAppend(time.GetUtcNow(), "vendor-lock", message, ErrorCode.Ok));
        var power = CreatePowerGate(
            smuProvider,
            vendorLock,
            time,
            audit,
            diagnostics,
            powerTemperatureSource,
            powerBaseline,
            powerPresetStore,
            powerDefaults);

        // ── 档位自动恢复 + 基线捕获（SDS v1.2 §8.6 / §8.7.3）：宿主在启动步骤 4 之后、
        // IPC 监听之前调用一次。判定全部在组件内，组合根只负责把同源依赖接齐：
        // 同一个 provider（读当前值）、同一个 seal inspector（pending 四态）、
        // 同一个基线 store（捕获 + 判据）、同一个门（双闸语义不旁路）。
        var powerAutoRestore = new PowerPresetAutoRestore(
            smuProvider,
            PowerSealStore.Default,
            powerBaseline,
            powerPresetStore,
            power,
            time,
            audit: message => audit.TryAppend(time.GetUtcNow(), "power", message, ErrorCode.Ok),
            trace: message => diagnostics.Info("power-restore:" + message),
            defaults: powerDefaults)
        {
            PreviousFanSessionUnsafe = sessionMarker.PreviousState is ControlState.Locked or ControlState.Manual
        };
        var devices = new DeviceStack(session, sensorProvider, fan, gate, diagnostics);
        var driverProbe = new LhmDriverProbe(session);

        // ── GPU 主动重扫（gpu.rescan）：会话重开硬件树 + 既有采样入口取一帧 + 事实汇集刷新。
        // 三件依赖都在这一行之上就位：会话（重开）、设备栈（取帧）、事实（列表唯一写入点）。
        // 放在这里而不是在分派器里另建：分派器每连接一份，而这个服务无状态、必须跨连接共享同一个会话。
        var gpuRescan = new GpuRescanService(session, devices, facts);

        var smartDetail = new NativeSmartDetail(new StorageSmartProbeSource());

        // ── 应用层：状态快照 / 租约 / 温度窗口 / 写失败滑窗 / 状态机 / 控制编排。
        // policy 与 temperatures 已在上方（power 门之前）构造：温度闸的装配重排（M10-2）。
        var state = new StateStore();

        // 曲线泵的 lease 挂点回填位（见下方 onLeaseChanged 的注释；先于租约服务声明，
        // 因为通知委托在构造期就要引用它，而曲线泵依赖控制环、创建在后）。
        Action<LeaseView?>? onLeaseChangedExtra = null;

        var leases = new LeaseService(
            LeaseOptions.Default,
            time,
            audit: message => audit.TryAppend(time.GetUtcNow(), "lease", message, ErrorCode.Ok),

            // M4-A 移交项 3：租约视图必须在每次 acquire/renew/release/到期后立刻可见
            // （updateLease 返回 bool，这里只关心副作用）。漏接这条时 ControlWorker 的
            // 构造期自检会直接抛，所以它不是一个「可以被忘记」的接线点。
            // 曲线泵的 Reset 挂点（a）在 curvePump 创建后回填到 onLeaseChangedExtra
            // —— LeaseService 的通知是单播委托，组合根在这里合成多播。
            onLeaseChanged: view =>
            {
                state.UpdateLease(view);
                onLeaseChangedExtra?.Invoke(view);
            });

        // M4-A 移交项 2：write-unattributed 的钩子只进诊断，**不进审计链**。
        var writeFailures = new WriteFailureTracker(policy, message => diagnostics.Warn(message));

        var coordinator = new ControlCoordinator();
        var fallback = new DeviceFallbackExecutor(devices, audit, diagnostics, time);

        var controlWorker = new ControlWorker(
            coordinator,

            // restorefail 注入包在回退执行器外侧：ControlWorker 看到的是「未写」结果，
            // 真实硬件一个字节都不动（数据流注入，控制逻辑零改动）。
            FaultInjection.WrapFallbackExecutor(fallback, faultInjector),
            state,
            temperatures,
            writeFailures,
            leases,
            fan,
            time,
            capabilitySupported: () => facts.CapabilityState(ManualFeatureId) == CapabilityState.Supported,
            audit: message => audit.TryAppend(time.GetUtcNow(), "control", message, ErrorCode.Ok))
        {
            MaintainCooling = fanMaps.Count > 0,
        };

        smuProvider.WriteCondition = () => state.Snapshot.PowerCondition(
            controlWorker.IsFallingBack, controlWorker.CanRequestUnlock);

        // ── 曲线泵（M7b1 方案 C）：自有 1 Hz 节拍消费采样帧，经 §7.3 四道门后
        // 经 ControlWorker.SetManualTargetAsync 下发（唯一写入口，不直连 provider）。
        // 生产默认 profile 关闭（Enabled=false）：曲线接管必须由用户显式开启（SDS §7.7
        // 二次确认），装配期就开着等于安装即接管风扇。profile 持久化与「换实例」入口
        // 在 M7b1 UI 里程碑接入，换实例必须经 FanCurvePump.SwapCurve（内部带 Reset）。
        var curvePump = new FanCurvePump(
            new FanCurveService(FanCurveProfile.CreateDefault()),
            controlWorker,
            currentLease: () => leases.Current,
            capabilitySupported: () => facts.CapabilityState(ManualFeatureId) == CapabilityState.Supported,
            policy.CriticalSensors,
            time,
            trace: message => diagnostics.Info("curve:" + message),

            // N10：审计不可用时只留诊断，不停泵（散热优先，SDS §6.2）。
            audit: message => audit.TryAppend(time.GetUtcNow(), "curve", message, ErrorCode.Ok));

        // 挂点 a：lease 换手（获取/丢失/被抢占）→ 曲线 Reset。只在持有者身份变化时复位：
        // renew 只刷新到期时间，档位历史仍可信（判定在 CurveResetPolicy，纯函数有测试）。
        var lastLeaseHolder = -1;
        onLeaseChangedExtra = view =>
        {
            var holder = view?.HolderSessionId ?? -1;
            var previous = Interlocked.Exchange(ref lastLeaseHolder, holder);
            if (previous != holder)
            {
                curvePump.RequestReset();
            }
        };

        // ── 固件接管检测器（F-4，SDS #107）：与曲线泵同处创建、随采样一起启停。
        // 只读（ProbeAsync 读模式 + ReadDutyAsync 读回）+ 只投既有事件（ControlWorker.PostAsync），
        // 控制环/状态机/写入口全部零改动。生命周期挂在 TelemetrySamplingLoop 上：
        // 采样停则检测停——采样停了就没有「我们还在控制」的证据，继续报接管只会误停。
        // 判据 = 显式 Default（370 实测 manual 期间恒 Unknown，见 FanTakeoverMonitor 类型注释）
        //   ∧ 读回偏离 ControlWorker.LastAppliedPercent（联合证据：聚合模式在多通道机器上会误报）。
        var takeoverMonitor = new FanTakeoverMonitor(
            fan,
            controlWorker,
            capabilitySupported: () => facts.CapabilityState(ManualFeatureId) == CapabilityState.Supported,
            time,
            audit: message => audit.TryAppend(time.GetUtcNow(), "fan-takeover", message, ErrorCode.Ok));

        // 挂点 b：AfterHandle 合成多播（不改 ControlWorker.AfterHandle 的单播语义——
        // 它仍只是「每次 Handle 之后的回调」，这里只是把两件都该做的事放进同一个回调）。
        // 回退（交还固件）/ 离开 Manual（含固件接管、解锁、停机收敛）/ 挂起唤醒之后，
        // 档位历史不再可信（判定在 CurveResetPolicy）。
        controlWorker.AfterHandle = (e, change) =>
        {
            sessionMarker.Record(change.ManualEntryBlocked ? ControlState.Locked : change.To);
            if (CurveResetPolicy.ShouldResetAfterHandle(e, change))
            {
                curvePump.RequestReset();
            }
        };

        var control = new ControlWorkerLoop(controlWorker);

        // ── fan.preset 的应用入口（SDS #109）：泵实例 + 关键传感器集合都在这条装配线上，
        // 组合根把它们收成端口交给分派器（分派器不碰泵、不碰配置）。
        var presetApplier = new FanCurvePresetApplier(curvePump, facts, policy.CriticalSensors);

        // GPU 列表逐帧推进（SDS §3.3）：把 actions 显式交给桥，而不是让桥去 cast 事实对象——
        // 漏接线时编译不过（列表为空是「所有卡都拔了」的合法形态，静默失效无法从数据上分辨）。

        // stale / rpm0 注入包在泵的传感器输入外侧（DeviceStack 仍持原始 provider——
        // 重建句柄走真实设备，注入只伪造「读到的数据」，不破坏设备生命周期）；
        // loopfreeze 注入包在帧出口（bridge.OnFrame）外侧。
        // 帧出口合成多播：同一帧既喂控制事件桥（既有链路），又喂曲线泵（M7b1 方案 C）。
        // 多播放在注入内侧、泵外侧：loopfreeze 生效时两路同时拿不到新帧（L-1 判死与曲线
        // 冻结同步），注入对两条消费方在形状上不可区分。
        // 未启用时 Wrap* 原样返回内层实例：生产默认路径上没有这层对象（零开销透传）。
        // ── 关键温度短时保留（370 真机缺陷修复）：NVMe 复合温度经 LHM 间歇单拍读空，
        // 会让 CriticalTemperatureMonitor 的连续有效窗口被打断（Auto 态 takeover 恒超时）、
        // sense.read 缺键（UI 显示 --）。装饰器在最内层（贴真实 provider），注入器包在外面
        // —— fault=stale 伪造的数据不会被保留层"治好"，诊断注入保持全部效力。
        var lastCpuRetryLog = DateTimeOffset.MinValue;
        var retentionProvider = new CriticalTemperatureRetentionProvider(sensorProvider, policy.CriticalSensors, policy, time)
        {
            ReadCpuOnly = async ct =>
            {
                var start = time.GetUtcNow();
                SensorReading? sample = null;
                string? failure = null;
                try { sample = await session.ReadCpuPackageOnlyAsync(time, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { failure = ex.GetType().Name; }
                var end = time.GetUtcNow();
                if (end - lastCpuRetryLog >= TimeSpan.FromSeconds(10))
                {
                    lastCpuRetryLog = end;
                    diagnostics.Info($"sampling:cpu-only:has-value={sample?.Value.HasValue == true}:ms={(long)(end-start).TotalMilliseconds}:error={failure ?? "none"}");
                }
                return sample;
            }
        };

        // ── 非关键读数长时保留（V0.07 #1/#5）：本拍读空 → 补最近一次有效值（30 min，带原时间戳）。
        // 位置：关键温度装饰器**外侧**（两层窗口不同：5 s 安全 / 30 min 展示）、故障注入**内侧**
        // （fault=stale 伪造的陈旧帧不能被本层"治好"，否则 §4 的变异②失去意义）。
        var sensorRetention = new SensorRetentionProvider(retentionProvider, policy.CriticalSensors, time);

        // 采样桥要在保留层之后构造：重建 provider 时必须先清缓存（桥是唯一知道"要重建了"的地方）。
        var bridge = new SamplingBridge(
            control, facts, facts.UpdateGpuAdapters, devices, diagnostics, audit, time,
            beforeReinitialize: sensorRetention.Clear,
            fanActive: () => controlWorker.MaintainCooling && controlWorker.State == ControlState.Manual);

        var pump = new TelemetryPump(
            FaultInjection.WrapSensorProvider(sensorRetention, faultInjector),
            time,
            temperatures,
            FaultInjection.WrapFrameSink(
                frame =>
                {
                    bridge.OnFrame(frame);
                    curvePump.OnFrame(frame);
                },
                faultInjector),
            audit: message => diagnostics.Info("sampling:" + message));

        // sampling 适配器持有三条 1 Hz 生命线：采样 → 曲线 → 固件接管检测（F-4，SDS #107）。
        var sampling = new TelemetrySamplingLoop(pump, curvePump, takeoverMonitor);

        // ── IPC：分派器每次新建（见类型注释），审计与时钟跨端点共享。
        var serverStart = time.GetUtcNow();
        var endpointFactory = new PipeEndpointFactory(
            dispatcherFactory: () => CreateDispatcher(
                time,
                leases,
                state,
                controlWorker,
                fan,
                power,

                // S1/S3（SDS #109）：预设应用入口与固件接管投递入口。
                // S4（SDS #111）：fan.curve 复用同一个应用对象（两条 op 同走 1 Hz 泵）。
                presetApplier,
                presetApplier,
                new ControlWorkerFirmwareTakeoverRequestor(controlWorker, time),

                // #108：只读绑定与写入口分开——读不经过四道门/写锁，封印位用委托实时取
                // （封印是进程内会变化的状态，构造期取一次快照会让 UI 在封印后仍显示"可写"）。
                // 通道标识由 provider 自己回答（P1-5）：模块未就绪时是 smu-unverified，
                // 在装配点写死 smu-pawnio 会把"模块没加载"报成"通道正常"。
                new PowerReadBinding(
                    smuProvider,
                    () => smuProvider.IsSealed,
                    smuProvider.EffectiveChannelKind,

                    () => powerPresetStore.Read().BootPreference),

                // gpu.rescan（GPU 主动刷新）：重开驱动枚举的入口。分派器只拿到端口，
                // 不认识会话/设备栈——那三件事的配合在 GpuRescanService 里。
                gpuRescan,

                // smart.detail（内置 CDI）：端口在组合根构造一次、跨连接共享（single-flight 的要求）。
                smartDetail,
                facts,
                auditWriter,
                paths,
                serverStart,
                isCurveEnabled: () => curvePump.IsCurveEnabled),
            optionsFactory: () => new PipeServerOptions
            {
                PipeName = o.PipeName,
                AuditActor = ServiceAuditSink.Actor,
            },
            auditWriter,
            time);

        var slot = new IpcEndpointSlot(endpointFactory, audit, diagnostics, time);

        var parts = new HostParts
        {
            Time = time,
            Diagnostics = diagnostics,
            Audit = audit,
            CircuitBreaker = circuitBreaker,
            Capabilities = capabilities,
            DriverProbe = driverProbe,
            Devices = devices,
            InspectStartupFan = fanMaps.Count > 0 ? fanHardware.InspectStartupAsync : null,
            Ipc = slot,
            Sampling = sampling,
            Control = control,
            Lease = new LeaseServiceControl(leases),
            Heartbeat = heartbeat,
            WriteFailures = writeFailures,
            State = state,
            SessionState = sessionMarker,
            Facts = facts,

            // M7b1：曲线泵（自检点名 curve-manual-path；生命周期随采样启停）。
            FanCurve = curvePump,

            // M5：Guardian 存活探测（每拍 OpenExisting，缺席只告警 + 更新信号，绝不拉起 Guardian）。
            GuardianPresenceProbe = () => GuardianAliveMutex.Exists(GuardianAliveMutex.GlobalName),

            // P0-R3 #6：停机功耗恢复门。宿主停止时经它调 RestoreAsync（与 IPC 写路径共用
            // 同一个 PowerLimitService 实例，厂商互斥锁/AC 门/审计钩子全部同源）。
            Power = power,

            // M10-2（SDS v1.2 §8.6）：开机档位自动恢复。宿主只负责"什么时候跑"，
            // 判定与审计都在组件内。
            PowerAutoRestore = powerAutoRestore,
        };

        var wiring = CompositionSelfCheck.Describe(parts);

        // 装配期所有写审计都走 IAuditSink（失败只留诊断，绝不阻塞启动）；这里再核对一次链，
        // 让「头缺失 / 尾截断 / 中间篡改」在启动日志里有一行明确结论（B7）。
        RunStartupAuditSelfCheck(auditWriter, audit, diagnostics);

        return new ServiceComposition(
            parts,
            wiring,
            facts,
            diagnostics,
            aliveMutex,
            superIoModelSource,
            vendorLock,
            faultInjector,
            audit.Health);
    }

    /// <summary>创建宿主（同一组合根只创建一个；宿主生命周期 = 进程生命周期）。</summary>
    /// <summary>
    /// 创建宿主（<b>不做任何 IO</b>；启动全部发生在 <c>StartAsync</c>）。
    /// 宿主<b>持有组合根引用</b>（M5 真机缺陷修复）：Alive 互斥体的内核句柄由组合根的字段保持，
    /// 若只有宿主引用 Parts 而组合根本身不可达，GC 的 finalizer 会关闭句柄——Alive 互斥体凭空消失
    /// （370 实测：Guardian 每 30s 误判死）。生命周期由引用链决定，不是形式上的「字段已赋值」。
    /// </summary>
    public AgentHost CreateHost(AgentHostOptions? options = null) => new(Parts, options, this);

    /// <summary>装配自检：缺一个就 <see cref="Environment.FailFast(string)"/> 并点名。</summary>
    public void VerifyWiringOrFailFast() => CompositionSelfCheck.VerifyOrFailFast(Wiring, _diagnostics);

    /// <summary>组合根持有的资源（LiveFacts 里的设置文档 + Alive 互斥体）。</summary>
    public ValueTask DisposeAsync()
    {
        _facts.Dispose();
        _aliveMutex.Dispose();

        // 锁句柄必须随组合根归还：留着它等于本进程退出前一直不让厂商工具写硬件。
        _vendorLock.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>建立协议分派器（每次调用都新建）。</summary>
    /// <remarks>
    /// <para>
    /// <b>信任锚</b>：证书指纹来自安装器写入的注册表（root of trust），
    /// 镜像白名单来自 <c>capability.json</c> 的 <c>trust.imageSha256</c>（已与注册表锚交叉校验）。
    /// 两者都为空时 <see cref="TrustPolicy"/> 会拒绝任何客户端 —— 那是「未安装」的正确表现：
    /// <b>不得</b>退化成「接受任意签名」。
    /// </para>
    /// <para>
    /// 这里读 <c>facts</c> 而不是重新读盘：分派器在管道启动时创建，而能力加载（启动第 2 步）
    /// 已经完成，此时看到的就是本次会话真正生效的那一份配置。
    /// </para>
    /// </remarks>
    private static RequestDispatcher CreateDispatcher(
        TimeProvider time,
        LeaseService leases,
        StateStore state,
        ControlWorker controlWorker,
        IFanControlProvider fan,
        IPowerApplyGate power,
        IFanPresetApplier presetApplier,
        IFanCurveApplier curveApplier,
        IFirmwareTakeoverRequestor firmwareTakeover,
        PowerReadBinding powerRead,
        IGpuRescanPort gpuRescan,
        ISmartDetailPort smartDetail,
        LiveFacts facts,
        AuditWriter audit,
        HostPaths paths,
        DateTimeOffset serverStart,
        Func<bool> isCurveEnabled)
    {
        var anchors = new RegistryTrustAnchorSource().Load();
        var trust = facts.CapabilityTrust;

        var policy = new TrustPolicy(
            paths.InstallRoot,
            anchors.HasAnchors ? anchors.CertThumbprints : Array.Empty<string>(),
            trust.ImageSha256);

        var identities = new ClientIdentityResolver(
            policy,
            new Win32ProcessIdentityProbe(),
            new CommunityImageVerifier(anchors.CertThumbprints));

        return new RequestDispatcher(
            new RequestDispatcherOptions
            {
                ServerStartTime = serverStart,
                AuditActor = ServiceAuditSink.Actor,
            },
            time,
            leases,
            state,

            // A-9（M7b1 裁决）：曲线启用中拒绝手动 fan.set（避免双写者竞态）。
            // 守卫包在真实入口外侧——分派器看到的仍是 IManualTargetSink，
            // RequestDispatcher 与 ControlWorker 零改动。
            new CurveManualTargetGuard(
                new ControlWorkerManualTarget(controlWorker),
                isCurveEnabled,
                state,
                audit: message =>
                {
                    try
                    {
                        audit.Append(time.GetUtcNow(), ServiceAuditSink.Actor, "fan-set", message, ErrorCode.DeviceBusy);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // 收敛理由：这条留痕是对拒绝原因的补充说明（分派器对同一次请求已写
                        // attempt 与 failed:DeviceBusy 两条），审计不可用时拒绝本身仍然成立；
                        // 不能让守卫比它要拒绝的路径更容易抛（SetManualTargetAsync 契约不抛）。
                    }
                }),
            // fan.takeover 的入口：包装 ControlWorker.PostAsync + 等状态迁移（见该类型的注释）。
            // 不放进 CurveManualTargetGuard：曲线启用时"接管"仍然要能成功——它只改控制状态、
            // 不写占空比，而曲线泵自己经 SetManualTargetAsync 下发，两者不冲突。
            new ControlWorkerManualEntry(controlWorker, time),

            // S1/S3（SDS #109）：fan.preset 的应用入口与 fan.default 的固件接管投递入口。
            // S4（SDS #111）：fan.curve 与预设共用同一个应用对象（两条 op 走同一条 1 Hz 泵，
            // 两套实现会分叉出两份限斜率/滞回口径）。
            presetApplier,
            curveApplier,
            firmwareTakeover,
            fan,
            power,
            powerRead,
            gpuRescan,
            smartDetail,
            facts,
            audit,
            identities,

            // M4-B 移交项 1：**必须**传凭证源（生产实现 = 摘要视图）。
            // 传 null 会让写闸门只比会话号 → 同一会话的第二个窗口可以直接写硬件。
            new LeaseServiceCredentialSource(leases),

#if GLFIP_DEVCONNECT
            // 开发通道（SDS §4.4.6）：只在 Debug 构建存在；令牌文件不存在时它 fail-closed，
            // 与「没接」等价。构造失败也不能影响生产路径。
            devConnect: TryCreateDevConnect(policy),
#else
            devConnect: null,
#endif

            // M4-B 移交项（深度 8 / 回退时清空）：每个分派器一份，随端点重建。
            writeQueue: new ControlWriteQueue());
    }

#if GLFIP_DEVCONNECT
    private static IDevConnectGate? TryCreateDevConnect(TrustPolicy policy)
    {
        try
        {
            return DevConnectGate.Create(policy);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：开发通道只是便利功能。它的构造失败（ACL 检查器/探测器的环境问题）
            // 必须等价于「没有开发通道」，绝不能让生产路径跟着挂。
            Console.Error.WriteLine("AOOSTAR.AgentService: dev-connect disabled: " + ex.GetType().Name);
            return null;
        }
    }
#endif

    /// <summary>创建厂商工具互斥锁，并做一次「开 → 关」启动自检。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么启动时就试一次</b>：锁只在真正写硬件的那一刻才会拦人。若等到用户点「性能模式」
    /// 才发现拿不到它，现象是「点了没反应」，而日志里只有一条写路径的审计——排障要从
    /// 「是不是 SMU 通道坏了」一路查到「锁文件被谁占着」。启动自检把「锁能不能打开」
    /// 变成<b>启动期就可见</b>的事实，三种结论分别落到诊断：
    /// ① <c>unavailable</c>（目录/ACL 失败，重试无用，整机只读）；
    /// ② <c>held</c>（厂商工具在跑，等它退出即可恢复，属正常运行形态）；
    /// ③ <c>ready</c>（可建立且当前空闲）。
    /// </para>
    /// <para>
    /// <b>不阻断启动</b>：锁建立不起来时写路径全部只读，但温度/转速展示仍然有价值。
    /// 把「只读降级」升级成「服务起不来」，会让用户连诊断信息都看不到——方向错误。
    /// </para>
    /// <para>
    /// <b>自检必须立刻释放</b>：留着它会让 Guardian 的跨进程回退路径永远拿不到锁
    /// （Guardian 拿不到锁就只拉起、不写硬件），等于用一行自检把安全网关掉。
    /// </para>
    /// </remarks>
    /// <summary>服务侧的写闸环境读取：DENY 读真实值（未设 = null，不触发停写）；ALLOW 未设时视为 "1"。</summary>
    /// <param name="name">变量名。</param>
    /// <remarks>
    /// <b>为什么不能把两者合并成一个表达式</b>：DENY 未设必须返回 null，
    /// 若和 ALLOW 一样回退成 "1"，服务启动即拒绝所有 SMU 写——闸从"永远开"变成"永远关"。
    /// </remarks>
    internal static string? ReadServiceWriteSwitch(string name)
    {
        if (string.Equals(name, SmuWriteGate.DenyWriteVariable, StringComparison.Ordinal))
        {
            return Environment.GetEnvironmentVariable(name);
        }

        if (string.Equals(name, SmuWriteGate.AllowWriteVariable, StringComparison.Ordinal))
        {
            return Environment.GetEnvironmentVariable(name) ?? SmuWriteGate.AllowWriteValue;
        }

        return SmuWriteGate.AllowWriteValue;
    }

    private static IVendorToolLock CreateVendorLock(
        IHostDiagnostics diagnostics,
        IAuditSink audit,
        TimeProvider time)
    {
        var vendorLock = new VendorToolLock();

        if (vendorLock.UnavailableReason is { } reason)
        {
            diagnostics.Error("vendor-lock:unavailable:" + reason, ErrorCode.NotSupported);
            audit.TryAppend(time.GetUtcNow(), "vendor-lock", "unavailable:" + reason, ErrorCode.NotSupported);
            return vendorLock;
        }

        if (!vendorLock.TryAcquire(TimeSpan.Zero))
        {
            // 能建立但当前被占：不是错误，是「厂商工具正在运行」这一运维事实。
            diagnostics.Warn("vendor-lock:held（写路径只读降级，SDS §8.4）");
            audit.TryAppend(time.GetUtcNow(), "vendor-lock", "held", ErrorCode.Ok);
            return vendorLock;
        }

        if (!vendorLock.TryRelease())
        {
            // 自检拿到的锁没还回去：此后所有写都会因「自己占着」而只读降级。
            // 装配期缺陷，必须留痕（不阻断启动，但不能静默）。
            diagnostics.Error("vendor-lock:self-check-release-failed", ErrorCode.ControlUnavailable);
            audit.TryAppend(time.GetUtcNow(), "vendor-lock", "release-failed", ErrorCode.ControlUnavailable);
            return vendorLock;
        }

        diagnostics.Info("vendor-lock:ready");

        // ready 也必须落审计：这是「锁真的打开了」唯一不可否认的证据。
        // 只在失败时留痕的话，运维只能看到「没有 vendor-lock 行」，无法区分
        // 「锁正常」与「这段代码根本没跑到」——370 首次部署验证时就卡在这个二义性上。
        audit.TryAppend(time.GetUtcNow(), "vendor-lock", "ready", ErrorCode.Ok);
        return vendorLock;
    }

    /// <summary>
    /// 解析本机功耗白名单（SKU + BIOS + CPUID + CPU 型号串）；读不到或未命中返回 <c>null</c>（只读）。
    /// </summary>
    /// <remarks>2026-12-03：7735U 与 6850H 同 CPUID，必须带型号串；名字读不到时 TryResolve 会 fail-closed。</remarks>
    private static PowerDefaults? ResolvePowerDefaults()
    {
        try
        {
            var sku = SmuFamilyGate.ReadSystemProductName();
            var bios = SmuFamilyGate.ReadBiosVersion();
            var cpuName = SmuFamilyGate.ReadProcessorName();
            var cpu = SmuFamilyGate.ReadCpuIdentity();
            if (cpu.Vendor != "AuthenticAMD") return null;
            return PowerDefaults.TryResolve(sku, bios, cpu.Family, cpu.Model, cpuName, out var defaults)
                ? defaults
                : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException
                                       or UnauthorizedAccessException
                                       or PlatformNotSupportedException
                                       or InvalidOperationException)
        {
            return null;
        }
    }

    private static IPowerBaselineStore CreatePowerBaselineStore(IHostDiagnostics diagnostics)
    {
        try
        {
            var sku = SmuFamilyGate.ReadSystemProductName();
            var bios = SmuFamilyGate.ReadBiosVersion();
            var cpu = SmuFamilyGate.ReadCpuIdentity();
            if (!string.IsNullOrWhiteSpace(sku)
                && !string.IsNullOrWhiteSpace(bios)
                && string.Equals(cpu.Vendor, "AuthenticAMD", StringComparison.Ordinal))
            {
                return PowerBaselineStore.ForMachine(sku, bios, cpu.Family, cpu.Model);
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException
                                       or UnauthorizedAccessException
                                       or PlatformNotSupportedException
                                       or InvalidOperationException)
        {
            diagnostics.Warn("power:baseline-identity-unavailable:" + ex.GetType().Name);
            return PowerBaselineStore.Unavailable;
        }

        diagnostics.Warn("power:baseline-identity-unavailable");
        return PowerBaselineStore.Unavailable;
    }

    /// <summary>
    /// 创建功耗写入门：只有 SKU + BIOS + CPUID Family/Model 命中白名单时才构造
    /// <see cref="PowerLimitService"/>；否则装一个<b>显式不可用</b>的门。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么解析失败不能塞一份默认白名单</b>：目录行是"这台机器的散热与保修由我方负责"的凭据。
    /// 用一条硬编码兜底会把未实测 BIOS 的机器放行到 65 W；而失败的代价只是功耗页只读。
    /// </para>
    /// <para>
    /// <b>为什么用 <see cref="UnavailablePowerApplyGate"/> 而不是 <c>null</c></b>：
    /// <c>null</c> 会让分派器无法区分"忘接线"与"本机不支持"，两种事故在日志里长成同一个样子。
    /// </para>
    /// </remarks>
    /// <param name="temperatureSource">
    /// 温度闸取数源：LiveFacts 最新帧 + 关键温度监视器的组合。
    /// </param>
    /// <param name="baselineStore">固件基线（确认闸参照，§8.8.3）。</param>
    /// <param name="presetStore">档位偏好存储（§8.6）。</param>
    private static IPowerApplyGate CreatePowerGate(
        IPowerLimitProvider provider,
        IVendorToolLock vendorLock,
        TimeProvider time,
        IAuditSink audit,
        IHostDiagnostics diagnostics,
        IPowerTemperatureSource temperatureSource,
        IPowerBaselineStore baselineStore,
        IPowerPresetStore presetStore,
        PowerDefaults? resolved = null)
    {
        if (resolved is not null)
        {
            return new PowerLimitService(
                provider,
                vendorLock,
                new WindowsSystemPowerStatus(),
                resolved,
                time,
                vendorLockWait: TimeSpan.Zero,
                audit: message => audit.TryAppend(time.GetUtcNow(), "power", message, ErrorCode.Ok),
                temperatureSource: temperatureSource,
                baselineStore: baselineStore,
                presetStore: presetStore);
        }

        string? sku;
        string? bios;
        string? cpuName;
        SmuCpuIdentity cpu;
        try
        {
            sku = SmuFamilyGate.ReadSystemProductName();
            bios = SmuFamilyGate.ReadBiosVersion();
            cpuName = SmuFamilyGate.ReadProcessorName();
            cpu = SmuFamilyGate.ReadCpuIdentity();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException
                                       or UnauthorizedAccessException
                                       or PlatformNotSupportedException
                                       or InvalidOperationException)
        {
            // 读不到机型不是"未知 SKU"而是"没有权限"：两者都必须只读，但要能区分排障方向。
            diagnostics.Error("power:registry-unavailable:" + ex.GetType().Name, ErrorCode.NotSupported);
            audit.TryAppend(time.GetUtcNow(), "power", "registry-unavailable", ErrorCode.NotSupported);
            return new UnavailablePowerApplyGate(time);
        }

        if (cpu.Vendor != "AuthenticAMD" || !PowerDefaults.TryResolve(sku, bios, cpu.Family, cpu.Model, cpuName, out var defaults))
        {
            diagnostics.Warn("power:whitelist-unresolved（未实测 SKU/BIOS/CPU → 功耗页只读，SDS #103）");
            audit.TryAppend(time.GetUtcNow(), "power", "whitelist-unresolved", ErrorCode.NotSupported);
            return new UnavailablePowerApplyGate(time);
        }

        return new PowerLimitService(
            provider,
            vendorLock,
            new WindowsSystemPowerStatus(),
            defaults,
            time,
            vendorLockWait: TimeSpan.Zero,
            audit: message => audit.TryAppend(time.GetUtcNow(), "power", message, ErrorCode.Ok),
            temperatureSource: temperatureSource,
            baselineStore: baselineStore,
            presetStore: presetStore);
    }

    /// <summary>创建 svc 审计链（SDS §7 的双链之一）。目录不可用 → 配置错误。</summary>
    /// <remarks>
    /// 只创建目录与写入器，<b>不读也不写审计头</b>：头缺失不该在这里变成启动失败
    /// （B7：服务必须仍能启动，只把写类 op 关掉——否则连只读监控都没了）。
    /// </remarks>
    private static AuditWriter CreateAuditWriter(HostPaths paths, IAuditHeadStore? headStore)
    {
        try
        {
            return new AuditWriter("svc", paths.AuditDirectory, headStore ?? new RegistryAuditHeadStore());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new HostConfigurationException("审计目录不可用：" + paths.AuditDirectory + "（" + ex.Message + "）", ex);
        }
    }

    /// <summary>启动期审计自检（B7 最小版）：核对一次 svc 链，把结论变成服务日志 + 状态标记。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么是「启动一次」而不是每 N 拍</b>：<see cref="AuditWriter.Verify"/> 会拿链级写锁
    /// 并通读全部分卷。在 1 Hz 节拍里跑，代价随卷数线性增长（2 年 = 24 卷），还会与写路径争锁；
    /// 争不到锁时它自己按 fail-closed 抛，反而把「核对」变成一次写拒绝。
    /// 启动一次足以覆盖本批次要抓的形态（升级中头丢失 → 起链分叉），且不干扰运行期时序。
    /// </para>
    /// <para>
    /// <b>结论只作诊断</b>：非 Ok 不进安全模式、不阻塞启动（本批不做 UI 横幅）。
    /// 真正拦住篡改后果的是每一次 <see cref="AuditWriter.Append"/> 的 fail-closed。
    /// </para>
    /// </remarks>
    private static void RunStartupAuditSelfCheck(
        AuditWriter writer,
        ServiceAuditSink sink,
        IHostDiagnostics diagnostics)
    {
        try
        {
            var verification = writer.Verify();
            sink.Health.MarkVerification(verification.Status);
            if (!verification.IsOk)
            {
                diagnostics.Error(
                    "audit-chain-verify:" + verification.Status + ":" + verification.Detail,
                    ErrorCode.AuditUnavailable);
            }
        }
        catch (AuditUnavailableException ex)
        {
            // 核对本身读不了（链锁超时 / 日志不可读）：不算"链坏了"，但同样要留痕。
            sink.Health.MarkUnavailable("audit-verify-unavailable:" + ex.Message);
            diagnostics.Error("audit-chain-verify-unavailable:" + ex.Message, ErrorCode.AuditUnavailable);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 自检是**诊断**，不是启动前提：它抛出去就等于「核对缺陷让服务启不来」，
            // 那比不核对更糟（连只读监控都没了）。留类型名，继续启动。
            diagnostics.Error("audit-chain-verify-fault:" + ex.GetType().Name, ErrorCode.Internal);
        }

        if (!sink.Health.IsAvailable)
        {
            // 写类 op 的拒绝发生在协议层（每次 Append 都 fail-closed），界面上看不出来，
            // 所以这条日志是运维唯一的入口。必须写清"写已禁用"，否则它只会像一条普通告警。
            diagnostics.Warn(
                "audit-chain-unavailable: 审计链不可用，写操作已禁用（" + sink.Health.UnavailableReason + "）");
        }
    }

    /// <summary>创建故障注入器（M7 SDS §4「IFaultInjector（新，仅诊断）」）。</summary>
    /// <remarks>
    /// <para>
    /// settings.json 的 <c>faultInjection</c> 键取逗号分隔的故障名（如 <c>"stale,rpm0"</c>）；
    /// 键缺失 = 全关（生产默认）。启用的标志永远是<b>配置里显式写了什么</b>，而不是「代码里有没有这设施」——
    /// 诊断设施必须可从审计串反推出精确配置（<c>fault-inject:on:stale,rpm0</c>）。
    /// </para>
    /// <para>
    /// <b>非法配置拒绝启动</b>（与 ReadMachineSettings 同口径）：拼错的故障名会被运维当成已生效，
    /// 静默忽略等于让一次诊断配置错误伪装成「系统正常」；键值非字符串同理。
    /// </para>
    /// </remarks>
    private static IFaultInjector CreateFaultInjector(string? settingsJson, IAuditSink audit, TimeProvider time)
    {
        var options = FaultInjectionOptions.None;

        if (!string.IsNullOrWhiteSpace(settingsJson))
        {
            using var document = JsonDocument.Parse(settingsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("faultInjection", out var section))
            {
                if (section.ValueKind != JsonValueKind.String)
                {
                    throw new HostConfigurationException(
                        "settings.json 的 faultInjection 必须是逗号分隔的故障名（stale,rpm0,restorefail,loopfreeze）。");
                }

                var csv = section.GetString();
                try
                {
                    options = FaultInjectionOptions.Parse(csv);
                }
                catch (FormatException ex)
                {
                    throw new HostConfigurationException(
                        "settings.json 的 faultInjection 非法：" + ex.Message, ex);
                }
            }
        }

        var injector = new FaultInjector(options, time.GetUtcNow());

        // 启用/停用各一条固定串审计（enabled → on:<名单>；未启用 → off）。
        // off 也要落盘：只记 on 的话，「这段启动日志里没有 fault-inject 行」无法区分
        // 「确实没启用」与「这段装配代码根本没跑到」。
        audit.TryAppend(
            time.GetUtcNow(),
            FaultInjectionAudit.Op,
            options.HasAny ? FaultInjectionAudit.On(options) : FaultInjectionAudit.Off,
            ErrorCode.Ok);

        return injector;
    }

    /// <summary>读机器级设置。<b>非法 JSON = 配置错误</b>（退出码 1）。</summary>
    private static string? ReadMachineSettings(HostPaths paths, IHostDiagnostics diagnostics)
    {
        try
        {
            if (!File.Exists(paths.MachineSettings))
            {
                return null;
            }

            var text = File.ReadAllText(paths.MachineSettings);

            // 先验证一次结构：把「文件坏了」和「文件不存在」区分开。
            // 不存在是正常（纯默认值），坏了是配置错误 —— 后者继续跑会把一个显性错误变成隐性降级。
            using (JsonDocument.Parse(text))
            {
            }

            return text;
        }
        catch (JsonException ex)
        {
            throw new HostConfigurationException(
                "settings.json 不是合法 JSON：" + paths.MachineSettings + "（" + ex.Message + "）",
                ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 收敛理由：读不到设置（ACL/占用）等于「没有设置」，用默认值继续；
            // 这与「文件存在但内容非法」是两件事，后者会拒绝启动。
            diagnostics.Warn("settings-unreadable:" + ex.GetType().Name);
            return null;
        }
    }
}
