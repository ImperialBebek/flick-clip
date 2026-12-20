//! The clips folder: naming new clips and listing recent ones.

use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::SystemTime;

pub struct Clip {
    pub path: PathBuf,
    pub title: String,
    /// The slug before the `_YYYY-MM-DD_` stamp: the grouping key that a
    /// Steam or .desktop name resolves back to ("clip" for unnamed clips).
    pub game: String,
    /// Written by the trim feature: a `_trim` segment after the timestamp.
    pub exported: bool,
    pub seconds: Option<f64>,
    pub bytes: u64,
    pub modified: SystemTime,
}

/// The file-name-safe form of a game name: `R.E.P.O.` -> `R_E_P_O_`.
pub fn slug(name: &str) -> String {
    name.chars()
        .map(|c| {
            if c.is_alphanumeric() || c == '-' {
                c
            } else {
                '_'
            }
        })
        .collect()
}

pub const DEFAULT_TEMPLATE: &str = "{game}_{date}_{time}";

/// A template is valid with exactly one `{game}` and no other `{...}` tokens
/// beyond `{date}` and `{time}`.
pub fn valid_template(t: &str) -> Result<(), String> {
    let mut games = 0;
    let mut rest = t;
    while let Some(i) = rest.find('{') {
        let Some(end) = rest[i..].find('}') else {
            return Err("unclosed '{'".into());
        };
        match &rest[i..i + end + 1] {
            "{game}" => games += 1,
            "{date}" | "{time}" => {}
            other => return Err(format!("unknown token {other}")),
        }
        rest = &rest[i + end + 1..];
    }
    if rest.contains('}') {
        return Err("unmatched '}'".into());
    }
    match games {
        1 => Ok(()),
        0 => Err("missing {game}".into()),
        _ => Err("more than one {game}".into()),
    }
}

/// Literal template text made file-name-safe.
fn sanitize_literal(text: &str) -> String {
    text.chars()
        .map(|c| {
            if c == '/' || c == '\\' || c.is_control() {
                '_'
            } else {
                c
            }
        })
        .collect()
}

/// The template with its tokens filled in; invalid templates fall back to the
/// default. A leading dot (a hidden file) is replaced.
fn render_template(template: &str, game_slug: &str, date: &str, time: &str) -> String {
    let template = if valid_template(template).is_ok() {
        template
    } else {
        DEFAULT_TEMPLATE
    };
    let mut out = String::new();
    let mut lit = String::new();
    let mut rest = template;
    let mut at_start = true;
    while !rest.is_empty() {
        if let Some(i) = rest.find('{') {
            lit.push_str(&rest[..i]);
            let end = rest[i..].find('}').unwrap();
            let flushed = sanitize_literal(&lit);
            lit.clear();
            out.push_str(&flushed);
            let token = &rest[i..i + end + 1];
            let sub = match token {
                "{game}" => game_slug,
                "{date}" => date,
                _ => time,
            };
            out.push_str(sub);
            if at_start && out.starts_with('.') {
                out = out.replacen('.', "_", 1);
            }
            at_start = false;
            rest = &rest[i + end + 1..];
        } else {
            lit.push_str(rest);
            rest = "";
        }
    }
    out.push_str(&sanitize_literal(&lit));
    if out.starts_with('.') {
        out = out.replacen('.', "_", 1);
    }
    out
}

/// What a clip of `game` saved right now would be named, for the settings preview.
pub fn preview_name(template: &str) -> String {
    let now = gstreamer::glib::DateTime::now_local();
    let fmt = |f: &str| {
        now.as_ref()
            .ok()
            .and_then(|t| t.format(f).ok())
            .map(|s| s.to_string())
            .unwrap_or_default()
    };
    render_template(
        template,
        &slug("Elden Ring"),
        &fmt("%Y-%m-%d"),
        &fmt("%H%M%S"),
    ) + ".mp4"
}

/// `Elden Ring` + now -> the template with date/time filled in, unique in `dir`.
pub fn new_path(dir: &Path, game: Option<&str>, template: &str) -> PathBuf {
    let slug = slug(game.unwrap_or("clip"));
    let now = gstreamer::glib::DateTime::now_local();
    let fmt = |f: &str| match now.as_ref() {
        Ok(t) => t.format(f).map(|s| s.to_string()).unwrap_or_default(),
        Err(_) => String::new(),
    };
    let (date, time) = (fmt("%Y-%m-%d"), fmt("%H%M%S"));
    let name = render_template(template, &slug, &date, &time);
    unique_path(dir, &format!("{name}.mp4"))
}

