using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Gui.Models;
using Protocol;
using Gui.Views;
using Gui.Worker;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    // Serilog owns rolling and retention; this pins the settings and the line format that diagnosis relies on.
    private static void VerifyFileLogging(string testDirectory)
    {
        // Log names and timestamps must not follow the user's calendar (th-TH) or time separator (fi-FI).
        var culture = CultureInfo.CurrentCulture;
        try {
            foreach (var name in new[] { culture.Name, "th-TH", "fi-FI" }) {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
                VerifyFileLoggingInCurrentCulture(Path.Combine(testDirectory, $"file-logging-{name}"));
            }
        } finally {
            CultureInfo.CurrentCulture = culture;
        }
        VerifyLogRolling(Path.Combine(testDirectory, "log-rolling"));
    }

    // Past the size limit a log rolls to a name the diagnostic package still matches.
    private static void VerifyLogRolling(string directory)
    {
        using var logger = new AppLogger(directory);
        var megabyte = new string('x', 1024 * 1024);
        for (var index = 0; index < 11; index++) {
            logger.Debug(megabyte);
        }
        Require(Directory.GetFiles(directory, "Bunshin-*_001.log").Length == 1,
            "单个日志文件超过 10 MB 时应滚动到新文件。");
    }

    private static void VerifyFileLoggingInCurrentCulture(string directory)
    {
        Directory.CreateDirectory(directory);
        string LogPath(int daysAgo) => Path.Combine(directory, "Bunshin-"
            + DateTime.Now.AddDays(-daysAgo).ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
        // Thirteen older files and today's make the fourteen that stay, however old those thirteen are.
        var previous = Enumerable.Range(1, 15).Select(daysAgo => LogPath(daysAgo * 30)).ToArray();
        foreach (var path in previous) {
            File.WriteAllText(path, "previous");
        }

        var logger = new AppLogger(directory);
        var written = new List<LogEntry>();
        logger.EntryWritten += (_, entry) => written.Add(entry);
        logger.Info("""花括号 {"key":"{value}"} {0} {Text}""");
        logger.Error("失败", new InvalidOperationException("file-logging-exception"));
        // Relayed logs keep the Worker's time; one from another day, recovered after a restart, also shows its date.
        var today = DateTime.Today;
        // Noon, as a daylight-saving change can skip 01:02 on the day this runs.
        var relayedAt = new DateTime(today.Year, today.Month, today.Day, 12, 2, 3, 4, DateTimeKind.Local);
        logger.WriteWorker(LogLevel.Warn, "#1 [run.lifecycle] 转写", new DateTimeOffset(relayedAt));
        MainWindow.WriteWorkerDiagnosticLog(logger, new WorkerLogEntry(
            2, relayedAt.AddDays(-2).ToUniversalTime(), "INFO", "run.lifecycle", "回放", false, null, null, null, null));
        // Agent output keeps its terminal colours and pretask output its line break; neither belongs in the log.
        MainWindow.WriteWorkerDiagnosticLog(logger, new WorkerLogEntry(3, relayedAt.ToUniversalTime(), "INFO",
            "agent.stdout", "\u001b[31m[ERR] 内容\u001b[0m\r\n", false, null, null, null, null));
        logger.Info("末尾空白。 ");
        App.LogStartup(logger);
        using (logger.Scope("作用域")) {
        }
        var current = Directory.GetFiles(directory, "Bunshin-*.log").Except(previous).Single();
        // The diagnostic package reads a log the running logger still holds open.
        var bytes = new MemoryStream();
        using (var source = new FileStream(
            current, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
            source.CopyTo(bytes);
        }
        var text = System.Text.Encoding.UTF8.GetString(bytes.ToArray());
        if (!Regex.IsMatch(text, @"^\[\d\d:\d\d:\d\d\.\d{3}\] \[INFO\] \[T\d+\] "
                + @"\[SelfTestRunner\.Support\.VerifyFileLoggingInCurrentCulture:\d+\] "
                + @"花括号 \{""key"":""\{value\}""\} \{0\} \{Text\}\r?$", RegexOptions.Multiline)
            || !Regex.IsMatch(text, @"\[ERROR\] \[T\d+\] \[[^\]]+\] 失败\r?\nSystem\.InvalidOperationException: "
                + "file-logging-exception")
            || !Regex.IsMatch(text, @"^\[12:02:03\.004\] \[WARN\] \[T\d+\] \[Worker\] "
                + @"#1 \[run\.lifecycle\] 转写\r?$", RegexOptions.Multiline)
            || !Regex.IsMatch(text, @"\[Worker\] #3 \[agent\.stdout\] \[ERR\] 内容\r?$", RegexOptions.Multiline)
            || !Regex.IsMatch(text, @"\] 末尾空白。\r?$", RegexOptions.Multiline)
            || text.Contains("\n\r\n")
            || !text.Contains($"[{relayedAt.AddDays(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} "
                + "12:02:03.004] [INFO]")
            || !text.Contains("[Worker] #2 [run.lifecycle] 回放")
            || !Regex.IsMatch(text, @"\[INFO\] \[T\d+\] \[[^\]]+\] 作用域 \| enter\r?\n.*\] 作用域 \| leave, \d+ms\r?$",
                RegexOptions.Multiline)
            || !Regex.IsMatch(text, @"\[App\.LogStartup:\d+\] Bunshin 正式 GUI 启动 \[version=\S+\] "
                + $@"\[pid={Environment.ProcessId}\] \[session=\d+\] \[elevated=(True|False)\] "
                + @".*\[logDirectory=.*\[args=")) {
            throw new InvalidOperationException($"日志行格式不符：{text}");
        }
        if (Directory.GetFiles(directory, "Bunshin-*.log").Length != 14
            || !previous.Take(13).All(File.Exists) || previous.Skip(13).Any(File.Exists)) {
            throw new InvalidOperationException("日志应保留最新的 14 个文件，不论它们有多旧。");
        }

        logger.Dispose();
        var count = written.Count;
        logger.Info("释放后不再写入");
        if (written.Count != count
            || Directory.GetFiles(directory).Any(path => File.ReadAllText(path).Contains("释放后不再写入"))) {
            throw new InvalidOperationException("释放后写日志应被安全忽略。");
        }
    }

    private static void VerifyUserProfileMasking(string testDirectory)
    {
        const string sample = @"C:\Users\Alice";
        foreach (var (input, expected) in new[] {
            (@"C:\Users\Alice\AppData", @"%USERPROFILE%\AppData"),
            (@"路径 c:\users\ALICE\x。", @"路径 %USERPROFILE%\x。"),
            (@"C:/Users/Alice/x", "%USERPROFILE%/x"),
            (@"{""path"":""C:\\Users\\Alice\\x""}", @"{""path"":""%USERPROFILE%\\x""}"),
            (@"目录是 C:\Users\Alice。", "目录是 %USERPROFILE%。"),
            (@"目录是 C:\Users\Alice.", "目录是 %USERPROFILE%."),
            (@"C:\Users\Alice2\x", @"C:\Users\Alice2\x"),
            (@"C:\Users\Alice.old\x", @"C:\Users\Alice.old\x"),
            (@"D:\Program Files\x", @"D:\Program Files\x")
        }) {
            var masked = AppLogger.MaskUserProfile(input, sample);
            Require(masked == expected, $"用户目录替换不符：{input} -> {masked}");
        }
        Require(AppLogger.MaskUserProfile(sample, string.Empty) == sample, "取不到用户目录时不应改动日志。");

        // Whichever way a path reaches the log, the file and the entries raised for the UI both hide the real folder.
        var directory = Path.Combine(testDirectory, "user-profile-log");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var path = Path.Combine(profile, "AppData", "x.exe");
        var written = new List<LogEntry>();
        using (var logger = new AppLogger(directory)) {
            logger.EntryWritten += (_, entry) => written.Add(entry);
            logger.Info($"消息 {path}");
            logger.Error($"异常 {path}", new IOException($"异常内容 {path}"));
            logger.Warn(System.Text.Json.JsonSerializer.Serialize(new { path }));
            logger.WriteWorker(LogLevel.Info, $"Worker 转写 {path}", DateTimeOffset.Now);
        }
        var text = File.ReadAllText(Directory.GetFiles(directory, "Bunshin-*.log").Single());
        Require(!text.Contains(profile, StringComparison.OrdinalIgnoreCase)
            && !text.Contains(profile.Replace(@"\", @"\\"), StringComparison.OrdinalIgnoreCase)
            && written.All(entry => !entry.Message.Contains(profile, StringComparison.OrdinalIgnoreCase)),
            $"日志不应包含真实用户目录：{text}");
        Require(Regex.Matches(text, @"%USERPROFILE%\\AppData\\x\.exe").Count == 4
            && text.Contains(@"%USERPROFILE%\\AppData\\x.exe")
            && text.Contains(@"System.IO.IOException: 异常内容 %USERPROFILE%\AppData\x.exe"),
            $"路径应替换为 %USERPROFILE% 并保留后续部分：{text}");
    }

    private static void VerifyWorkerStateLog(string testDirectory)
    {
        using var logger = new AppLogger(Path.Combine(testDirectory, "worker-state-log"));
        var written = new List<LogEntry>();
        logger.EntryWritten += (_, entry) => written.Add(entry);
        var log = new WorkerStateLog(logger);
        var connected = CreateNotificationSnapshot(RunState.Running);
        var worker = connected.WorkerSnapshot!;
        var idle = connected with {
            WorkerSnapshot = worker with { RunState = RunState.Idle, ActiveRun = null }, Detail = "Worker Snapshot 已同步"
        };
        void Expect(WorkerCoordinatorSnapshot snapshot, string failure, params (LogLevel Level, string Text)[] expected)
        {
            written.Clear();
            log.Observe(() => snapshot);
            log.Observe(() => snapshot);
            Require(written.Count == expected.Length && written.Zip(expected).All(
                pair => pair.First.Level == pair.Second.Level && pair.First.Message.Contains(pair.Second.Text)),
                $"{failure}：{string.Join(" | ", written)}");
        }

        Expect(WorkerCoordinatorSnapshot.Empty, "启动时应记录初始观察",
            (LogLevel.Info, "Worker 观察变化 [to=WorkerNotStarted] [detail=Worker 尚未启动]"));
        Expect(idle, "连接后应记录观察和 Worker 状态",
            (LogLevel.Info, "[from=WorkerNotStarted] [to=Connected]"), (LogLevel.Info, "Worker 状态变化 [to=Ready]"));
        Expect(idle with { Detail = "Worker 状态已更新" }, "连接期间的 Detail 变化不应写日志");

        // Ending the Runtime Environment disconnects an idle Worker on purpose: this is not a warning.
        Expect(idle with { Observation = WorkerObservation.IpcDisconnected, SnapshotFresh = false, Detail = "断开" },
            "空闲 Worker 断开不应是警告", (LogLevel.Info, "[from=Connected] [to=IpcDisconnected] [detail=断开]"));
        Expect(idle, "重新连接应写日志", (LogLevel.Info, "[from=IpcDisconnected] [to=Connected]"));

        // Losing a Worker mid-Run, then proving it gone, is what a killed Worker looks like in the log.
        var running = connected with { Detail = "Worker 状态已更新" };
        Expect(running, "同状态的 Run 变化不应写 Worker 状态");
        var lost = running with { SnapshotFresh = false };
        Expect(lost with { Observation = WorkerObservation.IpcDisconnected, Detail = "Worker 仍存活，IPC 已断开" },
            "Run 期间断开应警告", (LogLevel.Warn, "[to=IpcDisconnected] [detail=Worker 仍存活，IPC 已断开]"));
        Expect(lost with { Observation = WorkerObservation.WorkerExited, Detail = "Worker 进程已退出" },
            "Run 期间 Worker 退出应警告",
            (LogLevel.Warn, "[from=IpcDisconnected] [to=WorkerExited] [detail=Worker 进程已退出]"));
        Expect(lost with { Observation = WorkerObservation.WorkerExited, Detail = "详情变化" },
            "观察没变、只有详情变化时不应写 from", (LogLevel.Warn, "Worker 观察变化 [to=WorkerExited] [detail=详情变化]"));
        Expect(lost with {
            Observation = WorkerObservation.WorkerRecoveryConflict, WorkerSnapshot = null, Detail = "无法确认"
        }, "恢复冲突总是警告", (LogLevel.Warn, "[to=WorkerRecoveryConflict]"));

        // A fault keeps the Run active; its reason reaches the log even though no Run ended.
        var faulted = running with { WorkerSnapshot = worker with {
            WorkerState = WorkerState.Faulted, WorkerReason = new StructuredReason("StopTimeout", "Stop 未确认。 ")
        } };
        Expect(faulted, "Faulted 应带原因写成错误", (LogLevel.Info, "[to=Connected]"),
            (LogLevel.Error, "Worker 状态变化 [from=Ready] [to=Faulted] [code=StopTimeout] [message=Stop 未确认。]"));

        // A replacement Worker has no previous state to come from.
        Expect(idle with { WorkerSnapshot = idle.WorkerSnapshot! with { WorkerInstanceId = Guid.NewGuid() } },
            "新 Worker 不应沿用旧状态", (LogLevel.Info, "Worker 状态变化 [to=Ready]"));
    }

    private static void VerifyRunResultLog(string testDirectory)
    {
        using var logger = new AppLogger(Path.Combine(testDirectory, "run-result-log"));
        var written = new List<LogEntry>();
        logger.EntryWritten += (_, entry) => written.Add(entry);
        var log = new RunResultLog(logger);
        var worker = CreateNotificationSnapshot(RunState.Running).WorkerSnapshot!;
        var started = DateTime.UtcNow.AddSeconds(-98);
        PlanItemSnapshot Item(string label, PlanItemState state, DateTime? startedAt = null) => new(
            Guid.NewGuid(), label, label, $"{label}Entry", ProtocolJson.ToElement(new { }),
            ProtocolJson.ToElement(new { }), state, startedAt, null, null, null, null);
        var first = Item("第一项", PlanItemState.Running, started);
        var second = Item("第二项", PlanItemState.Pending);
        var third = Item("第三项", PlanItemState.Pending);
        var running = worker.ActiveRun! with { StartedAtUtc = started, Items = [first, second, third] };
        var active = worker with { ActiveRun = running };

        log.Observe(active);
        log.Observe(active);
        Require(written.Count == 1 && written[0].Level == LogLevel.Info
            && written[0].Message == "→ 任务开始 [task=第一项] [kind=MaaTask] [entry=第一项Entry] [index=1/3]",
            $"重复 Snapshot 不应重复写任务开始：{string.Join(" | ", written)}");

        // A merged change: the second item failed with no Starting or Running snapshot ever seen for it.
        var reason = new StructuredReason("MaaTaskFailed", "MaaFramework task 终态为 Failed。 ");
        var result = ProtocolJson.ToElement(new { maaJobStatus = "Failed" });
        var ended = started.AddSeconds(98);
        var failedRun = running with {
            State = RunState.Failed, EndedAtUtc = ended, Error = reason, Result = result, Items = [
                first with { State = PlanItemState.Succeeded, EndedAtUtc = started.AddSeconds(8) },
                second with {
                    State = PlanItemState.Failed, StartedAtUtc = started.AddSeconds(8), EndedAtUtc = ended,
                    Error = reason, Result = result
                },
                third with { State = PlanItemState.Cancelled, EndedAtUtc = ended, Reason = "prior_item_failed" }
            ]
        };
        var terminal = worker with { RunState = RunState.Idle, ActiveRun = null, LastRun = failedRun };
        written.Clear();
        log.Observe(terminal);
        log.Observe(terminal);
        log.Observe(active);
        Require(written.Count == 4 && written[0].Message.StartsWith("→ 任务结束 [task=第一项] [state=Succeeded]")
            && written[1].Level == LogLevel.Error && written[1].Message.StartsWith(
                "→ 任务结束 [task=第二项] [state=Failed] [cost=90.0s] [code=MaaTaskFailed] "
                + "[message=MaaFramework task 终态为 Failed。] [result={\"maaJobStatus\":\"Failed\"}]")
            && written[2].Level == LogLevel.Info
            && written[2].Message == "→ 任务未执行 [task=第三项] [state=Cancelled] [reason=prior_item_failed]"
            && written[3].Level == LogLevel.Error && written[3].Message.Contains("Run 结束 [state=Failed]")
            && written[3].Message.Contains("[failedTask=第二项] [code=MaaTaskFailed]")
            && written[3].Message.Contains("[items=Succeeded:1,Failed:1,Cancelled:1]"),
            $"失败 Run 的日志不符，且迟到的旧 Snapshot 不应再写：{string.Join(" | ", written)}");

        // After a GUI restart or a reconnect, a Run that already ended is still written, once.
        written.Clear();
        var reconnected = new RunResultLog(logger);
        reconnected.Observe(terminal);
        reconnected.Observe(terminal);
        Require(written.Count(entry => entry.Message.StartsWith("Run 结束")) == 1 && written.Count == 4,
            "重连后应补写已结束的 Run，且只写一次。");

        // The plan is written whole, its options as the Run will use them, and long options cut with their length.
        written.Clear();
        var plan = running.Plan;
        var longOption = ProtocolJson.ToElement(new { text = new string('x', 3000) });
        RunResultLog.WritePlan(logger, new ProjectModel.RunStartAttempt(
            running.RunId, plan with { Items = [
                plan.Items[0] with { ResolvedOptions = ProtocolJson.ToElement(new { server = "公测1006" }) },
                plan.Items[0] with { ResolvedOptions = longOption, Kind = PlanItemKind.Pretask }
            ] }, "digest"), "配置 1");
        Require(written.Count == 3 && written[0].Message.StartsWith($"Run 计划 [configuration=配置 1] "
                + $"[runId={running.RunId}] [planDigest=digest] [items=2]")
            && written[1].Message == "→ 计划项 [index=1/2] [task=日常任务] [name=Task] [kind=MaaTask] [entry=Entry] "
                + "[options={\"server\":\"公测1006\"}]"
            && written[2].Message.Contains("[kind=Pretask]") && written[2].Message.EndsWith("…（共 3011 字符）]"),
            $"Run 计划日志不符：{string.Join(" | ", written)}");

        // A stopped Run is an expected end: nothing is written as an error.
        written.Clear();
        var cancelled = running with {
            RunId = Guid.NewGuid(), State = RunState.Cancelled, EndedAtUtc = ended, Items = [
                Item("已停止", PlanItemState.Cancelled, started) with { EndedAtUtc = ended, Reason = "user_requested" }
            ]
        };
        log.Observe(worker with { RunState = RunState.Idle, ActiveRun = null, LastRun = cancelled });
        Require(written.Count == 2 && written.All(entry => entry.Level == LogLevel.Info)
            && written[0].Message.Contains("[state=Cancelled] [reason=user_requested]"),
            $"手动停止不应写成错误：{string.Join(" | ", written)}");
    }

    private static void VerifyTerminalNotifications(AppLogger logger, string directory)
    {
        var root = CreateProjectFixture(directory);
        TwoConfigurations()(root);
        var probe = new PresentationProbe();
        var sample = CreateNotificationSnapshot(RunState.Running);
        var active = sample.WorkerSnapshot!.ActiveRun!;
        var success = FinishNotificationRun(sample, RunState.Succeeded).WorkerSnapshot!.LastRun!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        WithFakeWorker(logger, Path.Combine(directory, "worker"), (worker, record, name) => {
            WithRuntimeControlWindow(logger, directory, window => {
                window.Hide();
                long revision = 1;
                var pipe = OnPool(() => WorkerCoordinatorSelfTest.OpenConnectionAsync(name, record, 0, token,
                    lastRun: success with { RunId = Guid.NewGuid() }));
                void Publish(RunSnapshot? running = null, RunSnapshot? last = null, WorkerState state = WorkerState.Ready)
                {
                    var frame = WorkerCoordinatorSelfTest.CreateSnapshot(record, 0, running) with {
                        StateRevision = ++revision, WorkerState = state, LastRun = last
                    };
                    Task.Run(() => pipe.WriteAsync(StateEvent(frame), token)).GetAwaiter().GetResult();
                    AwaitWorker(worker, v => v.WorkerSnapshot?.StateRevision == revision, "窗口应收到新的快照。");
                    PumpOnboarding(20);
                }
                try {
                    AwaitWorker(worker, v => v.Fresh, "应完成首次同步。");
                    Publish(active);
                    Require(probe.Balloons.Count == 0, "启动时已有的历史终态和活动 Run 均不应提醒。");
                    var project = ProjectOf(window);
                    project.ActivateConfiguration(project.Configurations.Single(c => c.Name == "周常").Id);
                    Publish(last: success);
                    Publish(last: success);
                    Require(probe.Balloons is [{ Title: "任务已完成", Message: "所有任务已执行完成。", Failed: false }],
                        "没有持久归属的 Run 完成时应省略配置名，只提醒一次。");
                    probe.Balloons.Clear();
                    foreach (var (result, reconnect) in new[] {
                        (RunState.Failed, false), (RunState.Cancelled, false), (RunState.Failed, true)
                    }) {
                        var fixture = CreateNotificationSnapshot(RunState.Running);
                        var run = fixture.WorkerSnapshot!.ActiveRun!;
                        var terminal = FinishNotificationRun(fixture, result).WorkerSnapshot!.LastRun!;
                        ClaimRun(window, run.RunId);
                        Publish(run);
                        if (result == RunState.Cancelled) Publish(run with { State = RunState.Stopping });
                        if (reconnect) {
                            terminal = terminal with { Items = [] };
                            pipe.DisposeAsync().AsTask().GetAwaiter().GetResult();
                            AwaitWorker(worker, v => !v.Fresh, "断线应使快照失效。");
                            PumpOnboarding(20);
                            Require(probe.Balloons.Count == 1, "停止和断线均不得多发提醒。");
                            pipe = OnPool(() => WorkerCoordinatorSelfTest.OpenConnectionAsync(name, record, 0, token,
                                lastRun: terminal, stateRevision: ++revision));
                        }
                        Publish(last: terminal);
                        Publish(last: terminal);
                    }
                    Require(probe.Balloons is [
                        { Title: "「周常」运行失败", Failed: true, Message: "失败任务：日常任务。打开 Bunshin 查看运行动态。" },
                        { Title: "「周常」运行失败", Failed: true, Message: "任务运行失败。打开 Bunshin 查看运行动态。" }],
                        "失败项取计划标签，缺少失败项使用后备文案，各提醒一次。");
                    foreach (var status in new[] { RunState.Running, RunState.Stopping }) {
                        probe.Balloons.Clear();
                        var run = active with { RunId = Guid.NewGuid(), State = status };
                        Publish(run);
                        Publish(run, state: WorkerState.Faulted);
                        Publish(run, state: WorkerState.Faulted);
                        Publish(run with { RunId = Guid.NewGuid() }, state: WorkerState.Faulted);
                        Require(probe.Balloons is [{ Title: "任务未能确认结束", Failed: true,
                            Message: "任务可能仍在运行。打开 Bunshin 结束桌面分身以恢复。" }],
                            $"{status} 期间故障应恰好提醒一次，接管时已经 Faulted 的 Run 不补发。");
                    }
                } finally {
                    pipe.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }, coordinator: worker, presentation: probe.Presentation);
        }, () => true);
    }

    private const string EnvironmentEntry = "logs/child-session-environment.txt";

    private static void VerifyDiagnosticPackage(AppLogger logger, string testDirectory)
    {
        var root = Path.Combine(testDirectory, "diagnostics");
        var application = Path.Combine(root, "application");
        var actualLogs = Path.Combine(root, "fallback-logs");
        var now = new DateTime(2026, 11, 7, 12, 0, 0);
        var exporter = new DiagnosticPackageExporter(logger);
        Directory.CreateDirectory(actualLogs);
        string Create(string relative, string? text = null, int ageMinutes = 0, string? under = null) => WriteFixture(
            under ?? application, relative, System.Text.Encoding.UTF8.GetBytes(text ?? relative), ageMinutes);

        Create("Bunshin-recent.log", "actual log", under: actualLogs);
        Create("logs/Bunshin-wrong.log", "wrong directory");
        var first = exporter.Export(application, actualLogs, "MaaNOP", "2.4.0", now);
        var entries = VolumeEntries(first.FirstVolume);
        Require(entries.Contains("logs/Bunshin-recent.log") && !entries.Contains("logs/Bunshin-wrong.log"),
            "诊断包必须使用实际日志目录。");
        Require(!entries.Contains("diagnostics.json"), "诊断包不再生成清单。");
        Require(first.Volumes == 1 && first.Files == entries.Length, "导出结果应如实报告卷数和文件数。");
        Require(Path.GetFileName(first.FirstVolume)
            .StartsWith("MaaNOP-logs-2.4.0-20261107-120000", StringComparison.Ordinal),
            "目录应带项目、版本和时间，便于反馈时识别。");

        string[] included = [
            Create("logs/Worker.bootstrap.log"),
            Create("logs/updater.log"), Create("debug/maafw.log"), Create("config/configurations.json"),
            Create("config/maa-save-on-error.txt"), Create("debug/on_error/new.png", ageMinutes: 1),
            Create("debug/on_error/old.png", ageMinutes: 90), Create("debug/vision/draw.jpg"),
            Create("debug/screencap/frame.jpg"), Create("debug/maafw.bak.2026.09.21-09.35.00.123.log")
        ];
        string[] excluded = [
            Create("config/other.json"), Create("config/clear-on-startup.txt"), Create("cache/foo"),
            Create("state/foo"), Create("resource/foo"), Create("interface.json"), Create("debug/screenshot.png"),
            Create("debug/other.log"),
            Create("debug/maafw.bak.notes.log"), Create("debug/vision/not-a-draw.png"),
            Create("debug/on_error/not-an-error.jpg"), Create("debug/unknown/task.png"), Create("debug/crash.dmp")
        ];
        var relative = (string path) => MaaDebugImages.RelativePath(application, path);
        var complete = exporter.Export(application, actualLogs, "MaaNOP", null, now.AddSeconds(1));
        entries = VolumeEntries(complete.FirstVolume);
        foreach (var path in included) {
            Require(entries.Contains(relative(path)), $"诊断包应包含：{relative(path)}");
        }
        Require(entries[0] == "logs/Worker.bootstrap.log" && entries[1] == EnvironmentEntry,
            "启动失败日志和环境快照应排在第一卷最前面。");
        foreach (var path in excluded) {
            Require(!entries.Contains(relative(path)), $"诊断包不应包含：{relative(path)}");
        }
        using (var archive = ZipFile.OpenRead(complete.FirstVolume)) {
            using var snapshot = new StreamReader(archive.GetEntry(EnvironmentEntry)!.Open());
            var keys = snapshot.ReadToEnd().Split('\n').Select(line => line.Split('=', 2)[0]).ToHashSet();
            Require(keys.Contains("ServiceDll") && keys.Contains("TermService"), "环境快照应包含服务 DLL 和服务状态。");
            using var reader = new StreamReader(archive.GetEntry("debug/on_error/new.png")!.Open());
            Require(reader.ReadToEnd() == "debug/on_error/new.png", "诊断图片必须按原始内容导出。");
            Require(archive.GetEntry("debug/on_error/new.png")!.CompressedLength
                == archive.GetEntry("debug/on_error/new.png")!.Length, "图片已压缩过，不应再压缩一次。");
        }

        VerifyDiagnosticVolumes(exporter, Path.Combine(root, "volumes"), now);
        VerifyDiagnosticBudgets(exporter, Path.Combine(root, "budgets"), now);
        VerifyDiagnosticMasking(exporter, Path.Combine(root, "masking"), now);
        VerifyDiagnosticRetention(exporter, Path.Combine(root, "retention"), now);
        VerifyDiagnosticFailures(exporter, Path.Combine(root, "failures"), now);

        // A live writer stays open and can append after export; no logger shutdown is needed.
        using (var liveLog = new FileStream(Path.Combine(actualLogs, "Bunshin-recent.log"), FileMode.Append,
                   FileAccess.Write, FileShare.ReadWrite)) {
            exporter.Export(application, actualLogs, "MaaNOP", null, now.AddSeconds(2));
            liveLog.WriteByte(10);
        }
        foreach (var name in new[] { "debug/maafw.log", "debug/vision/draw.jpg" }) {
            using var locked = new FileStream(Path.Combine(application, name), FileMode.Open, FileAccess.ReadWrite,
                FileShare.None);
            var result = exporter.Export(application, actualLogs, "MaaNOP", null, now.AddSeconds(3));
            entries = VolumeEntries(result.FirstVolume);
            Require(result.Skipped == 1 && !entries.Contains(name) && entries.Contains("logs/updater.log"),
                "无法读取的文件应跳过并计数，其余文件照常导出。");
        }
    }

    private static string WriteFixture(string root, string relative, byte[] content, int ageMinutes = 0)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-ageMinutes));
        return path;
    }

    private static string[] VolumeEntries(string volume)
    {
        using var archive = ZipFile.OpenRead(volume);
        return archive.Entries.Select(entry => entry.FullName).ToArray();
    }

    private static string[] ExportVolumes(string firstVolume) =>
        Directory.GetFiles(Path.GetDirectoryName(firstVolume)!, "*.zip").Order(StringComparer.Ordinal).ToArray();

    // Volumes open alone; failures retain newest-first order even when earlier logs fill the first volume.
    private static void VerifyDiagnosticVolumes(DiagnosticPackageExporter exporter, string root, DateTime now)
    {
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "Bunshin-current.log"), "current log");
        var random = new Random(1);
        void Image(string relative, int minutes)
        {
            var bytes = new byte[3000];
            random.NextBytes(bytes);
            WriteFixture(root, relative, bytes, minutes);
        }
        for (var minutes = 1; minutes <= 6; minutes++) {
            Image($"debug/on_error/error-{minutes}.png", minutes);
            Image($"debug/vision/draw-{minutes}.jpg", minutes);
        }
        var limits = new DiagnosticExportLimits(VolumeBytes: 10_000);
        var result = exporter.Export(root, logs, null, null, now, limits);
        var volumes = ExportVolumes(result.FirstVolume);
        Require(result.Volumes == volumes.Length && volumes.Length > 1, "超过单卷上限时应分卷。");
        Require(volumes[0] == result.FirstVolume, "定位的应是第一卷。");
        Require(volumes.All(volume => new FileInfo(volume).Length <= limits.VolumeBytes), "每卷都不能超过上限。");
        var all = volumes.SelectMany(VolumeEntries).ToArray();
        Require(all.Length == 14 && all.Distinct().Count() == 14, "所有文件都应进入分卷，且不能重复。");
        Require(all[1] == "logs/Bunshin-current.log", "当前日志应排在失败截图之前。");
        Require(all.Where(entry => entry.Contains("on_error")).SequenceEqual(
            Enumerable.Range(1, 6).Select(index => $"debug/on_error/error-{index}.png")),
            "失败截图应跨卷保持从新到旧的顺序。");
        var order = all.ToList();
        Require(order.FindLastIndex(entry => entry.Contains("on_error"))
            < order.FindIndex(entry => entry.Contains("vision")), "失败截图应排在标注图之前。");

        var oversized = Path.Combine(root, "debug", "on_error", "oversized.png");
        var bytes = new byte[30_000];
        random.NextBytes(bytes);
        File.WriteAllBytes(oversized, bytes);
        result = exporter.Export(root, logs, null, null, now.AddSeconds(1), limits);
        var oversizedEntries = ExportVolumes(result.FirstVolume).Select(VolumeEntries)
            .Single(entries => entries.Contains("debug/on_error/oversized.png"));
        Require(oversizedEntries.Length == 1,
            "超过单卷上限的文件也要导出，独占一卷。");

        // Poorly compressible text must not overflow a shared volume because of a guessed compression ratio.
        var textRoot = Path.Combine(root, "text-volumes");
        var textLogs = Path.Combine(textRoot, "logs");
        var textBytes = new byte[5250];
        for (var index = 0; index < 3; index++) {
            random.NextBytes(textBytes);
            WriteFixture(textRoot, $"logs/Bunshin-{index}.log",
                System.Text.Encoding.UTF8.GetBytes(Convert.ToBase64String(textBytes)), index);
        }
        WriteFixture(textRoot, "debug/on_error/latest.png", new byte[3000], 0);
        result = exporter.Export(textRoot, textLogs, null, null, now, limits);
        volumes = ExportVolumes(result.FirstVolume);
        Require(volumes.All(volume => new FileInfo(volume).Length <= limits.VolumeBytes),
            "低压缩率文本也不能使多文件分卷超过上限。");
        all = volumes.SelectMany(VolumeEntries).ToArray();
        Require(all.SequenceEqual(Enumerable.Range(0, 3).Select(index => $"logs/Bunshin-{index}.log")
            .Prepend(EnvironmentEntry).Append("debug/on_error/latest.png")), "日志占满首卷时，失败截图仍应完整导出并保持顺序。");

        // Even a highly compressible oversized source stays alone, rather than sharing its smaller output volume.
        WriteFixture(textRoot, "logs/Bunshin-large.log", new byte[30_000], 10);
        result = exporter.Export(textRoot, textLogs, null, null, now.AddSeconds(1), limits);
        Require(ExportVolumes(result.FirstVolume).Select(VolumeEntries)
            .Single(entries => entries.Contains("logs/Bunshin-large.log")).Length == 1,
            "原始大小超限的文本即使压缩后很小，也应独占一卷。");
    }

    private static void VerifyDiagnosticBudgets(DiagnosticPackageExporter exporter, string root, DateTime now)
    {
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        void Write(string relative, int minutes) => WriteFixture(root, relative, new byte[100], minutes);
        Write("debug/maafw.log", 0);
        for (var minutes = 1; minutes <= 4; minutes++) {
            Write($"debug/maafw.bak.2026.09.0{minutes}-09.35.00.1.log", minutes);
            Write($"debug/vision/draw-{minutes}.jpg", minutes);
            Write($"debug/on_error/error-{minutes}.png", minutes);
        }
        var result = exporter.Export(root, logs, null, null, now,
            new DiagnosticExportLimits(FrameworkLogBytes: 300, DrawImageBytes: 200));
        var entries = ExportVolumes(result.FirstVolume).SelectMany(VolumeEntries).ToArray();
        Require(entries.Count(entry => entry.Contains("maafw.bak")) == 2
            && entries.Contains("debug/maafw.bak.2026.09.01-09.35.00.1.log")
            && entries.Contains("debug/maafw.bak.2026.09.02-09.35.00.1.log"), "框架日志应从新到旧取，不超过预算。");
        Require(entries.Count(entry => entry.Contains("/vision/")) == 2 && entries.Contains("debug/vision/draw-1.jpg")
            && entries.Contains("debug/vision/draw-2.jpg"), "标注图应从新到旧取，不超过预算。");
        Require(entries.Count(entry => entry.Contains("/on_error/")) == 4, "失败截图不受标注图预算限制。");
    }

    // Native logs do not pass through AppLogger, so the export is the last chance to keep the account name out.
    private static void VerifyDiagnosticMasking(DiagnosticPackageExporter exporter, string root, DateTime now)
    {
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var path = Path.Combine(root, "debug", "maafw.log");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"Working {AppLogger.UserProfile}\\game\nnext line\n");
        var result = exporter.Export(root, logs, null, null, now);
        using var archive = ZipFile.OpenRead(result.FirstVolume);
        using var reader = new StreamReader(archive.GetEntry("debug/maafw.log")!.Open());
        var text = reader.ReadToEnd();
        Require(text.Contains("%USERPROFILE%\\game") && text.Contains("next line")
            && !text.Contains(AppLogger.UserProfile, StringComparison.OrdinalIgnoreCase), "文本日志应掩码用户目录。");
    }

    private static void VerifyDiagnosticRetention(DiagnosticPackageExporter exporter, string root, DateTime now)
    {
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var unrelated = Path.Combine(root, "debug", "exports", "keep-me");
        Directory.CreateDirectory(unrelated);
        var results = Enumerable.Range(0, 12)
            .Select(index => exporter.Export(root, logs, null, null, now.AddMinutes(index))).ToArray();
        var kept = Directory.GetDirectories(Path.Combine(root, "debug", "exports")).Except([unrelated]).ToArray();
        Require(kept.Length == 10, $"应保留最近 10 次导出：{kept.Length}");
        Require(results.TakeLast(10).All(result => File.Exists(result.FirstVolume))
            && results.Take(2).All(result => !File.Exists(result.FirstVolume)), "清理的应是最旧的导出。");
        Require(Directory.Exists(unrelated), "不是导出目录的文件夹不得删除。");
    }

    private static void VerifyDiagnosticFailures(DiagnosticPackageExporter exporter, string root, DateTime now)
    {
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(Path.Combine(root, "debug"));
        // A file where the exports directory belongs makes the export itself impossible.
        File.WriteAllText(Path.Combine(root, "debug", "exports"), "blocks the exports directory");
        Require(Throws<IOException>(() => exporter.Export(root, logs, null, null, now)), "无法创建导出目录时必须报告失败。");
        File.Delete(Path.Combine(root, "debug", "exports"));

        // The second export of the same second replaces the first, and an open target must not lose earlier work.
        var result = exporter.Export(root, logs, null, null, now);
        var retry = exporter.Export(root, logs, null, null, now);
        Require(retry.FirstVolume == result.FirstVolume && File.Exists(retry.FirstVolume), "重复导出应得到完整结果。");
        var finished = retry.FirstVolume;
        using var locked = new FileStream(finished, FileMode.Open, FileAccess.Read, FileShare.Read);
        Require(Throws<IOException>(() => exporter.Export(root, logs, null, null, now)) && File.Exists(finished),
            "目标被占用时必须报告失败，且不能损坏已有的包。");
    }
    private static void VerifyDiagnosticSettings(AppLogger logger, string testDirectory)
    {
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "diagnostic-settings"), (window, directory) => {
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            ClickOnboarding(window, "SettingsNavigationItem");
            var settingsView = (Views.SettingsView)window.FindName("SettingsView");
            var settings = ConfigurationDescendants(settingsView).OfType<ScrollViewer>().First();
            var button = SettingsButtonFor(window, "diagnostics.export");
            var action = SettingsActionFor(window, "diagnostics.export");
            CaptureSettings("top");
            foreach (var id in new[] {
                "framework-save-on-error", "framework-save-draw", "framework-debug-mode"
            }) {
                var toggle = SettingsVisualDescendants(settingsView).OfType<Wpf.Ui.Controls.ToggleSwitch>()
                    .Single(control => System.Windows.Automation.AutomationProperties.GetAutomationId(control) == id);
                toggle.BringIntoView();
                PumpOnboarding();
                AssertVisible(toggle);
            }
            CaptureSettings("framework");
            button.BringIntoView();
            PumpOnboarding();
            AssertVisible(button);
            string? revealed = null;
            Action<string> reveal = file => revealed = file;
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var method = typeof(Views.MainWindow).GetMethod("ExportDiagnosticsAsync", flags)!;
            var clear = SettingsActionFor(window, "diagnostics.clear");
            clear.Status = "";
            var task = (Task)method.Invoke(window, [reveal])!;
            if (button.IsEnabled || string.IsNullOrEmpty(action.Status)) {
                throw new InvalidOperationException("导出在后台执行期间须禁用按钮并显示状态。");
            }
            // A clean during a multi-volume export would delete the finished volumes of a package reported as complete.
            Require(!clear.IsEnabled, "导出期间不能开始清理。");
            void Await(Task pending)
            {
                PumpUntil(() => pending.IsCompleted, "后台任务应完成，Dispatcher 可继续处理消息。");
                pending.GetAwaiter().GetResult();
            }
            Await(task);
            Require(button.IsEnabled && clear.IsEnabled, "导出完成后应恢复按钮。");
            PumpUntil(() => !string.IsNullOrEmpty(clear.Status), "导出后应刷新可清理的大小。");
            Require(revealed is not null && revealed.StartsWith(
                Path.Combine(directory, "debug", "exports"), StringComparison.OrdinalIgnoreCase),
                "一键导出应写到 debug\\exports，并定位到第一卷。");
            using (var archive = ZipFile.OpenRead(revealed!)) {
                Require(archive.Entries.Count > 0, "Settings 导出结果必须是有效诊断 ZIP。");
            }

            var clearMethod = typeof(Views.MainWindow).GetMethod("ClearDebugFilesAsync", flags)!;
            // Whether to clear during a Run is the user's decision.
            var coordinator = typeof(Views.MainWindow).GetField("_workerCoordinator", flags)!.GetValue(window)!;
            var coordinatorSnapshot = coordinator.GetType().GetProperty("Snapshot", flags)!;
            var observed = coordinatorSnapshot.GetValue(coordinator);
            coordinatorSnapshot.SetValue(coordinator, CreateNotificationSnapshot(RunState.Running));
            var clearing = (Task)clearMethod.Invoke(window, [])!;
            Require(!action.IsEnabled, "清理期间不能开始导出。");
            Await(clearing);
            coordinatorSnapshot.SetValue(coordinator, observed);
            Require(!File.Exists(revealed) && clear.IsEnabled && action.IsEnabled,
                "任务运行中点击也应直接清理文件并恢复按钮。");
            var updateAction = SettingsActionFor(window, "update.check");
            updateAction.Status = string.Join("\n", Enumerable.Repeat("更新检查失败，请稍后重试。", 12));
            PumpOnboarding();
            settings.ScrollToEnd();
            PumpOnboarding();
            if (settings.ScrollableHeight <= 0 || settings.VerticalOffset <= 0) {
                throw new InvalidOperationException("最小窗口中较长的 Settings 状态必须可以向下滚动。");
            }
            AssertVisible(SettingsButtonFor(window, "support.openAfdian"));
            var replay = SettingsButtonFor(window, "onboarding.replay");
            replay.BringIntoView();
            PumpOnboarding();
            AssertVisible(replay);
            settings.ScrollToEnd();
            PumpOnboarding();
            if (settings.ExtentWidth > settings.ViewportWidth + 1) {
                throw new InvalidOperationException("最小窗口的 Settings 不能横向溢出。");
            }
            CaptureSettings("bottom");

            void AssertVisible(FrameworkElement element)
            {
                var bounds = element.TransformToAncestor(settings).TransformBounds(new Rect(element.RenderSize));
                if (bounds.Top < -PixelTolerance || bounds.Bottom > settings.ActualHeight + PixelTolerance
                    || bounds.Left < -PixelTolerance || bounds.Right > settings.ActualWidth + PixelTolerance) {
                    throw new InvalidOperationException("最小窗口中滚动后的 Settings 按钮必须完整可见。");
                }
            }

            void CaptureSettings(string suffix)
            {
                var output = Environment.GetEnvironmentVariable("BUNSHIN_SUPPORT_QA_DIR");
                if (string.IsNullOrWhiteSpace(output)) {
                    return;
                }
                Directory.CreateDirectory(output);
                SaveScreenshot(window, Path.Combine(output, $"settings-{suffix}.png"));
            }
        });
    }

    // Renders the whole window, overlays included, for the optional visual QA captures.
    private static void SaveScreenshot(Views.MainWindow window, string path)
    {
        RenderScreenshot((FrameworkElement)window.FindName("WindowOverlayRoot"), path);
    }

    private static void RenderScreenshot(FrameworkElement root, string path)
    {
        var bitmap = new RenderTargetBitmap(
            (int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static WorkerCoordinatorSnapshot CreateNotificationSnapshot(RunState state)
    {
        var now = DateTime.UtcNow;
        var project = new ProjectProvenance("MaaNOP", "2.4.0", 2, "fixture");
        var item = new RunPlanItem(Guid.NewGuid(), "Task", "日常任务", "Entry",
            ProtocolJson.ToElement(new { }), ProtocolJson.ToElement(new { }));
        var plan = new RunPlan(1, now, project, "fixture", ProtocolJson.ToElement(new { }), [item]);
        var run = new RunSnapshot(Guid.NewGuid(), "fixture", state, now, now, null, null,
            item.PlanItemId, 0, plan, [], null, null);
        var check = new DependencyCheck(true, null, null);
        var dependencies = new DependencyStatus(now, "fixture", "fixture", check, check, check);
        var snapshot = new WorkerSnapshot(1, now, 1, Guid.NewGuid(), 1, 1, "1.7.1", 2, "fixture", project,
            WorkerState.Ready, null, dependencies, state, run, null, 0, 0);
        return new WorkerCoordinatorSnapshot(WorkerObservation.Connected, true, snapshot, "fixture");
    }

    private static WorkerCoordinatorSnapshot FinishNotificationRun(WorkerCoordinatorSnapshot active, RunState state)
    {
        var snapshot = active.WorkerSnapshot!;
        var run = snapshot.ActiveRun!;
        var item = run.Plan.Items[0];
        var itemState = state == RunState.Failed ? PlanItemState.Failed : PlanItemState.Succeeded;
        var terminal = run with {
            State = state, EndedAtUtc = DateTime.UtcNow, CurrentPlanItemId = null, CurrentPlanItemIndex = null,
            Items = [new PlanItemSnapshot(item.PlanItemId, item.TaskName, "ignored snapshot label", item.Entry,
                item.ResolvedOptions, item.PipelineOverride, itemState, run.StartedAtUtc, DateTime.UtcNow,
                null, null, null)]
        };
        return active with {
            WorkerSnapshot = snapshot with { RunState = RunState.Idle, ActiveRun = null, LastRun = terminal }
        };
    }
}
