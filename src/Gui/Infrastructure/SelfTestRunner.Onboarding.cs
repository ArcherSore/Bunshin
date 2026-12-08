using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using Gui.ChildSession;
using ProjectModel;
using Protocol;
using Gui.Views;
using Gui.Worker;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    private static void VerifyOnboarding(AppLogger logger, string testDirectory)
    {
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "layout-stability"), (window, directory) => {
            StartAutomaticOnboarding(window);
            AssertOnboardingLayoutSettles(window);
            window.Width = 920;
            window.Height = 640;
            AssertOnboardingLayoutSettles(window);
            AssertOnboardingPlacement(window);
        });
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "auto"), (window, directory) => {
            PumpOnboarding(450);
            if (!ConfigurationDescendants((DependencyObject)window.TaskPlanEditor.FindName("PlanItemsPanel"))
                .OfType<System.Windows.Controls.TextBox>().Any()) {
                throw new InvalidOperationException("自动 Tour 尚未显示时，首次默认任务就应该已经展开参数。");
            }
            if (((UIElement)window.FindName("OnboardingOverlay")).Visibility != Visibility.Collapsed) {
                throw new InvalidOperationException("启动恢复尚未结束时不得自动展示 Tour。");
            }
            CompleteOnboardingStartup(window);
            InvokeOnboarding(window, "ReevaluateOnboarding");
            WaitForOnboardingStep(window, 1, "配置自动化任务");
            ClickOnboarding(window, "OnboardingSkip");
            if (File.ReadAllText(Path.Combine(directory, "config", "onboarding.txt")) != "1"
                || File.Exists(Path.Combine(directory, "config", "onboarding-new-user.pending"))
                || !SettingsActionFor(window, "onboarding.replay").IsEnabled) {
                throw new InvalidOperationException("自动跳过须记录完成、清理资格，并允许从设置页 replay。");
            }
        });
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "replay"), (window, directory) => {
            var path = Path.Combine(directory, "config", "configurations.json");
            var before = File.ReadAllBytes(path);
            var pendingPath = Path.Combine(directory, "config", "onboarding-new-user.pending");
            var pending = File.ReadAllBytes(pendingPath);
            var versionPath = Path.Combine(directory, "config", "onboarding.txt");
            File.WriteAllText(versionPath, "9");
            ClickOnboarding(window, "SettingsNavigationItem");
            SettingsActionFor(window, "onboarding.replay").Execute(null);
            PumpOnboarding();
            WaitForOnboardingStep(window, 1, "配置自动化任务");
            ClickOnboarding(window, "OnboardingNext");
            WaitForOnboardingStep(window, 2, "查看说明并设置参数");
            var description = ConfigurationDescendants(Named<System.Windows.Controls.Panel>(window, "PlanItemsPanel"))
                .OfType<FlowDocumentScrollViewer>().Single();
            Require(description.IsVisible, "说明步骤必须在展开的任务卡中显示说明。");
            ClickOnboarding(window, "DesktopViewButton");
            ClickOnboarding(window, "UpdateNavigationItem");
            if (((UIElement)window.FindName("UpdateOverlay")).Visibility != Visibility.Collapsed) {
                throw new InvalidOperationException("Tour 期间更新入口不能打开。");
            }
            window.Width = 920;
            window.Height = 640;
            PumpOnboarding();
            AssertOnboardingPlacement(window);
            var root = (FrameworkElement)window.FindName("WindowOverlayRoot");
            var workspace = (FrameworkElement)window.TaskPlanEditor.FindName("TaskWorkspacePanel");
            var viewport = workspace.TransformToAncestor(root).TransformBounds(new Rect(workspace.RenderSize));
            var outline = OnboardingControl<System.Windows.Shapes.Path>(window, "OnboardingOutline");
            PumpUntil(() => outline.Data.Bounds.Top >= viewport.Top - PixelTolerance
                && outline.Data.Bounds.Bottom <= viewport.Bottom + PixelTolerance,
                "超高任务卡的高亮外扩不能越过滚动视口。");
            window.Hide();
            PumpOnboarding();
            if (((UIElement)window.FindName("OnboardingOverlay")).Visibility != Visibility.Collapsed
                || File.ReadAllText(versionPath) != "9") {
                throw new InvalidOperationException("隐藏必须暂停新手指引且不能记录完成。");
            }
            window.Show();
            PumpOnboarding();
            WaitForOnboardingStep(window, 2, "查看说明并设置参数");
            ClickOnboarding(window, "OnboardingNext");
            WaitForOnboardingStep(window, 3, "启动自动化");
            Require(!window.RuntimeSidebar.IsVisible, "运行步骤应遵循用户收起运行面板的偏好。");
            ClickOnboarding(window, "OnboardingNext");
            WaitForOnboardingStep(window, 4, "观看桌面分身");
            Require(window.RuntimeSidebar.DesktopViewButton.IsVisible, "显示窗口步骤应临时展开运行面板和桌面分身区块。");
            ClickOnboarding(window, "OnboardingPrevious");
            WaitForOnboardingStep(window, 3, "启动自动化");
            Require(!window.RuntimeSidebar.IsVisible, "回到运行步骤时应恢复用户收起运行面板的偏好。");
            ClickOnboarding(window, "OnboardingNext");
            WaitForOnboardingStep(window, 4, "观看桌面分身");
            ClickOnboarding(window, "OnboardingNext");
            if (((UIElement)window.FindName("OnboardingOverlay")).Visibility != Visibility.Collapsed
                || ((UIElement)window.FindName("HomeView")).Visibility != Visibility.Visible
                || window.RuntimeSidebar.IsVisible
                || !before.SequenceEqual(File.ReadAllBytes(path)) || File.ReadAllText(versionPath) != "9"
                || !pending.SequenceEqual(File.ReadAllBytes(pendingPath))) {
                throw new InvalidOperationException("Replay 必须回到首页且保持配置、完成版本和资格不变。");
            }
            var project = ProjectPlanModule.Open(directory, path);
            project.RemoveItem(PlanItemKind.MaaTask, "RealTask");
            SetOnboardingField(window, "_projectPlan", project);
            InvokeEditor(window, "RenderTaskPlan");
            before = File.ReadAllBytes(path);
            SettingsActionFor(window, "onboarding.replay").Execute(null);
            PumpOnboarding();
            ClickOnboarding(window, "OnboardingNext");
            WaitForOnboardingStep(window, 2, "查看说明并设置参数");
            if (!OnboardingControl<TextBlock>(window, "OnboardingDescription").Text.StartsWith("添加任务后")) {
                throw new InvalidOperationException("空计划 replay 必须介绍添加后的卡片，不得插入任务。");
            }
            ClickOnboarding(window, "OnboardingSkip");
            if (!before.SequenceEqual(File.ReadAllBytes(path))) {
                throw new InvalidOperationException("空计划 replay 不得写入配置。");
            }
        }, directory => {
            var config = Path.Combine(directory, "config");
            Directory.CreateDirectory(config);
            File.WriteAllText(Path.Combine(config, "runtime-panel-collapsed.txt"), "true");
            File.WriteAllText(Path.Combine(config, "runtime-panel-sections.json"), """[{"Id":0,"Collapsed":true}]""");
        });
        VerifyOnboardingEligibility(logger, testDirectory);
    }

    private static void VerifyOnboardingEligibility(AppLogger logger, string testDirectory)
    {
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "immediate-recovery"), (window, directory) => {
            WaitForOnboardingStep(window, 1, "配置自动化任务");
        }, recoveryCompleted: true);
        foreach (var existing in new[] { "old", "corrupt", "completed", "invalid-version" }) {
            RunOnboardingScenario(logger, Path.Combine(testDirectory, existing), (window, directory) => {
                CompleteOnboardingStartup(window);
                InvokeOnboarding(window, "ReevaluateOnboarding");
                PumpOnboarding(500);
                if (((UIElement)window.FindName("OnboardingOverlay")).Visibility != Visibility.Collapsed
                    || File.Exists(Path.Combine(directory, "config", "onboarding-new-user.pending"))) {
                    throw new InvalidOperationException($"{existing} 不能自动显示 Tour 或新增首次资格。");
                }
                if (existing == "corrupt"
                    && File.ReadAllText(Path.Combine(directory, "config", "configurations.json")) != "broken") {
                    throw new InvalidOperationException("Tour 初始化不能覆盖损坏配置。");
                }
            }, directory => {
                var config = Path.Combine(directory, "config");
                Directory.CreateDirectory(config);
                if (existing == "old") {
                    _ = ProjectPlanModule.Open(directory, Path.Combine(config, "configurations.json"));
                } else if (existing == "corrupt") {
                    File.WriteAllText(Path.Combine(config, "configurations.json"), "broken");
                } else {
                    File.WriteAllText(Path.Combine(config, "onboarding.txt"), existing == "completed" ? "9" : "bad");
                }
            });
        }
        var interrupted = Path.Combine(testDirectory, "interrupted");
        RunOnboardingScenario(logger, interrupted, (window, directory) => {
            StartAutomaticOnboarding(window);
            ClickOnboarding(window, "OnboardingNext");
            WaitForOnboardingStep(window, 2, "查看说明并设置参数");
        });
        RunOnboardingScenario(logger, interrupted, (window, directory) => {
            StartAutomaticOnboarding(window);
            WaitForOnboardingStep(window, 1, "配置自动化任务");
            var source = PresentationSource.FromVisual(window)!;
            window.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice, source, 0, System.Windows.Input.Key.Escape) {
                RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent
            });
            PumpOnboarding();
            if (File.ReadAllText(Path.Combine(directory, "config", "onboarding.txt")) != "1") {
                throw new InvalidOperationException("Esc 必须等价于自动 Tour 的跳过。");
            }
        });
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "tour-finish"), (window, directory) => {
            StartAutomaticOnboarding(window);
            window.SetPendingOperation(PendingOperation.PreparingEnvironment);
            if (((UIElement)window.FindName("OnboardingOverlay")).Visibility != Visibility.Collapsed) {
                throw new InvalidOperationException("外部 busy 操作应暂停 Tour。");
            }
            window.SetPendingOperation(PendingOperation.None);
            PumpOnboarding();
            for (var index = 0; index < 4; index++) {
                ClickOnboarding(window, "OnboardingNext");
            }
            if (File.ReadAllText(Path.Combine(directory, "config", "onboarding.txt")) != "1") {
                throw new InvalidOperationException("开始使用必须记录自动 Tour 完成版本。");
            }
        });
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "missing-target"), (window, directory) => {
            StartAutomaticOnboarding(window);
            ClickOnboarding(window, "OnboardingNext");
            WaitForOnboardingStep(window, 2, "查看说明并设置参数");
            window.TaskPlanEditor.StartPlanButton.Visibility = Visibility.Collapsed;
            ClickOnboarding(window, "OnboardingNext");
            if (((UIElement)window.FindName("OnboardingOverlay")).Visibility != Visibility.Collapsed
                || File.Exists(Path.Combine(directory, "config", "onboarding.txt"))) {
                throw new InvalidOperationException("必需 target 缺失必须取消且不记完成。");
            }
        });
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "completion-write-failure"), (window, directory) => {
            StartAutomaticOnboarding(window);
            Directory.CreateDirectory(Path.Combine(directory, "config", "onboarding.txt"));
            ClickOnboarding(window, "OnboardingSkip");
            if (((UIElement)window.FindName("OnboardingOverlay")).Visibility != Visibility.Collapsed
                || !SettingsActionFor(window, "onboarding.replay").Status.Contains("未能保存")
                || !File.Exists(Path.Combine(directory, "config", "onboarding-new-user.pending"))) {
                throw new InvalidOperationException("完成版本保存失败必须关闭、提示并保留首次资格。");
            }
        });
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "modal-delay"), (window, directory) => {
            ((UIElement)window.FindName("UpdateOverlay")).Visibility = Visibility.Visible;
            CompleteOnboardingStartup(window);
            InvokeOnboarding(window, "ReevaluateOnboarding");
            PumpOnboarding(500);
            if (((UIElement)window.FindName("OnboardingOverlay")).Visibility != Visibility.Collapsed) {
                throw new InvalidOperationException("更新弹层打开时自动 Tour 必须延后。");
            }
            ClickOnboarding(window, "CloseUpdateButton");
            WaitForOnboardingStep(window, 1, "配置自动化任务");
        });
    }

    private static void CompleteOnboardingStartup(MainWindow window)
        => ((TaskCompletionSource)window.Tag).TrySetResult();

    private static void StartAutomaticOnboarding(MainWindow window)
    {
        CompleteOnboardingStartup(window);
        InvokeOnboarding(window, "ReevaluateOnboarding");
        WaitForOnboardingStep(window, 1, "配置自动化任务");
    }

    // The title updates after the step animation and two Loaded passes, so wait for it rather than a fixed pump.
    private static void WaitForOnboardingStep(MainWindow window, int step, string title)
    {
        PumpUntil(() => ((UIElement)window.FindName("OnboardingOverlay")).Visibility == Visibility.Visible
            && OnboardingControl<TextBlock>(window, "OnboardingTitle").Text == title
            && OnboardingControl<TextBlock>(window, "OnboardingCounter").Text == $"新手指引 · {step} / 4",
            $"新手指引第 {step} 步必须显示正确标题和计数。");
        AssertOnboardingStep(window, step, title);
    }

    // Self-tests never start the real update engine: it writes logs/updater.log into the application directory.
    private static Task<Updates.EngineCheckResult> OfflineUpdateCheck(Updates.UpdateChannel _, string? __, CancellationToken ___)
        => Task.FromException<Updates.EngineCheckResult>(new InvalidOperationException("自检不访问更新引擎。"));

    private static void RunOnboardingScenario(AppLogger logger, string directory,
        Action<MainWindow, string> verify, Action<string>? beforeLoad = null, bool recoveryCompleted = false,
        Func<Updates.UpdateChannel, string?, CancellationToken, Task<Updates.EngineCheckResult>>? checkForUpdate = null,
        Func<Task>? requestExit = null, ChildSessionCredentialStore? credentials = null,
        Func<string, Updates.UpdateChannel, string?, IProgress<Updates.EngineProgress>, CancellationToken,
            Task<Updates.EnginePrepareResult>>? prepareUpdate = null,
        Func<string, Task>? installUpdate = null,
        LaunchCommand? launchCommand = null,
        Func<ProjectPlanModule, Func<MaaFrameworkOptions>, bool, Task>? prepareEnvironment = null,
        TimeProvider? scheduleClock = null, Themes.ThemeService? themeService = null,
        bool checkOnStartup = false, GuiTelemetry? telemetry = null)
    {
        var projectDirectory = CreateProjectFixture(directory);
        beforeLoad?.Invoke(projectDirectory);
        if (!checkOnStartup) {
            Directory.CreateDirectory(Path.Combine(projectDirectory, "config"));
            File.WriteAllText(Path.Combine(projectDirectory, "config", "update-check.txt"), "false");
        }
        using var session = new SimulatedWts().CreateManager(logger, credentials);
        var coordinator = new WorkerCoordinator(logger, Path.Combine(directory, "tour-state"), "unused.exe",
            $"Gui.Tour.SelfTest.{Guid.NewGuid():N}", usePipeAcl: false);
        var window = new MainWindow(logger, session, coordinator, WindowEnvironment(logger, session, coordinator),
            requestExit ?? (() => Task.CompletedTask), () => Task.CompletedTask,
            installUpdate ?? (_ => Task.CompletedTask),
            projectDirectory, checkForUpdate ?? OfflineUpdateCheck, prepareEnvironment: prepareEnvironment, prepareUpdate: prepareUpdate,
            autostart: InertAutostart(), launchCommand: launchCommand, telemetry: telemetry, scheduleClock: scheduleClock,
            themeService: themeService);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var loaded = typeof(MainWindow).GetMethod("MainWindow_Loaded", flags)!;
        window.Loaded -= (RoutedEventHandler)loaded.CreateDelegate(typeof(RoutedEventHandler), window);
        var application = System.Windows.Application.Current;
        var shutdown = application.ShutdownMode;
        application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (recoveryCompleted) {
            recovery.SetResult();
        }
        window.Tag = recovery;
        Task? startup = null;
        try {
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -32000;
            window.Top = -32000;
            if (launchCommand?.AutoStart == true) {
                window.StartInTray();
            } else {
                window.Show();
            }
            PumpOnboarding();
            Func<Task> restoreSession = () => {
                if (((UIElement)window.TaskPlanEditor.FindName("TaskWorkspacePanel")).Visibility != Visibility.Visible
                    || SettingsPageFor(window).Sections.SelectMany(section => section.Items)
                        .Single(item => item.Definition.SettingKey == "update.checkOnStartup").Toggle!.Value
                        != checkOnStartup) {
                    throw new InvalidOperationException("必须先完成 Project 与更新偏好初始化，再等待 Session 恢复。");
                }
                return recovery.Task;
            };
            startup = (Task)typeof(MainWindow).GetMethod("InitializeStartupAsync", flags)!
                .Invoke(window, new object[] { restoreSession })!;
            PumpOnboarding();
            verify(window, projectDirectory);
        } finally {
            window.AllowClose();
            window.Close();
            recovery.TrySetResult();
            if (startup is not null) {
                PumpUntil(() => startup.IsCompleted, "关闭窗口后，启动恢复应完成。");
                startup.GetAwaiter().GetResult();
            }
            application.ShutdownMode = shutdown;
            Task.Run(async () => await coordinator.DisposeAsync()).GetAwaiter().GetResult();
        }
    }

    private static void ClickOnboarding(FrameworkElement owner, string name)
    {
        var onboardingElement = (owner as MainWindow)?.OnboardingOverlay.FindName(name) as UIElement;
        var element = onboardingElement ?? Named<UIElement>(owner, name);
        element.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        PumpOnboarding();
    }

    private static void PumpOnboarding(int milliseconds = 100)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) {
            Interval = TimeSpan.FromMilliseconds(milliseconds)
        };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static ProjectPlanModule ProjectOf(MainWindow window) => (ProjectPlanModule)typeof(MainWindow)
        .GetField("_projectPlan", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    private static void EndTour(MainWindow window) => typeof(MainWindow)
        .GetMethod("EndOnboarding", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [true]);

    private static void InvokeOnboarding(MainWindow window, string name) => typeof(MainWindow)
        .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);

    // A window whose Loaded never runs skips startup, which observes the Worker only after the project loads.
    private static void LoadProjectAndObserve(MainWindow window)
    {
        InvokeOnboarding(window, "LoadProject");
        StartLifecycleObservation(window);
    }

    private static void StartLifecycleObservation(MainWindow window) => ((Gui.Runtime.RunLifecycleHost)typeof(MainWindow)
        .GetField("_lifecycle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!).StartObserving();

    private static void SetOnboardingField(MainWindow window, string name, object value) => typeof(MainWindow)
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, value);

    private static object? InvokeEditor(MainWindow window, string name, params object?[] arguments) =>
        typeof(TaskPlanEditor).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window.TaskPlanEditor, arguments);

    private static FieldInfo EditorField(string name) =>
        typeof(TaskPlanEditor).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    // Expands the named task's card on the next render; null folds every card.
    private static void SetExpandedTask(MainWindow window, string? taskName) => EditorField("_expandedTask")
        .SetValue(window.TaskPlanEditor, taskName is null ? null : (Protocol.PlanItemKind.MaaTask, taskName));

    private static T OnboardingControl<T>(MainWindow window, string name) where T : class =>
        Named<T>(window.OnboardingOverlay, name);

    private static void AssertOnboardingStep(MainWindow window, int step, string title)
    {
        if (((UIElement)window.FindName("OnboardingOverlay")).Visibility != Visibility.Visible
            || OnboardingControl<TextBlock>(window, "OnboardingTitle").Text != title
            || OnboardingControl<TextBlock>(window, "OnboardingCounter").Text != $"新手指引 · {step} / 4") {
            throw new InvalidOperationException($"新手指引第 {step} 步必须显示正确标题和计数。");
        }
        AssertOnboardingPlacement(window);
        var overlay = (FrameworkElement)window.FindName("OnboardingOverlay");
        var rootForHitTest = (FrameworkElement)window.FindName("WindowOverlayRoot");
        var outline = OnboardingControl<System.Windows.Shapes.Path>(window, "OnboardingOutline");
        var target = step switch {
            1 => window.TaskPlanEditor.AddTaskButton,
            2 when window.TaskPlanEditor.TaskForOnboarding() is { } task =>
                window.TaskPlanEditor.PlanItemCard(task)!,
            2 => window.TaskPlanEditor.TaskShelf,
            3 => window.TaskPlanEditor.StartPlanButton,
            _ => window.RuntimeSidebar.DesktopViewButton
        };
        var targetBounds = target.TransformToAncestor(rootForHitTest).TransformBounds(new Rect(target.RenderSize));
        PumpUntil(() => outline.Data.Bounds.Contains(targetBounds.TopLeft + new Vector(PixelTolerance, PixelTolerance))
            && outline.Data.Bounds.Right >= targetBounds.Right - PixelTolerance,
            "圈选框必须跟随对应按钮或任务行的位置。");
        var hole = outline.Data.Bounds;
        var center = new System.Windows.Point(hole.X + hole.Width / 2, hole.Y + hole.Height / 2);
        var hit = rootForHitTest.InputHitTest(center) as DependencyObject;
        if (hit is null || hit != overlay && !overlay.IsAncestorOf(hit)) {
            throw new InvalidOperationException("Spotlight hole 不能成为底层控件的命中穿透区域。");
        }
        var screenshotDirectory = Environment.GetEnvironmentVariable("BUNSHIN_ONBOARDING_QA_DIR");
        if (!string.IsNullOrWhiteSpace(screenshotDirectory)) {
            PumpOnboarding(240);
            Directory.CreateDirectory(screenshotDirectory);
            var root = (FrameworkElement)window.FindName("WindowOverlayRoot");
            RenderScreenshot(root, Path.Combine(screenshotDirectory, $"step-{step}-{window.Width}.png"));
        }
    }

    private static void AssertOnboardingLayoutSettles(MainWindow window)
    {
        PumpOnboarding(400);
        var root = (FrameworkElement)window.FindName("WindowOverlayRoot");
        var layouts = 0;
        EventHandler onLayout = (_, _) => layouts++;
        root.LayoutUpdated += onLayout;
        try {
            PumpOnboarding(200);
            if (layouts > 5) {
                throw new InvalidOperationException("新手指引静止后不能持续触发布局。");
            }
        } finally {
            root.LayoutUpdated -= onLayout;
        }
    }

    private static void AssertOnboardingPlacement(MainWindow window)
    {
        var root = (FrameworkElement)window.FindName("WindowOverlayRoot");
        var popover = OnboardingControl<FrameworkElement>(window, "OnboardingPopover");
        var bounds = popover.TransformToAncestor(root).TransformBounds(new Rect(popover.RenderSize));
        var content = Named<FrameworkElement>(window, "ShellContent");
        var contentTop = content.TransformToAncestor(root).Transform(new System.Windows.Point()).Y;
        if (bounds.Left < -PixelTolerance || bounds.Top < contentTop + 16 - PixelTolerance
            || bounds.Right > root.ActualWidth + PixelTolerance
            || bounds.Bottom > root.ActualHeight + PixelTolerance) {
            throw new InvalidOperationException("新手指引浮层必须完整位于窗口内并避开标题栏。");
        }
    }
}
