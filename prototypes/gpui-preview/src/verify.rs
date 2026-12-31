//! Exercise the real D3D11 window without showing or activating it.
//! Input is delivered only to this GPUI window. No OS-level input or desktop capture.
use super::*;
use anyhow::{Context as _, bail};
use gpui::{
    AnyWindowHandle, AsyncApp, KeyDownEvent, Keystroke, MouseButton, MouseDownEvent,
    MouseMoveEvent, MouseUpEvent, PlatformInput, Point, WindowHandle, point,
};
use image::RgbaImage;
use serde_json::json;
use std::{fmt::Write as _, fs, path::Path};

type Handle = WindowHandle<Viewer>;

async fn ready(handle: Handle, cx: &mut AsyncApp) -> Result<()> {
    let start = Instant::now();
    loop {
        if handle.update(cx, |v, _, _| -> Result<bool> {
            if let Some(err) = &v.pb.error {
                bail!("{err}");
            }
            if v.sequence.is_none()
                && (v.request == 0 || v.banner.as_deref() != Some("正在读取代理清单…"))
            {
                bail!("{}", v.banner.as_deref().unwrap_or("请指定序列目录"));
            }
            Ok(v.pb.complete() && v.pb.thumbs.len() == playback::THUMBS)
        })?? {
            return Ok(());
        }
        ensure!(start.elapsed() < Duration::from_secs(40), "代理准备超时");
        cx.background_executor()
            .timer(Duration::from_millis(3))
            .await;
    }
}

fn readback(handle: Handle, cx: &mut AsyncApp) -> Result<RgbaImage> {
    AnyWindowHandle::from(handle).update(cx, |_, window, app| {
        window.draw(app).clear(app);
        window.render_to_image()
    })?
}

fn drag(
    handle: Handle,
    cx: &mut AsyncApp,
    from: Point<Pixels>,
    to: Point<Pixels>,
    count: usize,
) -> Result<()> {
    AnyWindowHandle::from(handle).update(cx, |_, w, c| {
        w.dispatch_event(
            PlatformInput::MouseDown(MouseDownEvent {
                position: from,
                button: MouseButton::Left,
                click_count: count,
                ..Default::default()
            }),
            c,
        );
        if from != to {
            w.dispatch_event(
                PlatformInput::MouseMove(MouseMoveEvent {
                    position: to,
                    pressed_button: Some(MouseButton::Left),
                    ..Default::default()
                }),
                c,
            );
        }
        w.dispatch_event(
            PlatformInput::MouseUp(MouseUpEvent {
                position: to,
                button: MouseButton::Left,
                click_count: count,
                ..Default::default()
            }),
            c,
        );
    })
}

fn key(handle: Handle, cx: &mut AsyncApp, name: &'static str) -> Result<()> {
    let keystroke = Keystroke::parse(name)?;
    AnyWindowHandle::from(handle).update(cx, |_, w, c| {
        w.dispatch_event(
            PlatformInput::KeyDown(KeyDownEvent {
                keystroke,
                is_held: false,
                prefer_character_input: false,
            }),
            c,
        );
    })
}

fn center_mean(image: &RgbaImage, center: Point<Pixels>, dpi: f32) -> f64 {
    let x = (f32::from(center.x) * dpi) as u32;
    let y = (f32::from(center.y) * dpi) as u32;
    let mut sum = 0_u64;
    let mut count = 0;
    for j in (y.saturating_sub(100)..image.height().min(y + 100)).step_by(2) {
        for i in (x.saturating_sub(150)..image.width().min(x + 150)).step_by(2) {
            let [r, g, b, _] = image.get_pixel(i, j).0;
            sum += u64::from(r) + u64::from(g) + u64::from(b);
            count += 3;
        }
    }
    sum as f64 / count.max(1) as f64
}

