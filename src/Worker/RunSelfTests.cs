using System.Text.Json;
using Protocol;

namespace Worker;

// Characterizes the Worker's Run rules through its IPC surface with scripted Plan Item executions (#16).
internal static partial class RunSelfTests
{
    private const int RaceIterations = 16;
    private static readonly TimeSpan StoppingWriteHold = TimeSpan.FromMilliseconds(300);

    internal static (string Name, Action Body)[] Checks => [
        Scenario("A1/C2/W3", VerifyAcceptedRunAsync),
        Scenario("A1", VerifyRegisteredStartFailureAsync),
        Scenario("A1", VerifyProtocolVersionMismatchAsync),
        Scenario("A2", VerifyRetryWhileActiveAsync),
        Scenario("A3/A4/A10", VerifyRetryAfterTerminalAsync),
        Scenario("A5/A6/A7/A8", VerifyLedgerPrecedesStateAsync),
        Scenario("A7", VerifyStartingWorkerRejectsAsync, initialize: false),
        Scenario("A7", VerifyNotReadyWorkerRejectsAsync, initialize: false),
        Scenario("A9", VerifyPlanValidationAsync),
        Scenario("P1", VerifyPretaskProgressionAsync),
        Scenario("P2", VerifyPretaskOnlyAsync),
        Scenario("P3", VerifyPretaskFailureAsync),
        Scenario("P4", VerifyPretaskValidationAsync),
        Scenario("A9", VerifySnapshotReserveAsync, initialize: false),
        Scenario("R1-R4/C2", VerifyProgressionAsync),
        Scenario("F1", VerifyFailureBeforeRunningAsync),
        Scenario("F2", VerifyFailureMidPlanAsync),
        Scenario("F3", VerifyCleanupFailureAsync),
        Scenario("S1/S3/W1", VerifyStopRunningAsync),
        Scenario("S2", VerifyStopStartingAsync),
        Scenario("S4/S5", VerifyStopWinsEveryOutcomeAsync),
        Scenario("S6", VerifyStopBeforeCompletionAsync),
        Scenario("S7", VerifyCompletionBeforeStopAsync),
        Scenario("S8", VerifyStopMismatchAsync),
        Scenario("S9", VerifyStopFailureOnlyLogsAsync),
        Scenario("T1/T2", VerifyStopTimedOutContractAsync),
        Scenario("L1", VerifyExecutionThrowsAsync),
        Scenario("L2", VerifyNextExecutionFailsAsync),
        Scenario("C3", VerifyRunningRacesStopAsync),
        Scenario("C4", VerifyCompletionRacesStopAsync),
        Scenario("C5", VerifyConcurrentSnapshotsAsync),
        Scenario("W2", VerifyStopSurvivesWriteFailureAsync),
        Scenario("IPC", VerifyRunSurvivesPartialEventReconnectAsync, reconnect: true),
        Scenario("IPC", VerifyRunSurvivesPartialRequestReconnectAsync, reconnect: true),
        Scenario("W5", VerifyUnknownOperationRejectedAsync)
    ];

    private static (string Name, Action Body) Scenario(
        string id, Func<RunHarness, Task> body, bool initialize = true, bool reconnect = false) =>
        ($"Run.{id}.{body.Method.Name}", () => ScenarioAsync(id, body, initialize, reconnect).GetAwaiter().GetResult());

    // C1 applies to every scenario: no execution member may be called while the state lock is held.
    private static async Task ScenarioAsync(string id, Func<RunHarness, Task> body, bool initialize, bool reconnect)
    {
        await using var harness = await RunHarness.CreateAsync(initialize, reconnect: reconnect);
        try {
            await body(harness);
        } catch (Exception exception) {
            throw new InvalidOperationException($"Run 特征测试 {id} 失败：{exception.Message}", exception);
        }
        var violations = harness.Executions.Violations;
        Expect(violations.Count == 0, $"Run 特征测试 {id}：执行方法在状态锁内被调用：{string.Join("，", violations)}");
    }

    private static async Task VerifyAcceptedRunAsync(RunHarness harness)
    {
        var before = await harness.SnapshotAsync();
        Expect(before is { StateRevision: 2, WorkerState: WorkerState.Ready, RunState: RunState.Idle },
            "就绪后应为 Ready、Idle，revision 为 2。");
        var request = Request(Plan(3));
        Expect(await harness.StartAsync(request) == "accepted", "合法计划应被接受。");

        var snapshot = await harness.SnapshotAsync();
        var run = snapshot.ActiveRun;
        Expect(snapshot.StateRevision == 3 && snapshot.RunState == RunState.Starting && snapshot.LastRun is null,
            "接受应为一次提交，Run 为 Starting 且没有 Last Run。");
        Expect(run is { State: RunState.Starting, StartedAtUtc: not null, CurrentPlanItemIndex: 0 }
            && run.CurrentPlanItemId == request.Plan.Items[0].PlanItemId && run.RunId == request.RunId,
            "Active Run 应从第一项开始。");
        Expect(run!.Items[0] is { State: PlanItemState.Starting, StartedAtUtc: not null }
            && run.Items.Skip(1).All(item => item is { State: PlanItemState.Pending, StartedAtUtc: null }),
            "第一项应为 Starting，其余为 Pending。");

        // W3: both the acknowledgement and the first execution happen; their order is not part of the contract.
        var first = await harness.Executions.ExecutingAsync(request.Plan.Items[0].PlanItemId);
        Expect(first.SnapshotAtExecute?.ActiveRun?.RunId == request.RunId
            && first.SnapshotAtExecute.ActiveRun.Items[0].State == PlanItemState.Starting,
            "首个 Plan Item 必须在接受提交可见后才开始执行。");
        Expect(harness.Executions.Created.Count == 1, "接受时只应创建第一项的执行。");
    }

    private static async Task VerifyRetryWhileActiveAsync(RunHarness harness)
    {
        var (request, _) = await StartRunningAsync(harness, 2, running: false);
        var revision = (await harness.SnapshotAsync()).StateRevision;
        Expect(await harness.StartAsync(request) == "already_accepted", "Active 期间重试应为 already_accepted。");
        Expect((await harness.SnapshotAsync()).StateRevision == revision && harness.Executions.Created.Count == 1,
            "重试不得提交状态或创建第二个执行。");
    }

