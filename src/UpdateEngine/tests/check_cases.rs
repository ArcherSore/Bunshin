use update_engine::{HttpResponse, MAX_MESSAGE_BYTES, execute, execute_with_log};
use serde_json::{Value, json};
use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicUsize, Ordering};

static NEXT: AtomicUsize = AtomicUsize::new(0);

fn http(status: u16, body: &Value) -> Result<HttpResponse, String>
{
    Ok(HttpResponse { status, body: body.to_string() })
}

fn ok(body: &Value) -> Result<HttpResponse, String>
{
    http(200, body)
}

struct Installation(PathBuf);

impl Installation
{
    fn new(version: &str) -> Self
    {
        Self::with_interface(json!({
            "name": "Sample", "version": version, "github": "https://github.com/owner/repo"
        }))
    }

    fn with_interface(interface: Value) -> Self
    {
        let root = std::env::temp_dir().join(format!("check-{}-{}", std::process::id(),
            NEXT.fetch_add(1, Ordering::Relaxed)));
        fs::create_dir(&root).unwrap();
        fs::write(root.join("interface.json"), interface.to_string()).unwrap();
        Self(root)
    }

    fn with_rid(version: &str, rid: &str) -> Self
    {
        Self::with_interface(json!({
            "name": "Sample", "version": version, "github": "https://github.com/owner/repo",
            "mirrorchyan_rid": rid
        }))
    }

    fn request(&self) -> String
    {
        json!({"protocolVersion": 1, "operation": "check", "installation": self.0}).to_string()
    }

    fn request_channel(&self, channel: &str) -> String
    {
        json!({"protocolVersion": 1, "operation": "check", "installation": self.0, "channel": channel}).to_string()
    }

    fn request_with_cdk(&self, channel: &str, cdk: &str) -> String
    {
        json!({
            "protocolVersion": 1, "operation": "check", "installation": self.0, "channel": channel, "cdk": cdk
        }).to_string()
    }

    fn check(&self, release: &Value) -> Value
    {
        execute(&self.request(), |url| {
            assert_eq!(url, "https://api.github.com/repos/owner/repo/releases/latest");
            ok(release)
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
        ok(&release("v1.9.0"))
    });
    assert_eq!(lower_stable["type"], "result", "{lower_stable}");
    assert_eq!(lower_stable["source"], "github");
    assert!(lower_stable["update"].is_null(), "switching back to stable must not downgrade");

    let higher_stable = execute(&beta_install.request_channel("stable"), |url| {
        assert_eq!(url, "https://api.github.com/repos/owner/repo/releases/latest");
        ok(&release("v2.0.0"))
    });
    assert_eq!(higher_stable["type"], "result", "{higher_stable}");
    assert_eq!(higher_stable["source"], "github");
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
        ok(&releases)
    });
    assert_eq!(picked_rc["type"], "result", "{picked_rc}");
    assert_eq!(picked_rc["update"]["version"], "v2.1.0-rc.1");
    assert_eq!(picked_rc["update"]["releaseUrl"], "https://github.com/owner/repo/releases/tag/v2.1.0-rc.1");

    let with_formal = json!([
        release_with("v2.1.0-rc.1", false, true),
        release_with("v2.1.0", false, false),
        release_with("v2.1.0-beta.9", false, true)
    ]);
    let picked_formal = execute(&installation.request_channel("beta"), |_| ok(&with_formal));
    assert_eq!(picked_formal["type"], "result", "{picked_formal}");
    assert_eq!(picked_formal["update"]["version"], "v2.1.0");

    let on_rc = Installation::new("v2.1.0-rc.1");
    let no_downgrade = execute(&on_rc.request_channel("beta"), |_| {
        ok(&json!([
            release_with("v2.1.0-beta.9", false, true),
            release_with("v2.1.0-rc.1", false, true),
            release_with("v2.0.9", false, false)
        ]))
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
            1 => ok(&Value::Array(page1.clone())),
            2 => ok(&Value::Array(page2.clone())),
            3 => ok(&Value::Array(page3.clone())),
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
        ok(&Value::Array(vec![missing_pkg.clone(), release_with("v2.0.0", false, false)]))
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
        ok(&Value::Array(page))
    });
    assert_eq!(pages_fetched, 10);
    assert_eq!(bounded["update"]["version"], "v2.1.0-beta.10");

    let mut calls = 0;
    let page2_network_error = execute(&installation.request_channel("beta"), |_| {
        calls += 1;
        if calls == 1 { ok(&Value::Array(page1.clone())) } else { Err("timeout".to_owned()) }
    });
    assert_eq!(page2_network_error["code"], "network_error");
}

