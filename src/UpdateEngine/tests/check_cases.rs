use update_engine::{MAX_MESSAGE_BYTES, execute};
use serde_json::{Value, json};
use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicUsize, Ordering};

static NEXT: AtomicUsize = AtomicUsize::new(0);

struct Installation(PathBuf);

impl Installation
{
    fn new(version: &str) -> Self
    {
        let root = std::env::temp_dir().join(format!("check-{}-{}", std::process::id(),
            NEXT.fetch_add(1, Ordering::Relaxed)));
        fs::create_dir(&root).unwrap();
        fs::write(root.join("interface.json"), json!({
            "name": "Sample", "version": version, "github": "https://github.com/owner/repo"
        }).to_string()).unwrap();
        Self(root)
    }

    fn request(&self) -> String
    {
        json!({"protocolVersion": 1, "operation": "check", "installation": self.0}).to_string()
    }

    fn request_channel(&self, channel: &str) -> String
    {
        json!({"protocolVersion": 1, "operation": "check", "installation": self.0, "channel": channel}).to_string()
    }

    fn check(&self, release: &Value) -> Value
    {
        execute(&self.request(), |url| {
            assert_eq!(url, "https://api.github.com/repos/owner/repo/releases/latest");
            Ok(release.to_string())
        })
    }
}

impl Drop for Installation
{
    fn drop(&mut self)
    {
        fs::remove_dir_all(&self.0).unwrap();
    }
}

fn release(tag: &str) -> Value
{
    release_with(tag, false, false)
}

fn release_with(tag: &str, draft: bool, prerelease: bool) -> Value
{
    json!({"tag_name": tag, "draft": draft, "prerelease": prerelease, "body": "新版说明\n第二行", "assets": [
        {"name": "Sample-linux-x86_64-v2.10.0.zip"},
        {"name": format!("Sample-win-x86_64-{tag}.zip"), "size": 123,
         "browser_download_url": format!("https://github.com/owner/repo/releases/download/{tag}/package.zip"),
         "digest": "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"}
    ]})
}

#[test]
fn check_returns_display_and_opaque_candidate_without_downloading_or_creating_cache()
{
    let installation = Installation::new("v2.9.0");
    let result = installation.check(&release("v2.10.0"));
    assert_eq!(result["type"], "result");
    assert_eq!(result["currentVersion"], "v2.9.0");
    assert_eq!(result["update"]["version"], "v2.10.0");
    assert_eq!(result["update"]["notes"], "新版说明\n第二行");
    assert_eq!(result["update"]["releaseUrl"], "https://github.com/owner/repo/releases/tag/v2.10.0");
    assert!(!result["update"]["descriptor"].as_str().unwrap().is_empty());
    assert_eq!(fs::read_dir(&installation.0).unwrap().count(), 1);
}

#[test]
fn semver_precedence_is_numeric_and_unbounded_and_ignores_build_metadata()
{
    for (current, target, available) in [
        ("2.9.0", "v2.10.0", true), ("2.10.0+local", "v2.10.0", false), ("3.0.0", "2.10.0", false),
        ("1.0.0-alpha.9", "1.0.0-alpha.10", true), ("1.0.0-alpha", "1.0.0", true),
        ("1.0.0-1", "1.0.0-alpha", true), ("1.0.0--1", "1.0.0-1", false),
        ("4294967296.0.0", "184467440737095516160.0.0", true),
        ("1.0.0-184467440737095516160", "1.0.0-184467440737095516161", true)
    ] {
        let result = Installation::new(current).check(&release(target));
        assert_eq!(result["type"], "result", "{current} vs {target}: {result}");
        assert_eq!(!result["update"].is_null(), available, "{current} vs {target}");
    }
}

#[test]
fn invalid_local_versions_are_rejected_before_network_access()
{
    for version in ["2.1", "2.01.0", "2.1.0-01", "2.1.0\n", " 2.1.0", "1.0.0+", "1.0.0-a..b"] {
        let installation = Installation::new(version);
        let result = execute(&installation.request(), |_| panic!("Invalid PI must not access the network"));
        assert_eq!(result["code"], "invalid_source", "{version}");
    }
}

#[test]
fn nonstable_releases_are_not_offered()
{
    let installation = Installation::new("1.0.0");
    for field in ["draft", "prerelease"] {
        let mut value = release("2.0.0");
        value[field] = json!(true);
        assert!(installation.check(&value)["update"].is_null());
    }
}

