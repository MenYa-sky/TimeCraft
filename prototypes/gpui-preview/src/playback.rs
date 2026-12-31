use super::*;
use crate::sequence::{Prepared, decode, prepare};
use std::collections::{HashMap, HashSet, VecDeque};

const CONCURRENT: usize = 3;
const LOOKAHEAD: usize = 5;
pub const THUMBS: usize = 12;

#[derive(Clone, Copy, PartialEq, Eq, Hash)]
struct Key {
    sequence: u64,
    index: usize,
    ev: i16,
}

// Obsolete work may finish but cannot overwrite the requested key. Limit prefetch
// to two slots so a new seek or exposure change can start ahead of read-ahead.
#[derive(Default)]
pub struct Playback {
    epoch: u64,
    pending: HashSet<Key>,
    ready: HashMap<Key, Result<Prepared>>,
    shown: Option<(Key, Prepared)>,
    recent: VecDeque<Instant>,
    due: Option<Instant>,
    pub index: usize,
    pub ev: i16,
    pub original: bool,
    pub error: Option<String>,
    pub thumbs: Vec<Option<Arc<RenderImage>>>,
}

impl Playback {
    fn wanted(&self) -> Key {
        Key {
            sequence: self.epoch,
            index: self.index,
            ev: if self.original { 0 } else { self.ev },
        }
    }

    fn depth(&self) -> usize {
        if self.playing() { LOOKAHEAD } else { 0 }
    }

    pub fn frame(&self) -> Option<&Prepared> {
        self.shown.as_ref().map(|(_, frame)| frame)
    }

    pub fn shown_index(&self) -> Option<usize> {
        self.shown.as_ref().map(|(key, _)| key.index)
    }

    pub fn complete(&self) -> bool {
        self.shown
            .as_ref()
            .is_some_and(|(key, _)| *key == self.wanted())
    }

    pub fn playing(&self) -> bool {
        self.due.is_some()
    }

    pub fn rate(&self) -> Option<f64> {
        let s = self
            .recent
            .back()?
            .duration_since(*self.recent.front()?)
            .as_secs_f64();
        (s > 0.).then(|| (self.recent.len() - 1) as f64 / s)
    }

    pub fn stop(&mut self) {
        self.due = None;
    }

    fn discard(&mut self, window: &mut Window) {
        if let Some((_, old)) = self.shown.take() {
            let _ = window.drop_image(old.texture);
        }
    }

    fn replace(&mut self, window: &mut Window) {
        self.discard(window);
        for image in self.thumbs.drain(..).flatten() {
            let _ = window.drop_image(image);
        }
        *self = Self {
            epoch: self.epoch + 1,
            pending: std::mem::take(&mut self.pending),
            ..Self::default()
        };
    }
}

impl Viewer {
    pub fn open(&mut self, path: PathBuf, window: &mut Window, cx: &mut Context<Self>) {
        self.request += 1;
        let request = self.request;
        self.pb.stop();
        self.banner = Some("正在读取代理清单…".into());
        cx.notify();
        let task = cx
            .background_executor()
            .spawn(async move { Sequence::open(&path) });
        cx.spawn_in(window, async move |this, cx| {
            let result = task.await;
            let _ = this.update_in(cx, |view, window, cx| {
                if view.request != request {
                    return;
                }
                match result {
                    Ok(sequence) => {
                        view.pb.replace(window);
                        view.banner = None;
                        view.view = Default::default();
                        view.drag = None;
                        view.sequence = Some(sequence);
                        view.pump(window, cx);
                        view.load_thumbs(window, cx);
                    }
                    Err(error) => {
                        let hint = if view.sequence.is_some() {
                            "  ·  Esc 返回原序列"
                        } else {
                            ""
                        };
                        view.banner = Some(format!("打开失败  ·  {error}{hint}"));
                    }
                }
                cx.notify();
            });
        })
        .detach();
    }

    fn load_thumbs(&self, window: &Window, cx: &mut Context<Self>) {
        let Some(seq) = &self.sequence else { return };
        let epoch = self.pb.epoch;
        let n = seq.shots.len();
        let paths: Vec<_> = (0..THUMBS)
            .map(|i| seq.shots[i * (n - 1) / (THUMBS - 1)].path.clone())
            .collect();
        cx.spawn_in(window, async move |this, cx| {
            let mut thumbs = Vec::with_capacity(THUMBS);
            for path in paths {
                let image = cx
                    .background_executor()
                    .spawn(async move {
                        let pixels = decode(&path).ok()?;
                        Some(
                            prepare(Arc::new(image::imageops::thumbnail(&pixels, 192, 128)), 0)
                                .texture,
                        )
                    })
                    .await;
                thumbs.push(image);
                if !this
                    .update_in(cx, |view, _, _| view.pb.epoch == epoch)
                    .unwrap_or(false)
                {
                    return;
                }
            }
            let _ = this.update_in(cx, |view, _, cx| {
                if epoch == view.pb.epoch {
                    view.pb.thumbs = thumbs;
                    cx.notify();
                }
            });
        })
        .detach();
    }