#[test]
fn mirrorchyan_request_params_and_up_to_date_skip_github_even_without_github_field()
{
    // No github field, plus mirrorchyan_multiplatform=true: MirrorChyan check must run without validating github first.
    let no_github = Installation::with_interface(json!({
        "name": "Sample", "version": "v2.10.0",
        "mirrorchyan_rid": "SampleRid", "mirrorchyan_multiplatform": true
    }));
    let mut urls = Vec::new();
    let stable_up_to_date = execute(&no_github.request_channel("stable"), |url| {
        urls.push(url.to_owned());
        ok(&json!({"code": 0, "msg": "success", "data": {
            "version_name": "v2.10.0", "release_note": "已是最新",
            "url": "https://mirrorchyan.com/dl/ignored.zip"
        }}))
    });
    assert_eq!(urls, [
        "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64"
    ]);
    assert_eq!(stable_up_to_date["type"], "result", "{stable_up_to_date}");
    assert_eq!(stable_up_to_date["source"], "mirrorchyan");
    assert!(stable_up_to_date["update"].is_null(), "version <= current must not offer update even with url");

    // Beta channel passes channel=beta and never passes current_version; lower version never downgrades.
    let beta_install = Installation::with_rid("v2.10.0", "SampleRid");
    let mut beta_urls = Vec::new();
    let beta_up_to_date = execute(&beta_install.request_channel("beta"), |url| {
        beta_urls.push(url.to_owned());
        ok(&json!({"code": 0, "msg": "success", "data": {"version_name": "v2.10.0-beta.3"}}))
    });
    assert_eq!(beta_urls, [
        "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=beta&os=windows&arch=amd64"
    ]);
    assert_eq!(beta_up_to_date["source"], "mirrorchyan");
    assert!(beta_up_to_date["update"].is_null());

    // Blank mirrorchyan_rid behaves like absent RID and goes straight to GitHub.
    let blank_rid = Installation::with_interface(json!({
        "name": "Sample", "version": "v2.9.0", "github": "https://github.com/owner/repo",
        "mirrorchyan_rid": "   ", "mirrorchyan_multiplatform": false
    }));
    let mut gh_urls = Vec::new();
    let gh_only = execute(&blank_rid.request(), |url| {
        gh_urls.push(url.to_owned());
        ok(&release("v2.10.0"))
    });
    assert_eq!(gh_urls, ["https://api.github.com/repos/owner/repo/releases/latest"]);
    assert_eq!(gh_only["source"], "github");
    assert_eq!(gh_only["update"]["version"], "v2.10.0");

    // Unsafe mirrorchyan_rid cannot redirect or inject query/path segments.
    for bad_rid in ["../other", "a/b", "rid?x=1", "rid#frag", "rid space", ".", ".."] {
        let bad = Installation::with_rid("v1.0.0", bad_rid);
        let resp = execute(&bad.request(), |_| panic!("invalid RID reached network: {bad_rid}"));
        assert_eq!(resp["code"], "invalid_source", "{bad_rid}: {resp}");
    }
}

#[test]
fn mirrorchyan_primary_backup_failover_and_non_2xx_business_errors()
{
    let install = Installation::with_rid("v2.10.0", "SampleRid");
    let primary_url = "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64";
    let backup_url = "https://mirrorchyan.net/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64";

    // Primary transport error -> tries mirrorchyan.net and uses backup response.
    let mut urls = Vec::new();
    let recovered = execute(&install.request(), |url| {
        urls.push(url.to_owned());
        if url == primary_url {
            Err("timeout".to_owned())
        } else {
            ok(&json!({"code": 0, "msg": "success", "data": {"version_name": "v2.10.0"}}))
        }
    });
    assert_eq!(urls, [primary_url, backup_url]);
    assert_eq!(recovered["source"], "mirrorchyan");
    assert!(recovered["update"].is_null());
    assert!(recovered.get("warning").is_none());

    // Primary non-JSON (HTTP 502 HTML) -> tries mirrorchyan.net.
    let mut non_json_urls = Vec::new();
    let recovered_html = execute(&install.request(), |url| {
        non_json_urls.push(url.to_owned());
        if url == primary_url {
            Ok(HttpResponse { status: 502, body: "<html>bad gateway</html>".to_owned() })
        } else {
            ok(&json!({"code": 0, "msg": "success", "data": {"version_name": "v2.10.0"}}))
        }
    });
    assert_eq!(non_json_urls, [primary_url, backup_url]);
    assert_eq!(recovered_html["source"], "mirrorchyan");
    assert!(recovered_html["update"].is_null());

    // Primary HTTP 403 non-0 business error -> tries backup; backup code=0 overrides error.
    let mut retry_urls = Vec::new();
    let backup_ok = execute(&install.request(), |url| {
        retry_urls.push(url.to_owned());
        if url == primary_url {
            http(403, &json!({"code": 7002, "msg": "KEY_INVALID", "data": {"version_name": "v2.10.0"}}))
        } else {
            ok(&json!({"code": 0, "msg": "success", "data": {"version_name": "v2.10.0"}}))
        }
    });
    assert_eq!(retry_urls, [primary_url, backup_url]);
    assert_eq!(backup_ok["source"], "mirrorchyan");
    assert!(backup_ok["update"].is_null());
    assert!(backup_ok.get("warning").is_none());

    // Primary HTTP 403 non-0 business error + backup transport failure -> preserves primary's business response & warning!
    let mut keep_primary_urls = Vec::new();
    let preserved = execute(&install.request(), |url| {
        keep_primary_urls.push(url.to_owned());
        if url == primary_url {
            http(403, &json!({"code": 7002, "msg": "KEY_INVALID", "data": {"version_name": "v2.10.0"}}))
        } else {
            Err("backup unreachable".to_owned())
        }
    });
    assert_eq!(keep_primary_urls, [primary_url, backup_url]);
    assert_eq!(preserved["type"], "result", "{preserved}");
    assert_eq!(preserved["source"], "mirrorchyan");
    assert!(preserved["update"].is_null());
    assert!(preserved["warning"].as_str().unwrap_or_default().contains("CDK 错误"), "{preserved}");

    // Primary non-0 + backup non-0 JSON -> uses backup's response.
    let backup_err = execute(&install.request(), |url| {
        if url == primary_url {
            http(403, &json!({"code": 7002, "msg": "KEY_INVALID", "data": {"version_name": "v2.10.0"}}))
        } else {
            http(403, &json!({"code": 7001, "msg": "KEY_EXPIRED", "data": {"version_name": "v2.10.0"}}))
        }
    });
    assert_eq!(backup_err["source"], "mirrorchyan");
    assert!(backup_err["update"].is_null());
    assert!(backup_err["warning"].as_str().unwrap_or_default().contains("CDK 已过期"), "{backup_err}");
}

