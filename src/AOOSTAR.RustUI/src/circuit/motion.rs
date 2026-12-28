//! Only the instrument graphics interpolate. Numeric labels always show
//! the last valid sample, and none of this state enters the command path.
use super::*;
use crate::panel_data::Reading;

#[derive(Clone, Copy)]
struct Clock {
    time: f64,
    frame: u64,
}
impl Clock {
    fn read(ctx: &Context) -> Self {
        Self {
            time: ctx.input(|i| i.time),
            frame: ctx.cumulative_pass_nr(),
        }
    }
    fn follows(self, last: Self) -> bool {
        self.frame <= last.frame.saturating_add(1) && (0.0..1.5).contains(&(self.time - last.time))
    }
}

fn smooth(x: f32) -> f32 {
    let t = x.clamp(0., 1.);
    t * t * (3. - 2. * t)
}

#[derive(Clone, Copy)]
struct Travel {
    from: f32,
    to: f32,
    start: f64,
    duration: f32,
}
impl Travel {
    fn position(self, now: f64) -> (f32, bool) {
        let elapsed = (now - self.start) as f32 / self.duration;
        if elapsed >= 1. || self.from == self.to {
            return (self.to, false);
        }
        (self.from + (self.to - self.from) * smooth(elapsed), true)
    }
}

#[derive(Clone, Copy)]
struct Needle {
    source: Id,
    last: Clock,
    movement: Travel,
}
fn sample(slot: &mut Option<Needle>, now: Clock, value: Option<(Id, f32)>) -> (Option<f32>, bool) {
    let Some((source, to)) = value else {
        *slot = None;
        return (None, false);
    };
    let prev = slot.filter(|v| v.source == source && now.follows(v.last));
    let movement = match prev {
        Some(v) if v.movement.to == to => v.movement,
        Some(v) => {
            let (from, _) = v.movement.position(now.time);
            Travel {
                from,
                to,
                start: now.time,
                duration: 0.26 + 0.30 * (from - to).abs(),
            }
        }
        None => Travel {
            from: 0.,
            to,
            start: now.time,
            duration: 0.64,
        },
    };
    *slot = Some(Needle {
        source,
        last: now,
        movement,
    });
    let (f, active) = movement.position(now.time);
    (Some(f), active)
}

fn tick(ctx: &Context, active: bool) {
    // VSync stays enabled. Stop asking for animation frames once settled.
    if active {
        ctx.request_repaint_after_secs(1. / 60.);
    }
}

pub(super) fn needle(ctx: &Context, column: i32, item: Option<&Reading>) -> Option<f32> {
    let value = item.and_then(|v| {
        let (n, m) = v.value.zip(v.max)?;
        if !n.is_finite() || !m.is_finite() || m <= 0. {
            return None;
        }
        let source = Id::new((&v.id, &v.source, &v.title, &v.unit, m.to_bits()));
        Some((source, (n / m).clamp(0., 1.) as f32))
    });
    let now = Clock::read(ctx);
    let (position, active) = ctx.data_mut(|d| {
        sample(
            d.get_temp_mut_or_default(Id::new(("needle", column))),
            now,
            value,
        )
    });
    tick(ctx, active);
    position
}

#[derive(Clone, Copy)]
struct Shift {
    mode: Mode,
    from: Palette,
    shown: Palette,
    start: f64,
    last: Clock,
}
const SHIFT: &str = "circuit-shift";
fn mix(a: C, b: C, t: f32) -> C {
    let channel = |x: u8, y: u8| (x as f32 + (y as f32 - x as f32) * t).round() as u8;
    C::from_rgb(
        channel(a.r(), b.r()),
        channel(a.g(), b.g()),
        channel(a.b(), b.b()),
    )
}
pub(super) fn tint(ctx: &Context, mode: Mode, mut target: Palette) -> Palette {
    let now = Clock::read(ctx);
    let (tinted, moving) = ctx.data_mut(|d| {
        let state = d.get_temp_mut_or_insert_with(Id::new(SHIFT), || Shift {
            mode,
            from: target,
            shown: target,
            start: now.time,
            last: now,
        });
        if !now.follows(state.last) {
            state.from = target;
            state.start = now.time;
        } else if state.mode != mode {
            state.from = state.shown;
            state.start = now.time;
        }
        state.mode = mode;
        state.last = now;
        let elapsed = (now.time - state.start) as f32;
        let t = smooth(elapsed / 0.48);
        let a = state.from;
        target.accent = mix(a.accent, target.accent, t);
        target.bg = mix(a.bg, target.bg, t);
        target.line = mix(a.line, target.line, t);
        target.subtle = mix(a.subtle, target.subtle, t);
        target.panel = mix(a.panel, target.panel, t);
        state.shown = target;
        (target, elapsed < 0.88)
    });
    tick(ctx, moving);
    tinted
}