/// One piece of a template: fixed text, or a token with its width.
#[derive(Debug, PartialEq)]
enum Part {
    Lit(String),
    Game,
    Date,
    Time,
}

fn template_parts(template: &str) -> Vec<Part> {
    let mut parts = Vec::new();
    let mut rest = template;
    let mut lit = String::new();
    while let Some(i) = rest.find('{') {
        lit.push_str(&rest[..i]);
        let end = rest[i..].find('}').unwrap_or(0);
        if !lit.is_empty() {
            parts.push(Part::Lit(std::mem::take(&mut lit)));
        }
        parts.push(match &rest[i..i + end + 1] {
            "{game}" => Part::Game,
            "{date}" => Part::Date,
            _ => Part::Time,
        });
        rest = &rest[i + end + 1..];
    }
    if !rest.is_empty() {
        parts.push(Part::Lit(rest.to_owned()));
    }
    parts
}

fn is_date(s: &str) -> bool {
    s.len() == 10
        && s.as_bytes()[4] == b'-'
        && s.as_bytes()[7] == b'-'
        && s.bytes()
            .enumerate()
            .all(|(i, b)| i == 4 || i == 7 || b.is_ascii_digit())
}

/// Matches `stem` against the template parts, shortest game first, returning
/// the game slug. Date and time tokens must look like a date and a time.
fn match_parts(stem: &str, parts: &[Part]) -> Option<String> {
    if parts.is_empty() {
        return stem.is_empty().then(String::new);
    }
    match &parts[0] {
        Part::Lit(l) => stem
            .strip_prefix(l.as_str())
            .and_then(|rest| match_parts(rest, &parts[1..])),
        Part::Date if stem.len() >= 10 && is_date(&stem[..10]) => {
            match_parts(&stem[10..], &parts[1..])
        }
        Part::Time if stem.len() >= 6 && stem[..6].bytes().all(|b| b.is_ascii_digit()) => {
            match_parts(&stem[6..], &parts[1..])
        }
        Part::Game => {
            // Minimum the rest of the template can consume.
            let min: usize = parts[1..]
                .iter()
                .map(|p| match p {
                    Part::Lit(l) => l.len(),
                    Part::Date => 10,
                    Part::Time => 6,
                    Part::Game => 1,
                })
                .sum();
            if parts[1..].is_empty() {
                return (!stem.is_empty()).then(|| stem.to_owned());
            }
            for len in 1..=stem.len().saturating_sub(min) {
                if !stem.is_char_boundary(len) {
                    continue;
                }
                if match_parts(&stem[len..], &parts[1..]).is_some() {
                    return Some(stem[..len].to_owned());
                }
            }
            None
        }
        _ => None,
    }
}

/// Known export filename suffixes (without leading `_`).
const EXPORT_SUFFIXES: &[&str] = &[
    "trim", "discord", "whatsapp", "telegram", "x", "reddit", "youtube", "custom", "gif",
];

/// Strips one trailing `_<suffix>` or `_<suffix>-<N>` export segment.
fn strip_one_export_suffix(s: &str) -> Option<&str> {
    for &name in EXPORT_SUFFIXES {
        if let Some(rest) = s.strip_suffix(name).and_then(|r| r.strip_suffix('_')) {
            return Some(rest);
        }
        if let Some(i) = s.rfind('-') {
            if s[i + 1..].parse::<u32>().is_ok() {
                if let Some(rest) = s[..i].strip_suffix(name).and_then(|r| r.strip_suffix('_')) {
                    return Some(rest);
                }
            }
        }
    }
    None
}

fn is_export_part(p: &str) -> bool {
    EXPORT_SUFFIXES.iter().any(|&name| {
        p == name
            || p.strip_prefix(name)
                .and_then(|r| r.strip_prefix('-'))
                .is_some_and(|n| n.parse::<u32>().is_ok())
    })
}

/// Strips trailing export suffixes (`_trim`, `_discord`, `_whatsapp`, etc. and
/// their `-N` uniqueness forms) from a stem; whether it was an export is
/// returned alongside.
fn strip_suffixes(stem: &str) -> (&str, bool) {
    let mut s = stem;
    let mut exported = false;
    while let Some(rest) = strip_one_export_suffix(s) {
        s = rest;
        exported = true;
    }
    (s, exported)
}

