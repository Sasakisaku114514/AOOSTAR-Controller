using System.IO;
using System.Media;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Diagnostics;

namespace AOOSTAR.UI.Services;

/// <summary>
/// 报错朗读与彩蛋播放的出口（M15，SDS §2）：<see cref="BibiBobo.Synth"/> →
/// <see cref="BibiBobo.ToWav"/> → 内存流 → <see cref="SoundPlayer"/> 异步播放。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单实例复用同一个 <see cref="SoundPlayer"/> 并在播放前先 Stop</b>：
/// 反复快速报错时若每次都新建播放器，多条语音会叠加成听不清的混响；Stop 后换流，
/// 新播放立即掐掉旧的——同一时刻最多只有一句"哔哔啵啵"。
/// </para>
/// <para>
/// <b>为什么失败静默</b>：朗读是报错的附加通道，不是报错本身。无声卡/静音机器上
/// <see cref="SoundPlayer"/> 抛异常时，让它在 <see cref="MainWindow.Report"/> 路径上炸开，
/// 等于"音效坏了把真错误顶没了"——记一条 <see cref="UiLog"/>，报错流程照常走完。
/// </para>
/// <para>
/// <b>为什么播放是"合成整个 WAV 再交流"</b>：合成是毫秒级纯计算，一次成型交给系统播放，
/// 不必自建音频图；也顺便把"采样缓冲"与"播放状态"两个生命周期合并到本类一处管理。
/// </para>
/// </remarks>
public sealed class BibiBoboPlayer : IDisposable
{
    private readonly SoundPlayer _player = new();

    // Play 可能被高频触发（连点报错）：Stop/换流必须在同一把锁内完成，
    // 否则两次 Play 交错的 Stop 会把对方刚给的流掐掉。
    private readonly object _gate = new();

    // 当前挂着的流：换新流前先 Stop 并释放旧流，避免内存里的 WAV 堆积。
    private MemoryStream? _stream;

    /// <summary>合成 <paramref name="text"/> 并异步播放（打断上一句）。</summary>
    /// <param name="text">要说的话（调用方负责截断，见 <see cref="MainWindow.Report"/> 的 48 字口径）。</param>
    public void Play(string text)
    {
        try
        {
            var wav = BibiBobo.ToWav(BibiBobo.Synth(text));
            lock (_gate)
            {
                // 新播放立即停旧的：SoundPlayer 单实例，Stop 后换流才不会残留上一次的队列。
                _player.Stop();
                _stream?.Dispose();
                _stream = new MemoryStream(wav);
                _player.Stream = _stream;
                // Play（异步）而不是 PlaySync：报错朗读不能挡住状态条的 10 s 收起等 UI 节拍。
                _player.Play();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 音效失败不影响报错本身（SDS §2）：只留一条排障线索。
            UiLog.Write("bibi", "播放失败：" + ex.GetType().Name); // i18n:ignore 诊断日志，不进界面
        }
    }

    /// <summary>停止播放并释放（窗口关闭时调用）。</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _player.Stop();
            _stream?.Dispose();
            _stream = null;
            _player.Dispose();
        }
    }
}
