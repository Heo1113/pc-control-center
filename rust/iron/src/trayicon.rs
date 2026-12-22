//! The notification area icon as IRON's TrayIcon.IconFor draws it: the symbol made for a light or a dark taskbar, and a
//! dot in the status colour at the top right unless everything is fine.

use crate::alerts::StatusKind;

/// The dot's colour (0xRRGGBB); None while online.
pub fn dot_color(status: StatusKind) -> Option<u32> {
    match status {
        StatusKind::Online => None,
        StatusKind::Alert => Some(0xC83E2B),
        StatusKind::Loading => Some(0xD49A35),
        StatusKind::Disconnected => Some(0x666963),
    }
}

/// Draws the dot over straight-alpha 0xAARRGGBB pixels: a circle of 9/32 of the size at (23/32, 0), smoothed. GDI+'s pixel
/// centres lie on whole coordinates, so a pixel covers half a unit to each side of its index.
pub fn draw_dot(pixels: &mut [u32], size: usize, color: u32) {
    const N: usize = 8;
    let s = size as f64 / 32.0;
    let (r, cx, cy) = (4.5 * s, 27.5 * s, 4.5 * s);
    for y in 0..size {
        for x in 0..size {
            let inside = (0..N * N)
                .filter(|i| {
                    let at = |p: usize, k: usize| p as f64 - 0.5 + (k as f64 + 0.5) / N as f64;
                    (at(x, i % N) - cx).powi(2) + (at(y, i / N) - cy).powi(2) <= r * r
                })
                .count();
            if inside == 0 {
                continue;
            }
            let c = inside as f64 / (N * N) as f64;
            let p = &mut pixels[y * size + x];
            let under = (*p >> 24) as f64 / 255.0 * (1.0 - c);
            let a = c + under;
            let mix = |shift: u32| ((((color >> shift) & 0xff) as f64 * c + ((*p >> shift) & 0xff) as f64 * under) / a).round() as u32;
            *p = ((a * 255.0).round() as u32) << 24 | mix(16) << 16 | mix(8) << 8 | mix(0);
        }
    }
}

#[cfg(windows)]
pub use win::{light_taskbar, load, small_size};

#[cfg(windows)]
mod win {
    use super::*;
    use std::ptr::null_mut;
    use windows_sys::Win32::Graphics::Gdi::*;
    use windows_sys::Win32::System::Registry::{RegGetValueW, HKEY_CURRENT_USER, RRF_RT_REG_DWORD};
    use windows_sys::Win32::UI::WindowsAndMessaging::*;

    static ON_DARK: &[u8] = include_bytes!("../../../src/Iron.App/Assets/tray-on-dark.ico");
    static ON_LIGHT: &[u8] = include_bytes!("../../../src/Iron.App/Assets/tray-on-light.ico");

    /// Windows' own colour mode (taskbar and notification area); dark when it is not set, as IRON.
    pub fn light_taskbar() -> bool {
        let wide = |s: &str| s.encode_utf16().chain(std::iter::once(0)).collect::<Vec<u16>>();
        let (key, name) = (wide(r"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"), wide("SystemUsesLightTheme"));
        let (mut value, mut len) = (0u32, 4u32);
        // SAFETY: NUL-terminated names and a DWORD buffer with its size.
        let rc = unsafe { RegGetValueW(HKEY_CURRENT_USER, key.as_ptr(), name.as_ptr(), RRF_RT_REG_DWORD, null_mut(), (&raw mut value).cast(), &mut len) };
        rc == 0 && value == 1
    }

    pub fn small_size() -> i32 {
        // SAFETY: no pointers.
        unsafe { GetSystemMetrics(SM_CXSMICON) }.max(16)
    }

    fn info(size: i32) -> BITMAPINFO {
        // SAFETY: BITMAPINFO is plain data.
        let mut b: BITMAPINFO = unsafe { std::mem::zeroed() };
        b.bmiHeader.biSize = size_of::<BITMAPINFOHEADER>() as u32;
        (b.bmiHeader.biWidth, b.bmiHeader.biHeight) = (size, -size);
        (b.bmiHeader.biPlanes, b.bmiHeader.biBitCount) = (1, 32);
        b
    }

