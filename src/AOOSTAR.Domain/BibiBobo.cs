// SPDX-License-Identifier: MIT
﻿// bibibobo 哔哔啵啵合成核心（M15，SDS §1）——把一句话变成"哔哔啵啵"的小人说话声。
// 做法只有五步：一条锯齿波 → 两个带通滤波器捏出口型 → 一个字一声（按字算出音高和口型）
// → 每个角色一组音阶 → 标点管语气。
//
// 移植署名（MIT，完整文本）：
//
//   Copyright (c) 2026 hakihakii (Lumoswitch) — https://github.com/hakihakii/bibibobo
//
//   MIT License
//
//   Permission is hereby granted, free of charge, to any person obtaining a copy
//   of this software and associated documentation files (the "Software"), to deal
//   in the Software without restriction, including without limitation the rights
//   to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
//   copies of the Software, and to permit persons to whom the Software is
//   furnished to do so, subject to the following conditions:
//
//   The above copyright notice and this permission notice shall be included in all
//   copies or substantial portions of the Software.
//
//   THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
//   IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
//   FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
//   AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
//   LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
//   OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
//   SOFTWARE.
//
// 算法逐行对译自上游的 bibibobo.js（98 行零依赖 JS），行为差异必须在测试里显式声明
// （BibiBoboTests：只钉确定性与结构性质——WAV 头 / 软限幅 / 语气差异，不做逐样本对账）。
//
// 为什么放 Domain：界面（报错朗读 + 彩蛋抽屉）与安装器（完成页按钮）双侧都要合成，
// Domain 是两者共享源文件的既定位置——安装器经 csproj 的 Compile Include 单文件编入，
// 不引整个程序集。本类型是纯函数：不碰 IO、不依赖 Domain 其他类型，两侧用法完全一致。

using System.Text.RegularExpressions;

namespace AOOSTAR.Domain;

/// <summary>
/// bibibobo 语音合成（MIT 移植，fish「大肥鱼」一条声线）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么只有 fish 一条声线</b>：用户裁决（SDS §1）固定大肥鱼；上游的 lumo 等其他声线
/// 不移植——留一条没人用的声线等于给"将来悄悄换声线"留后门，而声线是产品听觉身份的一部分。
/// </para>
/// <para>
/// <b>浮点顺序逐行保持</b>：DSP 里 <c>a*(b+c)</c> 与 <c>a*b+a*c</c> 的结果可能有最后一位的差，
/// 移植时表达式形态与上游一字不改，确定性由测试钉住（同文本两次合成字节相等）。
/// </para>
/// <para>
/// <b>JS 与 C# 的字符串语义差异只有一处要显式处理</b>：上游 <c>hash</c> 用
/// <c>[...s]</c> 展开——那是<b>按 code point</b> 迭代（代理对算一个数）；C# 的
/// <c>foreach (char …)</c> 是按 UTF-16 码元迭代，遇到 emoji/扩展汉字会得到不同的哈希，
/// 进而是不同的音高与口型。<see cref="Hash"/> 用 <see cref="char.ConvertToUtf32(int, int)"/>
/// 补齐这一处；BMP 内（全部汉字、英文、数字）两种迭代结果相同。
/// </para>
/// </remarks>
public static class BibiBobo
{
    /// <summary>2π（JS 的 <c>Math.PI * 2</c>；颤音相位计算用）。</summary>
    private const double Tau = Math.PI * 2;

    /// <summary>合成采样率（上游 <c>synth</c>/<c>toWav</c> 的默认值，44100 Hz 单声道）。</summary>
    public const int SampleRate = 44100;

    /// <summary>句子之间的停顿秒数（上游 <c>gap</c> 默认 0.22）。</summary>
    private const double GapSeconds = 0.22;

    /// <summary>
    /// 五种口型：每种只是两个共振峰频率（Hz）。
    /// </summary>
    /// <remarks>逐行对译自上游 <c>VOWELS</c>；顺序即编号（<see cref="Voice"/> 的 vowel 取模选取）。</remarks>
    public static readonly int[][] Vowels =
    [
        [800, 1200],
        [400, 2200],
        [350, 800],
        [600, 1700],
        [300, 2600],
    ];