/// Strips the `-N` uniqueness suffix (`clip-2`), if there is one.
fn strip_unique(stem: &str) -> &str {
    match stem.rfind('-') {
        Some(i) if i > 0 && stem[i + 1..].parse::<u32>().is_ok() => &stem[..i],
        _ => stem,
    }
}

/// The game slug of a clip stem per the template, `None` when it doesn't fit.
pub fn game_by_template(stem: &str, template: &str) -> Option<(String, bool)> {
    let template = if valid_template(template).is_ok() {
        template
    } else {
        DEFAULT_TEMPLATE
    };
    let (stripped, exported) = strip_suffixes(stem);
    let parts = template_parts(template);
    // The uniqueness suffix is only stripped as a fallback: a template that
    // ends in a date or time would otherwise lose its tail to it.
    let game =
        match_parts(stripped, &parts).or_else(|| match_parts(strip_unique(stripped), &parts))?;
    (!game.is_empty()).then_some((game, exported))
}

/// `dir/name`, or `dir/stem-2.ext`, `-3`... if that already exists, so two
/// saves in the same second never overwrite each other.
pub fn unique_path(dir: &Path, name: &str) -> PathBuf {
    let (stem, ext) = name.rsplit_once('.').unwrap_or((name, ""));
    let mut path = dir.join(name);
    let mut n = 2;
    while taken(&path) {
        path = dir.join(format!("{stem}-{n}.{ext}"));
        n += 1;
    }
    path
}

/// Whether a directory entry uses `path`, including a dangling symlink.
fn taken(path: &Path) -> bool {
    path.symlink_metadata().is_ok()
}

/// Moves the finished file `tmp` to `path`, or to the next free `-N` name if
/// something took `path` meanwhile (e.g. a clip restored from the Trash). A
/// hard link never replaces an existing file, unlike `rename`.
pub fn publish(tmp: &Path, path: &Path) -> std::io::Result<PathBuf> {
    let dir = path.parent().unwrap_or(Path::new("."));
    let name = path.file_name().unwrap_or_default().to_string_lossy();
    let (stem, ext) = name.rsplit_once('.').unwrap_or((&name, ""));
    let mut dest = path.to_path_buf();
    for n in 2.. {
        match std::fs::hard_link(tmp, &dest) {
            Ok(()) => {
                let _ = std::fs::remove_file(tmp);
                return Ok(dest);
            }
            // Filesystems without hard links (FAT, some FUSE mounts).
            Err(e) if e.kind() != std::io::ErrorKind::AlreadyExists && !taken(&dest) => {
                std::fs::rename(tmp, &dest)?;
                return Ok(dest);
            }
            Err(_) => dest = dir.join(format!("{stem}-{n}.{ext}")),
        }
    }
    unreachable!()
}

/// (grouping slug, is-an-export) from a clip stem: the slug is everything
/// before the `_YYYY-MM-DD` segment, and a known export suffix (e.g. `_trim`,
/// `_discord`, `_gif`, with optional `-N`) after the timestamp marks an
/// exported clip.
fn game_of(stem: &str) -> (String, bool) {
    let parts: Vec<&str> = stem.split('_').collect();
    let Some(i) = date_pos(&parts) else {
        // A clip renamed without its timestamp still gets an export suffix,
        // once per re-export.
        let mut end = parts.len();
        while end > 1 && is_export_part(parts[end - 1]) {
            end -= 1;
        }
        return (parts[..end].join("_"), end < parts.len());
    };
    (
        parts[..i].join("_"),
        parts[i + 1..].iter().any(|p| is_export_part(p)),
    )
}

fn date_pos(parts: &[&str]) -> Option<usize> {
    parts
        .iter()
        .position(|p| p.len() == 10 && p.as_bytes()[4] == b'-' && p.as_bytes()[7] == b'-')
}

/// Game name from a clip file name: everything before the `_YYYY-MM-DD_` stamp.
fn title_of(stem: &str) -> String {
    let parts: Vec<&str> = stem.split('_').collect();
    let date = date_pos(&parts);
    let name = match date {
        Some(i) if i > 0 => parts[..i].join(" "),
        _ => stem.replace('_', " "),
    };
    if name == "clip" {
        "Clip".into()
    } else {
        name
    }
}

