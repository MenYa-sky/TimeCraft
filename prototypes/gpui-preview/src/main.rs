#![windows_subsystem = "windows"]

mod playback;
mod sequence;
mod ui;
mod verify;

use anyhow::{Result, ensure};
use gpui::{
    App, Bounds, Context, FocusHandle, Pixels, RenderImage, TitlebarOptions, Window, WindowBounds,
    WindowOptions, prelude::*, px, size,
};
use playback::Playback;
use sequence::Sequence;
use std::{
    cell::Cell,
    path::PathBuf,
    rc::Rc,
    sync::Arc,
    time::{Duration, Instant},
};

#[derive(Default, Clone)]
struct HitAreas {
    picture: Rc<Cell<Bounds<Pixels>>>,
    slider: Rc<Cell<Bounds<Pixels>>>,
    strip: Rc<Cell<Bounds<Pixels>>>,
    paint_failed: Rc<Cell<bool>>,
}

#[derive(Default, Copy, Clone)]
struct Viewport {
    // Physical display pixels per proxy pixel. None fits the entire image.
    zoom: Option<f32>,
    offset: [f32; 2],
}

#[derive(Clone, Copy)]
enum Drag {
    Pan([f32; 2]),
    Ev,
    Seek,
}

struct Viewer {
    sequence: Option<Sequence>,
    pb: Playback,
    focus: FocusHandle,
    banner: Option<String>,
    areas: HitAreas,
    view: Viewport,
    drag: Option<Drag>,
    request: u64,
    verifying: bool,
}

fn main() -> Result<()> {
    let mut input = None;
    let mut output = None;
    let mut limit = 120;
    let mut args = std::env::args_os().skip(1);
    while let Some(arg) = args.next() {
        if arg == "--verify" {
            output = Some(PathBuf::from(
                args.next()
                    .ok_or_else(|| anyhow::anyhow!("缺少验证输出目录"))?,
            ));
        } else if arg == "--frames" {
            limit = args
                .next()
                .unwrap_or_default()
                .to_string_lossy()
                .parse::<usize>()?;
            ensure!(limit >= 2, "至少验证 2 帧");
        } else {
            ensure!(input.is_none(), "只支持一个代理目录");
            input = Some(PathBuf::from(arg));
        }
    }
    let input = input.or_else(sequence::adjacent_sequence);
    let verifying = output.is_some();
    if let Some(dir) = output.clone() {
        // A run never overwrites an earlier verification or the input directory.
        std::fs::create_dir(&dir)?;
        std::panic::set_hook(Box::new(move |info| {
            let _ = std::fs::write(dir.join("panic.txt"), info.to_string());
        }));
    }
    let failed = Rc::new(Cell::new(false));
    let flag = failed.clone();
    gpui_platform::application().run(move |cx: &mut App| {
        cx.on_window_closed(|cx, _| {
            if cx.windows().is_empty() {
                cx.quit()
            }
        })
        .detach();
        let bounds = Bounds::centered(None, size(px(1344.), px(846.)), cx);
        let window = cx.open_window(
            WindowOptions {
                window_bounds: Some(WindowBounds::Windowed(bounds)),
                window_min_size: Some(size(px(940.), px(640.))),
                titlebar: Some(TitlebarOptions {
                    title: Some("TimeCraft   ·   GPUI 代理预览".into()),
                    ..Default::default()
                }),
                show: !verifying,
                focus: !verifying,
                ..Default::default()
            },
            move |window, cx| {
                cx.new(move |cx| {
                    let focus = cx.focus_handle();
                    focus.focus(window, cx);
                    let mut viewer = Viewer {
                        sequence: None,
                        pb: Playback::default(),
                        focus,
                        banner: None,
                        areas: HitAreas::default(),
                        view: Viewport::default(),
                        drag: None,
                        request: 0,
                        verifying,
                    };
                    if let Some(folder) = input {
                        viewer.open(folder, window, cx);
                    }
                    viewer
                })
            },
        );
        cx.spawn(async move |cx| {
            let result = match window.await {
                Ok(handle) => match &output {
                    Some(dir) => verify::run(handle, dir, limit, cx).await,
                    None => return,
                },
                Err(error) => Err(error),
            };
            if let Err(error) = result {
                flag.set(true);
                if let Some(dir) = output {
                    let _ = std::fs::write(dir.join("error.txt"), format!("{error:#}"));
                }
                eprintln!("{error:#}");
            }
            cx.update(|app| app.quit());
        })
        .detach();
    });
    ensure!(!failed.get(), "GPUI 运行失败");
    Ok(())
}
