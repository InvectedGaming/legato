//! Name rules: display names (BEHAVIOUR.md 2), preset names (8) and Windows device names (API.md "Windows device names").
//! Lengths count UTF-16 code units, as the .NET implementation and Windows do.

use unicode_general_category::{get_general_category, GeneralCategory as G};
use unicode_normalization::UnicodeNormalization;

/// Maximum display-name length (`limits.nameMaxLength`).
pub const NAME_MAX: usize = 40;
/// Maximum Windows device name length (`deviceNames.nameMaxLength`).
pub const DEVICE_NAME_MAX: usize = 32;

/// Length in UTF-16 code units.
pub fn utf16_len(s: &str) -> usize {
    s.encode_utf16().count()
}

/// The first `max` UTF-16 code units of `s` (never splitting a surrogate pair).
pub fn utf16_prefix(s: &str, max: usize) -> &str {
    let mut units = 0;
    for (i, c) in s.char_indices() {
        units += c.len_utf16();
        if units > max {
            return &s[..i];
        }
    }
    s
}

/// .NET `char.IsControl` (category Cc).
pub fn has_control(s: &str) -> bool {
    s.chars().any(char::is_control)
}

/// A display name as stored: trimmed, cut to 40; empty or with a control character = the default.
pub fn normalize_display_name(default: &str, name: Option<&str>) -> String {
    let t = name.unwrap_or("").trim();
    if t.is_empty() || has_control(t) {
        return default.to_string();
    }
    if utf16_len(t) > NAME_MAX {
        utf16_prefix(t, NAME_MAX).trim_end().to_string()
    } else {
        t.to_string()
    }
}

/// Bidi controls, zero-width and other invisible code points (HelperProtocol.cs `IsInvisibleOrBidi`).
pub fn is_invisible_or_bidi(c: char) -> bool {
    matches!(c,
        '\u{00AD}' | '\u{034F}' | '\u{061C}' | '\u{115F}' | '\u{1160}' | '\u{17B4}' | '\u{17B5}' | '\u{3164}' | '\u{FEFF}' | '\u{FFA0}'
        | '\u{180B}'..='\u{180F}'
        | '\u{200B}'..='\u{200F}'
        | '\u{2028}'..='\u{202E}'
        | '\u{2060}'..='\u{206F}'
        | '\u{FE00}'..='\u{FE0F}')
}

const ALLOWED_PUNCTUATION: &str = "-_.,'&+!()[]#@~";

fn is_allowed(c: char) -> bool {
    if c == ' ' || ALLOWED_PUNCTUATION.contains(c) {
        return true;
    }
    matches!(
        get_general_category(c),
        G::UppercaseLetter
            | G::LowercaseLetter
            | G::TitlecaseLetter
            | G::ModifierLetter
            | G::OtherLetter
            | G::NonspacingMark
            | G::SpacingMark
            | G::DecimalNumber
            | G::LetterNumber
            | G::OtherNumber
    )
}

/// Windows device name rules: 1..32 UTF-16 units after trimming and NFC, letters, digits, single spaces and `-_.,'&+!()[]#@~`.
pub fn normalize_device_name(raw: Option<&str>) -> Result<String, String> {
    let Some(raw) = raw else { return Err("A name is required.".into()) };
    let t = raw.trim();
    for c in t.chars() {
        if c as u32 > 0xFFFF {
            // a surrogate pair in UTF-16: report the high surrogate like .NET
            let mut buf = [0u16; 2];
            c.encode_utf16(&mut buf);
            return Err(format!("The name must not contain 'U+{:04X}'.", buf[0]));
        }
        if is_invisible_or_bidi(c) {
            return Err(format!("The name must not contain invisible or bidirectional control characters (U+{:04X}).", c as u32));
        }
    }
    let t: String = t.nfc().collect();
    let len = utf16_len(&t);
    if len == 0 {
        return Err("The name is empty.".into());
    }
    if len > DEVICE_NAME_MAX {
        return Err(format!("The name must be at most {DEVICE_NAME_MAX} characters."));
    }
    let mut prev_space = false;
    for c in t.chars() {
        if !is_allowed(c) || is_invisible_or_bidi(c) {
            return Err(if c.is_control() {
                "The name must not contain control characters.".into()
            } else if get_general_category(c) == G::Format {
                format!("The name must not contain 'U+{:04X}'.", c as u32)
            } else {
                format!("The name must not contain '{c}'.")
            });
        }
        if c == ' ' && prev_space {
            return Err("The name must not contain repeated spaces.".into());
        }
        prev_space = c == ' ';
    }
    Ok(t)
}