    /// <summary>
    /// 一条声线的全部参数：音阶（MIDI 音高）、共振峰倍率、每个字的时长上限、字头小滑音、
    /// 尾音下滑量、音量、默认语速。
    /// </summary>
    /// <remarks>上游是 <c>VOICES</c> 字典里的对象字面量；这里只有 fish，收成一个 record。</remarks>
    /// <param name="Scale">音阶（MIDI 音高；按字的哈希取模选一颗音）。</param>
    /// <param name="Formant">共振峰倍率（决定"嗓门大小"的音色缩放）。</param>
    /// <param name="MaxDur">每个字的时长上限（秒）。</param>
    /// <param name="Hold">每个字实际时长 = step × hold（再与 MaxDur 取小）。</param>
    /// <param name="Chirp">字头小滑音（指数衰减的起始音高偏移，半音）。</param>
    /// <param name="Fall">句尾默认下滑量（半音；问句/感叹/省略另有规则）。</param>
    /// <param name="Gain">音量（线性增益）。</param>
    /// <param name="Step">每个字的间隔秒数。</param>
    public sealed record VoiceProfile(
        IReadOnlyList<int> Scale,
        double Formant,
        double MaxDur,
        double Hold,
        double Chirp,
        double Fall,
        double Gain,
        double Step);

    /// <summary>
    /// 大肥鱼（fish）：E5 G5 A5 B5 C6，尖亮的小人嗓。
    /// </summary>
    /// <remarks>逐行对译自上游 <c>VOICES.fish</c>；数值一字不改。</remarks>
    public static readonly VoiceProfile Fish = new(
        Scale: [76, 79, 81, 83, 84],
        Formant: 1.25,
        MaxDur: 0.13,
        Hold: 0.8,
        Chirp: 1.5,
        Fall: 0,
        Gain: 0.16,
        Step: 0.13);

    /// <summary>
    /// 同一个字永远得到同一个数，所以同一个字永远是同一声。
    /// </summary>
    /// <param name="s">任意字符串。</param>
    /// <returns><c>(h*31+cp) % 9973</c>，初值 7；按 <b>code point</b> 迭代（见类型 remarks）。</returns>
    public static int Hash(string s)
    {
        // 逐行对译：`[...s].reduce((h, c) => (h * 31 + c.codePointAt(0)) % 9973, 7)`。
        // 迭代必须按 code point：UTF-16 码元迭代会让代理对变成两个数，同一句话哈希不同。
        var h = 7;
        for (var i = 0; i < s.Length; i++)
        {
            int cp;
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                cp = char.ConvertToUtf32(s[i], s[i + 1]);
                i++;
            }
            else
            {
                // 孤立代理不是合法 code point：按码元值折叠（上游 JS 不会产生这种输入，
                // 这里只是不让坏串把哈希算歪——BMP 内两种迭代等价，行为不变）。
                cp = s[i];
            }

            h = (h * 31 + cp) % 9973;
        }

