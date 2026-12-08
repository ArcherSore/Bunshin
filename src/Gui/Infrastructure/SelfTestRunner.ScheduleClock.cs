using System.Windows.Threading;
using Gui.Models;
using Gui.Views;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    internal sealed class ScheduleTestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 15, 23, 59, 42, TimeSpan.Zero);
        private readonly Dictionary<ScheduleTimer, DateTimeOffset> _deadlines = [];
        internal int PendingTimers
        {
            get { lock (_deadlines) { return _deadlines.Count; } }
        }
        internal TimeSpan? NextTimerDelay
        {
            get { lock (_deadlines) { return _deadlines.Count == 0 ? null : _deadlines.Values.Min() - _now; } }
        }
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
        public override DateTimeOffset GetUtcNow() { lock (_deadlines) return _now; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => GetUtcNow().UtcTicks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ScheduleTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        internal void Advance(TimeSpan by)
        {
            ScheduleTimer[] elapsed;
            lock (_deadlines) {
                _now += by;
                elapsed = _deadlines.Where(pair => pair.Value <= _now).Select(pair => pair.Key).ToArray();
                foreach (var timer in elapsed) {
                    _deadlines.Remove(timer);
                }
            }
            foreach (var timer in elapsed) {
                timer.Fire();
            }
        }

        // Advance delivers the countdown timer on the same clock used to select the opportunity.
        private sealed class ScheduleTimer(ScheduleTestClock clock, TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;

            internal void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan) {
                    throw new NotSupportedException("The schedule test clock supports one-shot timers.");
                }
                lock (clock._deadlines) {
                    if (_disposed) {
                        return false;
                    }
                    if (dueTime == Timeout.InfiniteTimeSpan) {
                        clock._deadlines.Remove(this);
                    } else {
                        clock._deadlines[this] = clock._now + dueTime;
                    }
                    return true;
                }
            }

            public void Dispose()
            {
                lock (clock._deadlines) {
                    _disposed = true;
                    clock._deadlines.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static void VerifyScheduleClock(AppLogger logger, string directory)
    {
        var clock = new ScheduleTestClock();
        var starts = new List<Guid>();
        void Open(Action<MainWindow> verify, DispatcherTimer? timer = null) =>
            WithRuntimeControlWindow(logger, directory, verify, scheduleClock: clock, scheduleTimer: timer,
                launchCommand: new(AutoStart: true), prepareEnvironment: (project, _, _) => {
                    starts.Add(PreparingConfiguration(project).Id);
                    throw new InvalidOperationException("模拟准备失败");
                });

        Guid daily = default;
        Open(window => {
            var project = ProjectOf(window);
            daily = project.ActiveConfigurationId;
            var policy = project.AddSchedulePolicy(daily, "工作日");
            project.UpdateSchedulePolicy(daily, policy with {
                Times = [new(8, 0), new(8, 1), new(8, 2), new(8, 4)]
            });
            project.AddSchedulePolicy(daily, "重叠");
            var disabled = project.AddSchedulePolicy(daily, "禁用");
            project.UpdateSchedulePolicy(daily, disabled with { Times = [new(8, 3)], Enabled = false });
            var deleted = project.AddSchedulePolicy(daily, "删除");
            project.UpdateSchedulePolicy(daily, deleted with { Times = [new(8, 3)] });
            project.DeleteSchedulePolicy(daily, deleted.Id);
        });
        clock.Advance(TimeSpan.FromMinutes(1));
        Open(window => {
            Require(!window.IsVisible && starts.SequenceEqual([daily]),
                "托盘启动到 08:00:42 时，应立即按本地星期和分钟执行一次。");
            window.ShowActivated = false;
            window.Show();
            window.Hide();
            Require(starts.Count == 1, "恢复焦点不能重复执行同一分钟的配置。");
        });
        MainWindow? closed = null;
        Open(window => {
            closed = window;
            Require(starts.Count == 1, "同一分钟正常重开不能重复处理已获准但准备失败的机会。");
            clock.Advance(TimeSpan.FromSeconds(30));
            PumpUntil(() => starts.Count == 2, "托盘中的 WPF 定时器应触发下一分钟的检查。");
            clock.Advance(TimeSpan.FromMinutes(2));
            window.CheckScheduledRunsAsync().GetAwaiter().GetResult();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Require(starts.Count == 2, "恢复后不能补跑错过的 08:02，也不能执行已禁用、删除的 08:03 策略。");
        }, new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) });
        clock.Advance(TimeSpan.FromMinutes(1));
        closed!.CheckScheduledRunsAsync().GetAwaiter().GetResult();
        closed.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        Require(starts.Count == 2, "完全退出后旧宿主的时钟和恢复信号均应失效。");
        // Use a long timer so only the window events can start these runs.
        clock.Advance(TimeSpan.FromDays(1) - TimeSpan.FromMinutes(5));
        Open(window => {
            clock.Advance(TimeSpan.FromMinutes(1));
            window.ShowActivated = false;
            window.Show();
            PumpUntil(() => starts.Count == 3, "重新可见应立即检查当前分钟。");
            clock.Advance(TimeSpan.FromMinutes(1));
            window.Activate();
            PumpUntilFocus(() => window.IsActive, "测试前提：窗口应获得前台激活。");
            PumpUntil(() => starts.Count == 4, "可见窗口获得焦点应立即检查当前分钟。");
            window.Hide();
            window.Show();
            window.Activate();
            Require(starts.Count == 4, "同一分钟的可见和激活事件不应重复启动。");
        }, new DispatcherTimer { Interval = TimeSpan.FromHours(1) });
        clock.Advance(TimeSpan.FromDays(4));
        Open(_ => Require(starts.Count == 4, "周六不应执行工作日策略。"));
    }

    private static void VerifyScheduleClockSelection(AppLogger logger, string directory)
    {
        var clock = new ScheduleTestClock();
        var preparations = new List<Guid>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WithRuntimeControlWindow(logger, directory, window => {
            var project = ProjectOf(window);
            var a = project.ActiveConfigurationId;
            var task = project.SelectedTaskNames.First();
            project.RemoveItem(Protocol.PlanItemKind.MaaTask, task);
            project.RenameConfiguration(a, "无任务");
            project.AddSchedulePolicy(a, "早班");
            var b = project.CreateConfiguration();
            project.RenameConfiguration(b, "第一班");
            project.AddItem(Protocol.PlanItemKind.MaaTask, task);
            project.AddSchedulePolicy(b, "早班");
            var c = project.CreateConfiguration();
            project.RenameConfiguration(c, "第二班");
            project.AddItem(Protocol.PlanItemKind.MaaTask, task);
            var policy = project.AddSchedulePolicy(c, "连续两分钟");
            project.UpdateSchedulePolicy(c, policy with { Times = [new(8, 0), new(8, 1)] });
            var d = project.CreateConfiguration();
            project.RenameConfiguration(d, "新启用");
            project.AddItem(Protocol.PlanItemKind.MaaTask, task);
            ShowConfiguration(window, c);
            ClickOnboarding(window, "ScheduleNavigationItem");
            var failures = new List<string>();
            var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
            void Record(object? _, LogEntry entry)
            {
                if (entry.Level == LogLevel.Info) {
                    logs.Enqueue(entry.Message);
                }
            }
            window.NotificationRequested += (_, n) => failures.Add(n.Title + " / " + n.Message);
            logger.EntryWritten += Record;
            try {
                clock.Advance(TimeSpan.FromMinutes(1));
                _ = window.CheckScheduledRunsAsync();
                PumpUntil(() => preparations.Count == 1, "首份无效配置之后应开始准备下一份。");
                Require(preparations.SequenceEqual([b]) && failures is [{ } failure] && failure.Contains("无任务")
                    && project.ActiveConfigurationId == c, "同刻应先报告 A 无效，再按配置列表顺序接纳 B。");
                Require(window.ScheduleView.IsVisible && window.Sidebar.ConfigurationList.ActiveConfigurationId == c
                    && window.Header.ScheduleStatusText.Text.EndsWith(" · 第一班"),
                    "定时页应保持可见，页头显示准备目标，侧栏保留原选择。");
                project.AddSchedulePolicy(d, "刚刚启用");
                Require(window.CheckScheduledRunsAsync().IsCompletedSuccessfully
                    && logs.Any(line => line.Contains("新启用")),
                    "等待准备时新加入的同分钟机会应立即跳过。");
                clock.Advance(TimeSpan.FromSeconds(30));
                _ = window.CheckScheduledRunsAsync();
                PumpUntil(() => logs.Any(line => line.Contains("第二班")), "相邻分钟的任务遇忙应立即跳过。");
                release.SetResult();
                PumpUntil(() => failures.Any(message => message.Contains("准备失败")), "获准后准备失败应报告原因。");
                PumpUntil(() => logs.Count(line => line.Contains("第二班")) >= 2, "获准启动后应记明同刻余项的跳过原因。");
                window.CheckScheduledRunsAsync().GetAwaiter().GetResult();
                var second = window.ActivityFor(c);
                Require(logs.Contains("启动「第一班」（早班 08:00）") && second.Count == 2
                    && second.Any(run => IsSkipped(run, "与「第一班」同时到点"))
                    && second.Any(run => IsSkipped(run, "正在运行其他任务"))
                    && ActivityOf(window, a).Contains("「无任务」未能启动：执行计划为空")
                    && window.ActivityFor(b) is [{ Heading.Status: RunLogStatus.Failed,
                        Entries: [{ Message: "「第一班」未能启动：桌面分身启动失败（准备失败）" }] }],
                    "两分钟的跳过应各有一个标题，准备失败应记入对应配置的失败段。");
                Require(window.RunningConfiguration is null && !window.Header.ScheduleStatusText.Text.Contains("第一班")
                    && preparations.SequenceEqual([b]) && failures.Count == 2
                    && logs.Count(line => line.Contains("第二班")) == 2,
                    "B 准备失败不让位给 C，两分钟分别记录 C 的跳过原因，保持无重试、无额外通知。");
            } finally {
                release.TrySetResult();
                logger.EntryWritten -= Record;
            }
        }, scheduleClock: clock, prepareEnvironment: async (project, _, _) => {
            preparations.Add(PreparingConfiguration(project).Id);
            await release.Task;
            throw new InvalidOperationException("准备失败");
        });
    }

    // Groups and configurations compete for a minute in sidebar order, the same order the schedule page predicts.
    private static void VerifyScheduleClockGroups(AppLogger logger, string directory)
    {
        foreach (var scenario in new[] { "group-first", "configuration-first", "no-members" }) {
            var root = Path.Combine(directory, scenario);
            var clock = new ScheduleTestClock();
            var preparations = new List<Guid>();
            Guid a = default, b = default, u = default, group = default;
            void Open(Action<MainWindow> verify) => WithRuntimeControlWindow(logger, root, verify, scheduleClock: clock,
                prepareEnvironment: (project, _, _) => {
                    preparations.Add(PreparingConfiguration(project).Id);
                    throw new InvalidOperationException("模拟准备失败");
                });
            Open(window => {
                var project = ProjectOf(window);
                var task = project.SelectedTaskNames.First();
                a = project.ActiveConfigurationId;
                project.RenameConfiguration(a, "甲");
                Guid Create(string name)
                {
                    var id = project.CreateConfiguration();
                    project.RenameConfiguration(id, name);
                    project.AddItem(Protocol.PlanItemKind.MaaTask, task);
                    return id;
                }
                b = Create("乙");
                u = Create("丙");
                project.ActivateConfiguration(a);
                if (scenario == "configuration-first") {
                    // 丙 belongs to the first group, so it comes before the group that is due.
                    project.RenameConfigurationGroup(project.CreateConfigurationGroup(u), "前组");
                }
                group = project.CreateConfigurationGroup(a);
                project.RenameConfigurationGroup(group, "日常组");
                project.MoveConfigurationToGroup(b, group);
                project.AddSchedulePolicy(group, "早班");
                project.AddSchedulePolicy(u, "早班");
                if (scenario == "group-first") project.AddSchedulePolicy(a, "早班");
                if (scenario == "configuration-first") project.SetParticipatesInGroupRun(a, false);
                if (scenario == "no-members") {
                    project.SetParticipatesInGroupRun(a, false);
                    project.SetParticipatesInGroupRun(b, false);
                }
            });
            clock.Advance(TimeSpan.FromMinutes(1));
            Open(window => {
                var project = ProjectOf(window);
                // The window checks the current minute as it opens.
                bool Skipped(Guid id, string reason) => window.ActivityFor(id).Any(run => IsSkipped(run, reason));
                PumpUntil(() => scenario switch {
                    "group-first" => Skipped(u, "与「日常组」同时到点"),
                    "configuration-first" => Skipped(b, "与「丙」同时到点"),
                    _ => ActivityOf(window, u).Contains("「丙」未能启动：桌面分身启动失败（模拟准备失败）")
                }, "到点的组和配置应在本分钟内处理完。");
                bool MemberSkipped(Guid id, string position, string reason) =>
                    window.ActivityFor(id) is [var run] && IsSkipped(run, reason)
                    && run.Heading.Title == $"配置组「日常组」第 {position} 项 · 定时 · 08:00 · 已跳过：{reason}";
                ClickOnboarding(window, "ScheduleNavigationItem");
                var view = (ScheduleView)window.FindName("ScheduleView");
                SchedulePreview Preview()
                {
                    view.Refresh();
                    return (SchedulePreview)typeof(ScheduleView).GetField("_preview",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(view)!;
                }
                var predicted = Preview().WinnerAt(DayOfWeek.Monday, new TimeOnly(8, 0))?.Id;
                switch (scenario) {
                    case "group-first":
                        Require(preparations.SequenceEqual([a, b]) && Skipped(a, "与「日常组」同时到点")
                            && Skipped(u, "与「日常组」同时到点"),
                            "组标题排在最前时应由组获准，依次运行成员，同刻的成员和配置记明跳过。");
                        break;
                    case "configuration-first":
                        Require(preparations.SequenceEqual([u]) && MemberSkipped(b, "1/1", "与「丙」同时到点")
                            && window.ActivityFor(a).Count == 0,
                            "组被跳过时，只有参与运行的乙应记录跳过，序号应为 1/1。");
                        break;
                    default:
                        Require(preparations.SequenceEqual([u]) && MemberSkipped(a, "1/2", "组里没有参与运行的配置")
                            && MemberSkipped(b, "2/2", "组里没有参与运行的配置")
                            && Preview().ListState(group).Outcome == ScheduleOutcome.Invalid,
                            "没有参与成员的组到点应跳过并记明原因，机会留给后面的配置，定时页预告无法运行。");
                        project.SetParticipatesInGroupRun(b, true);
                        Require(Preview().ListState(group).Outcome == ScheduleOutcome.Run,
                            "恢复参与后定时页应预告组可以运行。");
                        break;
                }
                Require(predicted == (scenario == "group-first" ? group : u), "定时页预告的获准者应与实际运行的一致。");
            });
            var count = preparations.Count;
            Open(window => {
                window.CheckScheduledRunsAsync().GetAwaiter().GetResult();
                Require(preparations.Count == count, "同一分钟重开不应重复处理组或配置的机会。");
            });
        }
    }

    private static void VerifyScheduleClockAtLogon(AppLogger logger, string directory)
    {
        foreach (var clockFirst in new[] { true, false }) {
            var host = Path.Combine(directory, clockFirst.ToString());
            var clock = new ScheduleTestClock();
            Guid day = default, boot = default;
            WithRuntimeControlWindow(logger, host, window => {
                var project = ProjectOf(window);
                day = project.ActiveConfigurationId;
                project.RenameConfiguration(day, "定时配置");
                project.AddSchedulePolicy(day, "工作日");
                var task = project.SelectedTaskNames.First();
                boot = project.CreateConfiguration();
                project.RenameConfiguration(boot, "登录配置");
                project.AddItem(Protocol.PlanItemKind.MaaTask, task);
            }, scheduleClock: clock);
            if (clockFirst) {
                clock.Advance(TimeSpan.FromMinutes(1));
            }
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var preparations = new List<Guid>();
            var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
            void Record(object? _, LogEntry entry)
            {
                if (entry.Level == LogLevel.Info) {
                    messages.Enqueue(entry.Message);
                }
            }
            logger.EntryWritten += Record;
            try {
                WithRuntimeControlWindow(logger, host, window => {
                    var failures = new List<string>();
                    window.NotificationRequested += (_, n) => failures.Add(n.Title + " / " + n.Message);
                    if (!clockFirst) {
                        PumpUntil(() => preparations.Contains(boot), "先让登录配置进入准备，再投递定时机会。");
                        clock.Advance(TimeSpan.FromMinutes(1));
                        _ = window.CheckScheduledRunsAsync();
                    }
                    int BusySkipCount() => clockFirst
                        ? messages.Count(m => m.Contains("登录配置") && m.Contains("跳过") && m.Contains("占用"))
                        : window.ActivityFor(day).Count(run => IsSkipped(run, "正在运行其他任务"));
                    PumpUntil(() => BusySkipCount() > 0, "托盘登录时遇忙的配置应记明跳过原因。");
                    Require(preparations.SequenceEqual([clockFirst ? day : boot]) && !window.IsVisible,
                        "托盘登录时先抵达的启动应占用环境。");
                    release.SetResult();
                    PumpUntil(() => failures.Any(f => f.Contains("结束模拟启动")), "获准的启动应报告准备失败。");
                    window.CheckScheduledRunsAsync().GetAwaiter().GetResult();
                    Require(BusySkipCount() == 1 && preparations.Count == 1 && failures.Count == 1
                        && (!clockFirst || window.ActivityFor(boot) is [var skip]
                            && skip.Heading.SkipReason is { } reason && reason.Contains("占用")
                            && IsSkipped(skip, reason, RunTriggerKind.Autostart)
                            && messages.Any(message => message.Contains("登录配置") && message.Contains(reason))),
                        "遇忙的机会应只记录一次跳过，不得通知失败或重试。");
                }, scheduleClock: clock, launchCommand: new(AutoStart: true, Instance: boot.ToString()),
                    prepareEnvironment: async (project, _, _) => {
                        preparations.Add(PreparingConfiguration(project).Id);
                        await release.Task;
                        throw new InvalidOperationException("结束模拟启动");
                    });
            } finally {
                release.TrySetResult();
                logger.EntryWritten -= Record;
            }
        }
    }
}