    private static async Task VerifyRegisteredStartFailureAsync(RunHarness harness)
    {
        var request = Request(Plan(2));
        // The same exception type during request validation would be an invalid_request rejection.
        harness.Executions.FailCreate = _ => throw new InvalidDataException("scripted first execution failure");
        Expect(await harness.StartAsync(request) == "accepted", "登记后创建执行对象失败仍应确认接纳。");
        var result = await harness.QuerySnapshotAsync(request.RunId);
        Expect(result.RunRegistered == true && result.Snapshot is { WorkerState: WorkerState.Ready,
            ActiveRun: null, RunState: RunState.Idle,
            LastRun: { State: RunState.Failed } failed } && failed.RunId == request.RunId
            && failed.Items[0].State == PlanItemState.Failed && IsPriorItemFailed(failed.Items[1]),
            "已登记的 Run 应出现在 LastRun，首项失败，后续项取消。");
        Expect(await harness.StartAsync(request) == "already_accepted", "执行未能启动的 Run 仍应保持幂等。");
        harness.Executions.FailCreate = null;
        var (next, execution) = await StartRunningAsync(harness, 1);
        execution.Complete(RuntimeExecutionOutcome.Succeeded);
        Expect((await TerminalAsync(harness, next.RunId)).LastRun?.State == RunState.Succeeded,
            "Worker 应能接纳并成功执行下一次合法提交。");
    }

    private static async Task VerifyProtocolVersionMismatchAsync(RunHarness harness)
    {
        var start = Request(Plan(1));
        var envelope = WireEnvelope.Request(ProtocolOperations.RunStart, Guid.NewGuid(), start);
        var reply = await harness.RequestAsync(envelope with { ProtocolVersion = ProtocolConstants.ProtocolVersion - 1 });
        Expect(reply is { Success: false, Error.Code: "protocol_version_mismatch" }
            && (await harness.QuerySnapshotAsync(start.RunId)).RunRegistered == false,
            "旧协议的启动请求应在登记前被拒绝。");
    }

    private static async Task VerifyRetryAfterTerminalAsync(RunHarness harness)
    {
        var (first, execution) = await StartRunningAsync(harness, 1);
        execution.Complete(RuntimeExecutionOutcome.Succeeded);
        await TerminalAsync(harness, first.RunId);
        var revision = (await harness.SnapshotAsync()).StateRevision;
        Expect(await harness.StartAsync(first) == "already_accepted", "Last Run 重试应为 already_accepted。");
        Expect((await harness.SnapshotAsync()).StateRevision == revision, "重试 Last Run 不得提交状态。");

        var (second, secondExecution) = await StartRunningAsync(harness, 1, running: false);
        var snapshot = await harness.SnapshotAsync();
        Expect(snapshot.ActiveRun?.RunId == second.RunId && snapshot.LastRun is null, "接受新 Run 应清空 Last Run。");
        Expect(await harness.StartAsync(first) == "already_accepted", "更早的 Run 重试应为 already_accepted。");
        secondExecution.Complete(RuntimeExecutionOutcome.Succeeded);
        await TerminalAsync(harness, second.RunId);
        Expect(await harness.StartAsync(first) == "already_accepted", "另一 Run 为 Last Run 时更早的 Run 仍应幂等。");
        Expect(harness.Executions.Created.Count == 2, "更早的 Run 重试不得再次执行。");
    }

    // Rejections follow the ledger, then Worker State, then the Active Run, then plan validation.
    private static async Task VerifyLedgerPrecedesStateAsync(RunHarness harness)
    {
        var (earlier, firstExecution) = await StartRunningAsync(harness, 1);
        firstExecution.Complete(RuntimeExecutionOutcome.Succeeded);
        await TerminalAsync(harness, earlier.RunId);
        var (active, execution) = await StartRunningAsync(harness, 2);
        var rejected = Request(Plan(1));
        Expect(await harness.StartAsync(rejected) == "error:worker_busy", "已有 Active Run 时应为 worker_busy。");
        foreach (var (id, registered) in new[] { (active.RunId, true), (earlier.RunId, true), (rejected.RunId, false) }) {
            var result = await harness.QuerySnapshotAsync(id);
            Expect(result.RunRegistered == registered && result.Snapshot.ActiveRun?.RunId == active.RunId,
                "有序确认应在同一快照中区分已登记与被拒绝的 Run。");
        }
        var plain = await harness.RequestAsync(ProtocolOperations.WorkerGetSnapshot, new { });
        Expect(plain.Success == true && !plain.Data.TryGetProperty("runRegistered", out _)
            && ProtocolJson.Deserialize<GetSnapshotResponse>(plain.Data).Snapshot.ActiveRun?.RunId == active.RunId,
            "无 Run ID 的查询应返回快照并省略 runRegistered。");
        Expect(await harness.StartAsync(Request(Plan(0))) == "error:worker_busy", "Active Run 检查应先于计划校验。");
        var conflicting = Request(Plan(2), active.RunId);
        Expect(await harness.StartAsync(conflicting) == "error:run_id_conflict", "相同 runId 不同计划应为冲突。");

        execution.Complete(RuntimeExecutionOutcome.CleanupFailed, "AgentCleanupFailed");
        await TerminalAsync(harness, active.RunId);
        var faulted = await harness.SnapshotAsync();
        Expect(faulted.WorkerState == WorkerState.Faulted, "清理失败后 Worker 应为 Faulted。");
        Expect(await harness.StartAsync(active) == "already_accepted", "Faulted 时重试已接受的 Run 应为 already_accepted。");
        Expect(await harness.StartAsync(conflicting) == "error:run_id_conflict", "Faulted 时冲突仍先于状态检查。");
        Expect(await harness.StartAsync(Request(Plan(1))) == "error:worker_faulted", "Faulted 时新 Run 应被拒绝。");
        Expect(await harness.StartAsync(Request(Plan(0))) == "error:worker_faulted", "Worker State 检查应先于计划校验。");
        Expect((await harness.SnapshotAsync()).StateRevision == faulted.StateRevision, "拒绝不得提交状态。");
    }

