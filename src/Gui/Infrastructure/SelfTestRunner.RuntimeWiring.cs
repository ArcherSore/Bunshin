using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Gui.ChildSession;
using Gui.Models;
using ProjectModel;
using Protocol;
using Gui.Views;
using Gui.Worker;
using WpfButton = System.Windows.Controls.Button;
using WpfButtonBase = System.Windows.Controls.Primitives.ButtonBase;

namespace Gui.Infrastructure;

// Drives a real MainWindow through real seams and checks that state changes reach the runtime controls.
internal static partial class SelfTestRunner
{
    private static void VerifyStartupAndExitWiring(AppLogger logger, string directory)
    {
        WithRuntimeControlWindow(logger, Path.Combine(directory, "startup"), window => {
            Require(HeaderShows(window, "StartSessionMenuItem", enabled: true) && ConfigurationEditable(window)
                && !Named<UIElement>(window, "ConfigurationLockBadge").IsVisible, "无分身启动后应可准备运行环境并编辑配置。");
            window.SetExitInProgress(true);
            Require(HeaderShows(window, "StartSessionMenuItem", enabled: false) && !ConfigurationEditable(window)
                && LockText(window) == "运行环境处理中，配置暂时锁定", "退出过程中应禁用运行命令并锁定配置。");
            window.SetExitInProgress(false);
            Require(HeaderShows(window, "StartSessionMenuItem", enabled: true) && ConfigurationEditable(window),
                "取消退出后应恢复运行命令与配置编辑。");
        });
        WithRuntimeControlWindow(logger, Path.Combine(directory, "no-project"), window => {
            Require(HeaderShows(window, "StartSessionMenuItem", enabled: false) && !ConfigurationEditable(window)
                && !Named<UIElement>(window, "ConfigurationLockBadge").IsVisible,
                "项目加载失败后不应能准备运行环境，也不显示配置锁定说明。");
        }, loadProject: false);
    }

    private static void VerifySessionRestoreAndEndWiring(AppLogger logger, string directory)
    {
        var wts = new SimulatedWts { ReportedId = 7, Sessions = [0, 1, 7] };
        using var session = wts.CreateManager(logger);
        var operations = new HeldOperations();
        WithRuntimeControlWindow(logger, Path.Combine(directory, "restore"), window => {
            PumpUntil(() => operations.Entered == 1, "启动时应开始恢复已有分身。");
            Require(ProgressShows(window, "正在准备运行环境") && ConfigurationEditable(window) && LockText(window) is null
                && !Named<UIElement>(window, "DesktopViewButton").IsEnabled, "恢复分身期间应显示准备进度并允许编辑配置。");
            var project = ProjectOf(window);
            var first = project.ActiveConfigurationId;
            // A second restore arriving while the first owns the environment has no Run.
            var ignored = false;
            void Record(object? _, LogEntry entry) =>
                ignored |= entry.Message.Contains("[action=RestoreExistingSessionAsync]");
            logger.EntryWritten += Record;
            try {
                InvokeOnboarding(window, "RestoreExistingSessionAsync");
                Require(ignored && project.Configurations.All(c => window.ActivityFor(c.Id).Count == 0),
                    "启动时跳过恢复已有桌面分身只写文件日志，所有配置的运行动态保持为空。");
            } finally {
                logger.EntryWritten -= Record;
            }
            CreateEmptyConfigurationFromSidebar(window);
            Require(project.ActiveConfigurationId != first, "恢复分身期间应能新建并激活配置。");
            operations.Release();
            PumpUntil(() => window.CurrentOperation == PendingOperation.None, "恢复操作应已结束。");
            Require(ProgressShows(window, "正在准备运行环境"), "分身仍处于 Existing 时应保持准备进度。");

            (bool CloseDisabled, bool Editable, bool Replay, string? ReplayTip)? duringLogoff = null;
            var replay = SettingsActionFor(window, "onboarding.replay");
            wts.DuringLogoff = _ => window.Dispatcher.Invoke(() => {
                var close = Named<System.Windows.Controls.MenuItem>(window, "EndEnvironmentMenuItem");
                ClickConfiguration(window, first);
                duringLogoff = (close.Visibility == Visibility.Visible && !close.IsEnabled,
                    project.ActiveConfigurationId == first && ConfigurationEditable(window)
                        && window.TaskPlanEditor.RenameConfiguration(first, "结束中改名", unattended: true),
                    replay.IsEnabled, replay.ToolTip);
            });
            var ending = session.TerminateAsync();
            PumpUntil(() => ending.IsCompleted, "结束分身未完成。");
            ending.GetAwaiter().GetResult();
            Require(duringLogoff == (true, true, false, "当前操作完成后可查看新手指引"),
                "结束分身期间应能切换并编辑配置，关闭分身和重看新手指引仍不可用。");
            Require(HeaderShows(window, "StartSessionMenuItem", enabled: true) && ConfigurationEditable(window)
                && replay.IsEnabled && replay.ToolTip is null, "分身结束后应回到可准备运行环境并可重看新手指引。");
        }, session: session, runOperation: operations.RunAsync);
    }

