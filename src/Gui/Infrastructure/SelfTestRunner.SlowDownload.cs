using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Gui.Views;
using Updates;
using WpfButton = System.Windows.Controls.Button;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfPasswordBox = Wpf.Ui.Controls.PasswordBox;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    private const long MiB = 1048576;

    private static WpfPasswordBox CdkBoxOf(SettingsView view) => SettingsVisualDescendants(view).OfType<WpfPasswordBox>()
        .Single(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk");

    private static void CommitCdkInput(WpfPasswordBox cdkBox, string value)
    {
        cdkBox.Password = value;
        cdkBox.RaiseEvent(new WpfKeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(cdkBox)!, 0, Key.Enter) {
            RoutedEvent = UIElement.PreviewKeyDownEvent
        });
    }

    // Runs the posted progress reports and timer callbacks queued so far, so "nothing changed" can be asserted.
    private static void DrainDispatcher() =>
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { },
            System.Windows.Threading.DispatcherPriority.Background);

    private static bool HasLogicalFocusWithin(MainWindow window, UIElement element) =>
        FocusManager.GetFocusedElement(window) is DependencyObject focused
        && (ReferenceEquals(focused, element) || element.IsAncestorOf(focused));

    private static void VerifySlowDownloadGuidance(AppLogger logger, string testDirectory)
    {
        var clock = new ScheduleTestClock();
        IProgress<EngineProgress>? reporter = null;
        var cancellations = new List<CancellationToken>();
        var prepare = new TaskCompletionSource<EnginePrepareResult>();
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "slow-download"), (window, _) => {
            var hint = Named<WpfButton>(window.UpdateDialog, "OtherChannelButton");
            var updateOverlay = Named<UIElement>(window, "UpdateOverlay");
            var settingsOverlay = Named<UIElement>(window, "SettingsOverlay");
            var view = (SettingsView)window.FindName("SettingsView");
            // The engine's speed is the attempt's running average; it stays high after the stream slows down.
            void Report(long bytes)
            {
                reporter!.Report(new EngineProgress("download", bytes, 64 * MiB, 8 * MiB));
                DrainDispatcher();
            }
            void Advance(double seconds)
            {
                clock.Advance(TimeSpan.FromSeconds(seconds));
                DrainDispatcher();
            }

            var check = SettingsActionFor(window, "update.check").ExecuteAsync();
            PumpUntil(() => check.IsCompleted, "检查应完成。");
            ClickOnboarding(window, "DownloadUpdateButton");
            PumpUntil(() => reporter is not null, "下载应开始。");

            // Connecting does not count toward the slow period.
            Report(0);
            Advance(6);
            Require(hint.Visibility != Visibility.Visible, "尚未收到数据时不应显示其他渠道。");

            // Below 1 MB/s for under 5 s stays hidden; the full 5 s shows the hint.
            Report(256 * 1024);
            Advance(4);
            Report(656 * 1024);
            Require(hint.Visibility != Visibility.Visible, "低速未满 5 秒时不应显示其他渠道。");
            Advance(1);
            PumpUntil(() => hint.IsVisible, "低于 1 MB/s 持续 5 秒应显示其他渠道。");

            // Recovered speed hides it at once.
            Advance(1);
            Report(656 * 1024 + 3 * MiB);
            Require(hint.Visibility != Visibility.Visible, "速度恢复后应立即隐藏其他渠道。");

            // A stall sends no samples; the elapsed time alone must reveal it.
            Advance(4.9);
            Require(hint.Visibility != Visibility.Visible, "停流未满 5 秒时不应显示其他渠道。");
            Advance(0.1);
            PumpUntil(() => hint.IsVisible, "停流 5 秒应显示其他渠道。");

            // Clicking it closes the dialog without stopping the download and focuses the CDK input.
            ClickOnboarding(window, "OtherChannelButton");
            var cdkBox = CdkBoxOf(view);
            PumpUntil(() => updateOverlay.Visibility != Visibility.Visible && settingsOverlay.IsVisible
                && HasLogicalFocusWithin(window, cdkBox), "点击其他渠道应关闭弹窗并定位到 CDK 输入框。");
            Require(!cancellations.Single().IsCancellationRequested && !prepare.Task.IsCompleted,
                "点击其他渠道不得停止下载。");

            // With settings already open, the dialog is reopened above it; the click focuses the CDK input instead
            // of returning to the element focused before the dialog.
            view.CloseSettingsButton.Focus();
            ClickOnboarding(window, "UpdateNavigationItem");
            PumpUntil(() => updateOverlay.IsVisible && hint.IsVisible, "设置页上方重开弹窗时仍应显示其他渠道。");
            ClickOnboarding(window, "OtherChannelButton");
            PumpUntil(() => updateOverlay.Visibility != Visibility.Visible && settingsOverlay.IsVisible
                && HasLogicalFocusWithin(window, cdkBox), "设置页已打开时点击其他渠道应定位到 CDK 输入框。");

            // Leaving the download phase hides it.
            reporter!.Report(new EngineProgress("verify", 0, 0, 0));
            DrainDispatcher();
            Require(hint.Visibility != Visibility.Visible, "离开下载阶段后不应显示其他渠道。");
            prepare.SetCanceled();
            PumpUntil(() => SettingsActionFor(window, "update.check").IsEnabled, "取消下载后应恢复空闲。");
        }, beforeLoad: directory => EditInterface(directory, root => root["mirrorchyan_rid"] = "SampleRid"),
            checkForUpdate: (_, _, _) => Task.FromResult(new EngineCheckResult("1.0.0",
                new EngineUpdate("2.0.0", "2.0 说明", "opaque-github"), UpdateSource.GitHub)),
            prepareUpdate: (_, _, _, progress, cancellation) => {
                reporter = progress;
                cancellations.Add(cancellation);
                return prepare.Task;
            },
            scheduleClock: clock);

        // Without mirrorchyan_rid there is no CDK to point to.
        var noRidClock = new ScheduleTestClock();
        IProgress<EngineProgress>? noRidReporter = null;
        var noRidPrepare = new TaskCompletionSource<EnginePrepareResult>();
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "slow-download-no-rid"), (window, _) => {
            var hint = Named<WpfButton>(window.UpdateDialog, "OtherChannelButton");
            var check = SettingsActionFor(window, "update.check").ExecuteAsync();
            PumpUntil(() => check.IsCompleted, "检查应完成。");
            ClickOnboarding(window, "DownloadUpdateButton");
            PumpUntil(() => noRidReporter is not null, "下载应开始。");
            noRidReporter!.Report(new EngineProgress("download", 1024, 64 * MiB, 1024));
            DrainDispatcher();
            noRidClock.Advance(TimeSpan.FromSeconds(10));
            DrainDispatcher();
            Require(hint.Visibility != Visibility.Visible, "没有 mirrorchyan_rid 时不应显示其他渠道。");
            noRidPrepare.SetCanceled();
            PumpUntil(() => SettingsActionFor(window, "update.check").IsEnabled, "取消下载后应恢复空闲。");
        }, checkForUpdate: (_, _, _) => Task.FromResult(new EngineCheckResult("1.0.0",
                new EngineUpdate("2.0.0", "2.0 说明", "opaque-github"), UpdateSource.GitHub)),
            prepareUpdate: (_, _, _, progress, _) => {
                noRidReporter = progress;
                return noRidPrepare.Task;
            },
            scheduleClock: noRidClock);
    }

    private sealed record PrepareCall(string Descriptor, string? Cdk, IProgress<EngineProgress> Progress,
        CancellationToken Cancellation, TaskCompletionSource<EnginePrepareResult> Result);

    private static void VerifyDownloadSourceSwitch(AppLogger logger, string testDirectory)
    {
        var clock = new ScheduleTestClock();
        var checkCdks = new List<string?>();
        var checks = new Queue<TaskCompletionSource<EngineCheckResult>>();
        var prepares = new List<PrepareCall>();
        var installs = new List<string>();
        static EngineCheckResult GitHubUpdate(string? warning = null) => new("1.0.0",
            new EngineUpdate("2.0.0", "2.0 说明", "github-2.0"), UpdateSource.GitHub, warning);

        RunOnboardingScenario(logger, Path.Combine(testDirectory, "download-source-switch"), (window, _) => {
            ClickOnboarding(window, "SettingsNavigationItem");
            var view = (SettingsView)window.FindName("SettingsView");
            var cdkBox = CdkBoxOf(view);
            var checkAction = SettingsActionFor(window, "update.check");
            var stateTitle = Named<TextBlock>(window.UpdateDialog, "StateTitle");
            var versionSummary = Named<TextBlock>(window.UpdateDialog, "VersionSummary");
            var resultMessage = Named<TextBlock>(window.UpdateDialog, "ResultMessage");
            var downloadStatus = Named<TextBlock>(window.UpdateDialog, "UpdateDownloadStatus");
            var cancelButton = Named<WpfButton>(window.UpdateDialog, "CancelDownloadButton");
            var downloadButton = Named<WpfButton>(window.UpdateDialog, "DownloadUpdateButton");
            var installButton = Named<WpfButton>(window.UpdateDialog, "InstallUpdateButton");
            var hint = Named<WpfButton>(window.UpdateDialog, "OtherChannelButton");
            TextBlock? ExpiryText() => SettingsVisualDescendants(view).OfType<TextBlock>()
                .SingleOrDefault(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk-expiry");

            TaskCompletionSource<EngineCheckResult> NextCheck()
            {
                var next = new TaskCompletionSource<EngineCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                checks.Enqueue(next);
                return next;
            }
            PrepareCall StartGitHubDownload()
            {
                var count = prepares.Count;
                NextCheck().SetResult(GitHubUpdate());
                var check = checkAction.ExecuteAsync();
                PumpUntil(() => check.IsCompleted && downloadButton.IsEnabled, "检查应完成并可下载。");
                ClickOnboarding(window, "DownloadUpdateButton");
                PumpUntil(() => prepares.Count == count + 1, "下载应开始。");
                var call = prepares[^1];
                Require(call.Descriptor == "github-2.0" && call.Cdk is null, $"未填 CDK 时应从 GitHub 下载：{call}");
                call.Progress.Report(new EngineProgress("source", 0, 0, 0, UpdateSource.GitHub, "2.0.0"));
                call.Progress.Report(new EngineProgress("download", 4 * MiB, 64 * MiB, 200 * 1024));
                PumpUntil(() => stateTitle.Text == "正在下载 2.0.0", $"GitHub 下载应在进行：{stateTitle.Text}");
                ClickOnboarding(window, "CloseUpdateButton");
                return call;
            }
            void RequireStoppedByUser(string context)
            {
                PumpUntil(() => checkAction.IsEnabled && downloadButton.Visibility == Visibility.Visible && downloadButton.IsEnabled,
                    $"{context}：取消后应恢复可下载。");
                Require(downloadStatus.Text == "已取消，可重新下载。", $"{context}：应提示已取消：{downloadStatus.Text}");
            }

            // 1. Entering a CDK during a GitHub download: the re-check waits for the old engine process to exit,
            //    late reports from it are dropped, and the Mirror酱 download starts without a manual click.
            var github = StartGitHubDownload();
            var recheck = NextCheck();
            CommitCdkInput(cdkBox, "SWITCH-CDK-1111");
            PumpUntil(() => github.Cancellation.IsCancellationRequested, "下载中填入 CDK 应停止当前 GitHub 下载。");
            DrainDispatcher();
            Require(checkCdks.Count == 1, "旧下载进程退出前不得开始重查。");
            github.Result.SetCanceled();
            PumpUntil(() => checkCdks.Count == 2, "旧下载退出后应按新 CDK 重查。");
            Require(checkCdks[1] == "SWITCH-CDK-1111" && cancelButton.Visibility == Visibility.Visible && downloadStatus.Text == "",
                $"换源重查应带新 CDK，且不提示已取消：{checkCdks[1]} / {downloadStatus.Text}");
            github.Progress.Report(new EngineProgress("download", 30 * MiB, 64 * MiB, 200 * 1024));
            DrainDispatcher();
            Require(!versionSummary.Text.Contains("30.0", StringComparison.Ordinal), $"旧下载的迟到进度应丢弃：{versionSummary.Text}");
            recheck.SetResult(new EngineCheckResult("1.0.0", new EngineUpdate("2.1.0", "2.1 说明", "mirror-2.1"),
                UpdateSource.MirrorChyan, CdkExpiresAtUtc: clock.GetUtcNow().AddDays(10)));
            PumpUntil(() => prepares.Count == 2, "重查得到 Mirror酱 下载后应自动开始下载。");
            var mirror = prepares[1];
            Require(mirror.Descriptor == "mirror-2.1" && mirror.Cdk == "SWITCH-CDK-1111",
                $"应从 Mirror酱 下载新候选：{mirror}");
            mirror.Progress.Report(new EngineProgress("source", 0, 0, 0, UpdateSource.MirrorChyan, "2.1.0"));
            mirror.Progress.Report(new EngineProgress("download", 1024, 64 * MiB, 1024));
            github.Progress.Report(new EngineProgress("source", 0, 0, 0, UpdateSource.GitHub, "2.0.0"));
            PumpUntil(() => stateTitle.Text == "正在下载 2.1.0", $"应显示 Mirror酱 下载的版本：{stateTitle.Text}");
            DrainDispatcher();
            Require(resultMessage.Text == "通过 Mirror酱 CDN 下载", $"旧下载的迟到来源应丢弃：{resultMessage.Text}");
            Require(ExpiryText() is { IsVisible: true, Text: "CDK 还有 10 天过期" }, "换源重查应写回新 CDK 的到期时间。");
            clock.Advance(TimeSpan.FromSeconds(10));
            DrainDispatcher();
            Require(hint.Visibility != Visibility.Visible, "已填 CDK 时不应显示其他渠道。");
            mirror.Result.SetResult(new EnginePrepareResult("ref-2.1", "2.1.0", "2.1 说明", UpdateSource.MirrorChyan));
            PumpUntil(() => installButton.Visibility == Visibility.Visible && installButton.IsEnabled, "Mirror酱 下载完成后应可安装。");
            DrainDispatcher();
            Require(installs.Count == 0, "换源下载完成后安装仍需手动确认。");

            // Clearing the CDK with a package waiting only saves it.
            CommitCdkInput(cdkBox, "");
            Require(checkCdks.Count == 2, "已有待安装的包时清空 CDK 只保存。");

            // 2. The re-check cannot download from Mirror酱: the GitHub download resumes and the reason is shown.
            github = StartGitHubDownload();
            recheck = NextCheck();
            CommitCdkInput(cdkBox, "BAD-CDK-2222");
            PumpUntil(() => github.Cancellation.IsCancellationRequested, "下载中填入 CDK 应停止当前下载。");
            github.Result.SetCanceled();
            PumpUntil(() => checkCdks.Count == 4, "旧下载退出后应重查。");
            recheck.SetResult(GitHubUpdate("CDK 错误，请检查输入是否正确"));
            PumpUntil(() => prepares.Count == 4, "重查拿不到 Mirror酱 下载时应继续 GitHub 下载。");
            var resumed = prepares[3];
            Require(resumed.Descriptor == "github-2.0", $"应继续同一 GitHub 包以便续传：{resumed}");
            resumed.Progress.Report(new EngineProgress("source", 0, 0, 0, UpdateSource.GitHub, "2.0.0"));
            PumpUntil(() => resultMessage.Text == "CDK 错误，请检查输入是否正确\n通过 海外渠道（GitHub）下载",
                $"继续 GitHub 下载时应提示原因：{resultMessage.Text}");
            ClickOnboarding(window, "CancelDownloadButton");
            Require(resumed.Cancellation.IsCancellationRequested, "取消下载应停止续传的下载。");
            resumed.Result.SetCanceled();
            RequireStoppedByUser("手动取消续传");
            Require(prepares.Count == 4 && checkCdks.Count == 4, "手动取消不得重查或重新下载。");

            // 3. The re-check fails: the original GitHub candidate continues.
            NextCheck().SetResult(GitHubUpdate());
            CommitCdkInput(cdkBox, "");
            PumpUntil(() => checkCdks.Count == 5 && checkAction.IsEnabled, "空闲时清空 CDK 应重查一次。");
            ClickOnboarding(window, "CloseUpdateButton");
            github = StartGitHubDownload();
            recheck = NextCheck();
            CommitCdkInput(cdkBox, "NET-CDK-3333");
            PumpUntil(() => github.Cancellation.IsCancellationRequested, "下载中填入 CDK 应停止当前下载。");
            github.Result.SetCanceled();
            PumpUntil(() => checkCdks.Count == 7, "旧下载退出后应重查。");
            recheck.SetException(new IOException("模拟网络错误"));
            PumpUntil(() => prepares.Count == 6, "重查失败时应继续原 GitHub 下载。");
            Require(prepares[5].Descriptor == "github-2.0" && resultMessage.Text.Length > 0,
                $"重查失败应保留原候选并提示原因：{prepares[5]} / {resultMessage.Text}");
            ClickOnboarding(window, "CancelDownloadButton");
            prepares[5].Result.SetCanceled();
            RequireStoppedByUser("手动取消重查失败后的下载");

            // 4. A manual cancel during the re-check ends the operation instead of resuming it.
            NextCheck().SetResult(GitHubUpdate());
            CommitCdkInput(cdkBox, "");
            PumpUntil(() => checkCdks.Count == 8 && checkAction.IsEnabled, "空闲时清空 CDK 应重查一次。");
            ClickOnboarding(window, "CloseUpdateButton");
            github = StartGitHubDownload();
            recheck = NextCheck();
            CommitCdkInput(cdkBox, "CANCEL-CDK-4444");
            PumpUntil(() => github.Cancellation.IsCancellationRequested, "下载中填入 CDK 应停止当前下载。");
            github.Result.SetCanceled();
            PumpUntil(() => checkCdks.Count == 10, "旧下载退出后应重查。");
            ClickOnboarding(window, "CancelDownloadButton");
            RequireStoppedByUser("重查中手动取消");
            Require(prepares.Count == 7, "重查中手动取消后不得继续下载。");

            // 5. Manual cancel during a GitHub download wins even if the user closes the dialog and enters a CDK
            //    before the old engine process finishes exiting: no re-check and no new download may start.
            NextCheck().SetResult(GitHubUpdate());
            CommitCdkInput(cdkBox, "");
            PumpUntil(() => checkCdks.Count == 11 && checkAction.IsEnabled, "空闲时清空 CDK 应重查一次。");
            ClickOnboarding(window, "CloseUpdateButton");
            github = StartGitHubDownload();
            var checkCountBeforeCancel = checkCdks.Count;
            var prepareCountBeforeCancel = prepares.Count;
            ClickOnboarding(window, "UpdateNavigationItem");
            ClickOnboarding(window, "CancelDownloadButton");
            Require(github.Cancellation.IsCancellationRequested, "手动取消应取消正在运行的 GitHub 下载。");
            ClickOnboarding(window, "CloseUpdateButton");
            // Keep a check result ready so a buggy source-switch revival actually runs and triggers a new download.
            NextCheck().SetResult(new EngineCheckResult("1.0.0", new EngineUpdate("2.1.0", "2.1 说明", "mirror-2.1"),
                UpdateSource.MirrorChyan));
            CommitCdkInput(cdkBox, "LATE-CDK-5555");
            github.Result.SetCanceled();
            DrainDispatcher();
            RequireStoppedByUser("手动取消后旧进程退出前填入 CDK");
            Require(checkCdks.Count == checkCountBeforeCancel && prepares.Count == prepareCountBeforeCancel,
                $"手动取消优先，旧进程退出后不得自动重查或续办下载：checks={checkCdks.Count}/{checkCountBeforeCancel} prepares={prepares.Count}/{prepareCountBeforeCancel}");
            checks.Clear();

            // 6. Entering CDK -> manual cancel -> editing CDK again before the old engine exits must still stay cancelled.
            NextCheck().SetResult(GitHubUpdate());
            CommitCdkInput(cdkBox, "");
            PumpUntil(() => checkCdks.Count == checkCountBeforeCancel + 1 && checkAction.IsEnabled, "空闲时清空 CDK 应重查一次。");
            ClickOnboarding(window, "CloseUpdateButton");
            github = StartGitHubDownload();
            var checkCountCase6 = checkCdks.Count;
            var prepareCountCase6 = prepares.Count;
            CommitCdkInput(cdkBox, "EARLY-CDK-6666");
            PumpUntil(() => github.Cancellation.IsCancellationRequested, "下载中填入 CDK 应停止当前下载。");
            ClickOnboarding(window, "UpdateNavigationItem");
            ClickOnboarding(window, "CancelDownloadButton");
            ClickOnboarding(window, "CloseUpdateButton");
            NextCheck().SetResult(new EngineCheckResult("1.0.0", new EngineUpdate("2.1.0", "2.1 说明", "mirror-2.1"),
                UpdateSource.MirrorChyan));
            CommitCdkInput(cdkBox, "LATE-CDK-7777");
            github.Result.SetCanceled();
            DrainDispatcher();
            RequireStoppedByUser("换源途中手动取消后再改 CDK");
            Require(checkCdks.Count == checkCountCase6 && prepares.Count == prepareCountCase6,
                $"换源途中手动取消后再改 CDK 仍不得自动重查或续办下载：checks={checkCdks.Count}/{checkCountCase6} prepares={prepares.Count}/{prepareCountCase6}");
            checks.Clear();
        }, beforeLoad: directory => EditInterface(directory, root => root["mirrorchyan_rid"] = "SampleRid"),
            checkForUpdate: (_, cdk, cancellation) => {
                checkCdks.Add(cdk);
                var next = checks.Dequeue();
                cancellation.Register(() => next.TrySetCanceled(cancellation));
                return next.Task;
            },
            prepareUpdate: (descriptor, _, cdk, progress, cancellation) => {
                var result = new TaskCompletionSource<EnginePrepareResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                prepares.Add(new(descriptor, cdk, progress, cancellation, result));
                return result.Task;
            },
            installUpdate: reference => {
                installs.Add(reference);
                return Task.CompletedTask;
            },
            scheduleClock: clock);
    }
}
