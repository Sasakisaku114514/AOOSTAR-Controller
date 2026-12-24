namespace AOOSTAR.Domain.Tests;

/// <summary>
/// bibibobo 合成核心（M15，SDS §6）：钉<b>确定性与结构性质</b>，不做逐样本对账。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不与上游 JS 做逐样本对账</b>：跨语言浮点（JS number vs .NET double 的求值顺序、
/// Math.Tanh 的实现差）会让"逐样本相等"变成不可维护的脆断言；而用户可感知的正确性
/// 全部由这些结构性质承载——同一个字永远是同一声、WAV 头是标准格式、响一点不破音、
/// 语气规则真的改变了波形。
/// </para>
/// <para>
/// <b>行为差异必须显式声明</b>（文件头注释的约定）：本套件就是"声明"的落点——
/// 例如取整语义（<c>Math.Floor(x + 0.5)</c> 对齐 JS <c>Math.round</c>）在这里被
/// WAV 样本界与确定性界间接钉住。
/// </para>
/// </remarks>
public sealed class BibiBoboTests
{
    // =====================================================================================
    // 确定性：同一个字永远同一声
    // =====================================================================================

    [Fact]
    public void 同文本两次合成字节相等()
    {
        // "没饭了？没饭了！" 是产品默认文案：整条链路（哈希 → 音高/口型 → DSP）必须确定，
        // 否则"同一个字同一声"的小人感就塌了（上游 hash 的设计目的）。
        var first = BibiBobo.ToWav(BibiBobo.Synth("没饭了？没饭了！"));
        var second = BibiBobo.ToWav(BibiBobo.Synth("没饭了？没饭了！"));

        Assert.Equal(first, second);
    }

    [Fact]
    public void 哈希对同一输入稳定且落在取值域内()
    {
        Assert.Equal(BibiBobo.Hash("白"), BibiBobo.Hash("白"));
        Assert.Equal(BibiBobo.Hash("bibibobo"), BibiBobo.Hash("bibibobo"));
        Assert.InRange(BibiBobo.Hash("白"), 0, 9972);
        Assert.InRange(BibiBobo.Hash("bibibobo"), 0, 9972);
    }

    [Fact]
    public void 哈希金值与上游JS一致()
    {
        // 金值由上游 bibibobo.js 的 hash() 实算取得（node，2026-11-18）：改 31/9973/初值 7
        // 或迭代细节都会在这里红——那是"与上游行为分叉"，不是普通回归。
        Assert.Equal(230, BibiBobo.Hash("bibibobo"));
        Assert.Equal(6923, BibiBobo.Hash("没饭了"));
        Assert.Equal(2391, BibiBobo.Hash("安装完成了"));
    }

    [Fact]
    public void 哈希代理对按码点折叠与上游一致()
    {
        // 😀 是代理对（U+1F600=128512）：JS 的 [...s] 展开成单个码点；C# 必须经
        // char.ConvertToUtf32 走同一条路，按 UTF-16 码元迭代就会得到不同的数。
        // 金值同样取自上游 node 实算。
        Assert.Equal(9053, BibiBobo.Hash("😀"));
        Assert.Equal(BibiBobo.Hash("😀"), BibiBobo.Hash("😀"));
    }

    // =====================================================================================
    // 音节切分：一个汉字一声，一串英文/数字一声
    // =====================================================================================

    [Theory]
    [InlineData("今天吃白饭？", 5)]        // 五个汉字各一声，问号不算
    [InlineData("bibibobo123", 1)]        // 一串英文数字是一声
    [InlineData("没饭了！", 3)]
    [InlineData("，。！？", 0)]            // 纯标点：没有音节
    [InlineData("", 0)]
    public void 音节数符合一个汉字一声一口径(string text, int expected)
    {
        Assert.Equal(expected, BibiBobo.Syllables(text).Length);
    }

    // =====================================================================================
    // WAV 头：44 字节标准 PCM 头（长度字段是安装器/播放器的接口）
    // =====================================================================================

    [Fact]
    public void WAV头部字段与长度正确()
    {
        var samples = BibiBobo.Synth("没饭了");
        var wav = BibiBobo.ToWav(samples);
        var dataLength = samples.Length * 2; // 16 bit 单声道

        // 四个块标记逐字比对（RIFF/WAVE/fmt /data）。
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal("fmt ", System.Text.Encoding.ASCII.GetString(wav, 12, 4));
        Assert.Equal("data", System.Text.Encoding.ASCII.GetString(wav, 36, 4));

        // 长度字段：RIFF 块长 = 36 + 数据长；data 块长 = 样本数 × 2。
        Assert.Equal(36 + dataLength, BitConverter.ToInt32(wav, 4));
        Assert.Equal(dataLength, BitConverter.ToInt32(wav, 40));

        // 格式：44100 Hz、单声道（声道数 1）、16 bit。
        Assert.Equal(44100, BitConverter.ToInt32(wav, 24));
        Assert.Equal(44100 * 2, BitConverter.ToInt32(wav, 28));
        Assert.Equal(1, BitConverter.ToUInt16(wav, 22));
        Assert.Equal(16, BitConverter.ToUInt16(wav, 34));

        // 总长 = 头 44 + 数据。
        Assert.Equal(44 + dataLength, wav.Length);
    }

    // =====================================================================================
    // 语气规则：问句与陈述句波形不同
    // =====================================================================================

    [Fact]
    public void 问号与句号输出不同_语气规则生效()
    {
        // 同一句话只换尾标点：问尾 +5 半音滑（glide）必须改变波形——
        // 这是"小人语气"唯一能让用户听出来的差异，静默丢失等于彩蛋失去全部表现力。
        var ask = BibiBobo.Synth("今天吃白饭？");
        var plain = BibiBobo.Synth("今天吃白饭。");

        Assert.Equal(ask.Length, plain.Length);
        Assert.NotEqual(ask, plain);
    }

    // =====================================================================================
    // 软限幅：响一点也不破音
    // =====================================================================================

    [Fact]
    public void 软限幅无削波_样本界不超过16bit()
    {
        // tanh 的界是 (-1,1)，但 ToWav 的样本通路要独立验证：任何输入都不该越出 16 bit。
        // 用长句子（多字叠加）逼近限幅器的实际工作点。
        var wav = BibiBobo.ToWav(BibiBobo.Synth("没饭了？没饭了！今天吃白饭！bibibobo，白饭。"));
        var dataLength = BitConverter.ToInt32(wav, 40);

        for (var i = 0; i < dataLength / 2; i++)
        {
            var sample = BitConverter.ToInt16(wav, 44 + i * 2);
            Assert.InRange(sample, -32767, 32767);
        }
    }

    // =====================================================================================
    // 边界：空串 / 纯标点 → 非空静音输出，不抛
    // =====================================================================================

    [Theory]
    [InlineData("")]
    [InlineData("……")]
    [InlineData("，。！？…")]
    public void 空串与纯标点产出非空静音且不抛(string text)
    {
        var wav = BibiBobo.ToWav(BibiBobo.Synth(text));

        // 尾巴 0.4 s 恒在：输出非空（44 头 + 样本），且全部样本为 0（没有可发声的音节）。
        Assert.True(wav.Length > 44);
        var dataLength = BitConverter.ToInt32(wav, 40);
        Assert.True(dataLength > 0);
        for (var i = 0; i < dataLength / 2; i++)
        {
            Assert.Equal(0, BitConverter.ToInt16(wav, 44 + i * 2));
        }
    }
}
