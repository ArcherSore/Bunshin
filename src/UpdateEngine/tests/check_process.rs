use std::fs;
use std::io::Write;
use std::process::{Command, Stdio};

#[test]
fn invalid_request_returns_one_structured_error_and_failure_exit()
{
    let mut child = Command::new(env!("CARGO_BIN_EXE_update-engine"))
        .stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::piped()).spawn().unwrap();
    child.stdin.take().unwrap().write_all(b"{\"operation\":\"unknown\"}\n").unwrap();
    let output = child.wait_with_output().unwrap();
    assert!(!output.status.success());
    let text = String::from_utf8(output.stdout).unwrap();
    assert_eq!(text.lines().count(), 1);
    let message: serde_json::Value = serde_json::from_str(text.trim()).unwrap();
    assert_eq!(message["type"], "error");
    assert_eq!(message["code"], "invalid_request");
}

#[test]
fn invalid_mirrorchyan_rid_fails_before_network_and_writes_sanitized_log()
{
    let root = std::env::temp_dir().join(format!("check-process-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    fs::create_dir_all(&root).unwrap();
    fs::write(root.join("interface.json"), serde_json::json!({
        "name": "Sample", "version": "1.0.0", "mirrorchyan_rid": "bad?cdk=SECRET_VALUE"
    }).to_string()).unwrap();

    let mut child = Command::new(env!("CARGO_BIN_EXE_update-engine"))
        .stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::piped()).spawn().unwrap();
    let req = serde_json::json!({
        "protocolVersion": 1, "operation": "check", "installation": root
    }).to_string();
    child.stdin.take().unwrap().write_all(format!("{req}\n").as_bytes()).unwrap();
    let output = child.wait_with_output().unwrap();
    assert!(!output.status.success());
    let stdout = String::from_utf8(output.stdout).unwrap();
    let stderr = String::from_utf8(output.stderr).unwrap();
    let message: serde_json::Value = serde_json::from_str(stdout.trim()).unwrap();
    assert_eq!(message["type"], "error");
    assert_eq!(message["code"], "invalid_source");
    let log = fs::read_to_string(root.join("logs").join("updater.log")).unwrap();
    assert!(!stderr.contains("SECRET_VALUE"), "{stderr}");
    assert!(!log.contains("SECRET_VALUE"), "{log}");
    assert!(!log.contains('?'), "{log}");
    fs::remove_dir_all(&root).unwrap();
}