    private static async Task VerifyStartingWorkerRejectsAsync(RunHarness harness)
    {
        Expect(await harness.StartAsync(Request(Plan(1))) == "error:operation_not_allowed",
            "初始化前应为 operation_not_allowed。");
        Expect((await harness.SnapshotAsync()) is { StateRevision: 1, WorkerState: WorkerState.Starting },
            "拒绝不得提交状态。");
    }

    private static async Task VerifyNotReadyWorkerRejectsAsync(RunHarness harness)
    {
        harness.ReadinessFailure = new StructuredReason("DependencyMissing", "scripted readiness failure");
        await harness.Host.InitializeAsync(CancellationToken.None);
        Expect(await harness.StartAsync(Request(Plan(1))) == "error:worker_not_ready",
            "NotReady 时应为 worker_not_ready。");
        Expect((await harness.SnapshotAsync()) is { StateRevision: 2, WorkerState: WorkerState.NotReady },
            "就绪检查失败应为 NotReady，拒绝不得提交状态。");
    }

    private static async Task VerifyPlanValidationAsync(RunHarness harness)
    {
        var valid = Plan(1);
        var cases = new (string Name, RunStartRequest Request, string Expected)[] {
            ("digest 格式", new RunStartRequest(Guid.NewGuid(), "bad", valid), "error:invalid_request"),
            ("缺少 runId", Request(valid, Guid.Empty), "error:invalid_request"),
            ("空 Plan Item", new RunStartRequest(Guid.NewGuid(), Request(valid).PlanDigest,
                valid with { Items = [null!] }), "error:invalid_request"),
            ("planVersion", Request(valid with { PlanVersion = ProtocolConstants.PlanVersion + 1 }),
                "error:invalid_run_plan"),
            ("无 Plan Item", Request(Plan(0)), "error:invalid_run_plan"),
            ("重复 Plan Item ID", Request(valid with { Items = [valid.Items[0], valid.Items[0]] }),
                "error:invalid_run_plan"),
            ("Runtime Profile", Request(valid with { RuntimeProfileDigest = "sha256:" + new string('b', 64) }),
                "error:worker_not_ready"),
            ("digest 重算", new RunStartRequest(Guid.NewGuid(), Request(Plan(1)).PlanDigest, valid),
                "error:invalid_run_plan"),
            ("计划上限", Request(Plan(1, ProtocolConstants.MaximumRunPlanBytes)), "error:invalid_run_plan")
        };
        foreach (var (name, request, expected) in cases) {
            Expect(await harness.StartAsync(request) == expected, $"{name} 校验应返回 {expected}。");
            Expect((await harness.QuerySnapshotAsync(request.RunId)).RunRegistered == false,
                $"{name} 校验拒绝的请求不得登记。");
        }
        Expect((await harness.SnapshotAsync()).StateRevision == 2 && harness.Executions.Created.Count == 0,
            "被拒绝的计划不得提交状态或执行。");

        var rejected = new RunStartRequest(Guid.NewGuid(), "bad", valid);
        await harness.StartAsync(rejected);
        Expect(await harness.StartAsync(Request(valid, rejected.RunId)) == "accepted",
            "被拒绝的请求不进入 ledger，修正后同一 runId 应被接受。");
    }

    private static async Task VerifySnapshotReserveAsync(RunHarness harness)
    {
        harness.ReadinessStatus = RunHarness.Dependencies with { Framework = new(true, new string('x', 700 * 1024), null) };
        await harness.Host.InitializeAsync(CancellationToken.None);
        var (large, execution) = await StartRunningAsync(harness, 1, pipelineBytes: 900 * 1024);
        execution.Complete(RuntimeExecutionOutcome.Succeeded);
        await TerminalAsync(harness, large.RunId);
        var (next, second) = await StartRunningAsync(harness, 1, pipelineBytes: 800 * 1024);
        second.Complete(RuntimeExecutionOutcome.Succeeded);
        await TerminalAsync(harness, next.RunId);

        var revision = (await harness.SnapshotAsync()).StateRevision;
        var oversized = Request(Plan(1, 980 * 1024));
        Expect(await harness.StartAsync(oversized) == "error:invalid_run_plan", "真实快照无法预留终态空间时应拒绝。");
        var result = await harness.QuerySnapshotAsync(oversized.RunId);
        Expect(result.RunRegistered == false && result.Snapshot.StateRevision == revision
            && result.Snapshot.LastRun?.RunId == next.RunId, "预留不足时应保留原状态且不登记 Run。");
    }

    private static async Task VerifyProgressionAsync(RunHarness harness)
    {
        var (request, first) = await StartRunningAsync(harness, 3, running: false);
        var items = request.Plan.Items;
        first.ReportRunning();
        var running = await harness.SnapshotAsync();
        Expect(running.StateRevision == 4 && running.ActiveRun is { State: RunState.Running }
            && running.ActiveRun.Items[0].State == PlanItemState.Running, "onRunning 返回时应已提交 Running。");
        first.ReportRunning();
        Expect((await harness.SnapshotAsync()).StateRevision == 4, "重复 onRunning 应被忽略。");

        first.Complete(RuntimeExecutionOutcome.Succeeded);
        var second = await harness.Executions.ExecutingAsync(items[1].PlanItemId);
        var advanced = second.SnapshotAtExecute?.ActiveRun;
        Expect(advanced is { State: RunState.Running, CurrentPlanItemIndex: 1 }
            && advanced.Items[0] is { State: PlanItemState.Succeeded, EndedAtUtc: not null, Result: not null }
            && advanced.Items[1] is { State: PlanItemState.Starting, StartedAtUtc: not null }
            && advanced.Items[2].State == PlanItemState.Pending,
            "推进提交应在下一项开始执行前可见。");
        Expect((await harness.SnapshotAsync()).StateRevision == 5, "推进应为一次提交。");
        first.ReportRunning();
        Expect((await harness.SnapshotAsync()).StateRevision == 5, "上一项迟到的 onRunning 应被忽略。");

        second.ReportRunning();
        second.Complete(RuntimeExecutionOutcome.Succeeded);
        var third = await harness.Executions.ExecutingAsync(items[2].PlanItemId);
        third.ReportRunning();
        third.Complete(RuntimeExecutionOutcome.Succeeded);
        await TerminalAsync(harness, request.RunId);
        var done = await harness.SnapshotAsync();
        var last = done.LastRun!;
        Expect(done is { StateRevision: 9, RunState: RunState.Idle, ActiveRun: null, WorkerState: WorkerState.Ready,
            WorkerReason: null },
            "终结应为一次提交，Worker 回到 Ready。");
        Expect(last is { State: RunState.Succeeded, EndedAtUtc: not null, Error: null, CurrentPlanItemId: null,
            CurrentPlanItemIndex: null }
            && ScriptedItem(last.Result) == "Task3" && last.Items.All(item => item.State == PlanItemState.Succeeded),
            "Last Run 应为 Succeeded，结果来自最后一项。");
    }