#[test]
fn mirrorchyan_download_info_makes_mirrorchyan_the_source_and_any_missing_field_falls_back_to_github()
{
    let install = Installation::with_rid("v2.9.0", "SampleRid");
    let primary_url = "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64";
    let tag_url = "https://api.github.com/repos/owner/repo/releases/tags/v2.10.0";
    let complete = json!({
        "version_name": "v2.10.0",
        "release_note": "Mirror酱说明",
        "url": "https://mirrorchyan.com/download/secret.zip?token=LEAK",
        "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
        "filesize": 123
    });

    // Link, SHA256 and size all present: Mirror酱 is the source and GitHub is not asked.
    let mut urls = Vec::new();
    let result = execute(&install.request(), |url| {
        urls.push(url.to_owned());
        assert_eq!(url, primary_url);
        ok(&json!({"code": 0, "msg": "success", "data": complete}))
    });
    assert_eq!(urls, [primary_url]);
    assert_eq!(result["type"], "result", "{result}");
    assert_eq!(result["source"], "mirrorchyan");
    assert_eq!(result["update"]["version"], "v2.10.0");
    assert_eq!(result["update"]["notes"], "Mirror酱说明");
    let descriptor = result["update"]["descriptor"].as_str().unwrap();
    assert!(!descriptor.is_empty());
    for forbidden in ["mirrorchyan.com", "LEAK", "secret.zip"] {
        assert!(!result.to_string().contains(forbidden), "check result must not carry the download link: {result}");
    }

    // Any missing or unusable field means Mirror酱 cannot provide the download: the same tag comes from GitHub.
    for (field, value) in [("url", Value::Null), ("sha256", Value::Null), ("filesize", Value::Null),
        ("url", json!("http://mirrorchyan.com/download/plain.zip")), ("sha256", json!("abc")), ("filesize", json!(0))] {
        let mut data = complete.clone();
        data[field] = value.clone();
        let mut urls = Vec::new();
        let fallback = execute(&install.request(), |url| {
            urls.push(url.to_owned());
            if url == primary_url {
                ok(&json!({"code": 0, "msg": "success", "data": data}))
            } else if url == tag_url {
                ok(&release("v2.10.0"))
            } else {
                panic!("unexpected URL: {url}");
            }
        });
        assert_eq!(urls, [primary_url, tag_url], "{field}={value}");
        assert_eq!(fallback["source"], "github", "{field}={value}: {fallback}");
        assert_eq!(fallback["update"]["notes"], "Mirror酱说明");
        assert_eq!(fallback["update"]["releaseUrl"], "https://github.com/owner/repo/releases/tag/v2.10.0");
        assert!(!fallback.to_string().contains("mirrorchyan.com"), "{fallback}");
    }

    // MirrorChyan non-0 business error with version_name -> fetches GitHub same tag and carries warning.
    let with_warning = execute(&install.request(), |url| {
        if url == primary_url {
            http(403, &json!({"code": 7002, "msg": "KEY_INVALID", "data": {
                "version_name": "v2.10.0", "release_note": ""
            }}))
        } else if url.starts_with("https://mirrorchyan.net/") {
            Err("backup offline".to_owned())
        } else if url == tag_url {
            ok(&release("v2.10.0"))
        } else {
            panic!("unexpected URL: {url}");
        }
    });
    assert_eq!(with_warning["source"], "github");
    assert_eq!(with_warning["update"]["version"], "v2.10.0");
    assert_eq!(with_warning["update"]["notes"], "新版说明\n第二行");
    assert!(with_warning["update"]["descriptor"].as_str().is_some());
    assert!(with_warning["warning"].as_str().unwrap_or_default().contains("CDK 错误"), "{with_warning}");
}

