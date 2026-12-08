using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Protocol;
using Sentry.Extensibility;
using Sentry.Protocol.Envelopes;

namespace Worker;

// Run telemetry through the Worker's IPC surface, observed as the envelopes a Sentry transport would send.
internal static class RunTelemetrySelfTests
{
    internal static readonly TelemetryOptions Options = new("https://public@o1.ingest.sentry.io/1",
        "Bunshin@1.0.0+test@1", "production", true, 1, 1) { Enabled = true };

    internal static (string Name, Action Body)[] Checks => [
        Check(VerifyRunTransactions), Check(VerifyTelemetryToggle), Check(VerifyTransactionSampling),
        Check(VerifyTelemetryFaults), Check(VerifyRedactionInFinalEnvelope), Check(VerifyNodeTraceSpans),
        Check(VerifyFailureEvents), Check(VerifyRegisteredStartFailure), Check(VerifyFailureEvidence)
    ];

    private static (string Name, Action Body) Check(Func<Task> body) =>
        ($"RunTelemetry.{body.Method.Name}", () => body().GetAwaiter().GetResult());

    // One Transaction per Run and one Span per Plan Item, pretask included; only the failed Run has an Error Event.
    private static async Task VerifyRunTransactions()
    {
        var transport = new CapturingTransport();
        var (succeeded, failed, stopped) = (Guid.Empty, Guid.Empty, Guid.Empty);
        await using (var harness = await TelemetryHarnessAsync(Options, transport)) {
            var options = ProtocolJson.ToElement(new Dictionary<string, object> {
                ["Mode"] = "Fast", ["Targets"] = new[] { "A", "B" },
                ["Login"] = new Dictionary<string, string> { ["password"] = "••••••", ["account"] = "", ["note"] = "x" }
            });
            var plan = PlanWithPretask(options);
            var request = RunSelfTests.Request(plan) with { RedactionValues = ["redact-me-77"] };
            succeeded = request.RunId;
            RunSelfTests.Expect(await harness.StartAsync(request) == "accepted", "带脱敏值的计划应被接受。");
            var pretask = await harness.Executions.ExecutingAsync(plan.Items[0].PlanItemId);
            pretask.ReportRunning();
            pretask.Complete(new RuntimeExecutionResult(RuntimeExecutionOutcome.Succeeded,
                ProtocolJson.ToElement(new { exitCode = 0 }), null));
            var task = await harness.Executions.ExecutingAsync(plan.Items[1].PlanItemId);
            task.ReportRunning();
            task.Complete(RuntimeExecutionOutcome.Succeeded);
            await harness.WaitForStateAsync(s => s.LastRun?.RunId == succeeded, "第一个 Run 应终结。");

            var snapshot = await harness.RequestAsync(ProtocolOperations.WorkerGetSnapshot, new { });
            var logs = await harness.RequestAsync(ProtocolOperations.LogGetSince, new LogGetSinceRequest(0, 500));
            RunSelfTests.Expect(!snapshot.Data.GetRawText().Contains("redact-me-77", StringComparison.Ordinal)
                && !logs.Data.GetRawText().Contains("redact-me-77", StringComparison.Ordinal),
                "RedactionValues 不得进入 Snapshot 或 Worker 日志。");

            var failing = RunSelfTests.Request(RunSelfTests.Plan(1));
            failed = failing.RunId;
            await harness.StartAsync(failing);
            (await harness.Executions.ExecutingAsync(failing.Plan.Items[0].PlanItemId))
                .Complete(RuntimeExecutionOutcome.Failed, "MaaTaskFailed");
            await harness.WaitForStateAsync(s => s.LastRun?.RunId == failed, "失败的 Run 应终结。");

            var stopping = RunSelfTests.Request(RunSelfTests.Plan(2));
            stopped = stopping.RunId;
            await harness.StartAsync(stopping);
            var running = await harness.Executions.ExecutingAsync(stopping.Plan.Items[0].PlanItemId);
            running.ReportRunning();
            await harness.StopAsync(stopped);
            await running.StopCalledAsync();
            running.Complete(RuntimeExecutionOutcome.Cancelled);
            await harness.WaitForStateAsync(s => s.LastRun?.RunId == stopped, "停止的 Run 应终结。");
        }

        var transactions = transport.Items("transaction").ToArray();
        var events = transport.Items("event").ToArray();
        RunSelfTests.Expect(transactions.Length == 3 && events.Length == 1
            && events[0].GetProperty("tags").GetProperty("run.id").GetString() == failed.ToString(),
            $"三个 Run 应各有一个 Transaction，只有失败的 Run 有失败事件：{transactions.Length}/{events.Length}");
        var byRun = transactions.ToDictionary(item => item.GetProperty("tags").GetProperty("run.id").GetString()!);
        var first = byRun[succeeded.ToString()];
        var spans = first.GetProperty("spans").EnumerateArray().ToArray();
        RunSelfTests.Expect(Status(first) == "ok" && spans.Length == 2
            && spans[0].GetProperty("op").GetString() == "pretask" && spans[1].GetProperty("op").GetString() == "task"
            && spans.All(span => Status(span) == "ok"), "成功 Run 的 Transaction 与每项 Span 应为 ok，pretask 单独标注。");
        var pretaskData = spans[0].GetProperty("data");
        var taskData = spans[1].GetProperty("data");
        RunSelfTests.Expect(pretaskData.GetProperty("exit_code").GetInt32() == 0
            && pretaskData.TryGetProperty("duration_ms", out _)
            && taskData.GetProperty("option.Mode").GetString() == "Fast"
            && taskData.GetProperty("option.Targets").GetString() == "A,B"
            && taskData.GetProperty("option.Login.password").GetString() == "filled"
            && taskData.GetProperty("option.Login.account").GetString() == "empty"
            && taskData.GetProperty("option.Login.note").GetString() == "filled",
            "Span 应带退出码、耗时和选项摘要；输入只报 filled/empty。");
        var second = byRun[failed.ToString()];
        RunSelfTests.Expect(Status(second) == "internal_error"
            && second.GetProperty("spans").EnumerateArray().Single() is var failedSpan
            && Status(failedSpan) == "internal_error", "失败的 Run 与 Plan Item 应为 internal_error。");
        var third = byRun[stopped.ToString()];
        RunSelfTests.Expect(Status(third) == "cancelled"
            && third.GetProperty("spans").EnumerateArray().Single() is var stoppedSpan
            && Status(stoppedSpan) == "cancelled",
            "停止的 Run 应为 cancelled，未开始的项不产生 Span。");

        var text = transport.Text;
        RunSelfTests.Expect(!text.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            && !text.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase)
            && !text.Contains("\"server_name\":\"" + Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            && !text.Contains("redact-me-77", StringComparison.Ordinal),
            "上报内容不得包含机器名、Windows 用户名或 RedactionValues。");
        var user = first.GetProperty("user").GetProperty("id").GetString()!;
        RunSelfTests.Expect(user.Length == 64 && user.All(Uri.IsHexDigit) && user == user.ToLowerInvariant()
            && user == TelemetryIdentity.AnonymousUserId(), "user.id 应为 MachineGuid 的加盐 SHA-256。");
    }

