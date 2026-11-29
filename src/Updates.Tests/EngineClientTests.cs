using System.Diagnostics;
using System.Text.Json;
using Updates;

internal static class EngineClientTests
{
    public static async Task RunAsync()
    {
        var start = new ProcessStartInfo("dotnet");
        start.ArgumentList.Add(typeof(EngineClientTests).Assembly.Location);
        start.ArgumentList.Add("--engine-fixture");
        var result = await new UpdateEngineClient(start).CheckAsync(
            Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None);
        if (result.CurrentVersion != "1.0.0" || result.Update?.Version != "2.0.0"
            || result.Update.Notes != "新版说明\n第二行" || result.Update.Descriptor != "opaque:do-not-parse") {
            throw new Exception("Engine result display / opaque descriptor was not preserved.");
        }
        var betaCheck = await new UpdateEngineClient(FixtureStart("check-beta"))
            .CheckAsync(Path.GetTempPath(), UpdateChannel.Beta, CancellationToken.None);
        if (betaCheck.Update?.Version != "2.0.0") {
            throw new Exception("Beta channel check request did not reach the engine.");
        }
        Console.WriteLine("UPDATE TEST PASS: JSONL process adapter preserves display, channel and opaque descriptor.");
        var linked = await new UpdateEngineClient(FixtureStart("release-url"))
            .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None);
        if (result.Update.ReleaseUrl is not null
            || linked.Update?.ReleaseUrl != "https://github.com/owner/repo/releases/tag/v2.0.0"
            || linked.Update.Descriptor != result.Update.Descriptor) {
            throw new Exception("Release URL display field changed the opaque descriptor or became required.");
        }
        Console.WriteLine("UPDATE TEST PASS: optional release URL is separate from the opaque descriptor.");
        foreach (var mode in new[] { "bad-json", "duplicate", "no-newline", "oversize", "failed-result", "error" }) {
            var invalid = FixtureStart(mode);
            try {
                await new UpdateEngineClient(invalid).CheckAsync(
                    Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None);
                throw new Exception($"Invalid Engine response accepted: {mode}");
            } catch (Exception exception) when (exception is IOException or InvalidDataException) { }
        }
        try {
            await new UpdateEngineClient(FixtureStart("hang"), TimeSpan.FromMilliseconds(250))
                .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None);
            throw new Exception("Hanging Engine accepted.");
        } catch (IOException) { }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try {
            await new UpdateEngineClient(FixtureStart("hang")).CheckAsync(
                Path.GetTempPath(), UpdateChannel.Stable, cancelled.Token);
            throw new Exception("Cancelled check accepted.");
        } catch (OperationCanceledException) { }
        var noisy = await new UpdateEngineClient(FixtureStart("stderr"))
            .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None);
        if (noisy.Update?.Descriptor != result.Update.Descriptor) {
            throw new Exception("Diagnostic output corrupted the protocol.");
        }
        Console.WriteLine("UPDATE TEST PASS: invalid responses, bounded messages, timeout, cancellation and stderr.");
        await VerifyMirrorChyanProtocolAsync();
        Console.WriteLine("UPDATE TEST PASS: source, warning, no-descriptor update, check timeout and success diagnostics.");
        var updates = new List<EngineProgress>();
        var prepared = await new UpdateEngineClient(FixtureStart("prepare"))
            .PrepareAsync(Path.GetTempPath(), "opaque:do-not-parse", UpdateChannel.Stable,
                new CaptureProgress(updates), default);
        if (prepared is not { UpToDate: false, Reference: "opaque:prepared", Version: "2.1.0", Notes: "新说明",
                Source: UpdateSource.MirrorChyan, Reason: null }
            || updates.Count != 2
            || updates[0] is not { Phase: "source", Source: UpdateSource.MirrorChyan, Version: "2.1.0", Notes: "新说明" }
            || updates[1] is not { Phase: "download", Bytes: 10, Source: null }) {
            throw new Exception($"Prepare progress / result was not preserved: {prepared}");
        }
        var betaReference = await new UpdateEngineClient(FixtureStart("prepare-beta"))
            .PrepareAsync(Path.GetTempPath(), "opaque:do-not-parse", UpdateChannel.Beta,
                new CaptureProgress([]), default);
        if (betaReference.Reference != "opaque:prepared") {
            throw new Exception("Beta channel prepare request did not reach the engine.");
        }
        await VerifyPrepareOutcomesAsync();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try {
            await new UpdateEngineClient(FixtureStart("cancel"))
                .PrepareAsync(Path.GetTempPath(), "opaque:do-not-parse", UpdateChannel.Stable,
                    new CaptureProgress(updates), cancel.Token);
            throw new Exception("Cancelled prepare accepted.");
        } catch (OperationCanceledException) { }
        Console.WriteLine("UPDATE TEST PASS: prepare progress, channel, opaque reference and fixed cancellation.");
        await new UpdateEngineClient(FixtureStart("ready"))
            .InstallAsync(Path.GetTempPath(), "opaque:prepared", Environment.ProcessId, default);
        try {
            await new UpdateEngineClient(FixtureStart("not-ready"))
                .InstallAsync(Path.GetTempPath(), "opaque:prepared", Environment.ProcessId, default);
            throw new Exception("Install result accepted without ready.");
        } catch (InvalidDataException) { }
        Console.WriteLine("UPDATE TEST PASS: install returns only on ready.");
        foreach (var operation in new[] { "install", "check", "prepare" }) {
            foreach (var mode in new[] { "error-zero", "error", "copy-error" }) {
                var client = new UpdateEngineClient(FixtureStart(mode));
                try {
                    if (operation == "install") {
                        await client.InstallAsync(Path.GetTempPath(), "opaque:prepared",
                            Environment.ProcessId, default);
                    } else if (operation == "prepare") {
                        await client.PrepareAsync(Path.GetTempPath(), "opaque:do-not-parse", UpdateChannel.Stable,
                            new CaptureProgress([]), default);
                    } else {
                        await client.CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, default);
                    }
                    throw new Exception($"Engine error accepted: {operation}/{mode}");
                } catch (IOException exception) {
                    if (exception.Message != "已准备更新失效，请重新下载。") {
                        throw new Exception($"Engine error message lost: {operation}/{mode}: {exception.Message}");
                    }
                }
            }
        }
        Console.WriteLine("UPDATE TEST PASS: terminal errors preserve engine messages with exit code zero or nonzero.");
        Console.WriteLine("UPDATE TEST PASS: copy pre-ready error survives a successful parent process exit.");
        await VerifyDiagnosticsAsync();
        Console.WriteLine("UPDATE TEST PASS: failure diagnostics keep exit code, code and stderr tail out of Message.");
    }

    private static async Task VerifyMirrorChyanProtocolAsync()
    {
        if (UpdateEngineClient.DefaultCheckTimeout < TimeSpan.FromSeconds(75)) {
            throw new Exception($"Check timeout must cover MirrorChyan + GitHub worst-case budget + exit margin: {UpdateEngineClient.DefaultCheckTimeout}");
        }
        var noPackage = await new UpdateEngineClient(FixtureStart("no-descriptor"))
            .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None);
        if (noPackage.Source != UpdateSource.MirrorChyan
            || noPackage.Warning != "CDK 错误，请检查输入是否正确"
            || noPackage.Update is not { Version: "2.0.0", Notes: "Mirror说明", Descriptor: null, ReleaseUrl: null }
            || noPackage.Diagnostics != "check source=mirrorchyan fallback=no_download reason=github_unreachable") {
            throw new Exception($"No-descriptor update was not preserved: {noPackage}");
        }
        var nullDescriptor = await new UpdateEngineClient(FixtureStart("null-descriptor"))
            .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None);
        if (nullDescriptor.Source != UpdateSource.GitHub || nullDescriptor.Update?.Descriptor is not null) {
            throw new Exception($"Explicit null descriptor was not accepted: {nullDescriptor}");
        }
        var upToDateWarning = await new UpdateEngineClient(FixtureStart("latest-with-warning"))
            .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None);
        if (upToDateWarning.Source != UpdateSource.MirrorChyan
            || upToDateWarning.Update is not null
            || upToDateWarning.Warning != "CDK 已过期，请续费或更换 CDK") {
            throw new Exception($"Up-to-date check with warning was not preserved: {upToDateWarning}");
        }
        foreach (var mode in new[] { "bad-source", "empty-descriptor", "bad-descriptor", "bad-warning" }) {
            try {
                await new UpdateEngineClient(FixtureStart(mode))
                    .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None);
                throw new Exception($"Invalid MirrorChyan check field accepted: {mode}");
            } catch (InvalidDataException) { }
        }
        await VerifyCdkProtocolAsync();
    }

    private static async Task VerifyCdkProtocolAsync()
    {
        const string secretCdk = "Secret-CDK+1=2&3";
        const string signedToken = "SignedToken_999";

        // CDK passes exclusively via stdin (trimmed), never via CLI args; UTC expiry is parsed cleanly.
        var withCdk = await new UpdateEngineClient(FixtureStart("check-cdk"))
            .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None, $"  {secretCdk}  ");
        if (withCdk.CdkExpiresAtUtc != DateTimeOffset.FromUnixTimeSeconds(1_800_000_000) || withCdk.CdkExpired) {
            throw new Exception($"CDK UTC expiry was not preserved: {withCdk}");
        }

        // Blank CDK is omitted from stdin JSON.
        var blankCdk = await new UpdateEngineClient(FixtureStart("check-no-cdk"))
            .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None, "   ");
        if (blankCdk.CdkExpiresAtUtc is not null || blankCdk.CdkExpired) {
            throw new Exception($"Blank CDK should have no expiry: {blankCdk}");
        }

        // 7001 cdkExpired=true works without a timestamp.
        var expiredOnly = await new UpdateEngineClient(FixtureStart("cdk-expired-only"))
            .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None, secretCdk);
        if (!expiredOnly.CdkExpired || expiredOnly.CdkExpiresAtUtc is not null) {
            throw new Exception($"cdkExpired=true without timestamp was not preserved: {expiredOnly}");
        }

        // Prepare also forwards optional CDK only on stdin.
        var prepareRef = await new UpdateEngineClient(FixtureStart("prepare-cdk"))
            .PrepareAsync(Path.GetTempPath(), "opaque:do-not-parse", UpdateChannel.Stable,
                new CaptureProgress([]), CancellationToken.None, secretCdk);
        if (prepareRef.Reference != "opaque:prepared") {
            throw new Exception($"Prepare with CDK failed: {prepareRef}");
        }

        // Invalid expiry fields are rejected.
        foreach (var mode in new[] { "bad-expiry-zero", "bad-expiry-type", "bad-expiry-range", "bad-expired-flag" }) {
            try {
                await new UpdateEngineClient(FixtureStart(mode))
                    .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None, secretCdk);
                throw new Exception($"Invalid CDK expiry field accepted: {mode}");
            } catch (InvalidDataException) { }
        }

        // Defense in depth: leaked CDK or signed URL in engine stderr, warning or error message is scrubbed.
        var leakyResult = await new UpdateEngineClient(FixtureStart("leaky-result"))
            .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None, secretCdk);
        foreach (var text in new[] { leakyResult.Warning ?? "", leakyResult.Diagnostics ?? "" }) {
            foreach (var forbidden in new[] { secretCdk, Uri.EscapeDataString(secretCdk), signedToken, "sig=" }) {
                if (text.Contains(forbidden, StringComparison.OrdinalIgnoreCase)) {
                    throw new Exception($"Check result leaked `{forbidden}`: {text}");
                }
            }
        }
        try {
            await new UpdateEngineClient(FixtureStart("leaky-error"))
                .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, CancellationToken.None, secretCdk);
            throw new Exception("Leaky error accepted.");
        } catch (IOException exception) {
            var diagnostics = UpdateEngineClient.Diagnostics(exception) ?? "";
            foreach (var text in new[] { exception.Message, diagnostics }) {
                foreach (var forbidden in new[] { secretCdk, Uri.EscapeDataString(secretCdk), signedToken, "sig=" }) {
                    if (text.Contains(forbidden, StringComparison.OrdinalIgnoreCase)) {
                        throw new Exception($"Check error leaked `{forbidden}`: {text}");
                    }
                }
            }
        }
    }

    private static async Task VerifyPrepareOutcomesAsync()
    {
        var latest = await new UpdateEngineClient(FixtureStart("prepare-latest"))
            .PrepareAsync(Path.GetTempPath(), "opaque:do-not-parse", UpdateChannel.Stable, new CaptureProgress([]), default);
        if (latest is not { UpToDate: true, Reference: null }) {
            throw new Exception($"Up-to-date prepare was not distinguished from a prepared update: {latest}");
        }
        var updates = new List<EngineProgress>();
        var fallback = await new UpdateEngineClient(FixtureStart("prepare-fallback"))
            .PrepareAsync(Path.GetTempPath(), "opaque:do-not-parse", UpdateChannel.Stable,
                new CaptureProgress(updates), default);
        if (fallback is not { Source: UpdateSource.GitHub, Version: "2.0.0", Notes: null, Reason: "Mirror酱 拒绝了下载请求" }
            || !updates.Select(update => update.Source).SequenceEqual([UpdateSource.MirrorChyan, UpdateSource.GitHub])
            || updates[1].Reason != "Mirror酱 拒绝了下载请求") {
            throw new Exception($"Prepare fallback source and reason were not preserved: {fallback}");
        }
        foreach (var mode in new[] { "prepare-no-status", "prepare-no-reference", "prepare-bad-source" }) {
            try {
                await new UpdateEngineClient(FixtureStart(mode)).PrepareAsync(Path.GetTempPath(), "opaque:do-not-parse",
                    UpdateChannel.Stable, new CaptureProgress([]), default);
                throw new Exception($"Invalid prepare message accepted: {mode}");
            } catch (InvalidDataException) { }
        }
        Console.WriteLine("UPDATE TEST PASS: prepare reports source, fallback reason, final version and up-to-date.");
    }

    private static async Task VerifyDiagnosticsAsync()
    {
        try {
            await new UpdateEngineClient(FixtureStart("network-error")).CheckAsync(
                Path.GetTempPath(), UpdateChannel.Stable, default);
            throw new Exception("Network error accepted.");
        } catch (IOException exception) {
            var diagnostics = UpdateEngineClient.Diagnostics(exception);
            if (exception.Message != "检查更新失败，请稍后重试。"
                || diagnostics != "exit=1 code=network_error stderr=Release request failed: 底层错误 第二行") {
                throw new Exception($"Engine diagnostics wrong: {exception.Message} / {diagnostics}");
            }
        }
        try {
            await new UpdateEngineClient(FixtureStart("noisy-error")).CheckAsync(
                Path.GetTempPath(), UpdateChannel.Stable, default);
            throw new Exception("Noisy error accepted.");
        } catch (IOException exception) {
            var diagnostics = UpdateEngineClient.Diagnostics(exception) ?? "";
            if (!diagnostics.EndsWith("TAIL-MARKER", StringComparison.Ordinal) || diagnostics.Length > 4200) {
                throw new Exception($"Stderr must keep only its tail: {diagnostics.Length} chars.");
            }
        }
        try {
            await new UpdateEngineClient(FixtureStart("hang"), TimeSpan.FromMilliseconds(250))
                .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, default);
            throw new Exception("Hanging Engine accepted.");
        } catch (IOException exception) when (UpdateEngineClient.Diagnostics(exception) == "") { }
        try {
            await new UpdateEngineClient(FixtureStart("bad-json")).CheckAsync(
                Path.GetTempPath(), UpdateChannel.Stable, default);
            throw new Exception("Invalid message accepted.");
        } catch (InvalidDataException exception) when (UpdateEngineClient.Diagnostics(exception) is not null) { }
        try {
            await new UpdateEngineClient(new ProcessStartInfo(Path.Combine(Path.GetTempPath(), "no-such-engine.exe")))
                .CheckAsync(Path.GetTempPath(), UpdateChannel.Stable, default);
            throw new Exception("Missing Engine accepted.");
        } catch (System.ComponentModel.Win32Exception exception)
            when (UpdateEngineClient.Diagnostics(exception) == "") { }
    }

    public static async Task RunFixtureAsync()
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        var input = await Console.In.ReadLineAsync();
        using var request = JsonDocument.Parse(input!);
        if (request.RootElement.GetProperty("protocolVersion").GetInt32() != 1
            || !Path.IsPathFullyQualified(request.RootElement.GetProperty("installation").GetString()!)) {
            Environment.ExitCode = 2;
            return;
        }
        var mode = Environment.GetCommandLineArgs().Last();
        if (mode == "copy-error") {
            var start = FixtureStart("error");
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardInput = true;
            using var copy = Process.Start(start)!;
            await copy.StandardInput.WriteLineAsync(input);
            copy.StandardInput.Close();
            return; // Exit zero while the copy owns the inherited stdout and reports the error.
        }
        if (mode is "ready" or "not-ready") {
            if (request.RootElement.GetProperty("reference").GetString() != "opaque:prepared"
                || request.RootElement.GetProperty("guiPid").GetInt32() <= 0) {
                Environment.ExitCode = 2;
                return;
            }
            Console.WriteLine(JsonSerializer.Serialize(new {
                protocolVersion = 1, type = mode == "ready" ? "ready" : "result", operation = "install"
            }));
            if (mode == "ready") { await Task.Delay(200); }
            return;
        }
        if (mode is "prepare" or "prepare-beta" or "prepare-cdk" or "cancel") {
            var expectedChannel = mode == "prepare-beta" ? "beta" : "stable";
            if (request.RootElement.GetProperty("descriptor").GetString() != "opaque:do-not-parse"
                || request.RootElement.GetProperty("channel").GetString() != expectedChannel) {
                Environment.ExitCode = 2;
                return;
            }
            if (mode == "prepare-cdk") {
                if (!request.RootElement.TryGetProperty("cdk", out var cdkProp)
                    || cdkProp.GetString() != "Secret-CDK+1=2&3"
                    || Environment.GetCommandLineArgs().Any(arg => arg.Contains("Secret-CDK", StringComparison.Ordinal))) {
                    Environment.ExitCode = 2;
                    return;
                }
            }
            Console.WriteLine("""
                {"protocolVersion":1,"type":"progress","phase":"source","source":"mirrorchyan","version":"2.1.0","notes":"新说明"}
                """);
            Console.WriteLine("""
                {"protocolVersion":1,"type":"progress","phase":"download","bytes":10,"total":20,"bytesPerSecond":5}
                """);
            if (mode == "cancel") {
                using var cancelMessage = JsonDocument.Parse((await Console.In.ReadLineAsync())!);
                if (cancelMessage.RootElement.GetProperty("operation").GetString() != "cancel") {
                    Environment.ExitCode = 2;
                }
                Console.WriteLine("""{"protocolVersion":1,"type":"cancelled","operation":"prepare"}""");
            } else {
                Console.WriteLine("""
                    {"protocolVersion":1,"type":"result","operation":"prepare","status":"prepared","reference":"opaque:prepared","source":"mirrorchyan","version":"2.1.0","notes":"新说明"}
                    """);
            }
            return;
        }
        if (mode.StartsWith("prepare-", StringComparison.Ordinal)) {
            Console.WriteLine(mode switch {
                "prepare-latest" => """
                    {"protocolVersion":1,"type":"result","operation":"prepare","status":"upToDate","source":"mirrorchyan"}
                    """,
                "prepare-fallback" => """
                    {"protocolVersion":1,"type":"progress","phase":"source","source":"mirrorchyan","version":"2.0.0","notes":""}
                    {"protocolVersion":1,"type":"progress","phase":"source","source":"github","version":"2.0.0","reason":"Mirror酱 拒绝了下载请求"}
                    {"protocolVersion":1,"type":"result","operation":"prepare","status":"prepared","reference":"opaque:prepared","source":"github","version":"2.0.0","reason":"Mirror酱 拒绝了下载请求"}
                    """,
                "prepare-no-status" => """
                    {"protocolVersion":1,"type":"result","operation":"prepare","reference":"opaque:prepared","source":"github","version":"2.0.0"}
                    """,
                "prepare-no-reference" => """
                    {"protocolVersion":1,"type":"result","operation":"prepare","status":"prepared","source":"github","version":"2.0.0"}
                    """,
                _ => """
                    {"protocolVersion":1,"type":"result","operation":"prepare","status":"prepared","reference":"opaque:prepared","source":"ftp","version":"2.0.0"}
                    """
            });
            return;
        }
        if (mode == "hang") {
            await Task.Delay(TimeSpan.FromMinutes(1));
            return;
        }
        if (mode == "bad-json" || mode == "oversize") {
            var invalid = mode == "bad-json" ? "not json" : new string('x', UpdateEngineClient.MaxMessageBytes + 1);
            Console.WriteLine(invalid);
            return;
        }
        if (mode is "error" or "error-zero") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"error","code":"install_preflight","message":"已准备更新失效，请重新下载。"}
                """);
            Environment.ExitCode = mode == "error" ? 1 : 0;
            return;
        }
        if (mode is "network-error" or "noisy-error") {
            await Console.Error.WriteAsync(mode == "network-error"
                ? "Release request failed: 底层错误\r\n第二行\r\n" : new string('x', 128 * 1024) + "TAIL-MARKER");
            await Console.Error.FlushAsync();
            Console.WriteLine("""
                {"protocolVersion":1,"type":"error","code":"network_error","message":"检查更新失败，请稍后重试。"}
                """);
            Environment.ExitCode = 1;
            return;
        }
        if (mode == "stderr") {
            await Console.Error.WriteAsync(new string('x', 128 * 1024));
        }
        if (mode == "no-descriptor") {
            await Console.Error.WriteLineAsync("check source=mirrorchyan fallback=no_download reason=github_unreachable");
            await Console.Error.FlushAsync();
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"mirrorchyan","warning":"CDK 错误，请检查输入是否正确","update":{"version":"2.0.0","notes":"Mirror说明"}}
                """);
            return;
        }
        if (mode == "null-descriptor") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"github","update":{"version":"2.0.0","notes":"","descriptor":null}}
                """);
            return;
        }
        if (mode == "latest-with-warning") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"mirrorchyan","warning":"CDK 已过期，请续费或更换 CDK","update":null}
                """);
            return;
        }
        if (mode == "bad-source") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"ftp","update":null}
                """);
            return;
        }
        if (mode == "empty-descriptor") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"github","update":{"version":"2.0.0","notes":"","descriptor":""}}
                """);
            return;
        }
        if (mode == "bad-descriptor") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"github","update":{"version":"2.0.0","notes":"","descriptor":123}}
                """);
            return;
        }
        if (mode == "bad-warning") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"mirrorchyan","warning":123,"update":null}
                """);
            return;
        }
        if (mode == "check-cdk") {
            if (!request.RootElement.TryGetProperty("cdk", out var cdkProp)
                || cdkProp.GetString() != "Secret-CDK+1=2&3"
                || Environment.GetCommandLineArgs().Any(arg => arg.Contains("Secret-CDK", StringComparison.Ordinal))) {
                Environment.ExitCode = 2;
                return;
            }
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"mirrorchyan","cdkExpiresAtUnixUtc":1800000000,"update":null}
                """);
            return;
        }
        if (mode == "check-no-cdk") {
            if (request.RootElement.TryGetProperty("cdk", out _)) {
                Environment.ExitCode = 2;
                return;
            }
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"github","update":null}
                """);
            return;
        }
        if (mode == "cdk-expired-only") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"mirrorchyan","warning":"CDK 已过期，请续费或更换 CDK","cdkExpired":true,"update":null}
                """);
            return;
        }
        if (mode == "bad-expiry-zero") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"mirrorchyan","cdkExpiresAtUnixUtc":0,"update":null}
                """);
            return;
        }
        if (mode == "bad-expiry-type") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"mirrorchyan","cdkExpiresAtUnixUtc":"1800000000","update":null}
                """);
            return;
        }
        if (mode == "bad-expiry-range") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"mirrorchyan","cdkExpiresAtUnixUtc":999999999999999,"update":null}
                """);
            return;
        }
        if (mode == "bad-expired-flag") {
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"mirrorchyan","cdkExpired":"true","update":null}
                """);
            return;
        }
        if (mode == "leaky-result") {
            await Console.Error.WriteLineAsync("curl failed https://cdn.example/pkg.zip?sig=SignedToken_999&cdk=Secret-CDK%2B1%3D2%263");
            await Console.Error.FlushAsync();
            Console.WriteLine("""
                {"protocolVersion":1,"type":"result","operation":"check","currentVersion":"1.0.0","source":"mirrorchyan","warning":"未知错误 (9999): Secret-CDK+1=2&3 https://cdn.example/pkg.zip?sig=SignedToken_999","update":null}
                """);
            return;
        }
        if (mode == "leaky-error") {
            await Console.Error.WriteLineAsync("raw error Secret-CDK+1=2&3 https://cdn.example/pkg.zip?sig=SignedToken_999");
            await Console.Error.FlushAsync();
            Console.WriteLine("""
                {"protocolVersion":1,"type":"error","code":"network_error","message":"failed Secret-CDK+1=2&3 https://cdn.example/pkg.zip?sig=SignedToken_999"}
                """);
            Environment.ExitCode = 1;
            return;
        }
        var expectedCheckChannel = mode == "check-beta" ? "beta" : "stable";
        if (request.RootElement.GetProperty("operation").GetString() == "check"
            && request.RootElement.GetProperty("channel").GetString() != expectedCheckChannel) {
            Environment.ExitCode = 2;
            return;
        }
        var result = JsonSerializer.SerializeToNode(new {
            protocolVersion = 1, type = "result", operation = "check", currentVersion = "1.0.0",
            update = new { version = "2.0.0", notes = "新版说明\n第二行", descriptor = "opaque:do-not-parse" }
        })!;
        if (mode == "release-url") {
            result["update"]!["releaseUrl"] = "https://github.com/owner/repo/releases/tag/v2.0.0";
        }
        var message = result.ToJsonString();
        if (mode == "no-newline") {
            Console.Write(message);
        } else {
            Console.WriteLine(message);
        }
        if (mode == "duplicate") {
            Console.WriteLine(message);
        }
        if (mode == "failed-result") {
            Environment.ExitCode = 1;
        }
    }

    private static ProcessStartInfo FixtureStart(string mode)
    {
        var start = new ProcessStartInfo("dotnet");
        start.ArgumentList.Add(typeof(EngineClientTests).Assembly.Location);
        start.ArgumentList.Add("--engine-fixture");
        start.ArgumentList.Add(mode);
        return start;
    }

    private sealed class CaptureProgress(List<EngineProgress> values) : IProgress<EngineProgress>
    {
        public void Report(EngineProgress value) => values.Add(value);
    }
}