pub(super) fn sweep(ctx: &Context) -> Option<f32> {
    let now = Clock::read(ctx);
    let state = ctx.data(|d| d.get_temp::<Shift>(Id::new(SHIFT)))?;
    let t = (now.time - state.start) as f32 / 0.88;
    (t < 1.).then(|| smooth(t))
}

#[cfg(test)]
mod tests {
    use super::*;
    fn at(time: f64, frame: u64) -> Clock {
        Clock { time, frame }
    }
    #[test]
    fn mode_changes_blend_once_and_remain_dark() {
        let ctx = Context::default();
        let draw = |time, tier: &str| {
            let mut result = None;
            let _ = ctx.run(
                RawInput {
                    time: Some(time),
                    ..Default::default()
                },
                |ctx| {
                    let colors = Signal::resolve(Some(tier), -1).palette(ctx);
                    assert!(colors.bg.r() < 64);
                    result = Some((colors.accent, sweep(ctx).is_some()));
                },
            );
            result.unwrap()
        };
        let a = draw(0., "silent");
        assert!(a.1);
        assert_eq!(draw(1., "silent"), (a.0, false));
        assert_eq!(draw(1.1, "performance"), a);
        let mid = draw(1.34, "performance");
        let end = draw(2.1, "performance");
        assert!(mid.1 && !end.1 && mid.0 != a.0 && mid.0 != end.0);
        assert!(draw(2.2, "balanced").1);
        assert_eq!(draw(3.2, "balanced"), (rgb(0xb99aff), false));
        assert!(draw(3.3, "custom").1);
        assert_eq!(draw(4.3, "custom"), (rgb(0xffc35c), false));
    }
    #[test]
    fn needle_is_time_based_interruptible_and_stops_at_the_reading() {
        let mut n = None;
        let key = Id::new("cpu");
        let target = Some((key, 0.9));
        assert_eq!(sample(&mut n, at(0., 0), target), (Some(0.), true));
        let mid = sample(&mut n, at(0.32, 1), target).0.unwrap();
        assert!((mid - 0.45).abs() < 0.001);
        let low = Some((key, 0.1));
        assert_eq!(sample(&mut n, at(0.32, 2), low), (Some(mid), true));
        let back = sample(&mut n, at(0.49, 3), low).0.unwrap();
        assert!(back > 0.1 && back < mid);
        assert_eq!(sample(&mut n, at(1., 4), low), (Some(0.1), false));
        assert_eq!(sample(&mut n, at(1.1, 5), None), (None, false));
        assert!(n.is_none());
    }
    #[test]
    fn unknown_scale_and_dropouts_hide_markers_while_zero_keeps_its_marker() {
        let ctx = Context::default();
        let mut app = crate::Desktop::new(&ctx);
        app.live.cpu = Some(0.);
        app.update_history();
        let mut value = app.clock.data.find("cpu").unwrap().clone();
        let draw = |reading: &Reading| {
            let mut marker = None;
            let _ = ctx.run(RawInput::default(), |ctx| {
                marker = needle(ctx, 124, Some(reading));
            });
            marker
        };
        assert_eq!(draw(&value), Some(0.));
        value.value = None;
        assert_eq!(draw(&value), None);
        value.value = Some(40.);
        value.max = None;
        assert_eq!(draw(&value), None);
        value.max = Some(0.);
        assert_eq!(draw(&value), None);
    }

    #[test]
    fn gauges_never_inherit_a_previous_sensor_or_stale_sample() {
        let mut n = None;
        for (i, name) in ["ram", "gpu", "cpu"].iter().enumerate() {
            let item = Some((Id::new(name), 0.88));
            assert_eq!(sample(&mut n, at(i as f64, i as u64 * 2), item).0, Some(0.));
            assert_eq!(
                sample(&mut n, at(i as f64 + 0.7, i as u64 * 2 + 1), item).0,
                Some(0.88)
            );
        }
        assert_eq!(
            sample(&mut n, at(3., 11), Some((Id::new("cpu"), 0.8))).0,
            Some(0.)
        );
    }
}