    private static async Task VerifyFailureBeforeRunningAsync(RunHarness harness)
    {
        var (request, first) = await StartRunningAsync(harness, 3, running: false);
        first.Complete(RuntimeExecutionOutcome.Failed, "RunExecutionFailed");
        await TerminalAsync(harness, request.RunId);
        var done = await harness.SnapshotAsync();
        var last = done.LastRun!;
        Expect(last is { State: RunState.Failed, Error.Code: "RunExecutionFailed" }
            && last.Items[0] is { State: PlanItemState.Failed, Error.Code: "RunExecutionFailed" }
            && last.Items.Skip(1).All(IsPriorItemFailed) && done.WorkerState == WorkerState.Ready,
            "Running 前失败应直接终结为 Failed，后续项以 prior_item_failed 取消。");
        Expect(harness.Executions.Created.Count == 1, "失败后不得执行后续项。");
    }

    private static async Task VerifyFailureMidPlanAsync(RunHarness harness)
    {
        var (request, first) = await StartRunningAsync(harness, 3);
        first.Complete(RuntimeExecutionOutcome.Succeeded);
        var second = await harness.Executions.ExecutingAsync(request.Plan.Items[1].PlanItemId);
        second.ReportRunning();
        second.Complete(RuntimeExecutionOutcome.Failed, "MaaTaskFailed");
        await TerminalAsync(harness, request.RunId);
        var last = (await harness.SnapshotAsync()).LastRun!;
        Expect(last is { State: RunState.Failed, Error.Code: "MaaTaskFailed" }
            && last.Items[0].State == PlanItemState.Succeeded
            && last.Items[1] is { State: PlanItemState.Failed, Error.Code: "MaaTaskFailed" }
            && IsPriorItemFailed(last.Items[2]), "中间项失败应保留之前结果并取消之后项。");
        Expect(harness.Executions.Created.Count == 2, "失败后不得执行后续项。");
    }

    private static async Task VerifyCleanupFailureAsync(RunHarness harness)
    {
        var (request, first) = await StartRunningAsync(harness, 2);
        first.Complete(RuntimeExecutionOutcome.CleanupFailed, "AgentCleanupFailed");
        await TerminalAsync(harness, request.RunId);
        var done = await harness.SnapshotAsync();
        Expect(done.LastRun is { State: RunState.Failed, Error.Code: "AgentCleanupFailed" }
            && IsPriorItemFailed(done.LastRun.Items[1])
            && done is { WorkerState: WorkerState.Faulted, WorkerReason.Code: "AgentCleanupFailed" },
            "未停止时清理失败应使 Run Failed、Worker Faulted。");
    }

    private static async Task VerifyStopRunningAsync(RunHarness harness)
    {
        var (request, first) = await StartRunningAsync(harness, 3);
        var revision = (await harness.SnapshotAsync()).StateRevision;
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Wire.HoldWrite = bytes => {
            if (!IsRunStateEvent(bytes, RunState.Stopping)) return null;
            writing.TrySetResult();
            return release.Task;
        };
        try {
            Expect(await harness.StopAsync(request.RunId) == "stop_requested", "Running 中停止应为 stop_requested。");
            await writing.Task.WaitAsync(RunHarness.WaitLimit);
            await Task.WhenAny(first.StopCalled, Task.Delay(StoppingWriteHold));
            Expect(first.Stops == 0, "Stopping 事件仍在写入时不得开始 StopAsync。");
        } finally {
            release.TrySetResult();
        }
        var stopping = await harness.SnapshotAsync();
        var run = stopping.ActiveRun!;
        Expect(stopping.StateRevision == revision + 1 && stopping.RunState == RunState.Stopping
            && run is { State: RunState.Stopping, StopRequestedAtUtc: not null }
            && run.Items[0].State == PlanItemState.Running
            && run.Items.Skip(1).All(item => IsCancelled(item, "user_requested")),
            "停止应为一次提交：Run Stopping，Pending 项以 user_requested 取消，当前项不变。");

        // W1: the flag precedes the acknowledgement, which is fully written before the Stopping event, and
        // MaaFramework Stop starts only after that write. The GUI side never has to read for this to hold.
        await first.StopCalledAsync();
        Expect(first.WrittenAtRequestStop?.Any(IsStopResponse) == false, "RequestStop 必须先于 run.stop 响应写出。");
        var written = first.WrittenAtStop!.ToList();
        var response = written.FindIndex(IsStopResponse);
        var stoppingEvent = written.FindIndex(frame => frame.Operation == ProtocolOperations.RunStateChanged
            && RevisionOf(frame) == stopping.StateRevision);
        Expect(response >= 0 && stoppingEvent > response,
            "StopAsync 开始时，run.stop 响应及其后的 Stopping 事件应已完整写出。");

        Expect(await harness.StopAsync(request.RunId) == "already_stopping", "重复停止应为 already_stopping。");
        Expect((await harness.SnapshotAsync()).StateRevision == stopping.StateRevision
            && first is { RequestStops: 1, Stops: 1 }, "重复停止不得提交或再次请求停止。");

        first.Complete(RuntimeExecutionOutcome.Cancelled);
        await TerminalAsync(harness, request.RunId);
        var last = (await harness.SnapshotAsync()).LastRun!;
        Expect(last.State == RunState.Cancelled && IsCancelled(last.Items[0], "user_requested"),
            "停止后应终结为 Cancelled。");
    }

