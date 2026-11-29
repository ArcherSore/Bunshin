use update_engine::{
    MAX_MESSAGE_BYTES, MAX_RELEASE_BYTES, error, execute, prepare, handoff, download, fetch,
};
use std::fs::OpenOptions;
use std::io::{self, BufRead, Read, Write};
use std::time::{Duration, Instant};
use std::sync::{Arc, atomic::{AtomicBool, Ordering}};
use serde_json::Value;

const CHECK_TIMEOUT: Duration = Duration::from_secs(30);

fn main()
{
    let mut line = String::new();
    let read = io::stdin().lock().take((MAX_MESSAGE_BYTES + 1) as u64).read_line(&mut line);
    let operation = serde_json::from_str::<Value>(&line).ok()
        .and_then(|v| v["operation"].as_str().map(str::to_owned)).unwrap_or_default();
    let response = match read {
        Ok(_) if line.ends_with('\n') && line.len() <= MAX_MESSAGE_BYTES && operation == "install" => {
            let args: Vec<_> = std::env::args().collect();
            let parent = if args.get(1).map(String::as_str) == Some("--install-copy") {
                args.get(2).and_then(|p| p.parse().ok())
            } else { None };
            handoff(&line, parent)
        }
        Ok(_) if line.ends_with('\n') && line.len() <= MAX_MESSAGE_BYTES && operation == "prepare" => {
            let cancelled = Arc::new(AtomicBool::new(false));
            let signal = cancelled.clone();
            std::thread::spawn(move || {
                let mut command = String::new();
                // EOF, malformed input and the one fixed cancel message all abandon preparation.
                let _ = io::stdin().lock().take((MAX_MESSAGE_BYTES + 1) as u64).read_line(&mut command);
                signal.store(true, Ordering::Relaxed);
            });
            prepare(&line, download, &cancelled, &mut emit)
        }
        Ok(_) if line.ends_with('\n') && line.len() <= MAX_MESSAGE_BYTES => {
            let deadline = Instant::now() + CHECK_TIMEOUT;
            execute(&line, |url| fetch_release(url, deadline))
        }
        _ => error("invalid_request", "更新命令无效或超出大小限制。"),
    };
    let failed = response["type"] == "error";
    if let Ok(request) = serde_json::from_str::<serde_json::Value>(&line)
        && let Some(installation) = request["installation"].as_str() {
        let path = std::path::Path::new(installation);
        let logs = path.join("logs");
        if path.is_absolute() && path.is_dir() && std::fs::create_dir_all(&logs).is_ok()
            && let Ok(mut file) = OpenOptions::new().create(true).append(true).open(logs.join("updater.log")) {
            let time = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default().as_secs();
            let _ = writeln!(file, "{time} {operation}: type={} code={} message={} current={} target={}",
                response["type"], response["code"], response["message"],
                response["currentVersion"], response["update"]["version"]);
        }
    }
    let mut output = io::stdout().lock();
    if writeln!(output, "{response}").and_then(|_| output.flush()).is_err() {
        std::process::exit(1);
    }
    std::process::exit(if failed { 1 } else { 0 });
}

fn emit(value: Value) -> Result<(), String>
{
    let mut output = io::stdout().lock();
    writeln!(output, "{value}").and_then(|_| output.flush()).map_err(|e| e.to_string())
}

fn fetch_release(url: &str, deadline: Instant) -> Result<String, String>
{
    let remaining = deadline.checked_duration_since(Instant::now())
        .filter(|d| d.as_millis() > 0)
        .ok_or_else(|| {
            eprintln!("Release request failed: check timeout exceeded");
            "check timeout exceeded".to_owned()
        })?;
    let headers = ["Accept: application/vnd.github+json", "X-GitHub-Api-Version: 2022-11-28"];
    fetch(url, &headers, MAX_RELEASE_BYTES, remaining)
        .inspect_err(|e| eprintln!("Release request failed: {e}"))
}
