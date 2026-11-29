mod version;
mod payload;
mod files;
mod download;
pub use download::{Download, DownloadError, HttpResponse, download, download_within, fetch};
pub use payload::prepare;
mod install;
pub use install::install;
pub use install::handoff;
#[cfg(windows)]
mod native;

use serde::Deserialize;
use serde_json::{Value, json};
use std::fs::File;
use std::io::Read;
use std::path::Path;
use url::Url;
use version::Version;

pub const MAX_MESSAGE_BYTES: usize = 1024 * 1024;
pub const MAX_RELEASE_BYTES: u64 = 4 * 1024 * 1024;
pub const USER_AGENT: &str = "UpdateEngine/2";

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq, Deserialize)]
#[serde(rename_all = "lowercase")]
pub(crate) enum Channel
{
    #[default]
    Stable,
    Beta,
}

impl Channel
{
    fn as_str(self) -> &'static str
    {
        match self {
            Self::Stable => "stable",
            Self::Beta => "beta",
        }
    }
}

const MIRRORCHYAN_HOSTS: [&str; 2] = ["mirrorchyan.com", "mirrorchyan.net"];
const MIRRORCHYAN_USER_AGENT: &str = "Bunshin";
const MIRRORCHYAN_OS: &str = "windows";
const MIRRORCHYAN_ARCH: &str = "amd64";

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Request
{
    protocol_version: u32,
    operation: String,
    installation: String,
    #[serde(default)]
    channel: Channel,
    #[serde(default)]
    cdk: Option<String>,
}

/// The Release asset that carries a project's Windows x64 package.
pub(crate) fn package_name(project: &str, tag: &str) -> String
{
    format!("{project}-win-x86_64-{tag}.zip")
}

#[derive(Deserialize)]
struct Project
{
    name: String,
    version: String,
    #[serde(default)]
    github: Option<String>,
    #[serde(default)]
    mirrorchyan_rid: Option<String>,
    #[serde(default)]
    #[allow(dead_code)]
    mirrorchyan_multiplatform: Option<bool>,
}

#[derive(Deserialize)]
struct MirrorChyanResponse
{
    code: i64,
    #[serde(default)]
    msg: Option<String>,
    #[serde(default)]
    data: Option<MirrorChyanData>,
}

#[derive(Deserialize)]
struct MirrorChyanData
{
    #[serde(default)]
    version_name: Option<String>,
    #[serde(default)]
    release_note: Option<String>,
    #[serde(default)]
    cdk_expired_time: Option<i64>,
    #[serde(default)]
    url: Option<String>,
    #[serde(default)]
    sha256: Option<String>,
    #[serde(default)]
    filesize: Option<u64>,
}

/// A full package Mirror酱 offers for download. The link expires and carries the CDK, so it never leaves the Engine.
struct MirrorChyanPackage
{
    url: String,
    size: u64,
    sha256: String,
}

impl MirrorChyanData
{
    /// Link, SHA256 and size must all be usable; otherwise Mirror酱 cannot provide this download.
    fn package(&self) -> Option<MirrorChyanPackage>
    {
        let url = Url::parse(self.url.as_deref()?.trim()).ok()?;
        let sha256 = self.sha256.as_deref()?.trim();
        let size = self.filesize?;
        if !https_download(&url) || sha256.len() != 64 || !sha256.bytes().all(|c| c.is_ascii_hexdigit())
            || size == 0 || size > i64::MAX as u64 {
            return None;
        }
        Some(MirrorChyanPackage { url: url.into(), size, sha256: sha256.to_ascii_lowercase() })
    }
}

fn https_download(url: &Url) -> bool
{
    url.scheme() == "https" && url.host_str().is_some() && url.username().is_empty() && url.password().is_none()
}

/// The opaque candidate of a Mirror酱 download: prepare fetches a fresh link, so only the version is kept.
fn mirrorchyan_descriptor(tag: &str) -> String
{
    json!({"schema": 1, "source": "mirrorchyan", "tag": tag}).to_string()
}

const MAX_UNIX_UTC_SECONDS: i64 = 253_402_300_799;

#[derive(Clone, Copy, Debug, Default)]
struct CdkStatus
{
    expires_at_unix_utc: Option<i64>,
    expired: bool,
}

