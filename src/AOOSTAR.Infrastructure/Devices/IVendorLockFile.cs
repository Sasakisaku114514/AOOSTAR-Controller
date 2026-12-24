namespace AOOSTAR.Infrastructure.Devices;

/// <summary>
/// 锁文件句柄的窄接口（<b>internal，与本类同程序集</b>）：只回答"开"与"关"，不参与锁语义。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么拆出这一层</b>：<see cref="VendorToolLock.TryRecreate"/> 的失败分支是"关句柄抛异常"，
/// 而真实 <see cref="FileStream.Dispose"/> 在正常机器上几乎不会抛——没有接缝，这条处置路径
/// 只能用"祈祷它别出事"代替验证。窄接口让单测能确定性地制造"第一次关失败、第二次成功"。
/// </para>
/// <para>
/// <b>只在程序集内可见</b>：这是实现细节，不是端口。<see cref="AOOSTAR.Domain.Ports.IVendorToolLock"/>
/// 才是跨层契约；把句柄操作暴露出去等于允许调用方绕过重入计数直接开关文件。
/// </para>
/// </remarks>
internal interface IVendorLockFile
{
    /// <summary>以独占方式打开 <paramref name="path"/>。失败（被占用 / 不可达）返回 false，不抛。</summary>
    bool TryOpen(string path);

    /// <summary>关闭句柄。<b>失败必须抛</b>——由 <see cref="VendorToolLock.TryRecreate"/> 捕获并记账。</summary>
    void Close();
}

/// <summary>
/// <see cref="IVendorLockFile"/> 的生产实现：真实文件句柄（<c>FileShare.None</c> + <c>DeleteOnClose</c>）。
/// </summary>
/// <remarks>
/// 行为与拆分前的 <c>VendorToolLock.TryOpenLockFile/CloseLockFile</c> 逐条一致——这次重构只搬运，
/// 不改锁语义：共享冲突与 delete-pending 都按"被占用"处理（返回 false），关流失败由调用方判读。
/// </remarks>
internal sealed class Win32LockFile : IVendorLockFile
{
    private readonly object _sync = new();

    private FileStream? _stream;

    /// <inheritdoc />
    public bool TryOpen(string path)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(
                path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            // 共享冲突：别的进程/实例正持有。SDS §8.4 要求此时只读降级，不是故障。
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // 前持有者刚退出、删除尚未完成（delete-pending），或文件 ACL 不允许：
            // 本轮拿不到就按"被占用"处理，下一轮轮询通常就成功了。
            return false;
        }

        lock (_sync)
        {
            _stream = stream;
        }

        return true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>失败时保留引用</b>：关不掉说明句柄还在我们手里，丢掉引用等于把"泄漏"变成"不可观测"，
    /// 也让 <see cref="VendorToolLock.TryRecreate"/> 失去重试对象（它会看到"没有句柄可关"而误报成功）。
    /// </remarks>
    public void Close()
    {
        FileStream? stream;
        lock (_sync)
        {
            stream = _stream;
        }

        if (stream is null)
        {
            return;
        }

        stream.Dispose();

        lock (_sync)
        {
            if (ReferenceEquals(_stream, stream))
            {
                _stream = null;
            }
        }
    }
}