    private static async Task VerifyStopStartingAsync(RunHarness harness)
    {
        var (request, first) = await StartRunningAsync(harness, 2, running: false);
        Expect(await harness.StopAsync(request.RunId) == "stop_requested", "Starting 中停止应为 stop_requested。");
        var revision = (await harness.SnapshotAsync()).StateRevision;
        first.ReportRunning();
        var stopping = await harness.SnapshotAsync();
        Expect(stopping.StateRevision == revision && stopping.ActiveRun!.Items[0].State == PlanItemState.Starting,
            "Stopping 后的 onRunning 应被忽略。");
        first.Complete(RuntimeExecutionOutcome.Cancelled);
        await TerminalAsync(harness, request.RunId);
        Expect(IsCancelled((await harness.SnapshotAsync()).LastRun!.Items[0], "user_requested"),
            "未开始运行的当前项应以 user_requested 取消。");
    }

    private static async Task VerifyStopWinsEveryOutcomeAsync(RunHarness harness)
    {
        var outcomes = new[] {
            RuntimeExecutionOutcome.Succeeded, RuntimeExecutionOutcome.Failed, RuntimeExecutionOutcome.Cancelled
        };
        foreach (var outcome in outcomes) {
            var (request, first) = await StartRunningAsync(harness, 2);
            Expect(await harness.StopAsync(request.RunId) == "stop_requested", "停止应被接受。");
            first.Complete(outcome, outcome == RuntimeExecutionOutcome.Failed ? "MaaTaskFailed" : null);
            await TerminalAsync(harness, request.RunId);
            var done = await harness.SnapshotAsync();
            var last = done.LastRun!;
            Expect(last is { State: RunState.Cancelled, Error: null } && IsCancelled(last.Items[0], "user_requested")
                && last.Items[0].Error is null && ScriptedItem(last.Result) == "Task1"
                && done is { WorkerState: WorkerState.Ready, WorkerReason: null },
                $"停止后结果为 {outcome} 时应终结为 Cancelled 且 Worker Ready。");
        }

        var (cleanup, execution) = await StartRunningAsync(harness, 1);
        await harness.StopAsync(cleanup.RunId);
        execution.Complete(RuntimeExecutionOutcome.CleanupFailed, "AgentCleanupFailed");
        await TerminalAsync(harness, cleanup.RunId);
        var faulted = await harness.SnapshotAsync();
        Expect(faulted.LastRun is { State: RunState.Cancelled, Error: null }
            && faulted is { WorkerState: WorkerState.Faulted, WorkerReason.Code: "AgentCleanupFailed" },
            "停止后清理失败应为 Cancelled 且只在 WorkerReason 中体现。");
    }

    private static async Task VerifyStopBeforeCompletionAsync(RunHarness harness)
    {
        var (request, first) = await StartRunningAsync(harness, 2);
        Expect(await harness.StopAsync(request.RunId) == "stop_requested", "停止应被接受。");
        first.Complete(RuntimeExecutionOutcome.Succeeded);
        await TerminalAsync(harness, request.RunId);
        var last = (await harness.SnapshotAsync()).LastRun!;
        Expect(last.State == RunState.Cancelled && harness.Executions.Created.Count == 1
            && IsCancelled(last.Items[1], "user_requested"), "停止先被接受时下一项不得开始。");
    }

    private static async Task VerifyCompletionBeforeStopAsync(RunHarness harness)
    {
        var (request, first) = await StartRunningAsync(harness, 3);
        first.Complete(RuntimeExecutionOutcome.Succeeded);
        var second = await harness.Executions.ExecutingAsync(request.Plan.Items[1].PlanItemId);
        Expect(await harness.StopAsync(request.RunId) == "stop_requested", "停止应被接受。");
        await second.StopCalledAsync();
        var stopping = await harness.SnapshotAsync();
        Expect(first.RequestStops == 0 && second is { RequestStops: 1, Stops: 1 },
            "推进后停止应作用于下一项。");
        Expect(stopping.ActiveRun is { State: RunState.Stopping } && stopping.LastRun is null
            && stopping.ActiveRun.Items[0].State == PlanItemState.Succeeded,
            "下一项返回结果前 Run 应保持 Stopping，前一项保持 Succeeded。");
        second.Complete(RuntimeExecutionOutcome.Cancelled);
        await TerminalAsync(harness, request.RunId);
        var last = (await harness.SnapshotAsync()).LastRun!;
        Expect(last.State == RunState.Cancelled && IsCancelled(last.Items[2], "user_requested"),
            "下一项返回结果后才终结为 Cancelled。");
    }

    private static async Task VerifyStopMismatchAsync(RunHarness harness)
    {
        Expect(await harness.StopAsync(Guid.NewGuid()) == "error:run_id_mismatch", "没有 Run 时应为 run_id_mismatch。");
        var (older, olderExecution) = await StartRunningAsync(harness, 1);
        olderExecution.Complete(RuntimeExecutionOutcome.Succeeded);
        await TerminalAsync(harness, older.RunId);
        Expect(await harness.StopAsync(older.RunId) == "already_terminal", "Last Run 应为 already_terminal。");

        var (active, activeExecution) = await StartRunningAsync(harness, 1);
        Expect(await harness.StopAsync(older.RunId) == "error:run_id_mismatch", "与 Active Run 不同应为 mismatch。");
        Expect(await harness.StopAsync(Guid.NewGuid()) == "error:run_id_mismatch", "未知 runId 应为 mismatch。");
        activeExecution.Complete(RuntimeExecutionOutcome.Succeeded);
        await TerminalAsync(harness, active.RunId);
        Expect(await harness.StopAsync(older.RunId) == "error:run_id_mismatch", "更早的 Run 应为 mismatch。");
    }

