namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 出厂风扇曲线预设的应用入口（<c>fan.preset</c> 的唯一依赖）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要这个端口</b>：预设的落地分两半——首拍立即写（分派器经既有写队列做，
/// 拿到真实的 applied/readback）与之后每秒按温度重写（<see cref="AOOSTAR.Application.Control.FanCurvePump"/>
/// 的既有 1 Hz 节拍，实测固件会在数秒内夺回单次写入，1 Hz 持续重写才是锁存稳定的来源，SDS #106）。
/// 两半都需要"知道曲线与关键温度"的事实，而那是组合根的装配（泵实例 + 关键传感器集合）；
/// 协议层只回答"给我首拍值"与"把这条曲线装进去"，不重复实现任何一条门。
/// </para>
/// <para>
/// <b>键的口径</b>：本端口只接受领域稳定键（<c>quiet</c>/<c>standard</c>/<c>aggressive</c>，
/// <see cref="AOOSTAR.Domain.FanCurvePresets"/> 的 Key）；协议词表（<c>silent</c>/<c>balanced</c>/
/// <c>performance</c>）到领域键的映射是分派器的职责。
/// </para>
/// </remarks>
public interface IFanPresetApplier
{
    /// <summary>
    /// 按当前关键温度代入预设曲线，求首拍应下发的占空比。
    /// </summary>
    /// <param name="presetKey">领域稳定键。</param>
    /// <returns>
    /// 首拍占空比；<b>无有效关键温度或键未知时为 <c>null</c></b>——没有温度就没有可信的档位，
    /// 编一个默认值下发等于伪造数值（SDS §3.5 同口径）。
    /// </returns>
    double? EvaluateFirstDuty(string presetKey);

    /// <summary>
    /// 把预设装入既有 1 Hz 曲线应用路径（换曲线实例 + 复位滞回状态）。
    /// </summary>
    /// <param name="presetKey">领域稳定键；未知键抛 <see cref="ArgumentException"/>（分派器已做词表校验，
    /// 走到这里说明契约被破坏，应当场炸出而不是静默）。</param>
    void Arm(string presetKey);
}