    pub fn seek(&mut self, index: usize, window: &mut Window, cx: &mut Context<Self>) {
        let Some(seq) = &self.sequence else { return };
        self.pb.stop();
        self.pb.recent.clear();
        self.pb.index = index.min(seq.shots.len() - 1);
        self.pb.error = None;
        self.pump(window, cx);
        cx.notify();
    }

    pub fn expose(&mut self, ev: i16, original: bool, window: &mut Window, cx: &mut Context<Self>) {
        self.pb.ev = ev.clamp(-30, 30);
        self.pb.original = original;
        self.pb.error = None;
        self.pump(window, cx);
        cx.notify();
    }

    pub fn toggle(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let Some(seq) = &self.sequence else { return };
        if self.pb.playing() {
            self.pb.stop();
        } else if seq.shots.len() > 1 {
            if self.pb.index + 1 == seq.shots.len() {
                self.pb.index = 0;
            }
            self.pb.error = None;
            self.pb.recent.clear();
            let now = Instant::now();
            self.pb.recent.push_back(now);
            self.pb.due = Some(now + Duration::from_secs_f64(1. / seq.fps as f64));
        }
        self.pump(window, cx);
        cx.notify();
    }

    pub fn tick(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let (Some(seq), Some(due)) = (&self.sequence, self.pb.due) else {
            return;
        };
        let now = Instant::now();
        if now >= due && self.pb.complete() {
            if self.pb.index + 1 >= seq.shots.len() {
                self.pb.stop();
            } else {
                let key = Key {
                    index: self.pb.index + 1,
                    ..self.pb.wanted()
                };
                if self.pb.ready.contains_key(&key) {
                    self.pb.index += 1;
                    let step = Duration::from_secs_f64(1. / seq.fps as f64);
                    // Preserve order. After a long stall rebase the clock, never skip frames.
                    self.pb.due = Some(if now > due + step {
                        now + step
                    } else {
                        due + step
                    });
                    self.pump(window, cx);
                }
            }
        }
        if self.pb.playing() && !self.verifying {
            window.request_animation_frame();
        }
    }

    fn pump(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let Some(seq) = &self.sequence else { return };
        let p = &mut self.pb;
        let key = p.wanted();
        let end = (p.index + p.depth()).min(seq.shots.len() - 1);
        p.ready.retain(|k, _| {
            k.sequence == key.sequence && k.ev == key.ev && (key.index..=end).contains(&k.index)
        });
        if let Some(frame) = p.ready.remove(&key) {
            let advanced = p.shown_index() != Some(key.index);
            p.discard(window);
            match frame {
                Ok(frame) => {
                    p.shown = Some((key, frame));
                    if p.playing() && advanced {
                        p.recent.push_back(Instant::now());
                        while p.recent.len() > seq.fps as usize + 1 {
                            p.recent.pop_front();
                        }
                    }
                }
                Err(err) => {
                    p.error = Some(format!("第 {} 帧读取失败  ·  {err}", key.index + 1));
                    p.stop();
                }
            }
            cx.notify();
        }
        if p.error.is_some() {
            return;
        }
        for index in key.index..=end {
            if p.pending.len() >= CONCURRENT - usize::from(index != key.index) {
                break;
            }
            let job = Key { index, ..key };
            if (index == key.index && p.complete())
                || p.ready.contains_key(&job)
                || !p.pending.insert(job)
            {
                continue;
            }
            let source = p
                .shown
                .as_ref()
                .filter(|(k, _)| k.index == index)
                .map(|(_, f)| f.pixels.clone());
            let path = seq.shots[index].path.clone();
            let task = cx.background_executor().spawn(async move {
                let rgb = match source {
                    Some(p) => p,
                    None => Arc::new(decode(&path)?),
                };
                Ok(prepare(rgb, job.ev))
            });
            cx.spawn_in(window, async move |this, cx| {
                let result = task.await;
                let _ = this.update_in(cx, |view, window, cx| {
                    view.pb.pending.remove(&job);
                    view.pb.ready.insert(job, result);
                    view.pump(window, cx);
                });
            })
            .detach();
        }
    }
}
