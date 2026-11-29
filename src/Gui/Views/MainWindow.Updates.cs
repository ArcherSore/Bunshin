using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using Gui.Infrastructure;
using Gui.Settings;
using Updates;

namespace Gui.Views;

public partial class MainWindow
{
    private readonly Func<UpdateChannel, string?, CancellationToken, Task<EngineCheckResult>> _checkForUpdate;
    private readonly Func<string, UpdateChannel, string?, IProgress<EngineProgress>, CancellationToken,
        Task<EnginePrepareResult>> _prepareUpdate;
    private CancellationTokenSource? _updateCancellation;
    private EngineCheckResult? _updateCheck;
    private string? _preparedReference;
    private bool _preparingUpdate;
    private UpdateSource? _downloadSource;
    private string? _downloadReason;
    private bool _updateBusy;
    private IInputElement? _updatePreviousFocus;
    private long _cdkRevision;
    private DateTimeOffset? _cdkExpiresAtUtc;
    private bool _cdkExpired;
    private ITimer? _cdkExpiryTimer;
    private readonly SlowDownloadMonitor _slowDownload;
    // The running download attempt was started without a CDK, so it comes from GitHub.
    private bool _downloadingWithoutCdk;
    // Set when a CDK entered during such a download cancels it so the download can continue from a re-check.
    private bool _sourceSwitchRequested;
    // Why the download stayed on GitHub after that re-check; shown until the download ends.
    private string? _switchReason;

    private const string SwitchFallbackReason = "暂时无法从 Mirror酱 下载，继续从 GitHub 下载";

    private UpdateCheckState _updateCheckState;
    private string? _renderedUpdateNotes;
    private string _updateOperationStatus = "";

    // Presentation only; download, preparation and installation retain their existing operation gates.
    private enum UpdateCheckState
    {
        Idle, Checking, UpToDate, UpdateAvailable, CheckFailed
    }

    private bool IsDebugProjectVersion => IsDebugVersion(_projectPlan?.ProjectVersion);
    private bool HasMirrorChyanRid => _projectPlan?.HasMirrorChyanRid == true;

