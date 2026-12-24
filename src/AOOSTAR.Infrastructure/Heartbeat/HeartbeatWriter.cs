namespace AOOSTAR.Infrastructure.Heartbeat;

/// <summary>
/// 心跳写入方（SDS §5.4：每 2 s 由调用方驱动）。
/// </summary>
/// <remarks>
/// <para>
/// <b>不自带定时器</b>：节奏属于调度器（服务里的 2 s 循环），文件只负责「把这一次写进去」。
/// 定时器藏在文件类里会让测试要么等 2 s、要么依赖可注入时钟，都是坏味道。
/// </para>
/// <para>
/// <b>原子替换 + 有界重试 + 原地兜底</b>：先写同目录 <c>.tmp</c>，再按目标是否存在选择：
/// 目标不存在 → <c>File.Move</c>（纯 rename，首次写）；目标存在 → <c>File.Replace</c>
/// （Windows ReplaceFile，原子）。
/// 2026-10-29 真机（370）实测：Move(overwrite) 在目标存在<b>任何</b>已打开读者句柄时都会失败
/// （0x80070005，即使读者的 share 含 FILE_SHARE_DELETE），而 File.Replace 与产品读者形态
/// （FileShare.ReadWrite | FileShare.Delete，见 HeartbeatFile.TryRead）完全共存。
/// 旧实现用 Move(overwrite)，在 370 上被并发读者稳定挡死（3/3 失败）；395 上通过只是
/// 调度运气（读者循环的空隙恰好被 155ms 重试撞上）。
/// 原子替换仍会被<b>独占读者</b>（FileShare.Read 不含 Write/Delete，例如外部工具的常规读法）挡住：
/// 先做有界退避重试（5/10/20/40/80 ms），耗尽后降级为<b>原地覆写</b>（FileShare.ReadWrite | Delete
/// 与产品读者共存；写入中崩溃 → 半写 → 读者侧 Crc32 检出 → 判无心跳，fail-safe 方向不变），
/// 仍失败才保留旧文件返回诊断，绝不抛给 2 s 循环。
/// </para>
/// <para>
/// <b>重启后 seq 继续自增</b>：构造时读既有文件接着编号。若新进程从 1 重新开始，
/// Guardian 会把「服务重启」误判成「seq 非递增 = 心跳伪造」，把正常重启当成攻击。
/// </para>
/// </remarks>
public sealed class HeartbeatWriter
{
    /// <summary>
    /// 原子替换的退避表：初始尝试 + 6 次重试，共 785 ms 预算。
    /// 370 真机实测：155 ms 在全量测试的负载下会偶发不够（外部独占 30 ms 的释放窗口
    /// 因调度延迟没被跨过，3 次 1 失败）；785 ms 仍远小于 2 s 心跳周期，正常路径 0 ms 不受影响。
    /// </summary>
    private static readonly int[] BackoffMilliseconds = { 10, 25, 50, 100, 200, 400 };

    private readonly string _path;
    private readonly string _tempPath;

    private int _sequence;

    /// <summary>
    /// 内部测试接缝（M5 批次 3 flake 排查）：每次原子替换重试（退避等待<b>前</b>）触发，
    /// 参数 = 已失败的尝试次数。生产恒为 null，零开销；
    /// 阻塞该回调会把重试节奏暂停在退避点——测试用它把「释放外部独占」精确卡在
    /// 「首次尝试已失败、下一次尝试未开始」的因果点上，消除对墙钟窗口的依赖。
    /// </summary>
    internal Action<int>? AtomicRetryPause { get; set; }

    /// <summary>按目标路径创建；父目录不存在时创建。</summary>
    /// <param name="path">例如 <c>%ProgramData%\AOOSTARController\heartbeat.bin</c>。</param>
    public HeartbeatWriter(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        _path = System.IO.Path.GetFullPath(path);
        _tempPath = _path + ".tmp";

        var directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _sequence = HeartbeatFile.TryRead(_path, out var existing) ? unchecked((int)existing.Sequence) : 0;
    }

    /// <summary>目标文件路径。</summary>
    public string Path => _path;

