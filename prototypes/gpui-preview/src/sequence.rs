//! Read-only access to a TimeCraft proxy sequence or a plain JPEG folder.
use anyhow::{Context as _, Result, ensure};
use gpui::RenderImage;
use image::{DynamicImage, Frame, ImageDecoder, RgbImage, RgbaImage, codecs::jpeg::JpegDecoder};
use serde_json::Value;
use smallvec::smallvec;
use std::{
    fs::{self, File},
    io::{BufRead, BufReader},
    path::{Path, PathBuf},
    sync::Arc,
};

#[derive(Clone)]
pub struct Shot {
    pub path: PathBuf,
    pub name: String,
}

pub struct Sequence {
    pub name: String,
    pub shots: Vec<Shot>,
    pub fps: u32,
}

fn is_jpeg(p: &Path) -> bool {
    p.extension()
        .is_some_and(|s| s.eq_ignore_ascii_case("jpg") || s.eq_ignore_ascii_case("jpeg"))
}

fn one_file(name: &str) -> bool {
    let path = Path::new(name);
    path.file_name().is_some_and(|n| n == name) && is_jpeg(path) && !name.contains([':', '/', '\\'])
}

impl Sequence {
    pub fn open(dir: &Path) -> Result<Self> {
        let name = dir
            .file_name()
            .unwrap_or_default()
            .to_string_lossy()
            .into_owned();
        let mut shots = Vec::new();
        let mut fps = 30;
        let manifest = dir.join("frames.jsonl");
        if manifest.try_exists()? {
            // Only accept local filenames from the manifest. Never follow a RAW path in a recipe.
            for (i, line) in BufReader::new(File::open(manifest)?).lines().enumerate() {
                let meta: Value = serde_json::from_str(&line?).context("逐帧清单损坏")?;
                ensure!(
                    meta["ordinal"].as_u64() == Some(i as u64 + 1),
                    "逐帧清单序号不连续"
                );
                let file = meta["file"].as_str().context("清单缺文件名")?;
                ensure!(one_file(file), "请使用 JPEG 代理序列");
                let rate = meta["timeBase"]
                    .as_str()
                    .unwrap_or("1/30")
                    .strip_prefix("1/")
                    .context("不支持此时间基准")?
                    .parse::<u32>()?;
                ensure!(
                    (1..=120).contains(&rate) && (i == 0 || fps == rate),
                    "帧率无效或不一致"
                );
                fps = rate;
                shots.push(Shot {
                    path: dir.join(file),
                    name: meta["center"].as_str().unwrap_or(file).to_owned(),
                });
            }
            let complete = dir.join("complete.json");
            if complete.try_exists()? {
                let meta: Value = serde_json::from_reader(BufReader::new(File::open(complete)?))?;
                ensure!(
                    meta["frames"].as_u64() == Some(shots.len() as u64),
                    "代理数量与完成记录不符"
                );
            }
        } else {
            for entry in fs::read_dir(dir).context("无法打开代理目录")? {
                let entry = entry?;
                if is_jpeg(&entry.path()) && entry.file_type()?.is_file() {
                    shots.push(Shot {
                        path: entry.path(),
                        name: entry.file_name().to_string_lossy().into_owned(),
                    });
                }
            }
            shots.sort_by(|a, b| a.name.cmp(&b.name));
        }
        ensure!(!shots.is_empty(), "此目录没有 JPEG 代理帧");
        Ok(Self { name, shots, fps })
    }

    pub fn timecode(&self, index: usize) -> String {
        let fps = self.fps as usize;
        let s = index / fps;
        format!(
            "{:02}:{:02}:{:02}:{:02}",
            s / 3600,
            s / 60 % 60,
            s % 60,
            index % fps
        )
    }
}

pub fn adjacent_sequence() -> Option<PathBuf> {
    let exe = std::env::current_exe().ok()?;
    for base in exe.parent()?.ancestors().take(2) {
        let mut folders: Vec<_> = fs::read_dir(base)
            .ok()?
            .flatten()
            .filter(|p| p.file_name().to_string_lossy().starts_with("星空序列-"))
            .map(|p| p.path())
            .filter(|p| p.join("complete.json").is_file())
            .collect();
        if folders.len() == 1 {
            return folders.pop();
        }
    }
    None
}