    // Local check aligned with UpdateEngine's SemVer rules: below 1.0.0, prerelease outside beta/rc, or non-SemVer
    // placeholders like DEBUG_VERSION are treated as debug versions. Missing/empty versions are left to Update Engine.
    internal static bool IsDebugVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) {
            return false;
        }
        var text = version.Trim();
        if (text[0] is 'v' or 'V') {
            text = text[1..];
        }
        var plus = text.IndexOf('+');
        if (plus >= 0) {
            var metadata = text[(plus + 1)..];
            if (metadata.Contains('+') || !IsValidVersionIdentifiers(metadata, disallowLeadingZeroNumber: false)) {
                return true;
            }
            text = text[..plus];
        }
        string[]? prerelease = null;
        var dash = text.IndexOf('-');
        if (dash >= 0) {
            var pre = text[(dash + 1)..];
            if (!IsValidVersionIdentifiers(pre, disallowLeadingZeroNumber: true)) {
                return true;
            }
            prerelease = pre.Split('.');
            text = text[..dash];
        }
        var core = text.Split('.');
        if (core.Length != 3 || !core.All(part => IsAsciiDigits(part) && (part.Length == 1 || part[0] != '0'))) {
            return true;
        }
        if (core[0] == "0") {
            return true;
        }
        return prerelease is not null && !IsBetaOrRcPrerelease(prerelease);
    }

    private static bool IsAsciiDigits(string value) => value.Length > 0 && value.All(char.IsAsciiDigit);

    private static bool IsValidVersionIdentifiers(string value, bool disallowLeadingZeroNumber) =>
        value.Split('.').All(part => part.Length > 0
            && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            && !(disallowLeadingZeroNumber && IsAsciiDigits(part) && part.Length > 1 && part[0] == '0'));

    private static bool IsBetaOrRcPrerelease(string[] prerelease)
    {
        var head = prerelease[0];
        var prefixLength = head.StartsWith("beta", StringComparison.OrdinalIgnoreCase) ? 4
            : head.StartsWith("rc", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        if (prefixLength == 0 || (head.Length > prefixLength && !IsAsciiDigits(head[prefixLength..]))) {
            return false;
        }
        return prerelease.Skip(1).All(IsAsciiDigits);
    }

    private void RefreshProjectUpdateVersion()
    {
        _settings.CurrentVersion.Text = _projectPlan?.ProjectVersion ?? "—";
        UpdateUpdaterControls();
    }

    private void InitializeUpdates()
    {
        UpdateDialog.CloseUpdateButton.Click += CloseUpdate_Click;
        UpdateDialog.CheckingCloseButton.Click += CloseUpdate_Click;
        UpdateDialog.LaterUpdateButton.Click += CloseUpdate_Click;
        UpdateDialog.DialogCheckUpdateButton.Click += CheckUpdate_Click;
        UpdateDialog.ReleaseNotesButton.Click += ReleaseNotes_Click;
        UpdateDialog.DownloadUpdateButton.Click += DownloadUpdate_Click;
        UpdateDialog.CancelDownloadButton.Click += CancelDownload_Click;
        UpdateDialog.InstallUpdateButton.Click += InstallUpdate_Click;
        UpdateDialog.OtherChannelButton.Click += OtherChannel_Click;
        _settings.UpdateChannelChanged += OnUpdateChannelChanged;
        _settings.MirrorChyanCdkChanged += OnMirrorChyanCdkChanged;
        RegisterCdkTelemetryRedaction(_settings.MirrorChyanCdkValue);

        _settings.CurrentVersion.Text = _projectPlan?.ProjectVersion ?? "—";
        var debugVersion = IsDebugProjectVersion;
        if (debugVersion) {
            _logger.Info($"当前为调试版本，已禁用自动更新{AppLogger.Field("version", _projectPlan?.ProjectVersion)}");
        }
        try {
            _settings.LoadUpdatePreference();
            if (!debugVersion && _settings.CheckOnStartup.Value) {
                _ = CheckUpdateAsync();
            }
        } catch (Exception exception) {
            _logger.Warn("更新初始化不可用。", exception);
            if (!debugVersion) {
                _updateCheckState = UpdateCheckState.CheckFailed;
                _settings.CheckUpdate.Status = "暂时无法检查更新，请确认使用完整发布包后重试。";
            }
        }
        UpdateUpdaterControls();
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
        => await _settings.CheckUpdate.ExecuteAsync();

    private async Task CheckUpdateFromSettingsAsync()
    {
        if (IsDebugProjectVersion) {
            return;
        }
        OpenUpdateDialog();
        await CheckUpdateAsync();
    }

    private async Task CheckUpdateAsync()
    {
        if (IsDebugProjectVersion || _updateBusy || _exitInProgress) {
            return;
        }
        _updateBusy = true;
        _updateCancellation = new CancellationTokenSource();
        _updateCheck = null;
        _preparedReference = null;
        _updateCheckState = UpdateCheckState.Checking;
        _updateOperationStatus = "";
        RefreshUpdateNotes();
        UpdateUpdaterControls();
        _settings.CheckUpdate.Status = "正在检查更新…";
        var hasRid = HasMirrorChyanRid;
        var cdk = hasRid && _settings.MirrorChyanCdkValue.Length > 0 ? _settings.MirrorChyanCdkValue : null;
        var checkCdkRevision = _cdkRevision;
        try {
            using var scope = _logger.Scope("检查更新");
            var result = LogCheckResult(
                await _checkForUpdate(_settings.SelectedUpdateChannel, cdk, _updateCancellation.Token), cdk);
            if (_exitInProgress) {
                _updateCheckState = UpdateCheckState.Idle;
                return;
            }
            _updateCheck = ApplyCdkCheckResult(result, checkCdkRevision);
            _settings.CurrentVersion.Text = result.CurrentVersion;
            _updateCheckState = result.Update is null
                ? UpdateCheckState.UpToDate : UpdateCheckState.UpdateAvailable;
            _settings.CheckUpdate.Status = result.Update is null ? "当前已是最新版本"
                : result.Update.Descriptor is { Length: > 0 } ? "发现新版本，可查看更新。"
                : $"发现新版本，{SoftwareUpdateDialog.NoDownloadLinkMessage}";
            RefreshUpdateNotes();
        } catch (OperationCanceledException) when (_exitInProgress) {
            // Exiting cancels this optional operation; it does not alter the runtime shutdown path.
            _logger.Debug("退出时取消了检查更新。");
            _updateCheckState = UpdateCheckState.Idle;
        } catch (Exception exception) {
            var scrubbedMessage = LogCheckFailure(exception, cdk);
            _updateCheckState = UpdateCheckState.CheckFailed;
            if (!_exitInProgress) {
                _settings.CheckUpdate.Status = exception is IOException or InvalidDataException
                    ? scrubbedMessage : "检查更新失败，请确认 Update Engine 可运行后重试。";
            }
        } finally {
            _updateCancellation.Dispose();
            _updateCancellation = null;
            _updateBusy = false;
            UpdateUpdaterControls();
        }
    }

    // Logs a finished check and returns it with the Engine's text scrubbed of the CDK.
    private EngineCheckResult LogCheckResult(EngineCheckResult result, string? cdk)
    {
        var warning = result.Warning is null ? null : UpdateEngineClient.ScrubSensitiveText(result.Warning, cdk);
        var diagnostics = result.Diagnostics is null
            ? null : UpdateEngineClient.ScrubSensitiveText(result.Diagnostics, cdk);
        _logger.Info($"检查更新完成{AppLogger.Field("current", result.CurrentVersion)}"
            + AppLogger.Field("target", result.Update?.Version)
            + AppLogger.Field("source", FormatUpdateSource(result.Source))
            + AppLogger.Field("download", result.Update is null ? null
                : result.Update.Descriptor is { Length: > 0 } ? "available" : "unavailable")
            + AppLogger.Field("warning", warning)
            + AppLogger.Field("engine", diagnostics));
        return result with { Warning = warning, Diagnostics = diagnostics };
    }

    // Shows the CDK warning and expiry only when the check used the CDK saved now; otherwise drops the warning.
    private EngineCheckResult ApplyCdkCheckResult(EngineCheckResult result, long checkCdkRevision)
    {
        if (checkCdkRevision != _cdkRevision) {
            return result with { Warning = null };
        }
        _cdkExpiresAtUtc = HasMirrorChyanRid ? result.CdkExpiresAtUtc : null;
        _cdkExpired = HasMirrorChyanRid && result.CdkExpired;
        _settings.MirrorChyanCdk.Status = HasMirrorChyanRid ? (result.Warning ?? "") : "";
        RefreshCdkExpiryDisplay();
        return result;
    }

    // Logs a failed check without the CDK and returns the scrubbed message.
    private string LogCheckFailure(Exception exception, string? cdk)
    {
        var scrubbedMessage = UpdateEngineClient.ScrubSensitiveText(exception.Message, cdk);
        var scrubbedDiagnostics = UpdateEngineClient.Diagnostics(exception) is { } diagnostics
            ? UpdateEngineClient.ScrubSensitiveText(diagnostics, cdk) : null;
        if (!string.Equals(scrubbedMessage, exception.Message, StringComparison.Ordinal)) {
            _logger.Warn($"检查更新失败{AppLogger.Field("engine", scrubbedDiagnostics)}"
                + $" ({exception.GetType().Name}: {scrubbedMessage})");
        } else {
            _logger.Warn($"检查更新失败{AppLogger.Field("engine", scrubbedDiagnostics)}", exception);
        }
        return scrubbedMessage;
    }

    private string? CurrentCdk =>
        HasMirrorChyanRid && _settings.MirrorChyanCdkValue.Length > 0 ? _settings.MirrorChyanCdkValue : null;

    private static Task<EngineCheckResult> CheckWithEngineAsync(
        UpdateChannel channel, string? cdk, CancellationToken cancellation)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, UpdateEngineClient.FileName);
        var engine = new UpdateEngineClient(new ProcessStartInfo(executable) {
            WorkingDirectory = AppContext.BaseDirectory
        });
        return engine.CheckAsync(AppContext.BaseDirectory, channel, cancellation, cdk);
    }

    private static Task<EnginePrepareResult> PrepareWithEngineAsync(string descriptor, UpdateChannel channel,
        string? cdk, IProgress<EngineProgress> progress, CancellationToken cancellation)
    {
        var engine = new UpdateEngineClient(new ProcessStartInfo(
            Path.Combine(AppContext.BaseDirectory, UpdateEngineClient.FileName)) {
            WorkingDirectory = AppContext.BaseDirectory
        });
        return engine.PrepareAsync(AppContext.BaseDirectory, descriptor, channel, progress, cancellation, cdk);
    }

    private static string EngineDiagnostics(Exception exception) =>
        AppLogger.Field("engine", UpdateEngineClient.Diagnostics(exception));

    private static string? FormatUpdateSource(UpdateSource? source) => source switch {
        UpdateSource.GitHub => "github",
        UpdateSource.MirrorChyan => "mirrorchyan",
        _ => null
    };

    private void RefreshUpdateNotes()
    {
        var notes = _updateCheck?.Update?.Notes ?? "";
        if (_renderedUpdateNotes == notes) {
            return;
        }
        _renderedUpdateNotes = notes;
        UpdateDialog.SetNotes(string.IsNullOrWhiteSpace(notes) ? "此版本暂无更新说明。" : notes, OpenUpdateLink);
    }

    private void OpenUpdateDialog()
    {
        if (IsDebugProjectVersion || IsGlobalModalOpen || _exitInProgress || _onboardingActive) {
            return;
        }
        _updatePreviousFocus = Keyboard.FocusedElement;
        UpdateUpdaterControls();
        UpdateOverlay.Visibility = Visibility.Visible;
        UpdateDialogSize();
        EnsureModalWindowHook();
        UpdateOverlay.Focus();
    }

    private void CloseUpdate_Click(object sender, RoutedEventArgs e) => CloseUpdateDialog(restoreFocus: true);

    private void CloseUpdateDialog(bool restoreFocus)
    {
        if (_exitInProgress) {
            return;
        }
        UpdateOverlay.Visibility = Visibility.Collapsed;
        RemoveModalWindowHook();
        if (restoreFocus && _updatePreviousFocus is not null) {
            Keyboard.Focus(_updatePreviousFocus);
        }
        ReevaluateOnboarding();
    }

    // MXU's slow-download entry: the download keeps running while the user fills in a CDK.
    private void OtherChannel_Click(object sender, RoutedEventArgs e)
    {
        if (_exitInProgress) {
            return;
        }
        CloseUpdateDialog(restoreFocus: false);
        OpenSettings();
        if (SettingsOpen) {
            SettingsView.FocusMaskedInput(_settings.MirrorChyanCdk);
        }
    }

    private void UpdateOverlay_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateDialogSize();

    private void UpdateDialogSize()
    {
        UpdateDialog.MaxWidth = Math.Max(1, UpdateOverlay.ActualWidth - 48);
        UpdateDialog.MaxHeight = Math.Max(1, Math.Min(600, UpdateOverlay.ActualHeight * 0.8));
    }

    private void ReleaseNotes_Click(object sender, RoutedEventArgs e)
    {
        if (Uri.TryCreate(_updateCheck?.Update?.ReleaseUrl, UriKind.Absolute, out var uri)) {
            OpenUpdateLink(uri);
        } else {
            // Older V2 engines can still display their notes without a separate release URL.
            UpdateDialog.FocusNotes();
        }
    }

    private void OpenUpdateLink(Uri uri)
    {
        if (uri.Scheme is not ("https" or "http")) {
            return;
        }
        try {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        } catch (Exception exception) {
            _updateOperationStatus = "无法打开链接，请检查默认浏览器设置。";
            UpdateUpdaterControls();
            _logger.Warn("打开更新链接失败。", exception);
        }
    }

    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (IsDebugProjectVersion || _updateBusy || _exitInProgress
            || _updateCheck?.Update is not { Descriptor: { Length: > 0 } descriptor } update) { return; }
        _updateBusy = _preparingUpdate = true;
        _preparedReference = null;
        _updateOperationStatus = "";
        var target = AppLogger.Field("target", update.Version);
        try {
            using var scope = _logger.Scope($"准备更新{target}");
            // Only a source switch continues the download; the busy flags stay held across it, so nothing else
            // can start in between and the next attempt begins after the previous engine process has exited.
            while (await PrepareAttemptAsync(descriptor, target)
                && await RecheckForSourceSwitchAsync(descriptor) is { } next) {
                descriptor = next;
            }
        } finally {
            _updateBusy = _preparingUpdate = false;
            _sourceSwitchRequested = false;
            _switchReason = null;
            _downloadSource = null;
            _downloadReason = null;
            _slowDownload.Reset();
            UpdateUpdaterControls();
        }
    }

    // Returns true when the attempt was cancelled for a source switch; its engine process has exited by then.
    private async Task<bool> PrepareAttemptAsync(string descriptor, string target)
    {
        var cdk = CurrentCdk;
        using var operation = new CancellationTokenSource();
        var cancellation = operation.Token;
        _updateCancellation = operation;
        _downloadingWithoutCdk = cdk is null;
        _downloadSource = null;
        _downloadReason = _switchReason;
        _slowDownload.Reset();
        var version = _updateCheck?.Update?.Version ?? "";
        UpdateDialog.StartProgress(version);
        UpdateUpdaterControls();
        // Reports from an earlier attempt or the re-check's time are dropped by the token comparison.
        var progress = new DownloadProgress(value => {
            if (!_preparingUpdate || _exitInProgress || cancellation != _updateCancellation?.Token) { return; }
            if (value.Phase == "download") {
                _slowDownload.Sample(value.Bytes);
                UpdateDialog.ShowProgress(_updateCheck?.Update?.Version ?? version, value);
                return;
            }
            _slowDownload.Reset();
            if (value.Phase == "source") {
                ApplyDownloadSource(value.Source, value.Version, value.Notes, value.Reason);
                UpdateUpdaterControls();
                UpdateDialog.StartProgress(_updateCheck?.Update?.Version ?? version);
                return;
            }
            UpdateDialog.ShowProgress(_updateCheck?.Update?.Version ?? version, value);
        });
        try {
            var prepared = await _prepareUpdate(
                descriptor, _settings.SelectedUpdateChannel, cdk, progress, cancellation);
            var source = AppLogger.Field("source", FormatUpdateSource(prepared.Source))
                + AppLogger.Field("reason", prepared.Reason is null ? null
                    : UpdateEngineClient.ScrubSensitiveText(prepared.Reason, cdk));
            if (prepared.UpToDate) {
                // The source's latest version is not newer than this one; nothing was downloaded.
                _logger.Info($"准备更新时已是最新版本{target}{source}");
                _updateCheck = _updateCheck is null ? null : _updateCheck with { Update = null };
                _updateCheckState = UpdateCheckState.UpToDate;
                _settings.CheckUpdate.Status = "当前已是最新版本";
            } else {
                // The final version and notes win over source progress that arrived late or not at all.
                ApplyDownloadSource(prepared.Source, prepared.Version, prepared.Notes, prepared.Reason);
                _preparedReference = prepared.Reference;
                _logger.Info($"更新已准备好{AppLogger.Field("target", _updateCheck?.Update?.Version)}{source}"
                    + progress.Downloaded);
            }
            return false;
        } catch (OperationCanceledException) when (_sourceSwitchRequested && !_exitInProgress && !_allowClose) {
            _logger.Info($"已填入 CDK，停止 GitHub 下载后重查{target}{progress.Downloaded}");
            return true;
        } catch (OperationCanceledException) {
            _logger.Info($"准备更新已取消{target}{progress.Downloaded}");
            _updateOperationStatus = "已取消，可重新下载。";
            return false;
        } catch (Exception exception) {
            _logger.Warn($"准备更新失败{target}{progress.Downloaded}{EngineDiagnostics(exception)}", exception);
            _updateOperationStatus = exception.Message;
            return false;
        } finally {
            _updateCancellation = null;
            _downloadingWithoutCdk = false;
        }
    }

    // Re-checks with the settings saved now (MXU's handleCdkChange). Returns what to download next: Mirror酱's
    // candidate, GitHub's from the re-check, or the earlier one when the re-check offers none or fails, so the
    // GitHub download can resume. Returns null when the user cancelled.
    private async Task<string?> RecheckForSourceSwitchAsync(string descriptor)
    {
        _sourceSwitchRequested = false;
        var cdk = CurrentCdk;
        var checkCdkRevision = _cdkRevision;
        using var operation = new CancellationTokenSource();
        _updateCancellation = operation;
        _downloadSource = null;
        _downloadReason = null;
        UpdateDialog.StartProgress(_updateCheck?.Update?.Version ?? "");
        UpdateUpdaterControls();
        try {
            var result = ApplyCdkCheckResult(LogCheckResult(
                await _checkForUpdate(_settings.SelectedUpdateChannel, cdk, operation.Token), cdk), checkCdkRevision);
            if (_exitInProgress) {
                return null;
            }
            if (result.Update is { Descriptor: { Length: > 0 } next }) {
                _updateCheck = result;
                RefreshUpdateNotes();
                _switchReason = result.Source == UpdateSource.MirrorChyan ? null : result.Warning ?? SwitchFallbackReason;
                return next;
            }
            _switchReason = result.Warning ?? SwitchFallbackReason;
            return descriptor;
        } catch (OperationCanceledException) {
            _logger.Info("重查下载来源已取消。");
            _updateOperationStatus = "已取消，可重新下载。";
            return null;
        } catch (Exception exception) {
            LogCheckFailure(exception, cdk);
            _switchReason = SwitchFallbackReason;
            return _exitInProgress ? null : descriptor;
        } finally {
            _updateCancellation = null;
        }
    }

    private void ApplyDownloadSource(UpdateSource? source, string? version, string? notes, string? reason)
    {
        _downloadSource = source;
        _downloadReason = reason ?? _switchReason;
        if (_updateCheck?.Update is { } update && !string.IsNullOrEmpty(version)) {
            _updateCheck = _updateCheck with { Update = update with { Version = version, Notes = notes ?? update.Notes } };
            RefreshUpdateNotes();
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (IsDebugProjectVersion || _updateBusy || _exitInProgress || _preparedReference is null) { return; }
        _updateBusy = true;
        _updateOperationStatus = "";
        UpdateUpdaterControls();
        var target = AppLogger.Field("target", _updateCheck?.Update?.Version);
        _logger.Info($"开始安装更新{target}");
        try {
            await _installUpdateAsync(_preparedReference);
        } catch (Exception exception) {
            _logger.Warn($"安装交接失败{target}{EngineDiagnostics(exception)}", exception);
            _updateOperationStatus = exception.Message;
        } finally {
            _updateBusy = false;
            UpdateUpdaterControls();
        }
    }

    private void CancelDownload_Click(object sender, RoutedEventArgs e)
    {
        // A manual cancel wins over a pending source switch.
        _sourceSwitchRequested = false;
        _updateCancellation?.Cancel();
    }

    private void OnUpdateChannelChanged(UpdateChannel _)
    {
        _updateCheck = null;
        _preparedReference = null;
        _updateCheckState = UpdateCheckState.Idle;
        _updateOperationStatus = "";
        _settings.CheckUpdate.Status = "";
        _settings.CurrentVersion.Text = _projectPlan?.ProjectVersion ?? "—";
        UpdateUpdaterControls();
    }

    private void OnMirrorChyanCdkChanged(string cdk)
    {
        _cdkRevision++;
        RegisterCdkTelemetryRedaction(cdk);
        ClearCdkExpiry();
        _settings.MirrorChyanCdk.Status = "";
        // MXU: entering a CDK during a GitHub download stops it and re-checks, so Mirror酱 can take over.
        // Skip once the download is already cancelling so a manual cancel cannot be revived before the engine exits.
        if (_downloadingWithoutCdk && cdk.Length > 0 && HasMirrorChyanRid && !_exitInProgress
            && _updateCancellation is { IsCancellationRequested: false } download) {
            _sourceSwitchRequested = true;
            download.Cancel();
            UpdateUpdaterControls();
            return;
        }
        // Otherwise recheck once only when idle; active checks, downloads and prepared packages are left untouched.
        if (!IsDebugProjectVersion && HasMirrorChyanRid && !_updateBusy && !_preparingUpdate
            && _preparedReference is null && !_exitInProgress) {
            _ = CheckUpdateAsync();
        }
    }

    private void RegisterCdkTelemetryRedaction(string? cdk)
    {
        if (string.IsNullOrWhiteSpace(cdk)) {
            return;
        }
        var encoded = Uri.EscapeDataString(cdk);
        _telemetry.Register(string.Equals(encoded, cdk, StringComparison.Ordinal) ? [cdk] : [cdk, encoded]);
    }

    private void ClearCdkExpiry()
    {
        _cdkExpiresAtUtc = null;
        _cdkExpired = false;
        RefreshCdkExpiryDisplay();
    }

    // Matches MFAAvalonia's UpdateCdkExpireDisplay rules (days / hours / >=2m minutes / <2m seconds / expired).
    internal static (bool Visible, string Text, SettingsValueTone Tone, TimeSpan? NextRefresh) FormatCdkExpiry(
        DateTimeOffset? expiresAtUtc, bool expired, DateTimeOffset nowUtc)
    {
        if (expired) {
            return (true, "CDK 已过期，请续费后重试", SettingsValueTone.Error, null);
        }
        if (expiresAtUtc is null) {
            return (false, "", SettingsValueTone.Muted, null);
        }
        var delta = expiresAtUtc.Value - nowUtc;
        var remaining = (long)Math.Floor(delta.TotalSeconds);
        if (remaining <= 0) {
            return (true, "CDK 已过期，请续费后重试", SettingsValueTone.Error, null);
        }
        // Re-check at the next displayed unit boundary, capped at 1 minute so clock/sleep jumps stay accurate.
        static TimeSpan NextRefreshAfter(TimeSpan delta, long boundarySeconds)
        {
            var untilBoundary = delta - TimeSpan.FromSeconds(boundarySeconds) + TimeSpan.FromMilliseconds(1);
            if (untilBoundary < TimeSpan.FromMilliseconds(1)) {
                untilBoundary = TimeSpan.FromMilliseconds(1);
            }
            return untilBoundary > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : untilBoundary;
        }
        if (remaining >= 86400) {
            var days = remaining / 86400;
            return (true, $"CDK 还有 {days} 天过期", SettingsValueTone.Success, NextRefreshAfter(delta, days * 86400));
        }
        if (remaining >= 3600) {
            var hours = remaining / 3600;
            return (true, $"CDK 还有 {hours} 小时过期", SettingsValueTone.Warning, NextRefreshAfter(delta, hours * 3600));
        }
        if (remaining >= 120) {
            var minutes = remaining / 60;
            return (true, $"CDK 还有 {minutes} 分钟过期", SettingsValueTone.Warning, NextRefreshAfter(delta, minutes * 60));
        }
        return (true, $"CDK 还有 {remaining} 秒过期", SettingsValueTone.Warning, NextRefreshAfter(delta, remaining));
    }

    private void RefreshCdkExpiryDisplay()
    {
        if (IsDebugProjectVersion || !HasMirrorChyanRid || _settings.MirrorChyanCdkValue.Length == 0) {
            _settings.MirrorChyanCdkExpiry.IsVisible = false;
            _settings.MirrorChyanCdkExpiry.Text = "";
            _settings.MirrorChyanCdkExpiry.Tone = SettingsValueTone.Muted;
            _cdkExpiryTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }
        var (visible, text, tone, nextRefresh) = FormatCdkExpiry(_cdkExpiresAtUtc, _cdkExpired, _scheduleClock.GetUtcNow());
        _settings.MirrorChyanCdkExpiry.Text = text;
        _settings.MirrorChyanCdkExpiry.Tone = tone;
        _settings.MirrorChyanCdkExpiry.IsVisible = visible;
        if (nextRefresh is { } delay && !_allowClose) {
            _cdkExpiryTimer ??= _scheduleClock.CreateTimer(
                _ => _ = Dispatcher.InvokeAsync(() => {
                    if (!_allowClose) {
                        RefreshCdkExpiryDisplay();
                    }
                }),
                null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _cdkExpiryTimer.Change(delay, Timeout.InfiniteTimeSpan);
        } else {
            _cdkExpiryTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void UpdateUpdaterControls()
    {
        var debugVersion = IsDebugProjectVersion;
        var hasMirrorChyanRid = HasMirrorChyanRid;
        var projectName = _projectPlan?.About.Name ?? _projectPlan?.ProjectName;
        _settings.ShowUpdateAvailability(!debugVersion, hasMirrorChyanRid, projectName);
        _settings.MirrorChyanCdk.IsEnabled = !debugVersion && hasMirrorChyanRid && !_exitInProgress;
        _settings.CheckUpdate.IsEnabled = !debugVersion && !_updateBusy && !_exitInProgress;
        _settings.UpdateChannel.IsEnabled = !debugVersion && !_updateBusy && !_exitInProgress;
        RefreshCdkExpiryDisplay();
        Sidebar.ShowUpdateEntry(!debugVersion);
        var checking = !debugVersion && _updateCheckState == UpdateCheckState.Checking;
        var available = !debugVersion && _updateCheckState == UpdateCheckState.UpdateAvailable;
        Sidebar.ShowUpdate(!debugVersion && _preparingUpdate ? UpdateMarker.Downloading
            : checking ? UpdateMarker.Checking : available ? UpdateMarker.Available : UpdateMarker.None);

        var state = _updateCheckState switch {
            UpdateCheckState.Checking => UpdateDialogState.Checking,
            UpdateCheckState.UpToDate => UpdateDialogState.Latest,
            UpdateCheckState.CheckFailed => UpdateDialogState.CheckFailed,
            UpdateCheckState.UpdateAvailable when _preparingUpdate => UpdateDialogState.Preparing,
            UpdateCheckState.UpdateAvailable when _preparedReference is not null =>
                _updateBusy ? UpdateDialogState.Installing : UpdateDialogState.Ready,
            UpdateCheckState.UpdateAvailable => UpdateDialogState.Available,
            _ => UpdateDialogState.Idle
        };
        var currentVersion = _updateCheck?.CurrentVersion ?? _projectPlan?.ProjectVersion ?? "—";
        var canDownload = _updateCheck?.Update?.Descriptor is { Length: > 0 };
        var showOtherChannel = !debugVersion && hasMirrorChyanRid && _settings.MirrorChyanCdkValue.Length == 0
            && _downloadingWithoutCdk && _slowDownload.IsSlow;
        UpdateDialog.Present(state, currentVersion, _updateCheck?.Update?.Version, _settings.CheckUpdate.Status,
            _updateOperationStatus, _exitInProgress, canDownload, _updateCheck?.Warning, _downloadSource, _downloadReason,
            showOtherChannel);
        RefreshUpdateNotes();
    }

    // Progress<T> posts its callback, so an operation can end before the last one runs. The log reads what was
    // reported, saved here as it arrives; the display still updates through the callback.
    private sealed class DownloadProgress(Action<EngineProgress> display) : IProgress<EngineProgress>
    {
        private readonly IProgress<EngineProgress> _display = new Progress<EngineProgress>(display);
        private volatile string _downloaded = string.Empty;

        internal string Downloaded => _downloaded;

        public void Report(EngineProgress value)
        {
            if (value.Phase == "download") {
                _downloaded = AppLogger.Field("downloaded", $"{value.Bytes}/{value.Total}");
            }
            _display.Report(value);
        }
    }
}