#[test]
fn incompatible_ambiguous_or_unverified_assets_are_errors()
{
    let installation = Installation::new("1.0.0");
    let original = release("v2.0.0");
    let mut missing = original.clone();
    missing["assets"][1]["name"] = json!("Sample-win-arm64-v2.0.0.zip");
    let mut duplicate = original.clone();
    duplicate["assets"].as_array_mut().unwrap().push(original["assets"][1].clone());
    let mut no_digest = original.clone();
    no_digest["assets"][1].as_object_mut().unwrap().remove("digest");
    let mut bad_digest = original.clone();
    bad_digest["assets"][1]["digest"] = json!("sha256:no");
    let mut no_size = original.clone();
    no_size["assets"][1]["size"] = json!(0);
    let mut insecure = original.clone();
    insecure["assets"][1]["browser_download_url"] = json!("http://github.com/owner/repo/package.zip");
    let mut invalid_tag = original.clone();
    invalid_tag["tag_name"] = json!("2.00.0");
    for invalid in [missing, duplicate, no_digest, bad_digest, no_size, insecure, invalid_tag] {
        assert_eq!(installation.check(&invalid)["code"], "invalid_release", "{invalid}");
    }
}

#[test]
fn invalid_source_cannot_redirect_check_to_another_host()
{
    let installation = Installation::new("1.0.0");
    for github in ["http://github.com/owner/repo", "https://example.com/owner/repo",
        "https://github.com:444/owner/repo", "https://user@github.com/owner/repo",
        "https://github.com/owner/repo?x=y", "https://github.com/owner/repo#x",
        "https://github.com/owner/repo/more", "https://github.com/owner/r%2fepo"] {
        fs::write(installation.0.join("interface.json"), json!({
            "name": "Sample", "version": "1.0.0", "github": github
        }).to_string()).unwrap();
        let result = execute(&installation.request(), |_| panic!("Invalid source reached network"));
        assert_eq!(result["code"], "invalid_source", "{github}");
    }
}

#[test]
fn transport_failure_and_oversized_results_do_not_produce_a_candidate()
{
    let installation = Installation::new("1.0.0");
    let failure = execute(&installation.request(), |_| Err("offline".to_owned()));
    assert_eq!(failure["code"], "network_error");
    let mut huge = release("2.0.0");
    huge["body"] = json!("a".repeat(MAX_MESSAGE_BYTES));
    assert_eq!(installation.check(&huge)["code"], "invalid_release");
}

#[test]
fn stable_channel_keeps_latest_release_behavior_and_never_downgrades_from_beta()
{
    let beta_install = Installation::new("v2.0.0-beta.2");
    let lower_stable = execute(&beta_install.request_channel("stable"), |url| {
        assert_eq!(url, "https://api.github.com/repos/owner/repo/releases/latest");
        Ok(release("v1.9.0").to_string())
    });
    assert_eq!(lower_stable["type"], "result", "{lower_stable}");
    assert!(lower_stable["update"].is_null(), "switching back to stable must not downgrade");

    let higher_stable = execute(&beta_install.request_channel("stable"), |url| {
        assert_eq!(url, "https://api.github.com/repos/owner/repo/releases/latest");
        Ok(release("v2.0.0").to_string())
    });
    assert_eq!(higher_stable["type"], "result", "{higher_stable}");
    assert_eq!(higher_stable["update"]["version"], "v2.0.0");

    for invalid in [json!("alpha"), json!(""), json!("Beta"), Value::Null, json!(1)] {
        let request = json!({
            "protocolVersion": 1, "operation": "check", "installation": beta_install.0, "channel": invalid
        }).to_string();
        let response = execute(&request, |_| panic!("invalid channel must not access network"));
        assert_eq!(response["code"], "invalid_request", "{invalid}: {response}");
    }
}