    private static async Task VerifyStopFailureOnlyLogsAsync(RunHarness harness)
    {
        harness.Executions.StopFails = true;
        var (request, first) = await StartRunningAsync(harness, 1);
        Expect(await harness.StopAsync(request.RunId) == "stop_requested", "停止应被接受。");
        var revision = (await harness.SnapshotAsync()).StateRevision;
        await first.StopCalledAsync();
        await harness.WaitForLogAsync(entry => entry is { Level: "ERROR", Source: "run.stop" }
            && entry.RunId == request.RunId, "Stop 失败的 ERROR 日志");
        var snapshot = await harness.SnapshotAsync();
        Expect(snapshot.StateRevision == revision && snapshot.ActiveRun?.State == RunState.Stopping,
            "StopAsync 失败本身不得改变状态。");
    }

    // Decided for #17 (#23): an unconfirmed stop faults the Worker and keeps the Run in Stopping without a terminal
    // state, because execution may not have ended. The GUI recovers by ending the Runtime Environment.
    private static async Task VerifyStopTimedOutContractAsync(RunHarness harness)
    {
        harness.Executions.StopFails = true;
        var (request, first) = await StartRunningAsync(harness, 2);
        await harness.StopAsync(request.RunId);
        var revision = (await harness.SnapshotAsync()).StateRevision;
        await first.StopCalledAsync();
        first.Complete(RuntimeExecutionOutcome.StopTimedOut, "StopTimeout");
        await harness.WaitForStateAsync(state => state.WorkerState == WorkerState.Faulted, "StopTimedOut 后 Faulted");
        var faulted = await harness.SnapshotAsync();
        Expect(faulted is { WorkerState: WorkerState.Faulted, WorkerReason.Code: "StopTimeout", LastRun: null,
            RunState: RunState.Stopping }
            && faulted.StateRevision == revision + 1 && faulted.ActiveRun?.RunId == request.RunId,
            "#17：Worker Faulted，Run 停留在 Stopping 且没有终态。");

        Expect(await harness.StartAsync(Request(Plan(1))) == "error:worker_faulted", "#17：新 Run 被拒绝。");
        Expect(await harness.StartAsync(request) == "already_accepted", "#17：同一 Run 仍按 ledger 幂等。");
        Expect(await harness.StopAsync(request.RunId) == "already_stopping", "#17：再次停止为 already_stopping。");
        Expect((await harness.SnapshotAsync()).StateRevision == faulted.StateRevision, "#17：上述请求不提交。");
    }

    // #18: an execution that throws instead of returning its result faults the Worker.
    private static async Task VerifyExecutionThrowsAsync(RunHarness harness)
    {
        var (request, first) = await StartRunningAsync(harness, 2);
        var before = await harness.SnapshotAsync();
        first.Throw(new InvalidOperationException("scripted execution contract violation"));
        await ExpectRunLoopFaultAsync(harness, request, before);
    }

    // #18: so does a failure to create the next Plan Item's execution.
    private static async Task VerifyNextExecutionFailsAsync(RunHarness harness)
    {
        harness.Executions.FailCreate = item => item.TaskName == "Task2";
        var (request, first) = await StartRunningAsync(harness, 2);
        var before = await harness.SnapshotAsync();
        first.Complete(RuntimeExecutionOutcome.Succeeded);
        await ExpectRunLoopFaultAsync(harness, request, before);
    }

    // The fault is one commit, published once, that leaves the Active Run as it was and gives it no terminal state.
    // Afterwards the Worker accepts nothing new and no longer calls the execution, as after an unconfirmed stop.
    private static async Task ExpectRunLoopFaultAsync(
        RunHarness harness, RunStartRequest request, WorkerSnapshot before)
    {
        var faulted = await harness.WaitForStateAsync(
            state => state.WorkerState == WorkerState.Faulted, "Run 后台循环异常后 Faulted");
        Expect(faulted is { WorkerReason.Code: "RunLoopFault", LastRun: null, RunState: RunState.Running }
            && faulted.StateRevision == before.StateRevision + 1
            && JsonSerializer.Serialize(faulted.ActiveRun, ProtocolJson.Options)
                == JsonSerializer.Serialize(before.ActiveRun, ProtocolJson.Options),
            "#18：Worker 应 Faulted 且只提交一次，Active Run 保持原状态、没有终态。");
        await harness.WaitForLogAsync(entry => entry is { Level: "ERROR", Source: "run.lifecycle" }
            && entry.RunId == request.RunId, "Run 后台循环异常的 ERROR 日志");
        var published = harness.Wire.Frames().Count(frame => frame.Operation == ProtocolOperations.RunStateChanged
            && RevisionOf(frame) == faulted.StateRevision);
        Expect(published == 1, "#18：Faulted 状态应只发布一次。");

        Expect(await harness.StartAsync(Request(Plan(1))) == "error:worker_faulted", "#18：新 Run 被拒绝。");
        Expect(await harness.StartAsync(request) == "already_accepted", "#18：同一 Run 仍按 ledger 幂等。");
        Expect(await harness.StopAsync(request.RunId) == "error:worker_faulted", "#18：停止被拒绝，不再使用执行上下文。");
        Expect((await harness.SnapshotAsync()).StateRevision == faulted.StateRevision
            && harness.Executions.Created.All(execution => execution.RequestStops == 0),
            "#18：上述请求不提交、不调用执行。");
    }

    // C3: either Running is committed first (two commits) or Stopping wins and Running is ignored (one commit).
    private static async Task VerifyRunningRacesStopAsync(RunHarness harness)
    {
        for (var iteration = 0; iteration < RaceIterations; iteration++) {
            var (request, first) = await StartRunningAsync(harness, 1, running: false);
            var revision = (await harness.SnapshotAsync()).StateRevision;
            var running = Task.Run(first.ReportRunning);
            var stop = await harness.StopAsync(request.RunId);
            await running;
            var snapshot = await harness.SnapshotAsync();
            var item = snapshot.ActiveRun!.Items[0].State;
            Expect(stop == "stop_requested" && snapshot.RunState == RunState.Stopping
                && (item == PlanItemState.Running && snapshot.StateRevision == revision + 2
                || item == PlanItemState.Starting && snapshot.StateRevision == revision + 1),
                $"onRunning 与停止竞争出现非法结果：item={item}，revision 增量={snapshot.StateRevision - revision}。");
            first.Complete(RuntimeExecutionOutcome.Cancelled);
            await TerminalAsync(harness, request.RunId);
        }
    }

