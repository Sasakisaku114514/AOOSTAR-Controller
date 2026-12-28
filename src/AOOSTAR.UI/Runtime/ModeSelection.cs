using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.ViewModels;

namespace AOOSTAR.UI;

internal sealed partial class MainWindow
{
    private enum ModeSource { Page, Desktop, Touch, Tray }
    private sealed record FanChoice(ModeSource Source, string Action, string Power, string Question, long Expires);
    private FanChoice? _fanChoice;
    private bool _switchingMode;
    private long _modeRequest;

    private async Task ObserveCoolingAsync(Task<LinkResult> follow, long request)
    {
        try
        {
            var result = await follow;
            if (request != _modeRequest || _exiting || result == LinkResult.Applied) return;
            UiLog.Write("mode.cooling", result.ToString());
            if (result == LinkResult.PowerOnly) _linkNoticeKey = "Fan.LinkPowerOnly";
            SendDesktopState(null, EventArgs.Empty);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { UiLog.Write("mode.cooling", ex.GetType().Name); }
    }

    private string _linkNoticeKey = "";
    private string LinkNotice => _linkNoticeKey switch
    {
        "" => "",
        "Power.Reduction" when !PowerLimited => "",
        _ => T(_linkNoticeKey)
    };

    private DesktopHost.FanDialog? FanDialog(ModeSource surface)
    {
        if (_fanChoice is not { } choice || (choice.Source == ModeSource.Touch) != (surface == ModeSource.Touch))
            return null;
        string power = T(choice.Power == "performance" ? "Power.Tier.Performance" : "Power.Tier.Balanced");
        string fan = T(FanPowerLink.FanTarget(choice.Action) == "silent" ? "Fan.Preset.Silent" : "Fan.Preset.Standard");
        string title = $"{T("Power.Tiers")} · {power}   /   {T("Nav.Fan")} · {fan}";
        return new(choice.Question, title, T("Fan.LowerHint"), T("Fan.LowerAccept"), T("Action.Cancel"));
    }

    private void CancelFanDialog()
    {
        _fanChoice = null;
        if (_prompt == "lower-fan") _prompt = "";
    }

    private async Task RequestPresetAsync(string action, string watch, ModeSource source, string? approvedPower = null)
    {
        if (_switchingMode || _working && source != ModeSource.Page) return;
        bool power = watch == "watch-power";
        bool ok = false;
        bool asking = false;
        _switchingMode = true;
        try
        {
            DelegateCommand? Resolve() => PresetCommand(action, watch, source is ModeSource.Page or ModeSource.Touch);
            if (!_desktopReady || Resolve() is not { } command) return;
            long request = ++_modeRequest;
            CancelFanDialog();
            if (!power && FanPowerLink.FanTarget(action) is { Length: > 0 } target)
            {
                if (!_power.HasFreshPower)
                {
                    await _power.ReadForTrayAsync(PageToken);
                    if (!_power.HasFreshPower && target != "performance")
                    {
                        await Task.Delay(100, PageToken);
                        await _power.ReadForTrayAsync(PageToken);
                    }
                }
                if (Resolve() is null || source == ModeSource.Touch && _touchWatch != watch) return;
                string tier = _power.HasFreshPower && _power.IsCustomActive ? _power.CoolingLevel() : _power.PanelTier;
                if (FanPowerLink.Below(target, tier) && approvedPower != tier)
                {
                    _fanChoice = new(source, action, tier, Guid.NewGuid().ToString("N"), Environment.TickCount64 + 60000);
                    if (source != ModeSource.Touch) _prompt = "lower-fan";
                    if (source == ModeSource.Tray && !PresentController()) { CancelFanDialog(); return; }
                    asking = ok = true;
                    return;
                }
            }

            if (power) _linkNoticeKey = "";
            if (!power)
            {
                ok = await command.TryExecuteAsync(null);
                return;
            }

            string level = action switch
            {
                "undo" => _power.UndoTier,
                "watts" => "custom",
                _ => action["power-".Length..]
            };
            if (level.Length == 0) return;
            var result = await FanPowerLink.ApplyAsync(_power, _fan, command, level,
                () => request == _modeRequest && ControlReady && !_panelSwitching && !_settings.IsBusy, PageToken,
                follow => _ = ObserveCoolingAsync(follow, request));
            _linkNoticeKey = result switch
            {
                LinkResult.FanFailed => "Fan.LinkFanFailed",
                LinkResult.FanRaisedOnly => "Fan.LinkRaisedOnly",
                LinkResult.PowerOnly => "Fan.LinkPowerOnly",
                _ => ""
            };
            UiLog.Write("mode.link", $"source={source} tier={level} result={result}");
            ok = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { UiLog.Write("mode.link", ex.GetType().Name); }
        finally
        {
            _switchingMode = false;
            if (source == ModeSource.Touch) _touchBlocked = !ok;
            else if (source == ModeSource.Desktop) _desktopBlocked = !ok;
            else if (source == ModeSource.Page && !ok) _notice = T("Error.ControlUnavailable");
            else if (source == ModeSource.Tray && !asking)
            {
                string result = power ? _power.StatusSlotText : _fan.FeedbackText;
                if (power && _linkNoticeKey.Length != 0) _tray?.Warn(LinkNotice);
                else if (!ok || !power && string.IsNullOrWhiteSpace(result)) _tray?.Warn(T("Error.ControlUnavailable"));
                else if (!string.IsNullOrWhiteSpace(result)) _tray?.Notify(result);
            }
            SendDesktopState(null, EventArgs.Empty);
        }
    }
}