// Compare projected source pixels to the actual GPU readback. A correct view
// index alone would also pass if the renderer dropped an upload or drew nothing.
fn audit(handle: Handle, cx: &mut AsyncApp, image: &RgbaImage) -> Result<f64> {
    handle.update(cx, |v, w, _| -> Result<f64> {
        ensure!(!v.areas.paint_failed.get(), "D3D11 主图绘制失败");
        let source = v.pb.frame().context("缺少待绘制帧")?;
        let bytes = source.texture.as_bytes(0).context("缺少纹理数据")?;
        let (width, height) = source.pixels.dimensions();
        let dpi = w.scale_factor();
        let area = v.areas.picture.get();
        let dest = v.view.placed(area, [width as f32, height as f32], dpi);
        let clip = area.intersect(&dest);
        // GPUI snaps the visible edges to device pixels and clips in texel space.
        let axis = |start: Pixels, length: Pixels, origin: Pixels, extent: Pixels, n: u32| {
            let a = (f32::from(start) * dpi).round();
            let b = (f32::from(start + length) * dpi).round();
            let src = ((start - origin) / extent * n as f32).round().max(0.);
            let len = (length / extent * n as f32).round().min(n as f32 - src);
            move |u: f32| {
                let p = (a + (b - a) * u).floor();
                let t = src + (p + 0.5 - a) * len / (b - a) - 0.5;
                (p as u32, t.clamp(0., (n - 1) as f32))
            }
        };
        let sx = axis(
            clip.origin.x,
            clip.size.width,
            dest.origin.x,
            dest.size.width,
            width,
        );
        let sy = axis(
            clip.origin.y,
            clip.size.height,
            dest.origin.y,
            dest.size.height,
            height,
        );
        let mut sum = 0.;
        for j in 0..24 {
            let (y, py) = sy((j as f32 + 0.5) / 24.);
            for i in 0..40 {
                let (x, px) = sx((i as f32 + 0.5) / 40.);
                let rgb = image.get_pixel_checked(x, y).context("画布采样越界")?;
                for channel in 0..3 {
                    let sample =
                        |u: u32, t: u32| bytes[((t * width + u) * 4) as usize + 2 - channel] as f64;
                    let blend = |t: u32| {
                        let a = sample(px as u32, t);
                        a + (sample(px.ceil() as u32, t) - a) * px.fract() as f64
                    };
                    let a = blend(py as u32);
                    let expected = a + (blend(py.ceil() as u32) - a) * py.fract() as f64;
                    sum += (rgb[channel] as f64 - expected).abs();
                }
            }
        }
        let mae = sum / (40. * 24. * 3.);
        ensure!(
            mae <= 1.0,
            "第 {} 帧画布不符，平均通道差 {mae:.3}",
            v.pb.index + 1
        );
        Ok(mae)
    })?
}