#[test]
fn beta_channel_selects_highest_non_draft_stable_beta_or_rc_and_ignores_other_prereleases()
{
    let installation = Installation::new("v2.0.0");
    let releases = json!([
        release_with("v3.0.0", true, false),
        release_with("v2.5.0-alpha.1", false, true),
        release_with("v2.5.0-ci.12", false, true),
        release_with("v2.5.0-dev.1", false, false),
        release_with("v2.5.0-beta.ci.1", false, true),
        release_with("nightly", false, true),
        release_with("v2.4.0", false, true),
        release_with("v2.1.0-beta.2", false, true),
        release_with("v2.1.0-rc.1", false, true),
        release_with("v2.0.5", false, false)
    ]);
    let picked_rc = execute(&installation.request_channel("beta"), |url| {
        assert_eq!(url, "https://api.github.com/repos/owner/repo/releases?per_page=100&page=1");
        Ok(releases.to_string())
    });
    assert_eq!(picked_rc["type"], "result", "{picked_rc}");
    assert_eq!(picked_rc["update"]["version"], "v2.1.0-rc.1");
    assert_eq!(picked_rc["update"]["releaseUrl"], "https://github.com/owner/repo/releases/tag/v2.1.0-rc.1");

    let with_formal = json!([
        release_with("v2.1.0-rc.1", false, true),
        release_with("v2.1.0", false, false),
        release_with("v2.1.0-beta.9", false, true)
    ]);
    let picked_formal = execute(&installation.request_channel("beta"), |_| Ok(with_formal.to_string()));
    assert_eq!(picked_formal["type"], "result", "{picked_formal}");
    assert_eq!(picked_formal["update"]["version"], "v2.1.0");

    let on_rc = Installation::new("v2.1.0-rc.1");
    let no_downgrade = execute(&on_rc.request_channel("beta"), |_| {
        Ok(json!([
            release_with("v2.1.0-beta.9", false, true),
            release_with("v2.1.0-rc.1", false, true),
            release_with("v2.0.9", false, false)
        ]).to_string())
    });
    assert_eq!(no_downgrade["type"], "result", "{no_downgrade}");
    assert!(no_downgrade["update"].is_null());
}

#[test]
fn beta_channel_paginates_and_falls_back_when_highest_release_lacks_compatible_package()
{
    let installation = Installation::new("v2.0.0");
    let mut missing_pkg = release_with("v2.3.0-beta.2", false, true);
    missing_pkg["assets"] = json!([{"name": "Sample-linux-x86_64-v2.3.0-beta.2.zip"}]);
    let mut bad_digest = release_with("v2.3.0-beta.1", false, true);
    bad_digest["assets"][1]["digest"] = json!("sha256:bad");
    let mut page1 = vec![missing_pkg.clone(), bad_digest];
    for index in 1..=98 {
        page1.push(release_with(&format!("v2.4.0-ci.{index}"), false, true));
    }
    let mut page2 = vec![release_with("v2.2.0-rc.1", false, true)];
    for index in 1..=99 {
        page2.push(release_with(&format!("v1.9.0-beta.{index}"), false, true));
    }
    let page3 = vec![release_with("v2.2.0", false, false), release_with("v1.0.0", false, false)];

    let mut urls = Vec::new();
    let result = execute(&installation.request_channel("beta"), |url| {
        urls.push(url.to_owned());
        match urls.len() {
            1 => Ok(Value::Array(page1.clone()).to_string()),
            2 => Ok(Value::Array(page2.clone()).to_string()),
            3 => Ok(Value::Array(page3.clone()).to_string()),
            _ => panic!("pagination must stop after a partial page: {url}"),
        }
    });
    assert_eq!(result["type"], "result", "{result}");
    assert_eq!(result["update"]["version"], "v2.2.0");
    assert_eq!(urls, [
        "https://api.github.com/repos/owner/repo/releases?per_page=100&page=1",
        "https://api.github.com/repos/owner/repo/releases?per_page=100&page=2",
        "https://api.github.com/repos/owner/repo/releases?per_page=100&page=3",
    ]);

    let only_missing = execute(&installation.request_channel("beta"), |_| {
        Ok(Value::Array(vec![missing_pkg.clone(), release_with("v2.0.0", false, false)]).to_string())
    });
    assert_eq!(only_missing["type"], "result", "{only_missing}");
    assert!(only_missing["update"].is_null());

    let mut pages_fetched = 0usize;
    let bounded = execute(&installation.request_channel("beta"), |_| {
        pages_fetched += 1;
        assert!(pages_fetched <= 10, "beta pagination must be bounded");
        let mut page = vec![release_with(&format!("v2.1.0-beta.{pages_fetched}"), false, true)];
        for index in 1..100 {
            page.push(release_with(&format!("v1.0.0-ci.{pages_fetched}{index:02}"), false, true));
        }
        Ok(Value::Array(page).to_string())
    });
    assert_eq!(pages_fetched, 10);
    assert_eq!(bounded["update"]["version"], "v2.1.0-beta.10");

    let mut calls = 0;
    let page2_network_error = execute(&installation.request_channel("beta"), |_| {
        calls += 1;
        if calls == 1 { Ok(Value::Array(page1.clone()).to_string()) } else { Err("timeout".to_owned()) }
    });
    assert_eq!(page2_network_error["code"], "network_error");
}