    // C4: stop either lands on the current item, or completion wins and the stop lands on the next item; then the
    // Run stays Stopping until that item returns its result.
    private static async Task VerifyCompletionRacesStopAsync(RunHarness harness)
    {
        for (var iteration = 0; iteration < RaceIterations; iteration++) {
            var (request, first) = await StartRunningAsync(harness, 2);
            var completing = Task.Run(() => first.Complete(RuntimeExecutionOutcome.Succeeded));
            Expect(await harness.StopAsync(request.RunId) == "stop_requested", "竞争中的停止应被接受。");
            await completing;
            if (first.RequestStops == 1) {
                await TerminalAsync(harness, request.RunId);
                var next = request.Plan.Items[1].PlanItemId;
                Expect(!harness.Executions.Created.Any(execution => execution.Item.PlanItemId == next),
                    "停止先被接受时下一项不得创建。");
            } else {
                var second = await harness.Executions.ExecutingAsync(request.Plan.Items[1].PlanItemId);
                Expect(second.RequestStops == 1, "完成先胜出时停止应作用于下一项。");
                var stopping = await harness.SnapshotAsync();
                Expect(stopping.ActiveRun?.RunId == request.RunId && stopping.RunState == RunState.Stopping,
                    "完成先胜出时，下一项返回结果前 Run 应保持 Stopping。");
                second.Complete(RuntimeExecutionOutcome.Cancelled);
                await TerminalAsync(harness, request.RunId);
            }
            Expect((await harness.SnapshotAsync()).LastRun?.State == RunState.Cancelled, "竞争后应终结为 Cancelled。");
        }
    }

    // C5: a reader on another thread snapshots throughout each Run. Snapshots hold the state lock for a few
    // milliseconds, so the reader pauses between reads to let the Run progress meanwhile. The Run waits once until
    // the reader has seen it advance, since a slow machine's sleep can otherwise outlast the whole Run.
    private static async Task VerifyConcurrentSnapshotsAsync(RunHarness harness)
    {
        for (var iteration = 0; iteration < 3; iteration++) {
            var observed = new List<WorkerSnapshot>();
            var sawProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var done = new CancellationTokenSource();
            var reader = Task.Run(() =>
            {
                while (!done.IsCancellationRequested) {
                    var snapshot = harness.Host.GetSnapshot();
                    observed.Add(snapshot);
                    if (snapshot.ActiveRun?.CurrentPlanItemIndex > 0) {
                        sawProgress.TrySetResult();
                    }
                    Thread.Sleep(1);
                }
            });
            var (request, execution) = await StartRunningAsync(harness, 5);
            foreach (var item in request.Plan.Items.Skip(1)) {
                execution.Complete(RuntimeExecutionOutcome.Succeeded);
                execution = await harness.Executions.ExecutingAsync(item.PlanItemId);
                execution.ReportRunning();
                await sawProgress.Task.WaitAsync(RunHarness.WaitLimit);
            }
            execution.Complete(RuntimeExecutionOutcome.Succeeded);
            await TerminalAsync(harness, request.RunId);
            done.Cancel();
            await reader;
            VerifyConsistentSnapshots(observed);
        }
    }

    private static void VerifyConsistentSnapshots(List<WorkerSnapshot> observed)
    {
        Expect(observed.Any(snapshot => snapshot.ActiveRun?.CurrentPlanItemIndex > 0),
            "并发读取应在 Run 推进期间取得 Snapshot。");
        for (var index = 1; index < observed.Count; index++) {
            Expect(observed[index].StateRevision >= observed[index - 1].StateRevision, "stateRevision 不得回退。");
        }
        foreach (var snapshot in observed) {
            Expect(snapshot.RunState == (snapshot.ActiveRun?.State ?? RunState.Idle), "RunState 应与 Active Run 一致。");
            if (snapshot.ActiveRun is { } run) {
                var current = run.Items.Select((item, index) => (item, index))
                    .Where(pair => pair.item.State is PlanItemState.Starting or PlanItemState.Running).ToArray();
                Expect(current.Length == 1 && current[0].index == run.CurrentPlanItemIndex,
                    "Active Run 应恰有一项处于 Starting/Running 且为当前项。");
            }
            Expect(snapshot.LastRun is null or { CurrentPlanItemIndex: null }, "终态 Run 不应有当前项。");
        }
    }

    // W2: an accepted stop still reaches MaaFramework when the Stopping event cannot be written.
    private static async Task VerifyStopSurvivesWriteFailureAsync(RunHarness harness)
    {
        var (request, first) = await StartRunningAsync(harness, 1);
        harness.Wire.FailWhen = frames => frames.Any(IsStopResponse);
        Expect(await harness.StopAsync(request.RunId) == "stop_requested", "停止应被接受。");
        await first.StopCalledAsync();
        try {
            await harness.Serving.WaitAsync(RunHarness.WaitLimit);
            throw new InvalidOperationException("Stopping 事件写出失败后连接应结束。");
        } catch (IOException) {
        }
        Expect(harness.Host.GetSnapshot().ActiveRun?.State == RunState.Stopping, "写出失败不得改变 Stopping 状态。");
    }

    private static async Task VerifyUnknownOperationRejectedAsync(RunHarness harness)
    {
        var response = await harness.RequestAsync("preview.start", new { });
        Expect(response is { Success: false, Error.Code: "invalid_request" }, "未知 operation 应返回 invalid_request。");
    }

    private static Task VerifyRunSurvivesPartialEventReconnectAsync(RunHarness harness) =>
        VerifyEventWriteFailureAsync(harness, partialRequest: false);

    private static Task VerifyRunSurvivesPartialRequestReconnectAsync(RunHarness harness) =>
        VerifyEventWriteFailureAsync(harness, partialRequest: true);