#[test]
fn mirrorchyan_new_version_distinguishes_github_404_missing_package_and_unreachable()
{
    let install = Installation::with_rid("v2.9.0", "SampleRid");
    let primary_stable = "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64";
    let primary_beta = "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=beta&os=windows&arch=amd64";
    let tag_210 = "https://api.github.com/repos/owner/repo/releases/tags/v2.10.0";
    let latest_url = "https://api.github.com/repos/owner/repo/releases/latest";

    // 1. GitHub tag 404 -> falls back to GitHub's own check (stable -> /releases/latest).
    let mut urls_404 = Vec::new();
    let tag_not_found = execute(&install.request_channel("stable"), |url| {
        urls_404.push(url.to_owned());
        match url {
            u if u == primary_stable => ok(&json!({"code": 0, "msg": "success", "data": {"version_name": "v2.10.0"}})),
            u if u == tag_210 => http(404, &json!({"message": "Not Found"})),
            u if u == latest_url => ok(&release("v2.9.5")),
            _ => panic!("unexpected URL: {url}"),
        }
    });
    assert_eq!(urls_404, [primary_stable, tag_210, latest_url]);
    assert_eq!(tag_not_found["source"], "github");
    assert_eq!(tag_not_found["update"]["version"], "v2.9.5");
    assert!(tag_not_found["update"]["descriptor"].as_str().is_some());

    // 2. GitHub tag 200 but lacks compatible Windows x64 package -> falls back to GitHub's own check (beta).
    let mut incompatible = release_with("v2.10.0-beta.2", false, true);
    incompatible["assets"] = json!([{"name": "Sample-linux-x86_64-v2.10.0-beta.2.zip"}]);
    let tag_beta = "https://api.github.com/repos/owner/repo/releases/tags/v2.10.0-beta.2";
    let releases_page1 = "https://api.github.com/repos/owner/repo/releases?per_page=100&page=1";
    let mut urls_missing_pkg = Vec::new();
    let missing_pkg = execute(&install.request_channel("beta"), |url| {
        urls_missing_pkg.push(url.to_owned());
        match url {
            u if u == primary_beta => ok(&json!({"code": 0, "msg": "success", "data": {"version_name": "v2.10.0-beta.2"}})),
            u if u == tag_beta => ok(&incompatible),
            u if u == releases_page1 => ok(&json!([incompatible.clone(), release_with("v2.10.0-beta.1", false, true)])),
            _ => panic!("unexpected URL: {url}"),
        }
    });
    assert_eq!(urls_missing_pkg, [primary_beta, tag_beta, releases_page1]);
    assert_eq!(missing_pkg["source"], "github");
    assert_eq!(missing_pkg["update"]["version"], "v2.10.0-beta.1");
    assert!(missing_pkg["update"]["descriptor"].as_str().is_some());

    // 3. GitHub unreachable (transport error, HTTP 403/503, non-JSON, or missing github field) ->
    //    reports new version WITHOUT descriptor and does NOT invoke GitHub's own check.
    for (case_name, gh_reply) in [
        ("transport", Err::<HttpResponse, String>("connection reset".to_owned())),
        ("rate-limit-403", http(403, &json!({"message": "rate limit exceeded"}))),
        ("server-503", http(503, &json!({"message": "unavailable"}))),
        ("non-json", Ok(HttpResponse { status: 200, body: "<html>portal</html>".to_owned() })),
    ] {
        let mut urls_unreachable = Vec::new();
        let reply = gh_reply.clone();
        let degraded = execute(&install.request(), |url| {
            urls_unreachable.push(url.to_owned());
            if url == primary_stable {
                ok(&json!({"code": 0, "msg": "success", "data": {
                    "version_name": "v2.10.0", "release_note": "新版发布说明"
                }}))
            } else if url == tag_210 {
                reply.clone()
            } else {
                panic!("GitHub unreachable ({case_name}) must not run fallback check: {url}");
            }
        });
        assert_eq!(urls_unreachable, [primary_stable, tag_210], "{case_name}");
        assert_eq!(degraded["type"], "result", "{case_name}: {degraded}");
        assert_eq!(degraded["source"], "mirrorchyan", "{case_name}");
        assert_eq!(degraded["update"]["version"], "v2.10.0", "{case_name}");
        assert_eq!(degraded["update"]["notes"], "新版发布说明", "{case_name}");
        assert!(degraded["update"].get("descriptor").is_none(), "{case_name}: {degraded}");
        assert!(degraded["update"].get("releaseUrl").is_none(), "{case_name}: {degraded}");
    }

    // Missing github field in interface.json when MirrorChyan has new version -> still reports new version without descriptor.
    let no_github = Installation::with_interface(json!({
        "name": "Sample", "version": "v2.9.0", "mirrorchyan_rid": "SampleRid"
    }));
    let degraded_no_gh = execute(&no_github.request(), |url| {
        assert_eq!(url, primary_stable);
        ok(&json!({"code": 0, "msg": "success", "data": {"version_name": "v2.10.0", "release_note": "仅Mirror说明"}}))
    });
    assert_eq!(degraded_no_gh["type"], "result", "{degraded_no_gh}");
    assert_eq!(degraded_no_gh["source"], "mirrorchyan");
    assert_eq!(degraded_no_gh["update"]["version"], "v2.10.0");
    assert_eq!(degraded_no_gh["update"]["notes"], "仅Mirror说明");
    assert!(degraded_no_gh["update"].get("descriptor").is_none());
}