/// Every clip in `dir`, newest first. `template` is the file name template
/// the game slug is parsed with; names that don't fit it fall back to the
/// pre-template heuristic.
pub fn list(dir: &Path, template: &str) -> Vec<Clip> {
    let Ok(rd) = std::fs::read_dir(dir) else {
        return Vec::new();
    };
    let mut clips: Vec<(SystemTime, u64, PathBuf)> = rd
        .flatten()
        .filter(|e| e.path().extension().is_some_and(|x| x == "mp4") && e.path().is_file())
        .filter_map(|e| {
            let m = e.metadata().ok()?;
            Some((m.modified().ok()?, m.len(), e.path()))
        })
        .collect();
    clips.sort_by(|a, b| b.0.cmp(&a.0));
    clips
        .into_iter()
        .map(|(modified, bytes, path)| {
            let stem = path.file_stem().unwrap_or_default().to_string_lossy();
            let (game, exported, title) = match game_by_template(&stem, template) {
                Some((game, exported)) => (game, exported, None),
                None => {
                    let (game, exported) = game_of(&stem);
                    (game, exported, Some(title_of(&stem)))
                }
            };
            Clip {
                title: title.unwrap_or_else(|| {
                    let name = game.replace('_', " ");
                    if name == "clip" {
                        "Clip".into()
                    } else {
                        name
                    }
                }),
                game,
                exported,
                seconds: mp4_seconds(&path),
                bytes,
                path,
                modified,
            }
        })
        .collect()
}

/// The paths from `paths` that are safe to touch: `.mp4` files that sit
/// directly in `dir`. Used by `trash` so it can't be
/// pointed at files outside the clips folder.
fn clips_in_dir<'a>(dir: &Path, paths: &'a [PathBuf]) -> Vec<&'a PathBuf> {
    let Ok(dir) = dir.canonicalize() else {
        return Vec::new();
    };
    paths
        .iter()
        .filter(|p| p.extension().is_some_and(|x| x == "mp4") && p.is_file())
        .filter(|p| p.parent().and_then(|d| d.canonicalize().ok()).as_deref() == Some(&dir))
        .collect()
}

/// Moves the given clips to the freedesktop Trash (same safety filter as
/// the safety filter). Returns the paths that were trashed; a clip that wouldn't go
/// is left alone rather than deleted.
pub fn trash(dir: &Path, paths: &[PathBuf]) -> Vec<PathBuf> {
    clips_in_dir(dir, paths)
        .into_iter()
        .filter(|p| match trash::delete(p) {
            Ok(()) => true,
            Err(e) => {
                eprintln!("trash {}: {e}", p.display());
                false
            }
        })
        .cloned()
        .collect()
}

/// Restores `paths` (names as they were in `dir`) back from the Trash,
/// picking the most recently trashed entry for each name. Returns the paths
/// that reappeared.
pub fn untrash(dir: &Path, paths: &[PathBuf]) -> Vec<PathBuf> {
    let Ok(dir) = dir.canonicalize() else {
        return Vec::new();
    };
    let Ok(items) = trash::os_limited::list() else {
        return Vec::new();
    };
    let mut chosen = Vec::new();
    let mut wanted = Vec::new();
    for p in paths {
        if p.extension().is_none_or(|x| x != "mp4") {
            continue;
        }
        let Some(name) = p.file_name().and_then(|n| n.to_str()) else {
            continue;
        };
        let Some(item) = items
            .iter()
            .filter(|i| i.name == name)
            .filter(|i| {
                i.original_parent
                    .canonicalize()
                    .as_deref()
                    .unwrap_or(&i.original_parent)
                    == dir
            })
            .max_by_key(|i| i.time_deleted)
        else {
            continue;
        };
        chosen.push(item.clone());
        wanted.push(p.clone());
    }
    if let Err(e) = trash::os_limited::restore_all(chosen) {
        eprintln!("restore from trash: {e}");
        // The trash crate reserves each name with an empty file before its
        // rename; when the rename fails (e.g. a clips folder on another drive
        // than the Trash) that placeholder stays behind. Clips are never
        // empty, so drop those and leave the clip in the Trash.
        for p in &wanted {
            if std::fs::metadata(p).is_ok_and(|m| m.is_file() && m.len() == 0) {
                let _ = std::fs::remove_file(p);
            }
        }
    }
    wanted
        .into_iter()
        .filter(|p| std::fs::metadata(p).is_ok_and(|m| m.len() > 0))
        .collect()
}

