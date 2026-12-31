use super::*;
use crate::sequence::BINS;
use gpui::{
    FontWeight, KeyDownEvent, MouseButton, MouseDownEvent, MouseMoveEvent, PathPromptOptions,
    Point, ScrollEvent, canvas, div, fill, point, rgb,
};

const BASE: u32 = 0x141719;
const PANEL: u32 = 0x1d2023;
const LINE: u32 = 0x303538;
const FAINT: u32 = 0x9fa9b0;
const LIGHT: u32 = 0xe4e8eb;
const ACCENT: u32 = 0x83ddca;
const HEAD: u32 = 0xffbc79;

fn xy(p: Point<Pixels>) -> [f32; 2] {
    [p.x.into(), p.y.into()]
}
fn wh(b: Bounds<Pixels>) -> [f32; 2] {
    [b.size.width.into(), b.size.height.into()]
}
fn bounds(x: f32, y: f32, w: f32, h: f32) -> Bounds<Pixels> {
    Bounds::new(point(px(x), px(y)), size(px(w), px(h)))
}
fn rect(window: &mut Window, x: f32, y: f32, w: f32, h: f32, color: u32) {
    if w > 0. && h > 0. {
        window.paint_quad(fill(bounds(x, y, w, h), rgb(color)));
    }
}
fn fraction(p: Point<Pixels>, b: Bounds<Pixels>) -> f32 {
    ((p.x - b.origin.x) / b.size.width.max(px(1.))).clamp(0., 1.)
}

impl Viewport {
    fn factor(&self, area: [f32; 2], source: [f32; 2], dpi: f32) -> f32 {
        self.zoom
            .map(|z| z / dpi)
            .unwrap_or_else(|| (area[0] / source[0]).min(area[1] / source[1]))
            .max(0.0001)
    }

    fn clamp(&mut self, area: [f32; 2], source: [f32; 2], dpi: f32) {
        let k = self.factor(area, source, dpi);
        for i in 0..2 {
            let room = ((source[i] * k - area[i]) * 0.5).max(0.);
            self.offset[i] = self.offset[i].clamp(-room, room);
        }
    }

    fn zoom_at(
        &mut self,
        area: [f32; 2],
        source: [f32; 2],
        dpi: f32,
        cursor: [f32; 2],
        factor: f32,
    ) {
        let old = self.factor(area, source, dpi);
        let fit = Self::default().factor(area, source, dpi);
        let next = (old * factor).min(8. / dpi);
        if next <= fit + 0.00001 {
            *self = Self::default();
            return;
        }
        self.zoom = Some(next * dpi);
        for (shift, focal) in self.offset.iter_mut().zip(cursor) {
            *shift = focal - (focal - *shift) * next / old;
        }
        self.clamp(area, source, dpi);
    }

    pub(super) fn placed(
        mut self,
        available: Bounds<Pixels>,
        source: [f32; 2],
        dpi: f32,
    ) -> Bounds<Pixels> {
        let area = wh(available);
        self.clamp(area, source, dpi);
        let k = self.factor(area, source, dpi);
        let c = xy(available.center());
        let origin = |i: usize| ((c[i] + self.offset[i] - source[i] * k * 0.5) * dpi).round() / dpi;
        bounds(origin(0), origin(1), source[0] * k, source[1] * k)
    }
}

#[derive(Clone, Copy)]
enum Action {
    Open,
    Fit,
    Native,
    Previous,
    Play,
    Next,
    Zero,
    Compare,
    Lower,
    Raise,
}

impl Viewer {
    fn dimensions(&self) -> [f32; 2] {
        self.pb
            .frame()
            .map(|f| [f.pixels.width() as f32, f.pixels.height() as f32])
            .unwrap_or([1., 1.])
    }

