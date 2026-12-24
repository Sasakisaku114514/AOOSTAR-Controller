namespace AOOSTAR.Adapters.Smu.PawnIo;

/// <summary>
/// 通道不可用时的执行器：只读、恒失败，<b>不引用 PawnIOLib</b>。
/// </summary>
/// <remarks>
/// 非 x64 构建或 FR-05 判 No-Go 的机器上使用。它的存在让组合根不需要 <c>#if</c> 分支，
/// 也让"通道不可用"成为一个可测试的普通对象，而不是 <c>null</c> 检查。
/// </remarks>
public sealed class UnavailablePawnIoExecutor : IPawnIoExecutor
{
    private readonly string _reason;

    /// <summary>按原因创建。</summary>
    /// <param name="reason">固定词表（例如 <c>channel-not-compiled</c>）。</param>
    public UnavailablePawnIoExecutor(string reason) => _reason = reason;

    /// <summary>共享实例（非编译通道）。</summary>
    public static UnavailablePawnIoExecutor NotCompiled { get; } = new("channel-not-compiled");

    /// <inheritdoc />
    public bool IsModuleLoaded => false;

    /// <inheritdoc />
    public string ModuleDetail => _reason;

    /// <inheritdoc />
    public bool TryGetVersion(out uint version, out string detail)
    {
        version = 0;
        detail = _reason;
        return false;
    }

    /// <inheritdoc />
    public PawnIoExecution Execute(string functionName, ulong[] input, int outputCount) =>
        PawnIoExecution.Fail(SmuChannelStatus.ChannelUnavailable, _reason);
}

/// <summary>真实通道的创建点：把 <c>#if</c> 收敛在一个方法里。</summary>
public static class PawnIoChannel
{
    /// <summary>创建执行器；非 x64 Windows 构建返回 <see cref="UnavailablePawnIoExecutor.NotCompiled"/>。</summary>
    /// <param name="moduleSource">模块来源。</param>
    /// <param name="log">诊断日志钩子。</param>
    public static IPawnIoExecutor Create(PawnIoModuleSource moduleSource, Action<string>? log = null)
    {
#if AOOSTAR_SMU_CHANNEL
        return new PawnIoExecutor(moduleSource, log);
#else
        _ = moduleSource;
        _ = log;
        return UnavailablePawnIoExecutor.NotCompiled;
#endif
    }
}