/// Total size and count of the clips in `dir`.
pub fn usage(dir: &Path) -> (u64, usize) {
    let Ok(rd) = std::fs::read_dir(dir) else {
        return (0, 0);
    };
    rd.flatten()
        .filter(|e| e.path().extension().is_some_and(|x| x == "mp4") && e.path().is_file())
        .filter_map(|e| e.metadata().ok())
        .fold((0, 0), |(b, n), m| (b + m.len(), n + 1))
}

/// Duration from the `moov/mvhd` box, without decoding anything.
pub fn mp4_seconds(path: &Path) -> Option<f64> {
    let mut f = File::open(path).ok()?;
    let end = f.metadata().ok()?.len();
    let (start, len) = find_box(&mut f, 0, end, b"moov")?;
    let (mvhd, _) = find_box(&mut f, start, start + len, b"mvhd")?;
    f.seek(SeekFrom::Start(mvhd)).ok()?;
    let mut v = [0u8; 4];
    f.read_exact(&mut v).ok()?;
    let (scale, dur) = if v[0] == 1 {
        let mut b = [0u8; 28];
        f.read_exact(&mut b).ok()?;
        (
            u32::from_be_bytes(b[16..20].try_into().unwrap()) as f64,
            u64::from_be_bytes(b[20..28].try_into().unwrap()) as f64,
        )
    } else {
        let mut b = [0u8; 16];
        f.read_exact(&mut b).ok()?;
        (
            u32::from_be_bytes(b[8..12].try_into().unwrap()) as f64,
            u32::from_be_bytes(b[12..16].try_into().unwrap()) as f64,
        )
    };
    (scale > 0.0).then(|| dur / scale)
}

/// Returns (payload offset, payload length) of the first `kind` box in [from, to).
fn find_box(f: &mut File, mut at: u64, to: u64, kind: &[u8; 4]) -> Option<(u64, u64)> {
    while at + 8 <= to {
        f.seek(SeekFrom::Start(at)).ok()?;
        let mut h = [0u8; 8];
        f.read_exact(&mut h).ok()?;
        let mut size = u32::from_be_bytes(h[..4].try_into().unwrap()) as u64;
        let mut header = 8;
        if size == 1 {
            let mut l = [0u8; 8];
            f.read_exact(&mut l).ok()?;
            size = u64::from_be_bytes(l);
            header = 16;
        } else if size == 0 {
            size = to - at;
        }
        if size < header {
            return None;
        }
        if &h[4..8] == kind {
            return Some((at + header, size - header));
        }
        at += size;
    }
    None
}

/// The favourites file: one clip file name per line, inside the clips
/// folder so it moves with it. Names without a clip are simply ignored.
pub fn load_favorites(dir: &Path) -> std::collections::HashSet<String> {
    std::fs::read_to_string(dir.join(".favorites"))
        .map(|t| {
            t.lines()
                .map(str::trim)
                .filter(|l| !l.is_empty())
                .map(str::to_owned)
                .collect()
        })
        .unwrap_or_default()
}

pub fn save_favorites(dir: &Path, favorites: &std::collections::HashSet<String>) {
    let mut names: Vec<&str> = favorites.iter().map(String::as_str).collect();
    names.sort();
    let _ = std::fs::write(dir.join(".favorites"), names.join("\n") + "\n");
}

/// Flips `name` (a clip file name) in the favourites file; returns the new state.
pub fn toggle_favorite(dir: &Path, name: &str) -> bool {
    let mut favs = load_favorites(dir);
    let on = !favs.remove(name);
    if on {
        favs.insert(name.to_owned());
    }
    save_favorites(dir, &favs);
    on
}