#[test]
fn mirrorchyan_unavailable_falls_back_to_github_and_fails_only_when_both_fail()
{
    let install = Installation::with_rid("v2.9.0", "SampleRid");
    let primary_url = "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64";
    let backup_url = "https://mirrorchyan.net/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64";
    let latest_url = "https://api.github.com/repos/owner/repo/releases/latest";

    // (a) Both domains request failed -> falls back to GitHub check.
    let mut transport_urls = Vec::new();
    let from_transport = execute(&install.request(), |url| {
        transport_urls.push(url.to_owned());
        if url == latest_url { ok(&release("v2.10.0")) } else { Err("offline".to_owned()) }
    });
    assert_eq!(transport_urls, [primary_url, backup_url, latest_url]);
    assert_eq!(from_transport["source"], "github");
    assert_eq!(from_transport["update"]["version"], "v2.10.0");
    assert!(from_transport.get("warning").is_none());

    // (b) 8001 RESOURCE_NOT_FOUND (HTTP 404, even if data.version_name were present) -> falls back to GitHub check
    //     and preserves the Mirror酱 warning for both update-available and up-to-date GitHub results.
    for (reply_8001, gh_version, expect_update) in [
        (http(404, &json!({"code": 8001, "msg": "RESOURCE_NOT_FOUND"})), "v2.10.0", true),
        (http(404, &json!({"code": 8001, "msg": "RESOURCE_NOT_FOUND", "data": {"version_name": "v2.9.0"}})), "v2.10.0", true),
        (http(404, &json!({"code": 8001, "msg": "RESOURCE_NOT_FOUND"})), "v2.9.0", false),
    ] {
        let mut urls = Vec::new();
        let res = execute(&install.request(), |url| {
            urls.push(url.to_owned());
            if url == latest_url { ok(&release(gh_version)) } else { reply_8001.clone() }
        });
        assert_eq!(urls, [primary_url, backup_url, latest_url]);
        assert_eq!(res["source"], "github");
        if expect_update {
            assert_eq!(res["update"]["version"], gh_version);
        } else {
            assert!(res["update"].is_null(), "{res}");
        }
        assert_eq!(res["warning"], "当前系统/架构暂无可用资源", "{res}");
    }

    // (c) Business error without a valid version_name (missing or unparseable) -> falls back to GitHub and preserves
    //     the mapped Mirror酱 warning for all non-zero error codes.
    let fallback_error_cases: &[(i64, &str, &str)] = &[
        (1001, "INVALID_PARAMS", "参数不正确，请检查配置"),
        (8002, "INVALID_OS", "系统参数错误"),
        (8003, "INVALID_ARCH", "架构参数错误"),
        (8004, "INVALID_CHANNEL", "更新通道参数错误"),
        (1, "UNDIVIDED", "服务异常，请稍后重试"),
        (-5, "INTERNAL", "服务器错误，请联系技术支持"),
        (7002, "KEY_INVALID", "CDK 错误，请检查输入是否正确"),
        (9999, "RATE_LIMITED", "未知错误 (9999): RATE_LIMITED"),
    ];
    for &(code, msg, expected_warning) in fallback_error_cases {
        for body in [
            json!({"code": code, "msg": msg}),
            json!({"code": code, "msg": msg, "data": {"version_name": "not-semver"}}),
        ] {
            let res = execute(&install.request(), |url| {
                if url == latest_url { ok(&release("v2.10.0")) } else { http(400, &body) }
            });
            assert_eq!(res["source"], "github", "code={code} body={body}: {res}");
            assert_eq!(res["update"]["version"], "v2.10.0", "code={code} body={body}: {res}");
            assert_eq!(res["warning"], expected_warning, "code={code} body={body}: {res}");
        }
    }

    // (d) Unparseable or missing version_name with code=0 -> falls back to GitHub check without warning (also verify beta channel).
    let releases_page1 = "https://api.github.com/repos/owner/repo/releases?per_page=100&page=1";
    for bad_body in [
        json!({"code": 0, "msg": "success", "data": {"version_name": "not-semver"}}),
        json!({"code": 0, "msg": "success", "data": {"version_name": "2.01.0"}}),
        json!({"code": 0, "msg": "success", "data": {"version_name": ""}}),
        json!({"code": 0, "msg": "success"}),
    ] {
        let res = execute(&install.request_channel("beta"), |url| {
            if url == releases_page1 {
                ok(&json!([release_with("v2.10.0-beta.1", false, true)]))
            } else {
                ok(&bad_body)
            }
        });
        assert_eq!(res["source"], "github", "{bad_body}: {res}");
        assert_eq!(res["update"]["version"], "v2.10.0-beta.1", "{bad_body}: {res}");
        assert!(res.get("warning").is_none(), "{bad_body}: {res}");
    }

    // Both MirrorChyan and GitHub fail -> check fails with error.
    let both_failed = execute(&install.request(), |_| Err("all offline".to_owned()));
    assert_eq!(both_failed["type"], "error");
    assert_eq!(both_failed["code"], "network_error");

    // MirrorChyan unavailable and interface.json has no valid github -> check fails with invalid_source.
    let no_github = Installation::with_interface(json!({
        "name": "Sample", "version": "v2.9.0", "mirrorchyan_rid": "SampleRid"
    }));
    let fallback_no_gh = execute(&no_github.request(), |_| http(404, &json!({"code": 8001, "msg": "RESOURCE_NOT_FOUND"})));
    assert_eq!(fallback_no_gh["type"], "error");
    assert_eq!(fallback_no_gh["code"], "invalid_source");
}

