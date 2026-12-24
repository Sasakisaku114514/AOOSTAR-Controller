#if AOOSTAR_SMU_CHANNEL
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace AOOSTAR.Adapters.Smu.PawnIo;

/// <summary>
/// PawnIOLib 的真实 P/Invoke 执行器（SDS v1.1 §18.1/§18.2）。
/// </summary>
/// <remarks>
/// <para>
/// <b>只在本机 x64 Windows 编译</b>：整个文件被 <c>AOOSTAR_SMU_CHANNEL</c> 包住。非 x64 构建里
/// 组合根只能拿到 <see cref="UnavailablePawnIoExecutor"/>——这不是运行时 if，而是"代码根本不存在"，
/// 满足计划 v0.4 §1「编译期硬闸」。
/// </para>
/// <para>
/// <b>句柄生命周期（370 实测修订，2026-10-31）</b>：<b>懒加载、会话内持久</b>——首次
/// <see cref="Execute"/> 时 open+load 一次，后续复用同一句柄；进程退出由 OS 回收。
/// 之前按 SDS v1.0 §18.2「每次操作后释放」实现为每次 Execute 重开模块，
/// 被 RyzenSMU 模块的<b>全局状态</b>打脸：resolve 在旧句柄里写入 <c>g_table_base</c>，
/// read 的句柄是新开的（全局归零）→ <c>STATUS_DEVICE_NOT_READY</c>→0x80070015，
/// 370 实测 G3 卡死。模块源码（Rem0o/PawnIO.Modules RyzenSMU.p）
/// <c>ioctl_read_pm_table</c> 开头的 <c>if (!g_table_base) return STATUS_DEVICE_NOT_READY;</c>
/// 即铁证。SDS §18.2 措辞已随本修复修订为「句柄会话内持久」。
/// 所有 Execute 串行化（锁）：resolve→update→read 序列共享句柄与模块全局，不许交错。
/// </para>
/// <para>
/// <b>HRESULT 校验</b>：每个入口都判 <c>HRESULT &gt;= 0</c>（S_OK 为 0，失败为负）。
/// 失败时返回 <see cref="SmuChannelStatus"/>，不抛异常——未安装 PawnIO 是正常机器形态。
/// </para>
/// </remarks>
public sealed class PawnIoExecutor : IPawnIoExecutor
{
    private const string LibraryName = "PawnIOLib";

    /// <summary><c>ERROR_INVALID_PARAMETER</c>：SMU UnknownCmd 经 NTSTATUS→DOS 映射后的形态。</summary>
    private const int Win32InvalidParameter = 87;

    /// <summary><c>ERROR_SEM_TIMEOUT</c>：模块等 RSP 超时（STATUS_IO_TIMEOUT）。</summary>
    private const int Win32SemTimeout = 121;

    /// <summary><c>ERROR_BUSY</c>：SMU 忙（STATUS_DEVICE_BUSY / CmdRejectedBusy）。</summary>
    private const int Win32Busy = 170;

    private static int _resolverInstalled;

    private readonly byte[]? _blob;
    private readonly string _blobDetail;
    private readonly Action<string> _log;

    /// <summary>会话句柄（懒加载）；<see cref="IntPtr.Zero"/> = 尚未打开或打开失败。</summary>
    private IntPtr _handle;

    /// <summary>open/load 失败缓存（驱动缺失等持久态，不逐次重试）。</summary>
    private string? _openFailure;

    /// <summary>串行化锁：模块全局状态（g_code_name / g_table_base）要求调用有序。</summary>
    private readonly object _sync = new();

    /// <summary>创建执行器并加载模块 blob。</summary>
    /// <param name="moduleSource">模块来源（校验 38036 B + SHA-256 前缀）。</param>
    /// <param name="log">诊断日志钩子；<c>null</c> = <see cref="Debug.WriteLine(string)"/>。</param>
    /// <exception cref="ArgumentNullException">来源为 null。</exception>
    public PawnIoExecutor(PawnIoModuleSource moduleSource, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(moduleSource);
        _log = log ?? (message => Debug.WriteLine(message));
        InstallResolver();

        var load = moduleSource.Load();
        _blob = load.Ok ? load.Blob : null;
        _blobDetail = load.Detail;

        if (load.Blob is not null && load.Sha256Hex is not null)
        {
            _log("smu-module:sha256=" + load.Sha256Hex);
        }
    }

    /// <inheritdoc />
    public bool IsModuleLoaded
    {
        get
        {
            if (_blob is null)
            {
                return false;
            }

            lock (_sync)
            {
                return EnsureHandleLocked();
            }
        }
    }

    /// <inheritdoc />
    public string ModuleDetail => _blobDetail;

    /// <inheritdoc />
    public bool TryGetVersion(out uint version, out string detail)
    {
        version = 0;

        try
        {
            var hr = pawnio_version(out version);
            if (hr >= 0)
            {
                detail = "ok";
                return true;
            }

            detail = "hr=0x" + hr.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            detail = "pawnio-lib:" + ex.GetType().Name;
            return false;
        }
    }