    fn choose(&mut self, window: &Window, cx: &mut Context<Self>) {
        let picker = cx.prompt_for_paths(PathPromptOptions {
            files: false,
            directories: true,
            multiple: false,
            prompt: Some("打开 JPEG 代理序列".into()),
        });
        cx.spawn_in(window, async move |this, cx| {
            if let Ok(Ok(Some(mut paths))) = picker.await
                && let Some(path) = paths.pop()
            {
                let _ = this.update_in(cx, |v, w, cx| v.open(path, w, cx));
            }
        })
        .detach();
    }

    fn action(&mut self, action: Action, window: &mut Window, cx: &mut Context<Self>) {
        match action {
            Action::Open => self.choose(window, cx),
            Action::Fit => self.view = Default::default(),
            Action::Native => {
                self.view = Viewport {
                    zoom: Some(1.),
                    offset: [0., 0.],
                }
            }
            Action::Previous => self.seek(self.pb.index.saturating_sub(1), window, cx),
            Action::Play => self.toggle(window, cx),
            Action::Next => self.seek(self.pb.index + 1, window, cx),
            Action::Zero => self.expose(0, false, window, cx),
            Action::Compare => self.expose(self.pb.ev, !self.pb.original, window, cx),
            Action::Lower => self.expose(self.pb.ev - 1, false, window, cx),
            Action::Raise => self.expose(self.pb.ev + 1, false, window, cx),
        }
        cx.notify();
    }

    fn shortcut(&mut self, e: &KeyDownEvent, window: &mut Window, cx: &mut Context<Self>) {
        let action = match e.keystroke.key.as_str() {
            "space" if !e.is_held => Action::Play,
            "left" => Action::Previous,
            "right" => Action::Next,
            "home" => return self.seek(0, window, cx),
            "end" => return self.seek(usize::MAX, window, cx),
            "1" => Action::Native,
            "escape" if self.sequence.is_some() && self.banner.is_some() => {
                self.request += 1;
                self.banner = None;
                cx.notify();
                return;
            }
            "f" => Action::Fit,
            "0" => Action::Zero,
            "=" | "+" => Action::Raise,
            "-" => Action::Lower,
            "\\" if !e.is_held => Action::Compare,
            "o" if e.keystroke.modifiers.control => Action::Open,
            _ => return,
        };
        self.action(action, window, cx);
    }

    fn pointer(&mut self, pos: Point<Pixels>, window: &mut Window, cx: &mut Context<Self>) {
        match self.drag {
            Some(Drag::Pan(last)) => {
                let here = xy(pos);
                self.view.offset[0] += here[0] - last[0];
                self.view.offset[1] += here[1] - last[1];
                self.drag = Some(Drag::Pan(here));
                self.view.clamp(
                    wh(self.areas.picture.get()),
                    self.dimensions(),
                    window.scale_factor(),
                );
                cx.notify();
            }
            Some(Drag::Ev) => {
                let value = (fraction(pos, self.areas.slider.get()) * 60.).round() as i16 - 30;
                if value != self.pb.ev || self.pb.original {
                    self.expose(value, false, window, cx);
                }
            }
            Some(Drag::Seek) => {
                if let Some(seq) = &self.sequence {
                    let i = (fraction(pos, self.areas.strip.get()) * (seq.shots.len() - 1) as f32)
                        .round() as usize;
                    if i != self.pb.index || self.pb.playing() {
                        self.seek(i, window, cx);
                    }
                }
            }
            None => {}
        }
    }

    fn wheel(&mut self, e: &ScrollEvent, window: &mut Window, cx: &mut Context<Self>) {
        let delta = f32::from(e.delta.pixel_delta(px(32.)).y);
        let at = xy(e.position - self.areas.picture.get().center());
        self.view.zoom_at(
            wh(self.areas.picture.get()),
            self.dimensions(),
            window.scale_factor(),
            at,
            (delta * 0.004).clamp(-0.6, 0.6).exp(),
        );
        cx.notify();
    }

