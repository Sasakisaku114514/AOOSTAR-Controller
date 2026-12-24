namespace AOOSTAR.UI.Services;

/// <summary>
/// 托盘图标的句柄缓存：只加载一次，销毁时按"谁创建谁释放"归还。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么要缓存</b>：<see cref="NativeUi.ExtractIconEx"/> 每调用一次就<b>新建</b>一个
/// <c>HICON</c>（USER 对象），而托盘侧有两条路径会反复取图标——切语言后的
/// <see cref="TrayAndHotkey.RefreshText"/>、以及每次 <c>NIM_MODIFY</c>。
/// 不缓存就是"每切一次语言漏一个句柄"，长时间运行后托盘与对话框会开始画不出来。
/// </para>
/// <para>
/// <b>为什么要区分归属</b>：从 exe 里 <c>ExtractIconEx</c> 拿到的是本进程新建的，
/// 必须 <see cref="NativeUi.DestroyIcon"/>；而兜底的 <c>LoadIcon(IDI_APPLICATION)</c> 是系统
/// 共享图标，销毁它等于把别人的图标一起弄坏。因此这里记 <c>_owned</c>，
/// 只有前者才释放。
/// </para>
/// </remarks>
internal sealed class AppIconCache : IDisposable
{
    private static readonly object CounterGate = new();
    private static int _createCount;
    private static int _destroyCount;

    private readonly string? _iconFile;
    private readonly object _gate = new();

    private IntPtr _handle;
    private bool _owned;
    private bool _disposed;

    /// <summary>构造。</summary>
    /// <param name="iconFile">
    /// 带图标的文件；<c>null</c> = 取当前进程的可执行文件（生产路径）。
    /// 测试可指定带图标的可执行文件或独立的 <c>.ico</c>。
    /// </param>
    internal AppIconCache(string? iconFile = null) => _iconFile = iconFile ?? Environment.ProcessPath;

    /// <summary>已创建过多少次图标句柄（测试判据：反复取用只应创建一次）。</summary>
    internal static int CreateCount
    {
        get
        {
            lock (CounterGate)
            {
                return _createCount;
            }
        }
    }

    /// <summary>已释放过多少次图标句柄。</summary>
    internal static int DestroyCount
    {
        get
        {
            lock (CounterGate)
            {
                return _destroyCount;
            }
        }
    }

    /// <summary>图标句柄；首次访问时加载，之后恒返回同一个。</summary>
    internal IntPtr Handle
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_handle == IntPtr.Zero)
                {
                    Load();
                }

                return _handle;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            // 只释放自己创建的句柄；共享图标（IDI_APPLICATION）不归本进程所有。
            if (_owned && _handle != IntPtr.Zero)
            {
                _ = NativeUi.DestroyIcon(_handle);
                lock (CounterGate)
                {
                    _destroyCount++;
                }
            }

            _handle = IntPtr.Zero;
            _owned = false;
        }
    }

    private void Load()
    {
        if (!string.IsNullOrEmpty(_iconFile))
        {
            // LoadImage(LR_LOADFROMFILE) 无法读取 EXE 内的图标组。直接取小尺寸，
            // 避免从大图再次缩放，也不需要假定 C# 工具链分配的资源 ID。
            if (NativeUi.ExtractIconEx(_iconFile, 0, IntPtr.Zero, out var loaded, 1) == 1 && loaded != IntPtr.Zero)
            {
                _handle = loaded;
                _owned = true;
                lock (CounterGate)
                {
                    _createCount++;
                }

                return;
            }
        }

        // 兜底：系统共享图标。托盘没有图标比没有托盘更糟，但它不是我们的，不能销毁。
        _handle = NativeUi.LoadIcon(IntPtr.Zero, NativeUi.IdiApplication);
        _owned = false;
    }
}