    /// <inheritdoc />
    public PawnIoExecution Execute(string functionName, ulong[] input, int outputCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(functionName);
        ArgumentNullException.ThrowIfNull(input);

        if (outputCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputCount), outputCount, "输出单元数不得为负。");
        }

        if (_blob is null)
        {
            return PawnIoExecution.Fail(SmuChannelStatus.ChannelUnavailable, "module:" + _blobDetail);
        }

        lock (_sync)
        {
            return ExecuteLocked(functionName, input, outputCount);
        }
    }

    /// <summary>持锁执行：调用方已持 <see cref="_sync"/>。</summary>
    private PawnIoExecution ExecuteLocked(string functionName, ulong[] input, int outputCount)
    {
        if (!EnsureHandleLocked())
        {
            return PawnIoExecution.Fail(SmuChannelStatus.ChannelUnavailable, _openFailure ?? "handle:unknown");
        }

        var output = outputCount == 0 ? Array.Empty<ulong>() : new ulong[outputCount];
        var hr = pawnio_execute(
            _handle,
            functionName,
            input,
            (UIntPtr)input.Length,
            output,
            (UIntPtr)outputCount,
            out var written);

        if (hr < 0)
        {
            return new PawnIoExecution(MapStatus(hr), Array.Empty<ulong>(), "execute:hr=0x" + hr.ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
        }

        var count = (int)Math.Min((ulong)written, (ulong)output.Length);
        if (count != output.Length)
        {
            Array.Resize(ref output, count);
        }

        return PawnIoExecution.Ok(output);
    }

    /// <summary>确保句柄已打开并已加载模块。持锁调用。返回 false 时 <see cref="_openFailure"/> 已就绪。</summary>
    private bool EnsureHandleLocked()
    {
        if (_handle != IntPtr.Zero)
        {
            return true;
        }

        if (_openFailure is not null)
        {
            return false;
        }

        try
        {
            var hr = pawnio_open(out var handle);
            if (hr < 0)
            {
                _openFailure = "open:hr=0x" + hr.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
                return false;
            }

            hr = pawnio_load(handle, _blob!, (UIntPtr)_blob!.Length);
            if (hr < 0)
            {
                _openFailure = "load:hr=0x" + hr.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
                // load 失败必须当场关掉，避免半初始化句柄泄漏到进程退出
                pawnio_close(handle);
                return false;
            }

            _handle = handle;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _openFailure = "pawnio-lib:" + ex.GetType().Name;
            return false;
        }
    }

    /// <summary>
    /// PawnIOLib 不在应用目录、也不保证在 PATH 里：按「环境变量 → Program Files → 默认搜索」解析。
    /// 只注册一次；别的组件先注册过时保留对方的解析器（不抛，构造失败会让整个服务起不来）。
    /// </summary>
    private static void InstallResolver()
    {
        if (Interlocked.CompareExchange(ref _resolverInstalled, 1, 0) != 0)
        {
            return;
        }

        try
        {
            NativeLibrary.SetDllImportResolver(typeof(PawnIoExecutor).Assembly, Resolve);
        }
        catch (InvalidOperationException ex)
        {
            // 已有解析器（例如宿主注入的诊断代理）：不覆盖，交给默认搜索路径。
            // 留一条调试输出，避免"句柄打不开"时无从判断是不是解析器被抢先注册。
            Debug.WriteLine("pawnio-resolver-install:" + ex.GetType().Name);
        }
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        foreach (var candidate in CandidatePaths())
        {
            if (File.Exists(candidate))
            {
                try
                {
                    return NativeLibrary.Load(candidate);
                }
                catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
                {
                    // 路径存在但不可加载：继续尝试下一个候选；最终返回 0 让运行时给出标准错误。
                    Debug.WriteLine("pawnio-resolver-candidate:" + ex.GetType().Name);
                }
            }
        }

        return IntPtr.Zero;
    }

    private static IEnumerable<string> CandidatePaths()
    {
        var configured = Environment.GetEnvironmentVariable("PAWNIO_LIB_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            yield return configured;
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            yield return Path.Combine(programFiles, "PawnIO", "PawnIOLib.dll");
        }
    }

    /// <summary>
    /// HRESULT → 通道状态。UnknownCmd 的识别依赖"我们永远传正确尺寸"，
    /// 因为 PawnIOLib 已经把 NTSTATUS 压成了 DOS 错误码（见 <see cref="SmuChannelStatus"/> 注释）。
    /// </summary>
    /// <remarks>
    /// 实测 <c>RtlNtStatusToDosError</c>（Windows 11 26200）：
    /// <c>STATUS_INVALID_INFO_CLASS</c>(0xC0000003)→87、<c>STATUS_INVALID_PARAMETER</c>(0xC000000D)→87、
    /// <c>STATUS_IO_TIMEOUT</c>→121、<c>STATUS_DEVICE_BUSY</c>→170。
    /// 87 同时对应"参数错误"——这是本层无法消除的歧义；我们靠"命令固定 7 入 6 出"把参数错误的
    /// 概率压到零，并在 A 类用例里钉死装箱形状。
    /// </remarks>
    private static SmuChannelStatus MapStatus(int hr)
    {
        var win32 = hr & 0xFFFF;
        return win32 switch
        {
            Win32InvalidParameter => SmuChannelStatus.UnknownCmd,
            Win32SemTimeout => SmuChannelStatus.Timeout,
            Win32Busy => SmuChannelStatus.Busy,
            _ => SmuChannelStatus.Failed,
        };
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Winapi)]
    private static extern int pawnio_version(out uint version);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Winapi)]
    private static extern int pawnio_open(out IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Winapi)]
    private static extern int pawnio_load(IntPtr handle, byte[] blob, UIntPtr size);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Winapi)]
    private static extern int pawnio_execute(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string name,
        ulong[] input,
        UIntPtr inputSize,
        [Out] ulong[] output,
        UIntPtr outputSize,
        out UIntPtr returnSize);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Winapi)]
    private static extern int pawnio_close(IntPtr handle);
}
#endif