    fn button(
        &self,
        label: &'static str,
        action: Action,
        active: bool,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        div()
            .id(label)
            .flex()
            .justify_center()
            .items_center()
            .cursor_pointer()
            .rounded(px(4.))
            .px(px(12.))
            .h(px(28.))
            .text_size(px(13.))
            .font_weight(FontWeight::MEDIUM)
            .bg(rgb(if active { 0x2a4542 } else { 0x292e31 }))
            .text_color(rgb(if active { ACCENT } else { LIGHT }))
            .hover(|d| d.bg(rgb(0x384246)).text_color(rgb(0xffffff)))
            .on_click(cx.listener(move |v, _, w, c| v.action(action, w, c)))
            .child(label)
    }

    fn picture(&self, cx: &Context<Self>) -> impl IntoElement {
        let hit = self.areas.picture.clone();
        let paint_failed = self.areas.paint_failed.clone();
        let view = self.view;
        let source = self.dimensions();
        let texture = self.pb.frame().map(|frame| frame.texture.clone());
        let notice = self
            .banner
            .clone()
            .or_else(|| self.pb.error.clone())
            .or_else(|| {
                paint_failed
                    .get()
                    .then(|| "画布绘制失败，请重新载入序列".into())
            })
            .or_else(|| {
                if self.sequence.is_none() {
                    Some("打开 JPEG 代理序列，或将文件夹拖到程序图标上".into())
                } else if texture.is_none() {
                    Some("正在准备首帧…".into())
                } else {
                    None
                }
            });
        div()
            .relative()
            .flex_1()
            .h_full()
            .min_w_0()
            .overflow_hidden()
            .bg(rgb(0x0c0e10))
            .flex()
            .items_center()
            .justify_center()
            .on_mouse_down(
                MouseButton::Left,
                cx.listener(|v, e: &MouseDownEvent, w, c| {
                    if e.click_count == 2 {
                        v.drag = None;
                        v.action(
                            if v.view.zoom.is_none() {
                                Action::Native
                            } else {
                                Action::Fit
                            },
                            w,
                            c,
                        );
                    } else {
                        v.drag = Some(Drag::Pan(xy(e.position)));
                    }
                }),
            )
            .on_scroll(cx.listener(Self::wheel))
            .child(
                canvas(
                    move |b, _, _| hit.set(b),
                    move |b, _, w, app| {
                        let failed = texture.is_some_and(|image| {
                            let dest = view.placed(b, source, w.scale_factor());
                            w.paint_image(b, dest, Default::default(), image, 0, false)
                                .is_err()
                        });
                        if paint_failed.replace(failed) != failed {
                            w.defer(app, |window, _| window.refresh());
                        }
                    },
                )
                .size_full(),
            )
            .when_some(notice, |d, text| {
                d.child(
                    div()
                        .absolute()
                        .rounded_md()
                        .bg(rgb(PANEL))
                        .p_4()
                        .child(text),
                )
            })
    }

    fn histogram(&self) -> impl IntoElement {
        let values = self.pb.frame().map(|f| f.histogram).unwrap_or([0; BINS]);
        canvas(
            |_, _, _| (),
            move |b, _, w, _| {
                let [x, y] = xy(b.origin);
                let [width, height] = wh(b);
                rect(w, x, y, width, height, 0x141719);
                for i in 1..4 {
                    rect(w, x + width * i as f32 / 4., y, 1., height, 0x252c30);
                    rect(w, x, y + height * i as f32 / 4., width, 1., 0x252c30);
                }
                let peak = (*values.iter().max().unwrap_or(&1)).max(1) as f32;
                for (i, count) in values.into_iter().enumerate() {
                    let h = (count as f32 / peak).sqrt() * (height - 7.);
                    let step = width / BINS as f32;
                    rect(
                        w,
                        x + i as f32 * step,
                        y + height - h,
                        step + 0.15,
                        h,
                        0x90bdb5,
                    );
                }
            },
        )
        .w_full()
        .h(px(82.))
    }