    /// <summary>当前序号（最近一次分配的 seq）。</summary>
    public uint Sequence => unchecked((uint)Volatile.Read(ref _sequence));

    /// <summary>
    /// 写入一次心跳。<b>不抛异常</b>：失败以 <see cref="HeartbeatWriteResult.Success"/> = false 返回。
    /// </summary>
    /// <param name="now">写入时刻（必须由调用方给出，本类不读时钟）。</param>
    public HeartbeatWriteResult Write(DateTimeOffset now)
    {
        var sequence = unchecked((uint)Interlocked.Increment(ref _sequence));

        Span<byte> buffer = stackalloc byte[HeartbeatFile.Size];
        HeartbeatFile.Encode(now.ToUnixTimeMilliseconds(), sequence, buffer);

        try
        {
            using (var stream = new FileStream(
                _tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: HeartbeatFile.Size,
                FileOptions.WriteThrough))
            {
                stream.Write(buffer);
                stream.Flush(flushToDisk: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDeleteTemp();
            return new HeartbeatWriteResult(
                false,
                sequence,
                0,
                $"写临时文件失败：{exception.GetType().Name}: {exception.Message}");
        }

        var retried = 0;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(_path))
                {
                    // 首次写：纯 rename，无覆盖语义可争。
                    File.Move(_tempPath, _path);
                }
                else
                {
                    // File.Replace = Windows ReplaceFile：原子替换，且与产品读者
                    // （FileShare.ReadWrite | FileShare.Delete）共存 —— 这是 370 实测
                    // 选它而不选 Move(overwrite) 的原因（Move 只要目标有打开句柄就 0x80070005）。
                    // Replace 成功后 source 被消费，无需再清理 .tmp。
                    File.Replace(_tempPath, _path, null);
                }

                return HeartbeatWriteResult.Ok(sequence, retried);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt < BackoffMilliseconds.Length)
                {
                    retried++;
                    AtomicRetryPause?.Invoke(retried);
                    Thread.Sleep(BackoffMilliseconds[attempt]);
                    continue;
                }

                // 原子替换预算耗尽 —— 大概率是外部独占读者（FileShare.Read 不含 Write）。
                // 降级原地覆写：目标以 ReadWrite|Delete 分享打开，与产品读者共存；
                // 与独占读者互斥（那时只能放弃，语义同旧实现：旧文件残留，ts 变旧，fail-safe）。
                // 半写风险由读者侧 Crc32 兜底 —— 读者把它当「无心跳」，方向与写失败一致。
                if (TryWriteInPlace(buffer))
                {
                    TryDeleteTemp();
                    return HeartbeatWriteResult.Ok(sequence, retried);
                }

                // 与旧实现一致：失败路径也必须清掉 .tmp —— 心跳文件是长期常驻文件，
                // 每次失败残留一个会让目录里堆满孤儿临时文件（且 .tmp 会被扫描器反复盯上）。
                TryDeleteTemp();
                return new HeartbeatWriteResult(
                    false,
                    sequence,
                    retried,
                    $"原子替换与原地覆写均失败（{retried} 次重试后放弃）：{exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// 原地覆写兜底：目标以 <c>FileShare.ReadWrite | FileShare.Delete</c> 打开（与产品读者共存），
    /// seek 0 覆写 16 字节（同长，无截断）并落盘。
    /// </summary>
    private bool TryWriteInPlace(Span<byte> buffer)
    {
        try
        {
            using var stream = new FileStream(
                _path,
                FileMode.Open,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: HeartbeatFile.Size,
                FileOptions.WriteThrough);
            stream.Seek(0, SeekOrigin.Begin);
            stream.Write(buffer);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 独占读者仍在（或目标被删/权限变化）。失败原因由调用方汇总，这里静默收敛：
            // 已无进一步可降级手段，再抛异常只会把失败面扩大到 2 s 循环。
            _ = exception;
            return false;
        }
    }

    private void TryDeleteTemp()
    {
        try
        {
            if (File.Exists(_tempPath))
            {
                File.Delete(_tempPath);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响结论：真正的失败原因已经由返回值给出。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