fn map_confusable(c: char) -> char {
    match c {
        '\u{0410}' => 'A',
        '\u{0430}' => 'a',
        '\u{0412}' => 'B',
        '\u{0432}' => 'b',
        '\u{0415}' => 'E',
        '\u{0435}' => 'e',
        '\u{041A}' => 'K',
        '\u{043A}' => 'k',
        '\u{041C}' => 'M',
        '\u{043C}' => 'm',
        '\u{041D}' => 'H',
        '\u{043D}' => 'h',
        '\u{041E}' => 'O',
        '\u{043E}' => 'o',
        '\u{0420}' => 'P',
        '\u{0440}' => 'p',
        '\u{0421}' => 'C',
        '\u{0441}' => 'c',
        '\u{0422}' => 'T',
        '\u{0442}' => 't',
        '\u{0423}' => 'Y',
        '\u{0443}' => 'y',
        '\u{0425}' => 'X',
        '\u{0445}' => 'x',
        '\u{0406}' => 'I',
        '\u{0456}' => 'i',
        '\u{0408}' => 'J',
        '\u{0458}' => 'j',
        '\u{0405}' => 'S',
        '\u{0455}' => 's',
        '\u{0500}' => 'D',
        '\u{0501}' => 'd',
        '\u{04C0}' => 'l',
        '\u{04CF}' => 'l',
        '\u{051A}' => 'Q',
        '\u{051B}' => 'q',
        '\u{051C}' => 'W',
        '\u{051D}' => 'w',
        '\u{0417}' => '\u{0437}',
        '\u{0391}' => 'A',
        '\u{03B1}' => 'a',
        '\u{0392}' => 'B',
        '\u{0395}' => 'E',
        '\u{0396}' => 'Z',
        '\u{0397}' => 'H',
        '\u{0399}' => 'I',
        '\u{03B9}' => 'i',
        '\u{039A}' => 'K',
        '\u{03BA}' => 'k',
        '\u{039C}' => 'M',
        '\u{039D}' => 'N',
        '\u{03BD}' => 'v',
        '\u{039F}' => 'O',
        '\u{03BF}' => 'o',
        '\u{03A1}' => 'P',
        '\u{03C1}' => 'p',
        '\u{03A4}' => 'T',
        '\u{03C4}' => 't',
        '\u{03A5}' => 'Y',
        '\u{03C5}' => 'u',
        '\u{03A7}' => 'X',
        '\u{03C7}' => 'x',
        '\u{03F2}' => 'c',
        '\u{03F9}' => 'C',
        '\u{03F3}' => 'j',
        '\u{0131}' => 'i',
        '\u{01C0}' => 'l',
        '\u{0196}' => 'l',
        '\u{0269}' => 'i',
        '\u{0261}' => 'g',
        '\u{A4F2}' => 'l',
        _ => c,
    }
}

/// Look-alike skeleton for the reserved-label check.
pub fn skeleton(name: &str) -> String {
    let mut s = String::new();
    for c in name.trim().nfkd() {
        if matches!(get_general_category(c), G::NonspacingMark | G::SpacingMark | G::EnclosingMark) || is_invisible_or_bidi(c) {
            continue;
        }
        s.push(map_confusable(c).to_lowercase().next().unwrap_or(c));
    }
    if let Some((word, rest)) = label_word(&s) {
        let digits = rest.trim_start_matches(' ');
        if !digits.is_empty() && digits.chars().all(|c| c.is_ascii_digit() || matches!(c, 'o' | 'i' | 'l' | '\u{0437}')) {
            let spaces = &rest[..rest.len() - digits.len()];
            let mapped: String = digits
                .chars()
                .map(|c| match c {
                    'o' => '0',
                    'i' | 'l' => '1',
                    '\u{0437}' => '3',
                    c => c,
                })
                .collect();
            return format!("{word}{spaces}{mapped}");
        }
    }
    s
}

fn label_word(s: &str) -> Option<(&'static str, &str)> {
    ["line", "mic", "s/pdif"].into_iter().find_map(|w| s.strip_prefix(w).map(|rest| (w, rest)))
}

/// True for driver labels ("Line 3", "Mic 2", "S/PDIF 1") and names that look like them.
pub fn is_driver_label(name: &str) -> bool {
    let s = skeleton(name);
    match label_word(&s) {
        Some((_, rest)) => {
            let digits = rest.trim_start_matches(' ');
            !digits.is_empty() && digits.chars().all(|c| get_general_category(c) == G::DecimalNumber)
        }
        None => false,
    }
}

/// A preset name: trimmed, 1..40, no control characters.
pub fn check_preset_name(name: &str) -> Result<String, String> {
    let n = name.trim();
    if n.is_empty() {
        return Err("Preset name is required.".into());
    }
    if utf16_len(n) > crate::eq::PRESET_NAME_MAX {
        return Err(format!("Preset name must be at most {} characters.", crate::eq::PRESET_NAME_MAX));
    }
    if has_control(n) {
        return Err("Preset name must not contain control characters.".into());
    }
    Ok(n.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn display_names() {
        assert_eq!(normalize_display_name("Game", Some("  Padded  ")), "Padded");
        assert_eq!(normalize_display_name("Chat", Some("")), "Chat");
        assert_eq!(normalize_display_name("Aux", Some("Tab\there")), "Aux");
        assert_eq!(
            normalize_display_name("Media", Some("A display name that is far longer than forty characters")),
            "A display name that is far longer than f"
        );
    }

    #[test]
    fn device_names() {
        assert_eq!(normalize_device_name(Some(" Games ")).unwrap(), "Games");
        assert!(normalize_device_name(Some("a/b")).is_err());
        assert!(normalize_device_name(Some("   ")).is_err());
        assert!(normalize_device_name(Some(&"x".repeat(33))).is_err());
        assert!(normalize_device_name(Some("zero\u{200B}width")).is_err());
        assert!(normalize_device_name(Some("bidi\u{202E}evil")).is_err());
        assert!(normalize_device_name(Some("two  spaces")).is_err());
        assert!(normalize_device_name(Some("Stream Out")).is_ok());
        assert!(normalize_device_name(Some("Ünïcode (ok)")).is_ok());
    }

    #[test]
    fn driver_labels() {
        for n in ["Line 3", "line3", "LINE 12", "Mic 2", "S/PDIF 1", "Line O", "Lіne 3", "Line ３"] {
            assert!(is_driver_label(n), "{n}");
        }
        for n in ["Games", "Line", "Line 3a", "Online 3", "Mic check"] {
            assert!(!is_driver_label(n), "{n}");
        }
    }
}
