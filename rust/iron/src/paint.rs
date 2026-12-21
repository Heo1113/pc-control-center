//! Fonts per DPI: the GDI font of the window's number boxes (IRON's data font), the search box's, and the cache of
//! IRON's three families that every page draws with (ink.rs).

use windows_sys::Win32::Foundation::COLORREF;
use windows_sys::Win32::Graphics::Gdi::*;

/// IRON's ink on the light chassis (Theme/Final.xaml `fg`): the search box's text.
pub const FG: COLORREF = crate::ink::hex(0x20251f);

/// Fonts for one DPI; rebuilt when the window moves to a monitor with another DPI.
pub struct Fonts {
    pub dpi: u32,
    /// The number boxes (IRON's TextBox: the data font).
    pub mono: HFONT,
    /// IRON's three families at any size (ink.rs).
    pub cache: crate::ink::FontCache,
}

fn edit_font(face: &[u16], px: i32) -> HFONT {
    // SAFETY: a NUL-terminated face name.
    unsafe { CreateFontW(-px, 0, 0, 0, 400, 0, 0, 0, DEFAULT_CHARSET as u32, 0, 0, CLEARTYPE_QUALITY as u32, 0, face.as_ptr()) }
}

/// The search box's font, Segoe UI; it follows the window's size as IRON's does. The caller deletes it.
pub fn search_font(px: i32) -> HFONT {
    let segoe: Vec<u16> = "Segoe UI".encode_utf16().chain(std::iter::once(0)).collect();
    edit_font(&segoe, px)
}

impl Fonts {
    pub fn new(dpi: u32) -> Fonts {
        let cache = crate::ink::FontCache::new();
        let mono = edit_font(cache.data_face(), 14 * dpi as i32 / 96);
        Fonts { dpi, mono, cache }
    }
}

impl Drop for Fonts {
    fn drop(&mut self) {
        // SAFETY: made in new() and not selected into any DC after a paint ends.
        unsafe { DeleteObject(self.mono as HGDIOBJ) };
    }
}