impl CdkStatus
{
    fn from_response(parsed: &MirrorChyanResponse, cdk: Option<&str>) -> Self
    {
        let expires_at_unix_utc = cdk
            .and_then(|_| parsed.data.as_ref().and_then(|data| data.cdk_expired_time))
            .filter(|&seconds| seconds > 0 && seconds <= MAX_UNIX_UTC_SECONDS);
        Self { expires_at_unix_utc, expired: parsed.code == 7001 }
    }
}

#[derive(Deserialize)]
struct Release
{
    tag_name: String,
    draft: bool,
    prerelease: bool,
    body: Option<String>,
    assets: Vec<Value>,
}

#[derive(Deserialize)]
struct Asset
{
    name: String,
    browser_download_url: String,
    size: u64,
    digest: String,
}

/// The JSON command seam. Only the external HTTP operation is substituted in tests.
pub fn execute(request: &str, fetch_http: impl FnMut(&str) -> Result<HttpResponse, String>) -> Value
{
    execute_with_log(request, fetch_http, &mut |_| {})
}

pub fn execute_with_log(
    request: &str, fetch_http: impl FnMut(&str) -> Result<HttpResponse, String>, log: &mut dyn FnMut(&str),
) -> Value
{
    let result = check(request, fetch_http, log);
    match result {
        Ok(value) if value.to_string().len() < MAX_MESSAGE_BYTES => value,
        Ok(_) => error("invalid_release", "更新说明超出消息大小限制。"),
        Err((code, message)) => error(code, &message),
    }
}

pub fn error(code: &str, message: &str) -> Value
{
    json!({"protocolVersion": 1, "type": "error", "code": code, "message": message})
}

type CheckError = (&'static str, String);

fn check(
    request: &str, mut fetch_http: impl FnMut(&str) -> Result<HttpResponse, String>, log: &mut dyn FnMut(&str),
) -> Result<Value, CheckError>
{
    let invalid_request = || ("invalid_request", "更新命令无效。".to_owned());
    if request.len() > MAX_MESSAGE_BYTES {
        return Err(invalid_request());
    }
    let request: Request = serde_json::from_str(request).map_err(|_| invalid_request())?;
    if request.protocol_version != 1 || request.operation != "check" {
        return Err(invalid_request());
    }
    let installation = Path::new(&request.installation);
    if !installation.is_absolute() || !installation.is_dir() {
        return Err(("invalid_source", "安装目录必须为存在的绝对路径。".to_owned()));
    }
    let invalid_source = || ("invalid_source", "Project Interface 未提供有效的更新来源。".to_owned());
    let mut source = String::new();
    File::open(installation.join("interface.json")).map_err(|_| invalid_source())?
        .take((MAX_MESSAGE_BYTES + 1) as u64).read_to_string(&mut source).map_err(|_| invalid_source())?;
    if source.len() > MAX_MESSAGE_BYTES {
        return Err(invalid_source());
    }
    let project: Project = serde_json::from_str(source.trim_start_matches('\u{feff}'))
        .map_err(|_| invalid_source())?;
    let current = Version::parse(&project.version).ok_or_else(invalid_source)?;
    let cdk = request.cdk.as_deref().map(str::trim).filter(|s| !s.is_empty());
    let rid = match project.mirrorchyan_rid.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
        Some(value) => Some(valid_rid(value).ok_or_else(invalid_source)?),
        None => None,
    };
    if let Some(rid) = rid {
        return check_mirrorchyan(&project, rid, &current, request.channel, cdk, &mut fetch_http, log);
    }
    let repository = project.github.as_deref().and_then(repository).ok_or_else(invalid_source)?;
    let update = check_github(&repository, &project.name, &current, request.channel, &mut fetch_http, log)?;
    log(&format!("check source=github target={}", update_version_label(update.as_ref())));
    Ok(check_result(&project.version, "github", update, None, CdkStatus::default()))
}

fn check_result(
    current_version: &str, source: &str, update: Option<Value>, warning: Option<String>, cdk_status: CdkStatus,
) -> Value
{
    let mut object = serde_json::Map::new();
    object.insert("protocolVersion".to_owned(), json!(1));
    object.insert("type".to_owned(), json!("result"));
    object.insert("operation".to_owned(), json!("check"));
    object.insert("currentVersion".to_owned(), json!(current_version));
    object.insert("source".to_owned(), json!(source));
    object.insert("update".to_owned(), update.unwrap_or(Value::Null));
    if let Some(warning) = warning.filter(|text| !text.is_empty()) {
        object.insert("warning".to_owned(), json!(warning));
    }
    if let Some(seconds) = cdk_status.expires_at_unix_utc {
        object.insert("cdkExpiresAtUnixUtc".to_owned(), json!(seconds));
    }
    if cdk_status.expired {
        object.insert("cdkExpired".to_owned(), json!(true));
    }
    Value::Object(object)
}

