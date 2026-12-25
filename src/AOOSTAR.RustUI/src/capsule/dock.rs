use windows_sys::Win32::{
    Foundation::{HWND, POINT, RECT},
    Graphics::Gdi::ClientToScreen,
    UI::WindowsAndMessaging::{
        GetClassNameW, GetClientRect, GetForegroundWindow, GetShellWindow, IsIconic,
        IsWindowVisible,
    },
};

fn covers(client: RECT, screen: RECT) -> bool {
    client.left <= screen.left + 1
        && client.top <= screen.top + 1
        && client.right >= screen.right - 1
        && client.bottom >= screen.bottom - 1
}

// Compare the client area with the entire monitor, not the taskbar-adjusted work area.
pub(super) fn fullscreen(hwnd: HWND, screen: RECT) -> Option<bool> {
    unsafe {
        let window = GetForegroundWindow();
        if window.is_null() {
            return None;
        }
        if window == hwnd
            || window == GetShellWindow()
            || IsIconic(window) != 0
            || IsWindowVisible(window) == 0
        {
            return Some(false);
        }
        let mut rect = RECT::default();
        let mut origin = POINT::default();
        if GetClientRect(window, &mut rect) == 0 || ClientToScreen(window, &mut origin) == 0 {
            return None;
        }
        rect.left = origin.x;
        rect.top = origin.y;
        rect.right += origin.x;
        rect.bottom += origin.y;
        if !covers(rect, screen) {
            return Some(false);
        }
        let mut class = [0u16; 80];
        let len = GetClassNameW(window, class.as_mut_ptr(), class.len() as i32);
        Some(!matches!(
            String::from_utf16_lossy(&class[..len as usize]).as_str(),
            "Progman" | "WorkerW" | "Shell_TrayWnd" | "Shell_SecondaryTrayWnd"
        ))
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Edge {
    Left,
    Right,
    Top,
    Bottom,
}

impl Edge {
    fn nearest(rect: RECT, work: RECT) -> (Self, i32) {
        [
            (Self::Left, rect.left - work.left),
            (Self::Right, work.right - rect.right),
            (Self::Top, rect.top - work.top),
            (Self::Bottom, work.bottom - rect.bottom),
        ]
        .into_iter()
        .min_by_key(|&(_, gap)| gap)
        .unwrap()
    }

    fn snap(self, rect: RECT, work: RECT) -> [i32; 2] {
        let mut at = [rect.left, rect.top];
        match self {
            Self::Left => at[0] = work.left,
            Self::Right => at[0] = work.right - (rect.right - rect.left),
            Self::Top => at[1] = work.top,
            Self::Bottom => at[1] = work.bottom - (rect.bottom - rect.top),
        }
        clamp(at, rect, work)
    }

    // Clip inside this monitor so the invisible part cannot intercept clicks on another one.
    pub(super) fn tab(self, w: i32, h: i32, scale: f32) -> [i32; 4] {
        let depth = ((16. * scale).round() as i32).clamp(1, w.min(h));
        let span = ((44. * scale).round() as i32).clamp(1, w.min(h));
        let x = (w - span) / 2;
        let y = (h - span) / 2;
        match self {
            Self::Left => [0, y, depth, span],
            Self::Right => [w - depth, y, depth, span],
            Self::Top => [x, 0, span, depth],
            Self::Bottom => [x, h - depth, span, depth],
        }
    }
}

fn clamp([x, y]: [i32; 2], rect: RECT, work: RECT) -> [i32; 2] {
    let right = work.right - (rect.right - rect.left);
    let bottom = work.bottom - (rect.bottom - rect.top);
    [
        x.clamp(work.left, right.max(work.left)),
        y.clamp(work.top, bottom.max(work.top)),
    ]
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(super) enum View {
    #[default]
    Open,
    Tab(Edge),
    Hidden,
}

#[derive(Default)]
pub(super) struct Dock {
    pub view: View,
    pub full: bool,
    saved: Option<([i32; 2], View)>,
    waiting: Option<(Edge, f64)>,
}

#[derive(Clone, Copy)]
pub(super) struct Input<'a> {
    pub rect: RECT,
    pub work: RECT,
    pub scale: f32,
    pub time: f64,
    pub hover: bool,
    pub pressed: bool,
    pub policy: &'a str,
}

impl Dock {
    pub fn update(&mut self, input: Input<'_>) -> Option<[i32; 2]> {
        let Input {
            rect,
            work,
            scale,
            time,
            hover,
            pressed,
            policy,
        } = input;
        let (edge, gap) = Edge::nearest(rect, work);
        if self.full {
            let (origin, _) = *self.saved.get_or_insert(([rect.left, rect.top], self.view));
            self.waiting = None;
            match policy {
                "top" => {
                    self.view = View::Open;
                    return Some(clamp(origin, rect, work));
                }
                "edge" => {
                    self.view = View::Tab(edge);
                    return Some(edge.snap(rect, work));
                }
                _ => self.view = View::Hidden,
            }
            return None;
        }
        if let Some((origin, view)) = self.saved.take() {
            self.view = view;
            return Some(clamp(origin, rect, work));
        }
        if hover || pressed || gap as f32 > 12. * scale {
            self.waiting = None;
            self.view = View::Open;
            return None;
        }
        if let View::Tab(_) = self.view {
            self.view = View::Tab(edge);
            return Some(edge.snap(rect, work));
        }
        match self.waiting {
            Some((previous, start)) if previous == edge => {
                if time - start >= 0.8 {
                    self.view = View::Tab(edge);
                    self.waiting = None;
                    return Some(edge.snap(rect, work));
                }
            }
            _ => self.waiting = Some((edge, time)),
        }
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const LEFT: RECT = RECT {
        left: -2560,
        right: 0,
        top: 0,
        bottom: 1440,
    };
    const WORK: RECT = RECT {
        bottom: 1380,
        ..LEFT
    };
    fn input(x: i32, y: i32) -> Input<'static> {
        Input {
            rect: RECT {
                left: x,
                top: y,
                right: x + 714,
                bottom: y + 102,
            },
            work: WORK,
            scale: 1.5,
            time: 0.,
            hover: false,
            pressed: false,
            policy: "hide",
        }
    }

    #[test]
    fn ignores_taskbar_work_area_and_other_displays() {
        assert!(covers(LEFT, LEFT));
        assert!(!covers(WORK, LEFT));
        assert!(!covers(
            RECT {
                left: 0,
                right: 1920,
                ..LEFT
            },
            LEFT
        ));
        assert!(!covers(RECT { top: 33, ..LEFT }, LEFT));
    }

    #[test]
    fn retracts_only_after_idle_and_leaves_tab_inside_each_edge() {
        for (x, y, edge, target) in [
            (-2550, 640, Edge::Left, [-2560, 640]),
            (-720, 640, Edge::Right, [-714, 640]),
            (-1050, 9, Edge::Top, [-1050, 0]),
            (-1050, 1271, Edge::Bottom, [-1050, 1278]),
        ] {
            let mut dock = Dock::default();
            let i = input(x, y);
            assert!(dock.update(i).is_none());
            assert!(
                dock.update(Input {
                    pressed: true,
                    time: 1.,
                    ..i
                })
                .is_none()
            );
            assert!(dock.update(Input { time: 2., ..i }).is_none());
            assert!(dock.update(Input { time: 2.7, ..i }).is_none());
            assert_eq!(dock.update(Input { time: 3., ..i }), Some(target));
            assert_eq!(dock.view, View::Tab(edge));
            let [x, y, w, h] = edge.tab(714, 102, 1.5);
            assert!(x >= 0 && y >= 0 && x + w <= 714 && y + h <= 102);
            assert_eq!(w.min(h), 24);
            assert_eq!(w.max(h), 66);
            dock.update(Input {
                hover: true,
                time: 3.1,
                ..i
            });
            assert_eq!(dock.view, View::Open);
        }
    }

    #[test]
    fn fullscreen_does_not_react_to_pointer_and_restores_desktop() {
        for policy in ["hide", "edge", "top", "invalid"] {
            let i = Input {
                policy,
                hover: true,
                pressed: true,
                ..input(-840, 600)
            };
            let mut dock = Dock {
                full: true,
                ..Default::default()
            };
            dock.update(i);
            assert_eq!(
                dock.view,
                match policy {
                    "top" => View::Open,
                    "edge" => View::Tab(Edge::Right),
                    _ => View::Hidden,
                }
            );
            dock.full = false;
            assert_eq!(dock.update(input(-714, 600)), Some([-840, 600]));
            assert_eq!(dock.view, View::Open);
        }
        let mut dock = Dock {
            full: true,
            view: View::Tab(Edge::Left),
            ..Default::default()
        };
        dock.update(input(-2560, 600));
        dock.full = false;
        dock.update(input(-2560, 600));
        assert_eq!(dock.view, View::Tab(Edge::Left));
    }
}