    private static async Task VerifyRegisteredStartFailure()
    {
        var transport = new CapturingTransport();
        var request = RunSelfTests.Request(RunSelfTests.Plan(2));
        await using (var harness = await TelemetryHarnessAsync(Options, transport)) {
            harness.Executions.FailCreate = _ => throw new InvalidDataException("scripted first execution failure");
            RunSelfTests.Expect(await harness.StartAsync(request) == "accepted", "首项创建失败后仍应确认接纳。");
            RunSelfTests.Expect(await harness.StartAsync(request) == "already_accepted", "重放应确认此前已接纳。");
        }

        var transaction = transport.Items("transaction").Single();
        var span = transaction.GetProperty("spans").EnumerateArray().Single();
        var tags = transport.Items("event").Single().GetProperty("tags");
        RunSelfTests.Expect(transaction.GetProperty("tags").GetProperty("run.id").GetString() == request.RunId.ToString()
            && Status(transaction) == "internal_error" && Status(span) == "internal_error"
            && tags.GetProperty("run.id").GetString() == request.RunId.ToString()
            && tags.GetProperty("task.name").GetString() == request.Plan.Items[0].TaskName
            && tags.GetProperty("failure.node").GetString() == "RunStartFailed",
            "首项创建失败的 Run 重放后仍应只有一个失败事务、首项 Span 和对应的 RunStartFailed 事件。");
    }

    // Turned off, nothing new is collected and the current Run is dropped; turned on, the next Run is reported.
    private static async Task VerifyTelemetryToggle()
    {
        var transport = new CapturingTransport();
        Guid reported;
        await using (var harness = await TelemetryHarnessAsync(Options with { Enabled = false }, transport)) {
            async Task<(RunStartRequest Request, ScriptedExecution Execution)> StartAsync()
            {
                var request = RunSelfTests.Request(RunSelfTests.Plan(1));
                await harness.StartAsync(request);
                var execution = await harness.Executions.ExecutingAsync(request.Plan.Items[0].PlanItemId);
                execution.ReportRunning();
                return (request, execution);
            }
            async Task FinishAsync((RunStartRequest Request, ScriptedExecution Execution) run)
            {
                run.Execution.Complete(RuntimeExecutionOutcome.Succeeded);
                await harness.WaitForStateAsync(s => s.LastRun?.RunId == run.Request.RunId, "Run 应终结。");
            }
            async Task SetAsync(bool enabled)
            {
                var response = await harness.RequestAsync(ProtocolOperations.FrameworkSetOptions,
                    new FrameworkSetOptionsRequest(new(), enabled));
                RunSelfTests.Expect(response.Success == true, "framework.setOptions 应成功。");
            }

            var startedWhileOff = await StartAsync();
            await SetAsync(true);
            await FinishAsync(startedWhileOff);
            var next = await StartAsync();
            reported = next.Request.RunId;
            await FinishAsync(next);
            var droppedWhileRunning = await StartAsync();
            await SetAsync(false);
            await FinishAsync(droppedWhileRunning);
            await FinishAsync(await StartAsync());
        }
        var transactions = transport.Items("transaction").ToArray();
        RunSelfTests.Expect(transactions.Length == 1
            && transactions[0].GetProperty("tags").GetProperty("run.id").GetString() == reported.ToString(),
            "只有开关开启期间开始并结束的 Run 应上报。");
    }