fn update_version_label(update: Option<&Value>) -> &str
{
    update.and_then(|value| value["version"].as_str()).unwrap_or("none")
}

fn valid_rid(value: &str) -> Option<&str>
{
    if value.is_empty() || value == "." || value == ".."
        || !value.bytes().all(|c| c.is_ascii_alphanumeric() || b"_.-".contains(&c)) {
        return None;
    }
    Some(value)
}

fn mirrorchyan_url(host: &str, rid: &str, channel: Channel, cdk: Option<&str>) -> String
{
    let mut url = Url::parse(&format!("https://{host}/api/resources")).expect("valid static MirrorChyan URL");
    url.path_segments_mut().expect("hierarchical URL").extend([rid, "latest"]);
    {
        let mut query = url.query_pairs_mut();
        query
            .append_pair("user_agent", MIRRORCHYAN_USER_AGENT)
            .append_pair("channel", channel.as_str())
            .append_pair("os", MIRRORCHYAN_OS)
            .append_pair("arch", MIRRORCHYAN_ARCH);
        if let Some(value) = cdk {
            query.append_pair("cdk", value);
        }
    }
    url.into()
}

fn sanitize_log_detail(detail: &str) -> String
{
    let trimmed = detail.trim();
    if let Some(rest) = trimmed.strip_prefix("curl(")
        && let Some(end) = rest.find(')')
        && !rest[..end].is_empty()
        && rest[..end].bytes().all(|b| b.is_ascii_digit()) {
        return format!("curl({})", &rest[..end]);
    }
    if let Some(code) = trimmed.strip_prefix("http=")
        && !code.is_empty()
        && code.bytes().all(|b| b.is_ascii_digit()) {
        return format!("http={code}");
    }
    match trimmed {
        "oversized_response" => "oversized_response".to_owned(),
        "non_json_response" => "non_json_response".to_owned(),
        "check timeout exceeded" | "timeout" => "timeout".to_owned(),
        _ if trimmed.contains("HTTPS") => "https_required".to_owned(),
        _ if trimmed.contains("大小限制") => "oversized_response".to_owned(),
        _ if trimmed.contains("UTF-8") => "invalid_utf8".to_owned(),
        _ if trimmed.contains("请求地址无效") => "invalid_url".to_owned(),
        _ => "transport_error".to_owned(),
    }
}

fn fetch_mirrorchyan(
    operation: &str, rid: &str, channel: Channel, cdk: Option<&str>,
    fetch_http: &mut impl FnMut(&str) -> Result<HttpResponse, String>, log: &mut dyn FnMut(&str),
) -> Option<MirrorChyanResponse>
{
    let mut last_response: Option<MirrorChyanResponse> = None;
    for host in MIRRORCHYAN_HOSTS {
        let url = mirrorchyan_url(host, rid, channel, cdk);
        let http = match fetch_http(&url) {
            Ok(response) => response,
            Err(err) => {
                log(&format!("{operation} host={host} error={}", sanitize_log_detail(&err)));
                continue;
            }
        };
        if http.body.len() as u64 > MAX_RELEASE_BYTES {
            log(&format!("{operation} host={host} http={} error=oversized_response", http.status));
            continue;
        }
        let parsed: MirrorChyanResponse = match serde_json::from_str(&http.body) {
            Ok(parsed) => parsed,
            Err(_) => {
                log(&format!("{operation} host={host} http={} error=non_json_response", http.status));
                continue;
            }
        };
        if !(200..300).contains(&http.status) && parsed.code == 0 {
            log(&format!("{operation} host={host} http={} error=non_2xx_zero_code", http.status));
            continue;
        }
        let code = parsed.code;
        log(&format!("{operation} host={host} http={} mirrorchyan_code={code}", http.status));
        last_response = Some(parsed);
        if code == 0 {
            break;
        }
    }
    last_response
}

