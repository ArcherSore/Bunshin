use crate::{
    Channel, HttpResponse, MAX_MESSAGE_BYTES, MirrorChyanData, Project, TagLookup, error, fetch_github_same_tag,
    fetch_mirrorchyan, files, mirrorchyan_error_message, repository, sanitize_log_detail, valid_rid, version::Version,
};
use serde::Deserialize;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::fs::{self, File};
use std::io::{Read, Write, Seek, SeekFrom};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use crate::download::{Download, DownloadError, interrupted};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Request
{
    protocol_version: u32,
    operation: String,
    installation: String,
    descriptor: String,
    #[serde(default)]
    channel: Channel,
    #[serde(default)]
    cdk: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Descriptor
{
    schema: u32,
    repository: String,
    tag: String,
    name: String,
    download_url: String,
    size: u64,
    sha256: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct MirrorChyanCandidate
{
    schema: u32,
    #[allow(dead_code)]
    source: MirrorChyanSource,
    tag: String,
}

#[derive(Deserialize)]
enum MirrorChyanSource
{
    #[serde(rename = "mirrorchyan")]
    MirrorChyan,
}

#[derive(Deserialize)]
#[serde(untagged)]
enum Candidate
{
    MirrorChyan(MirrorChyanCandidate),
    GitHub(Descriptor),
}

const MIRRORCHYAN: &str = "mirrorchyan";
const GITHUB: &str = "github";

/// The package one source offers. Its URL may carry the CDK and is never emitted or logged.
struct Package
{
    source: &'static str,
    tag: String,
    url: String,
    size: u64,
    sha256: String,
    notes: Option<String>,
    reason: Option<String>,
}

enum Plan
{
    UpToDate,
    Download(Package),
}

pub fn prepare(
    request: &str, fetch_http: impl FnMut(&str) -> Result<HttpResponse, String>,
    download: impl FnMut(Download<'_>) -> Result<(), DownloadError>,
    cancelled: &AtomicBool, emit: &mut dyn FnMut(Value) -> Result<(), String>, log: &mut dyn FnMut(&str),
) -> Value
{
    match run(request, fetch_http, download, cancelled, emit, log) {
        Ok(value) => value,
        Err(message) if cancelled.load(Ordering::Relaxed) => {
            json!({"protocolVersion":1,"type":"cancelled","operation":"prepare","message":message})
        }
        Err(message) => error("prepare_failed", &message),
    }
}

fn run(
    request: &str, mut fetch_http: impl FnMut(&str) -> Result<HttpResponse, String>,
    mut download: impl FnMut(Download<'_>) -> Result<(), DownloadError>,
    cancelled: &AtomicBool, emit: &mut dyn FnMut(Value) -> Result<(), String>, log: &mut dyn FnMut(&str),
) -> Result<Value, String>
{
    if request.len() > MAX_MESSAGE_BYTES { return Err("更新命令过大。".into()); }
    let request: Request = serde_json::from_str(request).map_err(|_| "无效准备命令。".to_owned())?;
    if request.protocol_version != 1 || request.operation != "prepare" { return Err("无效准备命令。".into()); }
    let stale = || "更新候选失效，请重新检查。".to_owned();
    let candidate: Candidate = serde_json::from_str(&request.descriptor).map_err(|_| stale())?;
    let root = Path::new(&request.installation);
    files::installation(root)?;
    let project: Project = serde_json::from_str(fs::read_to_string(root.join("interface.json"))
        .map_err(|e| e.to_string())?.trim_start_matches('\u{feff}')).map_err(|e| e.to_string())?;
    let current = Version::parse(&project.version).ok_or("当前版本无效。")?;
    interrupted(cancelled)?;
    // A cancel ends preparation before the next metadata request; each request is short enough to finish in grace.
    let mut fetch = |url: &str| { interrupted(cancelled)?; fetch_http(url) };
    let mut package = match candidate {
        Candidate::GitHub(descriptor) => github_candidate(&project, &current, descriptor).ok_or_else(stale)?,
        Candidate::MirrorChyan(candidate) => {
            let rid = project.mirrorchyan_rid.as_deref().map(str::trim).and_then(valid_rid);
            let (Some(rid), 1, Some(_)) = (rid, candidate.schema, Version::parse(&candidate.tag)) else {
                return Err(stale());
            };
            let cdk = request.cdk.as_deref().map(str::trim).filter(|s| !s.is_empty());
            match mirrorchyan_plan(&project, rid, &current, request.channel, cdk, &candidate.tag, &mut fetch, log)? {
                Plan::UpToDate => {
                    return Ok(json!({"protocolVersion":1,"type":"result","operation":"prepare",
                        "status":"upToDate","source":MIRRORCHYAN}));
                }
                Plan::Download(package) => package,
            }
        }
    };
    let cache = root.join("cache");
    fs::create_dir_all(&cache).map_err(|e| e.to_string())?;
    files::ancestors(&cache)?;
    let lock_path = cache.join("updater.lock");
    if fs::symlink_metadata(&lock_path).is_ok() { files::reject_link(&lock_path)?; }
    let lock = File::options().write(true).create(true).truncate(false).open(lock_path)
        .map_err(|e| e.to_string())?;
    lock.try_lock().map_err(|_| "已有更新准备正在进行。".to_string())?;
    let work = cache.join("updater");
    // clean_preparation checks every entry it removes; only the kept download cache needs its own walk.
    if work.exists() { files::reject_link(&work)?; }
    fs::create_dir_all(&work).map_err(|e| e.to_string())?;
    clean_preparation(&work)?;
    let saved = work.join("download");
    if saved.exists() { files::tree(&saved)?; }
    let zip_path = saved.join("package.part");
    let outcome = (|| {
        loop {
            interrupted(cancelled)?;
            // Bytes are resumed only for the same version, file name, size and SHA256, whichever source sent them.
            let identity = json!([package.tag, crate::package_name(&project.name, &package.tag), package.size,
                package.sha256]).to_string();
            if saved.exists() && fs::read_to_string(saved.join("identity")).ok().as_deref() != Some(&identity) {
                files::remove(&saved)?;
            }
            if !saved.exists() {
                fs::create_dir(&saved).map_err(|e| e.to_string())?;
                // Write identity before any bytes; never truncate matching metadata during a resumed attempt.
                fs::write(saved.join("identity"), identity).map_err(|e| e.to_string())?;
            }
            let mut source = json!({"protocolVersion":1,"type":"progress","phase":"source",
                "source":package.source,"version":package.tag});
            if let Some(notes) = &package.notes { source["notes"] = json!(notes); }
            if let Some(reason) = &package.reason { source["reason"] = json!(reason); }
            emit(source)?;
            log(&format!("prepare source={} target={}", package.source, package.tag));
            let total = package.size;
            let mut progress = |bytes, speed| emit(json!({"protocolVersion":1,"type":"progress",
                "phase":"download","bytes":bytes,"total":total,"bytesPerSecond":speed}));
            let fallback = package.source == MIRRORCHYAN;
            match download(Download { url: &package.url, path: &zip_path, size: package.size, fallback,
                cancelled, progress: &mut progress }) {
                Ok(()) => break,
                // Refused by Mirror酱 after the download started: the same version comes from GitHub instead.
                Err(DownloadError::Rejected(status) | DownloadError::ResumeUnsupported(status))
                    if fallback && (400..500).contains(&status) => {
                    log(&format!("prepare fallback=github reason=download_rejected http={status}"));
                    let notes = package.notes.take().filter(|notes| !notes.trim().is_empty());
                    package = github_package(&project, &package.tag, notes, "Mirror酱 拒绝了下载请求".into(),
                        &mut fetch, log)?;
                }
                Err(error) => return Err(error.to_string()),
            }
        }
        interrupted(cancelled)?;
        let mut input = File::open(&zip_path).map_err(|e| e.to_string())?;
        let mut hash = Sha256::new();
        let mut buffer = [0u8; 81920];
        loop {
            interrupted(cancelled)?;
            let count = input.read(&mut buffer).map_err(|e| e.to_string())?;
            if count == 0 { break; }
            hash.update(&buffer[..count]);
        }
        let size = input.metadata().map_err(|e| e.to_string())?.len();
        drop(input);
        if size != package.size || !format!("{:x}", hash.finalize()).eq_ignore_ascii_case(&package.sha256) {
            files::remove(&saved)?;
            return Err("更新包长度或 SHA256 不符，请重新检查并下载。".into());
        }
        emit(json!({"protocolVersion":1,"type":"progress","phase":"validate"}))?;
        let payload = work.join("payload");
        extract(&zip_path, &payload, cancelled)?;
        validate(&payload, &package.tag, &project.name)?;
        interrupted(cancelled)?;
        files::remove(&saved)?;
        let token = format!("{}-{}", std::process::id(),
            std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos());
        // Ephemeral capability, never read by GUI and never recovered on GUI startup.
        fs::write(work.join("prepared"), &token).map_err(|e| e.to_string())?;
        // The final version and notes correct any source progress the GUI received late or not at all.
        let mut result = json!({"protocolVersion":1,"type":"result","operation":"prepare","status":"prepared",
            "reference":token,"source":package.source,"version":package.tag});
        if let Some(notes) = &package.notes { result["notes"] = json!(notes); }
        if let Some(reason) = &package.reason { result["reason"] = json!(reason); }
        Ok(result)
    })();
    if outcome.is_err() { let _ = clean_preparation(&work); }
    outcome
}

fn github_candidate(project: &Project, current: &Version, descriptor: Descriptor) -> Option<Package>
{
    let url = url::Url::parse(&descriptor.download_url).ok()?;
    let target = Version::parse(&descriptor.tag)?;
    let valid = descriptor.schema == 1
        && project.github.as_deref().and_then(repository).as_deref() == Some(&descriptor.repository)
        && target > *current
        && descriptor.name == crate::package_name(&project.name, &descriptor.tag)
        && descriptor.size != 0 && descriptor.size <= i64::MAX as u64
        && descriptor.sha256.len() == 64 && descriptor.sha256.bytes().all(|b| b.is_ascii_hexdigit())
        && crate::https_download(&url);
    valid.then(|| Package { source: GITHUB, tag: descriptor.tag, url: descriptor.download_url, size: descriptor.size,
        sha256: descriptor.sha256.to_ascii_lowercase(), notes: None, reason: None })
}

/// Ask Mirror酱 again for a fresh link to its latest version, or decide which version GitHub must provide instead.
#[allow(clippy::too_many_arguments)]
fn mirrorchyan_plan(
    project: &Project, rid: &str, current: &Version, channel: Channel, cdk: Option<&str>, candidate_tag: &str,
    fetch: &mut impl FnMut(&str) -> Result<HttpResponse, String>, log: &mut dyn FnMut(&str),
) -> Result<Plan, String>
{
    let Some(response) = fetch_mirrorchyan("prepare", rid, channel, cdk, fetch, log) else {
        log("prepare fallback=github reason=request_failed");
        return github_package(project, candidate_tag, None, "Mirror酱 暂时无法访问".into(), fetch, log)
            .map(Plan::Download);
    };
    let data = response.data.as_ref();
    let latest = data.and_then(|data| data.version_name.as_deref()).map(str::trim)
        .and_then(|name| Version::parse(name).map(|version| (name, version)));
    let notes = data.and_then(|data| data.release_note.clone());
    if let Some((name, version)) = &latest && version <= current {
        log(&format!("prepare source=mirrorchyan status=up_to_date target={name} mirrorchyan_code={}", response.code));
        return Ok(Plan::UpToDate);
    }
    if response.code == 0 && let Some((name, _)) = &latest
        && let Some(package) = data.and_then(MirrorChyanData::package) {
        return Ok(Plan::Download(Package { source: MIRRORCHYAN, tag: (*name).to_owned(), url: package.url,
            size: package.size, sha256: package.sha256, notes: Some(notes.unwrap_or_default()), reason: None }));
    }
    let (reason, log_reason) = match response.code {
        0 if latest.is_none() => ("Mirror酱 未提供有效的版本号".to_owned(), "unparseable_version"),
        0 => ("Mirror酱 未提供下载链接".to_owned(), "missing_download"),
        code => (mirrorchyan_error_message(code, response.msg.as_deref(), cdk), "mirrorchyan_error"),
    };
    log(&format!("prepare fallback=github reason={log_reason} mirrorchyan_code={}", response.code));
    // A newer version Mirror酱 named is the one to download; without one the checked candidate stands.
    let tag = latest.map_or(candidate_tag, |(name, _)| name);
    let notes = notes.filter(|notes| !notes.trim().is_empty());
    github_package(project, tag, notes, reason, fetch, log).map(Plan::Download)
}

fn github_package(
    project: &Project, tag: &str, notes: Option<String>, reason: String,
    fetch: &mut impl FnMut(&str) -> Result<HttpResponse, String>, log: &mut dyn FnMut(&str),
) -> Result<Package, String>
{
    let target = Version::parse(tag).ok_or("候选版本无效。")?;
    let Some(repository) = project.github.as_deref().and_then(repository) else {
        return Err(format!("{reason}，且没有可用的 GitHub 更新来源。"));
    };
    match fetch_github_same_tag(&repository, &project.name, tag, &target, fetch) {
        TagLookup::Found(update) => {
            let descriptor: Descriptor = update["descriptor"].as_str().and_then(|d| serde_json::from_str(d).ok())
                .ok_or("GitHub Release 更新信息无效。")?;
            let notes = notes.or_else(|| update["notes"].as_str().map(str::to_owned));
            Ok(Package { source: GITHUB, tag: descriptor.tag, url: descriptor.download_url, size: descriptor.size,
                sha256: descriptor.sha256, notes, reason: Some(reason) })
        }
        TagLookup::TagNotFound | TagLookup::MissingPackage => {
            log(&format!("prepare host=api.github.com error=missing_package target={tag}"));
            Err(format!("{reason}，且 GitHub 上没有 {tag} 的更新包。"))
        }
        TagLookup::Unreachable(detail) => {
            log(&format!("prepare host=api.github.com error={}", sanitize_log_detail(&detail)));
            Err(format!("{reason}，且 GitHub 暂时无法访问，请稍后重试。"))
        }
    }
}

fn clean_preparation(work: &Path) -> Result<(), String>
{
    for entry in fs::read_dir(work).map_err(|e| e.to_string())? {
        let entry = entry.map_err(|e| e.to_string())?;
        if entry.file_name() != "download" { files::remove(&entry.path())?; }
    }
    Ok(())
}

fn safe_part(part: &str) -> bool
{
    let stem = part.split('.').next().unwrap_or("").to_uppercase();
    let device = matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$")
        || ["COM", "LPT"].iter().any(|prefix| stem.strip_prefix(prefix)
            .is_some_and(|s| s.chars().count() == 1 && "0123456789¹²³".contains(s)));
    !part.is_empty() && part != "." && part != ".." && !part.ends_with(['.', ' ']) && !device
        && !part.chars().any(|c| c < ' ' || "<>:\"|?*".contains(c))
}

fn extract(zip: &Path, payload: &Path, cancelled: &AtomicBool) -> Result<(), String>
{
    let mut headers = File::open(zip).map_err(|e| e.to_string())?;
    let mut archive = zip::ZipArchive::new(File::open(zip).map_err(|e| e.to_string())?)
        .map_err(|e| e.to_string())?;
    headers.seek(SeekFrom::Start(archive.central_directory_start())).map_err(|e| e.to_string())?;
    let mut count = 0;
    loop {
        let mut signature = [0u8; 4];
        headers.read_exact(&mut signature).map_err(|e| e.to_string())?;
        if signature != *b"PK\x01\x02" { break; }
        let mut header = [0u8; 42];
        headers.read_exact(&mut header).map_err(|e| e.to_string())?;
        let length = [24, 26, 28].iter().map(|i| u16::from_le_bytes([header[*i], header[*i + 1]]) as i64)
            .sum::<i64>();
        headers.seek(SeekFrom::Current(length)).map_err(|e| e.to_string())?;
        count += 1;
    }
    // ZipArchive indexes by name and hides exact duplicates; reject those before using that index.
    if count != archive.len() { return Err("ZIP 含重复条目。".into()); }
    let mut seen: HashMap<String, bool> = HashMap::new();
    let mut entries = Vec::new();
    for index in 0..archive.len() {
        interrupted(cancelled)?;
        let file = archive.by_index(index).map_err(|e| e.to_string())?;
        let name = file.name().replace('\\', "/");
        let directory = name.ends_with('/');
        let relative = name.strip_suffix('/').unwrap_or(&name);
        let parts: Vec<_> = relative.split('/').collect();
        let kind = file.unix_mode().unwrap_or(0) & 0xf000;
        // DOS reparse attributes are independent of Unix mode in the central directory.
        headers.seek(SeekFrom::Start(file.central_header_start() + 38)).map_err(|e| e.to_string())?;
        let mut attributes = [0u8; 4];
        headers.read_exact(&mut attributes).map_err(|e| e.to_string())?;
        if parts.iter().any(|p| !safe_part(p)) || !matches!(kind, 0 | 0x8000 | 0x4000)
            || u32::from_le_bytes(attributes) & 0x400 != 0
            || (parts.len() == 1 && files::preserved(parts[0]) && !directory)
            || (kind == 0x4000 && !directory) || parts[0].eq_ignore_ascii_case("state")
            || seen.insert(relative.to_lowercase(), directory).is_some() {
            return Err("ZIP 含不安全路径、链接、运行态或重复条目。".into());
        }
        entries.push((relative.to_owned(), directory));
    }
    for (name, _) in &entries {
        let mut parent = name.as_str();
        while let Some((prefix, _)) = parent.rsplit_once('/') {
            if seen.get(&prefix.to_lowercase()) == Some(&false) { return Err("ZIP 文件/目录冲突。".into()); }
            parent = prefix;
        }
    }
    fs::create_dir(payload).map_err(|e| e.to_string())?;
    for (index, (name, directory)) in entries.iter().enumerate() {
        interrupted(cancelled)?;
        if files::preserved(name.split('/').next().unwrap()) { continue; }
        let destination = payload.join(name);
        if *directory {
            fs::create_dir_all(&destination).map_err(|e| e.to_string())?;
        } else {
            fs::create_dir_all(destination.parent().unwrap()).map_err(|e| e.to_string())?;
            let mut source = archive.by_index(index).map_err(|e| e.to_string())?;
            let mut output = File::create(&destination).map_err(|e| e.to_string())?;
            let mut buffer = [0u8; 81920];
            loop {
                interrupted(cancelled)?;
                let count = source.read(&mut buffer).map_err(|e| e.to_string())?;
                if count == 0 { break; }
                output.write_all(&buffer[..count]).map_err(|e| e.to_string())?;
            }
        }
    }
    Ok(())
}

// The package must be the installed project's own; what the project ships beyond the program is not checked.
fn validate(payload: &Path, tag: &str, project_name: &str) -> Result<(), String>
{
    let Some(layout) = files::layout(payload) else {
        return Err(format!("完整包缺少必需文件：{}.exe", files::LAYOUTS[0].app));
    };
    let (app, worker) = (layout.app, layout.worker);
    let required = [
        format!("{app}.exe"), format!("{app}.dll"), format!("{}.exe", layout.engine),
        format!("{app}.deps.json"), format!("{app}.runtimeconfig.json"),
        "libs/Wpf.Ui.dll".into(), format!("libs/{}.dll", layout.updates), format!("worker/{worker}.exe"),
        format!("worker/{worker}.dll"), format!("worker/{worker}.deps.json"),
        format!("worker/{worker}.runtimeconfig.json"),
        "worker/runtimes/win-x64/native/MaaFramework.dll".into(),
        "worker/runtimes/win-x64/native/MaaWin32ControlUnit.dll".into(),
    ];
    for file in required {
        if !payload.join(&file).is_file() { return Err(format!("完整包缺少必需文件：{file}")); }
    }
    let source = fs::read_to_string(payload.join("interface.json")).map_err(|e| e.to_string())?;
    let project: Project = serde_json::from_str(source.trim_start_matches('\u{feff}')).map_err(|e| e.to_string())?;
    if project.name != project_name || Version::parse(&project.version).is_none()
        || Version::parse(&project.version) != Version::parse(tag) {
        return Err("完整包产品名或版本与候选不一致。".into());
    }
    let config = fs::read_to_string(payload.join(format!("{app}.runtimeconfig.json"))).map_err(|e| e.to_string())?;
    let program_files = std::env::var_os("ProgramFiles").unwrap_or_else(|| "C:\\Program Files".into());
    require_frameworks(&config, &Path::new(&program_files).join("dotnet"))
}

// Installing cannot be undone, so a package this machine could not start is refused while the old version still
// works. Only framework-dependent packages list frameworks; a failure here keeps the download for the next attempt.
fn require_frameworks(runtimeconfig: &str, dotnet: &Path) -> Result<(), String>
{
    let config: Value = serde_json::from_str(runtimeconfig.trim_start_matches('\u{feff}')).map_err(|e| e.to_string())?;
    let Some(frameworks) = config["runtimeOptions"]["frameworks"].as_array() else { return Ok(()); };
    for framework in frameworks {
        let name = framework["name"].as_str().ok_or("完整包运行配置无效。")?;
        let version = framework["version"].as_str().ok_or("完整包运行配置无效。")?;
        let wanted = Version::parse(version).ok_or("完整包运行配置无效。")?;
        let major = version.split('.').next().unwrap_or_default();
        // The host rolls forward within a major version and does not pick a prerelease for a stable request.
        let installed = fs::read_dir(dotnet.join("shared").join(name)).into_iter().flatten().flatten().any(|entry| {
            let candidate = entry.file_name().to_string_lossy().into_owned();
            candidate.split('.').next() == Some(major) && Version::parse(&candidate).is_some_and(|v| v >= wanted)
        });
        if !installed {
            return Err(format!("新版本需要 .NET {major} 运行库（{name} {version}），这台电脑尚未安装。\
                请运行安装目录中的 DependencySetup_依赖库安装.bat，完成后重新下载更新，不会重复下载。"));
        }
    }
    Ok(())
}

#[cfg(test)]
#[test]
fn require_frameworks_follows_host_roll_forward()
{
    let dotnet = std::env::temp_dir().join(format!("frameworks-{}", std::process::id()));
    let config = |version: &str| json!({"runtimeOptions":{"frameworks":[
        {"name":"Microsoft.WindowsDesktop.App","version":version}]}}).to_string();
    assert!(require_frameworks(&config("10.0.0"), &dotnet).is_err(), "nothing installed");
    let shared = dotnet.join("shared/Microsoft.WindowsDesktop.App");
    fs::create_dir_all(shared.join("8.0.28")).unwrap();
    fs::create_dir_all(shared.join("10.0.0-rc.2.25502.107")).unwrap();
    assert!(require_frameworks(&config("10.0.0"), &dotnet).is_err(), "other major and prerelease do not count");
    fs::create_dir_all(shared.join("10.0.11")).unwrap();
    assert!(require_frameworks(&config("10.0.0"), &dotnet).is_ok());
    assert!(require_frameworks(&config("10.0.11"), &dotnet).is_ok());
    assert!(require_frameworks(&config("10.0.12"), &dotnet).is_err(), "older patch does not satisfy");
    assert!(require_frameworks(&config("11.0.0"), &dotnet).is_err());
    assert!(require_frameworks(r#"{"runtimeOptions":{"includedFrameworks":[]}}"#, &dotnet).is_ok(), "self-contained");
    assert!(require_frameworks("not json", &dotnet).is_err());
    fs::remove_dir_all(dotnet).unwrap();
}
