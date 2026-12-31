using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed partial class Desktop
{
    private CurveChanges changes = new();
    private bool profilesOpen;
    private readonly int[] preview = NexControl.Template(1);
    private double? hoverTemperature;

    private int[] ShownCurve() => editingFan ? draft : control?.Curve ??
        (control is { Fan: >= 0 and <= 2 } c ? NexControl.Template(c.Fan) : preview);

    private void EditPoint(int index)
    {
        point = Math.Clamp(index, 0, draft.Length / 2 - 2);
        Render();
    }

    private void Nudge(int temperature, int duty)
    {
        if (!editingFan) return;
        var bounds = CurveRange.For(draft, point);
        var next = draft.ToArray();
        int i = point * 2;
        next[i] = Math.Clamp(next[i] + temperature, bounds.MinTemp, bounds.MaxTemp);
        next[i + 1] = Math.Clamp(next[i + 1] + duty, bounds.MinDuty, bounds.MaxDuty);
        changes.Record(draft, next, point);
        draft = next;
        Render();
    }

    private void ChangeCount(bool insert)
    {
        if (!editingFan || CurveChanges.Resize(draft, point, insert) is not { } next) return;
        changes.Record(draft, next.Curve, point);
        draft = next.Curve;
        EditPoint(next.Point);
    }

    private void StepHistory(bool forward)
    {
        (draft, point) = changes.Step(draft, point, forward);
        Render();
    }

    private void FanCard(nint parent)
    {
        var card = Card(parent, false);
        var main = Box(card, true, 13);
        var profiles = Box(card, true, 15);
        bindings.Add(() =>
        {
            gtk_widget_set_visible(card, control != null || hardwareError == "offline" ? 1 : 0);
            gtk_widget_set_visible(main, !profilesOpen ? 1 : 0);
            gtk_widget_set_visible(profiles, profilesOpen ? 1 : 0);
            gtk_widget_set_sensitive(card, control != null && pending == null ? 1 : 0);
        });

        var head = Box(main, false, 14);
        Text(head, "fanHeading", () => L("Linked fan curve", "双风扇联动曲线"), true);
        for (int i = 0; i < 2; i++)
        {
            int channel = i + 2;
            Text(head, "key", () => $"{L("Fan", "风扇")} {channel - 1}");
            Text(head, i == 0 ? "fanA" : "fanB", () => Value(Inputs("RPM").FirstOrDefault(r =>
                r.Chip == "it8613" && r.Channel.EndsWith($"fan{channel}_input", StringComparison.Ordinal))), true);
        }
        Button(head, () => L("New profile", "新建配置"), () =>
        {
            if (!editingFan) OpenFanDraft();
            else if (library != null && !library.Read()) profileResult = ProfileResult.File;
            profilesOpen = true;
            Render();
        }, style: "fanTab");

        var row = Box(main, false, 12);
        var modes = Box(row, false, 9, true);
        gtk_box_set_homogeneous(modes, 1);
        for (int i = 0; i < 3; i++)
        {
            int id = i;
            var b = Button(modes, () => TierName(id), () =>
            {
                if (!editingFan || DiscardDraft()) Send(new("fan", id));
            });
            bindings.Add(() => gtk_widget_set_name(b, !editingFan && control?.Fan == id ? "modeSelected" : "mode"));
        }
        Text(row, "key", () => editingFan ? selectedProfile?.Name ?? L("Curve draft", "曲线草稿") :
            control is { Fan: >= 0 } c ? $"{TierName(c.Fan)}  ·  {c.Duty}%" : TierName(-1), true);
        var owner = Button(row, () => control is { Fan: >= 0 }
            ? L("Release control", "交还控制权") : L("Take control", "接管风扇"), () =>
        {
            if (control is { Fan: < 0 }) Send(new("take"));
            else if (Ask(L("Release fan control?", "交还风扇控制权？"),
                L("Return both fans to automatic control. Power and startup settings stay unchanged.",
                  "两路风扇将恢复自动调速。功耗和开机设置保持不变。"), L("Release control", "交还控制权")) == 1)
                Send(new("auto-fan"));
        });
        bindings.Add(() => gtk_widget_set_name(owner, control is { Fan: >= 0 } ? "fanTab" : "fanTake"));

        var chart = Box(main, true, 5, style: "curvePanel");
        var legend = Box(chart, false, 10);
        Text(legend, "curveDot", () => "●");
        Text(legend, "reading", () => L("Fan duty", "风扇占空比"), true);
        Text(legend, "targetDot", () => "●");
        Text(legend, "key", () => !editingFan && control is { Fan: < 0 } ? L("Balanced preview", "平衡曲线预览")
            : editingFan || hoverTemperature != null ? L("Curve target", "曲线目标") : L("Current duty", "当前占空比"));
        Text(legend, "curveTarget", () =>
        {
            if (editingFan) return $"{draft[point * 2]:F1} °C    →    {draft[point * 2 + 1]:F1} %";
            if ((hoverTemperature ?? CpuTemperature?.Value) is not double temp) return "—";
            double duty = hoverTemperature == null && control is { Fan: >= 0 } c ? c.Duty : CurveTarget(ShownCurve(), temp);
            return $"{temp:F1} °C    →    {duty:F1} %";
        });
        var plot = Add(chart, Drawing(0, 240, art => art.Curve(ShownCurve(), editingFan ? point : -1,
            light, editingFan ? draft[point * 2] : hoverTemperature ?? CpuTemperature?.Value)));
        int plotHeight = 0;
        bindings.Add(() =>
        {
            int h = Math.Clamp(gtk_widget_get_allocated_height(window) - (editingFan ? 450 : 399), 166, 440);
            if (plotHeight != h) gtk_widget_set_size_request(plot, 0, plotHeight = h);
        });
        EnableCurveDrag(plot);
        FanTools(main);
        var bottom = Box(main, false, 10, style: "profileBar");
        Text(bottom, "key", () => ControlNote() is { Length: > 0 } msg ? msg : editingFan
            ? L("Drag a point or use the arrow keys.", "拖动控制点，或用方向键微调。")
            : control is { Fan: 3 } ? L("Fan changes leave power unchanged.", "单独调整风扇不会更改功耗。")
            : L("Presets are read-only. Choose New profile to edit a copy.", "预设曲线只读。选择「新建配置」可编辑副本。"), true);
        var edit = Button(bottom, () => L("Edit curve", "编辑曲线"), () =>
        {
            editingFan = true;
            OpenFanDraft();
        }, style: "mode");
        var revert = Button(bottom, () => L("Revert", "还原"), () => StartDraft(originalDraft, selectedProfile), style: "fanTab");
        var cancel = Button(bottom, () => L("Cancel", "取消"), () =>
        {
            if (!DiscardDraft()) return;
            editingFan = false;
            Render();
        }, style: "mode");
        var apply = Button(bottom, () => L("Apply curve", "应用曲线"),
            () => Send(new("fan", 3, Curve: [.. draft])), style: "applyCurve");
        bindings.Add(() =>
        {
            gtk_widget_set_visible(edit, !editingFan && control is { Fan: 3 } ? 1 : 0);
            gtk_widget_set_sensitive(revert, editingFan && DraftChanged ? 1 : 0);
            gtk_widget_set_visible(cancel, editingFan ? 1 : 0);
            gtk_widget_set_sensitive(apply, editingFan && control?.Curve?.SequenceEqual(draft) != true ? 1 : 0);
        });
        ProfilePage(profiles);
    }

    internal static double CurveTarget(int[] points, double temperature)
    {
        if (temperature <= points[0]) return points[1];
        for (int i = 2; i < points.Length; i += 2)
        {
            if (temperature > points[i]) continue;
            var fraction = (temperature - points[i - 2]) / (points[i] - points[i - 2]);
            return points[i - 1] + fraction * (points[i + 1] - points[i - 1]);
        }
        return points[^1];
    }

    private void FanTools(nint main)
    {
        var tools = Box(main, false, 8, style: "fanTools");
        bindings.Add(() => gtk_widget_set_visible(tools, editingFan ? 1 : 0));
        void Stepper(bool temp)
        {
            var stepper = Box(tools, false, 6);
            Button(stepper, () => "−", () => Nudge(temp ? -1 : 0, temp ? 0 : -1), style: "step");
            Text(stepper, "reading", () => temp ? $"{draft[point * 2]:F1} °C" : $"{draft[point * 2 + 1]:F1} %");
            Button(stepper, () => "+", () => Nudge(temp ? 1 : 0, temp ? 0 : 1), style: "step");
        }
        Stepper(true);
        Stepper(false);
        Box(tools, false, 0, true);
        var insert = Button(tools, () => L("Add point", "添加控制点"), () => ChangeCount(true), style: "mode");
        var remove = Button(tools, () => L("Remove point", "删除控制点"), () => ChangeCount(false), style: "mode");
        var undo = Button(tools, () => L("Undo", "撤销"), () => StepHistory(false), style: "mode");
        var redo = Button(tools, () => L("Redo", "重做"), () => StepHistory(true), style: "mode");
        bindings.Add(() =>
        {
            gtk_widget_set_sensitive(insert, draft.Length < 16 ? 1 : 0);
            gtk_widget_set_sensitive(remove, draft.Length > 6 && point > 0 ? 1 : 0);
            gtk_widget_set_sensitive(undo, changes.CanUndo ? 1 : 0);
            gtk_widget_set_sensitive(redo, changes.CanRedo ? 1 : 0);
        });
    }
}
