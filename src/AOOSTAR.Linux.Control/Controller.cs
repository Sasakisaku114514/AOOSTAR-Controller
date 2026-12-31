using AOOSTAR.Domain;

namespace AOOSTAR.Linux.Control;

internal interface IHardware
{
    bool HasChanges { get; }
    double Temperature();
    bool Spinning();
    void SetFans(int duty);
    Limits ReadPower();
    void SetPower(Limits old, Limits target);
    void Restore();
    void RestoreFans();
}

internal sealed class Controller(IHardware board)
{
    private Limits actual = board.ReadPower();
    private FanCurveEvaluator? evaluator;
    private int fan = -1, power = -1, duty;
    private int[]? custom;
    private long revision = DateTime.UtcNow.Ticks;
    private int faults;
    private bool failed;
    private long last;
    private long nextRead;
    private bool powerDirty;
    private (Limits Target, int Mode)? resumePower;
    private int resumeAttempts;
    internal bool CanRemember { get; private set; }
    internal bool ConfirmedReduction { get; private set; }

    // Startup is independent of fan takeover. Never infer a factory ceiling from a saved preference.
    internal bool RestorePower(int mode, int watts)
    {
        var target = NexControl.Target(mode, watts);
        try
        {
            Refresh();
            if (!target.Within(actual)) return false;
            if (target != actual)
            {
                board.SetPower(actual, target);
                Refresh();
                if (actual != target) return false;
            }
            power = mode;
            revision++;
            return true;
        }
        catch (IOException) { powerDirty = true; return false; }
    }

    private ControlReply Reply(string error = "") =>
        new(fan, power < 0 ? NexControl.Identify(actual) : power, actual, duty, revision,
            error.Length > 0 ? error : failed ? "cooling" : powerDirty ? "power" : "", custom, board.HasChanges);

    private void Refresh()
    {
        nextRead = Environment.TickCount64 + 5000;
        var observed = board.ReadPower();
        if (!observed.Valid) throw new IOException("Power limits unavailable");
        powerDirty = false;
        if (actual != observed)
        {
            actual = observed;
            power = -1;
            revision++;
        }
    }

    private void Hold(FanCurveEvaluator curve, bool immediate)
    {
        double temp = board.Temperature();
        if (!double.IsFinite(temp) || temp is <= 0 or >= 125) throw new IOException("Temperature unavailable");
        int requested = temp >= 90 ? 100 : Math.Clamp((int)Math.Round(curve.Evaluate(temp)), 30, 100);
        if (!immediate && duty > requested) requested = Math.Max(requested, duty - 5);
        board.SetFans(requested);
        duty = requested;
    }

    private void Select(int mode, int[]? points = null)
    {
        var next = new FanCurveEvaluator(NexControl.Curve(mode, points),
            mode == 3 ? 2 : FanCurvePresets.All[mode].HysteresisC, 30);
        Hold(next, true);
        evaluator = next;
        fan = mode;
        custom = points;
        revision++;
        last = Environment.TickCount64;
    }

    private void Protect()
    {
        if (evaluator == null && !board.HasChanges) return;
        failed = true;
        try { board.SetFans(100); duty = 100; }
        catch (IOException) { duty = 0; }
    }

    internal void Resume(long now)
    {
        revision++;
        evaluator?.Reset();
        resumePower = power >= 0 ? (actual, power) : null;
        resumeAttempts = resumePower.HasValue ? 5 : 0;
        if (resumePower == null)
        {
            try { Refresh(); } catch (IOException) { powerDirty = true; }
        }
        last = now - 1000;
        Tick(now);
    }

    private void ResumeLimits()
    {
        if (resumePower is not { } saved) return;
        try
        {
            Refresh();
            // Respect tighter limits set by the platform while asleep.
            if (saved.Target != actual && saved.Target.Within(actual))
            {
                board.SetPower(actual, saved.Target);
                Refresh();
                if (actual != saved.Target) throw new IOException("Resume limits unconfirmed");
            }
            if (actual == saved.Target) power = saved.Mode;
            resumePower = null;
        }
        catch (IOException)
        {
            powerDirty = true;
            if (--resumeAttempts == 0) resumePower = null;
        }
    }