    fn slider(&self, cx: &Context<Self>) -> impl IntoElement {
        let hit = self.areas.slider.clone();
        let ev = self.pb.ev;
        div()
            .w_full()
            .h(px(32.))
            .cursor_pointer()
            .on_mouse_down(
                MouseButton::Left,
                cx.listener(|v, e: &MouseDownEvent, w, c| {
                    v.drag = Some(Drag::Ev);
                    v.pointer(e.position, w, c);
                }),
            )
            .child(
                canvas(
                    move |b, _, _| hit.set(b),
                    move |b, _, w, _| {
                        let [x, y] = xy(b.origin);
                        let [width, h] = wh(b);
                        let y = y + h * 0.5;
                        let cur = x + width * (ev + 30) as f32 / 60.;
                        let mid = x + width * 0.5;
                        rect(w, x, y - 1., width, 2., 0x596368);
                        rect(w, mid - 0.5, y - 5., 1., 10., FAINT);
                        rect(w, cur.min(mid), y - 1., (cur - mid).abs(), 2., ACCENT);
                        rect(w, cur - 3., y - 7., 6., 14., ACCENT);
                    },
                )
                .size_full(),
            )
    }

    fn sidebar(&self, cx: &Context<Self>) -> impl IntoElement {
        let frame = self
            .pb
            .shown_index()
            .and_then(|i| self.sequence.as_ref()?.shots.get(i));
        let name = frame.map(|s| s.name.clone()).unwrap_or_else(|| "—".into());
        let dim = self
            .pb
            .frame()
            .map(|f| format!("{} × {}", f.pixels.width(), f.pixels.height()))
            .unwrap_or_else(|| "—".into());
        let info = |label: &'static str, text: String| {
            div()
                .flex()
                .items_center()
                .justify_between()
                .gap_2()
                .w_full()
                .child(div().text_color(rgb(FAINT)).child(label))
                .child(div().truncate().child(text))
        };
        div()
            .flex_none()
            .w(px(270.))
            .h_full()
            .bg(rgb(PANEL))
            .border_l_1()
            .border_color(rgb(LINE))
            .flex()
            .flex_col()
            .p(px(19.))
            .gap(px(13.))
            .child(
                div()
                    .flex()
                    .justify_between()
                    .child(div().font_weight(FontWeight::SEMIBOLD).child("亮度直方图"))
                    .child(div().text_color(rgb(FAINT)).child("sRGB")),
            )
            .child(self.histogram())
            .child(div().h(px(1.)).bg(rgb(LINE)))
            .child(
                div().flex().justify_between().child("曝光").child(
                    div()
                        .font_family("Consolas")
                        .text_color(rgb(ACCENT))
                        .child(format!("{:+.1} EV", self.pb.ev as f32 / 10.)),
                ),
            )
            .child(
                div().flex().flex_col().child(self.slider(cx)).child(
                    div()
                        .flex()
                        .justify_between()
                        .font_family("Consolas")
                        .text_color(rgb(FAINT))
                        .child("−3")
                        .child("0")
                        .child("+3"),
                ),
            )
            .child(
                div()
                    .flex()
                    .gap_2()
                    .child(self.button(
                        if self.pb.original {
                            "返回调整"
                        } else {
                            "原始代理"
                        },
                        Action::Compare,
                        self.pb.original,
                        cx,
                    ))
                    .child(self.button("重置", Action::Zero, false, cx)),
            )
            .child(div().h(px(1.)).my(px(3.)).bg(rgb(LINE)))
            .child(div().font_weight(FontWeight::SEMIBOLD).child("当前画面"))
            .child(info("对应文件", name))
            .child(info("代理尺寸", dim))
            .child(info("预览格式", "JPEG  /  8 bit".into()))
            .child(div().flex_1())
            .child(
                div()
                    .text_color(rgb(FAINT))
                    .text_size(px(12.))
                    .child("调整仅作用于预览，不写入工程"),
            )
    }

    fn strip(&self, cx: &Context<Self>) -> impl IntoElement {
        let hit = self.areas.strip.clone();
        let thumbs = self.pb.thumbs.clone();
        let n = self.sequence.as_ref().map_or(0, |s| s.shots.len());
        let t = self.pb.index as f32 / n.saturating_sub(1).max(1) as f32;
        div()
            .w_full()
            .h(px(78.))
            .cursor_pointer()
            .on_mouse_down(
                MouseButton::Left,
                cx.listener(|v, e: &MouseDownEvent, w, c| {
                    v.drag = Some(Drag::Seek);
                    v.pointer(e.position, w, c);
                }),
            )
            .child(
                canvas(
                    move |b, _, _| hit.set(b),
                    move |b, _, w, _| {
                        let [x, y] = xy(b.origin);
                        let [width, height] = wh(b);
                        let step = width / playback::THUMBS as f32;
                        for i in 0..playback::THUMBS {
                            let x = x + i as f32 * step;
                            for j in 0..5 {
                                rect(
                                    w,
                                    x + j as f32 * step / 5.,
                                    y + if j == 0 { 1. } else { 5. },
                                    1.,
                                    if j == 0 { 8. } else { 4. },
                                    0x526066,
                                );
                            }
                            let clip = bounds(x + 1., y + 14., step - 2., height - 16.);
                            if let Some(Some(image)) = thumbs.get(i) {
                                let k = ((step - 2.) / 192.).max((height - 16.) / 128.);
                                let [cx, cy] = xy(clip.center());
                                let dest = bounds(cx - 96. * k, cy - 64. * k, 192. * k, 128. * k);
                                let _ = w.paint_image(
                                    clip,
                                    dest,
                                    Default::default(),
                                    image.clone(),
                                    0,
                                    false,
                                );
                            } else {
                                w.paint_quad(fill(clip, rgb(0x24292c)));
                            }
                        }
                        let cur = x + 1. + (width - 2.) * t;
                        rect(w, x, y + 11., width, 1., LINE);
                        rect(w, x, y + 11., cur - x, 1., HEAD);
                        rect(w, cur - 1., y, 2., height, HEAD);
                        rect(w, cur - 4., y, 8., 6., HEAD);
                    },
                )
                .size_full(),
            )
    }

    fn controls(&self, cx: &Context<Self>) -> impl IntoElement {
        let (seq_rate, tc, full) = self
            .sequence
            .as_ref()
            .map(|s| (s.fps, s.timecode(self.pb.index), s.timecode(s.shots.len())))
            .unwrap_or((30, "00:00:00:00".into(), "00:00:00:00".into()));
        let rate = if self.pb.playing() {
            self.pb
                .rate()
                .map(|hz| format!("{hz:.1} / {seq_rate} fps"))
                .unwrap_or_else(|| "缓冲中".into())
        } else {
            format!("{seq_rate} fps")
        };
        let zoom = self.view.zoom;
        div()
            .flex()
            .items_center()
            .justify_between()
            .h(px(49.))
            .w_full()
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(10.))
                    .w(px(264.))
                    .font_family("Consolas")
                    .child(div().text_size(px(17.)).text_color(rgb(HEAD)).child(tc))
                    .child(div().text_color(rgb(FAINT)).child(format!("/  {full}"))),
            )
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(6.))
                    .child(self.button("上一帧", Action::Previous, false, cx))
                    .child(self.button(
                        if self.pb.playing() {
                            "暂停"
                        } else {
                            "播放"
                        },
                        Action::Play,
                        true,
                        cx,
                    ))
                    .child(self.button("下一帧", Action::Next, false, cx)),
            )
            .child(
                div()
                    .w(px(264.))
                    .flex()
                    .justify_end()
                    .items_center()
                    .gap(px(6.))
                    .child(
                        div()
                            .mr_2()
                            .font_family("Consolas")
                            .text_color(rgb(FAINT))
                            .child(rate),
                    )
                    .child(self.button("适合", Action::Fit, zoom.is_none(), cx))
                    .child(self.button("100%", Action::Native, zoom == Some(1.), cx)),
            )
    }
}