    // tracing=false reports errors only, and a zero sample rate drops every Transaction.
    private static async Task VerifyTransactionSampling()
    {
        foreach (var options in new[] { Options with { Tracing = false }, Options with { TracesSampleRate = 0 } }) {
            var transport = new CapturingTransport();
            await using (var harness = await TelemetryHarnessAsync(options, transport)) {
                await CompleteRunAsync(harness);
            }
            RunSelfTests.Expect(!transport.Items("transaction").Any(), $"不应发送 Transaction：{options}");
        }
    }

    // A broken transport, SDK or observer changes nothing the GUI can see about Runs, and never faults the Worker.
    private static async Task VerifyTelemetryFaults()
    {
        foreach (var transport in new[] { new CapturingTransport { Fail = true }, new() { Hang = true } }) {
            await using var harness = await TelemetryHarnessAsync(Options, transport);
            await CompleteRunAsync(harness);
            await FailRunAsync(harness);
            await CompleteRunAsync(harness);
        }
        await using (var harness = await TelemetryHarnessAsync(Options with { Dsn = "not a dsn" },
            new CapturingTransport())) {
            await CompleteRunAsync(harness);
        }
        await using (var harness = await RunHarness.CreateAsync(telemetry: Options,
            createTelemetry: (_, _) => new ThrowingTelemetry())) {
            await CompleteRunAsync(harness);
            await FailRunAsync(harness);
            harness.Host.ReportUnhandledException(new InvalidOperationException("scripted crash"));
            RunSelfTests.Expect((await harness.RequestAsync(ProtocolOperations.FrameworkSetOptions,
                new FrameworkSetOptionsRequest(new(), true))).Success == true, "遥测异常不得让 setOptions 失败。");
        }
    }

