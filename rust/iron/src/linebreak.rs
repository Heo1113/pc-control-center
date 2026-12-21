//! Where WPF may break a line (enough of UAX #14 for IRON's Korean and English texts). Pure, tested everywhere.

/// Hangul syllables and compatibility jamo (UAX #14 H2/H3/ID for this purpose).
fn hangul(c: char) -> bool {
    matches!(c, '\u{ac00}'..='\u{d7a3}' | '\u{3130}'..='\u{318f}')
}

/// The text cut at its break opportunities; each piece keeps the spaces after it.
pub fn pieces(text: &str) -> Vec<&str> {
    let closing = |c: char| matches!(c, ',' | '.' | ')' | ']' | '}' | '!' | '?' | ':' | ';' | '%' | '」' | '』' | '’' | '”' | '·' | '…');
    let opening = |c: char| matches!(c, '(' | '[' | '{' | '「' | '『' | '‘' | '“');
    let mut pieces = Vec::new();
    let mut start = 0;
    let mut prev: Option<char> = None;
    for (i, c) in text.char_indices() {
        if let Some(p) = prev {
            let after_space = p == ' ' && c != ' ';
            let ideographic = (hangul(c) || hangul(p)) && c != ' ' && p != ' ' && !closing(c) && !opening(p);
            if after_space || ideographic {
                pieces.push(&text[start..i]);
                start = i;
            }
        }
        prev = Some(c);
    }
    pieces.push(&text[start..]);
    pieces
}

#[cfg(test)]
mod tests {
    use super::pieces;

    #[test]
    fn breaks_like_wpf() {
        assert_eq!(pieces("창을 열면"), ["창", "을 ", "열", "면"]);
        assert_eq!(pieces("IRON이 (GPU) 1초."), ["IRON", "이 ", "(GPU) ", "1", "초."]);
        assert_eq!(pieces("a b"), ["a ", "b"]);
    }
}
