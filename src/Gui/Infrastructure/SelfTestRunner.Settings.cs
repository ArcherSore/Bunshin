using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ProjectModel;
using Protocol;
using Gui.Settings;
using Gui.Themes;
using Updates;
using Gui.Views;
using WpfButton = System.Windows.Controls.Button;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfPasswordBox = Wpf.Ui.Controls.PasswordBox;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    // Settings whose actions do nothing, for tests that only check toggles and persisted values.
    private static ApplicationSettings CreateIdleSettings(
        string directory, AppLogger logger, AutostartTask? autostart = null) =>
        new(directory, logger, () => Task.CompletedTask, () => Task.CompletedTask, () => { },
            () => Task.CompletedTask, () => Task.CompletedTask, () => Task.CompletedTask, () => { },
            _ => { }, _ => { }, autostart ?? InertAutostart());

    private static void VerifyClosePreference(AppLogger logger, string testDirectory)
    {
        var directory = Path.Combine(testDirectory, "close-preference");
        var path = Path.Combine(directory, "config", "close-to-tray.txt");
        ApplicationSettings Create() => CreateIdleSettings(directory, logger);
        var settings = Create();
        if (!settings.CloseToTray.Value || File.Exists(path)) {
            throw new InvalidOperationException("关闭偏好默认隐藏到托盘，读取不得创建文件。");
        }
        settings.CloseToTray.Value = false;
        if (Create().CloseToTray.Value || File.ReadAllText(path) != "false") {
            throw new InvalidOperationException("重启必须恢复直接退出偏好。");
        }
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            settings.CloseToTray.Value = true;
            if (settings.CloseToTray.Value || string.IsNullOrEmpty(settings.CloseToTray.Status)) {
                throw new InvalidOperationException("关闭偏好保存失败必须恢复原值并提示。");
            }
        }
        settings.CloseToTray.Value = true;
        if (!Create().CloseToTray.Value || settings.CloseToTray.Status != "") {
            throw new InvalidOperationException("隐藏到托盘偏好必须持久化，重试成功清除错误。");
        }
        var exits = 0;
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "close-routing"), (window, _) => {
            var toggle = SettingsPageFor(window).Sections.SelectMany(section => section.Items)
                .Single(item => item.Definition.SettingKey == "application.closeToTray").Toggle!;
            window.Close();
            PumpOnboarding();
            if (window.IsVisible || exits != 0) {
                throw new InvalidOperationException("默认关闭只能隐藏到托盘。");
            }
            window.Show();
            toggle.Value = false;
            window.Close();
            PumpOnboarding();
            if (!window.IsVisible || exits != 1) {
                throw new InvalidOperationException("直接关闭必须请求安全退出，取消退出时保留窗口。");
            }
            window.SetExitInProgress(true);
            window.Close();
            PumpOnboarding();
            if (!window.IsVisible || exits != 1) {
                throw new InvalidOperationException("退出期间不能重复请求退出或隐藏窗口。");
            }
            window.SetExitInProgress(false);
        }, requestExit: () => { exits++; return Task.CompletedTask; });
    }

    private static void CheckAppearanceSetting(AppLogger logger, string testDirectory)
    {
        var directory = Path.Combine(testDirectory, "appearance-setting");
        var applied = new List<AppThemeMode>();
        ApplicationSettings Create() => new(directory, logger, () => Task.CompletedTask, () => Task.CompletedTask,
            () => { }, () => Task.CompletedTask, () => Task.CompletedTask, () => Task.CompletedTask, () => { },
            _ => { }, _ => { }, InertAutostart(), applied.Add);
        var settings = Create();
        var general = settings.Page.Sections.First();
        var item = general.Items.Single(item => item.Definition.ChoiceKey == "appearance");
        Require(item.Choice == settings.Appearance && settings.Appearance.Selected.Id is null
            && ApplicationSettings.ReadAppearance(directory) == AppThemeMode.FollowSystem
            && settings.Appearance.Options.Select(option => option.Id).SequenceEqual([null, "light", "dark"]),
            "外观默认应为跟随系统，并提供浅色和深色两个选项。");
        foreach (var (id, mode) in new[] { ("dark", AppThemeMode.Dark), ("light", AppThemeMode.Light) }) {
            settings.Appearance.Selected = settings.Appearance.Options.Single(option => option.Id == id);
            Require(applied[^1] == mode && ApplicationSettings.ReadAppearance(directory) == mode
                && Create().Appearance.Selected.Id == id, $"选择 {id} 后应立即应用、保存并在重启后保留。");
        }
        settings.Appearance.Selected = settings.Appearance.Options[0];
        Require(applied[^1] == AppThemeMode.FollowSystem
            && ApplicationSettings.ReadAppearance(directory) == AppThemeMode.FollowSystem
            && Create().Appearance.Selected.Id is null, "选回跟随系统后应立即应用并保存。");

        settings.Appearance.Selected = settings.Appearance.Options.Single(option => option.Id == "dark");
        var preference = new FileInfo(Path.Combine(directory, "config", "appearance.txt"));
        using var identity = WindowsIdentity.GetCurrent();
        var denyRead = new FileSystemAccessRule(identity.User!, FileSystemRights.ReadData, AccessControlType.Deny);
        var security = preference.GetAccessControl();
        security.AddAccessRule(denyRead);
        preference.SetAccessControl(security);
        try {
            Require(ApplicationSettings.ReadAppearance(directory) == AppThemeMode.FollowSystem
                && Create().Appearance.Selected.Id is null, "外观文件不可读时，启动和设置页都应回到跟随系统。");
        } finally {
            security.RemoveAccessRule(denyRead);
            preference.SetAccessControl(security);
        }
    }

    private static void CheckUpdateChannelSetting(AppLogger logger, string testDirectory)
    {
        var directory = Path.Combine(testDirectory, "update-channel-setting");
        var path = Path.Combine(directory, "config", "update-channel.txt");
        ApplicationSettings Create() => CreateIdleSettings(directory, logger);
        var settings = Create();
        var updates = settings.Page.Sections.Single(section => section.Definition.Id == "updates").Items.ToList();
        var item = updates.Single(item => item.Definition.ChoiceKey == "update.channel");
        var startup = updates.Single(item => item.Definition.SettingKey == "update.checkOnStartup");
        var cdk = updates.Single(item => item.Definition.InputKey == "update.mirrorChyanCdk");
        var expiry = updates.Single(item => item.Definition.ValueKey == "update.mirrorChyanCdkExpiry");
        var check = updates.Single(item => item.Definition.ActionId == "update.check");
        Require(item.Choice == settings.UpdateChannel && item.Definition.JoinPrevious
            && cdk.MaskedInput == settings.MirrorChyanCdk && cdk.Definition.JoinPrevious
            && expiry.Value == settings.MirrorChyanCdkExpiry && expiry.Definition.JoinPrevious
            && updates.IndexOf(item) == updates.IndexOf(startup) + 1
            && updates.IndexOf(cdk) == updates.IndexOf(item) + 1
            && updates.IndexOf(expiry) == updates.IndexOf(cdk) + 1
            && updates.IndexOf(check) == updates.IndexOf(expiry) + 1,
            "更新分区应按启动检查、更新频道、Mirror酱 CDK、到期时间、检查更新顺序合并在同一卡片内。");
        Require(settings.UpdateChannel.Options.Select(option => (option.Id, option.Name))
                .SequenceEqual([(null, "正式版"), ("beta", "公测版")])
            && settings.UpdateChannel.Selected.Id is null
            && settings.SelectedUpdateChannel == UpdateChannel.Stable
            && !File.Exists(path),
            "更新频道默认应为正式版，仅提供正式版与公测版，读取不得创建文件。");

        var changes = new List<UpdateChannel>();
        settings.UpdateChannelChanged += changes.Add;
        settings.UpdateChannel.Selected = settings.UpdateChannel.Options.Single(option => option.Id == "beta");
        Require(settings.SelectedUpdateChannel == UpdateChannel.Beta
            && File.ReadAllText(path) == "beta"
            && changes.SequenceEqual([UpdateChannel.Beta]),
            "切换到公测版应持久化 beta 并通知变更。");
        var reopened = Create();
        var reopenedChanges = 0;
        reopened.UpdateChannelChanged += _ => reopenedChanges++;
        Require(reopened.SelectedUpdateChannel == UpdateChannel.Beta
            && reopened.UpdateChannel.Selected.Id == "beta"
            && reopenedChanges == 0,
            "重启后应保留公测版选择，读取不得触发变更通知。");

        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            settings.UpdateChannel.Selected = settings.UpdateChannel.Options[0];
            Require(settings.SelectedUpdateChannel == UpdateChannel.Beta
                && settings.UpdateChannel.Selected.Id == "beta"
                && !string.IsNullOrEmpty(settings.UpdateChannel.Status)
                && changes.Count == 1,
                "更新频道保存失败必须恢复原选择、提示错误且不得触发失效通知。");
        }

        settings.UpdateChannel.IsEnabled = false;
        settings.UpdateChannel.Selected = settings.UpdateChannel.Options[0];
        Require(settings.SelectedUpdateChannel == UpdateChannel.Beta
            && settings.UpdateChannel.Selected.Id == "beta"
            && changes.Count == 1,
            "禁用状态下不得切换更新频道。");
        settings.UpdateChannel.IsEnabled = true;

        settings.UpdateChannel.Selected = settings.UpdateChannel.Options[0];
        Require(settings.SelectedUpdateChannel == UpdateChannel.Stable
            && File.ReadAllText(path) == "stable"
            && settings.UpdateChannel.Status == ""
            && changes.SequenceEqual([UpdateChannel.Beta, UpdateChannel.Stable])
            && Create().SelectedUpdateChannel == UpdateChannel.Stable,
            "切回正式版应保存 stable、清除错误并在重启后保留。");

        File.WriteAllText(path, "alpha");
        var invalid = Create();
        Require(invalid.SelectedUpdateChannel == UpdateChannel.Stable
            && invalid.UpdateChannel.Selected.Id is null
            && !string.IsNullOrEmpty(invalid.UpdateChannel.Status)
            && File.ReadAllText(path) == "alpha",
            "无效更新频道配置应回退正式版并提示，不得在读取时覆盖文件。");
    }

    private static void CheckMirrorChyanCdkSetting(AppLogger logger, string testDirectory)
    {
        var directory = Path.Combine(testDirectory, "mirrorchyan-cdk-setting");
        var path = Path.Combine(directory, "config", "mirrorchyan-cdk.dat");
        var openedLinks = new List<Uri>();
        ApplicationSettings Create() => new(directory, logger, () => Task.CompletedTask, () => Task.CompletedTask,
            () => { }, () => Task.CompletedTask, () => Task.CompletedTask, () => Task.CompletedTask, () => { },
            openedLinks.Add, _ => { }, InertAutostart());

        var settings = Create();
        var item = settings.Page.Sections.SelectMany(section => section.Items)
            .Single(candidate => candidate.Definition.InputKey == "update.mirrorChyanCdk");
        Require(item.Definition.Title == "Mirror酱 CDK"
            && item.Definition.Placeholder == "输入您的 CDK（可选）"
            && item.Definition.LinkText == "没有CDK？立即订阅"
            && item.Definition.LinkUrl == "https://mirrorchyan.com?source=bunshin_settings",
            "Mirror酱 CDK 设置项文案和订阅链接应与 MXU 一致并带 source=bunshin_settings。");
        Require(!settings.MirrorChyanCdk.IsVisible && !settings.MirrorChyanCdkExpiry.IsVisible
            && settings.MirrorChyanCdkValue == "" && !File.Exists(path),
            "默认无 RID 时应隐藏 CDK 与到期时间，读取不得创建文件。");

        settings.ShowUpdateAvailability(true, hasMirrorChyanRid: true, projectName: "MaaNOP");
        Require(settings.MirrorChyanCdk.IsVisible && !settings.MirrorChyanCdkExpiry.IsVisible
            && settings.MirrorChyanCdk.Note.Contains("并非「MaaNOP」收费", StringComparison.Ordinal)
            && settings.MirrorChyanCdk.Note.Contains("未填写 CDK 时将自动通过 GitHub 下载。", StringComparison.Ordinal)
            && !settings.MirrorChyanCdk.Note.Contains("代理", StringComparison.Ordinal),
            "说明段落应替换当前项目名并删去网络代理内容。");
        settings.MirrorChyanCdk.OpenLink(item.Definition.LinkUrl);
        Require(openedLinks.Count == 1 && openedLinks[0].AbsoluteUri == "https://mirrorchyan.com/?source=bunshin_settings",
            "点击订阅链接应打开带 source=bunshin_settings 的 Mirror酱 官网。");

        const string secretCdk = "Mirror-CDK-Secret-123";
        var changes = new List<string>();
        var logged = new List<string>();
        void OnLog(object? _, Gui.Models.LogEntry entry) => logged.Add(entry.Message);
        logger.EntryWritten += OnLog;
        try {
            settings.MirrorChyanCdkChanged += changes.Add;
            Require(settings.MirrorChyanCdk.Commit($"  {secretCdk}  ")
                && !settings.MirrorChyanCdk.Commit(secretCdk),
                "首次提交应保存，相同值重复提交（如回车后失焦）必须去重。");
            Require(settings.MirrorChyanCdkValue == secretCdk
                && changes.SequenceEqual([secretCdk])
                && File.Exists(path)
                && !File.ReadAllText(path).Contains(secretCdk, StringComparison.Ordinal),
                "CDK 必须以 DPAPI 密文保存在 config 下，磁盘上不得含明文。");
            Require(logged.All(line => !line.Contains(secretCdk, StringComparison.Ordinal)),
                "CDK 保存日志不得包含明文。");

            var reopened = Create();
            Require(reopened.MirrorChyanCdkValue == secretCdk, "重启后应解密读回已保存的 CDK。");

            // Save failure rolls back committed value and does not fire changed event.
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                Require(!settings.MirrorChyanCdk.Commit("Another-CDK")
                    && settings.MirrorChyanCdkValue == secretCdk
                    && !string.IsNullOrEmpty(settings.MirrorChyanCdk.Status)
                    && changes.Count == 1,
                    "CDK 保存失败必须恢复原值、提示错误且不得触发变更通知。");
            }
            Require(Create().MirrorChyanCdkValue == secretCdk,
                "CDK 保存失败提示已恢复后，重启应仍能读回原 CDK。");

            // Replacing CDK when write fails after open (byte-range lock without delete sharing) must not truncate old file.
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
                locked.Lock(0, 65536);
                Require(!settings.MirrorChyanCdk.Commit("Another-CDK-Write-Fail")
                    && settings.MirrorChyanCdkValue == secretCdk
                    && !string.IsNullOrEmpty(settings.MirrorChyanCdk.Status)
                    && changes.Count == 1,
                    "替换 CDK 写盘失败必须恢复原值、提示错误且不得触发变更通知。");
            }
            Require(Create().MirrorChyanCdkValue == secretCdk,
                "替换 CDK 写盘失败提示已恢复后，重启必须仍能解密原 CDK。");
            Require(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp").Length == 0,
                "替换 CDK 写盘失败后不得遗留临时文件。");

            // Clearing deletes the file and deduplicates subsequent empty commits.
            Require(settings.MirrorChyanCdk.Commit("   ")
                && !settings.MirrorChyanCdk.Commit("")
                && settings.MirrorChyanCdkValue == ""
                && !File.Exists(path)
                && settings.MirrorChyanCdk.Status == ""
                && changes.SequenceEqual([secretCdk, ""]),
                "清空 CDK 必须删除文件、清除错误并按已提交值去重。");

            // Undecryptable file reads as unfilled without crashing or overwriting the file.
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "bm90LWRwYXBpLWRhdGE=");
            var foreign = Create();
            Require(foreign.MirrorChyanCdkValue == ""
                && foreign.MirrorChyanCdk.Status == ""
                && File.ReadAllText(path) == "bm90LWRwYXBpLWRhdGE=",
                "无法解密的 CDK 文件应视为未填写，且读取不得覆盖文件。");
        } finally {
            logger.EntryWritten -= OnLog;
        }
    }

    private static void VerifyDeclarativeSettings(AppLogger logger, string testDirectory)
    {
        var directory = Path.Combine(testDirectory, "settings-bindings");
        var calls = new List<string>();
        var settings = new ApplicationSettings(directory, logger,
            () => Called("update.check"), () => Called("diagnostics.export"), () => calls.Add("onboarding.replay"),
            () => Called("support.openAfdian"), () => Called("childSession.credentials"),
            () => Called("diagnostics.clear"), () => calls.Add("welcome.view"), _ => { }, _ => { }, InertAutostart());
        var page = settings.Page;
        var items = page.Sections.SelectMany(section => section.Items).ToArray();
        if (items.Single(item => item.Definition.SettingKey == "update.checkOnStartup").Toggle
                != settings.CheckOnStartup
            || items.Single(item => item.Definition.Id == "current-version").Value
                != settings.CurrentVersion) {
            throw new InvalidOperationException("内置 Settings Definition 的 section/item/key 映射不完整。");
        }
        var autorun = page.Sections.Single(section => section.Items.Any(
            item => item.Definition.SettingKey == "autorun.onManualLaunch")).Items.ToList();
        var force = autorun.Single(item => item.Definition.SettingKey == "schedule.forceStart");
        var manual = autorun.Single(item => item.Definition.SettingKey == "autorun.onManualLaunch");
        Require(force.Toggle == settings.ForceScheduledStart && force.Definition.JoinPrevious
            && autorun.IndexOf(force) == autorun.IndexOf(manual) + 1,
            "强制定时启动开关应绑定对应偏好，并紧随「手动启动时也自动执行」并入同一张卡片。");
        CheckAppearanceSetting(logger, testDirectory);
        CheckUpdateChannelSetting(logger, testDirectory);
        CheckMirrorChyanCdkSetting(logger, testDirectory);
        foreach (var item in items.Where(item => item.Action is not null)) {
            item.Action!.ExecuteAsync().GetAwaiter().GetResult();
        }
        if (!calls.Order().SequenceEqual(["childSession.credentials", "diagnostics.clear", "diagnostics.export",
                "onboarding.replay", "support.openAfdian", "update.check", "welcome.view"])) {
            throw new InvalidOperationException("Settings action 必须只调用对应的已注册业务入口。");
        }
        settings.CheckUpdate.IsEnabled = false;
        settings.CheckUpdate.ExecuteAsync().GetAwaiter().GetResult();
        if (calls.Count != 7 || settings.CheckUpdate.CanExecute(null)) {
            throw new InvalidOperationException("禁用的 Settings action 不能执行。");
        }

        var preference = Path.Combine(directory, "config", "update-check.txt");
        settings.LoadUpdatePreference();
        if (!settings.CheckOnStartup.Value || File.Exists(preference)) {
            throw new InvalidOperationException("缺少更新偏好时应默认开启，加载/绑定不得写文件。");
        }
        settings.CheckOnStartup.Value = false;
        var reopened = CreateIdleSettings(directory, logger);
        reopened.LoadUpdatePreference();
        if (File.ReadAllText(preference) != "false" || reopened.CheckOnStartup.Value) {
            throw new InvalidOperationException("Toggle 必须以原有格式持久化，并在重新加载后保留选择。");
        }
        reopened.CheckOnStartup.Value = true;
        if (File.ReadAllText(preference) != "true") {
            throw new InvalidOperationException("重新开启更新检查必须持久化 true。");
        }
        using (var locked = new FileStream(preference, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            reopened.CheckOnStartup.Value = false;
            if (reopened.CheckUpdate.Status != "无法保存更新设置，请重试。") {
                throw new InvalidOperationException("更新偏好写入失败必须显示现有错误提示。");
            }
        }
        if (File.ReadAllText(preference) != "true") {
            throw new InvalidOperationException("写入失败不能损坏已有更新偏好。");
        }

        const string valid = """
            {"sections":[{"id":"s","title":"Section","icon":"Info20","description":"Description",
             "items":[
              {"id":"t","type":"toggle","icon":"Info20","title":"Toggle","settingKey":"update.checkOnStartup"},
              {"id":"a","type":"action","icon":"Key20","title":"Action","buttonText":"Go","actionId":"update.check"},
              {"id":"i","type":"info","icon":"Tag20","joinPrevious":true,"title":"Info","description":"Static"},
              {"id":"m","type":"maskedInput","icon":"Key20","joinPrevious":true,"title":"Secret","placeholder":"Hint","linkText":"Get","linkUrl":"https://mirrorchyan.com?source=test","inputKey":"update.mirrorChyanCdk"},
              {"id":"h","type":"about","title":"About"}
            ]}]}
            """;
        var sample = settings.Registry.Bind(SettingsDefinition.Parse(valid));
        if (sample.Sections[0].Definition.Description != "Description"
            || sample.Sections[0].Items[2].Definition.Description != "Static"
            || sample.Sections[0].Items[3].MaskedInput != settings.MirrorChyanCdk) {
            throw new InvalidOperationException("Section、静态 info 和 maskedInput 的说明与绑定必须保留。");
        }
        if (!sample.Sections[0].Cards.Select(card => card.Count).SequenceEqual([1, 3, 1])) {
            throw new InvalidOperationException("joinPrevious 的设置项必须与上一项合并到同一张卡片。");
        }
        ExpectInvalid(valid.Replace("\"toggle\"", "\"expression\""));
        ExpectInvalid(valid.Replace("\"settingKey\"", "\"expression\""));
        ExpectInvalid(valid.Replace("update.checkOnStartup", "unknown.setting"));
        ExpectInvalid(valid.Replace("update.check\"", "unknown.action\""));
        ExpectInvalid(valid.Replace("update.mirrorChyanCdk", "unknown.masked"));
        ExpectInvalid(valid.Replace("\"linkUrl\":\"https://mirrorchyan.com?source=test\",", ""));
        ExpectInvalid(valid.Replace("https://mirrorchyan.com?source=test", "javascript:alert(1)"));
        ExpectInvalid(valid.Replace("\"title\":\"Info\",", "\"title\":\"Info\",\"placeholder\":\"Bad\","));
        ExpectInvalid(valid.Replace("\"title\":\"Toggle\",", ""));
        ExpectInvalid(valid.Replace("\"id\":\"i\"", "\"id\":\"t\""));
        ExpectInvalid(valid.Replace("\"description\":\"Static\"", "\"valueKey\":\"unknown.value\""));
        ExpectInvalid(valid.Replace("{\"sections\"", "{\"title\":\"Settings\",\"sections\""));
        ExpectInvalid(valid.Replace("\"Key20\"", "\"NoSuchIcon\""));
        ExpectInvalid(valid.Replace("\"icon\":\"Key20\",", ""));
        ExpectInvalid(valid.Replace("\"icon\":\"Info20\",\"description\"", "\"description\""));
        ExpectInvalid(valid.Replace("\"type\":\"toggle\",", "\"type\":\"toggle\",\"joinPrevious\":true,"));
        VerifySettingsUpdateIntegration(logger, testDirectory);
        VerifyClosePreference(logger, testDirectory);
        VerifyFrameworkPreferences(logger, testDirectory);

        Task Called(string id)
        {
            calls.Add(id);
            return Task.CompletedTask;
        }

        void ExpectInvalid(string json)
        {
            try {
                settings.Registry.Bind(SettingsDefinition.Parse(json));
            } catch (Exception exception) when (exception is JsonException or InvalidDataException) {
                return;
            }
            throw new InvalidOperationException("无效 Settings Definition 或未注册 key 不得静默接受。");
        }
    }

    private static void VerifySettingsUpdateIntegration(AppLogger logger, string testDirectory)
    {
        var check = new TaskCompletionSource<EngineCheckResult>();
        var checks = 0;
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "settings-update"), (window, directory) => {
            var configPath = Path.Combine(directory, "config", "configurations.json");
            var config = File.ReadAllBytes(configPath);
            var interfacePath = Path.Combine(directory, "interface.json");
            var projectInterface = File.ReadAllBytes(interfacePath);
            var opened = ProjectPlanModule.Open(directory, configPath);
            var plan = opened.CreateRunStartAttempt(opened.ActiveConfigurationId).Plan;
            var homeContext = ((FrameworkElement)window.FindName("HomeView")).DataContext;
            ClickOnboarding(window, "SettingsNavigationItem");
            var view = (SettingsView)window.FindName("SettingsView");
            var page = SettingsPageFor(window);
            var version = page.Sections.SelectMany(section => section.Items)
                .Single(item => item.Definition.Id == "current-version").Value!;
            var toggle = SettingsVisualDescendants(view).OfType<Wpf.Ui.Controls.ToggleSwitch>()
                .Single(control => System.Windows.Automation.AutomationProperties.GetAutomationId(control)
                    == "startup-update-check");
            toggle.IsChecked = true;
            if (File.ReadAllText(Path.Combine(directory, "config", "update-check.txt")) != "true") {
                throw new InvalidOperationException("Toggle renderer 必须将选择传给持久化 seam。");
            }
            toggle.IsChecked = false;
            foreach (var key in new[] { "saveOnError", "saveDraw", "debugMode" }) {
                var item = page.Sections.SelectMany(section => section.Items)
                    .Single(item => item.Definition.SettingKey == "framework." + key);
                var control = SettingsVisualDescendants(view).OfType<Wpf.Ui.Controls.ToggleSwitch>()
                    .Single(control => System.Windows.Automation.AutomationProperties.GetAutomationId(control)
                        == item.Definition.Id);
                var previous = item.Toggle!.Value;
                control.IsChecked = !previous;
                if (item.Toggle.Value == previous) {
                    throw new InvalidOperationException("框架开关必须经 TwoWay 绑定保存用户选择。");
                }
            }
            var action = SettingsActionFor(window, "update.check");
            var button = SettingsButtonFor(window, "update.check");
            if (version.Text == "—" || button.Command != action) {
                throw new InvalidOperationException("初始项目版本与检查更新 command 绑定不能丢失。");
            }
            button.Command.Execute(null);
            PumpOnboarding();
            if (checks != 1 || button.IsEnabled || action.Status != "正在检查更新…"
                || ((UIElement)window.FindName("UpdateOverlay")).Visibility != Visibility.Visible) {
                throw new InvalidOperationException("Settings 检查动作必须打开原弹窗、调用检查并同步忙状态。");
            }
            action.ExecuteAsync().GetAwaiter().GetResult();
            if (checks != 1) {
                throw new InvalidOperationException("检查更新期间不能重复调用 Engine。");
            }
            check.SetResult(new EngineCheckResult("7.8.9", new EngineUpdate("8.0.0", "notes", "opaque")));
            PumpOnboarding();
            if (version.Text != "7.8.9" || action.Status != "发现新版本，可查看更新。"
                || !action.IsEnabled || !SettingsVisualDescendants(view).OfType<TextBlock>()
                    .Any(text => text.Text == version.Text)
                || !SettingsVisualDescendants(view).OfType<TextBlock>().Any(text => text.Text == action.Status)) {
                throw new InvalidOperationException("检查结果必须更新 Settings 的绑定文本并恢复按钮。");
            }
            check = new TaskCompletionSource<EngineCheckResult>();
            var failed = action.ExecuteAsync();
            check.SetException(new IOException("测试检查失败"));
            PumpUntil(() => failed.IsCompleted, "检查更新失败应同步结束设置动作。");
            failed.GetAwaiter().GetResult();
            var errorMessage = Named<TextBlock>(window.UpdateDialog, "ResultMessage");
            if (action.Status != "测试检查失败" || !errorMessage.IsVisible || errorMessage.Text != action.Status) {
                throw new InvalidOperationException("Settings 与原更新弹窗必须显示同一检查错误。");
            }
            ClickOnboarding(window, "CloseUpdateButton");
            window.SetExitInProgress(true);
            if (action.CanExecute(null) || SettingsActionFor(window, "onboarding.replay").CanExecute(null)) {
                throw new InvalidOperationException("退出时更新与指引必须保持禁用。");
            }
            window.SetExitInProgress(false);
            ClickHome(window);
            var afterProject = ProjectPlanModule.Open(directory, configPath);
            var afterPlan = afterProject.CreateRunStartAttempt(afterProject.ActiveConfigurationId).Plan;
            afterPlan = afterPlan with {
                CreatedAtUtc = plan.CreatedAtUtc,
                Items = afterPlan.Items.Select((item, index) => item with {
                    PlanItemId = plan.Items[index].PlanItemId
                }).ToArray()
            };
            if (((UIElement)window.FindName("HomeView")).Visibility != Visibility.Visible
                || ((FrameworkElement)window.FindName("HomeView")).DataContext != homeContext
                || !config.SequenceEqual(File.ReadAllBytes(configPath))
                || !projectInterface.SequenceEqual(File.ReadAllBytes(interfacePath))
                || CanonicalDigest.ComputePlanDigestV2(afterPlan) != CanonicalDigest.ComputePlanDigestV2(plan)) {
                throw new InvalidOperationException("Settings 操作不能影响 Home、任务配置、PI 或 RunPlan。");
            }
        }, checkForUpdate: (_, _, _) => { checks++; return check.Task; });
    }

    private static void VerifyUpdateChannel(AppLogger logger, string testDirectory)
    {
        var directory = Path.Combine(testDirectory, "update-channel-window");
        var checkChannels = new List<UpdateChannel>();
        var prepareCalls = new List<(string Descriptor, UpdateChannel Channel)>();
        var installCalls = new List<string>();
        var check = new TaskCompletionSource<EngineCheckResult>();
        var prepare = new TaskCompletionSource<EnginePrepareResult>();
        var install = new TaskCompletionSource();

        RunOnboardingScenario(logger, directory, (window, projectDirectory) => {
            ClickOnboarding(window, "SettingsNavigationItem");
            var view = (SettingsView)window.FindName("SettingsView");
            var combo = SettingsVisualDescendants(view).OfType<System.Windows.Controls.ComboBox>()
                .Single(control => System.Windows.Automation.AutomationProperties.GetAutomationId(control)
                    == "update-channel");
            var channelChoice = SettingsPageFor(window).Sections.SelectMany(section => section.Items)
                .Single(item => item.Definition.ChoiceKey == "update.channel").Choice!;
            var checkAction = SettingsActionFor(window, "update.check");
            var sidebar = Named<ShellSidebar>(window, "Sidebar");
            var badge = Named<UIElement>(sidebar, "UpdateNavigationBadge");
            var dialogCheck = Named<WpfButton>(window.UpdateDialog, "DialogCheckUpdateButton");
            var dialogDownload = Named<WpfButton>(window.UpdateDialog, "DownloadUpdateButton");
            var dialogInstall = Named<WpfButton>(window.UpdateDialog, "InstallUpdateButton");
            var channelPath = Path.Combine(projectDirectory, "config", "update-channel.txt");

            Require(combo.IsVisible && combo.IsEnabled
                && channelChoice.Options.Select(option => option.Name).SequenceEqual(["正式版", "公测版"])
                && channelChoice.Selected.Id is null,
                "更新频道下拉项应默认显示并选中正式版，且空闲时可用。");

            // Checking disables channel switching even after closing the update dialog, and passes the current channel.
            var firstCheck = checkAction.ExecuteAsync();
            PumpUntil(() => checkChannels.Count == 1, "检查更新应调用注入的检查接缝。");
            ClickOnboarding(window, "CheckingCloseButton");
            Require(checkChannels[0] == UpdateChannel.Stable && view.IsEnabled && !combo.IsEnabled,
                "默认检查应带正式版频道，且检查进行中即使回到设置页也必须禁用频道下拉框。");
            channelChoice.Selected = channelChoice.Options[1];
            Require(channelChoice.Selected.Id is null, "检查期间不能切换更新频道。");

            check.SetResult(new EngineCheckResult("1.0.0", new EngineUpdate("2.0.0", "正式版说明", "desc-stable")));
            PumpUntil(() => firstCheck.IsCompleted && combo.IsEnabled && badge.IsVisible,
                "检查完成后应恢复频道下拉框并显示新版本标记。");
            firstCheck.GetAwaiter().GetResult();

            // Switching channel while idle clears check results immediately without auto-rechecking.
            combo.SelectedItem = channelChoice.Options[1];
            PumpUntil(() => !badge.IsVisible && dialogCheck.Visibility == Visibility.Visible
                && dialogDownload.Visibility != Visibility.Visible,
                "切换频道后应立即清除检查结果与侧栏更新标记。");
            Require(checkChannels.Count == 1 && checkAction.Status == ""
                && File.ReadAllText(channelPath) == "beta",
                "切换频道不得自动重查，且应保存新频道并清掉旧检查状态。");
            dialogDownload.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Require(prepareCalls.Count == 0, "旧检查结果失效后不得从 GUI 触发下载。");

            // Beta check and prepare pass Beta; download disables channel switching even with the dialog closed.
            check = new TaskCompletionSource<EngineCheckResult>();
            var betaCheck = checkAction.ExecuteAsync();
            PumpUntil(() => checkChannels.Count == 2, "切换公测版后手动检查应发起新请求。");
            Require(checkChannels[1] == UpdateChannel.Beta, "公测版检查请求应带公测版频道。");
            check.SetResult(new EngineCheckResult("1.0.0", new EngineUpdate("2.1.0-beta.1", "公测说明", "desc-beta")));
            PumpUntil(() => betaCheck.IsCompleted && dialogDownload.IsVisible,
                "公测版检查完成后应显示下载入口。");
            betaCheck.GetAwaiter().GetResult();

            ClickOnboarding(window, "DownloadUpdateButton");
            PumpUntil(() => prepareCalls.Count == 1, "下载准备应调用注入的下载接缝。");
            ClickOnboarding(window, "CloseUpdateButton");
            Require(prepareCalls[0] == ("desc-beta", UpdateChannel.Beta) && view.IsEnabled && !combo.IsEnabled,
                "准备请求必须带上检查结果描述符与当前公测版频道，且下载进行中必须禁用频道下拉框。");

            prepare.SetResult(new EnginePrepareResult("ref-beta"));
            PumpUntil(() => combo.IsEnabled && dialogInstall.Visibility == Visibility.Visible && dialogInstall.IsEnabled,
                "准备就绪后应恢复频道下拉框并显示安装按钮。");

            // Failed save keeps the previous channel and does not invalidate the prepared update.
            using (var locked = new FileStream(channelPath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                combo.SelectedItem = channelChoice.Options[0];
                PumpUntil(() => !string.IsNullOrEmpty(channelChoice.Status), "保存失败应显示提示。");
                Require(channelChoice.Selected.Id == "beta"
                    && dialogInstall.Visibility == Visibility.Visible && dialogInstall.IsEnabled && badge.IsVisible,
                    "保存频道失败必须保留原频道与已准备的更新。");
            }

            // Install handoff disables channel switching even with the dialog closed; after handoff fails it re-enables.
            ClickOnboarding(window, "InstallUpdateButton");
            PumpUntil(() => installCalls.Count == 1, "安装应调用安装交接接缝。");
            Require(installCalls[0] == "ref-beta" && view.IsEnabled && !combo.IsEnabled,
                "安装交接进行中必须使用已准备的引用并禁用频道下拉框。");
            install.SetException(new IOException("交接失败"));
            PumpUntil(() => combo.IsEnabled && dialogInstall.IsEnabled,
                "安装交接失败回到空闲后应恢复频道下拉框。");

            // Switching channel after save succeeds immediately invalidates prepared update and blocks install.
            combo.SelectedItem = channelChoice.Options[0];
            PumpUntil(() => dialogInstall.Visibility != Visibility.Visible && !dialogInstall.IsEnabled
                && dialogCheck.Visibility == Visibility.Visible && !badge.IsVisible,
                "切换频道保存成功后必须立即使已准备更新失效并退回空闲界面。");
            Require(checkChannels.Count == 2 && File.ReadAllText(channelPath) == "stable",
                "切回正式版后不得自动重查。");
            dialogInstall.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Require(installCalls.Count == 1, "频道切换后旧准备引用必须失效，不能再从 GUI 安装。");

            // Persist beta for reopen verification and verify exit disables the dropdown.
            combo.SelectedItem = channelChoice.Options[1];
            PumpUntil(() => File.ReadAllText(channelPath) == "beta", "再次切回公测版应写入配置。");
            window.SetExitInProgress(true);
            Require(!combo.IsEnabled, "退出进行中必须禁用更新频道下拉框。");
            window.SetExitInProgress(false);
            Require(combo.IsEnabled, "退出取消后应恢复更新频道下拉框。");
        },
        checkForUpdate: (channel, _, _) => { checkChannels.Add(channel); return check.Task; },
        prepareUpdate: (descriptor, channel, _, _, _) => {
            prepareCalls.Add((descriptor, channel));
            return prepare.Task;
        },
        installUpdate: reference => { installCalls.Add(reference); return install.Task; });

        // Reopen retains the saved beta channel and uses it on the next check.
        check = new TaskCompletionSource<EngineCheckResult>();
        RunOnboardingScenario(logger, directory, (window, _) => {
            ClickOnboarding(window, "SettingsNavigationItem");
            var view = (SettingsView)window.FindName("SettingsView");
            var combo = SettingsVisualDescendants(view).OfType<System.Windows.Controls.ComboBox>()
                .Single(control => System.Windows.Automation.AutomationProperties.GetAutomationId(control)
                    == "update-channel");
            var channelChoice = SettingsPageFor(window).Sections.SelectMany(section => section.Items)
                .Single(item => item.Definition.ChoiceKey == "update.channel").Choice!;
            Require(combo.IsVisible && channelChoice.Selected.Id == "beta",
                "重开后更新频道应保留上次保存的公测版。");
            var reopenedCheck = SettingsActionFor(window, "update.check").ExecuteAsync();
            PumpUntil(() => checkChannels.Count == 3, "重开后检查应调用检查接缝。");
            Require(checkChannels[2] == UpdateChannel.Beta, "重开后的检查请求必须带上保留的公测版频道。");
            check.SetResult(new EngineCheckResult("1.0.0", null));
            PumpUntil(() => reopenedCheck.IsCompleted, "重开后的检查应完成。");
            reopenedCheck.GetAwaiter().GetResult();
        }, checkForUpdate: (channel, _, _) => { checkChannels.Add(channel); return check.Task; });
    }

    private static void VerifyMirrorChyanCdkSettings(AppLogger logger, string testDirectory)
    {
        static WpfPasswordBox? FindCdkBox(SettingsView view) => SettingsVisualDescendants(view).OfType<WpfPasswordBox>()
            .SingleOrDefault(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk");
        static TextBlock? FindExpiryText(SettingsView view) => SettingsVisualDescendants(view).OfType<TextBlock>()
            .SingleOrDefault(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk-expiry");
        static TextBlock? FindCdkStatus(SettingsView view) => SettingsVisualDescendants(view).OfType<TextBlock>()
            .SingleOrDefault(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk-status");

        // 1. Without mirrorchyan_rid: CDK and expiry rows stay hidden, and checks receive null CDK.
        var noRidCalls = new List<(UpdateChannel Channel, string? Cdk)>();
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "cdk-no-rid"), (window, _) => {
            ClickOnboarding(window, "SettingsNavigationItem");
            var view = (SettingsView)window.FindName("SettingsView");
            var cdkBox = FindCdkBox(view);
            var expiry = FindExpiryText(view);
            Require(cdkBox is null || !cdkBox.IsVisible, "没有 mirrorchyan_rid 时必须隐藏 CDK 输入行。");
            Require(expiry is null || !expiry.IsVisible, "没有 mirrorchyan_rid 时必须隐藏 CDK 到期时间。");
            var task = SettingsActionFor(window, "update.check").ExecuteAsync();
            PumpUntil(() => task.IsCompleted, "无 RID 的检查应完成。");
            task.GetAwaiter().GetResult();
            Require(noRidCalls.Count == 1 && noRidCalls[0].Cdk is null, "没有 mirrorchyan_rid 时检查不得传递 CDK。");
        }, checkForUpdate: (channel, cdk, _) => {
            noRidCalls.Add((channel, cdk));
            return Task.FromResult(new EngineCheckResult("1.0.0", null, UpdateSource.GitHub));
        });

        // 2. Debug version WITH mirrorchyan_rid: CDK and expiry are hidden and no update check runs.
        var debugChecks = 0;
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "cdk-debug-rid"), (window, _) => {
            ClickOnboarding(window, "SettingsNavigationItem");
            var view = (SettingsView)window.FindName("SettingsView");
            var cdkBox = FindCdkBox(view);
            var expiry = FindExpiryText(view);
            Require((cdkBox is null || !cdkBox.IsVisible) && (expiry is null || !expiry.IsVisible) && debugChecks == 0,
                "调试版本即使声明了 mirrorchyan_rid 也必须隐藏 CDK 与到期时间且不检查更新。");
        }, beforeLoad: dir => EditInterface(dir, root => {
            root["version"] = "0.9.9";
            root["mirrorchyan_rid"] = "SampleRid";
        }), checkForUpdate: (_, _, _) => {
            debugChecks++;
            return Task.FromResult(new EngineCheckResult("0.9.9", null));
        }, checkOnStartup: true);

        // 3. With mirrorchyan_rid: masked input, reveal/hide, Enter+blur dedup, expiry units/colors/7001, reopen without cache.
        var ridDirectory = Path.Combine(testDirectory, "cdk-with-rid");
        var clock = new ScheduleTestClock();
        var checkCalls = new List<(UpdateChannel Channel, string? Cdk)>();
        var prepareCalls = new List<string>();
        var nextCheck = new TaskCompletionSource<EngineCheckResult>();
        var nextPrepare = new TaskCompletionSource<EnginePrepareResult>();
        const string validCdk = "Mirror-CDK-Valid-2026";

        RunOnboardingScenario(logger, ridDirectory, (window, projectDirectory) => {
            ClickOnboarding(window, "SettingsNavigationItem");
            var view = (SettingsView)window.FindName("SettingsView");
            var cdkBox = FindCdkBox(view) ?? throw new InvalidOperationException("有 mirrorchyan_rid 时必须显示 CDK 输入框。");
            var cdkStatus = FindCdkStatus(view) ?? throw new InvalidOperationException("缺少 CDK 状态控件。");
            var cdkPath = Path.Combine(projectDirectory, "config", "mirrorchyan-cdk.dat");
            var noteText = SettingsVisualDescendants(view).OfType<TextBlock>()
                .Single(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk-note");
            var linkButton = SettingsVisualDescendants(view).OfType<WpfButton>()
                .Single(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk-link");

            Require(cdkBox.IsVisible && FindExpiryText(view) is not { IsVisible: true } && linkButton.IsVisible
                && Equals(linkButton.Content, "没有CDK？立即订阅")
                && cdkBox.PlaceholderText == "输入您的 CDK（可选）"
                && AutomationProperties.GetHelpText(noteText).Contains("并非「火影测试项目」收费", StringComparison.Ordinal)
                && !AutomationProperties.GetHelpText(noteText).Contains("代理", StringComparison.Ordinal),
                "有 mirrorchyan_rid 时应显示掩码输入行、占位文字、订阅链接与替换项目名且无代理文案的说明段落。");

            // Reveal toggle flips masking without committing the typed text prematurely.
            var revealToggle = SettingsVisualDescendants(cdkBox).OfType<ToggleButton>().Single();
            cdkBox.Password = validCdk;
            Require(!cdkBox.IsPasswordRevealed && !cdkBox.Text.Contains(validCdk, StringComparison.Ordinal),
                "CDK 输入框默认必须掩码显示。");
            revealToggle.IsChecked = true;
            PumpUntil(() => cdkBox.IsPasswordRevealed && cdkBox.Text == validCdk, "点击显示按钮后应展示 CDK 明文。");
            Require(checkCalls.Count == 0 && !File.Exists(cdkPath), "切换显隐不得提前保存或触发检查。");
            revealToggle.IsChecked = false;
            PumpUntil(() => !cdkBox.IsPasswordRevealed && !cdkBox.Text.Contains(validCdk, StringComparison.Ordinal),
                "点击隐藏按钮后应恢复掩码。");

            // Enter commits once and auto-rechecks without opening update dialog or downloading; subsequent blur deduplicates.
            cdkBox.RaiseEvent(new WpfKeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(cdkBox)!, 0, Key.Enter) {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            });
            PumpUntil(() => checkCalls.Count == 1, "回车保存 CDK 后空闲时应自动重查一次。");
            cdkBox.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, cdkBox, view.CloseSettingsButton) {
                RoutedEvent = Keyboard.LostKeyboardFocusEvent
            });
            Require(checkCalls.Count == 1 && checkCalls[0].Cdk == validCdk
                && !Named<UIElement>(window, "UpdateOverlay").IsVisible
                && prepareCalls.Count == 0
                && File.Exists(cdkPath) && !File.ReadAllText(cdkPath).Contains(validCdk, StringComparison.Ordinal),
                "回车后失焦必须去重，自动重查不弹窗不自动下载，且磁盘文件不含 CDK 明文。");

            // Complete check with >= 1 day expiry (days, success color).
            var now = clock.GetUtcNow();
            nextCheck.SetResult(new EngineCheckResult("1.0.0", null, UpdateSource.MirrorChyan,
                CdkExpiresAtUtc: now.AddDays(3).AddHours(2)));
            PumpUntil(() => FindExpiryText(view) is { IsVisible: true, Text: "CDK 还有 3 天过期" },
                "超过一天应按天显示剩余时长。");
            var expiryText = FindExpiryText(view)!;
            RequireThemeBrush(expiryText.Foreground, System.Windows.Application.Current.Resources,
                "Brush.Success.Foreground", "超过一天的到期时间");

            // Capture light & dark theme screenshots of the masked input row and expiry when requested.
            CaptureSettingsCdkScreenshots(window, view, cdkBox);

            // Under 1 day -> hours (orange), minutes (orange), seconds (orange), then expired (red).
            var checkAction = SettingsActionFor(window, "update.check");
            void CheckExpiryDisplay(TimeSpan remaining, string expectedText, string expectedBrush)
            {
                nextCheck = new TaskCompletionSource<EngineCheckResult>();
                var run = checkAction.ExecuteAsync();
                nextCheck.SetResult(new EngineCheckResult("1.0.0", null, UpdateSource.MirrorChyan,
                    CdkExpiresAtUtc: clock.GetUtcNow() + remaining));
                PumpUntil(() => run.IsCompleted && FindExpiryText(view) is { IsVisible: true } current && current.Text == expectedText,
                    $"剩余 {remaining} 应显示「{expectedText}」，实际为「{FindExpiryText(view)?.Text}」。");
                run.GetAwaiter().GetResult();
                RequireThemeBrush(FindExpiryText(view)!.Foreground, System.Windows.Application.Current.Resources,
                    expectedBrush, $"到期时间 {expectedText}");
            }
            CheckExpiryDisplay(TimeSpan.FromHours(5) + TimeSpan.FromMinutes(10), "CDK 还有 5 小时过期", "Brush.Warning.Foreground");
            CheckExpiryDisplay(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(10), "CDK 还有 3 分钟过期", "Brush.Warning.Foreground");
            CheckExpiryDisplay(TimeSpan.FromSeconds(45), "CDK 还有 45 秒过期", "Brush.Warning.Foreground");
            CheckExpiryDisplay(TimeSpan.FromSeconds(-1), "CDK 已过期，请续费后重试", "Brush.Error.Foreground");

            // Crossing the 1-day threshold while settings stays open must switch from green days to orange hours,
            // and continue through minutes, seconds, and expired on the controllable clock.
            CheckExpiryDisplay(TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1), "CDK 还有 1 天过期", "Brush.Success.Foreground");
            ClickOnboarding(window, "CloseUpdateButton");
            clock.Advance(TimeSpan.FromMinutes(2));
            DrainDispatcher();
            Require(FindExpiryText(view) is { IsVisible: true, Text: "CDK 还有 23 小时过期" },
                $"剩余 24 小时 1 分钟后经过 2 分钟应跨过一天阈值显示小时，实际为「{FindExpiryText(view)?.Text}」。");
            RequireThemeBrush(FindExpiryText(view)!.Foreground, System.Windows.Application.Current.Resources,
                "Brush.Warning.Foreground", "跨过一天阈值后的到期时间");
            clock.Advance(TimeSpan.FromHours(23));
            DrainDispatcher();
            Require(FindExpiryText(view) is { IsVisible: true, Text: "CDK 还有 59 分钟过期" },
                $"跨过一小时阈值应显示分钟，实际为「{FindExpiryText(view)?.Text}」。");
            clock.Advance(TimeSpan.FromMinutes(58));
            DrainDispatcher();
            Require(FindExpiryText(view) is { IsVisible: true, Text: "CDK 还有 60 秒过期" },
                $"不足两分钟应显示秒，实际为「{FindExpiryText(view)?.Text}」。");
            clock.Advance(TimeSpan.FromSeconds(60));
            DrainDispatcher();
            Require(FindExpiryText(view) is { IsVisible: true, Text: "CDK 已过期，请续费后重试" },
                $"倒计时归零应切换为已过期，实际为「{FindExpiryText(view)?.Text}」。");
            RequireThemeBrush(FindExpiryText(view)!.Foreground, System.Windows.Application.Current.Resources,
                "Brush.Error.Foreground", "倒计时归零后的到期时间");

            // 7001 without timestamp shows expired (red) AND warning on both update-available (GitHub download works) and up-to-date.
            var dialogMessage = Named<TextBlock>(window.UpdateDialog, "ResultMessage");
            var dialogDownload = Named<WpfButton>(window.UpdateDialog, "DownloadUpdateButton");
            nextCheck = new TaskCompletionSource<EngineCheckResult>();
            var expiredWithUpdate = checkAction.ExecuteAsync();
            nextCheck.SetResult(new EngineCheckResult("1.0.0",
                new EngineUpdate("2.0.0", "新版本说明", "github-opaque"),
                UpdateSource.GitHub,
                Warning: "CDK 已过期，请续费或更换 CDK",
                CdkExpiresAtUtc: null,
                CdkExpired: true));
            PumpUntil(() => expiredWithUpdate.IsCompleted
                && FindExpiryText(view) is { IsVisible: true, Text: "CDK 已过期，请续费后重试" }
                && dialogDownload.IsVisible && dialogDownload.IsEnabled,
                "7001 无时间戳也应显示过期，且有更新时仍可从 GitHub 下载。");
            expiredWithUpdate.GetAwaiter().GetResult();
            RequireThemeBrush(FindExpiryText(view)!.Foreground, System.Windows.Application.Current.Resources,
                "Brush.Error.Foreground", "7001 过期");
            Require(dialogMessage.Text.Contains("CDK 已过期，请续费或更换 CDK", StringComparison.Ordinal)
                && cdkStatus.Text == "CDK 已过期，请续费或更换 CDK",
                "有更新时应在更新弹窗和设置页展示 CDK 错误提示。");

            ClickOnboarding(window, "DownloadUpdateButton");
            PumpUntil(() => prepareCalls.Count == 1 && prepareCalls[0] == "github-opaque",
                "CDK 出错时点击下载仍应从 GitHub 下载。");
            nextPrepare.SetCanceled();
            PumpUntil(() => dialogDownload.IsEnabled, "取消下载后应恢复空闲。");
            ClickOnboarding(window, "CloseUpdateButton");

            // Up-to-date with 7002 shows warning in both update dialog and settings page.
            nextCheck = new TaskCompletionSource<EngineCheckResult>();
            var invalidUpToDate = checkAction.ExecuteAsync();
            nextCheck.SetResult(new EngineCheckResult("1.0.0", null, UpdateSource.MirrorChyan,
                Warning: "CDK 错误，请检查输入是否正确"));
            PumpUntil(() => invalidUpToDate.IsCompleted && cdkStatus.Text == "CDK 错误，请检查输入是否正确",
                "已是最新时也必须展示 CDK 错误提示。");
            invalidUpToDate.GetAwaiter().GetResult();
            Require(dialogMessage.Text.Contains("CDK 错误，请检查输入是否正确", StringComparison.Ordinal)
                && FindExpiryText(view) is not { IsVisible: true },
                "已是最新时弹窗应保留 CDK 错误提示，且无时间戳时不显示旧到期时间。");
        }, beforeLoad: dir => EditInterface(dir, root => {
            root["label"] = "火影测试项目";
            root["mirrorchyan_rid"] = "SampleRid";
        }), checkForUpdate: (channel, cdk, _) => {
            checkCalls.Add((channel, cdk));
            return nextCheck.Task;
        }, prepareUpdate: (descriptor, _, _, _, _) => {
            prepareCalls.Add(descriptor);
            return nextPrepare.Task;
        }, scheduleClock: clock);

        // Reopen restores saved CDK (masked) and does NOT show cached expiry before any check.
        RunOnboardingScenario(logger, ridDirectory, (window, _) => {
            ClickOnboarding(window, "SettingsNavigationItem");
            var view = (SettingsView)window.FindName("SettingsView");
            var cdkBox = FindCdkBox(view)!;
            Require(cdkBox.Password == validCdk && !cdkBox.IsPasswordRevealed
                && FindExpiryText(view) is not { IsVisible: true },
                "重开后应恢复已保存的 CDK（默认掩码），且不缓存到期时间。");

            // Without a CDK the expiry row stays hidden, even when a result carries an expiry.
            cdkBox.Password = "";
            cdkBox.RaiseEvent(new WpfKeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(cdkBox)!, 0, Key.Enter) {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            });
            var recheck = SettingsActionFor(window, "update.check");
            PumpUntil(() => recheck.CanExecute(null), "清空 CDK 后的重查应结束。");
            Require(FindExpiryText(view) is not { IsVisible: true }, "未填写 CDK 时不得显示到期时间。");
        }, beforeLoad: dir => EditInterface(dir, root => {
            root["label"] = "火影测试项目";
            root["mirrorchyan_rid"] = "SampleRid";
        }), checkForUpdate: (_, _, _) => Task.FromResult(new EngineCheckResult("1.0.0", null, CdkExpired: true)));
    }

    private static void CaptureSettingsCdkScreenshots(MainWindow window, SettingsView view, WpfPasswordBox cdkBox)
    {
        var screenshots = Environment.GetEnvironmentVariable("BUNSHIN_PANEL_SCREENSHOTS");
        if (string.IsNullOrEmpty(screenshots)) {
            return;
        }
        Directory.CreateDirectory(screenshots);
        window.Width = 1180;
        window.Height = 760;
        var updatesIndex = SettingsPageFor(window).Sections.Select((section, index) => (section, index))
            .Single(pair => pair.section.Definition.Id == "updates").index;
        view.SectionNavigation.SelectedIndex = updatesIndex;
        cdkBox.BringIntoView();
        var themes = ((App)System.Windows.Application.Current).Themes;
        try {
            foreach (var (mode, suffix) in new[] { (AppThemeMode.Light, "light"), (AppThemeMode.Dark, "dark") }) {
                themes.Apply(mode);
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                SaveScreenshot(window, Path.Combine(screenshots, $"cdk-settings-{suffix}.png"));
                window.Activate();
                if (cdkBox.Focus() && cdkBox.IsKeyboardFocusWithin) {
                    window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    SaveScreenshot(window, Path.Combine(screenshots, $"cdk-settings-focused-{suffix}.png"));
                    view.CloseSettingsButton.Focus();
                }
                // The empty box shows whether the placeholder fits; the typed value is restored without committing.
                var password = cdkBox.Password;
                cdkBox.Password = "";
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                SaveScreenshot(window, Path.Combine(screenshots, $"cdk-settings-empty-{suffix}.png"));
                cdkBox.Password = password;
            }
        } finally {
            themes.Apply(AppThemeMode.Light);
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }

    private static void VerifyMirrorChyanCdkRevisionAndLeakGuards(AppLogger logger, string testDirectory)
    {
        var directory = Path.Combine(testDirectory, "cdk-revision-leak");
        var clock = new ScheduleTestClock();
        var checkCalls = new List<(UpdateChannel Channel, string? Cdk)>();
        var checkTasks = new Queue<TaskCompletionSource<EngineCheckResult>>();
        var prepareCalls = new List<string>();
        var installCalls = new List<string>();
        var prepare = new TaskCompletionSource<EnginePrepareResult>();
        var install = new TaskCompletionSource();
        var telemetryTransport = new GuiCapturingTransport();
        using var telemetry = new GuiTelemetry(telemetryTransport);
        telemetry.Configure(GuiTelemetryOptions);
        var logDirectory = Path.Combine(directory, "actual-logs");
        using var fileLogger = new AppLogger(logDirectory);

        const string oldCdk = "OLD-CDK-1111";
        const string newCdk = "NEW-CDK-2222";
        const string leakCdk = "SECRET-CDK-LEAK-3333";
        const string signedToken = "SIGNED_QUERY_SECRET_4444";

        RunOnboardingScenario(fileLogger, directory, (window, projectDirectory) => {
            ClickOnboarding(window, "SettingsNavigationItem");
            var view = (SettingsView)window.FindName("SettingsView");
            var cdkBox = SettingsVisualDescendants(view).OfType<WpfPasswordBox>()
                .Single(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk");
            TextBlock? ExpiryText() => SettingsVisualDescendants(view).OfType<TextBlock>()
                .SingleOrDefault(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk-expiry");
            var cdkStatus = SettingsVisualDescendants(view).OfType<TextBlock>()
                .Single(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk-status");
            var checkAction = SettingsActionFor(window, "update.check");
            var dialogDownload = Named<WpfButton>(window.UpdateDialog, "DownloadUpdateButton");
            var dialogInstall = Named<WpfButton>(window.UpdateDialog, "InstallUpdateButton");
            var cdkPath = Path.Combine(projectDirectory, "config", "mirrorchyan-cdk.dat");

            void CommitCdk(string value)
            {
                cdkBox.Password = value;
                cdkBox.RaiseEvent(new WpfKeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(cdkBox)!, 0, Key.Enter) {
                    RoutedEvent = UIElement.PreviewKeyDownEvent
                });
            }

            // 1. Seed initial CDK + expiry via idle auto-recheck.
            var firstCheck = new TaskCompletionSource<EngineCheckResult>();
            checkTasks.Enqueue(firstCheck);
            CommitCdk(oldCdk);
            PumpUntil(() => checkCalls.Count == 1 && checkCalls[0].Cdk == oldCdk, "初次填入 CDK 应自动重查。");
            firstCheck.SetResult(new EngineCheckResult("1.0.0", null, UpdateSource.MirrorChyan,
                CdkExpiresAtUtc: clock.GetUtcNow().AddDays(10)));
            PumpUntil(() => ExpiryText() is { IsVisible: true, Text: "CDK 还有 10 天过期" }, "应显示初始到期时间。");

            // 2. While check #2 is in flight with oldCdk, user edits CDK to newCdk:
            //    immediately clears old expiry, does NOT start check #3; late check #2 MUST NOT restore old expiry!
            var inflightCheck = new TaskCompletionSource<EngineCheckResult>();
            checkTasks.Enqueue(inflightCheck);
            var manualCheck = checkAction.ExecuteAsync();
            PumpUntil(() => checkCalls.Count == 2 && checkCalls[1].Cdk == oldCdk, "手动检查应开始。");
            ClickOnboarding(window, "CheckingCloseButton");
            Require(cdkBox.IsEnabled, "检查进行中仍应允许修改并保存 CDK。");
            CommitCdk(newCdk);
            PumpUntil(() => ExpiryText() is not { IsVisible: true }, "修改 CDK 后必须立即清掉旧到期时间。");
            Require(checkCalls.Count == 2, "检查进行中修改 CDK 只保存，不得补查。");

            inflightCheck.SetResult(new EngineCheckResult("1.0.0",
                new EngineUpdate("2.0.0", "notes", "desc-200"),
                UpdateSource.GitHub,
                Warning: "CDK 错误，请检查输入是否正确",
                CdkExpiresAtUtc: clock.GetUtcNow().AddDays(9)));
            PumpUntil(() => manualCheck.IsCompleted && checkAction.IsEnabled, "旧检查应完成。");
            manualCheck.GetAwaiter().GetResult();
            Require(ExpiryText() is not { IsVisible: true } && cdkStatus.Text == "",
                $"旧检查晚到不得恢复旧到期时间或旧 CDK 提示：expiry={ExpiryText()?.IsVisible}/{ExpiryText()?.Text} status={cdkStatus.Text}");

            // 3. Next manual check uses newCdk, writes back newCdk's expiry, and provides a downloadable update.
            var thirdCheck = new TaskCompletionSource<EngineCheckResult>();
            checkTasks.Enqueue(thirdCheck);
            var checkWithNew = checkAction.ExecuteAsync();
            PumpUntil(() => checkCalls.Count == 3 && checkCalls[2].Cdk == newCdk, "下次手动检查应带上新 CDK。");
            thirdCheck.SetResult(new EngineCheckResult("1.0.0",
                new EngineUpdate("2.0.0", "notes", "desc-200"),
                UpdateSource.GitHub,
                CdkExpiresAtUtc: clock.GetUtcNow().AddDays(20)));
            PumpUntil(() => checkWithNew.IsCompleted && ExpiryText() is { IsVisible: true, Text: "CDK 还有 20 天过期" },
                "对应最新 CDK 的检查结果应写回新到期时间。");
            checkWithNew.GetAwaiter().GetResult();

            // 4. Downloading in progress: changing CDK saves & clears old expiry, does NOT recheck or cancel download.
            ClickOnboarding(window, "DownloadUpdateButton");
            PumpUntil(() => prepareCalls.Count == 1, "下载应开始。");
            ClickOnboarding(window, "CloseUpdateButton");
            CommitCdk("DOWNLOADING-CDK-5555");
            PumpUntil(() => ExpiryText() is not { IsVisible: true }, "下载中修改 CDK 必须立即清掉旧到期时间。");
            Require(checkCalls.Count == 3 && !prepare.Task.IsCanceled,
                "下载进行中修改 CDK 只保存，不补查，不动当前下载。");

            // 5. Prepared update waiting to install: changing CDK saves, does NOT recheck, keeps prepared package installable.
            prepare.SetResult(new EnginePrepareResult("prepared-ref-200"));
            PumpUntil(() => dialogInstall.Visibility == Visibility.Visible && dialogInstall.IsEnabled,
                "下载完成后应进入待安装状态。");
            CommitCdk(leakCdk);
            Require(checkCalls.Count == 3 && dialogInstall.IsEnabled && ExpiryText() is not { IsVisible: true },
                "已有下好待安装的包时修改 CDK 只保存，不补查，不动已准备的包。");
            ClickOnboarding(window, "InstallUpdateButton");
            PumpUntil(() => installCalls.Count == 1 && installCalls[0] == "prepared-ref-200",
                "修改 CDK 后待安装的包必须仍可正常安装。");
            install.SetException(new IOException("模拟交接失败"));
            PumpUntil(() => dialogInstall.IsEnabled && checkAction.IsEnabled, "安装交接失败后应恢复空闲。");

            // 6. Fake leaky error & fake leaky warning containing CDK and signed URL: verify UI, logs, diagnostic ZIP, telemetry.
            var leakyErrorCheck = new TaskCompletionSource<EngineCheckResult>();
            checkTasks.Enqueue(leakyErrorCheck);
            var failing = checkAction.ExecuteAsync();
            var leakyException = new IOException($"curl failed for {leakCdk} https://cdn.example/pkg.zip?sig={signedToken}&cdk={Uri.EscapeDataString(leakCdk)}");
            leakyException.Data[UpdateEngineClient.DiagnosticsKey] =
                $"exit=1 code=network_error stderr=raw {leakCdk} https://cdn.example/pkg.zip?sig={signedToken}";
            leakyErrorCheck.SetException(leakyException);
            PumpUntil(() => failing.IsCompleted && checkAction.IsEnabled, "失败检查应结束。");
            failing.GetAwaiter().GetResult();
            var dialogMessage = Named<TextBlock>(window.UpdateDialog, "ResultMessage");
            foreach (var forbidden in new[] { leakCdk, Uri.EscapeDataString(leakCdk), signedToken, "sig=" }) {
                Require(!checkAction.Status.Contains(forbidden, StringComparison.OrdinalIgnoreCase)
                    && !dialogMessage.Text.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                    $"界面错误信息泄漏了 `{forbidden}`：{checkAction.Status} / {dialogMessage.Text}");
            }

            var linkAttempts = 0;
            // Closing update dialog reveals the settings page; clicking subscription link triggers a Windows-like
            // Process.Start failure containing the full query URL, which must NOT reach prompt UI, logs, or ZIP.
            ClickOnboarding(window, "CloseUpdateButton");
            var linkButton = SettingsVisualDescendants(view).OfType<WpfButton>()
                .Single(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk-link");
            var promptOverlay = Named<UIElement>(window, "PromptOverlay");
            var promptMessage = Named<TextBlock>(window.PromptDialog, "MessageText");
            var promptDetails = Named<System.Windows.Controls.TextBox>(window.PromptDialog, "DetailsText");
            var promptAction = Named<WpfButton>(window.PromptDialog, "ActionButton");
            for (var attempt = 0; attempt < 2; attempt++) {
                linkButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                PumpUntil(() => promptOverlay.Visibility == Visibility.Visible, "打开订阅链接失败应弹出错误提示。");
                linkAttempts++;
                foreach (var forbidden in new[] { "source=bunshin_settings", "?source=" }) {
                    Require(!promptMessage.Text.Contains(forbidden, StringComparison.OrdinalIgnoreCase)
                        && !promptDetails.Text.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                        $"打开订阅链接失败提示泄漏了 `{forbidden}`：{promptMessage.Text} / {promptDetails.Text}");
                }
                Require(promptMessage.Text.Contains("请检查默认浏览器设置。", StringComparison.Ordinal),
                    $"打开订阅链接失败仍应给出原因与处理指引：{promptMessage.Text}");
                promptAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                PumpUntil(() => promptOverlay.Visibility != Visibility.Visible, "关闭错误提示后应隐藏弹窗。");
            }
            Require(linkAttempts == 2, "应完成两次链接启动失败验证。");

            // Export diagnostic ZIP (with a clean updater.log alongside Bunshin log) and verify zero leakage.
            Directory.CreateDirectory(Path.Combine(projectDirectory, "logs"));
            File.WriteAllText(Path.Combine(projectDirectory, "logs", "updater.log"),
                "1700000000 check: type=\"error\" source=null code=\"network_error\" current=null target=null\n");
            var exported = new DiagnosticPackageExporter(fileLogger).Export(
                projectDirectory, logDirectory, "Sample", "1.0.0", new DateTime(2026, 11, 29, 18, 0, 0));
            using (var archive = ZipFile.OpenRead(exported.FirstVolume)) {
                Require(archive.Entries.All(entry => !entry.FullName.Contains("mirrorchyan-cdk", StringComparison.OrdinalIgnoreCase)),
                    "诊断包不得包含 CDK 配置文件。");
                foreach (var entry in archive.Entries) {
                    using var reader = new StreamReader(entry.Open());
                    var content = reader.ReadToEnd();
                    foreach (var forbidden in new[] { leakCdk, oldCdk, newCdk, signedToken, "sig=", "source=bunshin_settings", "?source=" }) {
                        Require(!content.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                            $"诊断包条目 {entry.FullName} 泄漏了 `{forbidden}`。");
                    }
                }
            }

            // Telemetry scrubber redacts saved CDK from unexpected UI exceptions.
            ThrowOnIsolatedDispatcher(telemetry, $"unexpected failure with {leakCdk}");
            Require(!telemetryTransport.Text.Contains(leakCdk, StringComparison.OrdinalIgnoreCase),
                "遥测上报内容不得包含 CDK。");

            // 7. Clearing CDK while idle deletes the file and triggers a single recheck with null CDK.
            var clearCheck = new TaskCompletionSource<EngineCheckResult>();
            checkTasks.Enqueue(clearCheck);
            CommitCdk("");
            PumpUntil(() => checkCalls.Count == 5 && checkCalls[4].Cdk is null,
                "空闲时清空 CDK 应删除文件并自动重查一次（不带 CDK）。");
            Require(!File.Exists(cdkPath), "清空 CDK 后磁盘文件必须删除。");
            clearCheck.SetResult(new EngineCheckResult("1.0.0", null, UpdateSource.MirrorChyan));
            PumpUntil(() => checkAction.IsEnabled, "清空后的重查应完成。");
        }, beforeLoad: dir => EditInterface(dir, root => root["mirrorchyan_rid"] = "SampleRid"),
            checkForUpdate: (channel, cdk, _) => {
                checkCalls.Add((channel, cdk));
                return checkTasks.Dequeue().Task;
            },
            prepareUpdate: (descriptor, _, _, _, _) => {
                prepareCalls.Add(descriptor);
                return prepare.Task;
            },
            installUpdate: reference => {
                installCalls.Add(reference);
                return install.Task;
            },
            scheduleClock: clock,
            telemetry: telemetry,
            openExternalLink: CreateFailingLinkOpener());
    }

    private static Action<Uri> CreateFailingLinkOpener()
    {
        var count = 0;
        return uri => {
            if (count++ == 0) {
                throw new System.ComponentModel.Win32Exception(1155,
                    $"An error occurred trying to start process '{uri.AbsoluteUri}' with working directory 'C:\\app'. No application is associated with the specified file for this operation.");
            }
            throw new InvalidOperationException($"启动链接失败：{uri.AbsoluteUri}");
        };
    }

    private static void VerifyUpdateWithoutDownloadPackage(AppLogger logger, string testDirectory)
    {
        var directory = Path.Combine(testDirectory, "update-no-download");
        var check = new TaskCompletionSource<EngineCheckResult>();
        var prepareCalls = new List<string>();
        var prepare = new TaskCompletionSource<EnginePrepareResult>();

        RunOnboardingScenario(logger, directory, (window, _) => {
            var checkAction = SettingsActionFor(window, "update.check");
            var sidebar = Named<ShellSidebar>(window, "Sidebar");
            var badge = Named<UIElement>(sidebar, "UpdateNavigationBadge");
            var stateTitle = Named<TextBlock>(window.UpdateDialog, "StateTitle");
            var targetVersion = Named<System.Windows.Documents.Run>(window.UpdateDialog, "TargetVersion");
            var resultMessage = Named<TextBlock>(window.UpdateDialog, "ResultMessage");
            var notesPanel = Named<UIElement>(window.UpdateDialog, "NotesPanel");
            var downloadButton = Named<WpfButton>(window.UpdateDialog, "DownloadUpdateButton");

            // New version without descriptor: shows version and no-download-link prompt, disables/hides download.
            var first = checkAction.ExecuteAsync();
            check.SetResult(new EngineCheckResult("1.0.0",
                new EngineUpdate("2.0.0", "新版本说明", Descriptor: null), UpdateSource.MirrorChyan));
            PumpUntil(() => first.IsCompleted && badge.IsVisible && resultMessage.IsVisible,
                "无下载链接的新版本检查应完成并展示提示。");
            first.GetAwaiter().GetResult();

            Require(stateTitle.Text == "发现新版本" && targetVersion.Text == "2.0.0"
                && notesPanel.Visibility == Visibility.Visible
                && resultMessage.Text == "无可用下载链接，请填写 CDK 或检查网络环境"
                && downloadButton.Visibility != Visibility.Visible && !downloadButton.IsEnabled,
                $"无下载包时应显示新版本和无可用下载链接提示，并隐藏/禁用下载按钮：{stateTitle.Text} / {resultMessage.Text}");

            downloadButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Require(prepareCalls.Count == 0, "无下载包时即使触发按钮事件也不得调用下载。");

            // Warning from MirrorChyan alongside no-download update is also visible.
            check = new TaskCompletionSource<EngineCheckResult>();
            var second = checkAction.ExecuteAsync();
            check.SetResult(new EngineCheckResult("1.0.0",
                new EngineUpdate("2.0.0", "新版本说明", Descriptor: null), UpdateSource.MirrorChyan,
                Warning: "CDK 错误，请检查输入是否正确"));
            PumpUntil(() => second.IsCompleted && resultMessage.IsVisible, "带错误提示的无下载包检查应完成。");
            second.GetAwaiter().GetResult();
            Require(resultMessage.Text.Contains("CDK 错误，请检查输入是否正确", StringComparison.Ordinal)
                && resultMessage.Text.Contains("无可用下载链接，请填写 CDK 或检查网络环境", StringComparison.Ordinal)
                && downloadButton.Visibility != Visibility.Visible && !downloadButton.IsEnabled,
                $"带 warning 的无下载包应同时显示提示且禁止下载：{resultMessage.Text}");

            // Up-to-date check with warning still shows up-to-date and warning.
            check = new TaskCompletionSource<EngineCheckResult>();
            var third = checkAction.ExecuteAsync();
            check.SetResult(new EngineCheckResult("1.0.0", null, UpdateSource.MirrorChyan,
                Warning: "CDK 已过期，请续费或更换 CDK"));
            PumpUntil(() => third.IsCompleted && resultMessage.IsVisible, "带 warning 的已是最新检查应完成。");
            third.GetAwaiter().GetResult();
            Require(stateTitle.Text == "已是最新版本"
                && resultMessage.Text.Contains("当前已是最新版本", StringComparison.Ordinal)
                && resultMessage.Text.Contains("CDK 已过期，请续费或更换 CDK", StringComparison.Ordinal),
                $"已是最新时应保留原有提示并附带 warning：{resultMessage.Text}");

            // Once a check returns a descriptor, download becomes available and passes the opaque descriptor.
            check = new TaskCompletionSource<EngineCheckResult>();
            var fourth = checkAction.ExecuteAsync();
            check.SetResult(new EngineCheckResult("1.0.0",
                new EngineUpdate("2.0.0", "新版本说明", Descriptor: "opaque-github"), UpdateSource.GitHub));
            PumpUntil(() => fourth.IsCompleted && downloadButton.IsVisible && downloadButton.IsEnabled,
                "具备 descriptor 时应开放下载按钮。");
            fourth.GetAwaiter().GetResult();
            Require(resultMessage.Visibility != Visibility.Visible,
                $"普通可下载更新不应显示无下载链接提示：{resultMessage.Text}");

            ClickOnboarding(window, "DownloadUpdateButton");
            PumpUntil(() => prepareCalls.Count == 1 && prepareCalls[0] == "opaque-github",
                "点击下载必须传递 descriptor。");
            prepare.SetCanceled();
            PumpUntil(() => downloadButton.IsVisible && downloadButton.IsEnabled, "取消下载后应恢复下载按钮。");
        }, checkForUpdate: (_, _, _) => check.Task,
            prepareUpdate: (descriptor, _, _, _, _) => { prepareCalls.Add(descriptor); return prepare.Task; });
    }

    private static void VerifyUpdateDownloadSource(AppLogger logger, string testDirectory)
    {
        var prepareCalls = new List<(string Descriptor, string? Cdk)>();
        var installCalls = new List<string>();
        IProgress<EngineProgress>? reporter = null;
        var prepare = new TaskCompletionSource<EnginePrepareResult>();
        var checkCount = 0;
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "update-download-source"), (window, _) => {
            ClickOnboarding(window, "SettingsNavigationItem");
            var view = (SettingsView)window.FindName("SettingsView");
            var cdkBox = SettingsVisualDescendants(view).OfType<WpfPasswordBox>()
                .Single(control => AutomationProperties.GetAutomationId(control) == "mirrorchyan-cdk");
            cdkBox.Password = "CDK-SOURCE-1234";
            cdkBox.RaiseEvent(new WpfKeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(cdkBox)!, 0,
                Key.Enter) { RoutedEvent = UIElement.PreviewKeyDownEvent });
            PumpUntil(() => checkCount == 1, "填入 CDK 后应自动重查。");
            var checkAction = SettingsActionFor(window, "update.check");
            var stateTitle = Named<TextBlock>(window.UpdateDialog, "StateTitle");
            var versionSummary = Named<TextBlock>(window.UpdateDialog, "VersionSummary");
            var resultMessage = Named<TextBlock>(window.UpdateDialog, "ResultMessage");
            var installButton = Named<WpfButton>(window.UpdateDialog, "InstallUpdateButton");
            var badge = Named<UIElement>(Named<ShellSidebar>(window, "Sidebar"), "UpdateNavigationBadge");
            void Recheck()
            {
                var check = checkAction.ExecuteAsync();
                PumpUntil(() => check.IsCompleted, "检查应完成。");
                check.GetAwaiter().GetResult();
            }

            // Mirror酱 is the source with the current CDK; a newer version found while downloading replaces the shown one.
            Recheck();
            ClickOnboarding(window, "DownloadUpdateButton");
            PumpUntil(() => prepareCalls.Count == 1, "点击下载应调用下载接缝。");
            Require(prepareCalls[0] == ("opaque-mirror", "CDK-SOURCE-1234"), $"下载应带上描述符与当前 CDK：{prepareCalls[0]}");
            reporter!.Report(new EngineProgress("source", 0, 0, 0, UpdateSource.MirrorChyan, "2.1.0", "2.1 说明"));
            reporter.Report(new EngineProgress("download", 1048576, 2097152, 1048576));
            PumpUntil(() => resultMessage.Text == "通过 Mirror酱 CDN 下载" && stateTitle.Text == "正在下载 2.1.0",
                $"下载中应显示 Mirror酱 来源与实际版本：{stateTitle.Text} / {resultMessage.Text}");
            reporter.Report(new EngineProgress("source", 0, 0, 0, UpdateSource.GitHub, "2.1.0", null,
                "Mirror酱 拒绝了下载请求"));
            PumpUntil(() => resultMessage.Text == "Mirror酱 拒绝了下载请求\n通过 海外渠道（GitHub）下载",
                $"换源后应显示回退原因与 GitHub 来源：{resultMessage.Text}");
            prepare.SetResult(new EnginePrepareResult("ref-2.1.0", "2.1.0", "2.1 说明", UpdateSource.GitHub,
                "Mirror酱 拒绝了下载请求"));
            PumpUntil(() => installButton.IsVisible && installButton.IsEnabled, "准备完成后应可安装。");
            Require(stateTitle.Text == "更新已就绪" && versionSummary.Text == "版本 2.1.0",
                $"就绪时应显示实际下载的版本：{versionSummary.Text}");
            ClickOnboarding(window, "InstallUpdateButton");
            PumpUntil(() => installCalls.Count == 1, "安装应使用准备好的引用。");
            Require(installCalls[0] == "ref-2.1.0", "安装应使用准备好的引用。");

            // The final result corrects a version whose source progress never arrived.
            Recheck();
            prepare = new TaskCompletionSource<EnginePrepareResult>();
            prepare.SetResult(new EnginePrepareResult("ref-2.2.0", "2.2.0", "2.2 说明", UpdateSource.MirrorChyan));
            ClickOnboarding(window, "DownloadUpdateButton");
            PumpUntil(() => installButton.IsVisible && installButton.IsEnabled, "第二次准备完成后应可安装。");
            Require(versionSummary.Text == "版本 2.2.0", $"终态应校正未收到的版本：{versionSummary.Text}");

            // Mirror酱's latest is not newer than the installed version: the dialog says so and offers no install.
            Recheck();
            prepare = new TaskCompletionSource<EnginePrepareResult>();
            prepare.SetResult(new EnginePrepareResult(null, Source: UpdateSource.MirrorChyan));
            ClickOnboarding(window, "DownloadUpdateButton");
            PumpUntil(() => stateTitle.Text == "已是最新版本", $"下载时已是最新应提示：{stateTitle.Text}");
            Require(installButton.Visibility != Visibility.Visible && !badge.IsVisible
                && checkAction.Status == "当前已是最新版本", "已是最新时不应提供安装或更新标记。");
        }, beforeLoad: directory => EditInterface(directory, root => root["mirrorchyan_rid"] = "SampleRid"),
            checkForUpdate: (_, _, _) => {
                checkCount++;
                return Task.FromResult(new EngineCheckResult("1.0.0",
                    new EngineUpdate("2.0.0", "2.0 说明", "opaque-mirror"), UpdateSource.MirrorChyan));
            },
            prepareUpdate: (descriptor, _, cdk, progress, _) => {
                prepareCalls.Add((descriptor, cdk));
                reporter = progress;
                return prepare.Task;
            },
            installUpdate: reference => {
                installCalls.Add(reference);
                return Task.FromException(new IOException("交接失败"));
            });
    }

    private static void VerifyDebugVersionDisablesUpdates(AppLogger logger, string testDirectory)
    {
        static bool HasVisibleUpdateEntry(SettingsView view, SettingsAction checkAction) =>
            SettingsVisualDescendants(view).OfType<Wpf.Ui.Controls.ToggleSwitch>().Any(control =>
                control.IsVisible && System.Windows.Automation.AutomationProperties.GetAutomationId(control)
                    == "startup-update-check")
            || SettingsVisualDescendants(view).OfType<System.Windows.Controls.ComboBox>().Any(control =>
                control.IsVisible && System.Windows.Automation.AutomationProperties.GetAutomationId(control)
                    == "update-channel")
            || SettingsVisualDescendants(view).OfType<WpfButton>().Any(button =>
                button.IsVisible && (button.Command == checkAction
                    || System.Windows.Automation.AutomationProperties.GetAutomationId(button) == "check-update"));

        static void AssertDebugUpdateUi(MainWindow window, SettingsView view, string expectedVersion, ref int checks)
        {
            var sidebar = Named<ShellSidebar>(window, "Sidebar");
            var updateNav = Named<UIElement>(sidebar, "UpdateNavigationItem");
            var overlay = Named<UIElement>(window, "UpdateOverlay");
            var checkAction = SettingsActionFor(window, "update.check");
            Require(checks == 0, $"调试版本 {expectedVersion} 不得调用更新检查。");
            Require(!updateNav.IsVisible
                && !Named<UIElement>(sidebar, "UpdateNavigationBadge").IsVisible
                && !Named<UIElement>(sidebar, "UpdateNavigationLoading").IsVisible
                && !Named<UIElement>(sidebar, "UpdateNavigationCornerDot").IsVisible,
                $"调试版本 {expectedVersion} 侧栏不得显示更新入口或更新提示。");
            ClickOnboarding(window, "UpdateNavigationItem");
            Require(!overlay.IsVisible && checks == 0, $"调试版本 {expectedVersion} 不得打开更新弹窗或触发检查。");
            checkAction.ExecuteAsync().GetAwaiter().GetResult();
            Require(!overlay.IsVisible && checks == 0, $"调试版本 {expectedVersion} 通过设置动作也不能打开更新弹窗或触发检查。");

            var visibleTexts = SettingsVisualDescendants(view).OfType<TextBlock>()
                .Where(text => text.IsVisible).Select(text => text.Text).ToArray();
            Require(visibleTexts.Contains(expectedVersion), $"调试版本 {expectedVersion} 设置页更新分区应显示当前版本。");
            Require(visibleTexts.Count(text => text == "当前为调试版本，已禁用自动更新功能") == 1,
                $"调试版本 {expectedVersion} 设置页更新分区应显示调试版本禁用自动更新说明，且不应重复出现在其他分区。");
            Require(!HasVisibleUpdateEntry(view, checkAction) && !checkAction.CanExecute(null),
                $"调试版本 {expectedVersion} 设置页不得保留任何发起或配置自动更新检查的入口。");
        }

        // Debug versions at startup (below 1.0.0 and non-beta/rc prereleases) must never invoke the check or prepare seam.
        var prepares = 0;
        foreach (var (name, version) in new[] { ("below-1", "0.9.9"), ("ci-pre", "v1.2.3-ci.4") }) {
            var checks = 0;
            RunOnboardingScenario(logger, Path.Combine(testDirectory, $"debug-{name}"), (window, directory) => {
                ClickOnboarding(window, "SettingsNavigationItem");
                var view = (SettingsView)window.FindName("SettingsView");
                AssertDebugUpdateUi(window, view, version, ref checks);
                window.SetExitInProgress(true);
                window.SetExitInProgress(false);
                AssertDebugUpdateUi(window, view, version, ref checks);

                if (name == "below-1") {
                    foreach (var other in new[] {
                        "v0.0.1", "v0.9.9-beta.1", "0.1.0-rc.1", "1.0.0-alpha.1", "1.0.0-dev",
                        "1.0.0-alpha.beta", "1.0.0-beta.ci.1", "DEBUG_VERSION"
                    }) {
                        EditInterface(directory, root => root["version"] = other);
                        InvokeOnboarding(window, "LoadProject");
                        window.UpdateLayout();
                        AssertDebugUpdateUi(window, view, other, ref checks);
                    }
                }
            }, beforeLoad: directory => EditInterface(directory, root => root["version"] = version),
                checkForUpdate: (_, _, _) => {
                    checks++;
                    return Task.FromResult(new EngineCheckResult(version, new EngineUpdate("9.0.0", "notes", "opaque")));
                },
                prepareUpdate: (_, _, _, _, _) => {
                    prepares++;
                    return Task.FromResult(new EnginePrepareResult("ref"));
                }, checkOnStartup: true);
        }
        Require(prepares == 0, "调试版本不得调用更新准备。");

        // Formal, beta and rc versions retain startup check, sidebar badge, update dialog and settings controls.
        foreach (var (name, version) in new[] {
            ("release", "1.0.0"), ("beta", "v1.2.3-beta.1"), ("rc", "v2.0.0-rc.1")
        }) {
            var checks = 0;
            RunOnboardingScenario(logger, Path.Combine(testDirectory, $"supported-{name}"), (window, directory) => {
                var sidebar = Named<ShellSidebar>(window, "Sidebar");
                var updateNav = Named<UIElement>(sidebar, "UpdateNavigationItem");
                var badge = Named<UIElement>(sidebar, "UpdateNavigationBadge");
                PumpUntil(() => checks == 1 && badge.IsVisible,
                    $"非调试版本 {version} 启动时应检查更新并在侧栏提示新版本。");
                Require(updateNav.IsVisible, $"非调试版本 {version} 应保留侧栏更新入口。");
                ClickOnboarding(window, "UpdateNavigationItem");
                Require(Named<UIElement>(window, "UpdateOverlay").IsVisible, $"非调试版本 {version} 应可打开更新弹窗。");
                ClickOnboarding(window, "CloseUpdateButton");

                ClickOnboarding(window, "SettingsNavigationItem");
                var view = (SettingsView)window.FindName("SettingsView");
                var checkAction = SettingsActionFor(window, "update.check");
                var visibleTexts = SettingsVisualDescendants(view).OfType<TextBlock>()
                    .Where(text => text.IsVisible).Select(text => text.Text).ToArray();
                Require(visibleTexts.Contains(version)
                    && !visibleTexts.Contains("当前为调试版本，已禁用自动更新功能")
                    && HasVisibleUpdateEntry(view, checkAction) && checkAction.CanExecute(null)
                    && SettingsVisualDescendants(view).OfType<System.Windows.Controls.ComboBox>().Any(control =>
                        control.IsVisible && System.Windows.Automation.AutomationProperties.GetAutomationId(control)
                            == "update-channel"),
                    $"非调试版本 {version} 设置页应保留更新开关、更新频道和检查按钮，且不显示调试版本提示。");

                if (name == "release") {
                    foreach (var variant in new[] { "v1.2.3+sha.abc", "1.0.0-beta", "1.0.0-rc" }) {
                        EditInterface(directory, root => root["version"] = variant);
                        InvokeOnboarding(window, "LoadProject");
                        window.UpdateLayout();
                        Require(updateNav.IsVisible && checkAction.CanExecute(null)
                            && HasVisibleUpdateEntry(view, checkAction),
                            $"正式/公测/候选版本 {variant} 应保持自动更新可用。");
                    }
                }
            }, beforeLoad: directory => EditInterface(directory, root => root["version"] = version),
                checkForUpdate: (_, _, _) => {
                    checks++;
                    return Task.FromResult(new EngineCheckResult(version, new EngineUpdate("9.0.0", "notes", "opaque")));
                }, checkOnStartup: true);
        }
    }

    // The list must lead to every section, and scrolling must move the highlight back with the content.
    private static void VerifySettingsNavigation(AppLogger logger, string testDirectory)
    {
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "settings-navigation"), (window, _) => {
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            ClickOnboarding(window, "SettingsNavigationItem");
            var view = (SettingsView)window.FindName("SettingsView");
            var list = view.SectionNavigation;
            var scroller = (ScrollViewer)view.FindName("SectionScroller");
            var sections = SettingsPageFor(window).Sections;
            Require(list.SelectedIndex == 0, "进入设置时目录应选中第一个分类。");

            double HeadingTop(int index) => SettingsVisualDescendants(scroller).OfType<TextBlock>()
                .First(text => text.Text == sections[index].Definition.Title)
                .TranslatePoint(default, scroller).Y;
            foreach (var index in Enumerable.Range(0, sections.Count).Reverse()) {
                list.SelectedIndex = index;
                PumpUntil(() => HeadingTop(index) is >= 0 and <= 60,
                    $"点击目录“{sections[index].Definition.Title}”应滚动到该分类。");
                Require(list.SelectedIndex == index, "目录跳转后不能被滚动跟随改回其他分类。");
            }
            scroller.ScrollToEnd();
            PumpUntil(() => list.SelectedIndex == sections.Count - 1, "滚动到底部时目录应选中最后一个分类。");
            scroller.ScrollToTop();
            PumpUntil(() => list.SelectedIndex == 0, "滚动回顶部时目录应选中第一个分类。");
            var first = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            first.Focus();
            PumpUntilFocus(() => first.IsKeyboardFocused, "测试前提：目录项应持有键盘焦点。");
            first.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(first), 0, System.Windows.Input.Key.Down) {
                RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent
            });
            PumpUntil(() => list.SelectedIndex == 1 && HeadingTop(1) is >= 0 and <= 60,"方向键应能切换目录并滚动到该分类。");
            if (Environment.GetEnvironmentVariable("BUNSHIN_SUPPORT_QA_DIR") is { Length: > 0 } output) {
                window.Width = 1180;
                window.Height = 760;
                PumpOnboarding();
                Directory.CreateDirectory(output);
                SaveScreenshot(window, Path.Combine(output, "settings-default.png"));
            }
        });
    }

    // Failure details reach the log but never the status the user reads.
    private static void VerifyUpdateLog(string testDirectory)
    {
        using var logger = new AppLogger(Path.Combine(testDirectory, "update-log"));
        var written = new List<string>();
        logger.EntryWritten += (_, entry) => written.Add(entry.Message);
        void Expect(string failure, params string[] lines)
        {
            Require(lines.All(line => written.Any(text => text.StartsWith(line, StringComparison.Ordinal))),
                $"{failure}：{string.Join(" | ", written)}");
            written.Clear();
        }
        static IOException EngineFailure()
        {
            var failure = new IOException("界面文字");
            failure.Data[UpdateEngineClient.DiagnosticsKey] = "exit=1 code=network_error";
            return failure;
        }

        var check = new TaskCompletionSource<EngineCheckResult>();
        var prepare = new TaskCompletionSource<EnginePrepareResult>();
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "update-log-window"), (window, _) => {
            var action = SettingsActionFor(window, "update.check");
            var finished = action.ExecuteAsync();
            check.SetException(EngineFailure());
            PumpOnboarding();
            finished.GetAwaiter().GetResult();
            Expect("检查失败应写出 Engine 诊断", "检查更新 | enter", "检查更新 | leave, ",
                "检查更新失败 [engine=exit=1 code=network_error]");
            Require(action.Status == "界面文字", $"诊断不应出现在界面：{action.Status}");

            check = new TaskCompletionSource<EngineCheckResult>();
            check.SetResult(new EngineCheckResult("7.8.9", new EngineUpdate("8.0.0", "notes", "opaque"),
                UpdateSource.GitHub, Warning: "CDK 错误",
                Diagnostics: "check fallback=github reason=resource_not_found mirrorchyan_code=8001"));
            action.ExecuteAsync().GetAwaiter().GetResult();
            PumpOnboarding();
            Expect("检查完成应写出更新来源、下载状态、提示与回退诊断",
                "检查更新完成 [current=7.8.9] [target=8.0.0] [source=github] [download=available] [warning=CDK 错误] [engine=check fallback=github reason=resource_not_found mirrorchyan_code=8001]");

            ClickOnboarding(window, "DownloadUpdateButton");
            prepare.SetException(EngineFailure());
            PumpOnboarding();
            Expect("准备失败应写目标版本、下载量和诊断", "准备更新 [target=8.0.0] | enter",
                "准备更新失败 [target=8.0.0] [downloaded=10/20] [engine=exit=1 code=network_error]");
            Require(Named<TextBlock>(window.UpdateDialog, "UpdateDownloadStatus").Text == "界面文字", "诊断不应出现在下载状态中。");

            // Progress<T> posts its callback, so a prepare that ends at once finishes before that callback has run.
            prepare = new TaskCompletionSource<EnginePrepareResult>();
            prepare.SetException(EngineFailure());
            ClickOnboarding(window, "DownloadUpdateButton");
            Expect("立即失败时也应写出已报告的下载量",
                "准备更新失败 [target=8.0.0] [downloaded=10/20] [engine=exit=1 code=network_error]");


        }, checkForUpdate: (_, _, _) => check.Task, prepareUpdate: (descriptor, _, _, progress, cancellation) => {
            Require(descriptor == "opaque", "准备更新应使用检查结果的描述符。");
            progress.Report(new EngineProgress("download", 10, 20, 5));
            var current = prepare;
            cancellation.Register(() => current.TrySetCanceled(cancellation));
            return current.Task;
        });
    }

    private static IEnumerable<DependencyObject> SettingsVisualDescendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++) {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in SettingsVisualDescendants(child)) {
                yield return descendant;
            }
        }
    }

    private static SettingsPageModel SettingsPageFor(MainWindow window)
        => (SettingsPageModel)((SettingsView)window.FindName("SettingsView")).DataContext;

    private static SettingsAction SettingsActionFor(MainWindow window, string actionId)
        => SettingsPageFor(window).Sections.SelectMany(section => section.Items)
            .Single(item => item.Definition.ActionId == actionId).Action!;

    private static WpfButton SettingsButtonFor(MainWindow window, string actionId)
        => SettingsVisualDescendants((SettingsView)window.FindName("SettingsView")).OfType<WpfButton>()
            .Single(button => button.Command == SettingsActionFor(window, actionId));
}