    // Whatever finally leaves the process — Transaction, Error Event, Sentry Log — carries no password the Run used
    // (raw or JSON-escaped) and no profile folder name; redacted items are still delivered, not silently dropped.
    // The names here are invented: redaction follows PI password inputs, never a particular project.
    private static async Task VerifyRedactionInFinalEnvelope()
    {
        const string pin = "731904";
        const string phrase = "pa\"ss\\wörd密钥";
        // Python's json.dumps escapes every non-ASCII character, in lower-case hex; .NET writes upper case.
        const string pythonPhrase = @"pa\""ss\\w\u00f6rd\u5bc6\u94a5";
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var transport = new CapturingTransport();
        await using (var harness = await TelemetryHarnessAsync(Options, transport)) {
            var options = ProtocolJson.ToElement(new Dictionary<string, object> {
                ["Mode"] = $"use-{pin}", ["Other"] = "Normal",
                ["Credentials"] = new Dictionary<string, string> { ["secret"] = "••••••" }
            });
            var plan = new RunPlan(ProtocolConstants.PlanVersion, DateTime.UtcNow, RunHarness.Project,
                RunHarness.ProfileDigest, ProtocolJson.ToElement(new { }), [
                    new(Guid.NewGuid(), $"Sync-{pin}", "同步", "SyncEntry", options, ProtocolJson.ToElement(new { }))
                ]);
            // A short numeric password also matches digits the SDK writes, such as timestamps; those must not cost
            // the whole item.
            var request = RunSelfTests.Request(plan) with { RedactionValues = [pin, phrase, "2026", ""] };
            await harness.StartAsync(request);
            var execution = await harness.Executions.ExecutingAsync(plan.Items[0].PlanItemId);
            execution.ReportRunning();
            // Stand-ins for the uploads later tickets add: an Agent stderr line in an exception, a log line, an extra.
            Sentry.SentrySdk.CaptureException(new InvalidOperationException(
                $"agent.stderr: login {pin} with {phrase} from {profile}\\agent"));
            Sentry.SentrySdk.CaptureMessage($"agent stdout: {{\"password\": \"{pythonPhrase}\"}}");
            Sentry.SentrySdk.CaptureMessage($"worker log: {phrase}", scope => scope.SetExtra("detail",
                new { text = $"{pin} at {profile}", nested = new[] { phrase } }));
            // A log's text is fixed once created: callers scrub first, and one that still leaks is refused.
            Sentry.SentrySdk.Logger.LogWarning($"maafw: input_text {pin} {phrase} {profile}");
            // An item whose scrubbing fails is dropped, never sent as it was.
            Sentry.SentrySdk.CaptureMessage("unscrubbable item", scope => scope.SetExtra("value", new Unreadable()));
            // What this ticket's own paths report: a failed node, the failure reason, a fault and a crash.
            execution.Emit("Tasker.Task.Starting", new { task_id = 1, entry = "SyncEntry" });
            execution.Emit("Node.PipelineNode.Failed", new { task_id = 1, node_id = 2, name = $"Login-{pin}" });
            execution.Complete(new RuntimeExecutionResult(RuntimeExecutionOutcome.Failed, null,
                new StructuredReason("MaaTaskFailed", $"input {phrase} at {profile}")));
            await harness.WaitForStateAsync(s => s.LastRun?.RunId == request.RunId, "Run 应终结。");
            var faulting = RunSelfTests.Request(RunSelfTests.Plan(1));
            await harness.StartAsync(faulting);
            (await harness.Executions.ExecutingAsync(faulting.Plan.Items[0].PlanItemId)).Complete(
                new RuntimeExecutionResult(RuntimeExecutionOutcome.StopTimedOut, null,
                    new StructuredReason("StopTimeout", $"agent {pin} still running in {profile}")));
            await harness.WaitForStateAsync(s => s.WorkerState == WorkerState.Faulted, "Worker 应进入 Faulted。");
            harness.Host.ReportUnhandledException(new InvalidOperationException($"crashed with {phrase}"));
        }

        var text = transport.Text;
        static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch {
            JsonValueKind.Object => element.EnumerateObject().SelectMany(item => Strings(item.Value).Append(item.Name)),
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
            JsonValueKind.String => [element.GetString()!],
            _ => []
        };
        var decoded = new[] { "event", "transaction", "log" }.SelectMany(transport.Items).SelectMany(Strings)
            .ToArray();
        foreach (var secret in new[] { pin, phrase, profile }) {
            string[] forms = [secret, JsonEncodedText.Encode(secret).ToString(),
                JsonEncodedText.Encode(secret, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
                    .ToString(), .. secret == phrase ? [pythonPhrase] : Array.Empty<string>()];
            // An escaped form reaches the envelope escaped once more, so the decoded strings are searched as well.
            foreach (var form in forms) {
                RunSelfTests.Expect(!text.Contains(form, StringComparison.OrdinalIgnoreCase)
                    && !decoded.Any(value => value.Contains(form, StringComparison.OrdinalIgnoreCase)),
                    $"最终 envelope 不得包含密码或用户目录：{form}");
            }
        }
        var transaction = transport.Items("transaction").First();
        var span = transaction.GetProperty("spans").EnumerateArray()
            .Single(item => item.GetProperty("op").GetString() == "task");
        RunSelfTests.Expect(span.GetProperty("data").GetProperty("option.Other").GetString() == "Normal"
            && span.GetProperty("data").GetProperty("option.Mode").GetString()!.Contains("[Filtered]"),
            "Span 中的密码应被替换，其余内容保留；空值不得导致整体替换。");
        RunSelfTests.Expect(!transport.Text.Contains("unscrubbable item"), "清洗失败的上报必须丢弃。");
        RunSelfTests.Expect(transport.Items("event").Count() == 6 && transport.Text.Contains("[Filtered]"),
            "含密码的事件应脱敏后照常发送，而不是被丢弃。");
    }

    // PI v2.9.1: an explicit focus trace decides; otherwise only Node.PipelineNode.Failed is traced, with or without
    // focus. A pipeline step's duration runs from its Starting. Node Spans are bounded and never take the room a
    // later Plan Item needs for its own Span.
    private static async Task VerifyNodeTraceSpans()
    {
        var transport = new CapturingTransport();
        await using (var harness = await TelemetryHarnessAsync(Options, transport)) {
            var request = RunSelfTests.Request(RunSelfTests.Plan(2));
            await harness.StartAsync(request);
            var execution = await harness.Executions.ExecutingAsync(request.Plan.Items[0].PlanItemId);
            execution.ReportRunning();
            object Node(string name, int node, object? focus = null) =>
                new { task_id = 7, node_id = node, name, focus };
            execution.Emit("Tasker.Task.Starting", new { task_id = 7, entry = "Entry1" });
            execution.Emit("Node.PipelineNode.Starting", Node("Untraced", 1));
            execution.Emit("Node.PipelineNode.Succeeded", Node("Untraced", 1));
            execution.Emit("Node.PipelineNode.Starting", Node("Slow", 2));
            Thread.Sleep(30);
            execution.Emit("Node.PipelineNode.Failed", Node("Slow", 2));
            execution.Emit("Node.PipelineNode.Failed", Node("Muted", 3,
                new Dictionary<string, object> { ["Node.PipelineNode.Failed"] = new { trace = false } }));
            execution.Emit("Node.Action.Succeeded", Node("Opted", 4, new Dictionary<string, object> {
                ["Node.Action.Succeeded"] = new { content = "{name}", trace = true } }));
            execution.Emit("Node.Recognition.Succeeded", Node("Logged", 5,
                new Dictionary<string, object> { ["Node.Recognition.Succeeded"] = "{name}" }));
            for (var index = 0; index < 1005; index++) {
                execution.Emit("Node.PipelineNode.Failed", Node("Flood", 100 + index));
            }
            execution.Complete(RuntimeExecutionOutcome.Succeeded);
            var next = await harness.Executions.ExecutingAsync(request.Plan.Items[1].PlanItemId);
            next.ReportRunning();
            next.Complete(RuntimeExecutionOutcome.Succeeded);
            await harness.WaitForStateAsync(s => s.LastRun?.RunId == request.RunId, "Run 应终结。");
        }
        var all = transport.Items("transaction").Single().GetProperty("spans").EnumerateArray().ToArray();
        var spans = all.Where(span => span.GetProperty("op").GetString() == "node").ToArray();
        RunSelfTests.Expect(all.Count(span => span.GetProperty("op").GetString() == "task") == 2,
            "节点 Span 不得挤掉后续 Plan Item 自己的 Span。");
        string[] Named(string name) => spans.Where(span => span.GetProperty("description").GetString() == name)
            .Select(span => span.GetProperty("data").GetProperty("message").GetString()!).ToArray();
        RunSelfTests.Expect(Named("Untraced").Length == 0 && Named("Muted").Length == 0 && Named("Logged").Length == 0
            && Named("Slow").SequenceEqual(["Node.PipelineNode.Failed"])
            && Named("Opted").SequenceEqual(["Node.Action.Succeeded"]), "节点 Span 应遵守 trace 显式值与默认值。");
        var slow = spans.Single(span => span.GetProperty("description").GetString() == "Slow");
        RunSelfTests.Expect(slow.GetProperty("data").GetProperty("duration_ms").GetInt64() >= 25
            && Status(slow) == "internal_error" && spans.Length is > 990 and <= 998,
            $"失败节点应带耗时与错误状态，节点 Span 有上限而不是全部上报：{spans.Length}");
    }

    // One Error Event per failed Plan Item, grouped by the node that ended the task: the project recovers through
    // on_error, so the first failure may not be the cause. Without a node failure the Worker's reason code is the cause.
    private static async Task VerifyFailureEvents()
    {
        var transport = new CapturingTransport();
        await using (var harness = await TelemetryHarnessAsync(Options, transport)) {
            async Task<ScriptedExecution> StartAsync(RunPlan plan)
            {
                var request = RunSelfTests.Request(plan);
                await harness.StartAsync(request);
                var execution = await harness.Executions.ExecutingAsync(plan.Items[0].PlanItemId);
                execution.ReportRunning();
                return execution;
            }
            async Task FailAsync(ScriptedExecution execution, string code)
            {
                execution.Complete(RuntimeExecutionOutcome.Failed, code);
                await harness.WaitForStateAsync(s => s.LastRun?.Items[0].PlanItemId == execution.Item.PlanItemId,
                    "Run 应终结。");
            }
            object Node(int task, string name) => new { task_id = task, node_id = 1, name };

            var recovered = await StartAsync(RunSelfTests.Plan(1));
            recovered.Emit("Tasker.Task.Starting", new { task_id = 1, entry = "Entry1" });
            recovered.Emit("Node.NextList.Failed", Node(1, "Recovered"));
            recovered.Emit("Node.PipelineNode.Failed", Node(1, "Recovered"));
            recovered.Emit("Node.NextList.Failed", Node(2, "Nested"));
            recovered.Emit("Node.PipelineNode.Failed", Node(2, "Nested"));
            recovered.Emit("Node.Action.Failed", Node(1, "Fatal"));
            recovered.Emit("Node.PipelineNode.Failed", Node(1, "Fatal"));
            recovered.Emit("Tasker.Task.Failed", new { task_id = 1, entry = "Entry1" });
            await FailAsync(recovered, "MaaTaskFailed");

            var exited = await StartAsync(RunSelfTests.Plan(1));
            exited.Emit("Tasker.Task.Starting", new { task_id = 5, entry = "Entry1" });
            exited.Emit("Node.PipelineNode.Starting", Node(5, "Recovered2"));
            exited.Emit("Node.NextList.Failed", Node(5, "Recovered2"));
            exited.Emit("Node.PipelineNode.Failed", Node(5, "Recovered2"));
            exited.Emit("Node.PipelineNode.Starting", Node(5, "After"));
            exited.Emit("Tasker.Task.Failed", new { task_id = 5, entry = "Entry1" });
            await FailAsync(exited, "AgentExited");

            var silent = await StartAsync(RunSelfTests.Plan(1));
            silent.Emit("Tasker.Task.Starting", new { task_id = 3, entry = "Entry1" });
            await FailAsync(silent, "MaaTaskFailed");
            await FailAsync(await StartAsync(RunSelfTests.Plan(1)), "RunExecutionFailed");
            var pretaskPlan = PlanWithPretask(ProtocolJson.ToElement(new { }));
            await FailAsync(await StartAsync(pretaskPlan with { Items = [pretaskPlan.Items[0]] }), "PretaskExitCode");

            var stopping = RunSelfTests.Request(RunSelfTests.Plan(1));
            await harness.StartAsync(stopping);
            var stopped = await harness.Executions.ExecutingAsync(stopping.Plan.Items[0].PlanItemId);
            stopped.ReportRunning();
            await harness.StopAsync(stopping.RunId);
            await stopped.StopCalledAsync();
            stopped.Complete(RuntimeExecutionOutcome.Cancelled);
            await harness.WaitForStateAsync(s => s.LastRun?.RunId == stopping.RunId, "停止的 Run 应终结。");

            var faulting = await StartAsync(RunSelfTests.Plan(1));
            faulting.Complete(new RuntimeExecutionResult(RuntimeExecutionOutcome.StopTimedOut, null,
                new StructuredReason("StopTimeout", "scripted stop timeout")));
            await harness.WaitForStateAsync(s => s.WorkerState == WorkerState.Faulted, "Worker 应进入 Faulted。");
            harness.Host.ReportUnhandledException(new InvalidOperationException("scripted unhandled failure"));
        }

        var events = transport.Items("event").ToArray();
        string[] Fingerprint(JsonElement item) => item.TryGetProperty("fingerprint", out var parts)
            ? parts.EnumerateArray().Select(part => part.GetString()!).ToArray() : [];
        var failures = events.Where(item => Fingerprint(item).FirstOrDefault() == "task-failure").ToArray();
        RunSelfTests.Expect(failures.Length == 5, $"五个失败的 Plan Item 应各有一个失败事件：{failures.Length}");
        var recent = failures[0].GetProperty("extra").GetProperty("failure.recent").GetRawText();
        RunSelfTests.Expect(Fingerprint(failures[0]).SequenceEqual(["task-failure", "test", "Task1", "Fatal",
                "action"]) && recent.Contains("Recovered") && recent.Contains("Nested"),
            $"根因应是主任务最后一个失败节点，其余失败只作上下文：{string.Join("/", Fingerprint(failures[0]))}");
        RunSelfTests.Expect(Fingerprint(failures[1])[3..].SequenceEqual(["AgentExited", "worker"])
            && failures[1].GetProperty("extra").GetProperty("failure.recent").GetRawText().Contains("Recovered2"),
            "已被 on_error 恢复的失败不能成为根因，只作上下文。");
        RunSelfTests.Expect(Fingerprint(failures[2])[3..].SequenceEqual(["MaaTaskFailed", "worker"])
            && Fingerprint(failures[3])[3..].SequenceEqual(["RunExecutionFailed", "worker"])
            && Fingerprint(failures[4])[2..].SequenceEqual(["Launch", "PretaskExitCode", "pretask"]),
            "没有节点失败时，根因应是 StructuredReason code。");
        RunSelfTests.Expect(events.Count(item => Fingerprint(item).FirstOrDefault() == "worker.faulted") == 1
            && events.Count(item => item.GetProperty("tags").TryGetProperty("exception.source", out var source)
                && source.GetString() == "worker.unhandled") == 1
            && events.Length == 7, $"Faulted 与未处理异常应各报一次，用户停止不报错误：{events.Length}");
    }

    // Callbacks and a failed Plan Item reach every telemetry path, yet the Run ends as it would without telemetry.
    private static async Task FailRunAsync(RunHarness harness)
    {
        var request = RunSelfTests.Request(RunSelfTests.Plan(2));
        await harness.StartAsync(request);
        var execution = await harness.Executions.ExecutingAsync(request.Plan.Items[0].PlanItemId);
        execution.ReportRunning();
        execution.Emit("Tasker.Task.Starting", new { task_id = 1, entry = "Entry1" });
        execution.Emit("Node.PipelineNode.Starting", new { task_id = 1, node_id = 1, name = "A" });
        execution.Emit("Node.PipelineNode.Failed", new { task_id = 1, node_id = 1, name = "A" });
        execution.Complete(RuntimeExecutionOutcome.Failed, "MaaTaskFailed");
        var final = await harness.WaitForStateAsync(s => s.LastRun?.RunId == request.RunId, "Run 应终结。");
        RunSelfTests.Expect(final is { WorkerState: WorkerState.Ready, LastRun.State: RunState.Failed }
            && final.LastRun.Items[0].State == PlanItemState.Failed
            && final.LastRun.Items[1].State == PlanItemState.Cancelled,
            "遥测不得改变失败 Run 的结果、Plan Item 状态或 Worker State。");
    }

    // A failed MaaTask carries its own window of maafw.log and Worker log as Sentry Logs, always, and its screenshots
    // as a sampled zip; the next Run, starting at once, adds nothing to it, and no password leaves.
    private static async Task VerifyFailureEvidence()
    {
        const string pin = "583120";
        const int agent = 4242;
        foreach (var rate in new[] { 1.0, 0.0 }) {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
                "FailureEvidence_" + Guid.NewGuid().ToString("N"))).FullName;
            var debug = Directory.CreateDirectory(Path.Combine(root, "debug", "on_error")).Parent!.FullName;
            var transport = new CapturingTransport();
            string Line(int pid, string text) =>
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}][INF][Px{pid}][Tx1][Test] {text}";
            try {
                await using (var harness = await RunHarness.CreateAsync(projectRoot: root,
                    telemetry: Options with { FailureAttachmentsSampleRate = rate },
                    createTelemetry: (manifest, logs) => RunTelemetry.Create(manifest, (_, _, _) => { }, transport,
                        logs))) {
                    var failing = RunSelfTests.Request(RunSelfTests.Plan(1)) with { RedactionValues = [pin] };
                    await harness.StartAsync(failing);
                    var execution = await harness.Executions.ExecutingAsync(failing.Plan.Items[0].PlanItemId);
                    execution.ReportRunning();
                    execution.ReportAgent(agent);
                    File.AppendAllLines(Path.Combine(debug, "maafw.log"), [
                        Line(Environment.ProcessId, $"worker input_text {pin}"), Line(agent, "agent custom action"),
                        // maafw.log is full of JSON; braces must not turn a log into a broken template.
                        Line(agent, "details {\"name\":\"Node\",\"x\":{}}"),
                        Line(9999, "foreign process")
                    ]);
                    File.WriteAllBytes(Path.Combine(debug, "on_error", "failed.png"), [1, 2, 3]);
                    execution.Complete(RuntimeExecutionOutcome.Failed, "MaaTaskFailed");
                    await harness.WaitForStateAsync(s => s.LastRun?.RunId == failing.RunId, "失败的 Run 应终结。");

                    var next = RunSelfTests.Request(RunSelfTests.Plan(1));
                    await harness.StartAsync(next);
                    var nextExecution = await harness.Executions.ExecutingAsync(next.Plan.Items[0].PlanItemId);
                    File.AppendAllLines(Path.Combine(debug, "maafw.log"), [Line(Environment.ProcessId, "next run")]);
                    File.WriteAllBytes(Path.Combine(debug, "on_error", "next.png"), [4, 5, 6]);
                    nextExecution.Complete(RuntimeExecutionOutcome.Succeeded);
                    await harness.WaitForStateAsync(s => s.LastRun?.RunId == next.RunId, "下一个 Run 应终结。");
                    // The SDK can split these three lines across log batches.
                    using var timeout = new CancellationTokenSource(RunHarness.WaitLimit);
                    while (true) {
                        var bodies = LogBodies(transport);
                        if (bodies.Contains("agent custom action") && bodies.Contains("worker input_text [Filtered]")
                            && bodies.Contains("details {\"name\":\"Node\",\"x\":{}}")) break;
                        await Task.Delay(100, timeout.Token);
                    }
                }

                var failure = transport.Items("event").Single();
                var extra = failure.GetProperty("extra");
                var text = transport.Text;
                RunSelfTests.Expect(extra.GetProperty("logs.status").GetString() == "captured"
                    && text.Contains("agent custom action") && text.Contains("worker input_text [Filtered]")
                    && LogBodies(transport).Contains("details {\"name\":\"Node\",\"x\":{}}")
                    && !text.Contains("foreign process") && !text.Contains("next run") && !text.Contains(pin),
                    $"失败证据日志应只含本项的时间窗和进程，且已脱敏：rate={rate}");
                var zips = transport.Payloads("attachment").ToArray();
                if (rate == 1.0) {
                    using var archive = new ZipArchive(new MemoryStream(zips.Single()), ZipArchiveMode.Read);
                    RunSelfTests.Expect(extra.GetProperty("attachment.status").GetString() == "attached"
                        && archive.Entries.Select(entry => entry.FullName).SequenceEqual(["on_error/failed.png"]),
                        "抽中时应附带本项时间窗内的截图 zip。");
                } else {
                    RunSelfTests.Expect(zips.Length == 0
                        && extra.GetProperty("attachment.status").GetString() == "not_sampled",
                        "采样率为 0 时不附截图，但失败事件与日志照常发送。");
                }
            } finally {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // The text of every Sentry Log sent, decoded from the envelope.
    private static string LogBodies(CapturingTransport transport) => string.Join("\n", transport.Items("log")
        .SelectMany(batch => batch.GetProperty("items").EnumerateArray())
        .Select(log => log.GetProperty("body").GetString()));

    private static async Task CompleteRunAsync(RunHarness harness)
    {
        var request = RunSelfTests.Request(RunSelfTests.Plan(2));
        RunSelfTests.Expect(await harness.StartAsync(request) == "accepted", "遥测故障不得影响接受 Run。");
        foreach (var item in request.Plan.Items) {
            var execution = await harness.Executions.ExecutingAsync(item.PlanItemId);
            execution.ReportRunning();
            execution.Complete(RuntimeExecutionOutcome.Succeeded);
        }
        var final = await harness.WaitForStateAsync(s => s.LastRun?.RunId == request.RunId, "Run 应终结。");
        RunSelfTests.Expect(final is { WorkerState: WorkerState.Ready, LastRun.State: RunState.Succeeded }
            && final.LastRun.Items.All(item => item.State == PlanItemState.Succeeded),
            "遥测不得改变 Run 结果、Plan Item 状态或 Worker State。");
    }

    private static Task<RunHarness> TelemetryHarnessAsync(TelemetryOptions options, CapturingTransport transport) =>
        RunHarness.CreateAsync(telemetry: options,
            createTelemetry: (manifest, logs) => RunTelemetry.Create(manifest, (_, _, _) => { }, transport, logs));

    private static RunPlan PlanWithPretask(JsonElement taskOptions)
    {
        var empty = ProtocolJson.ToElement(new { });
        RunPlanItem[] items = [
            new(Guid.NewGuid(), "Launch", "启动", string.Empty, empty, ProtocolJson.ToElement(Array.Empty<object>())) {
                Kind = PlanItemKind.Pretask, Program = new PretaskCommand("launch.exe", ["--fast"])
            },
            new(Guid.NewGuid(), "Daily", "日常", "DailyEntry", taskOptions, empty)
        ];
        return new RunPlan(ProtocolConstants.PlanVersion, DateTime.UtcNow, RunHarness.Project,
            RunHarness.ProfileDigest, empty, items);
    }

    private static string? Status(JsonElement item) =>
        item.TryGetProperty("status", out var status) ? status.GetString()
        : item.GetProperty("contexts").GetProperty("trace").GetProperty("status").GetString();

    private sealed class Unreadable
    {
        public string Value => throw new InvalidOperationException("scripted unreadable value");
    }

    private sealed class ThrowingTelemetry : IRunTelemetry
    {
        public void SetEnabled(bool enabled) => throw new InvalidOperationException("scripted telemetry fault");
        public void Register(IReadOnlyList<string> redactionValues) =>
            throw new InvalidOperationException("scripted telemetry fault");
        public void Observe(WorkerSnapshot snapshot) => throw new InvalidOperationException("scripted telemetry fault");
        public void OnTaskerEvent(Guid planItemId, string message, string details, bool? trace) =>
            throw new InvalidOperationException("scripted telemetry fault");
        public void CaptureUnhandled(Exception exception) =>
            throw new InvalidOperationException("scripted telemetry fault");
        public void AgentStarted(Guid planItemId, int processId) =>
            throw new InvalidOperationException("scripted telemetry fault");
        public void Dispose() => throw new InvalidOperationException("scripted telemetry fault");
    }
}