fn sanitize_server_msg(msg: &str, cdk: Option<&str>) -> Option<String>
{
    let trimmed = msg.trim();
    if trimmed.is_empty() || trimmed.len() > 80 || trimmed.chars().any(char::is_control) {
        return None;
    }
    let lower = trimmed.to_ascii_lowercase();
    for forbidden in ["://", "?", "&", "=", "/", "\\", "http:", "https:"] {
        if lower.contains(forbidden) {
            return None;
        }
    }
    for keyword in ["cdk", "token", "secret", "sig", "sign", "signature", "password", "bearer", "authorization"] {
        if lower.contains(keyword) {
            return None;
        }
    }
    if let Some(secret) = cdk.map(str::trim).filter(|s| !s.is_empty()) {
        if lower.contains(&secret.to_ascii_lowercase()) {
            return None;
        }
        let encoded: String = url::form_urlencoded::byte_serialize(secret.as_bytes()).collect();
        if !encoded.is_empty() && lower.contains(&encoded.to_ascii_lowercase()) {
            return None;
        }
        for segment in secret.split(|c: char| !c.is_ascii_alphanumeric()) {
            if segment.len() >= 4 && lower.contains(&segment.to_ascii_lowercase()) {
                return None;
            }
        }
    }
    Some(trimmed.to_owned())
}

fn mirrorchyan_error_message(code: i64, msg: Option<&str>, cdk: Option<&str>) -> String
{
    match code {
        1001 => "参数不正确，请检查配置".to_owned(),
        7001 => "CDK 已过期，请续费或更换 CDK".to_owned(),
        7002 => "CDK 错误，请检查输入是否正确".to_owned(),
        7003 => "CDK 今日下载次数已达上限".to_owned(),
        7004 => "CDK 类型与资源不匹配".to_owned(),
        7005 => "CDK 已被封禁，请联系客服".to_owned(),
        8001 => "当前系统/架构暂无可用资源".to_owned(),
        8002 => "系统参数错误".to_owned(),
        8003 => "架构参数错误".to_owned(),
        8004 => "更新通道参数错误".to_owned(),
        1 => "服务异常，请稍后重试".to_owned(),
        c if c < 0 => "服务器错误，请联系技术支持".to_owned(),
        other => match msg.and_then(|value| sanitize_server_msg(value, cdk)) {
            Some(detail) => format!("未知错误 ({other}): {detail}"),
            None => format!("未知错误 ({other})"),
        },
    }
}

enum TagLookup
{
    Found(Value),
    TagNotFound,
    MissingPackage,
    Unreachable(String),
}

fn github_tag_url(repository: &str, tag: &str) -> String
{
    let mut url = Url::parse(&format!("https://api.github.com/repos/{repository}/releases/tags"))
        .expect("valid validated GitHub repository URL");
    url.path_segments_mut().expect("hierarchical URL").push(tag);
    url.into()
}

fn fetch_github_same_tag(
    repository: &str, project_name: &str, version_name: &str, target: &Version,
    fetch_http: &mut impl FnMut(&str) -> Result<HttpResponse, String>,
) -> TagLookup
{
    let url = github_tag_url(repository, version_name);
    let response = match fetch_http(&url) {
        Ok(response) => response,
        Err(err) => return TagLookup::Unreachable(err),
    };
    if response.status == 404 {
        return TagLookup::TagNotFound;
    }
    if !(200..300).contains(&response.status) {
        return TagLookup::Unreachable(format!("http={}", response.status));
    }
    if response.body.len() as u64 > MAX_RELEASE_BYTES {
        return TagLookup::Unreachable("oversized_response".to_owned());
    }
    let release: Release = match serde_json::from_str(&response.body) {
        Ok(release) => release,
        Err(_) => return TagLookup::Unreachable("non_json_response".to_owned()),
    };
    if release.draft || Version::parse(&release.tag_name).as_ref() != Some(target) {
        return TagLookup::MissingPackage;
    }
    match build_update(repository, project_name, &release) {
        Ok(update) => TagLookup::Found(update),
        Err(_) => TagLookup::MissingPackage,
    }
}

fn mirrorchyan_no_download_update(version_name: &str, release_note: Option<&str>) -> Value
{
    json!({
        "version": version_name,
        "notes": release_note.unwrap_or_default()
    })
}

fn is_cdk_error(code: i64) -> bool
{
    matches!(code, 7001..=7005)
}

