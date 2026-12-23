//! Process identity: what a process row really is (src/Iron.ProcessIdentity, pure part).
//!
//! The command-line parser, the redactor, the offline Korean role dictionary, the shared-host classifier and the composer,
//! with IRON's priorities and texts. Nothing here touches the system: the Windows reader (`identity_win`) passes what it
//! read through [`Facts`] and [`HostContext`]; demo rows go through [`compose_mock`] with no system call at all.

use std::collections::HashMap;
use std::sync::OnceLock;

use regex::{Captures, Regex};

// ---------- text helpers (UTF-16 lengths and ordinal comparisons, as .NET counts them) ----------

fn utf16_len(s: &str) -> usize {
    s.encode_utf16().count()
}

/// The first `max` UTF-16 units of `s` (never splitting a character).
fn utf16_prefix(s: &str, max: usize) -> &str {
    let mut units = 0;
    for (i, c) in s.char_indices() {
        units += c.len_utf16();
        if units > max {
            return &s[..i];
        }
    }
    s
}

/// `s` itself when it has at most `max` UTF-16 units, else its start and "…".
fn short(s: &str, max: usize) -> String {
    if utf16_len(s) <= max { s.to_string() } else { format!("{}…", utf16_prefix(s, max)) }
}

fn eq_ci(a: &str, b: &str) -> bool {
    a.to_lowercase() == b.to_lowercase()
}

fn ends_ci(s: &str, suffix: &str) -> bool {
    s.to_lowercase().ends_with(&suffix.to_lowercase())
}

fn contains_ci(s: &str, part: &str) -> bool {
    s.to_lowercase().contains(&part.to_lowercase())
}

/// String.CompareOrdinal: UTF-16 code units.
fn ordinal(a: &str, b: &str) -> std::cmp::Ordering {
    a.encode_utf16().cmp(b.encode_utf16())
}

fn trim_quotes(s: &str) -> &str {
    s.trim().trim_matches('"')
}

// ---------- command lines ----------

/// Splits a Windows command line like CommandLineToArgvW (and the MSVC runtime): spaces separate arguments outside quotes,
/// 2n backslashes + quote → n backslashes and a quote toggle, 2n+1 backslashes + quote → n backslashes and a literal quote,
/// "" inside quotes → a literal quote. The program name (first token) ends at the first unquoted space.
pub fn split(command_line: Option<&str>) -> Vec<String> {
    let mut result = Vec::new();
    let Some(s) = command_line.filter(|s| !s.trim().is_empty()) else {
        return result;
    };
    let s: Vec<char> = s.chars().collect();
    let mut i = 0;
    while i < s.len() && s[i].is_whitespace() {
        i += 1;
    }
    // program name: no backslash rules, quotes only group
    let mut first = String::new();
    let mut quoted = false;
    while i < s.len() {
        let c = s[i];
        if c == '"' {
            quoted = !quoted;
        } else if !quoted && (c == ' ' || c == '\t') {
            break;
        } else {
            first.push(c);
        }
        i += 1;
    }
    result.push(first);
    loop {
        while i < s.len() && (s[i] == ' ' || s[i] == '\t') {
            i += 1;
        }
        if i >= s.len() {
            break;
        }
        let mut arg = String::new();
        let mut in_quotes = false;
        while i < s.len() {
            let c = s[i];
            if c == '\\' {
                let mut n = 0;
                while i < s.len() && s[i] == '\\' {
                    n += 1;
                    i += 1;
                }
                if i < s.len() && s[i] == '"' {
                    arg.extend(std::iter::repeat_n('\\', n / 2));
                    if n % 2 == 1 {
                        arg.push('"');
                        i += 1;
                    }
                } else {
                    arg.extend(std::iter::repeat_n('\\', n));
                }
                continue;
            }
            if c == '"' {
                if in_quotes && i + 1 < s.len() && s[i + 1] == '"' {
                    arg.push('"');
                    i += 2;
                    continue;
                }
                in_quotes = !in_quotes;
                i += 1;
                continue;
            }
            if !in_quotes && (c == ' ' || c == '\t') {
                break;
            }
            arg.push(c);
            i += 1;
        }
        result.push(arg);
    }
    result
}

/// The raw text after the program name (cmd.exe /c takes the rest of the line as one command).
pub fn rest_after_program(command_line: &str) -> &str {
    let s = command_line.trim_start();
    let mut quoted = false;
    for (i, c) in s.char_indices() {
        if c == '"' {
            quoted = !quoted;
        } else if !quoted && (c == ' ' || c == '\t') {
            return s[i + 1..].trim_start();
        }
    }
    ""
}

/// Value of an option written as "--name=value", "-name value", "/name:value" or "/name value" (case-insensitive).
pub fn option<'a>(args: &'a [String], names: &[&str]) -> Option<&'a str> {
    for i in 1..args.len() {
        let a = &args[i];
        for name in names {
            if eq_ci(a, name) {
                return Some(args.get(i + 1).map_or("", |s| s.as_str()));
            }
            if a.len() > name.len() && a.is_char_boundary(name.len()) && eq_ci(&a[..name.len()], name) && matches!(a.as_bytes()[name.len()], b'=' | b':') {
                return Some(&a[name.len() + 1..]);
            }
        }
    }
    None
}

pub fn file_name(path: &str) -> &str {
    let p = trim_quotes(path);
    match p.rfind(['\\', '/']) {
        Some(cut) => &p[cut + 1..],
        None => p,
    }
}

/// Folder names of a path from the file upward (excluding drive and the file itself).
pub fn folders(path: &str) -> Vec<&str> {
    let parts: Vec<&str> = trim_quotes(path).split(['\\', '/']).filter(|p| !p.is_empty()).collect();
    let mut out = Vec::new();
    for i in (0..parts.len().saturating_sub(1)).rev() {
        if parts[i].ends_with(':') {
            break;
        }
        out.push(parts[i]);
    }
    out
}

fn dir_of(path: &str) -> &str {
    let p = trim_quotes(path);
    match p.rfind(['\\', '/']) {
        Some(cut) if cut > 0 => &p[..cut],
        _ => "",
    }
}

/// Path.GetExtension: from the last dot of the file name; empty when there is none or it ends the name.
fn extension(name: &str) -> &str {
    match name.rfind('.') {
        Some(i) if i + 1 < name.len() => &name[i..],
        _ => "",
    }
}

// ---------- redaction ----------

pub const REDACT_MAX: usize = 512;

struct Patterns {
    secret_option: Regex,
    secret_query: Regex,
    url_credential: Regex,
    opaque: Regex,
    profile: Regex,
}