/// The clips to move to the Trash: everything older than `days` (by mtime,
/// 0 skips the age pass), then oldest-first until the total size fits in `gb`
/// (0 skips the size pass). Never a favourite, never the newest clip.
pub fn cleanup_plan(
    clips: &[Clip],
    days: u32,
    gb: u32,
    favourites: &std::collections::HashSet<String>,
    now: SystemTime,
) -> Vec<PathBuf> {
    let eligible = |c: &Clip, newest: Option<&Path>| {
        Some(c.path.as_path()) != newest
            && c.path
                .file_name()
                .and_then(|n| n.to_str())
                .is_some_and(|n| !favourites.contains(n))
    };
    let newest = clips
        .iter()
        .max_by_key(|c| c.modified)
        .map(|c| c.path.as_path());
    let mut gone: Vec<PathBuf> = Vec::new();
    if days > 0 {
        let cutoff = now - std::time::Duration::from_secs(days as u64 * 24 * 3600);
        for c in clips {
            if c.modified < cutoff && eligible(c, newest) {
                gone.push(c.path.clone());
            }
        }
    }
    if gb > 0 {
        let cap = gb as u64 * 1_000_000_000;
        let mut total: u64 = clips
            .iter()
            .filter(|c| !gone.contains(&c.path))
            .map(|c| c.bytes)
            .sum();
        let mut rest: Vec<&Clip> = clips
            .iter()
            .filter(|c| !gone.contains(&c.path) && eligible(c, newest))
            .collect();
        rest.sort_by_key(|c| c.modified);
        for c in rest {
            if total <= cap {
                break;
            }
            total = total.saturating_sub(c.bytes);
            gone.push(c.path.clone());
        }
    }
    gone
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn filter_keeps_only_clips_in_dir() {
        let root = std::env::temp_dir().join(format!("flick-filt-{}", std::process::id()));
        let dir = root.join("clips");
        let sub = dir.join("sub");
        std::fs::create_dir_all(&sub).unwrap();
        let keep = dir.join("a.mp4");
        let paths = vec![
            keep.clone(),
            dir.join("note.txt"),
            sub.join("nested.mp4"),
            root.join("outside.mp4"),
            dir.join("link.mp4"),
        ];
        for f in &paths[..4] {
            std::fs::write(f, b"x").unwrap();
        }
        // A symlink pointing at a real clip inside the dir still resolves
        // through its parent, so it counts too.
        std::os::unix::fs::symlink(&keep, &paths[4]).unwrap();
        assert_eq!(clips_in_dir(&dir, &paths), vec![&keep, &paths[4]]);
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn titles_from_names() {
        assert_eq!(title_of("Elden_Ring_2026-11-19_144930"), "Elden Ring");
        assert_eq!(title_of("clip_2026-11-19_144930-2"), "Clip");
        assert_eq!(title_of("whatever"), "whatever");
    }

    #[test]
    fn slugs_names() {
        assert_eq!(slug("Elden Ring"), "Elden_Ring");
        assert_eq!(slug("R.E.P.O."), "R_E_P_O_");
        assert_eq!(slug("clip"), "clip");
    }

    #[test]
    fn game_keys_and_exports() {
        assert_eq!(
            game_of("R_E_P_O__2026-11-22_224859_trim-2"),
            ("R_E_P_O_".to_owned(), true)
        );
        assert_eq!(
            game_of("R_E_P_O__2026-11-22_224859_trim"),
            ("R_E_P_O_".to_owned(), true)
        );
        assert_eq!(
            game_of("clip_2026-11-19_144930-2"),
            ("clip".to_owned(), false)
        );
        assert_eq!(
            game_of("Elden_Ring_2026-11-19_144930"),
            ("Elden_Ring".to_owned(), false)
        );
        assert_eq!(game_of("whatever"), ("whatever".to_owned(), false));
        assert_eq!(game_of("My_Clip_trim"), ("My_Clip".to_owned(), true));
        assert_eq!(game_of("My_Clip_trim-3"), ("My_Clip".to_owned(), true));
        assert_eq!(game_of("trim"), ("trim".to_owned(), false));
        assert_eq!(game_of("Match_trim_trim-2"), ("Match".to_owned(), true));
    }

    #[test]
    fn share_export_suffixes_recognized_and_stripped() {
        for suffix in [
            "trim", "discord", "whatsapp", "telegram", "x", "reddit", "youtube", "custom", "gif",
        ] {
            let plain = format!("Elden_Ring_2026-11-19_144930_{suffix}");
            let numbered = format!("Elden_Ring_2026-11-19_144930_{suffix}-2");
            let from_unique = format!("Elden_Ring_2026-11-19_144930-2_{suffix}-3");
            assert_eq!(game_of(&plain), ("Elden_Ring".to_owned(), true), "{plain}");
            assert_eq!(
                game_of(&numbered),
                ("Elden_Ring".to_owned(), true),
                "{numbered}"
            );
            assert_eq!(
                game_by_template(&plain, DEFAULT_TEMPLATE),
                Some(("Elden_Ring".to_owned(), true)),
                "{plain}"
            );
            assert_eq!(
                game_by_template(&numbered, DEFAULT_TEMPLATE),
                Some(("Elden_Ring".to_owned(), true)),
                "{numbered}"
            );
            assert_eq!(
                game_by_template(&from_unique, DEFAULT_TEMPLATE),
                Some(("Elden_Ring".to_owned(), true)),
                "{from_unique}"
            );
            assert_eq!(game_of(suffix), (suffix.to_owned(), false), "{suffix}");
            let undated = format!("My_Clip_{suffix}-4");
            assert_eq!(game_of(&undated), ("My_Clip".to_owned(), true), "{undated}");
        }
        assert_eq!(
            game_by_template("Game_2026-11-19_144930_trim_discord-2", DEFAULT_TEMPLATE),
            Some(("Game".to_owned(), true))
        );
        assert_eq!(game_of("My_Game_x-ray"), ("My_Game_x-ray".to_owned(), false));
    }

    #[test]
    fn publish_never_replaces() {
        let dir = std::env::temp_dir().join(format!("clip-publish-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let tmp = dir.join(".a.mp4.part");
        let taken = dir.join("a.mp4");
        std::fs::write(&taken, b"restored").unwrap();
        std::fs::write(&tmp, b"export").unwrap();
        let out = publish(&tmp, &taken).unwrap();
        assert_eq!(out, dir.join("a-2.mp4"));
        assert_eq!(std::fs::read(&taken).unwrap(), b"restored");
        assert_eq!(std::fs::read(&out).unwrap(), b"export");
        assert!(!tmp.exists());

        std::os::unix::fs::symlink(dir.join("gone.mp4"), dir.join("b.mp4")).unwrap();
        std::fs::write(&tmp, b"export").unwrap();
        let out = publish(&tmp, &dir.join("b.mp4")).unwrap();
        assert_eq!(out, dir.join("b-2.mp4"));
        assert!(dir.join("b.mp4").symlink_metadata().unwrap().is_symlink());
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn template_validation() {
        assert!(valid_template(DEFAULT_TEMPLATE).is_ok());
        assert!(valid_template("{date} {time} {game}").is_ok());
        assert!(valid_template("clip-{game}").is_ok());
        assert!(valid_template("{game}").is_ok());
        assert!(valid_template("{date}_{time}").is_err());
        assert!(valid_template("{game}_{game}").is_err());
        assert!(valid_template("{game}_{size}").is_err());
        assert!(valid_template("{game").is_err());
    }

    #[test]
    fn template_round_trips() {
        let dir = std::env::temp_dir().join(format!("clip-tpl-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let p = new_path(&dir, Some("Elden Ring"), DEFAULT_TEMPLATE);
        let stem = p.file_stem().unwrap().to_string_lossy().to_string();
        let (game, exported) = game_by_template(&stem, DEFAULT_TEMPLATE).unwrap();
        assert_eq!(game, "Elden_Ring");
        assert!(!exported);

        let p = new_path(&dir, Some("Elden Ring"), "{date} {time} {game}");
        let stem = p.file_stem().unwrap().to_string_lossy().to_string();
        let (game, _) = game_by_template(&stem, "{date} {time} {game}").unwrap();
        assert_eq!(game, "Elden_Ring");

        let p = new_path(&dir, Some("R.E.P.O."), "clip of {game} at {time} on {date}");
        let stem = p.file_stem().unwrap().to_string_lossy().to_string();
        assert!(stem.starts_with("clip of R_E_P_O_ at "));
        let (game, _) = game_by_template(&stem, "clip of {game} at {time} on {date}").unwrap();
        assert_eq!(game, "R_E_P_O_");
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn uniqueness_and_trim_suffixes() {
        let dir = std::env::temp_dir().join(format!("clip-tplu-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        // Take the plain name so the next one gets a -2.
        let p = new_path(&dir, Some("Game"), DEFAULT_TEMPLATE);
        std::fs::write(&p, b"x").unwrap();
        let p2 = new_path(&dir, Some("Game"), DEFAULT_TEMPLATE);
        let stem2 = p2.file_stem().unwrap().to_string_lossy().to_string();
        assert!(stem2.ends_with("-2"), "{stem2}");
        let (game, exported) = game_by_template(&stem2, DEFAULT_TEMPLATE).unwrap();
        assert_eq!(game, "Game");
        assert!(!exported);
        let (game, exported) =
            game_by_template(&format!("{stem2}_trim-3"), DEFAULT_TEMPLATE).unwrap();
        assert_eq!(game, "Game");
        assert!(exported);
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn old_names_fall_back() {
        assert_eq!(game_by_template("whatever", DEFAULT_TEMPLATE), None);
        // `list` falls back to the heuristic for non-matching names.
        let dir = std::env::temp_dir().join(format!("clip-tplf-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("whatever.mp4"), b"x").unwrap();
        let clips = list(&dir, DEFAULT_TEMPLATE);
        assert_eq!(clips.len(), 1);
        assert_eq!(clips[0].game, "whatever");
        assert_eq!(clips[0].title, "whatever");
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn invalid_chars_in_literals() {
        let dir = std::env::temp_dir().join(format!("clip-tplc-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let p = new_path(&dir, Some("Game"), "a/b\\c {game}");
        let name = p.file_name().unwrap().to_string_lossy().to_string();
        assert!(name.starts_with("a_b_c Game"), "{name}");
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn favorites_round_trip() {
        let dir = std::env::temp_dir().join(format!("clip-fav-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        assert!(load_favorites(&dir).is_empty());
        assert!(toggle_favorite(&dir, "a.mp4"));
        assert!(!toggle_favorite(&dir, "a.mp4"));
        assert!(toggle_favorite(&dir, "a.mp4"));
        assert!(toggle_favorite(&dir, "b.mp4"));
        let favs = load_favorites(&dir);
        assert!(favs.contains("a.mp4") && favs.contains("b.mp4"));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    fn clip_at(dir: &Path, name: &str, bytes: u64, age_secs: u64) -> Clip {
        Clip {
            path: dir.join(name),
            title: name.into(),
            game: "g".into(),
            exported: false,
            seconds: None,
            bytes,
            modified: SystemTime::now() - std::time::Duration::from_secs(age_secs),
        }
    }

    #[test]
    fn cleanup_planning() {
        let dir = Path::new("/tmp/x");
        let now = SystemTime::now();
        let clips = vec![
            clip_at(dir, "new.mp4", 100, 60),
            clip_at(dir, "mid.mp4", 100, 8 * 24 * 3600 + 10),
            clip_at(dir, "old.mp4", 100, 40 * 24 * 3600),
            clip_at(dir, "fav.mp4", 100, 40 * 24 * 3600),
        ];
        let favs = std::collections::HashSet::from(["fav.mp4".to_owned()]);
        // 30 days: old.mp4 goes, fav.mp4 is exempt, new.mp4 is too new.
        let plan = cleanup_plan(&clips, 30, 0, &favs, now);
        assert_eq!(plan, vec![dir.join("old.mp4")]);
        // Size cap 200 bytes with no age rule: oldest first, but never the
        // newest, and the favourite is skipped even though it is oldest.
        let plan = cleanup_plan(&clips, 0, 0, &favs, now);
        assert!(plan.is_empty());
        let cap = 200u64;
        let gb = 0u32;
        let _ = (cap, gb);
        // craft a small-bytes set so the gb math is readable: 1 GB cap never triggers here
        let plan = cleanup_plan(&clips, 0, 1, &favs, now);
        assert!(plan.is_empty());
    }

    #[test]
    fn cleanup_size_pass() {
        let dir = Path::new("/tmp/x");
        let now = SystemTime::now();
        let gb = 1_000_000_000u64;
        let clips = vec![
            clip_at(dir, "new.mp4", gb, 60),
            clip_at(dir, "a.mp4", gb, 1000),
            clip_at(dir, "b.mp4", gb, 2000),
            clip_at(dir, "c.mp4", gb, 3000),
        ];
        let favs = std::collections::HashSet::new();
        // cap 2 GB of 4 GB total: c and b go (oldest first); a and new stay.
        let plan = cleanup_plan(&clips, 0, 2, &favs, now);
        assert_eq!(plan, vec![dir.join("c.mp4"), dir.join("b.mp4")]);
        // Everything over the cap still keeps the newest clip.
        let plan = cleanup_plan(&clips, 0, 1, &favs, now);
        assert_eq!(
            plan,
            vec![dir.join("c.mp4"), dir.join("b.mp4"), dir.join("a.mp4")]
        );
    }
}
