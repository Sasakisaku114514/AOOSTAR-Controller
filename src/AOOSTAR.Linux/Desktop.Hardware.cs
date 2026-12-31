using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed partial class Desktop
{
    private ControlReply? control;
    private Task<ControlReply?>? poll, action;
    private ControlRequest? pending;
    private long pollAt;
    private bool editingFan, checkedStartup;
    private int[] draft = NexControl.Template(1);
    private int point = 2;
    private string hardwareError = "";

    private string TierName(int tier) => tier switch
    {
        0 => L("Quiet", "安静"),
        1 => ModeName("balanced"),
        2 => ModeName("performance"),
        3 => L("Custom", "自定义"),
        _ => L("Automatic", "自动")
    };

    private void Send(ControlRequest command)
    {
        if (pending != null || control == null) return;
        pending = command;
        poll = null;
        hardwareError = "";
        action = NexControl.Call(command);
        Render();
    }

    private void UpdateHardware(long now)
    {
        if (pending != null)
        {
            if (action is not { IsCompleted: true }) return;
            var result = action.IsCompletedSuccessfully ? action.Result : null;
            var request = pending;
            action = null;
            if (result?.Error == "confirm")
            {
                int reply = Ask(L("Reduce cooling?", "确认降低散热档位"),
                    L("This fan curve is lower than recommended for the current power limit. The power limit will stay unchanged.",
                      "所选风扇曲线低于当前功耗档位的建议值。继续后功耗设置保持不变。"), L("Continue", "继续"));
                if (reply == 1)
                {
                    pending = request with { Confirm = result.Revision };
                    action = NexControl.Call(pending);
                    return;
                }
            }
            pending = null;
            control = result;
            if (result == null) powerEditor.Close();
            hardwareError = result?.Error == "confirm" ? "" : result?.Error ?? "offline";
            if (result?.Error == "")
            {
                if (request.Action is "power" or "reset") powerEditor.Close();
                if (request.Action is "fan" or "reset") editingFan = profilesOpen = false;
                if (request.Mode == 3)
                {
                    if (request.Action == "fan") prefs.SavedCurve = request.Curve;
                    else prefs.CustomWatts = request.Watts;
                    SavePreferences();
                }
            }
            pollAt = now + 800;
            Render();
            return;
        }
        if (poll is { IsCompleted: true })
        {
            var next = poll.IsCompletedSuccessfully ? poll.Result : null;
            if (control != null && next == null) hardwareError = "offline";
            if (next != null && (hardwareError == "offline" || hardwareError == "cooling" && next.Error == "")) hardwareError = "";
            control = next;
            if (next == null) powerEditor.Close();
            poll = null;
            Render();
            if (!checkedStartup && next?.Startup is { } startup)
            {
                checkedStartup = true;
                if (startup.FanPolicy == FanStartup.Ask && next.Fan < 0 && next.Error == "")
                {
                    int choice = Ask(L("Manage fans on startup?", "启动时接管风扇？"),
                        L("Use the saved fan curve now and on startup. You can change this in Settings.",
                          "立即应用已保存的风扇策略，并在下次启动时自动接管。可在设置中心修改。"),
                        L("Always take over", "总是接管"), decline: L("Never take over", "从不接管"));
                    if (choice == 1) Send(new("takeover"));
                    if (choice == 0) Send(new("boot-fan", (int)FanStartup.Never));
                    return;
                }
            }
        }
        if (poll == null && now >= pollAt)
        {
            pollAt = now + (page is "cooling" or "power" ? 1300 : 4500);
            if (control != null || File.Exists(NexControl.Endpoint))
                poll = NexControl.Call(new("status"));
        }
    }

    private string ControlNote() => (pending != null ? "pending" :
        hardwareError.Length > 0 ? hardwareError : control?.Error) switch
    {
        "pending" => L("Applying…", "正在应用…"),
        "power" => L("Power change unconfirmed. Check cooling and retry.", "未确认功耗设置，请检查散热后重试。"),
        "hot" => L("Wait for the CPU to cool before increasing power.", "请等待处理器降温后再提高功耗。"),
        "cooling" => L("Check both fans.", "请检查两路风扇。"),
        "invalid" => L("Check point order and curve slope.", "请检查曲线点顺序和斜率。"),
        "offline" => L("Control service disconnected", "控制服务已断开"),
        _ when control?.Startup?.StorageError == true => L("Startup settings unavailable. Save again.", "开机设置读写失败，请重新保存。"),
        _ when page == "power" && control?.Startup?.PowerSkipped == true => L("Power not restored. Select a mode.", "未恢复功耗，请手动选择档位。"),
        _ when page == "cooling" && control?.Startup?.FanSkipped == true => L("Fan profile not restored. Select a mode.", "未恢复风扇策略，请手动选择档位。"),
        _ => ""
    };

    private void FanStartupRow(nint box)
    {
        var row = Box(box, false, 8);
        bindings.Add(() => gtk_widget_set_visible(row, control?.Startup != null ? 1 : 0));
        Text(row, "key", () => L("Fans at startup", "开机风扇策略"), true);
        foreach (var policy in new[] { FanStartup.Ask, FanStartup.Always, FanStartup.Never })
        {
            bool active() => control?.Startup?.FanPolicy == policy;
            var button = Button(row, () => (active() ? "✓   " : "") + (policy switch
            {
                FanStartup.Ask => L("Ask at startup", "启动时询问"),
                FanStartup.Always => L("Always take over", "总是接管"),
                _ => L("Never take over", "从不接管")
            }), () => Send(new("boot-fan", (int)policy)));
            bindings.Add(() => gtk_widget_set_name(button, active() ? "modeSelected" : "mode"));
        }
    }
}