        return h;
    }

    /// <summary>
    /// 一个汉字算一声，一串英文或数字算一声。
    /// </summary>
    /// <param name="s">句子或整段话。</param>
    /// <returns>音节串（按出现顺序）；正则 <c>[A-Za-z_/.0-9]+|[\u4e00-\u9fff]</c>，与上游逐字相同。</returns>
    public static string[] Syllables(string s) =>
        [.. SyllablePattern.Matches(s).Select(match => match.Value)];

    /// <summary>音节切分正则（上游 <c>syllables</c> 的同一表达式）。</summary>
    private static readonly Regex SyllablePattern = new(
        @"[A-Za-z_/.0-9]+|[\u4e00-\u9fff]",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// 把一句话合成单声道采样（范围 -1..1；44100 Hz）。
    /// </summary>
    /// <param name="text">要说的话。问号结尾尾音上扬；带感叹号整句升高；省略号结尾整句压低、尾音下滑。</param>
    /// <returns>采样数组；空串/纯标点 → 非空的全零（静音）数组，不抛。</returns>
    /// <remarks>
    /// <para>
    /// <b>按标点切句、每句各自套一条语气规则</b>：问句只是句尾上扬、感叹是整句升高、
    /// 省略是整句压低——一个全局语调参数表达不了这三者的差异（上游的设计结论，照搬）。
    /// </para>
    /// <para>
    /// <b>软限幅</b>：末尾对每个样本做 <c>tanh(x*2.4)</c>——响一点也不破音；波形整体仍平滑。
    /// </para>
    /// </remarks>
    public static float[] Synth(string text)
    {
        // 上游：`text.match(/[^？?！!。.，,、；;…\n]+[？?！!。.，,、；;…]*/g)`。
        // 同一个正则拆出"句子本体 + 它自带的尾标点"——语气判定要看尾标点（ask/sad），
        // 音节切分要排除标点，一份匹配两个用途。
        var sentences = SentencePattern.Matches(text)
            .Select(match => match.Value)
            .Select(s => (Text: s, Tk: Syllables(s)))
            .Where(sentence => sentence.Tk.Length > 0)
            .ToArray();

        var voice = Fish;
        var sampleRate = SampleRate;
        var step = voice.Step;

        // 总时长 = Σ(每句音节数 × step + gap) + 0.4 s 尾巴；向上取整成样本数。
        double total = 0;
        foreach (var sentence in sentences)
        {
            total += sentence.Tk.Length * step + GapSeconds;
        }

        total += 0.4;
        var output = new float[(int)Math.Ceiling(total * sampleRate)];
        double t = 0.02;
        foreach (var (sentenceText, tk) in sentences)
        {
            var ask = AskPattern.IsMatch(sentenceText);
            var shout = ShoutPattern.IsMatch(sentenceText);
            var sad = SadPattern.IsMatch(sentenceText);
            for (var i = 0; i < tk.Length; i++)
            {
                var last = i == tk.Length - 1;
                var word = tk[i];
                // 语气规则（上游同一行）：感叹整句 +3、省略整句 −3；问尾另在 glide 里 +5。
                var midi = voice.Scale[Hash(word) % voice.Scale.Count]
                           + (shout ? 3 : 0)
                           - (sad ? 3 : 0);
                var dur = Math.Min(step * voice.Hold, voice.MaxDur)
                          + (last && (ask || shout || sad) ? 0.1 : 0);
                // 尾字滑音：问 +5、省略 −4、其余走声线默认（fish 的 fall = 0）。
                var glide = last && ask ? 5 : last && sad ? -4 : last ? voice.Fall : 0;
                Voice(output, sampleRate, t + i * step, midi, dur, voice, glide, Hash(word));
            }

            t += tk.Length * step + GapSeconds;
        }

        // 软限幅：响一点也不破音（上游同一行）。
        for (var i = 0; i < output.Length; i++)
        {
            output[i] = (float)Math.Tanh(output[i] * 2.4);
        }

        return output;
    }

    /// <summary>切句正则（上游 <c>synth</c> 的同一表达式）：一段非标点文字 + 它自带的尾标点。</summary>
    private static readonly Regex SentencePattern = new(
        @"[^？?！!。.，,、；;…\n]+[？?！!。.，,、；;…]*",
        RegexOptions.CultureInvariant);

    /// <summary>问句尾（上游 <c>/[？?]$/</c>）。</summary>
    private static readonly Regex AskPattern = new(@"[？?]$", RegexOptions.CultureInvariant);

    /// <summary>感叹（整句范围，上游 <c>/[！!]/</c> 不锚定）。</summary>
    private static readonly Regex ShoutPattern = new(@"[！!]", RegexOptions.CultureInvariant);

    /// <summary>省略尾（上游 <c>/(……|\.\.\.|…)$/</c>）。</summary>
    private static readonly Regex SadPattern = new(@"(……|\.\.\.|…)$", RegexOptions.CultureInvariant);

    /// <summary>
    /// 把一声写进 <paramref name="output"/>：音高 <paramref name="midi"/>，时长
    /// <paramref name="dur"/> 秒，<paramref name="glide"/> 是结尾滑多少个半音，
    /// <paramref name="vowel"/> 选口型。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>滑音 + 字头 chirp + 6 Hz 颤音 + 5 ms 起音 / 25 ms 收尾</b>，全部逐行对译：
    /// <c>env = min(1, x*200) * min(1, (dur-x)*40)</c> 的两个因子分别是 5 ms 起音与 25 ms 收尾。
    /// </para>
    /// <para>
    /// <b>vowel 是哈希不是 0..4</b>：调用方传 <c>Hash(word)</c>，取模后落到五种口型之一——
    /// 同一个字永远同一个口型，这正是"小人说话"的确定性来源（上游的设计）。
    /// </para>
    /// </remarks>
    public static void Voice(
        float[] output,
        int sampleRate,
        double t,
        double midi,
        double dur,
        VoiceProfile v,
        double glide = 0,
        int vowel = 0)
    {
        var osc = new Saw(sampleRate);
        var f1 = new Bandpass(sampleRate);
        var f2 = new Bandpass(sampleRate);
        var vowelPair = Vowels[vowel % Vowels.Length];
        var a = vowelPair[0];
        var b = vowelPair[1];
        var start = (int)Math.Floor(t * sampleRate);
        var n = (int)Math.Floor(dur * sampleRate);
        for (var i = 0; i < n && start + i < output.Length; i++)
        {
            var x = i / (double)sampleRate;
            // 滑音 + 字头小滑音 + 一点颤音（上游同一表达式，运算顺序不变）。
            var pitch = Mtof(midi + glide * (x / dur) + v.Chirp * Math.Exp(-x * 30))
                        * (1 + 0.012 * Math.Sin(Tau * 6 * x));
            var s = osc.Next(pitch);
            // 5 毫秒起音，25 毫秒收尾。
            var env = Math.Min(1, x * 200) * Math.Min(1, (dur - x) * 40);
            output[start + i] += (float)(
                (f1.Next(s, a * v.Formant, 4) + 0.7 * f2.Next(s, b * v.Formant, 5)) * env * v.Gain);
        }
    }

    /// <summary>MIDI 音高 → 频率（上游 <c>mtof</c>：440 Hz 为 A4）。</summary>
    private static double Mtof(double m) => 440 * Math.Pow(2, (m - 69) / 12);

    /// <summary>
    /// 抗混叠锯齿波（polyBLEP）：上游 <c>saw</c> 的闭包收成一个类。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>polyBLEP 的两段修正必须逐字保留</b>（含 <c>t + t</c> 这种不合并的写法）：
    /// 它修正的是锯齿波在 0/1 跳变处的混叠，表达式合并成代数等价形式会引入不同的浮点
    /// 舍入路径——听感上未必分辨得出，但"移植逐行对译"的审计口径就破了。
    /// </para>
    /// </remarks>
    private sealed class Saw(int sampleRate)
    {
        private double _ph;

        public double Next(double f)
        {
            var dt = f / sampleRate;
            _ph += dt;
            if (_ph >= 1)
            {
                _ph -= 1;
            }

            var v = 2 * _ph - 1;
            if (_ph < dt)
            {
                var t = _ph / dt;
                v -= t + t - t * t - 1;
            }
            else if (_ph > 1 - dt)
            {
                var t = (_ph - 1) / dt;
                v -= t * t + t + t + 1;
            }

            return v;
        }
    }

    /// <summary>
    /// 状态变量滤波器，取带通输出：上游 <c>bandpass</c> 的闭包收成一个类。
    /// </summary>
    /// <remarks>
    /// 截止频率先夹到 <c>sr/6</c>（奈奎斯特的 1/3）再进正弦——状态变量滤波器在这个范围之外
    /// 会失稳，上游就是这么防的，照搬。
    /// </remarks>
    private sealed class Bandpass(int sampleRate)
    {
        private double _lp;
        private double _bp;

        public double Next(double x, double fc, double q)
        {
            var f = 2 * Math.Sin(Math.PI * Math.Min(fc, sampleRate / 6.0) / sampleRate);
            var hp = x - _lp - _bp / q;
            _bp += f * hp;
            _lp += f * _bp;
            return _bp;
        }
    }

    /// <summary>
    /// 把采样打包成 16 位单声道 WAV 文件内容（44 字节头 + PCM）。
    /// </summary>
    /// <param name="samples">合成输出（-1..1）。</param>
    /// <param name="sampleRate">采样率（默认 44100）。</param>
    /// <returns>可直接写盘的 WAV 字节流。</returns>
    /// <remarks>
    /// <b>取整语义与 JS <c>Math.round</c> 对齐</b>：JS 是"四舍五入、.5 向 +∞"，C# 的
    /// <see cref="Math.Round"/> 默认是银行家舍入——用 <c>Math.Floor(x + 0.5)</c> 逐行复刻
    /// 上游（对负数同样成立：JS round(-0.5) = 0，floor(-0.5+0.5) = 0）。
    /// </remarks>
    public static byte[] ToWav(float[] samples, int sampleRate = SampleRate)
    {
        var dataLength = samples.Length * 2;
        var buffer = new byte[44 + dataLength];

        // 头部字段与上游一字不差：RIFF/WAVE 容器 + fmt 块（PCM、单声道、16 bit）+ data 块。
        WriteAscii(buffer, 0, "RIFF");
        WriteUint32(buffer, 4, (uint)(36 + dataLength));
        WriteAscii(buffer, 8, "WAVE");
        WriteAscii(buffer, 12, "fmt ");
        WriteUint32(buffer, 16, 16);
        WriteUint16(buffer, 20, 1);
        WriteUint16(buffer, 22, 1);
        WriteUint32(buffer, 24, (uint)sampleRate);
        WriteUint32(buffer, 28, (uint)(sampleRate * 2));
        WriteUint16(buffer, 32, 2);
        WriteUint16(buffer, 34, 16);
        WriteAscii(buffer, 36, "data");
        WriteUint32(buffer, 40, (uint)dataLength);

        for (var i = 0; i < samples.Length; i++)
        {
            // 先夹到 [-1,1] 再放大到 16 bit：软限幅之外再兜一道，防越界样本变成爆音。
            var clamped = Math.Clamp(samples[i], -1f, 1f);
            short value = (short)Math.Floor(clamped * 32767 + 0.5);
            buffer[44 + i * 2] = (byte)value;
            buffer[45 + i * 2] = (byte)((uint)value >> 8);
        }

        return buffer;
    }

    /// <summary>把 ASCII 串写进缓冲区（WAV 头的四个标记）。</summary>
    private static void WriteAscii(byte[] buffer, int offset, string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            buffer[offset + i] = (byte)text[i];
        }
    }

    /// <summary>小端写 uint32（WAV 头全部多字节字段都是小端）。</summary>
    private static void WriteUint32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    /// <summary>小端写 uint16。</summary>
    private static void WriteUint16(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
    }
}