#[test]
fn check_logs_source_fallback_reason_and_error_code_without_query_urls()
{
    let install = Installation::with_rid("v2.9.0", "SampleRid");
    let primary_url = "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64";
    let backup_url = "https://mirrorchyan.net/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64";
    let tag_url = "https://api.github.com/repos/owner/repo/releases/tags/v2.10.0";
    let latest_url = "https://api.github.com/repos/owner/repo/releases/latest";

    let assert_no_query_url = |logs: &[String], response: &Value| {
        for line in logs {
            for forbidden in ["https://", "http://", "?", "user_agent=", "SECRET_LEAK"] {
                assert!(!line.contains(forbidden), "log leaked `{forbidden}`: {line}");
            }
        }
        let warning = response["warning"].as_str().unwrap_or_default();
        for forbidden in ["https://", "http://", "?", "SECRET_LEAK"] {
            assert!(!warning.contains(forbidden), "warning leaked `{forbidden}`: {warning}");
        }
    };

    // 1. 8001 fallback logs mirrorchyan_code=8001, fallback reason, and final source=github.
    let mut logs = Vec::new();
    let res = execute_with_log(&install.request(), |url| {
        if url == latest_url { ok(&release("v2.10.0")) } else { http(404, &json!({"code": 8001, "msg": "NO_RES"})) }
    }, &mut |line| logs.push(line.to_owned()));
    assert_eq!(res["source"], "github");
    let joined = logs.join("\n");
    assert!(joined.contains("mirrorchyan_code=8001"), "{joined}");
    assert!(joined.contains("reason=resource_not_found"), "{joined}");
    assert!(joined.contains("source=github"), "{joined}");
    assert_no_query_url(&logs, &res);

    // 2. Primary transport error echoing a query URL + backup 403 business error + GitHub tag 404 -> fallback check.
    let mut logs = Vec::new();
    let res = execute_with_log(&install.request(), |url| {
        match url {
            u if u == primary_url => Err("failed https://mirrorchyan.com/latest?cdk=SECRET_LEAK".to_owned()),
            u if u == backup_url => http(403, &json!({
                "code": 9999, "msg": "bad https://mirrorchyan.net/x?cdk=SECRET_LEAK",
                "data": {"version_name": "v2.10.0"}
            })),
            u if u == tag_url => http(404, &json!({"message": "Not Found"})),
            u if u == latest_url => ok(&release("v2.9.5")),
            _ => panic!("unexpected URL: {url}"),
        }
    }, &mut |line| logs.push(line.to_owned()));
    assert_eq!(res["source"], "github");
    assert_eq!(res["update"]["version"], "v2.9.5");
    let joined = logs.join("\n");
    assert!(joined.contains("mirrorchyan_code=9999"), "{joined}");
    assert!(joined.contains("reason=github_tag_not_found"), "{joined}");
    assert!(joined.contains("source=github"), "{joined}");
    assert_no_query_url(&logs, &res);

    // 3. GitHub unreachable error echoing a URL must also be scrubbed from logs.
    let mut logs = Vec::new();
    let res = execute_with_log(&install.request(), |url| {
        if url == primary_url {
            ok(&json!({"code": 0, "msg": "ok", "data": {"version_name": "v2.10.0"}}))
        } else {
            Err("connect failed https://api.github.com/repos/owner/repo/releases/tags/v2.10.0?x=SECRET_LEAK".to_owned())
        }
    }, &mut |line| logs.push(line.to_owned()));
    assert_eq!(res["source"], "mirrorchyan");
    assert!(res["update"].get("descriptor").is_none());
    let joined = logs.join("\n");
    assert!(joined.contains("reason=github_unreachable"), "{joined}");
    assert!(joined.contains("source=mirrorchyan"), "{joined}");
    assert_no_query_url(&logs, &res);
}

#[test]
fn leak_paths_scrub_raw_curl_errors_and_unknown_business_messages_before_cdk()
{
    let install = Installation::with_rid("v2.9.0", "SampleRid");
    let primary_url = "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64";
    let backup_url = "https://mirrorchyan.net/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64";
    let tag_url = "https://api.github.com/repos/owner/repo/releases/tags/v2.10.0";
    let secret_cdk = "SECRET_CDK_LEAK_42";
    let signed_token = "SIGNED_TOKEN_LEAK_99";

    let assert_clean = |logs: &[String], response: &Value| {
        let serialized = response.to_string();
        for forbidden in [secret_cdk, signed_token, "https://cdn.example", "sig=", "token="] {
            assert!(!serialized.contains(forbidden), "response leaked `{forbidden}`: {serialized}");
            for line in logs {
                assert!(!line.contains(forbidden), "log leaked `{forbidden}`: {line}");
            }
        }
    };

    // 1. Raw curl/transport error echoing CDK (without :// or ?) + unknown code echoing CDK without URL syntax.
    let mut logs = Vec::new();
    let res = execute_with_log(&install.request(), |url| match url {
        u if u == primary_url => Err(format!("curl(28): Operation timed out for key {secret_cdk}")),
        u if u == backup_url => http(403, &json!({
            "code": 9999,
            "msg": format!("rejected cdk {secret_cdk}"),
            "data": {"version_name": "v2.10.0"}
        })),
        u if u == tag_url => Err(format!("connect failed for cdn.example/pkg.zip?sig={signed_token}")),
        _ => panic!("unexpected URL: {url}"),
    }, &mut |line| logs.push(line.to_owned()));
    assert_clean(&logs, &res);
    assert_eq!(res["warning"], "未知错误 (9999)", "{res}");
    assert!(logs.iter().any(|line| line.contains("error=curl(28)")), "{logs:?}");
    assert!(logs.iter().all(|line| !line.contains("Operation timed out")), "{logs:?}");

    // 2. Raw non-curl error echoing CDK or signed URL (no :// and no ?).
    let mut logs = Vec::new();
    let res2 = execute_with_log(&install.request(), |url| match url {
        u if u == primary_url => Err(format!("proxy rejected token {secret_cdk}")),
        u if u == backup_url => http(403, &json!({
            "code": 9999,
            "msg": format!("download failed token={signed_token}"),
            "data": {"version_name": "v2.10.0"}
        })),
        u if u == tag_url => ok(&release("v2.10.0")),
        _ => panic!("unexpected URL: {url}"),
    }, &mut |line| logs.push(line.to_owned()));
    assert_clean(&logs, &res2);
    assert_eq!(res2["warning"], "未知错误 (9999)", "{res2}");
    assert!(logs.iter().any(|line| line.contains("error=transport_error")), "{logs:?}");
}

