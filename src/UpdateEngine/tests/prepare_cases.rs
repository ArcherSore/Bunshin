use update_engine::{Download, DownloadError, HttpResponse};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::io::{Cursor, Write};
use std::sync::atomic::{AtomicBool, Ordering};

#[test]
fn prepare_validates_payload_and_preserves_installation()
{
    let root = std::env::temp_dir().join(format!("prepare-{}", std::process::id()));
    std::fs::create_dir_all(root.join("config")).unwrap();
    std::fs::write(root.join("config/user"), "keep").unwrap();
    std::fs::write(root.join("interface.json"),
        r#"{"name":"Sample","version":"1.0.0","github":"https://github.com/test/product"}"#).unwrap();
    let bytes = package(&[]);
    let descriptor = json!({"schema":1,"repository":"test/product","tag":"v2.0.0",
        "name":"Sample-win-x86_64-v2.0.0.zip","downloadUrl":"https://example.com/package.zip",
        "size":bytes.len(),"sha256":format!("{:x}",Sha256::digest(&bytes))}).to_string();
    let request = json!({"protocolVersion":1,"operation":"prepare","installation":root,
        "descriptor":descriptor}).to_string();
    let mut messages: Vec<Value> = Vec::new();
    let result = prepare(&request, |_| Ok(Box::new(Cursor::new(bytes))),
        &AtomicBool::new(false), &mut |message| { messages.push(message); Ok(()) });
    assert_eq!(result["type"], "result", "{result}");
    assert!(result["reference"].is_string());
    assert_eq!((&result["status"], &result["version"], &result["source"]), (&json!("prepared"), &json!("v2.0.0"),
        &json!("github")), "{result}");
    assert!(messages.iter().any(|m| m["phase"] == "source" && m["source"] == "github" && m["version"] == "v2.0.0"),
        "{messages:?}");
    assert!(messages.iter().any(|m| m["phase"] == "download"));
    assert_eq!(std::fs::read_to_string(root.join("config/user")).unwrap(), "keep");
    assert!(!root.join("config/default").exists());
    assert!(!root.join("cache/updater/download.zip").exists());
    // Optional cdk on stdin is accepted without changing GitHub package preparation.
    let bytes2 = package(&[]);
    let descriptor2 = json!({"schema":1,"repository":"test/product","tag":"v2.0.0",
        "name":"Sample-win-x86_64-v2.0.0.zip","downloadUrl":"https://example.com/package.zip",
        "size":bytes2.len(),"sha256":format!("{:x}",Sha256::digest(&bytes2))}).to_string();
    let request_with_cdk = json!({"protocolVersion":1,"operation":"prepare","installation":root,
        "descriptor":descriptor2,"cdk":"SECRET_PREPARE_CDK"}).to_string();
    let result_with_cdk = prepare(&request_with_cdk, |_| Ok(Box::new(Cursor::new(bytes2))),
        &AtomicBool::new(false), &mut |_| Ok(()));
    assert_eq!(result_with_cdk["type"], "result", "{result_with_cdk}");
    assert!(!result_with_cdk.to_string().contains("SECRET_PREPARE_CDK"));
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn prepare_rejects_unsafe_corrupt_cancelled_and_incomplete_downloads()
{
    use std::sync::atomic::Ordering;
    let root = std::env::temp_dir().join(format!("prepare-bad-{}", std::process::id()));
    std::fs::create_dir_all(root.join("cache/other")).unwrap();
    std::fs::write(root.join("cache/other/keep"), "keep").unwrap();
    std::fs::write(root.join("interface.json"),
        r#"{"name":"Sample","version":"1.0.0","github":"https://github.com/test/product"}"#).unwrap();
    for name in ["../escape", "/absolute", "C:/escape", "config/../escape", "config/NUL.txt",
        "cache/COM¹.txt", "file.", "file ", "state/id", "config", "resource/a/child"] {
        let bytes = package(&[name]);
        let request = prepare_request(&root, &bytes);
        let result = prepare(&request, |_| Ok(Box::new(Cursor::new(bytes))),
            &AtomicBool::new(false), &mut |_| Ok(()));
        assert_eq!(result["type"], "error", "{name}: {result}");
        assert!(result["message"].as_str().unwrap().contains("ZIP"), "{result}");
        assert!(!root.join("cache/updater/prepared").exists());
        assert_eq!(std::fs::read_to_string(root.join("cache/other/keep")).unwrap(), "keep");
    }
    let bytes = vec![1, 2, 3];
    let request = prepare_request(&root, &bytes);
    for data in [vec![1, 2], vec![3, 2, 1], vec![1, 2, 3, 4]] {
        let result = prepare(&request, |_| Ok(Box::new(Cursor::new(data))),
            &AtomicBool::new(false), &mut |_| Ok(()));
        assert_eq!(result["type"], "error");
    }
    let signal = AtomicBool::new(false);
    let result = prepare(&request, |_| Ok(Box::new(Cursor::new(bytes))), &signal,
        &mut |_| { signal.store(true, Ordering::Relaxed); Ok(()) });
    assert_eq!(result["type"], "cancelled");
    assert!(!root.join("cache/updater/prepared").exists());
    std::fs::create_dir_all(root.join("cache/updater/run")).unwrap();
    std::fs::write(root.join("cache/updater/run/old"), "old").unwrap();
    let result = prepare(&request, |_| {
        assert!(!root.join("cache/updater/run").exists());
        Err("network failure".into())
    }, &AtomicBool::new(false), &mut |_| Ok(()));
    assert_eq!(result["type"], "error");
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        std::fs::create_dir_all(root.join("cache/updater")).unwrap();
        let held = std::fs::OpenOptions::new().write(true).create(true).truncate(true).share_mode(0)
            .open(root.join("cache/updater/held")).unwrap();
        let result = prepare(&request, |_| panic!("cleanup failure must precede network"),
            &AtomicBool::new(false), &mut |_| Ok(()));
        assert_eq!(result["type"], "error");
        drop(held);
    }
    std::fs::remove_dir_all(root).unwrap();
}

fn prepare_request(root: &std::path::Path, bytes: &[u8]) -> String
{
    let descriptor = json!({"schema":1,"repository":"test/product","tag":"v2.0.0",
        "name":"Sample-win-x86_64-v2.0.0.zip","downloadUrl":"https://example.com/fixed.zip",
        "size":bytes.len(),"sha256":format!("{:x}",Sha256::digest(bytes))}).to_string();
    json!({"protocolVersion":1,"operation":"prepare","installation":root,"descriptor":descriptor}).to_string()
}

fn package(extra: &[&str]) -> Vec<u8>
{
    package_without(extra, "")
}

fn package_without(extra: &[&str], omitted: &str) -> Vec<u8>
{
    package_with_config(extra, omitted, r#"{"runtimeOptions":{"includedFrameworks":[]}}"#)
}

// The fixture carries no .NET runtime files: their presence is the package's choice, not an Engine rule.
fn package_with_config(extra: &[&str], omitted: &str, runtimeconfig: &str) -> Vec<u8>
{
    package_for(("Bunshin", "update-engine", "Updates", "Bunshin.Worker"), extra, omitted, runtimeconfig)
}

fn package_version(version: &str) -> Vec<u8>
{
    package_layout_version(("Bunshin", "update-engine", "Updates", "Bunshin.Worker"), &[], "",
        r#"{"runtimeOptions":{"includedFrameworks":[]}}"#, version)
}

// (launcher, engine, updates library, worker) names of one package layout.
fn package_for(layout: (&str, &str, &str, &str), extra: &[&str], omitted: &str, runtimeconfig: &str) -> Vec<u8>
{
    package_layout_version(layout, extra, omitted, runtimeconfig, "2.0.0")
}

fn package_layout_version(
    layout: (&str, &str, &str, &str), extra: &[&str], omitted: &str, runtimeconfig: &str, version: &str,
) -> Vec<u8>
{
    let (app, engine, updates, worker) = layout;
    let mut zip = zip::ZipWriter::new(Cursor::new(Vec::new()));
    let files = [format!("{app}.exe"), format!("{app}.dll"), format!("{engine}.exe"),
        format!("{app}.deps.json"), format!("{app}.runtimeconfig.json"),
        "libs/Wpf.Ui.dll".into(), format!("libs/{updates}.dll"),
        format!("worker/{worker}.exe"), format!("worker/{worker}.dll"),
        format!("worker/{worker}.deps.json"), format!("worker/{worker}.runtimeconfig.json"),
        "worker/runtimes/win-x64/native/MaaFramework.dll".into(),
        "worker/runtimes/win-x64/native/MaaWin32ControlUnit.dll".into(),
        "resource/a".into(), "config/default".into()];
    for file in files {
        if file == omitted { continue; }
        zip.start_file(&file, zip::write::SimpleFileOptions::default()).unwrap();
        let body = if file == format!("{app}.runtimeconfig.json") { runtimeconfig.as_bytes() } else { b"new" };
        zip.write_all(body).unwrap();
    }
    zip.start_file("interface.json", zip::write::SimpleFileOptions::default()).unwrap();
    zip.write_all(json!({"name":"Sample","version":version,"github":"https://github.com/test/product"})
        .to_string().as_bytes()).unwrap();
    for name in extra {
        zip.start_file(*name, zip::write::SimpleFileOptions::default()).unwrap();
        zip.write_all(b"bad").unwrap();
    }
    zip.finish().unwrap().into_inner()
}

#[test]
fn prepare_rejects_missing_gui_and_worker_startup_dependencies()
{
    let root = std::env::temp_dir().join(format!("prepare-runtime-{}", std::process::id()));
    std::fs::create_dir_all(&root).unwrap();
    std::fs::write(root.join("interface.json"),
        r#"{"name":"Sample","version":"1.0.0","github":"https://github.com/test/product"}"#).unwrap();
    for omitted in ["Bunshin.deps.json", "Bunshin.runtimeconfig.json",
        "libs/Wpf.Ui.dll", "libs/Updates.dll",
        "worker/Bunshin.Worker.deps.json", "worker/Bunshin.Worker.runtimeconfig.json"] {
        let bytes = package_without(&[], omitted);
        let request = prepare_request(&root, &bytes);
        let result = prepare(&request, |_| Ok(Box::new(Cursor::new(bytes))),
            &AtomicBool::new(false), &mut |_| Ok(()));
        assert_eq!(result["type"], "error", "{omitted}: {result}");
        assert!(result["message"].as_str().unwrap().contains(omitted), "{result}");
        assert!(!root.join("cache/updater/prepared").exists());
    }
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn prepare_refuses_a_package_this_machine_cannot_start_and_keeps_the_download()
{
    let root = installation("runtime-missing");
    let bytes = package_with_config(&[], "", r#"{"runtimeOptions":{"frameworks":[
        {"name":"Microsoft.WindowsDesktop.App","version":"99.0.0"}]}}"#);
    let request = prepare_request(&root, &bytes);
    let result = prepare(&request, |_| Ok(Box::new(Cursor::new(bytes))), &AtomicBool::new(false), &mut |_| Ok(()));
    assert_eq!(result["type"], "error", "{result}");
    assert!(result["message"].as_str().unwrap().contains("DependencySetup"), "{result}");
    assert!(!root.join("cache/updater/prepared").exists());
    assert!(!root.join("cache/updater/payload").exists());
    // After installing the runtime, retrying must not download the package again.
    assert!(root.join("cache/updater/download/package.part").exists());
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn prepare_rejects_duplicate_entries_and_links_in_otherwise_complete_packages()
{
    let root = std::env::temp_dir().join(format!("zip-types-{}", std::process::id()));
    std::fs::create_dir_all(&root).unwrap();
    std::fs::write(root.join("interface.json"),
        r#"{"name":"Sample","version":"1.0.0","github":"https://github.com/test/product"}"#).unwrap();
    for mode in ["duplicate", "case", "symlink", "reparse"] {
        let mut bytes = package(&["resource/b"]);
        if mode == "duplicate" || mode == "case" {
            let replacement = if mode == "duplicate" { b"resource/a" } else { b"RESOURCE/A" };
            for offset in 0..bytes.len() - 10 {
                if &bytes[offset..offset + 10] == b"resource/b" {
                    bytes[offset..offset + 10].copy_from_slice(replacement);
                }
            }
        } else {
            let archive = zip::ZipArchive::new(Cursor::new(&bytes)).unwrap();
            let offset = archive.central_directory_start() as usize;
            drop(archive);
            if mode == "symlink" {
                bytes[offset + 5] = 3;
                bytes[offset + 38..offset + 42].copy_from_slice(&(0xa000u32 << 16).to_le_bytes());
            } else {
                bytes[offset + 38..offset + 42].copy_from_slice(&0x400u32.to_le_bytes());
            }
        }
        let request = prepare_request(&root, &bytes);
        let result = prepare(&request, |_| Ok(Box::new(Cursor::new(bytes))),
            &AtomicBool::new(false), &mut |_| Ok(()));
        assert_eq!(result["type"], "error", "{mode}: {result}");
        assert!(result["message"].as_str().unwrap().contains("ZIP"), "{result}");
    }
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn prepare_process_abandons_work_when_gui_pipe_closes()
{
    use std::process::{Command, Stdio};
    let root = std::env::temp_dir().join(format!("prepare-eof-{}", std::process::id()));
    std::fs::create_dir_all(&root).unwrap();
    std::fs::write(root.join("interface.json"),
        r#"{"name":"Sample","version":"1.0.0","github":"https://github.com/test/product"}"#).unwrap();
    let mut child = Command::new(env!("CARGO_BIN_EXE_update-engine"))
        .stdin(Stdio::piped()).stdout(Stdio::piped()).spawn().unwrap();
    writeln!(child.stdin.take().unwrap(), "{}", prepare_request(&root, &[1])).unwrap();
    let output = child.wait_with_output().unwrap();
    let lines = String::from_utf8(output.stdout).unwrap();
    assert!(lines.lines().any(|line| serde_json::from_str::<Value>(line).unwrap()["type"] == "cancelled"), "{lines}");
    assert!(!root.join("cache/updater/prepared").exists());
    std::fs::remove_dir_all(root).unwrap();
}

fn installation(name: &str) -> std::path::PathBuf
{
    let root = std::env::temp_dir().join(format!("resume-{name}-{}", std::process::id()));
    std::fs::create_dir_all(&root).unwrap();
    std::fs::write(root.join("interface.json"),
        r#"{"name":"Sample","version":"1.0.0","github":"https://github.com/test/product"}"#).unwrap();
    root
}

// Existing package fixtures replace only transport; cache and validation use production prepare.
fn prepare(
    request: &str, source: impl FnOnce(&str) -> Result<Box<dyn std::io::Read>, String>,
    cancelled: &AtomicBool, emit: &mut dyn FnMut(Value) -> Result<(), String>,
) -> Value
{
    let mut source = Some(source);
    engine_prepare(request, |download: Download<'_>| {
        let mut input = source.take().expect("a GitHub candidate downloads once")(download.url)?;
        (download.progress)(0, 0.0)?;
        if download.cancelled.load(Ordering::Relaxed) { return Err("cancelled".into()); }
        let mut output = std::fs::File::create(download.path).map_err(|e| e.to_string())?;
        std::io::copy(&mut input, &mut output).map_err(|e| e.to_string())?;
        Ok(())
    }, cancelled, emit)
}

// A GitHub candidate carries its own link, so preparing it makes no metadata request.
fn engine_prepare(
    request: &str, download: impl FnMut(Download<'_>) -> Result<(), DownloadError>,
    cancelled: &AtomicBool, emit: &mut dyn FnMut(Value) -> Result<(), String>,
) -> Value
{
    update_engine::prepare(request, |url: &str| -> Result<HttpResponse, String> {
        panic!("unexpected metadata request: {url}")
    }, download, cancelled, emit, &mut |_| {})
}
#[test]
fn prepare_keeps_interrupted_bytes_and_reuses_only_the_same_candidate()
{
    let root = installation("cache");
    let bytes = package(&[]);
    let request = prepare_request(&root, &bytes);
    let part = root.join("cache/updater/download/package.part");
    for cancel in [false, true] {
        let signal = AtomicBool::new(false);
        let failed = engine_prepare(&request, |download| {
            std::fs::write(download.path, &bytes[..100]).unwrap();
            signal.store(cancel, Ordering::Relaxed);
            Err("interrupted".into())
        }, &signal, &mut |_| Ok(()));
        assert_eq!(failed["type"], if cancel { "cancelled" } else { "error" });
        assert_eq!(std::fs::read(&part).unwrap(), bytes[..100]);
        assert!(!root.join("cache/updater/prepared").exists());
        let resumed = engine_prepare(&request, |download| {
            assert_eq!(std::fs::read(download.path).unwrap(), bytes[..100]);
            let mut file = std::fs::OpenOptions::new().append(true).open(download.path).unwrap();
            file.write_all(&bytes[100..]).unwrap();
            Ok(())
        }, &AtomicBool::new(false), &mut |_| Ok(()));
        assert_eq!(resumed["type"], "result", "{resumed}");
        assert!(!part.exists());
    }
    // A changed SHA256 must discard partial bytes even when version/name/size stay the same.
    let _ = engine_prepare(&request, |download| {
        std::fs::write(download.path, b"old candidate").unwrap();
        Err("interrupted".into())
    }, &AtomicBool::new(false), &mut |_| Ok(()));
    let mut changed: Value = serde_json::from_str(&request).unwrap();
    let mut descriptor: Value = serde_json::from_str(changed["descriptor"].as_str().unwrap()).unwrap();
    descriptor["sha256"] = json!("0".repeat(64));
    changed["descriptor"] = json!(descriptor.to_string());
    let _ = engine_prepare(&changed.to_string(), |download| {
        assert!(!download.path.exists());
        Err("different candidate".into())
    }, &AtomicBool::new(false), &mut |_| Ok(()));
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn complete_cache_is_verified_and_corruption_is_discarded()
{
    let root = installation("hash");
    let bytes = package(&[]);
    let request = prepare_request(&root, &bytes);
    for corrupt in [true, false] {
        let _ = engine_prepare(&request, |download| {
            let mut cached = bytes.clone();
            if corrupt { cached[0] ^= 1; }
            std::fs::write(download.path, cached).unwrap();
            Err("process exited after final write".into())
        }, &AtomicBool::new(false), &mut |_| Ok(()));
        // download() must use the complete file without contacting example.com.
        let result = engine_prepare(&request, update_engine::download,
            &AtomicBool::new(false), &mut |_| Ok(()));
        assert_eq!(result["type"], if corrupt { "error" } else { "result" }, "{result}");
        if corrupt { assert!(result["message"].as_str().unwrap().contains("SHA256")); }
        assert!(!root.join("cache/updater/download").exists());
    }
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn concurrent_prepare_cannot_replace_an_active_download()
{
    let root = installation("lock");
    std::fs::create_dir_all(root.join("cache")).unwrap();
    let lock = std::fs::File::create(root.join("cache/updater.lock")).unwrap();
    lock.lock().unwrap();
    let result = engine_prepare(&prepare_request(&root, &package(&[])), |_| panic!("locked"),
        &AtomicBool::new(false), &mut |_| Ok(()));
    assert_eq!(result["type"], "error");
    assert!(result["message"].as_str().unwrap().contains("已有更新准备"));
    drop(lock);
    std::fs::remove_dir_all(root).unwrap();
}

// Installed copies from before the rename to Bunshin still receive packages of either layout.
#[test]
fn prepare_accepts_the_layout_from_before_the_rename()
{
    let root = std::env::temp_dir().join(format!("prepare-legacy-{}", std::process::id()));
    std::fs::create_dir_all(&root).unwrap();
    std::fs::write(root.join("interface.json"),
        r#"{"name":"Sample","version":"1.0.0","github":"https://github.com/test/product"}"#).unwrap();
    let legacy = ("NarutoAutoGUI", "maanop-update-engine", "NarutoAutoGUI.Updates", "NarutoAutoWorker");
    let bytes = package_for(legacy, &[], "", r#"{"runtimeOptions":{"includedFrameworks":[]}}"#);
    let request = prepare_request(&root, &bytes);
    let result = prepare(&request, |_| Ok(Box::new(Cursor::new(bytes))),
        &AtomicBool::new(false), &mut |_| Ok(()));
    assert_eq!(result["type"], "result", "{result}");
    std::fs::remove_dir_all(root).unwrap();
}

// The engine updates the installed project and nothing else.
#[test]
fn prepare_rejects_a_package_of_another_project()
{
    let root = std::env::temp_dir().join(format!("prepare-other-{}", std::process::id()));
    std::fs::create_dir_all(&root).unwrap();
    std::fs::write(root.join("interface.json"),
        r#"{"name":"Other","version":"1.0.0","github":"https://github.com/test/product"}"#).unwrap();
    let bytes = package(&[]);
    let descriptor = json!({"schema":1,"repository":"test/product","tag":"v2.0.0",
        "name":"Other-win-x86_64-v2.0.0.zip","downloadUrl":"https://example.com/package.zip",
        "size":bytes.len(),"sha256":format!("{:x}",Sha256::digest(&bytes))}).to_string();
    let request = json!({"protocolVersion":1,"operation":"prepare","installation":root,
        "descriptor":descriptor}).to_string();
    let result = prepare(&request, |_| Ok(Box::new(Cursor::new(bytes))),
        &AtomicBool::new(false), &mut |_| Ok(()));
    assert_eq!(result["type"], "error", "{result}");
    assert!(result["message"].as_str().unwrap().contains("产品名"), "{result}");
    assert!(!root.join("cache/updater/prepared").exists());
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn prepare_accepts_update_channel_and_rejects_invalid_channel()
{
    let root = installation("channel");
    let stable_bytes = package(&[]);
    let stable_descriptor = json!({"schema":1,"repository":"test/product","tag":"v2.0.0",
        "name":"Sample-win-x86_64-v2.0.0.zip","downloadUrl":"https://example.com/stable.zip",
        "size":stable_bytes.len(),"sha256":format!("{:x}",Sha256::digest(&stable_bytes))}).to_string();
    let stable_request = json!({"protocolVersion":1,"operation":"prepare","installation":root,
        "descriptor":stable_descriptor,"channel":"stable"}).to_string();
    let stable_result = prepare(&stable_request, |_| Ok(Box::new(Cursor::new(stable_bytes.clone()))),
        &AtomicBool::new(false), &mut |_| Ok(()));
    assert_eq!(stable_result["type"], "result", "{stable_result}");

    let mut beta_zip = zip::ZipWriter::new(Cursor::new(Vec::new()));
    let mut reader = zip::ZipArchive::new(Cursor::new(&stable_bytes)).unwrap();
    for index in 0..reader.len() {
        let mut entry = reader.by_index(index).unwrap();
        let name = entry.name().to_owned();
        beta_zip.start_file(&name, zip::write::SimpleFileOptions::default()).unwrap();
        if name == "interface.json" {
            beta_zip.write_all(br#"{"name":"Sample","version":"2.0.0-beta.1","github":"https://github.com/test/product"}"#).unwrap();
        } else {
            std::io::copy(&mut entry, &mut beta_zip).unwrap();
        }
    }
    let beta_bytes = beta_zip.finish().unwrap().into_inner();
    let beta_descriptor = json!({"schema":1,"repository":"test/product","tag":"v2.0.0-beta.1",
        "name":"Sample-win-x86_64-v2.0.0-beta.1.zip","downloadUrl":"https://example.com/beta.zip",
        "size":beta_bytes.len(),"sha256":format!("{:x}",Sha256::digest(&beta_bytes))}).to_string();
    let beta_request = json!({"protocolVersion":1,"operation":"prepare","installation":root,
        "descriptor":beta_descriptor,"channel":"beta"}).to_string();
    let beta_result = prepare(&beta_request, |_| Ok(Box::new(Cursor::new(beta_bytes))),
        &AtomicBool::new(false), &mut |_| Ok(()));
    assert_eq!(beta_result["type"], "result", "{beta_result}");

    let invalid_request = json!({"protocolVersion":1,"operation":"prepare","installation":root,
        "descriptor":stable_descriptor,"channel":"alpha"}).to_string();
    let invalid_result = engine_prepare(&invalid_request, |_| panic!("invalid channel must not download"),
        &AtomicBool::new(false), &mut |_| Ok(()));
    assert_eq!(invalid_result["type"], "error", "{invalid_result}");
    std::fs::remove_dir_all(root).unwrap();
}

const MIRROR_LINK: &str = "https://cdn.mirror.example/Sample.zip?cdk=SECRET-CDK&sig=SIGNED";

fn github_link(tag: &str) -> String
{
    format!("https://github.com/test/product/releases/download/{tag}/package.zip")
}

fn mirror_installation(name: &str) -> std::path::PathBuf
{
    let root = std::env::temp_dir().join(format!("mirror-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).unwrap();
    std::fs::write(root.join("interface.json"), r#"{"name":"Sample","version":"1.0.0",
        "github":"https://github.com/test/product","mirrorchyan_rid":"SampleRid"}"#).unwrap();
    root
}

fn reply(status: u16, body: Value) -> Result<HttpResponse, String>
{
    Ok(HttpResponse { status, body: body.to_string() })
}

fn mirror_reply(version: &str, bytes: Option<&[u8]>, notes: &str) -> Value
{
    let mut data = json!({"version_name": version, "release_note": notes});
    if let Some(bytes) = bytes {
        data["url"] = json!(MIRROR_LINK);
        data["sha256"] = json!(format!("{:x}", Sha256::digest(bytes)));
        data["filesize"] = json!(bytes.len());
    }
    json!({"code": 0, "msg": "success", "data": data})
}

fn github_release(tag: &str, bytes: &[u8]) -> Value
{
    json!({"tag_name": tag, "draft": false, "prerelease": false, "body": "GitHub 说明", "assets": [
        {"name": format!("Sample-win-x86_64-{tag}.zip"), "size": bytes.len(), "browser_download_url": github_link(tag),
         "digest": format!("sha256:{:x}", Sha256::digest(bytes))}]})
}

// The candidate comes from a production check that saw a complete Mirror酱 download.
fn mirror_candidate(root: &std::path::Path) -> String
{
    let check = json!({"protocolVersion":1,"operation":"check","installation":root,"cdk":"SECRET-CDK"}).to_string();
    let result = update_engine::execute(&check, |_| reply(200, mirror_reply("v2.0.0", Some(&[1, 2, 3]), "检查时说明")));
    assert_eq!(result["source"], "mirrorchyan", "{result}");
    result["update"]["descriptor"].as_str().unwrap().to_owned()
}

fn mirror_request(root: &std::path::Path, descriptor: &str) -> String
{
    json!({"protocolVersion":1,"operation":"prepare","installation":root,"descriptor":descriptor,
        "channel":"stable","cdk":"SECRET-CDK"}).to_string()
}

struct Prepared
{
    result: Value,
    messages: Vec<Value>,
    logs: Vec<String>,
    // (url, whether another source may take over, bytes already cached when the download started)
    downloads: Vec<(String, bool, Vec<u8>)>,
}

impl Prepared
{
    fn sources(&self) -> Vec<&Value>
    {
        self.messages.iter().filter(|message| message["phase"] == "source").collect()
    }

    fn assert_no_secrets(&self)
    {
        let texts = std::iter::once(self.result.to_string()).chain(self.messages.iter().map(Value::to_string))
            .chain(self.logs.iter().cloned());
        for text in texts {
            for forbidden in ["SECRET-CDK", "cdn.mirror.example", "SIGNED", "/api/resources"] {
                assert!(!text.contains(forbidden), "leaked `{forbidden}`: {text}");
            }
        }
    }
}

fn prepare_mirror(
    request: &str, mut fetch: impl FnMut(&str) -> Result<HttpResponse, String>,
    mut serve: impl FnMut(&str, &std::path::Path) -> Result<(), DownloadError>,
) -> Prepared
{
    let (mut messages, mut logs, mut downloads) = (Vec::new(), Vec::new(), Vec::new());
    let result = update_engine::prepare(request, &mut fetch, |download: Download<'_>| {
        downloads.push((download.url.to_owned(), download.fallback, std::fs::read(download.path).unwrap_or_default()));
        serve(download.url, download.path)
    }, &AtomicBool::new(false), &mut |message| { messages.push(message); Ok(()) },
        &mut |line| logs.push(line.to_owned()));
    Prepared { result, messages, logs, downloads }
}

fn is_mirror(url: &str) -> bool
{
    url.starts_with("https://mirrorchyan.com/api/resources/SampleRid/latest?")
        || url.starts_with("https://mirrorchyan.net/api/resources/SampleRid/latest?")
}

#[test]
fn prepare_from_mirrorchyan_takes_a_fresh_link_and_the_latest_version()
{
    let root = mirror_installation("fresh");
    let descriptor = mirror_candidate(&root);
    assert!(!descriptor.contains("SECRET-CDK") && !descriptor.contains("cdn.mirror.example"), "{descriptor}");
    let bytes = package_version("2.1.0");
    let mut requests = Vec::new();
    let prepared = prepare_mirror(&mirror_request(&root, &descriptor), |url| {
        requests.push(url.to_owned());
        reply(200, mirror_reply("v2.1.0", Some(&bytes), "2.1 说明"))
    }, |url, path| {
        assert_eq!(url, MIRROR_LINK);
        std::fs::write(path, &bytes).map_err(|e| e.to_string().into())
    });
    assert_eq!(requests, ["https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable\
        &os=windows&arch=amd64&cdk=SECRET-CDK"]);
    let result = &prepared.result;
    assert_eq!((&result["status"], &result["version"], &result["notes"], &result["source"]),
        (&json!("prepared"), &json!("v2.1.0"), &json!("2.1 说明"), &json!("mirrorchyan")), "{result}");
    assert!(result["reference"].is_string() && result.get("reason").is_none(), "{result}");
    assert_eq!(prepared.downloads.len(), 1);
    assert!(prepared.downloads[0].1, "a Mirror酱 download leaves 4xx answers to the GitHub fallback");
    let sources = prepared.sources();
    assert_eq!(sources.len(), 1, "{:?}", prepared.messages);
    assert_eq!((&sources[0]["source"], &sources[0]["version"], &sources[0]["notes"]),
        (&json!("mirrorchyan"), &json!("v2.1.0"), &json!("2.1 说明")));
    assert!(prepared.logs.iter().any(|line| line.contains("source=mirrorchyan") && line.contains("v2.1.0")),
        "{:?}", prepared.logs);
    prepared.assert_no_secrets();
    assert!(root.join("cache/updater/prepared").exists());
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn prepare_from_mirrorchyan_reports_up_to_date_when_the_latest_is_not_newer()
{
    let root = mirror_installation("latest");
    let descriptor = mirror_candidate(&root);
    for version in ["v1.0.0", "v0.9.0"] {
        let prepared = prepare_mirror(&mirror_request(&root, &descriptor),
            |_| reply(200, mirror_reply(version, Some(&[1, 2, 3]), "")),
            |_, _| panic!("an installation that is up to date downloads nothing"));
        assert_eq!(prepared.result["type"], "result", "{}", prepared.result);
        assert_eq!(prepared.result["status"], "upToDate", "{}", prepared.result);
        assert!(prepared.result.get("reference").is_none());
        assert!(!root.join("cache/updater/prepared").exists());
    }
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn prepare_takes_the_same_version_from_github_when_mirrorchyan_gives_no_link()
{
    let root = mirror_installation("no-link");
    let descriptor = mirror_candidate(&root);
    // (case, Mirror酱 answer, version expected from GitHub, reason fragment, expected notes)
    let unreachable = |_: &str| Err::<HttpResponse, String>(
        "curl(7): could not connect https://mirrorchyan.com/api/resources/SampleRid/latest?cdk=SECRET-CDK".into());
    let expired = |url: &str| if url.starts_with("https://mirrorchyan.com/") {
        reply(403, json!({"code": 7001, "msg": "KEY_EXPIRED", "data": {"version_name": "v2.1.0", "release_note": "2.1 说明"}}))
    } else {
        Err("backup offline".into())
    };
    let bytes_for_missing_sha = package_version("2.1.0");
    let missing_sha = |_: &str| {
        let mut body = mirror_reply("v2.1.0", Some(&bytes_for_missing_sha), "2.1 说明");
        body["data"].as_object_mut().unwrap().remove("sha256");
        reply(200, body)
    };
    type MirrorAnswer<'a> = &'a dyn Fn(&str) -> Result<HttpResponse, String>;
    let cases: [(&str, MirrorAnswer, &str, &str, &str); 3] = [
        ("unreachable", &unreachable, "v2.0.0", "Mirror酱", "GitHub 说明"),
        ("expired", &expired, "v2.1.0", "CDK 已过期", "2.1 说明"),
        ("missing-sha", &missing_sha, "v2.1.0", "下载链接", "2.1 说明"),
    ];
    for (case, mirror, version, reason, notes) in cases {
        let bytes = package_version(version.trim_start_matches('v'));
        let tag_url = format!("https://api.github.com/repos/test/product/releases/tags/{version}");
        let prepared = prepare_mirror(&mirror_request(&root, &descriptor), |url| {
            if is_mirror(url) { mirror(url) }
            else if url == tag_url { reply(200, github_release(version, &bytes)) }
            else { panic!("{case}: unexpected URL {url}") }
        }, |url, path| {
            assert_eq!(url, github_link(version), "{case}");
            std::fs::write(path, &bytes).map_err(|e| e.to_string().into())
        });
        let result = &prepared.result;
        assert_eq!((&result["status"], &result["version"], &result["source"], &result["notes"]),
            (&json!("prepared"), &json!(version), &json!("github"), &json!(notes)), "{case}: {result}");
        assert!(result["reason"].as_str().unwrap_or_default().contains(reason), "{case}: {result}");
        assert_eq!(prepared.downloads.len(), 1, "{case}");
        let sources = prepared.sources();
        assert_eq!(sources.len(), 1, "{case}: {:?}", prepared.messages);
        assert_eq!((&sources[0]["source"], &sources[0]["version"]), (&json!("github"), &json!(version)), "{case}");
        assert!(sources[0]["reason"].as_str().unwrap_or_default().contains(reason), "{case}: {}", sources[0]);
        assert!(prepared.logs.iter().any(|line| line.contains("fallback=github")), "{case}: {:?}", prepared.logs);
        prepared.assert_no_secrets();
    }

    // GitHub has no package for the version Mirror酱 named, or cannot be reached: the download fails with both reasons.
    for (github, fragment) in [(reply(404, json!({"message": "Not Found"})), "v2.1.0"),
        (Err("curl(6): https://api.github.com/?x=1".to_owned()), "GitHub")] {
        let prepared = prepare_mirror(&mirror_request(&root, &descriptor),
            |url| if is_mirror(url) { expired(url) } else { github.clone() },
            |_, _| panic!("nothing to download"));
        assert_eq!(prepared.result["type"], "error", "{}", prepared.result);
        let message = prepared.result["message"].as_str().unwrap();
        assert!(message.contains("CDK 已过期") && message.contains(fragment), "{message}");
        prepared.assert_no_secrets();
    }
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn prepare_switches_to_github_when_mirrorchyan_refuses_the_started_download()
{
    let root = mirror_installation("rejected");
    let descriptor = mirror_candidate(&root);
    let bytes = package_version("2.0.0");
    let other_bytes = package_layout_version(("Bunshin", "update-engine", "Updates", "Bunshin.Worker"),
        &["resource/github-only"], "", r#"{"runtimeOptions":{"includedFrameworks":[]}}"#, "2.0.0");
    let tag_url = "https://api.github.com/repos/test/product/releases/tags/v2.0.0";
    // (refusal, GitHub package, bytes GitHub's download must start from)
    let cases = [
        (DownloadError::Rejected(403), &bytes, bytes[..100].to_vec()),
        (DownloadError::Rejected(408), &bytes, bytes[..100].to_vec()),
        (DownloadError::Rejected(429), &other_bytes, Vec::new()),
        (DownloadError::ResumeUnsupported(416), &bytes, Vec::new()),
    ];
    for (refusal, github_bytes, resumed) in cases {
        let prepared = prepare_mirror(&mirror_request(&root, &descriptor), |url| {
            if is_mirror(url) { reply(200, mirror_reply("v2.0.0", Some(&bytes), "Mirror 说明")) }
            else if url == tag_url { reply(200, github_release("v2.0.0", github_bytes)) }
            else { panic!("unexpected URL {url}") }
        }, |url, path| {
            if url == MIRROR_LINK {
                let kept: &[u8] = if refusal == DownloadError::ResumeUnsupported(416) { &[] } else { &bytes[..100] };
                std::fs::write(path, kept).unwrap();
                return Err(refusal.clone());
            }
            assert_eq!(url, github_link("v2.0.0"));
            std::fs::write(path, github_bytes).map_err(|e| e.to_string().into())
        });
        let result = &prepared.result;
        assert_eq!((&result["status"], &result["source"], &result["version"]),
            (&json!("prepared"), &json!("github"), &json!("v2.0.0")), "{refusal:?}: {result}");
        assert!(result["reason"].as_str().is_some_and(|reason| reason.contains("Mirror酱")), "{result}");
        assert_eq!(prepared.downloads.len(), 2, "{refusal:?}");
        assert!(!prepared.downloads[1].1, "GitHub is the last source");
        // The cache resumes only when GitHub's size and SHA256 match the bytes Mirror酱 left.
        assert_eq!(prepared.downloads[1].2, resumed, "{refusal:?}");
        let sources: Vec<_> = prepared.sources().iter().map(|m| m["source"].as_str().unwrap().to_owned()).collect();
        assert_eq!(sources, ["mirrorchyan", "github"], "{refusal:?}");
        let status = match refusal { DownloadError::Rejected(s) | DownloadError::ResumeUnsupported(s) => s, _ => 0 };
        assert!(prepared.logs.iter().any(|line| line.contains("fallback=github") && line.contains(&format!("http={status}"))),
            "{:?}", prepared.logs);
        prepared.assert_no_secrets();
    }
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn prepare_keeps_mirrorchyan_after_a_network_failure_and_the_retry_resumes_there()
{
    let root = mirror_installation("network");
    let descriptor = mirror_candidate(&root);
    let bytes = package_version("2.0.0");
    let mirror_only = |url: &str| {
        assert!(is_mirror(url), "a network failure must not switch to GitHub: {url}");
        reply(200, mirror_reply("v2.0.0", Some(&bytes), ""))
    };
    let failed = prepare_mirror(&mirror_request(&root, &descriptor), mirror_only, |url, path| {
        assert_eq!(url, MIRROR_LINK);
        std::fs::write(path, &bytes[..100]).unwrap();
        Err(DownloadError::Failed("curl(28): Timeout was reached".into()))
    });
    assert_eq!(failed.result["type"], "error", "{}", failed.result);
    assert_eq!(failed.downloads.len(), 1);
    let retried = prepare_mirror(&mirror_request(&root, &descriptor), mirror_only, |url, path| {
        assert_eq!(url, MIRROR_LINK);
        std::fs::write(path, &bytes).map_err(|e| e.to_string().into())
    });
    assert_eq!(retried.result["source"], "mirrorchyan", "{}", retried.result);
    assert_eq!(retried.downloads[0].2, bytes[..100], "the retry resumes the Mirror酱 bytes");
    std::fs::remove_dir_all(root).unwrap();
}
