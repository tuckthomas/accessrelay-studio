//! English pack pronunciation and UI shorthand. Windows voices handle their own language.
use std::{
    collections::HashMap,
    fs::File,
    io::{BufRead, BufReader},
};
const SMALL: [&str; 20] = [
    "zero",
    "one",
    "two",
    "three",
    "four",
    "five",
    "six",
    "seven",
    "eight",
    "nine",
    "ten",
    "eleven",
    "twelve",
    "thirteen",
    "fourteen",
    "fifteen",
    "sixteen",
    "seventeen",
    "eighteen",
    "nineteen",
];
const TENS: [&str; 10] = [
    "", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety",
];
fn number(n: usize) -> String {
    let (prefix, rest) = match n {
        0..20 => return SMALL[n].to_string(),
        20..100 => (TENS[n / 10].to_string(), n % 10),
        100..1000 => (format!("{} hundred", SMALL[n / 100]), n % 100),
        _ => (format!("{} thousand", number(n / 1000)), n % 1000),
    };
    if rest == 0 {
        prefix
    } else {
        format!("{prefix} {}", number(rest))
    }
}
pub(super) fn normalize(input: &str) -> String {
    let text = input.replace('’', "'");
    let bytes = text.as_bytes();
    let mut index = 0;
    let mut result = String::with_capacity(264);
    while index < bytes.len() {
        let start = index;
        let c = bytes[index];
        index += 1;
        let previous_digit = start > 0 && bytes[start - 1].is_ascii_digit();
        let next_digit = bytes.get(index).is_some_and(u8::is_ascii_digit);
        let word = match c {
            b'.' if previous_digit && next_digit => "point".into(),
            b'.' | b',' | b'!' | b'?' => {
                if result
                    .as_bytes()
                    .last()
                    .is_some_and(u8::is_ascii_alphabetic)
                {
                    result.push(c as char);
                }
                continue;
            }
            b'0'..=b'9' => {
                while bytes.get(index).is_some_and(u8::is_ascii_digit) {
                    index += 1;
                }
                let digits = &text[start..index];
                if digits.len() > 6
                    || (digits.len() > 1 && c == b'0')
                    || (start > 1 && bytes[start - 1] == b'.' && bytes[start - 2].is_ascii_digit())
                {
                    digits
                        .bytes()
                        .map(|x| SMALL[(x - b'0') as usize])
                        .collect::<Vec<_>>()
                        .join(" ")
                } else {
                    number(digits.parse().unwrap())
                }
            }
            b'%' => "percent".into(),
            b'&' => "and".into(),
            b'+' => "plus".into(),
            b'-' if next_digit && (start == 0 || !bytes[start - 1].is_ascii_alphanumeric()) => {
                "minus".into()
            }
            _ if c.is_ascii_alphabetic() => {
                while bytes.get(index).is_some_and(u8::is_ascii_alphabetic) {
                    index += 1;
                }
                if bytes.get(index) == Some(&b'\'')
                    && bytes.get(index + 1).is_some_and(u8::is_ascii_alphabetic)
                {
                    index += 1;
                    while bytes.get(index).is_some_and(u8::is_ascii_alphabetic) {
                        index += 1;
                    }
                }
                let word = &text[start..index];
                match word.to_ascii_lowercase().as_str() {
                    "accessrelay" => "Access Relay",
                    "xbox" => "X Box",
                    "gamepad" => "game pad",
                    "webview" => "web view",
                    "f" => "F",
                    "ms" => "milliseconds",
                    "fps" => "frames per second",
                    "gpu" => "G P U",
                    "cpu" => "C P U",
                    "usb" => "U S B",
                    _ => word,
                }
                .to_string()
            }
            _ => continue,
        };
        if result.len() + word.len() > 260 {
            break;
        }
        if !result.is_empty() {
            result.push(' ');
        }
        result.push_str(&word);
    }
    if result
        .as_bytes()
        .last()
        .is_some_and(u8::is_ascii_alphabetic)
    {
        result.push('.');
    }
    result
}
pub(super) struct Dictionary(HashMap<String, String>);
impl Dictionary {
    pub fn open() -> Result<Self, String> {
        let file = File::open("English/lexicon-en-us.txt")
            .map_err(|_| "Narration pronunciation file is missing.")?;
        if file
            .metadata()
            .map_err(|_| "Invalid pronunciation file.")?
            .len()
            > 64 * 1024 * 1024
        {
            return Err("Pronunciation file too large.".into());
        }
        let mut words = HashMap::with_capacity(170000);
        for line in BufReader::new(file).lines().take(300000) {
            let line = line.map_err(|_| "Invalid pronunciation file.")?;
            if let Some((key, value)) = line.split_once(" || ")
                && !key.is_empty()
                && !key.contains(' ')
                && value.len() <= 1024
            {
                words.insert(key.to_ascii_lowercase(), value.replace(' ', ""));
            }
        }
        if !words.contains_key("settings") {
            return Err("Incorrect English pronunciation file.".into());
        }
        Ok(Self(words))
    }
    pub fn encode(&self, text: &str) -> Result<Vec<i32>, String> {
        let mut phones = Vec::with_capacity(396);
        for part in text.split_whitespace() {
            let word = part
                .trim_end_matches(['.', '!', '?', ','])
                .to_ascii_lowercase();
            let sound = if let Some(value) = self.0.get(&word) {
                value.clone()
            } else {
                let mut letters = Vec::new();
                for c in word.chars().filter(char::is_ascii_alphabetic) {
                    letters.push(
                        self.0
                            .get(&c.to_string())
                            .ok_or("Unknown letter pronunciation.")?
                            .as_str(),
                    );
                }
                letters.join(" ")
            };
            if phones.len() + sound.chars().count() > 390 {
                break;
            }
            if !phones.is_empty() {
                phones.push(32);
            }
            phones.extend(sound.chars().map(|c| c as i32));
            if word.len() < part.len() {
                phones.push(i32::from(*part.as_bytes().last().unwrap()));
            }
        }
        if phones.is_empty() {
            return Err("No words to pronounce.".into());
        }
        Ok(phones)
    }
}

#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn numbers_and_ui_terms_remain_pronounceable() {
        assert_eq!(
            normalize("Xbox: -2.05 ms, 60 FPS"),
            "X Box minus two point zero five milliseconds, sixty frames per second."
        );
        assert_eq!(
            normalize("GPU 001: 23%"),
            "G P U zero zero one twenty three percent."
        );
    }
}