#[test]
fn check_passes_cdk_in_mirrorchyan_query_returns_utc_expiry_and_downloads_from_mirrorchyan()
{
    let install = Installation::with_rid("v2.9.0", "SampleRid");
    let raw_cdk = "  cdk-alpha+beta=1&2  ";
    let expected_primary = "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64&cdk=cdk-alpha%2Bbeta%3D1%262";

    // Blank CDK does not append cdk query parameter and does not emit expiry.
    let mut blank_urls = Vec::new();
    let blank_res = execute(&install.request_with_cdk("stable", "   "), |url| {
        blank_urls.push(url.to_owned());
        ok(&json!({"code": 0, "msg": "success", "data": {"version_name": "v2.9.0", "cdk_expired_time": 1_800_000_000}}))
    });
    assert_eq!(blank_urls, [
        "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64"
    ]);
    assert!(blank_res.get("cdkExpiresAtUnixUtc").is_none(), "{blank_res}");
    assert!(blank_res.get("cdkExpired").is_none(), "{blank_res}");

    // Valid CDK with MirrorChyan download info: Mirror酱 is the download source and UTC expiry is reported.
    let mut urls = Vec::new();
    let mut logs = Vec::new();
    let with_update = execute_with_log(&install.request_with_cdk("stable", raw_cdk), |url| {
        urls.push(url.to_owned());
        assert_eq!(url, expected_primary);
        ok(&json!({"code": 0, "msg": "success", "data": {
            "version_name": "v2.10.0",
            "release_note": "Mirror更新说明",
            "url": "https://mirrorchyan.com/dl/pkg.zip?sig=SIGNED_SECRET",
            "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            "filesize": 123,
            "cdk_expired_time": 1_800_000_000
        }}))
    }, &mut |line| logs.push(line.to_owned()));
    assert_eq!(urls, [expected_primary]);
    assert_eq!(with_update["source"], "mirrorchyan");
    assert_eq!(with_update["update"]["version"], "v2.10.0");
    assert_eq!(with_update["cdkExpiresAtUnixUtc"], 1_800_000_000);
    assert!(with_update.get("cdkExpired").is_none());
    let serialized = with_update.to_string();
    for forbidden in ["cdk-alpha", "SIGNED_SECRET", "mirrorchyan.com/dl"] {
        assert!(!serialized.contains(forbidden), "{serialized}");
        assert!(logs.iter().all(|line| !line.contains(forbidden)), "{logs:?}");
    }

    // Up-to-date with valid CDK still reports UTC expiry; non-positive expiry is omitted.
    let up_to_date = execute(&install.request_with_cdk("stable", "valid-cdk"), |url| {
        assert!(url.ends_with("&cdk=valid-cdk"), "{url}");
        ok(&json!({"code": 0, "msg": "success", "data": {"version_name": "v2.9.0", "cdk_expired_time": 1_800_003_600}}))
    });
    assert_eq!(up_to_date["source"], "mirrorchyan");
    assert!(up_to_date["update"].is_null());
    assert_eq!(up_to_date["cdkExpiresAtUnixUtc"], 1_800_003_600);

    let zero_expiry = execute(&install.request_with_cdk("stable", "valid-cdk"), |_| {
        ok(&json!({"code": 0, "msg": "success", "data": {"version_name": "v2.9.0", "cdk_expired_time": 0}}))
    });
    assert!(zero_expiry.get("cdkExpiresAtUnixUtc").is_none(), "{zero_expiry}");

    // Without mirrorchyan_rid, CDK is never sent to GitHub.
    let github_only = Installation::new("v2.9.0");
    let gh_res = execute(&github_only.request_with_cdk("stable", "secret-unused-cdk"), |url| {
        assert_eq!(url, "https://api.github.com/repos/owner/repo/releases/latest");
        assert!(!url.contains("secret-unused-cdk"));
        ok(&release("v2.10.0"))
    });
    assert_eq!(gh_res["source"], "github");
    assert_eq!(gh_res["update"]["version"], "v2.10.0");
}

