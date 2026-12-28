use crate::panel_data::limited;
use eframe::egui::{ColorImage, Context};
use image::{DynamicImage, ImageDecoder, ImageFormat, ImageReader, Limits};
use std::{
    ffi::OsString,
    io::Cursor,
    os::windows::ffi::OsStringExt,
    path::{Path, PathBuf},
    sync::mpsc::{Receiver, channel},
};
use windows_sys::Win32::UI::{Controls::Dialogs::*, Input::KeyboardAndMouse::GetActiveWindow};

pub struct Photo {
    pub image: ColorImage,
    pub png: Vec<u8>,
}
pub type Import = Result<Option<Photo>, &'static str>;
type PickResult = Result<Option<PathBuf>, &'static str>;
pub(super) type GifPicker = Receiver<PickResult>;

fn pick(owner: usize, title: &str, filter: &str) -> PickResult {
    let mut name = vec![0u16; 32768];
    let filter: Vec<u16> = filter.encode_utf16().collect();
    let title: Vec<u16> = title.encode_utf16().chain(Some(0)).collect();
    let mut info = OPENFILENAMEW {
        lStructSize: std::mem::size_of::<OPENFILENAMEW>() as u32,
        hwndOwner: owner as _,
        lpstrTitle: title.as_ptr(),
        lpstrFile: name.as_mut_ptr(),
        nMaxFile: name.len() as u32,
        lpstrFilter: filter.as_ptr(),
        nFilterIndex: 1,
        Flags: OFN_FILEMUSTEXIST
            | OFN_PATHMUSTEXIST
            | OFN_NOCHANGEDIR
            | OFN_DONTADDTORECENT
            | OFN_EXPLORER,
        ..Default::default()
    };
    // All UTF-16 buffers outlive the synchronous common dialog on this worker.
    if unsafe { GetOpenFileNameW(&mut info) } == 0 {
        return if unsafe { CommDlgExtendedError() } == 0 {
            Ok(None)
        } else {
            Err("无法打开图片选择器")
        };
    }
    let len = name.iter().position(|v| *v == 0).ok_or("文件名过长")?;
    Ok(Some(OsString::from_wide(&name[..len]).into()))
}

// Capture the foreground renderer's HWND on its UI thread, before starting the worker.
pub(super) fn pick_gif(ctx: Context, title: String) -> GifPicker {
    let owner = unsafe { GetActiveWindow() } as usize;
    let (tx, rx) = channel();
    if owner != 0 {
        let _ = std::thread::Builder::new()
            .name("panel-gif-picker".into())
            .spawn(move || {
                let _ = tx.send(pick(owner, &title, "GIF (*.gif)\0*.gif\0\0"));
                ctx.request_repaint();
            });
    }
    rx
}

pub fn begin(ctx: Context) -> Receiver<Import> {
    let locale = crate::i18n::active().0;
    let owner = unsafe { GetActiveWindow() } as usize;
    let (tx, rx) = channel();
    let _ = std::thread::Builder::new()
        .name("wallpaper".into())
        .spawn(move || {
            crate::i18n::select(locale);
            let filter = format!(
                "{} (JPG, PNG, BMP)\0*.jpg;*.jpeg;*.png;*.bmp\0\0",
                crate::i18n::tr("图片文件")
            );
            let result = pick(owner, crate::i18n::tr("导入小屏背景"), &filter)
                .and_then(|choice| choice.map(|p| load(&p)).transpose());
            let _ = tx.send(result);
            ctx.request_repaint();
        });
    rx
}

pub fn load(path: &Path) -> Result<Photo, &'static str> {
    let (data, _) = limited(path, 20 * 1024 * 1024).map_err(|_| "图片无法读取或超过 20 MB")?;
    decode(&data)
}
pub fn decode(data: &[u8]) -> Result<Photo, &'static str> {
    const BAD: &str = "无法解码，请换一张图片";
    let mut reader = ImageReader::new(Cursor::new(data))
        .with_guessed_format()
        .map_err(|_| BAD)?;
    if !matches!(
        reader.format(),
        Some(ImageFormat::Png | ImageFormat::Jpeg | ImageFormat::Bmp)
    ) {
        return Err("请选择 JPG、PNG 或 BMP 图片");
    }
    let mut limits = Limits::default();
    limits.max_image_width = Some(8192);
    limits.max_image_height = Some(8192);
    limits.max_alloc = Some(160 * 1024 * 1024);
    reader.limits(limits);
    let mut decoder = reader.into_decoder().map_err(|_| BAD)?;
    let (w, h) = decoder.dimensions();
    if w == 0
        || h == 0
        || u64::from(w) * u64::from(h) > 24_000_000
        || decoder.total_bytes() > 128 * 1024 * 1024
    {
        return Err("图片尺寸过大，请缩小后重试");
    }
    let rotation = decoder.orientation().map_err(|_| BAD)?;
    let mut source = DynamicImage::from_decoder(decoder).map_err(|_| BAD)?;
    source.apply_orientation(rotation);
    // Keep the complete oriented image for non-destructive reframing. Four
    // megapixels also bound the RGBA cache below the existing 20 MiB read limit.
    let scale = (3072. / source.width().max(source.height()) as f64)
        .min((4_000_000. / (w as f64 * h as f64)).sqrt())
        .min(1.);
    let scaled = if scale < 1. {
        source.resize_exact(
            ((source.width() as f64 * scale) as u32).max(1),
            ((source.height() as f64 * scale) as u32).max(1),
            image::imageops::FilterType::Triangle,
        )
    } else {
        source
    }
    .into_rgba8();
    let mut png = Cursor::new(Vec::new());
    scaled
        .write_to(&mut png, ImageFormat::Png)
        .map_err(|_| BAD)?;
    Ok(Photo {
        png: png.into_inner(),
        image: ColorImage::from_rgba_unmultiplied(
            [scaled.width() as usize, scaled.height() as usize],
            scaled.as_raw(),
        ),
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn photo_formats_preserve_both_edges_for_reframing() {
        for fmt in [ImageFormat::Jpeg, ImageFormat::Png, ImageFormat::Bmp] {
            let source = image::RgbImage::from_fn(320, 100, |x, _| {
                if (110..210).contains(&x) {
                    image::Rgb([240, 45, 37])
                } else {
                    image::Rgb([0, 0, 242])
                }
            });
            let mut bytes = Cursor::new(Vec::new());
            source.write_to(&mut bytes, fmt).unwrap();
            let photo = decode(&bytes.into_inner()).unwrap();
            assert_eq!(photo.image.size, [320, 100]);
            assert!(photo.image[(10, 50)].b() > 220);
            assert!(photo.image[(160, 50)].r() > 220);
            assert!(photo.image[(310, 50)].b() > 220);
            assert_eq!(decode(&photo.png).unwrap().image, photo.image);
            assert!(photo.png.starts_with(b"\x89PNG"));
        }
    }
    #[test]
    fn reject_bad_files_before_installing_a_texture() {
        assert!(decode(b"filename.jpg").is_err());
        assert!(decode(b"\x89PNG\r\n\x1a\n").is_err());
        let mut bytes = Cursor::new(Vec::new());
        image::RgbImage::new(8193, 2)
            .write_to(&mut bytes, ImageFormat::Png)
            .unwrap();
        assert!(decode(&bytes.into_inner()).is_err());
    }
}