pub fn decode(path: &Path) -> Result<RgbImage> {
    let decoder = JpegDecoder::new(BufReader::new(File::open(path)?))?;
    let (w, h) = decoder.dimensions();
    ensure!(
        w > 0 && h > 0 && u64::from(w) * u64::from(h) <= 12_000_000,
        "代理最大支持 1200 万像素"
    );
    Ok(DynamicImage::from_decoder(decoder)?.into_rgb8())
}

// Exposure is a display-referred approximation for this UI experiment, never a RAW recipe.
fn exposure_lut(tenths: i16) -> [u8; 256] {
    let factor = 2.0_f32.powf(tenths as f32 / 10.);
    std::array::from_fn(|v| {
        let s = v as f32 / 255.;
        let linear = if s <= 0.04045 {
            s / 12.92
        } else {
            ((s + 0.055) / 1.055).powf(2.4)
        };
        let l = linear * factor;
        let y = if l <= 0.0031308 {
            l * 12.92
        } else {
            1.055 * l.powf(1. / 2.4) - 0.055
        };
        (y * 255.).round().clamp(0., 255.) as u8
    })
}

pub const BINS: usize = 128;

pub struct Prepared {
    pub pixels: Arc<RgbImage>,
    pub texture: Arc<RenderImage>,
    pub histogram: [u32; BINS],
}

pub fn prepare(pixels: Arc<RgbImage>, ev: i16) -> Prepared {
    let lut = exposure_lut(ev);
    let (w, h) = pixels.dimensions();
    let mut bgra = RgbaImage::new(w, h);
    for (p, q) in pixels
        .as_raw()
        .chunks_exact(3)
        .zip(bgra.chunks_exact_mut(4))
    {
        q.copy_from_slice(&[
            lut[p[2] as usize],
            lut[p[1] as usize],
            lut[p[0] as usize],
            255,
        ]);
    }
    let mut histogram = [0; BINS];
    for p in bgra.chunks_exact(4).step_by(17) {
        let luma = (54 * p[2] as usize + 183 * p[1] as usize + 19 * p[0] as usize) >> 8;
        histogram[luma * BINS / 256] += 1;
    }
    let texture = Arc::new(RenderImage::new(smallvec![Frame::new(bgra)]));
    Prepared {
        pixels,
        texture,
        histogram,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn neutral_and_color_order() {
        let lut = exposure_lut(0);
        assert!((0..=255).all(|i| lut[i] as usize == i));
        let p = prepare(
            Arc::new(RgbImage::from_raw(1, 1, vec![13, 85, 143]).unwrap()),
            0,
        );
        assert_eq!(p.texture.as_bytes(0).unwrap(), &[143, 85, 13, 255]);
        assert_eq!(p.histogram.iter().sum::<u32>(), 1);
    }
    #[test]
    fn linear_light_and_clipping() {
        assert_eq!(exposure_lut(10)[128], 176);
        assert_eq!(exposure_lut(20)[222], 255);
        assert_eq!(exposure_lut(-10)[0], 0);
        for ev in -30..=30 {
            assert!(exposure_lut(ev).is_sorted());
        }
    }
    #[test]
    fn relative_frame_only() {
        assert!(one_file("frame-000001.JPG"));
        for bad in [
            "../a.jpg",
            r"..\b.jpg",
            r"C:\x.jpg",
            "bad.raw",
            "a.jpg:x.jpeg",
        ] {
            assert!(!one_file(bad));
        }
    }
    #[test]
    fn frame_time() {
        let seq = Sequence {
            name: String::new(),
            shots: Vec::new(),
            fps: 30,
        };
        assert_eq!(seq.timecode(1169), "00:00:38:29");
        assert_eq!(seq.timecode(1170), "00:00:39:00");
    }
}