    // Like the tray: the end runs outside the window; logoff kills the Worker, then Admission is discarded.
    // The Worker's disconnect is raised on another thread and may reach the window before ChildSessionEnded.
    // Throughout the end the window shows its progress and offers no command.
    private static void VerifySessionEndWithWorkerWiring(AppLogger logger, string directory)
    {
        var wts = new SimulatedWts { ReportedId = 7, Sessions = [0, 1, 7] };
        using var session = wts.CreateManager(logger);
        var operations = new HeldOperations();
        WithFakeWorker(logger, Path.Combine(directory, "end-worker"), (coordinator, record, pipeName) => {
            var pipe = Task.Run(() => WorkerCoordinatorSelfTest.OpenConnectionAsync(
                pipeName, record, 0, CancellationToken.None)).GetAwaiter().GetResult();
            var environment = WindowEnvironment(logger, session, coordinator, operations.RunAsync);
            WithRuntimeControlWindow(logger, Path.Combine(directory, "end-worker-window"), window => {
                PumpUntil(() => operations.Entered == 1, "启动时应开始恢复已有分身。");
                operations.Release();
                // Subscribed after the window, so the window has queued the disconnect once this sees it.
                var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                coordinator.StateChanged += (_, snapshot) => {
                    if (snapshot.Observation != WorkerObservation.Connected) {
                        disconnected.TrySetResult();
                    }
                };
                bool? progressDuringLogoff = null;
                wts.DuringLogoff = _ => {
                    window.Dispatcher.Invoke(() => {
                        progressDuringLogoff = ProgressShows(window, "正在结束桌面分身") && ConfigurationEditable(window)
                            && !Named<UIElement>(window, "DesktopViewButton").IsEnabled;
                    });
                    Task.Run(async () => await pipe.DisposeAsync()).GetAwaiter().GetResult();
                    Require(disconnected.Task.Wait(WaitLimitMilliseconds), "注销分身时未观察到 Worker 断线。");
                };
                operations.RunOperations = true;
                var ending = environment.EndAsync(() => true);
                PumpUntil(() => operations.Entered == 2, "结束应进入操作闸门。");
                operations.Release();
                PumpUntil(() => ending.IsCompleted, "结束分身未完成。");
                Require(ending.GetAwaiter().GetResult() == EnvironmentEndResult.Ended && progressDuringLogoff == true,
                    "从窗口外结束时应显示结束进度、允许编辑配置，并禁用桌面命令。");
                PumpOnboarding();
                Require(HeaderShows(window, "StartSessionMenuItem", enabled: true) && ConfigurationEditable(window),
                    "结束分身后迟到的 Worker 断线不应让运行控制回到重试。");
            }, session: session, coordinator: coordinator, environment: environment);
        });
    }

    private static void VerifyFaultedSessionRetryWiring(AppLogger logger, string directory)
    {
        using var session = new ChildSessionManager(logger, () => throw new Win32Exception(5, "self-test WTS failure"),
            () => [0u, 1u], _ => null, new ChildSessionCredentialStore(logger, new MemoryCredentialVault()));
        var operations = new HeldOperations();
        WithRuntimeControlWindow(logger, Path.Combine(directory, "faulted"), window => {
            Require(HeaderShows(window, "RetryEnvironmentButton", enabled: true), "分身故障时应显示可用的重试。");
            Click(window, "RetryEnvironmentButton");
            PumpUntil(() => operations.Entered == 1, "重试应开始准备运行环境。");
            Require(ProgressShows(window, "正在准备运行环境") && ConfigurationEditable(window),
                "进入重试操作但尚未登记目标配置时应显示准备进度并允许编辑。");
            operations.Release();
            PumpUntil(() => HeaderShows(window, "RetryEnvironmentButton", enabled: true), "准备结束后分身仍故障时应再次显示重试。");
        }, session: session, runOperation: operations.RunAsync);
    }

    private static void VerifyPrepareAndRunWiring(AppLogger logger, string directory)
    {
        var written = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Record(object? sender, LogEntry entry) => written.Enqueue(entry.Message);
        logger.EntryWritten += Record;
        try {
            VerifyPrepareAndRunScenarios(logger, directory);
        } finally {
            logger.EntryWritten -= Record;
        }
        // The log alone tells what was run, with which plan, and how long each part took.
        foreach (var expected in new[] {
            "准备运行环境 | enter", "准备运行环境 | leave, ", "Run 计划 [configuration=", "→ 计划项 [index=1/",
            "Worker 请求完成 [operation=run.start] [cost="
        }) {
            Require(written.Any(message => message.Contains(expected)), $"开始任务的日志缺少：{expected}");
        }
    }