#[test]
fn mirrorchyan_error_codes_and_7001_expiry_work_for_update_available_and_up_to_date()
{
    let install = Installation::with_rid("v2.9.0", "SampleRid");
    let cdk = "MySecretCdk-987654";
    let primary_url = format!(
        "https://mirrorchyan.com/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64&cdk={cdk}"
    );
    let backup_url = format!(
        "https://mirrorchyan.net/api/resources/SampleRid/latest?user_agent=Bunshin&channel=stable&os=windows&arch=amd64&cdk={cdk}"
    );
    let tag_url = "https://api.github.com/repos/owner/repo/releases/tags/v2.10.0";
    let latest_url = "https://api.github.com/repos/owner/repo/releases/latest";

    let cases: &[(i64, &str, &str)] = &[
        (1001, "INVALID_PARAMS", "参数不正确，请检查配置"),
        (7001, "KEY_EXPIRED", "CDK 已过期，请续费或更换 CDK"),
        (7002, "KEY_INVALID", "CDK 错误，请检查输入是否正确"),
        (7003, "RESOURCE_QUOTA_EXHAUSTED", "CDK 今日下载次数已达上限"),
        (7004, "KEY_MISMATCHED", "CDK 类型与资源不匹配"),
        (7005, "KEY_BLOCKED", "CDK 已被封禁，请联系客服"),
        (8002, "INVALID_OS", "系统参数错误"),
        (8003, "INVALID_ARCH", "架构参数错误"),
        (8004, "INVALID_CHANNEL", "更新通道参数错误"),
        (1, "UNDIVIDED", "服务异常，请稍后重试"),
        (-1, "INTERNAL", "服务器错误，请联系技术支持"),
        (9999, "RATE_LIMITED", "未知错误 (9999): RATE_LIMITED"),
    ];

    for &(code, msg, expected_warning) in cases {
        // (a) Update available -> downloads from GitHub + displays warning; 7001 without timestamp sets cdkExpired.
        let with_update = execute(&install.request_with_cdk("stable", cdk), |url| match url {
            u if u == primary_url => http(403, &json!({"code": code, "msg": msg, "data": {"version_name": "v2.10.0"}})),
            u if u == backup_url => Err("backup offline".to_owned()),
            u if u == tag_url => ok(&release("v2.10.0")),
            _ => panic!("unexpected URL: {url}"),
        });
        assert_eq!(with_update["source"], "github", "code={code}: {with_update}");
        assert_eq!(with_update["update"]["version"], "v2.10.0", "code={code}");
        assert!(with_update["update"]["descriptor"].as_str().is_some(), "code={code}: GitHub download must stay available");
        assert_eq!(with_update["warning"], expected_warning, "code={code}: {with_update}");
        assert_eq!(with_update["cdkExpired"].as_bool().unwrap_or(false), code == 7001, "code={code}");

        // (b) Up-to-date -> still displays warning; 7001 without timestamp sets cdkExpired.
        let up_to_date = execute(&install.request_with_cdk("stable", cdk), |url| match url {
            u if u == primary_url => http(403, &json!({"code": code, "msg": msg, "data": {"version_name": "v2.9.0"}})),
            u if u == backup_url => Err("backup offline".to_owned()),
            _ => panic!("unexpected URL: {url}"),
        });
        assert_eq!(up_to_date["source"], "mirrorchyan", "code={code}: {up_to_date}");
        assert!(up_to_date["update"].is_null(), "code={code}");
        assert_eq!(up_to_date["warning"], expected_warning, "code={code}: {up_to_date}");
        assert_eq!(up_to_date["cdkExpired"].as_bool().unwrap_or(false), code == 7001, "code={code}");
    }

    // 7001 without version_name falls back to GitHub check and STILL reports warning + cdkExpired=true.
    let expired_fallback = execute(&install.request_with_cdk("stable", cdk), |url| match url {
        u if u == primary_url || u == backup_url => http(403, &json!({"code": 7001, "msg": "KEY_EXPIRED"})),
        u if u == latest_url => ok(&release("v2.10.0")),
        _ => panic!("unexpected URL: {url}"),
    });
    assert_eq!(expired_fallback["source"], "github");
    assert_eq!(expired_fallback["update"]["version"], "v2.10.0");
    assert_eq!(expired_fallback["warning"], "CDK 已过期，请续费或更换 CDK");
    assert_eq!(expired_fallback["cdkExpired"], true);

    // Unknown error code echoing the submitted CDK (raw or segment) must scrub msg and never leak CDK.
    let echoed = execute(&install.request_with_cdk("stable", cdk), |url| match url {
        u if u == primary_url => http(403, &json!({
            "code": 9999,
            "msg": format!("failed for {cdk}"),
            "data": {"version_name": "v2.9.0"}
        })),
        u if u == backup_url => Err("backup offline".to_owned()),
        _ => panic!("unexpected URL: {url}"),
    });
    assert_eq!(echoed["warning"], "未知错误 (9999)", "{echoed}");
    assert!(!echoed.to_string().contains(cdk));
    assert!(!echoed.to_string().contains("987654"));
}