#[allow(clippy::too_many_arguments)]
fn fallback_github_check(
    project: &Project, current: &Version, channel: Channel, reason: &str, mirrorchyan_code: Option<i64>,
    warning: Option<String>, cdk_status: CdkStatus, fetch_http: &mut impl FnMut(&str) -> Result<HttpResponse, String>,
    log: &mut dyn FnMut(&str),
) -> Result<Value, CheckError>
{
    match mirrorchyan_code {
        Some(code) => log(&format!("check fallback=github reason={reason} mirrorchyan_code={code}")),
        None => log(&format!("check fallback=github reason={reason}")),
    }
    let repository = project.github.as_deref().and_then(repository)
        .ok_or_else(|| ("invalid_source", "Project Interface 未提供有效的更新来源。".to_owned()))?;
    let update = check_github(&repository, &project.name, current, channel, fetch_http, log)?;
    log(&format!("check source=github target={}", update_version_label(update.as_ref())));
    Ok(check_result(&project.version, "github", update, warning, cdk_status))
}

fn check_mirrorchyan(
    project: &Project, rid: &str, current: &Version, channel: Channel, cdk: Option<&str>,
    fetch_http: &mut impl FnMut(&str) -> Result<HttpResponse, String>, log: &mut dyn FnMut(&str),
) -> Result<Value, CheckError>
{
    let Some(parsed) = fetch_mirrorchyan("check", rid, channel, cdk, fetch_http, log) else {
        return fallback_github_check(
            project, current, channel, "request_failed", None, None, CdkStatus::default(), fetch_http, log,
        );
    };
    if parsed.code == 8001 {
        return fallback_github_check(
            project, current, channel, "resource_not_found", Some(parsed.code), None, CdkStatus::default(),
            fetch_http, log,
        );
    }
    let cdk_status = CdkStatus::from_response(&parsed, cdk);
    let version_name = parsed.data.as_ref().and_then(|d| d.version_name.as_deref())
        .map(str::trim).filter(|s| !s.is_empty());
    let Some(version_name) = version_name else {
        let reason = if parsed.code != 0 { "error_without_version" } else { "unparseable_version" };
        let warning = is_cdk_error(parsed.code)
            .then(|| mirrorchyan_error_message(parsed.code, parsed.msg.as_deref(), cdk));
        return fallback_github_check(
            project, current, channel, reason, Some(parsed.code), warning, cdk_status, fetch_http, log,
        );
    };
    let Some(target) = Version::parse(version_name) else {
        let warning = is_cdk_error(parsed.code)
            .then(|| mirrorchyan_error_message(parsed.code, parsed.msg.as_deref(), cdk));
        return fallback_github_check(
            project, current, channel, "unparseable_version", Some(parsed.code), warning, cdk_status, fetch_http, log,
        );
    };
    let warning = (parsed.code != 0).then(|| mirrorchyan_error_message(parsed.code, parsed.msg.as_deref(), cdk));
    let release_note = parsed.data.as_ref().and_then(|d| d.release_note.as_deref());
    if target <= *current {
        log(&format!("check source=mirrorchyan status=up_to_date target={version_name} mirrorchyan_code={}", parsed.code));
        return Ok(check_result(&project.version, "mirrorchyan", None, warning, cdk_status));
    }
    if parsed.code == 0 && parsed.data.as_ref().and_then(MirrorChyanData::package).is_some() {
        log(&format!("check source=mirrorchyan download=mirrorchyan target={version_name}"));
        let update = json!({
            "version": version_name, "notes": release_note.unwrap_or_default(),
            "descriptor": mirrorchyan_descriptor(version_name)
        });
        return Ok(check_result(&project.version, "mirrorchyan", Some(update), warning, cdk_status));
    }
    let Some(repository) = project.github.as_deref().and_then(repository) else {
        log(&format!("check source=mirrorchyan fallback=no_download reason=invalid_github_repository target={version_name}"));
        return Ok(check_result(
            &project.version, "mirrorchyan", Some(mirrorchyan_no_download_update(version_name, release_note)),
            warning, cdk_status,
        ));
    };
    match fetch_github_same_tag(&repository, &project.name, version_name, &target, fetch_http) {
        TagLookup::Found(mut update) => {
            if let Some(note) = release_note.filter(|s| !s.trim().is_empty()) {
                update["notes"] = json!(note);
            }
            log(&format!("check source=github reason=mirrorchyan_version_github_package target={version_name} mirrorchyan_code={}",
                parsed.code));
            Ok(check_result(&project.version, "github", Some(update), warning, cdk_status))
        }
        TagLookup::TagNotFound => {
            log(&format!("check fallback=github reason=github_tag_not_found http=404 target={version_name}"));
            fallback_github_after_missing_tag(project, &repository, current, channel, version_name, release_note,
                warning, cdk_status, fetch_http, log)
        }
        TagLookup::MissingPackage => {
            log(&format!("check fallback=github reason=missing_compatible_package target={version_name}"));
            fallback_github_after_missing_tag(project, &repository, current, channel, version_name, release_note,
                warning, cdk_status, fetch_http, log)
        }
        TagLookup::Unreachable(detail) => {
            log(&format!("check source=mirrorchyan fallback=no_download reason=github_unreachable detail={} target={version_name}",
                sanitize_log_detail(&detail)));
            Ok(check_result(
                &project.version, "mirrorchyan", Some(mirrorchyan_no_download_update(version_name, release_note)),
                warning, cdk_status,
            ))
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn fallback_github_after_missing_tag(
    project: &Project, repository: &str, current: &Version, channel: Channel,
    version_name: &str, release_note: Option<&str>, warning: Option<String>, cdk_status: CdkStatus,
    fetch_http: &mut impl FnMut(&str) -> Result<HttpResponse, String>, log: &mut dyn FnMut(&str),
) -> Result<Value, CheckError>
{
    match check_github(repository, &project.name, current, channel, fetch_http, log) {
        Ok(update) => {
            log(&format!("check source=github target={}", update_version_label(update.as_ref())));
            Ok(check_result(&project.version, "github", update, warning, cdk_status))
        }
        Err(("network_error", _)) => {
            log(&format!("check source=mirrorchyan fallback=no_download reason=github_unreachable target={version_name}"));
            Ok(check_result(
                &project.version, "mirrorchyan", Some(mirrorchyan_no_download_update(version_name, release_note)),
                warning, cdk_status,
            ))
        }
        Err(err) => Err(err),
    }
}

fn check_github(
    repository: &str, project_name: &str, current: &Version, channel: Channel,
    fetch_http: &mut impl FnMut(&str) -> Result<HttpResponse, String>, log: &mut dyn FnMut(&str),
) -> Result<Option<Value>, CheckError>
{
    match channel {
        Channel::Stable => check_stable(repository, project_name, current, fetch_http, log),
        Channel::Beta => check_beta(repository, project_name, current, fetch_http, log),
    }
}

fn fetch_github_ok(
    url: &str, fetch_http: &mut impl FnMut(&str) -> Result<HttpResponse, String>, log: &mut dyn FnMut(&str),
) -> Result<String, CheckError>
{
    let response = fetch_http(url).map_err(|err| {
        log(&format!("check host=api.github.com error={}", sanitize_log_detail(&err)));
        ("network_error", "检查更新失败，请稍后重试。".to_owned())
    })?;
    if !(200..300).contains(&response.status) {
        log(&format!("check host=api.github.com http={}", response.status));
        return Err(("network_error", "检查更新失败，请稍后重试。".to_owned()));
    }
    Ok(response.body)
}

fn check_stable(
    repository: &str, project_name: &str, current: &Version,
    fetch_http: &mut impl FnMut(&str) -> Result<HttpResponse, String>, log: &mut dyn FnMut(&str),
) -> Result<Option<Value>, CheckError>
{
    let release_json = fetch_github_ok(
        &format!("https://api.github.com/repos/{repository}/releases/latest"), fetch_http, log)?;
    let invalid_release = || ("invalid_release", "GitHub Release 更新信息无效。".to_owned());
    if release_json.len() as u64 > MAX_RELEASE_BYTES {
        return Err(invalid_release());
    }
    let release: Release = serde_json::from_str(&release_json).map_err(|_| invalid_release())?;
    if release.draft || release.prerelease {
        return Ok(None);
    }
    let target = Version::parse(&release.tag_name).ok_or_else(invalid_release)?;
    if target <= *current {
        return Ok(None);
    }
    build_update(repository, project_name, &release).map(Some)
}

const RELEASES_PER_PAGE: usize = 100;
const MAX_RELEASE_PAGES: usize = 10;

fn check_beta(
    repository: &str, project_name: &str, current: &Version,
    fetch_http: &mut impl FnMut(&str) -> Result<HttpResponse, String>, log: &mut dyn FnMut(&str),
) -> Result<Option<Value>, CheckError>
{
    let invalid_release = || ("invalid_release", "GitHub Release 更新信息无效。".to_owned());
    let mut best: Option<(Version, Value)> = None;
    for page in 1..=MAX_RELEASE_PAGES {
        let url = format!("https://api.github.com/repos/{repository}/releases?per_page={RELEASES_PER_PAGE}&page={page}");
        let release_json = fetch_github_ok(&url, fetch_http, log)?;
        if release_json.len() as u64 > MAX_RELEASE_BYTES {
            return Err(invalid_release());
        }
        let releases: Vec<Release> = serde_json::from_str(&release_json).map_err(|_| invalid_release())?;
        let count = releases.len();
        for release in releases {
            if release.draft {
                continue;
            }
            let Some(target) = Version::parse(&release.tag_name) else {
                continue;
            };
            if !(target.is_beta_or_rc() || (!release.prerelease && target.is_stable())) {
                continue;
            }
            if target <= *current || best.as_ref().is_some_and(|(top, _)| target <= *top) {
                continue;
            }
            if let Ok(update) = build_update(repository, project_name, &release) {
                best = Some((target, update));
            }
        }
        if count < RELEASES_PER_PAGE {
            break;
        }
    }
    Ok(best.map(|(_, update)| update))
}

fn build_update(repository: &str, project_name: &str, release: &Release) -> Result<Value, CheckError>
{
    let invalid_release = || ("invalid_release", "GitHub Release 更新信息无效。".to_owned());
    let name = package_name(project_name, &release.tag_name);
    let mut matches = release.assets.iter().filter(|asset| asset["name"].as_str() == Some(&name));
    let asset = matches.next().ok_or_else(|| {
        ("invalid_release", "当前 Release 不包含唯一兼容的 Windows x64 更新包。".to_owned())
    })?;
    if matches.next().is_some() {
        return Err(("invalid_release", "当前 Release 存在重复的 Windows x64 更新包。".to_owned()));
    }
    let asset: Asset = serde_json::from_value(asset.clone()).map_err(|_| invalid_release())?;
    let digest = asset.digest.strip_prefix("sha256:").ok_or_else(|| {
        ("invalid_release", "更新包缺少有效的 SHA256 摘要。".to_owned())
    })?;
    if digest.len() != 64 || !digest.bytes().all(|c| c.is_ascii_hexdigit()) {
        return Err(("invalid_release", "更新包缺少有效的 SHA256 摘要。".to_owned()));
    }
    let download = Url::parse(&asset.browser_download_url).map_err(|_| invalid_release())?;
    if !https_download(&download) || asset.size == 0 || asset.size > i64::MAX as u64 {
        return Err(invalid_release());
    }
    // The caller stores this string verbatim. Its contents belong exclusively to the Engine.
    let descriptor = json!({
        "schema": 1, "repository": repository, "tag": release.tag_name, "name": asset.name,
        "downloadUrl": download.as_str(), "size": asset.size, "sha256": digest.to_ascii_lowercase()
    }).to_string();
    let release_url = format!("https://github.com/{repository}/releases/tag/{}", release.tag_name);
    Ok(json!({
        "version": release.tag_name, "releaseUrl": release_url,
        "notes": release.body.as_deref().unwrap_or_default(),
        "descriptor": descriptor
    }))
}

fn repository(value: &str) -> Option<String>
{
    let url = Url::parse(value).ok()?;
    if url.scheme() != "https" || url.host_str() != Some("github.com") || url.port().is_some()
        || !url.username().is_empty() || url.password().is_some() || url.query().is_some()
        || url.fragment().is_some() {
        return None;
    }
    let path = url.path().trim_matches('/');
    let parts: Vec<_> = path.split('/').collect();
    if parts.len() != 2 || parts.iter().any(|p| p.is_empty() || *p == "." || *p == "..") {
        return None;
    }
    if !parts[0].bytes().all(|c| c.is_ascii_alphanumeric() || c == b'_' || c == b'-')
        || !parts[1].bytes().all(|c| c.is_ascii_alphanumeric() || b"_.-".contains(&c)) {
        return None;
    }
    Some(path.to_owned())
}