    internal void Tick(long now)
    {
        if (now - last < 1000) return;
        last = now;
        ResumeLimits();
        if (evaluator == null && !failed) return;
        try
        {
            faults = board.Spinning() ? 0 : faults + 1;
            if (faults >= 3) { Protect(); return; }
            if (evaluator == null) Select(2);
            else Hold(evaluator, false);
            failed = false;
        }
        catch (IOException) { Protect(); }
    }

    internal ControlReply Execute(ControlRequest request)
    {
        CanRemember = false;
        ConfirmedReduction = false;
        if (request.Action == "status")
        {
            if (Environment.TickCount64 >= nextRead)
                try { Refresh(); } catch (IOException) { powerDirty = true; }
            return Reply();
        }
        if (request.Action is not ("power" or "fan" or "reset" or "auto-fan")) return Reply("invalid");
        try
        {
            if (request.Action == "auto-fan")
            {
                if (request.Mode != -1 || request.Watts != 0 || request.Curve != null || request.Confirm != 0)
                    return Reply("invalid");
                board.RestoreFans();
                evaluator = null;
                fan = -1;
                custom = null;
                duty = faults = 0;
                failed = false;
                revision++;
                return Reply();
            }
            if (request.Action == "reset")
            {
                resumePower = null;
                evaluator = null;
                board.Restore();
                fan = power = -1;
                custom = null;
                duty = faults = 0;
                powerDirty = failed = false;
                revision++;
                Refresh();
                return Reply();
            }

            if (request.Action == "fan")
            {
                if (request.Watts != 0) return Reply("invalid");
                var curve = NexControl.Curve(request.Mode, request.Curve);
                try { Refresh(); } catch (IOException) { powerDirty = true; }
                bool reduction = NexControl.NeedsConfirmation(request.Mode, curve, powerDirty ? NexControl.Target(2) : actual);
                if (reduction && request.Confirm != revision) return Reply("confirm");
                if (failed || !board.Spinning()) return Reply("cooling");
                Select(request.Mode, request.Curve);
                CanRemember = !powerDirty;
                ConfirmedReduction = reduction;
                return Reply();
            }

            if (request.Curve != null) return Reply("invalid");
            var target = NexControl.Target(request.Mode, request.Watts);
            resumePower = null;
            try { Refresh(); }
            catch (IOException) { powerDirty = true; return Reply("power"); }
            var prior = actual;
            int level = NexControl.Tier(target);
            int previous = NexControl.Tier(prior);
            bool reducing = target.Within(prior) && target != prior;
            bool keepCurve = request.Mode == 3 && evaluator != null && fan >= level;
            bool healthy;
            try
            {
                healthy = !failed && board.Spinning();
                if (!healthy && !reducing) return Reply("cooling");
                if (!target.Within(prior) && board.Temperature() >= 85) return Reply("hot");
                if (healthy)
                {
                    bool customTooLow = fan == 3 && !target.Within(prior) &&
                        NexControl.NeedsConfirmation(3, evaluator!.Curve, target);
                    if (fan == -1 || fan < level || fan == 3 && (!keepCurve || customTooLow))
                    {
                        Select(Math.Max(level, previous));
                        keepCurve = false;
                    }
                    else Hold(evaluator!, true);
                }
            }
            catch (IOException) when (reducing)
            {
                Protect();
                healthy = false;
            }
            if (prior != target)
            {
                try
                {
                    board.SetPower(prior, target);
                    Refresh();
                    if (actual != target) throw new IOException("Power not confirmed");
                }
                catch (IOException)
                {
                    powerDirty = true;
                    try { Refresh(); } catch (IOException) { }
                    return Reply("power");
                }
            }
            actual = target;
            power = request.Mode;
            powerDirty = false;
            revision++;
            if (healthy && !keepCurve && fan != level) Select(level);
            CanRemember = healthy;
            return Reply();
        }
        catch (ArgumentException) { return Reply("invalid"); }
        catch (IOException)
        {
            if (request.Action == "reset") throw;
            Protect();
            return Reply("cooling");
        }
    }
}