    private static async Task VerifyEventWriteFailureAsync(RunHarness harness, bool partialRequest)
    {
        var (request, item) = await StartRunningAsync(harness, 1, running: false);
        var prefixWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Wire.HoldWrite = bytes => {
            if (!IsRunStateEvent(bytes, RunState.Running)) {
                return null;
            }
            prefixWritten.TrySetResult();
            return releaseBody.Task;
        };
        var readingRemainder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try {
            item.ReportRunning();
            await prefixWritten.Task.WaitAsync(RunHarness.WaitLimit);
            Task<WireEnvelope>? reply = null;
            var logQuery = WireEnvelope.Request(ProtocolOperations.LogGetSince, Guid.NewGuid(), new LogGetSinceRequest(0, 10));
            if (partialRequest) {
                var bodyReads = 0;
                harness.Wire.HoldRead = count => {
                    if (count > sizeof(uint) && ++bodyReads == 2) {
                        readingRemainder.TrySetResult();
                        return resumeRead.Task;
                    }
                    return null;
                };
                await harness.WritePartialRequestAsync(logQuery);
                await readingRemainder.Task.WaitAsync(RunHarness.WaitLimit);
            } else {
                reply = harness.RequestAsync(ProtocolOperations.FrameworkSetOptions, new FrameworkSetOptionsRequest(new(), false));
                await harness.OptionsApplied.Task.WaitAsync(RunHarness.WaitLimit);
            }
            // This writer cannot leave the gate until the event writer has recorded its failure.
            var queued = harness.WorkerConnection.WriteAsync(
                WireEnvelope.Response(logQuery.Operation, logQuery.RequestId!.Value, new { }), CancellationToken.None);
            Expect(!queued.IsCompleted, "事件帧正文阻塞时，后续写入必须在写锁上排队。");
            harness.DisconnectGui();
            releaseBody.TrySetResult();
            try {
                await queued.WaitAsync(RunHarness.WaitLimit);
                throw new InvalidOperationException("断管后排队的写者必须收到 IOException。");
            } catch (IOException) {
            }
            if (reply is not null) {
                try {
                    await reply.WaitAsync(RunHarness.WaitLimit);
                    throw new InvalidOperationException("已断开的 GUI 不应收到应答。");
                } catch (System.Threading.Channels.ChannelClosedException) {
                }
            }
        } finally {
            releaseBody.TrySetResult();
            resumeRead.TrySetResult();
        }
        await harness.WaitForConnectionAsync();
        var restored = await harness.QuerySnapshotAsync(request.RunId);
        Expect(restored.Snapshot.WorkerPid == Environment.ProcessId && restored.RunRegistered == true
            && restored.Snapshot.ActiveRun?.RunId == request.RunId
            && restored.Snapshot.RunState == RunState.Running, "同一 Worker 重连后应继续原 Run。");
        item.Complete(RuntimeExecutionOutcome.Succeeded);
        Expect((await TerminalAsync(harness, request.RunId)).LastRun?.State == RunState.Succeeded,
            "断管前执行的 Plan Item 应能在重连后正常完成。");
    }

    private static async Task<(RunStartRequest Request, ScriptedExecution First)> StartRunningAsync(
        RunHarness harness, int count, bool running = true, int pipelineBytes = 0)
    {
        var request = Request(Plan(count, pipelineBytes));
        Expect(await harness.StartAsync(request) == "accepted", "合法计划应被接受。");
        var first = await harness.Executions.ExecutingAsync(request.Plan.Items[0].PlanItemId);
        if (running) {
            first.ReportRunning();
        }
        return (request, first);
    }

    private static Task<WorkerSnapshot> TerminalAsync(RunHarness harness, Guid runId) =>
        harness.WaitForStateAsync(state => state.ActiveRun is null && state.LastRun?.RunId == runId, $"Run {runId} 终结");

    private static long RevisionOf(WireEnvelope stateEvent) =>
        ProtocolJson.Deserialize<StateChangedEvent>(stateEvent.Data).Snapshot.StateRevision;

    // Frames are written as a length prefix followed by the JSON payload; only the payload can match.
    private static bool IsRunStateEvent(ReadOnlyMemory<byte> bytes, RunState state)
    {
        if (bytes.Length == 0 || bytes.Span[0] != (byte)'{') {
            return false;
        }
        var frame = JsonSerializer.Deserialize<WireEnvelope>(bytes.Span, ProtocolJson.Options)!;
        return frame.Operation == ProtocolOperations.RunStateChanged
            && ProtocolJson.Deserialize<StateChangedEvent>(frame.Data).Snapshot.RunState == state;
    }

    private static bool IsStopResponse(WireEnvelope frame) =>
        frame is { MessageType: ProtocolMessageTypes.Response, Operation: ProtocolOperations.RunStop, Success: true };

    private static bool IsCancelled(PlanItemSnapshot item, string reason) =>
        item.State == PlanItemState.Cancelled && item.Reason == reason && item.EndedAtUtc is not null;

    private static bool IsPriorItemFailed(PlanItemSnapshot item) => IsCancelled(item, "prior_item_failed");

    private static string? ScriptedItem(JsonElement? result) =>
        result is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("item", out var item)
            ? item.GetString() : null;

    // pipelineBytes pads the first Plan Item so budget rules can be reached.
    internal static RunPlan Plan(int count, int pipelineBytes = 0)
    {
        var empty = ProtocolJson.ToElement(new { });
        var padded = pipelineBytes == 0 ? empty : ProtocolJson.ToElement(new { pad = new string('x', pipelineBytes) });
        var items = Enumerable.Range(1, count).Select(index => new RunPlanItem(
            Guid.NewGuid(), $"Task{index}", $"任务{index}", $"Entry{index}", empty,
            index == 1 ? padded : empty)).ToArray();
        return new RunPlan(ProtocolConstants.PlanVersion, DateTime.UtcNow, RunHarness.Project,
            RunHarness.ProfileDigest, empty, items);
    }

    internal static RunStartRequest Request(RunPlan plan, Guid? runId = null) =>
        new(runId ?? Guid.NewGuid(), CanonicalDigest.ComputePlanDigestV2(plan), plan);

    internal static void Expect(bool condition, string message)
    {
        if (!condition) {
            throw new InvalidOperationException(message);
        }
    }
}
