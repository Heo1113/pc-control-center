//! Fonts per DPI: the GDI fonts of the window's edit boxes (search: Segoe UI; numbers: IRON's data font) and the cache of
//! IRON's three families that every page draws with (ink.rs).

use windows_sys::Win32::Foundation::COLORREF;
use windows_sys::Win32::Graphics::Gdi::*;

/// IRON's ink on the light chassis (Theme/Final.xaml `fg`): the search box's text.
pub const FG: COLORREF = crate::ink::hex(0x20251f);

/// Fonts for one DPI; rebuilt when the window moves to a monitor with another DPI.
pub struct Fonts {
    pub dpi: u32,
    /// The search box.
    pub normal: HFONT,
    /// The number boxes (IRON's TextBox: the data font).
    pub mono: HFONT,
    /// IRON's three families at any size (ink.rs).
    pub cache: crate::ink::FontCache,
}

impl Fonts {
    pub fn new(dpi: u32) -> Fonts {
        let cache = crate::ink::FontCache::new();
        let make = |face: &[u16], dip: i32| {
            // SAFETY: a NUL-terminated face name; the font is deleted in Drop.
            unsafe { CreateFontW(-(dip * dpi as i32 / 96), 0, 0, 0, 400, 0, 0, 0, DEFAULT_CHARSET as u32, 0, 0, CLEARTYPE_QUALITY as u32, 0, face.as_ptr()) }
        };
        let segoe: Vec<u16> = "Segoe UI".encode_utf16().chain(std::iter::once(0)).collect();
        let normal = make(&segoe, 14);
        let mono = make(cache.data_face(), 14);
        Fonts { dpi, normal, mono, cache }
    }
}

impl Drop for Fonts {
    fn drop(&mut self) {
        for f in [self.normal, self.mono] {
            // SAFETY: fonts made in new() and not selected into any DC after a paint ends.
            unsafe { DeleteObject(f as HGDIOBJ) };
        }
    }
}