    private static void VerifyPrepareAndRunScenarios(AppLogger logger, string directory)
    {
        foreach (var scenario in new[] { "run", "delayed-ready", "exit-waiting", "manual-end-waiting",
            "launch-end-waiting", "prepare-only", "cancel" }) {
            var windowDirectory = Path.Combine(directory, $"prepare-run-{scenario}");
            var projectDirectory = CreateProjectFixture(windowDirectory);
            var project = ProjectPlanModule.Open(projectDirectory, Path.Combine(projectDirectory, "plan.json"));
            var expected = project.CreateRunStartAttempt(project.ActiveConfigurationId);
            // A launch decides from the Worker coordinator itself, so it starts without a live Worker and
            // preparation admits one, as at boot.
            var fromLaunch = scenario == "launch-end-waiting";
            var listed = !fromLaunch;
            var admitted = new TaskCompletionSource<WorkerAdmissionRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            WithFakeWorker(logger, Path.Combine(windowDirectory, "worker"), (coordinator, record, pipeName) => {
                using var timeout = new CancellationTokenSource(WaitLimitMilliseconds);
                var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var endWhileWaiting = scenario is "manual-end-waiting" or "launch-end-waiting";
                var starting = endWhileWaiting || scenario is "delayed-ready" or "exit-waiting";
                var runs = scenario is "run" or "delayed-ready";
                var received = new TaskCompletionSource<RunStartRequest>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var requests = 0;
                var worker = Task.Run(async () => {
                    try {
                        await begin.Task.WaitAsync(timeout.Token);
                        var peer = fromLaunch ? await admitted.Task.WaitAsync(timeout.Token) : record;
                        await using var pipe = await WorkerCoordinatorSelfTest.OpenConnectionAsync(
                            pipeName, peer, 0, timeout.Token,
                            initialState: starting ? WorkerState.Starting : WorkerState.Ready);
                        if (starting) {
                            await ready.Task.WaitAsync(timeout.Token);
                            await pipe.WriteAsync(StateEvent(WorkerCoordinatorSelfTest.CreateSnapshot(peer, 0)
                                with { StateRevision = 2 }), timeout.Token);
                        }
                        var current = WorkerCoordinatorSelfTest.CreateSnapshot(peer, 0) with { StateRevision = starting ? 2 : 1 };
                        while (true) {
                            var request = await WorkerCoordinatorSelfTest.ReadRequestAsync(
                                pipe, ProtocolOperations.RunStart, timeout.Token, current);
                            Interlocked.Increment(ref requests);
                            var payload = System.Text.Json.JsonSerializer.Deserialize<RunStartRequest>(
                                request.Data, ProtocolJson.Options)!;
                            await pipe.WriteAsync(WireEnvelope.Response(ProtocolOperations.RunStart,
                                request.RequestId!.Value, new RunStartResponse("accepted")), timeout.Token);
                            var active = WorkerCoordinatorSelfTest.CreateActiveRun(new(payload.RunId, payload.Plan, payload.PlanDigest));
                            current = current with { ActiveRun = active, RunState = active.State, StateRevision = current.StateRevision + 1 };
                            received.TrySetResult(payload);
                        }
                    } catch (OperationCanceledException) when (timeout.IsCancellationRequested) {
                    }
                });
                var wts = new SimulatedWts();
                using var session = wts.CreateManager(logger);
                var environment = CreateEnvironment(logger, session, coordinator);
                var prepareCount = 0;
                try {
                    WithRuntimeControlWindow(logger, windowDirectory, window => {
                        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance
                            | System.Reflection.BindingFlags.NonPublic;
                        var interfacePath = Path.Combine(projectDirectory, "interface.json");
                        var definition = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(interfacePath))!;
                        var skipped = definition["task"]![0]!.DeepClone();
                        skipped["name"] = "SkippedTask";
                        skipped["label"] = "Skipped task";
                        definition["task"]!.AsArray().Add(skipped);
                        File.WriteAllText(interfacePath, definition.ToJsonString());
                        // A saved configuration can still refer to a task removed from the project.
                        if (scenario == "run") {
                            var path = Path.Combine(projectDirectory, "config", "configurations.json");
                            var configurations = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
                            configurations["Configurations"]!.AsArray().Add(System.Text.Json.JsonSerializer.SerializeToNode(
                                new { Id = Guid.NewGuid(), Name = "待修复", SelectedTasks = new[] { "RemovedTask" } }));
                            File.WriteAllText(path, configurations.ToJsonString());
                        }
                        InvokeOnboarding(window, "LoadProject");
                        ProjectPlanModule CurrentProject() => ProjectOf(window);
                        RunStartAttempt CurrentAttempt() =>
                            CurrentProject().CreateRunStartAttempt(CurrentProject().ActiveConfigurationId);
                        CurrentProject().AddItem(PlanItemKind.MaaTask, "SkippedTask");
                        // The fake admission already exists; model the editable UI before a real Prepare creates it.
                        SetOnboardingField(window, "_workerSnapshot", new WorkerCoordinatorSnapshot(
                            WorkerObservation.WorkerNotStarted, false, null, "before preparation"));
                        InvokeEditor(window, "RenderTaskPlan");
                        System.Windows.Controls.CheckBox SkippedSelection() => ConfigurationDescendants(
                            Named<System.Windows.Controls.Panel>(window, "PlanItemsPanel"))
                            .OfType<System.Windows.Controls.CheckBox>().Single(selection =>
                                System.Windows.Automation.AutomationProperties.GetName(selection) == "执行 Skipped task");
                        SetOnboardingField(window, "_lastStartKey", new RunKey(record.WorkerInstanceId, CurrentAttempt().RunId));
                        var selection = SkippedSelection();
                        selection.IsChecked = false;
                        selection.RaiseEvent(new RoutedEventArgs(
                            System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        Require(typeof(MainWindow).GetField("_lastStartKey", flags)!.GetValue(window) is null,
                            "修改勾选必须清除旧的启动重试请求。");
                        Task<bool>? launch = null;
                        if (scenario == "prepare-only") {
                            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            var holder = environment.RunExclusiveAsync(() => release.Task);
                            try {
                                Named<System.Windows.Controls.MenuItem>(window, "StartSessionMenuItem").RaiseEvent(
                                    new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                                Require(prepareCount == 0, "闸门仍被占用时，仅启动分身不得提前准备。");
                            } finally {
                                release.SetResult();
                            }
                            PumpUntil(() => holder.IsCompleted && prepareCount == 1,
                                "仅启动分身应等待当前环境操作完成，然后准备一次。");
                        } else if (scenario == "launch-end-waiting") {
                            var choice = SettingsPageFor(window).Sections.SelectMany(section => section.Items)
                                .Single(item => item.Definition.ChoiceKey == "autorun.configuration").Choice!;
                            choice.Selected = choice.Options.Single(option => option.Id == CurrentProject().ActiveConfigurationId.ToString());
                            launch = window.AutoRunOnLaunchAsync();
                        } else {
                            Click(window, "StartPlanButton");
                        }
                        PumpUntil(() => prepareCount == 1 && coordinator.Snapshot.SnapshotFresh,
                            "启动并运行必须先完成环境准备和 Worker 同步。");
                        Require(requests == 0 && ConfigurationEditable(window) == (scenario == "prepare-only"),
                            "准备期间不得提交任务，只有准备并开始的目标配置应只读。");
                        Require(SkippedSelection().IsChecked == false && CurrentProject().SelectedItemCount == 2
                            && CurrentAttempt().Plan.Items
                                .All(item => item.TaskName != "SkippedTask"),
                            "准备时重载项目必须保留临时勾选，未勾选任务不得进入运行计划。");
                        if (scenario == "run") {
                            var target = CurrentProject().ActiveConfigurationId;
                            var other = CurrentProject().Configurations.Single(c => c.Id != target).Id;
                            ClickConfiguration(window, other);
                            Require(CurrentProject().ActiveConfigurationId == other && ConfigurationEditable(window)
                                && window.TaskPlanEditor.RenameConfiguration(other, "稍后修复", unattended: true)
                                && !window.TaskPlanEditor.RenameConfiguration(target, "误改", unattended: true),
                                "准备并开始时应可切换并编辑其他配置，目标配置仍只读。");
                        }
                        // Simulate a UI notification still in the Dispatcher queue when Prepare completes.
                        SetOnboardingField(window, "_workerSnapshot", new WorkerCoordinatorSnapshot(
                            WorkerObservation.WorkerStarting, false, null, "queued ready notification"));
                        prepared.TrySetResult();
                        if (starting) {
                            PumpOnboarding();
                            Require(requests == 0 && !ConfigurationEditable(window)
                                && coordinator.Snapshot.WorkerSnapshot?.WorkerState == WorkerState.Starting,
                                "Worker 已连接但仍在检查依赖时必须继续等待，不得提交任务。");
                            if (scenario == "exit-waiting") {
                                // Exit queues cleanup behind the same gate; cancellation must release it without Ready.
                                var ending = environment.EndAsync(() => true, onAccepted: () => {
                                    environment.Closing = true;
                                    window.SetExitInProgress(true);
                                });
                                PumpUntil(() => ending.IsCompleted, "退出必须取消就绪等待并释放操作锁。");
                                Require(ending.GetAwaiter().GetResult() == EnvironmentEndResult.Ended
                                    && AdmissionDiscarded(coordinator) && requests == 0,
                                    "Worker 仍在 Starting 时应进入原有清理入口，且不得启动任务。");
                                environment.Closing = false;
                                window.SetExitInProgress(false);
                            } else if (endWhileWaiting) {
                                var ending = environment.RequestEnd(() => true)!;
                                Require(environment.ManualEndPending && !ending.IsCompleted, "确认结束应排在等待就绪的开始操作之后。");
                                ready.SetResult();
                                PumpUntil(() => ending.IsCompleted, "Worker 就绪后应让已确认的结束操作完成。");
                                Require(ending.GetAwaiter().GetResult() == EnvironmentEndResult.Ended
                                    && AdmissionDiscarded(coordinator) && wts.LogoffAttempts.SequenceEqual([record.ChildSessionId])
                                    && requests == 0, "等待就绪期间确认结束后，应只注销一次，且不得发送 run.start。");
                                Require(window.ActivityFor(ProjectOf(window).ActiveConfigurationId) is [var skippedRun]
                                    && IsSkipped(skippedRun, "用户正在结束桌面分身", fromLaunch ? RunTriggerKind.Autostart : RunTriggerKind.Manual),
                                    "开始任务让位时，该配置应有一个标题，说明触发方式和用户正在结束分身。");
                            } else {
                                ready.TrySetResult();
                            }
                        }
                        if (runs) {
                            PumpUntil(() => received.Task.IsCompleted, "启动完成后没有自动提交当前任务计划。");
                            var request = received.Task.Result;
                            Require(request.Plan.RuntimeProfileDigest == expected.Plan.RuntimeProfileDigest
                                && request.Plan.Items.Select(item => item.TaskName)
                                    .SequenceEqual(expected.Plan.Items.Select(item => item.TaskName))
                                && request.Plan.Items.Zip(expected.Plan.Items).All(pair =>
                                    pair.First.Kind == pair.Second.Kind && pair.First.Entry == pair.Second.Entry
                                    && System.Text.Json.JsonElement.DeepEquals(
                                        pair.First.ResolvedOptions, pair.Second.ResolvedOptions)
                                    && System.Text.Json.JsonElement.DeepEquals(
                                        pair.First.PipelineOverride, pair.Second.PipelineOverride)),
                                "自动运行必须提交当前任务计划及其参数。");
                        }
                        PumpUntil(() => window.CurrentOperation is PendingOperation.None, "准备/启动操作完成后未释放操作锁。");
                        if (launch != null) {
                            PumpUntil(() => launch.IsCompleted, "命令行自动执行应已返回。");
                            Require(launch.GetAwaiter().GetResult(), "命令行自动执行应已进入准备。");
                        }
                        Require(requests == (runs ? 1 : 0),
                            "仅启动或取消准备不得提交任务，一键启动只能提交一次。");
                    }, session: session, coordinator: coordinator, environment: environment,
                        launchCommand: scenario == "launch-end-waiting" ? new(AutoStart: true) : null,
                        prepareEnvironment: async (prepareProject, _, showDesktop) => {
                            prepareCount++;
                            Require(showDesktop == (scenario == "prepare-only"),
                                "“启动并运行”默认不显示分身窗口；只有手动“仅启动分身”才显示。");
                            begin.TrySetResult();
                            if (fromLaunch) await coordinator.PrepareWorkerAsync(record.ChildSessionId, prepareProject, timeout.Token);
                            await prepared.Task;
                            if (scenario == "cancel") {
                                throw new OperationCanceledException("scripted preparation cancellation");
                            }
                            if (endWhileWaiting) {
                                wts.ReportedId = record.ChildSessionId;
                                wts.Sessions.Add(record.ChildSessionId);
                                wts.DuringLogoff = _ => timeout.Cancel();
                            }
                            typeof(ChildSessionManager).GetProperty("Snapshot",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .SetValue(session, new ChildSessionSnapshot(
                                    ChildSessionState.Connected, record.ChildSessionId, 1, "prepared"));
                        });
                } finally {
                    timeout.Cancel();
                    worker.GetAwaiter().GetResult();
                }
            }, () => Volatile.Read(ref listed), project.RuntimeProfileDigest, launchPeer: (next, _) => {
                Volatile.Write(ref listed, true);
                admitted.SetResult(next);
            });
        }
    }

    private static void VerifyWorkerStopWiring(AppLogger logger, string directory)
    {
        var operations = new HeldOperations { RunOperations = true };
        var replaceRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementId = Guid.NewGuid();
        var stops = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        var stoppingSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WithRunningFakeWorker(logger, Path.Combine(directory, "stop"), async (worker, cancellationToken) => {
            await replaceRun.Task.WaitAsync(cancellationToken);
            var replacement = worker.ActiveRun with { RunId = replacementId };
            var running = worker.Coordinator.Snapshot.WorkerSnapshot! with {
                StateRevision = 2, ActiveRun = replacement,
                LastRun = worker.ActiveRun with { State = RunState.Succeeded, EndedAtUtc = DateTime.UtcNow }
            };
            await worker.Pipe.WriteAsync(StateEvent(running), cancellationToken);
            var stop = await WorkerCoordinatorSelfTest.ReadRequestAsync(
                worker.Pipe, ProtocolOperations.RunStop, cancellationToken);
            stops.Enqueue(ProtocolJson.Deserialize<RunStopRequest>(stop.Data).RunId);
            await worker.Pipe.WriteAsync(WireEnvelope.Response(ProtocolOperations.RunStop, stop.RequestId!.Value,
                new RunStopResponse("stop_requested")), cancellationToken);
            var stopping = running with {
                StateRevision = 3, RunState = RunState.Stopping,
                ActiveRun = replacement with { State = RunState.Stopping }
            };
            await worker.Pipe.WriteAsync(StateEvent(stopping), cancellationToken);
            stoppingSent.TrySetResult();
            await sendCancelled.Task.WaitAsync(cancellationToken);
            var cancelled = stopping with {
                StateRevision = 4, RunState = RunState.Idle, ActiveRun = null,
                LastRun = replacement with { State = RunState.Cancelled }
            };
            await worker.Pipe.WriteAsync(StateEvent(cancelled), cancellationToken);
        }, coordinator => WithRuntimeControlWindow(logger, Path.Combine(directory, "stop-window"), window => {
            PumpUntil(() => HeaderShows(window, "StopPlanButton", enabled: true),
                "Worker 报告运行中的 Run 后应显示可用的停止任务。");
            Require(LockText(window) == "任务运行中，配置已锁定", "运行中应说明配置已锁定。");
            Click(window, "StopPlanButton");
            PumpUntil(() => operations.Entered == 1, "点击停止任务应开始停止操作。");
            Require(ProgressShows(window, "正在停止任务"), "停止操作进行中应显示停止进度。");
            replaceRun.SetResult();
            PumpUntil(() => coordinator.Snapshot.WorkerSnapshot?.ActiveRun?.RunId == replacementId,
                "排队期间旧 Run 应已结束，后继 Run 应已开始。");
            operations.Release();
            PumpUntil(() => window.CurrentOperation == PendingOperation.None, "旧停止请求应返回。");
            Require(stops.IsEmpty && HeaderShows(window, "StopPlanButton", enabled: true),
                "旧的停止点击不得停止后继 Run。");
            Click(window, "StopPlanButton");
            PumpUntil(() => operations.Entered == 2, "用户可以单独停止后继 Run。");
            operations.Release();
            PumpUntil(() => stoppingSent.Task.IsCompleted, "Worker 未收到停止请求。");
            Require(stops.SequenceEqual([replacementId]), "只有第二次点击应向后继 Run 发送一次停止请求。");
            PumpOnboarding();
            Require(ProgressShows(window, "正在停止任务"), "Run 停止中应保持停止进度。");
            sendCancelled.TrySetResult();
            PumpUntil(() => HeaderShows(window, "StartSessionMenuItem", enabled: true)
                && ConfigurationEditable(window), "Run 取消后应回到准备运行环境并解除配置锁定。");
        }, coordinator: coordinator, runOperation: operations.RunAsync));
    }

    // An idle Worker loses its pipe before its process disappears. Only the recovery command changes.
    private static void VerifyKilledWorkerWiring(AppLogger logger, string directory)
    {
        var listed = true;
        WithFakeWorker(logger, Path.Combine(directory, "killed-worker"), (coordinator, record, pipeName) => {
            var pipe = Task.Run(() => WorkerCoordinatorSelfTest.OpenConnectionAsync(
                pipeName, record, 0, CancellationToken.None)).GetAwaiter().GetResult();
            WithRuntimeControlWindow(logger, Path.Combine(directory, "killed-worker-window"), window => {
                PumpUntil(() => ObservedWorker(window) is { WorkerState: WorkerState.Ready, ActiveRun: null }
                    && ConfigurationEditable(window), "空闲 Worker 已连接时应可编辑配置。");
                Task.Run(async () => await pipe.DisposeAsync()).GetAwaiter().GetResult();
                PumpUntil(() => HeaderShows(window, "RecoverEnvironmentButton", enabled: true)
                    && ConfigurationEditable(window) && LockText(window) is null, "空闲 Worker 断线时应提供结束桌面分身并允许编辑配置。");
                listed = false;
                PumpUntil(() => ConfigurationEditable(window) && LockText(window) is null
                    && HeaderShows(window, "RetryEnvironmentButton", enabled: true), "Worker 进程退出后应可重试并继续编辑配置。");
            }, coordinator: coordinator);
        }, workerListed: () => listed);
    }

    // #17: a stop the Worker could not confirm leaves only recovery, which calls the same end routine as the tray.
    // Once the Runtime Environment has ended, Prepare returns and the configuration is editable.
    private static void VerifyStopUnconfirmedRecoveryWiring(AppLogger logger, string directory)
    {
        using var session = new SimulatedWts().CreateManager(logger);
        WithRunningFakeWorker(logger, Path.Combine(directory, "recover"), async (worker, token) => {
            WorkerSnapshot? snapshot;
            while ((snapshot = worker.Coordinator.Snapshot.WorkerSnapshot) is null) {
                await Task.Delay(20, token);
            }
            await worker.Pipe.WriteAsync(StateEvent(snapshot with {
                StateRevision = 2, WorkerState = WorkerState.Faulted,
                WorkerReason = new StructuredReason("StopTimeout", "scripted stop timeout"),
                RunState = RunState.Stopping, ActiveRun = worker.ActiveRun with { State = RunState.Stopping }
            }), token);
        }, coordinator => {
            var environment = WindowEnvironment(logger, session, coordinator);
            var endRequests = 0;
            WithRuntimeControlWindow(logger, Path.Combine(directory, "recover-window"), window => {
                PumpUntil(() => ObservedWorker(window) is { WorkerState: WorkerState.Faulted, ActiveRun.State: RunState.Stopping }
                    && HeaderShows(window, "RecoverEnvironmentButton", enabled: true)
                    && window.RunningConfiguration is null && ConfigurationEditable(window),
                    "停止未确认但没有所属配置时应只提供结束桌面分身，并允许编辑配置。");
                Click(window, "RecoverEnvironmentButton");
                Require(endRequests == 1, "结束桌面分身应调用与托盘相同的用户结束例程。");
                var ending = environment.EndAsync(() => true);
                PumpUntil(() => ending.IsCompleted, "结束运行环境未完成。");
                Require(ending.GetAwaiter().GetResult() == EnvironmentEndResult.Ended, "结束运行环境应确认完成。");
                PumpUntil(() => HeaderShows(window, "StartSessionMenuItem", enabled: true)
                    && ConfigurationEditable(window), "结束运行环境后应回到准备运行环境，并可编辑配置。");
            }, session: session, coordinator: coordinator, environment: environment, endEnvironment: () => {
                endRequests++;
                return Task.CompletedTask;
            });
        });
    }

    private static void VerifyStopWithoutProjectWiring(AppLogger logger, string directory)
    {
        WithRunningFakeWorker(logger, Path.Combine(directory, "no-project-stop"), (_, _) => Task.CompletedTask,
            coordinator => WithRuntimeControlWindow(logger, Path.Combine(directory, "no-project-window"), window => {
                PumpUntil(() => HeaderShows(window, "StopPlanButton", enabled: true),
                    "项目未加载时，运行中的 Run 仍应可以停止。");
            }, coordinator: coordinator, loadProject: false));
    }

    // A real state event carries the failure reason into the GUI log, which the Worker's own log line lacks.
    private static void VerifyRunResultLogWiring(string directory)
    {
        using var logger = new AppLogger(Path.Combine(directory, "run-result-logs"));
        var written = new System.Collections.Concurrent.ConcurrentQueue<string>();
        logger.EntryWritten += (_, entry) => written.Enqueue(entry.Message);
        WithRunningFakeWorker(logger, Path.Combine(directory, "run-result"), async (worker, cancellationToken) => {
            while (worker.Coordinator.Snapshot is not { SnapshotFresh: true }) {
                await Task.Delay(10, cancellationToken);
            }
            await worker.Pipe.WriteAsync(StateEvent(worker.Coordinator.Snapshot.WorkerSnapshot! with {
                StateRevision = 2, RunState = RunState.Idle, ActiveRun = null,
                LastRun = worker.ActiveRun with {
                    State = RunState.Failed, EndedAtUtc = DateTime.UtcNow,
                    Error = new StructuredReason("RunExecutionFailed", "未找到游戏窗口")
                }
            }), cancellationToken);
        }, _ => Require(SpinWait.SpinUntil(() => written.Any(message => message.StartsWith("Run 结束 [state=Failed]")
            && message.Contains("[code=RunExecutionFailed] [message=未找到游戏窗口]")), WaitLimitMilliseconds),
            $"状态事件未写入 Run 失败原因：{string.Join(" | ", written)}"));
    }

    // A Worker killed mid-Run leaves a readable trail: the pipe closing, then the observation following its process.
    private static void VerifyKilledWorkerLogWiring(string directory)
    {
        using var logger = new AppLogger(Path.Combine(directory, "killed-worker-logs"));
        var written = new System.Collections.Concurrent.ConcurrentQueue<LogEntry>();
        logger.EntryWritten += (_, entry) => written.Enqueue(entry);
        var planDirectory = CreateProjectFixture(Path.Combine(directory, "killed-log-plan"));
        var planProject = ProjectPlanModule.Open(planDirectory, Path.Combine(planDirectory, "plan.json"));
        var activeRun = WorkerCoordinatorSelfTest.CreateActiveRun(
            planProject.CreateRunStartAttempt(planProject.ActiveConfigurationId));
        var listed = true;
        WithFakeWorker(logger, Path.Combine(directory, "killed-log-worker"), (coordinator, record, pipeName) => {
            var pipe = Task.Run(() => WorkerCoordinatorSelfTest.OpenConnectionAsync(
                pipeName, record, 0, CancellationToken.None, activeRun)).GetAwaiter().GetResult();
            Require(SpinWait.SpinUntil(() => coordinator.Snapshot is { SnapshotFresh: true }, WaitLimitMilliseconds),
                "Worker 未完成接纳。");
            Task.Run(async () => await pipe.DisposeAsync()).GetAwaiter().GetResult();
            Require(SpinWait.SpinUntil(() => written.Any(entry => entry.Level == LogLevel.Warn
                && entry.Message.Contains("[to=IpcDisconnected]")), WaitLimitMilliseconds),
                $"Run 期间断开应写警告：{string.Join(" | ", written)}");
            listed = false;
            Require(SpinWait.SpinUntil(() => written.Any(entry => entry.Level == LogLevel.Warn
                && entry.Message.Contains("[from=IpcDisconnected] [to=WorkerExited]")), WaitLimitMilliseconds),
                $"Worker 退出应写警告：{string.Join(" | ", written)}");
            var eof = written.ToList().FindIndex(entry => entry.Message.StartsWith("Worker IPC 已关闭（EOF）"));
            var disconnected = written.ToList().FindIndex(
                entry => entry.Level == LogLevel.Warn && entry.Message.Contains("[to=IpcDisconnected]"));
            Require(eof >= 0 && eof < disconnected, $"应先记录 IPC 关闭再记录观察变化：{string.Join(" | ", written)}");
        }, workerListed: () => listed);
    }

    private sealed record FakeWorker(ProtocolConnection Pipe, WorkerCoordinator Coordinator, RunSnapshot ActiveRun);

    // A fake Worker reports a running Run, then follows the script; its pipe stays open until verify returns.
    private static void WithRunningFakeWorker(AppLogger logger, string directory,
        Func<FakeWorker, CancellationToken, Task> script, Action<WorkerCoordinator> verify)
    {
        var planDirectory = CreateProjectFixture(Path.Combine(directory, "plan"));
        var planProject = ProjectPlanModule.Open(planDirectory, Path.Combine(planDirectory, "plan.json"));
        var activeRun = WorkerCoordinatorSelfTest.CreateActiveRun(
            planProject.CreateRunStartAttempt(planProject.ActiveConfigurationId));
        WithFakeWorker(logger, Path.Combine(directory, "worker"), (coordinator, record, pipeName) => {
            var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = new CancellationTokenSource(WaitLimitMilliseconds);
            var worker = Task.Run(async () => {
                await using var pipe = await WorkerCoordinatorSelfTest.OpenConnectionAsync(
                    pipeName, record, 0, timeout.Token, activeRun);
                await script(new FakeWorker(pipe, coordinator, activeRun), timeout.Token);
                await close.Task.WaitAsync(timeout.Token);
            });
            var verified = false;
            try {
                verify(coordinator);
                verified = true;
            } finally {
                close.TrySetResult();
                // A failed check stops the fake Worker at once, so its timeout cannot hide the check's message.
                if (!verified) {
                    timeout.Cancel();
                }
                try {
                    worker.GetAwaiter().GetResult();
                } catch (Exception) when (!verified) {
                }
            }
        });
    }

    private static WireEnvelope StateEvent(WorkerSnapshot snapshot) => WireEnvelope.Event(
        ProtocolOperations.RunStateChanged,
        new StateChangedEvent(snapshot.WorkerInstanceId, snapshot.StateRevision, snapshot));

    // A coordinator whose admission belongs to this process, so a pipe client from the test is admitted.
    // workerListed, when given, decides whether process inspection still finds that Worker.
    private static void WithFakeWorker(AppLogger logger, string directory,
        Action<WorkerCoordinator, WorkerAdmissionRecord, string> verify, Func<bool>? workerListed = null,
        string runtimeProfileDigest = "self-test-runtime", TimeProvider? requestClock = null,
        Action<WorkerAdmissionRecord, string>? launchPeer = null)
    {
        Directory.CreateDirectory(directory);
        using var process = Process.GetCurrentProcess();
        var record = new WorkerAdmissionRecord(Guid.NewGuid(),
            Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant(), checked((uint)process.SessionId),
            Environment.ProcessId, runtimeProfileDigest, DateTime.UtcNow);
        File.WriteAllBytes(Path.Combine(directory, "worker.json"),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(record, ProtocolJson.Options));
        var pipeName = $"Gui.RuntimeWiring.SelfTest.{Guid.NewGuid():N}";
        var path = process.MainModule?.FileName ?? throw new InvalidOperationException("无法取得自检进程路径。");
        WorkerProcessEntry[] worker = [new(Environment.ProcessId, record.ChildSessionId, Path.GetFileName(path))];
        var coordinator = new WorkerCoordinator(logger, directory, path, pipeName, usePipeAcl: false,
            workerListed is null ? null : () => workerListed() ? worker : [], requestClock: requestClock,
            launchWorker: launchPeer == null ? null : (id, instance, secret, _, _) => {
                launchPeer(new(instance, secret, id, process.Id, runtimeProfileDigest, DateTime.UtcNow), pipeName);
                return Task.FromResult(new VerifiedChildSessionProcessLaunch((uint)process.Id, id, null, null));
            });
        try {
            Task.Run(() => coordinator.WaitForServerReadyAsync(CancellationToken.None)).GetAwaiter().GetResult();
            verify(coordinator, record, pipeName);
        } finally {
            Task.Run(async () => await coordinator.DisposeAsync()).GetAwaiter().GetResult();
        }
    }

    private static bool HeaderShows(MainWindow window, string control, bool enabled)
    {
        var element = Named<UIElement>(window, control);
        var shown = ShownHeaderControls(window);
        return element.IsEnabled == enabled && (control switch {
            "StartSessionMenuItem" => element.Visibility == Visibility.Visible && shown.Length == 0,
            "StartPlanButton" or "StopPlanButton" => element.IsVisible && shown.Length == 0,
            _ => shown.SequenceEqual([control])
        });
    }

    private static bool ProgressShows(MainWindow window, string text)
    {
        var ring = Named<FrameworkElement>(window, "RuntimeHeaderProgressRing");
        return HeaderShows(window, "RuntimeHeaderProgressRing", ring.IsEnabled) && ring.ToolTip is null
            && System.Windows.Automation.AutomationProperties.GetName(ring) == text;
    }

    // Whether the Active Configuration's content may change; a Run locks only its own configuration.
    private static bool ConfigurationEditable(MainWindow window) =>
        window.TaskPlanEditor.TaskShelfHeaderButton.IsEnabled;

    private static string? LockText(MainWindow window) =>
        Named<UIElement>(window, "ConfigurationLockBadge").IsVisible
            ? System.Windows.Automation.AutomationProperties.GetName(Named<UIElement>(window, "ConfigurationLockBadge"))
            : null;

    private static void Click(MainWindow window, string name)
    {
        Named<WpfButton>(window, name).RaiseEvent(new RoutedEventArgs(WpfButtonBase.ClickEvent));
        PumpOnboarding(20);
    }

    private static void PumpUntil(Func<bool> condition, string failure, Func<string, Exception>? timeout = null)
    {
        var deadline = Environment.TickCount64 + WaitLimitMilliseconds;
        while (!condition()) {
            if (Environment.TickCount64 > deadline) {
                throw timeout?.Invoke(failure) ?? new InvalidOperationException(failure);
            }
            PumpOnboarding(20);
        }
    }

    // Stands in for the application operation gate: each operation waits until the test releases it.
    private sealed class HeldOperations
    {
        private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int Entered { get; private set; }

        internal bool RunOperations { get; set; }

        // Whether an operation runs once released is decided when it enters.
        internal async Task RunAsync(Func<Task> operation)
        {
            var run = RunOperations;
            Entered++;
            await _release.Task;
            if (run) {
                await operation();
            }
        }

        internal void Release()
        {
            var release = _release;
            _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            release.TrySetResult();
        }
    }
}