impl Render for Viewer {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        if !self.verifying {
            self.tick(window, cx);
        }
        let title = self
            .sequence
            .as_ref()
            .map(|seq| seq.name.clone())
            .unwrap_or_else(|| "代理预览".into());
        let status = if let Some(seq) = &self.sequence {
            let state = if self.pb.error.is_some() {
                "读取失败"
            } else if !self.pb.complete() {
                "准备中"
            } else if self.pb.original {
                "原始代理"
            } else {
                "调色预览"
            };
            format!(
                "{state}     {:04} / {:04}",
                self.pb.index + 1,
                seq.shots.len()
            )
        } else {
            "未载入序列".into()
        };
        let z = self
            .view
            .zoom
            .map(|z| format!("{}%", (z * 100.).round()))
            .unwrap_or_else(|| "适合窗口".into());
        div().size_full().flex().flex_col().bg(rgb(BASE)).text_color(rgb(LIGHT))
            .text_size(px(13.)).font_family("Microsoft YaHei UI")
            .track_focus(&self.focus).on_key_down(cx.listener(Self::shortcut))
            .on_mouse_up(MouseButton::Left,cx.listener(|v,_,_,_|v.drag=None))
            .on_mouse_move(cx.listener(|v,e:&MouseMoveEvent,w,c|{
                if e.pressed_button==Some(MouseButton::Left){v.pointer(e.position,w,c)}else{v.drag=None}
            }))
            .child(div().flex_none().flex().items_center().gap(px(16.)).px(px(20.)).h(px(54.)).bg(rgb(PANEL)).border_b_1().border_color(rgb(LINE))
                .child(div().flex().items_center().gap(px(3.))
                    .children([9.,20.,14.].map(|h|div().rounded_sm().w(px(4.)).h(px(h)).bg(rgb(ACCENT)))))
                .child(div().font_family("Segoe UI").font_weight(FontWeight::SEMIBOLD).text_size(px(20.)).child("TimeCraft"))
                .child(div().w(px(1.)).h(px(18.)).bg(rgb(0x41484d)))
                .child(div().text_color(rgb(ACCENT)).child("延时预览"))
                .child(div().flex_1().truncate().child(title))
                .child(div().text_color(rgb(FAINT)).child(status))
                .child(self.button("打开序列",Action::Open,false,cx)))
            .child(div().flex_1().min_h_0().flex().items_stretch().child(self.picture(cx)).child(self.sidebar(cx)))
            .child(div().flex_none().flex().flex_col().border_t_1().border_color(rgb(LINE)).px(px(20.))
                .child(self.controls(cx)).child(self.strip(cx))
                .child(div().flex().h(px(35.)).items_center().justify_between().text_size(px(12.)).text_color(rgb(FAINT))
                    .child("空格  播放 / 暂停　　 ← →  逐帧　　 滚轮  缩放　　 拖动画面  平移　　 双击  适合 / 100%")
                    .child(format!("{z}     ·     GPUI   /   D3D11"))))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn physical_pixel_and_pan_limits() {
        for scale in [1., 1.25, 1.5, 2.] {
            let mut v = Viewport {
                zoom: Some(1.),
                offset: [99999., -99999.],
            };
            let b = bounds(0., 0., 800., 480.);
            let source = [2070., 1378.];
            v.clamp(wh(b), source, scale);
            let placed = v.placed(b, source, scale);
            assert!((wh(placed)[0] * scale - source[0]).abs() < 0.001);
            assert!((xy(placed.origin)[0]).abs() < 0.001);
            assert!((xy(placed.origin)[1] + wh(placed)[1] - 480.).abs() < 1. / scale);
        }
    }
    #[test]
    fn cursor_locked_zoom() {
        let mut view = Viewport::default();
        let area = [800., 400.];
        let image = [2400., 1200.];
        let at = [200., -100.];
        let before = view.factor(area, image, 1.25);
        view.zoom_at(area, image, 1.25, at, 2.);
        let after = view.factor(area, image, 1.25);
        for i in 0..2 {
            assert!(((at[i] - view.offset[i]) / after - at[i] / before).abs() < 0.001);
        }
        view.zoom_at(area, image, 1.25, at, 0.1);
        assert!(view.zoom.is_none());
        assert_eq!(view.offset, [0., 0.]);
    }
}