pub async fn run(handle: Handle, out: &Path, limit: usize, cx: &mut AsyncApp) -> Result<()> {
    // An unshown Win32 window starts with the D3D11 one-pixel placeholder.
    // A content resize triggers WM_SIZE without showing the window.
    handle.update(cx, |_, w, _| w.resize(size(px(1360.), px(850.))))?;
    ready(handle, cx).await?;
    let mut fit = readback(handle, cx)?;
    for _ in 0..80 {
        if fit.width() >= 940 && fit.height() >= 600 {
            break;
        }
        cx.background_executor()
            .timer(Duration::from_millis(12))
            .await;
        fit = readback(handle, cx)?;
    }
    ensure!(
        fit.width() >= 940 && fit.height() >= 600,
        "D3D11 画布未初始化 {:?}",
        fit.dimensions()
    );
    fit.save(out.join("01-fit.png"))?;
    let fit_mae = audit(handle, cx, &fit)?;
    let (hit, dpi, gpu, total, fps, dims) = handle.update(cx, |v, w, _| {
        let seq = v.sequence.as_ref().unwrap();
        (
            v.areas.clone(),
            w.scale_factor(),
            w.gpu_specs(),
            seq.shots.len(),
            seq.fps,
            v.pb.frame().unwrap().pixels.dimensions(),
        )
    })?;
    let gpu = gpu.context("没有 GPU 设备信息")?;
    ensure!(!gpu.is_software_emulated, "软件渲染器不能用于硬件验证");
    let count = limit.min(total);
    ensure!(count >= 2, "验证需要至少两帧");
    let center = hit.picture.get().center();
    let base = center_mean(&fit, center, dpi);
    let pos = |b: Bounds<Pixels>, frac: f32| point(b.origin.x + b.size.width * frac, b.center().y);
    drag(
        handle,
        cx,
        pos(hit.slider.get(), 0.2),
        pos(hit.slider.get(), 0.75),
        1,
    )?;
    ready(handle, cx).await?;
    ensure!(
        handle.update(cx, |v, _, _| v.pb.ev == 15)?,
        "曝光滑块未响应"
    );
    let light = readback(handle, cx)?;
    light.save(out.join("02-exposure.png"))?;
    let light_mae = audit(handle, cx, &light)?;
    let bright = center_mean(&light, center, dpi);
    ensure!(bright > base, "预览像素没有随曝光变亮");
    for (original, expected) in [(true, base), (false, bright)] {
        key(handle, cx, "\\")?;
        ready(handle, cx).await?;
        let comparison = readback(handle, cx)?;
        audit(handle, cx, &comparison)?;
        ensure!(
            handle.update(cx, |v, _, _| v.pb.original == original && v.pb.ev == 15)?
                && (center_mean(&comparison, center, dpi) - expected).abs() < 0.01,
            "原始代理与调整预览切换未恢复预期画面"
        );
    }
    drag(handle, cx, center, center, 2)?;
    drag(handle, cx, center, center + point(px(-55.), px(24.)), 1)?;
    let native = readback(handle, cx)?;
    native.save(out.join("03-native.png"))?;
    let native_mae = audit(handle, cx, &native)?;
    let canvas = hit.picture.get().size;
    let pan_expected = [
        dims.0 as f32 > f32::from(canvas.width) * dpi,
        dims.1 as f32 > f32::from(canvas.height) * dpi,
    ];
    ensure!(
        handle.update(cx, |v, _, _| v.view.zoom == Some(1.)
            && v.view.offset.map(|n| n != 0.) == pan_expected)?,
        "原尺寸缩放或拖动失败"
    );
    key(handle, cx, "f")?;
    key(handle, cx, "0")?;
    ready(handle, cx).await?;
    let neutral = readback(handle, cx)?;
    let restored = center_mean(&neutral, center, dpi);
    ensure!((restored - base).abs() < 0.01, "重置曝光后画布没有还原");
    // End-to-end latency, including the event, asynchronous work and GPU readback.
    // Repeated exposure changes should reuse the decoded JPEG and leave its RGB intact.
    let rgb = handle.update(cx, |v, _, _| v.pb.frame().unwrap().pixels.clone())?;
    let mut exposures = Vec::new();
    let mut seeks = Vec::new();
    let mut interaction = String::from("type,ordinal,ev_tenths,elapsed_ms,mae_rgb\n");
    for ev in [
        -10, -5, 5, 10, 15, 20, 25, 20, 15, 10, 5, 0, -5, -10, -15, -20, -15, -10, -5, 0, 5, 10, 5,
        0,
    ] {
        let at = pos(hit.slider.get(), (ev + 30) as f32 / 60.);
        let start = Instant::now();
        drag(handle, cx, at, at, 1)?;
        ready(handle, cx).await?;
        let image = readback(handle, cx)?;
        let ms = start.elapsed().as_secs_f64() * 1000.;
        let mae = audit(handle, cx, &image)?;
        ensure!(
            handle.update(cx, |v, _, _| v.pb.ev == ev
                && Arc::ptr_eq(&v.pb.frame().unwrap().pixels, &rgb))?,
            "曝光未命中当前帧或重复解码"
        );
        writeln!(interaction, "exposure,1,{ev},{ms:.3},{mae:.5}")?;
        exposures.push(ms);
    }
    for step in [
        17, 4, 13, 1, 19, 6, 12, 3, 16, 7, 15, 9, 18, 2, 14, 5, 11, 8, 10, 0,
    ] {
        let index = (total - 1) * step / 19;
        let mut at = pos(hit.strip.get(), index as f32 / (total - 1) as f32);
        let b = hit.strip.get();
        at.x =
            at.x.clamp(b.origin.x + px(0.01), b.origin.x + b.size.width - px(0.01));
        let start = Instant::now();
        drag(handle, cx, at, at, 1)?;
        ready(handle, cx).await?;
        let image = readback(handle, cx)?;
        let ms = start.elapsed().as_secs_f64() * 1000.;
        let mae = audit(handle, cx, &image)?;
        ensure!(
            handle.update(cx, |v, _, _| v.pb.shown_index() == Some(index))?,
            "定位偏离目标帧 {}",
            index + 1
        );
        writeln!(interaction, "seek,{},0,{ms:.3},{mae:.5}", index + 1)?;
        seeks.push(ms);
    }
    fs::write(out.join("interaction.csv"), interaction)?;
    drag(
        handle,
        cx,
        pos(hit.strip.get(), 0.85),
        pos(hit.strip.get(), 0.35),
        1,
    )?;
    let target = ((total - 1) as f32 * 0.35).round() as usize;
    ready(handle, cx).await?;
    ensure!(
        handle.update(cx, |v, _, _| v.pb.shown_index())? == Some(target),
        "定位到错误帧"
    );
    readback(handle, cx)?.save(out.join("04-seek.png"))?;
    key(handle, cx, "right")?;
    ready(handle, cx).await?;
    ensure!(
        handle.update(cx, |v, _, _| v.pb.shown_index())? == Some((target + 1).min(total - 1)),
        "逐帧定位失败"
    );
    // Make a burst of superseded requests; only the last exposure & frame can survive.
    handle.update(cx, |v, w, c| {
        for i in [total - 1, 0, target, 1, total - 1, 0] {
            v.seek(i, w, c);
            v.expose((i % 25) as i16, false, w, c);
        }
        v.expose(10, false, w, c);
    })?;
    ready(handle, cx).await?;
    ensure!(
        handle.update(cx, |v, _, _| v.pb.shown_index() == Some(0) && v.pb.ev == 10)?,
        "过期请求覆盖了最终结果"
    );
    // Use the same clock and prefetch queue as interactive playback. A hidden window
    // has no display refresh clock. Advance it ourselves and read every frame back.
    let mut log = String::from("frame,elapsed_ms,draw_readback_ms,roi_mean,mae_rgb\n");
    let mut errors = Vec::new();
    let mut costs = Vec::new();
    let mut intervals = Vec::new();
    let mut last: Option<Instant> = None;
    let mut first = None;
    let start = Instant::now();
    key(handle, cx, "space")?;
    ensure!(
        handle.update(cx, |v, _, _| v.pb.playing())?,
        "空格没有启动播放"
    );
    for i in 0..count {
        let wait = Instant::now();
        loop {
            let shown = handle.update(cx, |v, w, c| -> Result<_> {
                if i > 0 {
                    v.tick(w, c);
                }
                if let Some(err) = &v.pb.error {
                    bail!("{err}");
                }
                Ok(v.pb.shown_index())
            })??;
            if shown == Some(i) {
                break;
            }
            ensure!(shown.is_none_or(|s| s < i), "跳过第 {} 帧", i + 1);
            ensure!(
                wait.elapsed() < Duration::from_secs(8),
                "等待第 {} 帧超时",
                i + 1
            );
            cx.background_executor()
                .timer(Duration::from_millis(2))
                .await;
        }
        let before = Instant::now();
        let image = readback(handle, cx)?;
        let t = Instant::now();
        let cost = t.duration_since(before).as_secs_f64() * 1e3;
        let luma = center_mean(&image, center, dpi);
        let mae = audit(handle, cx, &image)?;
        errors.push(mae);
        writeln!(
            log,
            "{},{:.3},{:.3},{:.5},{mae:.5}",
            i + 1,
            t.duration_since(start).as_secs_f64() * 1e3,
            cost,
            luma
        )?;
        costs.push(cost);
        first.get_or_insert(t);
        if let Some(prev) = last {
            intervals.push(t.duration_since(prev).as_secs_f64() * 1e3);
        }
        last = Some(t);
    }
    if handle.update(cx, |v, _, _| v.pb.playing())? {
        key(handle, cx, "space")?;
    }
    ensure!(
        !handle.update(cx, |v, _, _| v.pb.playing())?,
        "暂停播放失败"
    );
    fs::write(out.join("frames.csv"), log)?;
    let stats = |values: &mut Vec<f64>| {
        values.sort_by(f64::total_cmp);
        let q = |p: f64| values[((values.len() - 1) as f64 * p).round() as usize];
        json!({"p50":q(0.5),"p95":q(0.95),"p99":q(0.99),"max":q(1.)})
    };
    let seconds = last.unwrap().duration_since(first.unwrap()).as_secs_f64();
    let summary = json!({
        "mode":"GPUI 0.3.0 / D3D11 / hidden window / ordered JPEG playback +1.0 EV / with GPU readback",
        "gpu":gpu.device_name,"driver":gpu.driver_info,"scale":dpi,
        "canvas_px":fit.dimensions(),"proxy_px":dims,"sequence_frames":total,
        "exposure_roi_mean":[base,bright,restored],"seek_ordinal":target+1,
        "sampled_pixels_per_frame":960,"fit_ev_native_mae":[fit_mae,light_mae,native_mae],
        "playback_rgb_mae":stats(&mut errors),
        "exposure_events":exposures.len(),"exposure_latency_ms":stats(&mut exposures),
        "seek_events":seeks.len(),"seek_latency_ms":stats(&mut seeks),
        "sample_frames":count,"target_fps":fps,"elapsed_between_first_and_last_s":seconds,
        "measured_fps":(count-1) as f64/seconds,"out_of_order":0,
        "intervals_above_1_5x":intervals.iter().filter(|&&t|t>1500./fps as f64).count(),
        "draw_readback_ms":stats(&mut costs),"interval_ms":stats(&mut intervals),
    });
    fs::write(
        out.join("metrics.json"),
        serde_json::to_vec_pretty(&summary)?,
    )?;
    Ok(())
}