    /// The colour pixels of an icon (straight alpha, top row first).
    pub fn pixels(icon: HICON, size: i32) -> Option<Vec<u32>> {
        // SAFETY: both bitmaps GetIconInfo returns are deleted; the buffer holds size × size pixels.
        unsafe {
            let mut ii: ICONINFO = std::mem::zeroed();
            if GetIconInfo(icon, &mut ii) == 0 {
                return None;
            }
            let mut px = vec![0u32; (size * size) as usize];
            let dc = GetDC(null_mut());
            let rows = GetDIBits(dc, ii.hbmColor, 0, size as u32, px.as_mut_ptr().cast(), &mut info(size), DIB_RGB_COLORS);
            ReleaseDC(null_mut(), dc);
            DeleteObject(ii.hbmColor);
            DeleteObject(ii.hbmMask);
            (rows == size).then_some(px)
        }
    }

    fn from_pixels(px: &[u32], size: i32) -> HICON {
        // SAFETY: the DIB section holds size × size pixels; CreateIconIndirect copies both bitmaps, which are then deleted.
        unsafe {
            let mut bits = null_mut();
            let color = CreateDIBSection(null_mut(), &info(size), DIB_RGB_COLORS, &mut bits, null_mut(), 0);
            if color.is_null() || bits.is_null() {
                return null_mut();
            }
            std::ptr::copy_nonoverlapping(px.as_ptr(), bits.cast::<u32>(), px.len());
            let none = vec![0u8; ((size + 15) / 16 * 2 * size) as usize];
            let mask = CreateBitmap(size, size, 1, 1, none.as_ptr().cast());
            let ii = ICONINFO { fIcon: 1, xHotspot: 0, yHotspot: 0, hbmMask: mask, hbmColor: color };
            let icon = CreateIconIndirect(&ii);
            DeleteObject(color);
            DeleteObject(mask);
            icon
        }
    }

    /// The icon for a status; the caller destroys it.
    pub fn load(status: StatusKind, light: bool, size: i32) -> HICON {
        let symbol = crate::win::icon_from_ico(if light { ON_LIGHT } else { ON_DARK }, size);
        let Some(color) = dot_color(status) else { return symbol };
        let Some(mut px) = pixels(symbol, size) else { return symbol };
        draw_dot(&mut px, size as usize, color);
        let icon = from_pixels(&px, size);
        if icon.is_null() {
            return symbol;
        }
        // SAFETY: created above and not used any more.
        unsafe { DestroyIcon(symbol) };
        icon
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        /// Pixels that stand out from the taskbar behind the icon.
        fn seen(px: &[u32], back: f64) -> usize {
            px.iter().filter(|p| {
                let a = (**p >> 24) as f64 / 255.0;
                let grey = [16, 8, 0].iter().map(|s| ((**p >> s) & 0xff) as f64).sum::<f64>() / 3.0;
                (grey - back).abs() * a > 60.0
            }).count()
        }

        #[test]
        fn the_tray_icon_is_seen_on_both_taskbars() {
            for size in [16, 20, 24, 32] {
                for (light, back) in [(true, 243.0), (false, 32.0)] {
                    for status in [StatusKind::Online, StatusKind::Loading] {
                        let icon = load(status, light, size);
                        let px = pixels(icon, size).expect("the icon's pixels");
                        // SAFETY: loaded above.
                        unsafe { DestroyIcon(icon) };
                        println!("tray {size} {} {status:?}: {} pixels stand out", if light { "light" } else { "dark" }, seen(&px, back));
                        if size == 24 {
                            for row in px.chunks(size as usize) {
                                println!("  {}", row.iter().map(|p| match (p >> 24, (p >> 16) & 0xff, p & 0xff) {
                                    (0..60, ..) => '.',
                                    (_, r, b) if r > b + 60 => 'o',
                                    (_, r, _) if r > 128 => 'W',
                                    _ => '#',
                                }).collect::<String>());
                            }
                        }
                        assert!(seen(&px, back) * 5 > (size * size) as usize, "{size} light {light} {status:?}");
                        assert!(status == StatusKind::Online || px[(size + size * 27 / 32) as usize] >> 24 > 200, "the dot");
                    }
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_dot_sits_at_the_top_right() {
        assert_eq!(dot_color(StatusKind::Online), None);
        let mut px = vec![0u32; 32 * 32];
        draw_dot(&mut px, 32, 0xC83E2B);
        assert_eq!(px[4 * 32 + 27], 0xFFC83E2B);
        assert_eq!((px[4 * 32 + 20], px[12 * 32 + 27], px[31 * 32]), (0, 0, 0));
        // half covered over an opaque pixel: stays opaque, between both colours
        let mut px = vec![0xFF000000u32; 32 * 32];
        draw_dot(&mut px, 32, 0xFFFFFF);
        let edge = px[4 * 32 + 23];
        assert!(edge >> 24 == 255 && (1..255).contains(&(edge & 0xff)), "{edge:x}");
    }
}