// Keeps every envelope the SDK sends, serialized as it would go over the wire.
internal sealed class CapturingTransport : ITransport
{
    private readonly object _gate = new();
    private readonly List<byte[]> _envelopes = [];

    internal bool Fail { get; init; }

    // Never completes until the SDK gives up, like a network that accepts the connection and then stalls.
    internal bool Hang { get; init; }

    public async Task SendEnvelopeAsync(Envelope envelope, CancellationToken cancellationToken = default)
    {
        if (Fail) {
            throw new IOException("scripted transport failure");
        }
        if (Hang) {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        using var stream = new MemoryStream();
        await envelope.SerializeAsync(stream, null, cancellationToken);
        lock (_gate) {
            _envelopes.Add(stream.ToArray());
        }
    }

    internal string Text
    {
        get
        {
            lock (_gate) {
                return string.Join("\n", _envelopes.Select(Encoding.UTF8.GetString));
            }
        }
    }

    internal IEnumerable<byte[]> Payloads(string type)
    {
        byte[][] envelopes;
        lock (_gate) {
            envelopes = _envelopes.ToArray();
        }
        return envelopes.SelectMany(Parse).Where(item => item.Type == type).Select(item => item.Payload).ToArray();
    }

    // The JSON payloads of every item of the given type, in the order sent.
    internal IEnumerable<JsonElement> Items(string type)
    {
        byte[][] envelopes;
        lock (_gate) {
            envelopes = _envelopes.ToArray();
        }
        foreach (var envelope in envelopes) {
            foreach (var (itemType, payload) in Parse(envelope)) {
                if (itemType == type) {
                    yield return JsonDocument.Parse(payload).RootElement.Clone();
                }
            }
        }
    }

    internal static IEnumerable<(string Type, byte[] Payload)> Parse(byte[] envelope)
    {
        var position = Line(envelope, 0).Next;
        while (position < envelope.Length) {
            var (header, next) = Line(envelope, position);
            if (header.Length == 0) {
                position = next;
                continue;
            }
            using var document = JsonDocument.Parse(header);
            var type = document.RootElement.GetProperty("type").GetString()!;
            byte[] payload;
            if (document.RootElement.TryGetProperty("length", out var length)) {
                payload = envelope.AsSpan(next, length.GetInt32()).ToArray();
                next = Math.Min(envelope.Length, next + length.GetInt32() + 1);
            } else {
                (payload, next) = Line(envelope, next);
            }
            yield return (type, payload);
            position = next;
        }
    }

    private static (byte[] Content, int Next) Line(byte[] data, int start)
    {
        var end = Array.IndexOf(data, (byte)'\n', start);
        return end < 0 ? (data[start..], data.Length) : (data[start..end], end + 1);
    }
}