fn patterns() -> &'static Patterns {
    static P: OnceLock<Patterns> = OnceLock::new();
    P.get_or_init(|| Patterns {
        secret_option: Regex::new(r#"(?i)((?:--?|/)(?:[a-z0-9_.-]*?)(?:password|passwd|pwd|passphrase|token|secret|api[-_]?key|apikey|access[-_]?key|auth|authorization|credential|cookie|session|private[-_]?key|key)(?:[a-z0-9_.-]*)\s*[=: ]\s*)("[^"]*"|'[^']*'|[^\s"']+)"#).unwrap(),
        secret_query: Regex::new(r#"(?i)\b(password|passwd|pwd|token|secret|api[-_]?key|apikey|access[-_]?token|sig|signature|auth|code)=([^&\s"']+)"#).unwrap(),
        url_credential: Regex::new(r#"(?i)\b([a-z][a-z0-9+.-]*://)[^/\s:@"']+:[^/\s@"']+@"#).unwrap(),
        opaque: Regex::new(r"\b(?:[A-Za-z0-9+/=_-]{40,}|[A-Fa-f0-9]{32,}|eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)\b").unwrap(),
        profile: Regex::new(r#"(?i)\b([a-z]:\\(?:users|documents and settings)\\)([^\\"\s]+)"#).unwrap(),
    })
}

fn redact_profile(s: &str) -> String {
    patterns()
        .profile
        .replace_all(s, |m: &Captures| if eq_ci(&m[2], "Public") { m[0].to_string() } else { "%USERPROFILE%".to_string() })
        .into_owned()
}

/// Removes what must not leave the machine or be kept: secrets in options (password, token, key ...), credentials in URLs,
/// long opaque strings and the user profile folder name. Used for every command line that is stored or shown.
pub fn redact(command_line: &str) -> String {
    if command_line.is_empty() {
        return String::new();
    }
    let p = patterns();
    let s = p.url_credential.replace_all(command_line, |m: &Captures| format!("{}***@", &m[1]));
    let s = p.secret_option.replace_all(&s, |m: &Captures| format!("{}***", &m[1]));
    let s = p.secret_query.replace_all(&s, |m: &Captures| format!("{}=***", &m[1]));
    let s = p.opaque.replace_all(&s, "***");
    let s = redact_profile(&s);
    if utf16_len(&s) > REDACT_MAX { format!("{}…", utf16_prefix(&s, REDACT_MAX)) } else { s }
}

// ---------- the role dictionary ----------

#[derive(Clone, Debug, PartialEq)]
pub struct RoleEntry {
    pub role: String,
    pub shared: bool,
    pub launcher: bool,
    pub shell_extension_surrogate: bool,
}

impl RoleEntry {
    /// The part before " — " ("Windows 서비스 호스트"), used as a name when nothing better is known.
    pub fn short_name(&self) -> &str {
        self.role.split(" — ").next().unwrap_or(&self.role)
    }
}

/// The offline Korean role dictionary (src/Iron.ProcessIdentity/Resources, the same file IRON embeds). Everything it says is
/// shown as inferred.
#[derive(Default)]
pub struct RoleDictionary {
    images: HashMap<String, RoleEntry>,
    clsid: HashMap<String, RoleEntry>,
    appid: HashMap<String, RoleEntry>,
    groups: HashMap<String, String>,
    webview_types: HashMap<String, String>,
}

impl RoleDictionary {
    pub fn get() -> &'static RoleDictionary {
        static D: OnceLock<RoleDictionary> = OnceLock::new();
        D.get_or_init(|| RoleDictionary::parse(include_str!("../../../src/Iron.ProcessIdentity/Resources/ProcessRoleDictionary.ko.json")).unwrap_or_default())
    }

    pub fn parse(json: &str) -> Result<RoleDictionary, String> {
        let root: serde_json::Value = serde_json::from_str(json).map_err(|e| e.to_string())?;
        let entry = |v: &serde_json::Value| -> Option<RoleEntry> {
            let flag = |k: &str| v.get(k).and_then(|x| x.as_bool()).unwrap_or(false);
            Some(RoleEntry {
                role: v.get("role")?.as_str()?.to_string(),
                shared: flag("shared"),
                launcher: flag("launcher"),
                shell_extension_surrogate: flag("shellExtensionSurrogate"),
            })
        };
        let object = |k: &str| root.get(k).and_then(|v| v.as_object()).ok_or(format!("{k} 없음"));
        let mut d = RoleDictionary::default();
        for (k, v) in object("images")? {
            d.images.insert(k.to_lowercase(), entry(v).ok_or(format!("images.{k}"))?);
        }
        for (k, v) in object("clsid")? {
            d.clsid.insert(parse_guid(k).ok_or(format!("clsid {k}"))?, entry(v).ok_or(format!("clsid.{k}"))?);
        }
        for (k, v) in object("appid")? {
            d.appid.insert(parse_guid(k).ok_or(format!("appid {k}"))?, entry(v).ok_or(format!("appid.{k}"))?);
        }
        for (k, v) in object("svchostGroups")? {
            d.groups.insert(k.to_lowercase(), v.as_str().unwrap_or_default().to_string());
        }
        for (k, v) in object("webviewTypes")? {
            d.webview_types.insert(k.to_lowercase(), v.as_str().unwrap_or_default().to_string());
        }
        Ok(d)
    }

    #[cfg(test)]
    pub fn image_count(&self) -> usize {
        self.images.len()
    }
    pub fn image(&self, name: &str) -> Option<&RoleEntry> {
        self.images.get(&name.to_lowercase())
    }
    pub fn clsid(&self, id: &str) -> Option<&RoleEntry> {
        self.clsid.get(id)
    }
    pub fn appid(&self, id: &str) -> Option<&RoleEntry> {
        self.appid.get(id)
    }
    pub fn svchost_group(&self, group: &str) -> Option<&str> {
        self.groups.get(&group.to_lowercase()).map(|s| s.as_str())
    }
    pub fn webview_type(&self, t: &str) -> Option<&str> {
        self.webview_types.get(&t.to_lowercase()).map(|s| s.as_str())
    }
}

/// Guid.TryParse for the forms command lines and the registry use ("D", "B", "P", "N"): the GUID in "B" form, upper case
/// ("{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}").
pub fn parse_guid(s: &str) -> Option<String> {
    let s = s.trim();
    let inner = s
        .strip_prefix('{')
        .and_then(|x| x.strip_suffix('}'))
        .or_else(|| s.strip_prefix('(').and_then(|x| x.strip_suffix(')')))
        .unwrap_or(s);
    let hex: String = match inner.len() {
        36 => {
            let b = inner.as_bytes();
            if [8, 13, 18, 23].iter().any(|&i| b[i] != b'-') {
                return None;
            }
            inner.chars().filter(|&c| c != '-').collect()
        }
        32 if inner.len() == s.len() => inner.to_string(),
        _ => return None,
    };
    if hex.len() != 32 || !hex.chars().all(|c| c.is_ascii_hexdigit()) {
        return None;
    }
    let h = hex.to_uppercase();
    Some(format!("{{{}-{}-{}-{}-{}}}", &h[..8], &h[8..12], &h[12..16], &h[16..20], &h[20..]))
}

// ---------- the identity ----------

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Confidence {
    /// Nothing found (kept for IRON's mark text; no rule here produces it yet).
    #[allow(dead_code)]
    Unknown,
    /// Guessed: command-line heuristics, folder names, the offline role dictionary.
    Inferred,
    /// Read from the system: service manager, file version resource, package identity, registry, loaded modules.
    Confirmed,
}

/// Confirmed text has no mark; inferred text is marked "(추정)".
pub fn mark(c: Confidence) -> &'static str {
    match c {
        Confidence::Confirmed => "",
        Confidence::Inferred => " (추정)",
        Confidence::Unknown => " (확인 불가)",
    }
}

/// One shown text with how it was obtained ("서비스 관리자", "버전 정보", "명령줄", "역할 사전" ...).
#[derive(Clone, Debug, PartialEq)]
pub struct Text {
    pub text: String,
    pub confidence: Confidence,
    pub basis: String,
}

fn text(t: impl Into<String>, confidence: Confidence, basis: &str) -> Text {
    Text { text: t.into(), confidence, basis: basis.to_string() }
}

/// What the file itself says (version resource, Korean MUI first).
#[derive(Clone, Debug, Default, PartialEq)]
pub struct FileInfo {
    pub description: Option<String>,
    pub product: Option<String>,
    pub company: Option<String>,
    pub version: Option<String>,
}

/// Something running inside or tied to a host process: auxiliary information only — the host's CPU, memory and GPU memory are
/// never split among these.
#[derive(Clone, Debug, PartialEq)]
pub struct Hosted {
    pub kind: &'static str,
    pub name: String,
    pub confidence: Confidence,
    pub detail: Option<String>,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Service {
    pub name: String,
    pub display: String,
}

pub const SHARED_HOST_NOTICE: &str = "공유 호스트: CPU·메모리·VRAM은 이 프로세스 전체 값이며, 아래 서비스·확장 각각의 사용량이 아닙니다.";
pub const SHARED_HOST_LABEL: &str = "공유 호스트";

/// The identity of one process instance. Holds no raw command line.
#[derive(Clone, Debug, PartialEq)]
pub struct Identity {
    pub pid: u32,
    /// Creation time (FILETIME ticks); 0 when unknown (mock rows, pending).
    pub created: u64,
    pub image_name: String,
    pub mock: bool,
    /// Main name, by priority: shared host result → Korean file description / service name → role dictionary → product / file name.
    pub title: Text,
    pub role: Option<Text>,
    /// The program really running inside a generic launcher ("train.py · 가상환경 .venv").
    pub executor: Option<Text>,
    pub product: Option<String>,
    pub company: Option<String>,
    pub package: Option<String>,
    pub shared_host: bool,
    pub hosted: Vec<Hosted>,
    /// Command line with secrets and the user profile name removed (never the original).
    pub command_line: Option<String>,
    /// What could not be read and why ("명령줄: 권한 부족" ...), so a missing value is explained, not hidden.
    pub notes: Vec<String>,
    /// The program's icons (small, large) as icon handles; None shows the letter mark. Kept for the whole run by the reader.
    pub icon: Option<(usize, usize)>,
    /// Whether the icon was looked for: not while no screen can show the process.
    pub icon_read: bool,
}

impl Identity {
    /// Letter mark in place of an icon: the first letter or digit of the executable name. Not the program's icon.
    pub fn monogram(&self) -> String {
        self.image_name.chars().find(|c| c.is_alphanumeric()).map_or_else(|| "?".into(), |c| c.to_uppercase().collect())
    }

    /// Name for the process-name cell: the identified program; a generic launcher adds the first part of what it runs
    /// ("Python · train.py"). A shared host shows only its own identity.
    pub fn cell_name(&self) -> String {
        match &self.executor {
            Some(e) if !self.shared_host => format!("{} · {}", self.title.text, e.text.split(" · ").next().unwrap_or(&e.text)),
            _ => self.title.text.clone(),
        }
    }

    /// Small text after the cell name: the executable name, prefixed with "공유 호스트" for a shared host; None when the cell
    /// name already is the executable name.
    pub fn cell_detail(&self) -> Option<String> {
        if self.shared_host {
            return Some(format!("{SHARED_HOST_LABEL} · {}", self.image_name));
        }
        (!eq_ci(&self.cell_name(), &self.image_name)).then(|| self.image_name.clone())
    }

    /// The name is not confirmed (dictionary, command-line heuristics, folder names): shown with a "~" mark.
    pub fn inferred(&self) -> bool {
        self.title.confidence != Confidence::Confirmed
    }

    /// Search: the identified name and what the cell shows after it.
    pub fn matches(&self, search: &str) -> bool {
        contains_ci(&self.cell_name(), search) || self.cell_detail().is_some_and(|d| contains_ci(&d, search))
    }

    /// The tooltip text of IRON, line by line.
    pub fn lines(&self) -> Vec<String> {
        let mut out = vec![format!("{}{}", self.title.text, mark(self.title.confidence))];
        if let Some(r) = &self.role {
            out.push(format!("역할: {}{}", r.text, mark(r.confidence)));
        }
        if let Some(e) = &self.executor {
            out.push(format!("실행 주체: {}{}", e.text, mark(e.confidence)));
        }
        if let Some(p) = self.product.as_ref().filter(|p| **p != self.title.text) {
            out.push(match &self.company {
                Some(c) => format!("제품: {p} · {c}"),
                None => format!("제품: {p}"),
            });
        }
        let mut kinds: Vec<&str> = Vec::new();
        for h in &self.hosted {
            if !kinds.contains(&h.kind) {
                kinds.push(h.kind);
            }
        }
        for kind in kinds {
            let items: Vec<&Hosted> = self.hosted.iter().filter(|h| h.kind == kind).collect();
            let names: Vec<String> = items.iter().take(4).map(|h| format!("{}{}", h.name, mark(h.confidence))).collect();
            let more = if items.len() > 4 { format!(" 외 {}개", items.len() - 4) } else { String::new() };
            out.push(format!("{kind}: {}{more}", names.join(", ")));
        }
        if self.shared_host {
            out.push(SHARED_HOST_NOTICE.to_string());
        }
        let mut basis: Vec<&str> = Vec::new();
        for t in [Some(&self.title), self.role.as_ref(), self.executor.as_ref()].into_iter().flatten() {
            if !basis.contains(&t.basis.as_str()) {
                basis.push(&t.basis);
            }
        }
        out.push(format!("근거: {}", basis.join(" · ")));
        let mut last = format!("{} · PID {}", self.image_name, self.pid);
        if self.mock {
            last.push_str(" · 모의 데이터(실제 프로세스를 조회하지 않음)");
        }
        out.push(last);
        out.extend(self.notes.iter().cloned());
        out
    }
}

// ---------- what the classifier may look up ----------

#[derive(Clone, Debug, PartialEq)]
pub struct ComAppId {
    pub name: Option<String>,
    pub dll_surrogate: bool,
}

#[derive(Clone, Debug, PartialEq)]
pub struct ComClsid {
    pub name: Option<String>,
    pub inproc_server: Option<String>,
    /// The AppID value in "B" form.
    pub app_id: Option<String>,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Module {
    pub path: String,
    pub file: Option<FileInfo>,
}

/// What the classifier may look up. The Windows reader reads the registry and files; tests use fakes; mock rows use
/// [`NoContext`].
pub trait HostContext {
    fn lookup_appid(&self, id: &str) -> Option<ComAppId>;
    fn lookup_clsid(&self, id: &str) -> Option<ComClsid>;
    fn get_file(&self, path: &str) -> Option<FileInfo>;
    /// "shell32.dll" → full path in the system folder when it exists there.
    fn resolve_system_path(&self, file_name: &str) -> Option<String>;
    /// "name" of the nearest package.json at or above the folder (at most three levels).
    fn read_package_name(&self, directory: &str) -> Option<String>;
    fn file_exists(&self, path: &str) -> bool;
    /// The service's own description (what it does), localized.
    fn service_description(&self, _service: &str) -> Option<String> {
        None
    }
}

/// Looks nothing up (mock rows: no registry, no file, no process access).
pub struct NoContext;

impl HostContext for NoContext {
    fn lookup_appid(&self, _: &str) -> Option<ComAppId> {
        None
    }
    fn lookup_clsid(&self, _: &str) -> Option<ComClsid> {
        None
    }
    fn get_file(&self, _: &str) -> Option<FileInfo> {
        None
    }
    fn resolve_system_path(&self, _: &str) -> Option<String> {
        None
    }
    fn read_package_name(&self, _: &str) -> Option<String> {
        None
    }
    fn file_exists(&self, _: &str) -> bool {
        false
    }
}

// ---------- the shared-host classifier ----------

pub const KIND_SERVICE: &str = "호스팅 서비스";
pub const KIND_EXTENSION: &str = "로드된 확장";
pub const KIND_APPID: &str = "COM AppID";
pub const KIND_CLSID: &str = "COM CLSID(같은 GUID)";
pub const KIND_HOST_APP: &str = "호스트 앱";
pub const KIND_TARGET_DLL: &str = "대상 DLL";
pub const THUMBNAIL_CACHE_ID: &str = "{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}";

const GENERIC_FOLDERS: [&str; 12] = ["src", "scripts", "script", "app", "bin", "lib", "tools", "server", "dist", "build", "source", "code"];
const VENV_NAMES: [&str; 5] = [".venv", "venv", "env", ".env", "virtualenv"];
const DOTNET_COMMANDS: [&str; 21] = [
    "run", "watch", "build", "test", "publish", "restore", "pack", "tool", "exec", "ef", "format", "new", "msbuild", "nuget", "dev-certs", "workload", "sln",
    "add", "remove", "list", "clean",
];

fn is_one_of(s: &str, set: &[&str]) -> bool {
    set.iter().any(|x| eq_ci(s, x))
}

/// What the classifier reads; the raw command line is used during classification only and never stored.
pub struct Input<'a> {
    pub image_name: &'a str,
    pub image_path: Option<&'a str>,
    pub command_line: Option<&'a str>,
    /// Services the service manager maps to this PID; None when the query failed or was not made.
    pub services: Option<&'a [Service]>,
    pub parent: Option<&'a str>,
    /// Loaded modules (dllhost shell-extension surrogates only); None when not read.
    pub modules: Option<&'a [Module]>,
    pub modules_attempted: bool,
    pub mock: bool,
}

#[derive(Default)]
pub struct Classified {
    pub title: Option<Text>,
    pub executor: Option<Text>,
    pub shared: bool,
    pub hosted: Vec<Hosted>,
    pub notes: Vec<String>,
    pub wants_module_check: bool,
    pub guid_role: Option<RoleEntry>,
    pub role: Option<Text>,
    mock: bool,
}

impl Classified {
    /// Mock rows confirm nothing: nothing was read from the system.
    fn cap(&self, c: Confidence) -> Confidence {
        if self.mock && c == Confidence::Confirmed { Confidence::Inferred } else { c }
    }

    fn text(&self, t: impl Into<String>, c: Confidence, basis: &str) -> Text {
        Text { text: t.into(), confidence: self.cap(c), basis: if self.mock { format!("{basis}(모의)") } else { basis.to_string() } }
    }

    fn host(&mut self, kind: &'static str, name: impl Into<String>, c: Confidence, detail: Option<String>) {
        let confidence = self.cap(c);
        self.hosted.push(Hosted { kind, name: name.into(), confidence, detail });
    }
}

/// Finds the real program behind generic launchers and shared hosts. Hosted services, COM components and loaded extensions are
/// returned as auxiliary items; nothing here assigns the host's resource use to them.
pub fn classify(input: &Input, ctx: &dyn HostContext, dict: &RoleDictionary) -> Classified {
    let args = split(input.command_line);
    let has_cmd = input.command_line.is_some();
    let mut b = Classified { mock: input.mock, ..Classified::default() };
    match input.image_name.to_lowercase().as_str() {
        "svchost.exe" => svchost(input, &args, has_cmd, ctx, dict, &mut b),
        "dllhost.exe" => dllhost(input, &args, has_cmd, ctx, dict, &mut b),
        "cmd.exe" => cmd(input, has_cmd, &mut b),
        "powershell.exe" | "pwsh.exe" => powershell(input, &args, has_cmd, &mut b),
        "python.exe" | "pythonw.exe" => python(input, &args, has_cmd, ctx, &mut b),
        "node.exe" => node(input, &args, has_cmd, ctx, &mut b),
        "msedgewebview2.exe" => webview2(&args, has_cmd, dict, &mut b),
        "rundll32.exe" => rundll32(input, has_cmd, ctx, &mut b),
        "taskhostw.exe" => {
            b.shared = true;
            if args.len() > 1 && !args[1].starts_with('-') && !args[1].starts_with('/') {
                b.executor = Some(b.text(format!("작업 {}", short(&args[1], 60)), Confidence::Inferred, "명령줄"));
            }
        }
        "wmiprvse.exe" | "wudfhost.exe" => b.shared = true,
        "java.exe" | "javaw.exe" => java(input, &args, has_cmd, &mut b),
        "dotnet.exe" => dotnet(input, &args, has_cmd, &mut b),
        "wsl.exe" => wsl(&args, has_cmd, &mut b),
        "conhost.exe" => {
            if let Some(client) = input.parent.filter(|p| !p.is_empty()) {
                b.executor = Some(b.text(format!("콘솔 창: {client}"), Confidence::Inferred, "프로세스 트리"));
            }
        }
        _ => {}
    }
    b
}

fn svchost(input: &Input, args: &[String], has_cmd: bool, ctx: &dyn HostContext, dict: &RoleDictionary, b: &mut Classified) {
    b.shared = true;
    let group = option(args, &["-k"]);
    let single = option(args, &["-s"]);
    match input.services {
        Some(services) if !services.is_empty() => {
            let mut ordered: Vec<&Service> = services.iter().collect();
            ordered.sort_by(|a, b| ordinal(&a.display, &b.display));
            let rep = single.and_then(|s| ordered.iter().find(|x| eq_ci(&x.name, s)).copied()).unwrap_or(ordered[0]);
            let more = if ordered.len() > 1 { format!(" 외 {}개", ordered.len() - 1) } else { String::new() };
            b.title = Some(b.text(format!("{}{more}", rep.display), Confidence::Confirmed, "서비스 관리자"));
            if !input.mock
                && let Some(description) = ctx.service_description(&rep.name).filter(|d| !d.is_empty())
            {
                // what the (first) hosted service says it does; the host's use is still not split among its services
                let lead = if ordered.len() > 1 { format!("{}: ", rep.display) } else { String::new() };
                b.role = Some(b.text(format!("{lead}{}", short(description.trim(), 160)), Confidence::Confirmed, "서비스 설명"));
            }
            for s in ordered {
                b.host(KIND_SERVICE, s.display.clone(), Confidence::Confirmed, Some(s.name.clone()));
            }
        }
        _ if !input.mock => b.notes.push(
            if input.services.is_none() { "서비스 목록을 확인하지 못함(서비스 관리자 조회 실패)" } else { "이 PID에 연결된 서비스 없음(시작·종료 중일 수 있음)" }.into(),
        ),
        _ => {}
    }
    if let Some(group) = group {
        let desc = dict.svchost_group(group).map(|d| format!(" ({d})")).unwrap_or_default();
        b.executor = Some(b.text(format!("서비스 그룹 -k {group}{desc}"), Confidence::Confirmed, "명령줄"));
        if b.title.is_none() {
            b.title = Some(b.text(format!("서비스 호스트 (-k {group})"), Confidence::Inferred, "명령줄"));
        }
    } else if !has_cmd && !input.mock {
        b.notes.push("서비스 그룹 미확인(명령줄 없음)".into());
    }
}

fn dllhost(input: &Input, args: &[String], has_cmd: bool, ctx: &dyn HostContext, dict: &RoleDictionary, b: &mut Classified) {
    b.shared = true;
    let Some(id) = option(args, &["/Processid", "-Processid"]).and_then(parse_guid) else {
        if !input.mock {
            b.notes.push(if has_cmd { "COM 서러게이트 ID(/Processid)가 명령줄에 없음" } else { "COM 구성 요소 미확인(명령줄 없음)" }.into());
        }
        return;
    };
    b.guid_role = dict.appid(&id).or_else(|| dict.clsid(&id)).cloned();

    // /Processid: names an AppID. A CLSID with the same GUID is a separate registration; it counts as the component only
    // when its AppID value points back to this AppID.
    let app_id = ctx.lookup_appid(&id);
    if let Some(a) = &app_id {
        let detail = format!("HKCR\\AppID\\{id}{}", if a.dll_surrogate { " · DllSurrogate" } else { "" });
        b.host(KIND_APPID, a.name.clone().unwrap_or_else(|| id.clone()), Confidence::Confirmed, Some(detail));
    }
    let clsid = ctx.lookup_clsid(&id);
    let linked = clsid.as_ref().is_some_and(|c| c.app_id.as_deref() == Some(id.as_str()));
    if let Some(c) = &clsid {
        let server = c.inproc_server.as_deref().map(file_name);
        let server_file = c.inproc_server.as_deref().and_then(|p| ctx.get_file(p));
        let server_text = match server {
            None => String::new(),
            Some(s) => {
                let fd = server_file.as_ref().and_then(|f| f.description.as_ref()).map(|fd| {
                    let co = server_file.as_ref().and_then(|f| f.company.as_ref()).map(|co| format!(" · {co}")).unwrap_or_default();
                    format!(" ({fd}{co})")
                });
                format!("InprocServer32 {s}{} · ", fd.unwrap_or_default())
            }
        };
        let detail = format!("{server_text}{}", if linked { "AppID 연결 확인" } else { "AppID 연결 미확인" });
        b.host(KIND_CLSID, c.name.clone().unwrap_or_else(|| id.clone()), if linked { Confidence::Confirmed } else { Confidence::Inferred }, Some(detail));
        // a third-party COM server (outside Windows) is what this surrogate runs for: name it, as the registered server
        if linked
            && let Some(path) = c.inproc_server.as_deref().filter(|p| is_non_windows_module(p))
        {
            let name = server_file.as_ref().and_then(|f| f.description.clone()).unwrap_or_else(|| file_name(path).to_string());
            let co = server_file.as_ref().and_then(|f| f.company.as_ref()).map(|c| format!(" · {c}")).unwrap_or_default();
            let conf = if server_file.is_none() { Confidence::Inferred } else { Confidence::Confirmed };
            b.executor = Some(b.text(format!("COM 서버 {name}{co}"), conf, "레지스트리·버전 정보"));
        }
    }
    let name = app_id.as_ref().and_then(|a| a.name.clone()).or_else(|| if linked { clsid.as_ref().and_then(|c| c.name.clone()) } else { None });
    if let Some(name) = name {
        b.title = Some(b.text(format!("COM 서러게이트: {name}"), Confidence::Confirmed, "레지스트리"));
    } else if let Some(role) = &b.guid_role {
        b.title = Some(b.text(format!("COM 서러게이트: {}", role.short_name()), Confidence::Inferred, "역할 사전"));
    } else {
        b.title = Some(b.text(format!("COM 서러게이트 {id}"), Confidence::Inferred, "명령줄"));
        if !input.mock && app_id.is_none() && clsid.is_none() {
            b.notes.push("COM 등록 정보를 찾지 못함(AppID·CLSID 모두 없음)".into());
        }
    }

    let shell_surrogate = b.guid_role.as_ref().is_some_and(|r| r.shell_extension_surrogate) || id == THUMBNAIL_CACHE_ID;
    if !shell_surrogate {
        return;
    }
    b.wants_module_check = true;
    if let Some(modules) = input.modules {
        let mut seen: Vec<String> = Vec::new();
        for m in modules.iter().filter(|m| is_non_windows_module(&m.path)) {
            let key = m.path.to_lowercase();
            if seen.contains(&key) {
                continue;
            }
            seen.push(key);
            let label = m.file.as_ref().and_then(|f| f.description.clone()).unwrap_or_else(|| file_name(&m.path).to_string());
            let co = m.file.as_ref().and_then(|f| f.company.as_ref()).map(|c| format!(" · {c}")).unwrap_or_default();
            b.host(KIND_EXTENSION, label, Confidence::Confirmed, Some(format!("{}{co}", file_name(&m.path))));
        }
        let ext: Vec<String> = b.hosted.iter().filter(|h| h.kind == KIND_EXTENSION).map(|h| h.name.clone()).collect();
        if !ext.is_empty() {
            let more = if ext.len() > 2 { format!(" 외 {}개", ext.len() - 2) } else { String::new() };
            let first: Vec<&str> = ext.iter().take(2).map(|s| s.as_str()).collect();
            b.executor = Some(b.text(format!("셸 확장 {}{more}", first.join(", ")), Confidence::Inferred, "로드 모듈"));
        } else if !input.mock {
            b.notes.push("Windows 폴더 밖의 셸 확장 없음(확인 시점 기준)".into());
        }
    } else if input.modules_attempted && !input.mock {
        b.notes.push("로드 모듈을 읽지 못함(권한 부족 또는 종료)".into());
    }
}

/// A module that is not part of Windows (outside the Windows folder): a shell extension such as Icaros or PowerToys.
pub fn is_non_windows_module(path: &str) -> bool {
    let p = path.replace('/', "\\").to_lowercase();
    let win = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".into());
    let win = format!("{}\\", win.trim_end_matches('\\')).to_lowercase();
    !(p.starts_with(&win)
        || p.starts_with(r"c:\windows\")
        || p.contains(r"\windows\system32\")
        || p.contains(r"\windows\syswow64\")
        || p.contains(r"\windows\winsxs\"))
}

fn cmd(input: &Input, has_cmd: bool, b: &mut Classified) {
    if !has_cmd {
        no_cmd(input, b);
        return;
    }
    static SWITCH: OnceLock<Regex> = OnceLock::new();
    let re = SWITCH.get_or_init(|| Regex::new(r"(?is)(?:^|\s)/([ck])\s*(.*)$").unwrap());
    let rest = rest_after_program(input.command_line.unwrap_or_default());
    let t = match re.captures(rest) {
        None => "대화형 명령 프롬프트".to_string(),
        Some(m) => {
            let mut body = m[2].trim().to_string();
            if body.len() >= 2 && body.starts_with('"') && body.ends_with('"') && body.matches('"').count() == 2 {
                body = body[1..body.len() - 1].to_string();
            }
            let mut tokens: Vec<String> = split(Some(&format!("x {body}"))).into_iter().skip(1).collect();
            while tokens.first().is_some_and(|t| eq_ci(t, "call") || eq_ci(t, "start") || t.is_empty() || t.starts_with('/')) {
                tokens.remove(0);
            }
            match tokens.first() {
                None => "명령 실행".to_string(),
                Some(t) => format!("{}{}", describe(t), folder_of(t)),
            }
        }
    };
    b.executor = Some(b.text(format!("{t}{}", parent(input)), Confidence::Inferred, "명령줄"));
}

fn is_cmdlet(s: &str) -> bool {
    let Some((verb, noun)) = s.split_once('-') else { return false };
    !verb.is_empty()
        && verb.chars().all(|c| c.is_ascii_alphabetic())
        && noun.chars().next().is_some_and(|c| c.is_ascii_alphabetic())
        && noun.chars().all(|c| c.is_ascii_alphanumeric())
}

fn powershell(input: &Input, args: &[String], has_cmd: bool, b: &mut Classified) {
    if !has_cmd {
        no_cmd(input, b);
        return;
    }
    let mut t: Option<String> = None;
    let mut i = 1;
    while i < args.len() && t.is_none() {
        let a = &args[i];
        let name = a.trim_start_matches(['-', '/']).to_lowercase();
        if !a.starts_with('-') && !a.starts_with('/') {
            t = ends_ci(a, ".ps1").then(|| format!("스크립트 {}{}", file_name(a), folder_of(a)));
            break;
        }
        if name == "file" || name == "f" {
            t = Some(match args.get(i + 1) {
                Some(f) => format!("스크립트 {}{}", file_name(f), folder_of(f)),
                None => "스크립트".into(),
            });
        } else if matches!(name.as_str(), "encodedcommand" | "enc" | "ec" | "e") || name.starts_with("encodedcommand") {
            t = Some("인코딩된 명령(내용 숨김)".into());
        } else if name == "command" || name == "c" {
            let next = args.get(i + 1).map(|n| n.split([' ', ';']).next().unwrap_or_default()).unwrap_or_default();
            t = Some(if is_cmdlet(next) { format!("인라인 명령 ({next})") } else { "인라인 명령".into() });
        } else if matches!(name.as_str(), "executionpolicy" | "ep" | "windowstyle" | "w" | "configurationname" | "workingdirectory" | "wd") {
            i += 1; // option with a value
        }
        i += 1;
    }
    let t = t.unwrap_or_else(|| "대화형 PowerShell".into());
    b.executor = Some(b.text(format!("{t}{}", parent(input)), Confidence::Inferred, "명령줄"));
}

fn python(input: &Input, args: &[String], has_cmd: bool, ctx: &dyn HostContext, b: &mut Classified) {
    let mut parts: Vec<String> = Vec::new();
    let mut confidence = Confidence::Inferred;
    if has_cmd {
        let mut i = 1;
        while i < args.len() {
            let a = &args[i];
            if a == "-m" && i + 1 < args.len() {
                parts.push(format!("모듈 {}", args[i + 1]));
                break;
            }
            if a.starts_with("-m") && a.len() > 2 && !a.starts_with("--") {
                parts.push(format!("모듈 {}", &a[2..]));
                break;
            }
            if a == "-c" {
                parts.push("인라인 코드(내용 숨김)".into());
                break;
            }
            if a == "-X" || a == "-W" || a == "--check-hash-based-pycs" {
                i += 2;
                continue;
            }
            if a.starts_with('-') {
                i += 1;
                continue;
            }
            parts.push(file_name(a).to_string());
            if let Some(project) = project_folder(a) {
                parts.push(format!("프로젝트 {project}"));
            }
            break;
        }
    } else {
        no_cmd_note(input, b);
    }
    // virtual environment: ...\<venv>\Scripts\python.exe with pyvenv.cfg next to Scripts (a file fact)
    if let Some(image) = input.image_path {
        let f = folders(image);
        if f.len() >= 2 && eq_ci(f[0], "Scripts") {
            let venv_dir = dir_of(dir_of(image));
            let cfg = if venv_dir.is_empty() { "pyvenv.cfg".to_string() } else { format!("{}\\pyvenv.cfg", venv_dir.trim_end_matches(['\\', '/'])) };
            let is_venv = ctx.file_exists(&cfg);
            if is_venv || is_one_of(f[1], &VENV_NAMES) {
                parts.push(format!("가상환경 {}", f[1]));
                if is_venv && parts.len() == 1 {
                    confidence = Confidence::Confirmed;
                }
                if f.len() >= 3 && is_one_of(f[1], &VENV_NAMES) && !parts.iter().any(|p| p.starts_with("프로젝트 ")) {
                    parts.push(format!("프로젝트 {}", f[2]));
                }
            }
        } else if let Some(k) = f.iter().position(|x| eq_ci(x, "envs")).filter(|&k| k > 0) {
            parts.push(format!("conda 환경 {}", f[k - 1]));
        }
    }
    if !parts.is_empty() {
        b.executor = Some(b.text(parts.join(" · "), confidence, "명령줄·경로"));
    }
}

fn node(input: &Input, args: &[String], has_cmd: bool, ctx: &dyn HostContext, b: &mut Classified) {
    if !has_cmd {
        no_cmd(input, b);
        return;
    }
    let mut i = 1;
    while i < args.len() {
        let a = args[i].as_str();
        if matches!(a, "-r" | "--require" | "--import" | "--loader" | "--env-file" | "--input-type" | "--title" | "-C" | "--conditions") {
            i += 2;
            continue;
        }
        if matches!(a, "-e" | "--eval" | "-p" | "--print") {
            b.executor = Some(b.text(format!("인라인 코드(내용 숨김){}", parent(input)), Confidence::Inferred, "명령줄"));
            return;
        }
        if a.starts_with('-') {
            i += 1;
            continue;
        }
        let p = a.replace('/', "\\");
        let mut t = match p.to_lowercase().rfind(r"\node_modules\") {
            Some(nm) => {
                let pkg: Vec<&str> = p[nm + 14..].split('\\').collect();
                let name = if pkg.len() > 1 && pkg[0].starts_with('@') { format!("{}/{}", pkg[0], pkg[1]) } else { pkg[0].to_string() };
                format!("{name} (node_modules)")
            }
            None => file_name(a).to_string(),
        };
        let dir = dir_of(a);
        let pkg_json = if dir.is_empty() { None } else { ctx.read_package_name(dir) };
        match &pkg_json {
            // the package.json name confirms the node_modules package; repeat it only when it says something new
            Some(name) => {
                if !t.starts_with(&format!("{name} ")) {
                    t.push_str(&format!(" · 패키지 {name}"));
                }
            }
            None => {
                if let Some(proj) = project_folder(a) {
                    t.push_str(&format!(" · 프로젝트 {proj}"));
                }
            }
        }
        b.executor = Some(b.text(t, Confidence::Inferred, if pkg_json.is_none() { "명령줄" } else { "명령줄·package.json" }));
        return;
    }
    b.executor = Some(b.text(format!("대화형 Node.js{}", parent(input)), Confidence::Inferred, "명령줄"));
}

fn webview2(args: &[String], has_cmd: bool, dict: &RoleDictionary, b: &mut Classified) {
    b.shared = true;
    if !has_cmd {
        if !b.mock {
            b.notes.push("호스트 앱 미확인(명령줄 없음)".into());
        }
        return;
    }
    let exe = option(args, &["--webview-exe-name"]);
    let data_dir = option(args, &["--user-data-dir"]);
    let kind = option(args, &["--type"]);
    let sub = option(args, &["--utility-sub-type"]);
    let component = match kind {
        None => "브라우저(주 프로세스)".to_string(),
        Some(t) => {
            let name = dict.webview_type(t).unwrap_or(t);
            match sub {
                Some(s) => format!("{name} · {}", s.rsplit('.').next().unwrap_or(s)),
                None => name.to_string(),
            }
        }
    };
    let mut app: Option<String> = None;
    if let Some(d) = data_dir {
        let path = format!("{}\\x", d.trim_end_matches(['\\', '/']));
        let f = folders(&path);
        app = match f.iter().position(|x| eq_ci(x, "Packages")) {
            Some(pk) if pk > 0 => Some(f[pk - 1].to_string()),
            _ => f.iter().find(|x| !eq_ci(x, "EBWebView") && !eq_ci(x, "User Data")).map(|s| s.to_string()),
        };
        if app.as_deref().is_some_and(|a| eq_ci(a, "Local")) {
            app = None;
        }
    }
    if let Some(exe) = exe {
        b.host(KIND_HOST_APP, exe, Confidence::Confirmed, Some("명령줄 --webview-exe-name".into()));
        b.title = Some(b.text(format!("WebView2 · {exe}"), Confidence::Confirmed, "명령줄"));
        b.executor = Some(b.text(format!("{exe} · {component}"), Confidence::Confirmed, "명령줄"));
    } else if let Some(app) = &app {
        b.executor = Some(b.text(format!("{app} · {component}"), Confidence::Inferred, "--user-data-dir 폴더"));
    } else {
        b.executor = Some(b.text(component, Confidence::Inferred, "명령줄"));
        if !b.mock {
            b.notes.push("호스트 앱을 명령줄에서 찾지 못함".into());
        }
    }
    if let (Some(app), Some(_)) = (app, exe) {
        b.host("사용자 데이터 폴더", app, Confidence::Inferred, None);
    }
}

fn rundll32(input: &Input, has_cmd: bool, ctx: &dyn HostContext, b: &mut Classified) {
    if !has_cmd {
        no_cmd(input, b);
        return;
    }
    let rest = rest_after_program(input.command_line.unwrap_or_default());
    let tokens = split(Some(&format!("x {rest}")));
    if tokens.len() < 2 {
        b.executor = Some(b.text("대상 DLL 없음", Confidence::Inferred, "명령줄"));
        return;
    }
    let target = &tokens[1];
    let (dll, entry) = match target.find(',') {
        Some(comma) => (trim_quotes(&target[..comma]).to_string(), target[comma + 1..].trim().to_string()),
        None => (trim_quotes(target).to_string(), tokens.get(2).cloned().unwrap_or_default()),
    };
    let path = if dll.contains('\\') || dll.contains('/') {
        Some(dll.clone())
    } else {
        ctx.resolve_system_path(&if ends_ci(&dll, ".dll") { dll.clone() } else { format!("{dll}.dll") })
    };
    let file = path.as_deref().and_then(|p| ctx.get_file(p));
    let name = file.as_ref().and_then(|f| f.description.clone()).unwrap_or_else(|| file_name(&dll).to_string());
    let conf = if file.is_none() { Confidence::Inferred } else { Confidence::Confirmed };
    b.host(KIND_TARGET_DLL, file_name(&dll).to_string(), conf, file.as_ref().and_then(|f| f.company.clone()));
    let entry = if entry.is_empty() { String::new() } else { format!(" · 진입점 {}", short(&entry, 40)) };
    b.executor = Some(b.text(format!("{name}{entry}"), conf, if file.is_none() { "명령줄" } else { "명령줄·버전 정보" }));
}

/// java / javaw: -jar target, -m module, or the main class (class path and VM options skipped).
fn java(input: &Input, args: &[String], has_cmd: bool, b: &mut Classified) {
    if !has_cmd {
        no_cmd(input, b);
        return;
    }
    let mut i = 1;
    while i < args.len() {
        let a = args[i].as_str();
        if matches!(
            a,
            "-cp" | "-classpath" | "--class-path" | "-p" | "--module-path" | "--add-opens" | "--add-exports" | "--add-modules" | "--add-reads" | "--patch-module"
                | "--upgrade-module-path" | "--limit-modules" | "-agentpath" | "-javaagent"
        ) {
            i += 2;
            continue;
        }
        if a == "-jar" && i + 1 < args.len() {
            let jar = &args[i + 1];
            b.executor = Some(b.text(format!("JAR {}{}{}", file_name(jar), folder_of(jar), parent(input)), Confidence::Inferred, "명령줄"));
            return;
        }
        if (a == "-m" || a == "--module") && i + 1 < args.len() {
            b.executor = Some(b.text(format!("모듈 {}", short(&args[i + 1], 60)), Confidence::Inferred, "명령줄"));
            return;
        }
        if a.starts_with('-') || a.starts_with('@') {
            i += 1;
            continue;
        }
        b.executor = Some(b.text(format!("클래스 {}", short(a, 60)), Confidence::Inferred, "명령줄"));
        return;
    }
    b.executor = Some(b.text(format!("대상 미확인{}", parent(input)), Confidence::Inferred, "명령줄"));
}

/// dotnet: "dotnet app.dll" (the app) or an SDK command ("dotnet run --project X").
fn dotnet(input: &Input, args: &[String], has_cmd: bool, b: &mut Classified) {
    if !has_cmd {
        no_cmd(input, b);
        return;
    }
    let mut i = 1;
    while i < args.len() {
        let a = args[i].as_str();
        if a.starts_with('-') {
            if matches!(a, "--additionalprobingpath" | "--depsfile" | "--runtimeconfig" | "--fx-version" | "--roll-forward" | "--additional-deps") {
                i += 1;
            }
            i += 1;
            continue;
        }
        if ends_ci(a, ".dll") || ends_ci(a, ".exe") {
            b.executor = Some(b.text(format!("앱 {}{}", file_name(a), folder_of(a)), Confidence::Inferred, "명령줄"));
            return;
        }
        if is_one_of(a, &DOTNET_COMMANDS) {
            let project = option(args, &["--project"]).map(|p| format!(" · {}", file_name(p))).unwrap_or_default();
            b.executor = Some(b.text(format!("SDK 명령 {}{project}{}", a.to_lowercase(), parent(input)), Confidence::Inferred, "명령줄"));
            return;
        }
        break;
    }
    b.executor = Some(b.text(format!("대상 미확인{}", parent(input)), Confidence::Inferred, "명령줄"));
}

/// wsl.exe: the distribution (-d) and, when given, the command it runs (-e / --exec / after "--").
fn wsl(args: &[String], has_cmd: bool, b: &mut Classified) {
    if !has_cmd {
        return;
    }
    let distro = option(args, &["-d"]).or_else(|| option(args, &["--distribution"]));
    let mut command = option(args, &["-e"]).or_else(|| option(args, &["--exec"]));
    if command.is_none()
        && let Some(dashes) = args.iter().position(|a| a == "--").filter(|&d| d > 0 && d + 1 < args.len())
    {
        command = Some(&args[dashes + 1]);
    }
    let mut parts = vec![format!("배포판 {}", distro.unwrap_or("기본값"))];
    if let Some(c) = command {
        parts.push(format!("명령 {}", short(file_name(c), 40)));
    }
    b.executor = Some(b.text(parts.join(" · "), Confidence::Inferred, "명령줄"));
}

/// " · 폴더 X" for a script or program given with a path, when its folder names something (not "src", "bin" ...).
fn folder_of(path: &str) -> String {
    if (path.contains('\\') || path.contains('/'))
        && let Some(f) = project_folder(path)
    {
        return format!(" · 폴더 {f}");
    }
    String::new()
}

fn describe(token: &str) -> String {
    let name = file_name(token);
    match extension(name).to_lowercase().as_str() {
        ".bat" | ".cmd" => format!("배치 파일 {name}"),
        ".ps1" => format!("스크립트 {name}"),
        ".py" => format!("Python 스크립트 {name}"),
        ".js" | ".mjs" | ".cjs" => format!("JavaScript {name}"),
        ".exe" | ".com" => format!("프로그램 {name}"),
        _ => format!("명령 {}", short(name, 30)),
    }
}

fn parent(input: &Input) -> String {
    input.parent.filter(|p| !p.is_empty()).map(|p| format!(" · 부모 {p}")).unwrap_or_default()
}

fn no_cmd(input: &Input, b: &mut Classified) {
    no_cmd_note(input, b);
    if let Some(p) = input.parent.filter(|p| !p.is_empty()) {
        b.executor = Some(b.text(format!("부모 {p}"), Confidence::Inferred, "프로세스 트리"));
    }
}

fn no_cmd_note(input: &Input, b: &mut Classified) {
    if !input.mock {
        b.notes.push("실행 대상 미확인(명령줄 없음)".into());
    }
}

/// Folder that names the project of a script: its folder, or the one above a generic name like "src".
pub fn project_folder(script: &str) -> Option<String> {
    folders(script)
        .into_iter()
        .take(3)
        .find(|f| !is_one_of(f, &GENERIC_FOLDERS) && !is_one_of(f, &VENV_NAMES) && !eq_ci(f, "Users") && !f.starts_with('%'))
        .map(|f| f.to_string())
}

// ---------- composing ----------

/// What the Windows reader found about one process (any part may be missing when access is denied).
#[derive(Default)]
pub struct Facts {
    pub pid: u32,
    pub created: u64,
    pub image_name: String,
    pub image_path: Option<String>,
    pub command_line: Option<String>,
    pub file: Option<FileInfo>,
    pub package: Option<String>,
    pub services: Option<Vec<Service>>,
    pub parent: Option<String>,
    pub modules: Option<Vec<Module>>,
    pub modules_attempted: bool,
    pub notes: Vec<String>,
}

/// Builds the identity by the agreed priority; the raw command line is used here and dropped: only its redacted form is kept.
/// Returns whether a dllhost shell-extension surrogate wants its modules read.
pub fn compose(f: &Facts, ctx: &dyn HostContext, dict: &RoleDictionary) -> (Identity, bool) {
    let input = Input {
        image_name: &f.image_name,
        image_path: f.image_path.as_deref(),
        command_line: f.command_line.as_deref(),
        services: f.services.as_deref(),
        parent: f.parent.as_deref(),
        modules: f.modules.as_deref(),
        modules_attempted: f.modules_attempted,
        mock: false,
    };
    let c = classify(&input, ctx, dict);
    let wants = c.wants_module_check;
    let mut notes = f.notes.clone();
    notes.extend(c.notes.iter().cloned());
    let mut info = build(f.pid, f.created, &f.image_name, false, f.file.as_ref(), c, dict, f.command_line.as_deref(), f.package.clone(), notes);
    if !f.image_name.eq_ignore_ascii_case("svchost.exe") {
        with_own_service(&mut info, f.services.as_deref());
    }
    (info, wants)
}

/// A mock row: identity from the mock name and mock command line through the same rules, with no system call. Everything is
/// at most inferred and marked as mock.
pub fn compose_mock(pid: u32, image_name: &str, command_line: Option<&str>) -> Identity {
    let dict = RoleDictionary::get();
    let args = split(command_line);
    let input = Input {
        image_name,
        image_path: args.first().map(|s| s.as_str()),
        command_line,
        services: None,
        parent: None,
        modules: None,
        modules_attempted: false,
        mock: true,
    };
    let c = classify(&input, &NoContext, dict);
    build(pid, 0, image_name, true, None, c, dict, command_line, None, Vec::new())
}

/// A real process not resolved yet: its executable name only (the resolver fills in the rest within seconds).
pub fn compose_pending(pid: u32, image_name: &str) -> Identity {
    Identity {
        pid,
        created: 0,
        image_name: image_name.to_string(),
        mock: false,
        title: text(image_name, Confidence::Confirmed, "실행 파일 이름"),
        role: None,
        executor: None,
        product: None,
        company: None,
        package: None,
        shared_host: false,
        hosted: Vec::new(),
        command_line: None,
        notes: vec!["식별 중".into()],
        icon: None,
        icon_read: false,
    }
}

#[allow(clippy::too_many_arguments)]
fn build(
    pid: u32,
    created: u64,
    image_name: &str,
    mock: bool,
    file: Option<&FileInfo>,
    c: Classified,
    dict: &RoleDictionary,
    raw_command_line: Option<&str>,
    package: Option<String>,
    notes: Vec<String>,
) -> Identity {
    let image_role = dict.image(image_name);
    let role_entry = c.guid_role.as_ref().or(image_role);
    let dict_basis = if mock { "역할 사전(모의)" } else { "역할 사전" };
    let desc = file.and_then(|f| f.description.clone()).filter(|d| !d.is_empty());
    let product = file.and_then(|f| f.product.clone()).filter(|p| !p.is_empty());
    let title = c
        .title
        .clone()
        .or_else(|| desc.map(|d| text(d, Confidence::Confirmed, "버전 정보")))
        .or_else(|| role_entry.map(|r| text(r.short_name(), Confidence::Inferred, dict_basis)))
        .or_else(|| product.map(|p| text(p, Confidence::Confirmed, "버전 정보")))
        .unwrap_or_else(|| {
            if mock {
                text(image_name, Confidence::Inferred, "실행 파일 이름(모의)")
            } else {
                text(image_name, Confidence::Confirmed, "실행 파일 이름")
            }
        });
    let role = c.role.clone().or_else(|| role_entry.map(|r| text(r.role.clone(), Confidence::Inferred, dict_basis)));
    Identity {
        pid,
        created,
        image_name: image_name.to_string(),
        mock,
        title,
        role,
        executor: c.executor,
        product: file.and_then(|f| f.product.clone()),
        company: file.and_then(|f| f.company.clone()),
        package,
        shared_host: c.shared || image_role.is_some_and(|r| r.shared),
        hosted: c.hosted,
        command_line: raw_command_line.map(redact),
        notes,
        icon: None,
        icon_read: false,
    }
}

/// A service running in its own executable: its display name is a confirmed, more specific name than the file name.
fn with_own_service(info: &mut Identity, services: Option<&[Service]>) {
    let Some(services) = services.filter(|s| !s.is_empty()) else { return };
    let mut ordered: Vec<&Service> = services.iter().collect();
    ordered.sort_by(|a, b| ordinal(&a.display, &b.display));
    for s in &ordered {
        info.hosted.push(Hosted { kind: "서비스", name: s.display.clone(), confidence: Confidence::Confirmed, detail: Some(s.name.clone()) });
    }
    let keep = info.title.confidence == Confidence::Confirmed && info.title.basis != "실행 파일 이름" && info.title.basis != "버전 정보";
    if !keep {
        let more = if ordered.len() > 1 { format!(" 외 {}개", ordered.len() - 1) } else { String::new() };
        info.title = text(format!("{}{more}", ordered[0].display), Confidence::Confirmed, "서비스 관리자");
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::{HashMap, HashSet};

    #[test]
    fn splits_like_command_line_to_argv() {
        assert_eq!(split(Some(r#""C:\Program Files\App\x.exe" -a "b c" d"#)), [r"C:\Program Files\App\x.exe", "-a", "b c", "d"]);
        assert_eq!(split(Some(r#"x.exe "a\"b" c\\"d e""#)), ["x.exe", "a\"b", r"c\d e"]);
        assert_eq!(split(Some(r#"x.exe "a""b""#)), ["x.exe", "a\"b"]);
        assert_eq!(split(Some(r"x.exe C:\dir\")), ["x.exe", r"C:\dir\"]);
        assert!(split(Some("   ")).is_empty());
    }

    #[test]
    fn reads_options_in_every_form() {
        let a = split(Some(r#"x.exe --type=renderer -k netsvcs /Processid:{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5} --user-data-dir "C:\a b""#));
        assert_eq!(option(&a, &["--type"]), Some("renderer"));
        assert_eq!(option(&a, &["-k"]), Some("netsvcs"));
        assert_eq!(option(&a, &["/Processid"]), Some("{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}"));
        assert_eq!(option(&a, &["--user-data-dir"]), Some(r"C:\a b"));
        assert_eq!(option(&a, &["--missing"]), None);
    }

    #[test]
    fn rest_after_program_keeps_quoted_program() {
        assert_eq!(rest_after_program(r#""C:\Windows\cmd.exe" /c "deploy.bat" x"#), r#"/c "deploy.bat" x"#);
        assert_eq!(rest_after_program("cmd.exe"), "");
    }

    #[test]
    fn removes_secrets() {
        for (cmd, secret) in [
            ("tool.exe --password=hunter2 --mode fast", "hunter2"),
            ("tool.exe --api-key abcdef123 run", "abcdef123"),
            ("tool.exe -Token s3cr3t", "s3cr3t"),
            ("tool.exe /pwd:topsecret", "topsecret"),
            ("curl https://admin:Passw0rd@example.com/x", "Passw0rd"),
            ("app.exe --url https://e.com/cb?token=QQQ111&x=1", "QQQ111"),
            ("app.exe --blob 0123456789abcdef0123456789abcdef0123", "0123456789abcdef0123456789abcdef0123"),
            ("app.exe eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.c2lnbmF0dXJl", "eyJhbGciOiJIUzI1NiJ9"),
        ] {
            let r = redact(cmd);
            assert!(!r.contains(secret), "{cmd} → {r}");
            assert!(r.contains("***"), "{cmd} → {r}");
        }
    }

    #[test]
    fn removes_user_profile_name_and_keeps_normal_arguments() {
        let r = redact(r#""C:\Users\kim.jh\proj\.venv\Scripts\python.exe" train.py --epochs 3 -k netsvcs"#);
        assert!(!r.contains("kim.jh"));
        assert!(r.contains("%USERPROFILE%"));
        assert!(r.contains("--epochs 3"));
        assert!(r.contains("-k netsvcs"));
        assert_eq!(utf16_len(&redact(&vec!["word"; 400].join(" "))), REDACT_MAX + 1);
    }

    #[derive(Default)]
    struct Fake {
        app_ids: HashMap<String, ComAppId>,
        clsids: HashMap<String, ComClsid>,
        files: HashMap<String, FileInfo>,
        existing: HashSet<String>,
        packages: HashMap<String, String>,
        descriptions: HashMap<String, String>,
    }

    impl HostContext for Fake {
        fn lookup_appid(&self, id: &str) -> Option<ComAppId> {
            self.app_ids.get(id).cloned()
        }
        fn lookup_clsid(&self, id: &str) -> Option<ComClsid> {
            self.clsids.get(id).cloned()
        }
        fn get_file(&self, path: &str) -> Option<FileInfo> {
            self.files.get(&path.to_lowercase()).cloned()
        }
        fn resolve_system_path(&self, f: &str) -> Option<String> {
            let p = format!(r"C:\Windows\System32\{f}");
            self.files.contains_key(&p.to_lowercase()).then_some(p)
        }
        fn read_package_name(&self, d: &str) -> Option<String> {
            self.packages.get(&d.trim_end_matches('\\').to_lowercase()).cloned()
        }
        fn file_exists(&self, p: &str) -> bool {
            self.existing.contains(&p.to_lowercase()) || self.files.contains_key(&p.to_lowercase())
        }
        fn service_description(&self, s: &str) -> Option<String> {
            self.descriptions.get(&s.to_lowercase()).cloned()
        }
    }

    fn file(desc: &str, product: &str, company: &str) -> FileInfo {
        FileInfo { description: Some(desc.into()), product: Some(product.into()), company: Some(company.into()), version: None }
    }

    fn svc(name: &str, display: &str) -> Service {
        Service { name: name.into(), display: display.into() }
    }

    struct C<'a> {
        image: &'a str,
        cmd: Option<&'a str>,
        ctx: Option<&'a Fake>,
        services: Option<&'a [Service]>,
        parent: Option<&'a str>,
        modules: Option<&'a [Module]>,
        image_path: Option<&'a str>,
    }

    fn c<'a>(image: &'a str, cmd: Option<&'a str>) -> C<'a> {
        C { image, cmd, ctx: None, services: None, parent: None, modules: None, image_path: None }
    }

    impl C<'_> {
        fn run(&self) -> Classified {
            let none = Fake::default();
            let input = Input {
                image_name: self.image,
                image_path: self.image_path,
                command_line: self.cmd,
                services: self.services,
                parent: self.parent,
                modules: self.modules,
                modules_attempted: self.modules.is_some(),
                mock: false,
            };
            classify(&input, self.ctx.unwrap_or(&none), RoleDictionary::get())
        }
        fn exec(&self) -> String {
            self.run().executor.expect("executor").text
        }
    }

    #[test]
    fn svchost_uses_service_manager_and_group() {
        let services = [svc("Schedule", "작업 스케줄러"), svc("Winmgmt", "Windows Management Instrumentation"), svc("BITS", "Background Intelligent Transfer Service")];
        let r = C { services: Some(&services), ..c("svchost.exe", Some(r"C:\Windows\system32\svchost.exe -k netsvcs -p -s Schedule")) }.run();
        let t = r.title.unwrap();
        assert_eq!(t.text, "작업 스케줄러 외 2개");
        assert_eq!(t.confidence, Confidence::Confirmed);
        assert_eq!(r.executor.unwrap().text, "서비스 그룹 -k netsvcs (네트워크·시스템 서비스 그룹)");
        assert!(r.shared);
        assert_eq!(r.hosted.iter().filter(|h| h.kind == KIND_SERVICE).count(), 3);
        assert!(r.notes.is_empty());
    }

    #[test]
    fn svchost_falls_back_when_service_manager_or_command_line_is_missing() {
        let no_scm = c("svchost.exe", Some("svchost.exe -k LocalServiceNetworkRestricted -p")).run();
        assert_eq!(no_scm.title.unwrap().confidence, Confidence::Inferred);
        assert!(no_scm.notes.iter().any(|n| n.contains("서비스 목록")));
        let services = [svc("Dhcp", "DHCP Client")];
        let no_cmd = C { services: Some(&services), ..c("svchost.exe", None) }.run();
        assert_eq!(no_cmd.title.unwrap().text, "DHCP Client");
        assert!(no_cmd.notes.iter().any(|n| n.contains("서비스 그룹 미확인")));
    }

    #[test]
    fn dllhost_separates_appid_and_clsid_and_lists_third_party_extensions() {
        let id = THUMBNAIL_CACHE_ID.to_string();
        let mut ctx = Fake::default();
        ctx.app_ids.insert(id.clone(), ComAppId { name: Some("Thumbnail Cache Out of Proc Server".into()), dll_surrogate: true });
        ctx.clsids.insert(id.clone(), ComClsid { name: Some("Thumbnail Cache Class Factory".into()), inproc_server: Some(r"C:\Windows\System32\thumbcache.dll".into()), app_id: Some(id.clone()) });
        let modules = [
            Module { path: r"C:\Windows\System32\thumbcache.dll".into(), file: Some(file("Thumbnail Cache", "Windows", "Microsoft Corporation")) },
            Module { path: r"C:\Program Files\Icaros\64-bit\IcarosThumbnailProvider.dll".into(), file: Some(file("Icaros Thumbnail Provider", "Icaros", "Xanashi")) },
            Module { path: r"C:\Program Files\PowerToys\PowerToys.SvgThumbnailProvider.dll".into(), file: Some(file("SVG Thumbnail Provider", "PowerToys", "Microsoft Corporation")) },
        ];
        let r = C { ctx: Some(&ctx), modules: Some(&modules), ..c("dllhost.exe", Some(r"C:\Windows\system32\DllHost.exe /Processid:{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}")) }.run();
        let t = r.title.clone().unwrap();
        assert_eq!(t.text, "COM 서러게이트: Thumbnail Cache Out of Proc Server");
        assert_eq!(t.confidence, Confidence::Confirmed);
        assert!(r.hosted.iter().any(|h| h.kind == KIND_APPID && h.confidence == Confidence::Confirmed));
        assert!(r.hosted.iter().any(|h| h.kind == KIND_CLSID && h.detail.as_deref().unwrap().contains("AppID 연결 확인")));
        let ext: Vec<&Hosted> = r.hosted.iter().filter(|h| h.kind == KIND_EXTENSION).collect();
        assert_eq!(ext.iter().map(|e| e.name.as_str()).collect::<Vec<_>>(), ["Icaros Thumbnail Provider", "SVG Thumbnail Provider"]);
        assert!(ext[0].detail.as_deref().unwrap().contains("Xanashi"));
        assert!(r.wants_module_check);
        assert!(r.shared);
        assert_eq!(r.executor.unwrap().confidence, Confidence::Inferred);
    }

    #[test]
    fn dllhost_clsid_without_appid_link_is_only_inferred() {
        let id = parse_guid("11111111-2222-3333-4444-555555555555").unwrap();
        let mut ctx = Fake::default();
        ctx.clsids.insert(id, ComClsid { name: Some("Some Class".into()), inproc_server: None, app_id: None });
        let r = C { ctx: Some(&ctx), ..c("dllhost.exe", Some("dllhost.exe /Processid:{11111111-2222-3333-4444-555555555555}")) }.run();
        let clsids: Vec<&Hosted> = r.hosted.iter().filter(|h| h.kind == KIND_CLSID).collect();
        assert_eq!(clsids.len(), 1);
        assert_eq!(clsids[0].confidence, Confidence::Inferred);
        assert_eq!(r.title.unwrap().confidence, Confidence::Inferred);
        assert!(!r.wants_module_check);
    }

    #[test]
    fn cmd_finds_batch_or_command_and_parent() {
        assert_eq!(
            C { parent: Some("explorer.exe"), ..c("cmd.exe", Some(r#"C:\Windows\system32\cmd.exe /c "C:\work\deploy.bat" --password=x"#)) }.exec(),
            "배치 파일 deploy.bat · 폴더 work · 부모 explorer.exe"
        );
        assert_eq!(c("cmd.exe", Some("cmd.exe /C ping -n 30 127.0.0.1")).exec(), "명령 ping");
        assert_eq!(c("cmd.exe", Some("cmd /k call node.exe app.js")).exec(), "프로그램 node.exe");
        assert_eq!(c("cmd.exe", Some("cmd.exe")).exec(), "대화형 명령 프롬프트");
    }

    #[test]
    fn powershell_file_command_and_encoded_command() {
        assert_eq!(c("powershell.exe", Some(r"powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\scripts\backup.ps1")).exec(), "스크립트 backup.ps1");
        assert_eq!(c("pwsh.exe", Some(r#"pwsh -Command "Get-Process | Sort CPU""#)).exec(), "인라인 명령 (Get-Process)");
        assert_eq!(c("powershell.exe", Some("powershell -EncodedCommand SQBFAFgAIAAoAE4AZQB3AC0ATwBiAGoAZQBjAHQA")).exec(), "인코딩된 명령(내용 숨김)");
    }

    #[test]
    fn python_script_module_venv_and_inline_code() {
        let mut ctx = Fake::default();
        ctx.existing.insert(r"C:\proj\ml-lab\.venv\pyvenv.cfg".to_lowercase());
        let r = C {
            ctx: Some(&ctx),
            image_path: Some(r"C:\proj\ml-lab\.venv\Scripts\python.exe"),
            ..c("python.exe", Some(r"C:\proj\ml-lab\.venv\Scripts\python.exe C:\proj\ml-lab\src\train.py --epochs 3"))
        };
        assert_eq!(r.exec(), "train.py · 프로젝트 ml-lab · 가상환경 .venv");
        assert_eq!(c("python.exe", Some("python.exe -u -m uvicorn app:app --port 9000")).exec(), "모듈 uvicorn");
        assert_eq!(c("pythonw.exe", Some(r#"pythonw.exe -c "import secret""#)).exec(), "인라인 코드(내용 숨김)");
        assert!(C { image_path: Some(r"C:\miniconda3\envs\torch\python.exe"), ..c("python.exe", Some("python.exe x.py")) }.exec().contains("conda 환경 torch"));
    }

    #[test]
    fn node_script_package_and_node_modules() {
        let mut ctx = Fake::default();
        ctx.packages.insert(r"C:\web\shop\node_modules\vite\bin".to_lowercase(), "vite".into());
        assert_eq!(C { ctx: Some(&ctx), ..c("node.exe", Some(r"node.exe C:\web\shop\node_modules\vite\bin\vite.js --port 5173")) }.exec(), "vite (node_modules)");
        let mut ctx2 = Fake::default();
        ctx2.packages.insert(r"C:\web\shop".to_lowercase(), "shop-server".into());
        assert_eq!(C { ctx: Some(&ctx2), ..c("node.exe", Some(r"node --inspect C:\web\shop\server.js")) }.exec(), "server.js · 패키지 shop-server");
        assert_eq!(c("node.exe", Some(r#"node -e "console.log(1)""#)).exec(), "인라인 코드(내용 숨김)");
        let mut ctx3 = Fake::default();
        ctx3.packages.insert(r"C:\Users\kim\AppData\Roaming\npm\node_modules\@anthropic-ai\claude-code".to_lowercase(), "@anthropic-ai/claude-code".into());
        assert_eq!(
            C { ctx: Some(&ctx3), ..c("node.exe", Some(r"node.exe C:\Users\kim\AppData\Roaming\npm\node_modules\@anthropic-ai\claude-code\cli.js")) }.exec(),
            "@anthropic-ai/claude-code (node_modules)"
        );
    }

    #[test]
    fn webview2_host_app_data_dir_and_component() {
        let cmd = r#""C:\Program Files (x86)\Microsoft\EdgeWebView\Application\131.0\msedgewebview2.exe" --type=renderer --webview-exe-name=ms-teams.exe --user-data-dir="C:\Users\kim\AppData\Local\Packages\MSTeams_8wekyb3d8bbwe\LocalCache\Microsoft\MSTeams\EBWebView" --lang=ko"#;
        let r = c("msedgewebview2.exe", Some(cmd)).run();
        let t = r.title.clone().unwrap();
        assert_eq!(t.text, "WebView2 · ms-teams.exe");
        assert_eq!(t.confidence, Confidence::Confirmed);
        assert_eq!(r.executor.clone().unwrap().text, "ms-teams.exe · 렌더러(웹 페이지)");
        assert!(r.hosted.iter().any(|h| h.kind == KIND_HOST_APP && h.name == "ms-teams.exe"));
        assert!(r.hosted.iter().any(|h| h.name == "MSTeams_8wekyb3d8bbwe" && h.confidence == Confidence::Inferred));
        assert!(r.shared);
        assert!(!r.hosted.iter().any(|h| h.detail.as_deref().unwrap_or("").contains("kim") || h.name.contains("kim")));
        let child = c("msedgewebview2.exe", Some("msedgewebview2.exe --type=gpu-process")).run();
        assert_eq!(child.executor.unwrap().confidence, Confidence::Inferred);
        assert!(child.notes.iter().any(|n| n.contains("호스트 앱")));
    }

    #[test]
    fn rundll32_resolves_target_dll_version_info() {
        let mut ctx = Fake::default();
        ctx.files.insert(r"C:\Windows\System32\shell32.dll".to_lowercase(), file("Windows 셸 공용 DLL", "Microsoft® Windows® Operating System", "Microsoft Corporation"));
        let r = C { ctx: Some(&ctx), ..c("rundll32.exe", Some("rundll32.exe shell32.dll,Control_RunDLL desk.cpl")) }.run();
        let e = r.executor.unwrap();
        assert_eq!(e.text, "Windows 셸 공용 DLL · 진입점 Control_RunDLL");
        assert_eq!(e.confidence, Confidence::Confirmed);
        let unknown = c("rundll32.exe", Some(r#"rundll32.exe "C:\Program Files\Foo\foo.dll",#12"#)).run().executor.unwrap();
        assert_eq!(unknown.text, "foo.dll · 진입점 #12");
        assert_eq!(unknown.confidence, Confidence::Inferred);
    }

    #[test]
    fn java_dotnet_wsl_conhost() {
        assert_eq!(c("javaw.exe", Some(r"javaw.exe -Xmx4G -Dfile.encoding=UTF-8 -cp lib\a.jar -jar D:\games\minecraft\server.jar nogui")).exec(), "JAR server.jar · 폴더 minecraft");
        assert_eq!(c("java.exe", Some(r"java -cp build\classes org.example.Main --port 1")).exec(), "클래스 org.example.Main");
        assert_eq!(c("java.exe", Some("java -p mods -m com.app/com.app.Main")).exec(), "모듈 com.app/com.app.Main");
        assert_eq!(c("dotnet.exe", Some(r"dotnet C:\AI\basalt\bin\Basalt.Server.dll --urls http://127.0.0.1:8080")).exec(), "앱 Basalt.Server.dll · 폴더 basalt");
        assert_eq!(c("dotnet.exe", Some(r"dotnet run --project src\Iron.App\Iron.App.csproj")).exec(), "SDK 명령 run · Iron.App.csproj");
        assert_eq!(c("wsl.exe", Some("wsl.exe -d Ubuntu-24.04 -- python3 train.py")).exec(), "배포판 Ubuntu-24.04 · 명령 python3");
        assert_eq!(c("wsl.exe", Some("wsl.exe")).exec(), "배포판 기본값");
        assert_eq!(C { parent: Some("python.exe"), ..c("conhost.exe", Some(r"\??\C:\Windows\system32\conhost.exe 0x4")) }.exec(), "콘솔 창: python.exe");
    }

    #[test]
    fn script_folder_names_the_app() {
        assert_eq!(
            c("cmd.exe", Some(r#"C:\Windows\system32\cmd.exe /c "D:\AI\ComfyUI_windows_portable\run_nvidia_gpu.bat""#)).exec(),
            "배치 파일 run_nvidia_gpu.bat · 폴더 ComfyUI_windows_portable"
        );
        assert_eq!(c("powershell.exe", Some(r"powershell.exe -NoProfile -File D:\tools\nas-sync\backup.ps1")).exec(), "스크립트 backup.ps1 · 폴더 nas-sync");
        assert_eq!(c("cmd.exe", Some("cmd.exe /c go.bat")).exec(), "배치 파일 go.bat");
    }

    #[test]
    fn svchost_description_of_the_service_is_the_role() {
        let mut ctx = Fake::default();
        ctx.descriptions.insert("audiosrv".into(), "Windows 기반 프로그램의 오디오를 관리합니다.".into());
        let one_s = [svc("Audiosrv", "Windows Audio")];
        let one = C { ctx: Some(&ctx), services: Some(&one_s), ..c("svchost.exe", Some("svchost.exe -k LocalServiceNetworkRestricted -p")) }.run();
        let role = one.role.unwrap();
        assert_eq!(role.text, "Windows 기반 프로그램의 오디오를 관리합니다.");
        assert_eq!(role.confidence, Confidence::Confirmed);
        let two_s = [svc("Audiosrv", "Windows Audio"), svc("Zz", "Zeta")];
        let two = C { ctx: Some(&ctx), services: Some(&two_s), ..c("svchost.exe", Some("svchost.exe -k x")) }.run();
        assert!(two.role.unwrap().text.starts_with("Windows Audio: "));
        let facts = Facts {
            pid: 10,
            created: 1,
            image_name: "svchost.exe".into(),
            command_line: Some("svchost.exe -k x".into()),
            services: Some(one_s.to_vec()),
            ..Facts::default()
        };
        let (info, _) = compose(&facts, &ctx, RoleDictionary::get());
        assert_eq!(info.role.as_ref().unwrap().text, "Windows 기반 프로그램의 오디오를 관리합니다.");
        assert!(info.lines().join("\n").contains("근거: 서비스 관리자 · 서비스 설명"));
    }

    #[test]
    fn dllhost_third_party_com_server_is_named_from_its_version_info() {
        let id = parse_guid("11111111-2222-3333-4444-555555555556").unwrap();
        let mut ctx = Fake::default();
        ctx.app_ids.insert(id.clone(), ComAppId { name: Some("Vendor Surrogate".into()), dll_surrogate: true });
        ctx.clsids.insert(id.clone(), ComClsid { name: Some("Vendor Class".into()), inproc_server: Some(r"C:\Program Files\Vendor\vcom.dll".into()), app_id: Some(id.clone()) });
        ctx.files.insert(r"C:\Program Files\Vendor\vcom.dll".to_lowercase(), file("Vendor Preview Handler", "Vendor", "Vendor Inc."));
        let r = C { ctx: Some(&ctx), ..c("dllhost.exe", Some("dllhost.exe /Processid:{11111111-2222-3333-4444-555555555556}")) }.run();
        let e = r.executor.clone().unwrap();
        assert_eq!(e.text, "COM 서버 Vendor Preview Handler · Vendor Inc.");
        assert_eq!(e.confidence, Confidence::Confirmed);
        assert!(r.hosted.iter().any(|h| h.kind == KIND_CLSID && h.detail.as_deref().unwrap().contains("(Vendor Preview Handler · Vendor Inc.)")));
        assert!(r.shared);
    }

    #[test]
    fn dictionary_covers_common_processes_and_marks_aggregates_shared() {
        let d = RoleDictionary::get();
        assert!(d.image_count() >= 150);
        assert!(d.image("vmmemWSL").unwrap().shared);
        assert!(d.image("WUDFHost.exe").unwrap().shared);
        assert!(c("WUDFHost.exe", Some("WUDFHost.exe -HostGUID:{x}")).run().shared);
        assert_eq!(d.image("ollama.exe").unwrap().short_name(), "Ollama");
    }

    #[test]
    fn other_shared_hosts() {
        let t = c("taskhostw.exe", Some("taskhostw.exe KEYROAMING")).run();
        assert!(t.shared);
        assert_eq!(t.executor.unwrap().text, "작업 KEYROAMING");
        assert!(c("WmiPrvSE.exe", Some("wmiprvse.exe -Embedding")).run().shared);
        assert!(!c("notepad.exe", Some("notepad.exe")).run().shared);
    }

    fn info(image: &str, title: Text, executor: Option<Text>, shared: bool) -> Identity {
        Identity { title, executor, shared_host: shared, ..compose_pending(100, image) }
    }

    #[test]
    fn launcher_shows_what_it_runs() {
        let i = info(
            "cmd.exe",
            text("Windows 명령 처리기", Confidence::Confirmed, "버전 정보"),
            Some(text("배치 파일 deploy.bat · 부모 explorer.exe", Confidence::Inferred, "명령줄")),
            false,
        );
        assert_eq!(i.cell_name(), "Windows 명령 처리기 · 배치 파일 deploy.bat");
        assert_eq!(i.cell_detail().as_deref(), Some("cmd.exe"));
        assert!(i.lines().iter().any(|l| l == "근거: 버전 정보 · 명령줄"));
    }

    #[test]
    fn shared_host_shows_only_its_own_identity_and_is_marked() {
        let i = info(
            "svchost.exe",
            text("Windows Update 외 2개", Confidence::Confirmed, "서비스 관리자"),
            Some(text("그룹 netsvcs", Confidence::Confirmed, "명령줄")),
            true,
        );
        assert_eq!(i.cell_name(), "Windows Update 외 2개");
        assert_eq!(i.cell_detail().as_deref(), Some("공유 호스트 · svchost.exe"));
    }

    #[test]
    fn unknown_program_keeps_the_file_name_once() {
        let i = info("basalt-server.exe", text("basalt-server.exe", Confidence::Confirmed, "실행 파일 이름"), None, false);
        assert_eq!(i.cell_name(), "basalt-server.exe");
        assert_eq!(i.cell_detail(), None);
    }

    #[test]
    fn own_service_names_the_process_and_mock_rows_confirm_nothing() {
        let f = Facts { pid: 7, image_name: "OllamaSvc.exe".into(), services: Some(vec![svc("Ollama", "Ollama Service")]), ..Facts::default() };
        let (i, _) = compose(&f, &NoContext, RoleDictionary::get());
        assert_eq!(i.title.text, "Ollama Service");
        assert_eq!(i.title.basis, "서비스 관리자");
        let m = compose_mock(9, "python.exe", Some("python -m vllm.entrypoints.openai.api_server --api-key sk-12345"));
        assert_eq!(m.executor.as_ref().unwrap().text, "모듈 vllm.entrypoints.openai.api_server");
        assert_eq!(m.executor.as_ref().unwrap().basis, "명령줄·경로(모의)");
        assert!(m.inferred() && m.mock);
        assert!(!m.command_line.as_deref().unwrap().contains("sk-12345"));
    }

    #[test]
    fn guids_parse_in_every_form() {
        let b = Some("{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}".to_string());
        assert_eq!(parse_guid("{ab8902b4-09ca-4bb6-b78d-a8f59079a8d5}"), b);
        assert_eq!(parse_guid(" AB8902B4-09CA-4BB6-B78D-A8F59079A8D5 "), b);
        assert_eq!(parse_guid("AB8902B409CA4BB6B78DA8F59079A8D5"), b);
        assert_eq!(parse_guid("(AB8902B4-09CA-4BB6-B78D-A8F59079A8D5)"), b);
        assert_eq!(parse_guid("{x}"), None);
        assert_eq!(parse_guid("{AB8902B409CA4BB6B78DA8F59079A8D5}"), None);
    }
}
