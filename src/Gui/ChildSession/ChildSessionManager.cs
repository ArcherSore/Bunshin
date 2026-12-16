using System.Diagnostics;
using System.Runtime.InteropServices;
using Gui.Infrastructure;
using Gui.Models;

namespace Gui.ChildSession;

internal sealed class ChildSessionManager : IDisposable
{
    private const string SavedCredentialFailureHint = "\n\n本次连接提交了设置中保存的 Windows 登录凭据。"
        + "如果账户或密码填写有误或已更改，请在“设置 → 桌面分身”中更新后重试。";

    private readonly AppLogger _logger;
    private readonly Func<uint?> _getChildSessionId;
    private readonly Func<IReadOnlyCollection<uint>> _enumerateSessions;
    private readonly Func<uint?, uint?> _terminateChildSession;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private RdpPreviewWindow? _previewWindow;
    private ChildSessionService? _service;
    private bool _disposed;

    // The optional delegates are self-test seams; production always queries and logs off through WTS.
    internal ChildSessionManager(
        AppLogger logger, Func<uint?>? getChildSessionId = null,
        Func<IReadOnlyCollection<uint>>? enumerateSessions = null, Func<uint?, uint?>? terminateChildSession = null,
        ChildSessionCredentialStore? credentials = null, TimeProvider? clock = null)
    {
        _logger = logger;
        _getChildSessionId = getChildSessionId ?? ChildSessionService.TryGetChildSessionId;
        _enumerateSessions = enumerateSessions ?? ChildSessionService.EnumerateSessionIds;
        _terminateChildSession = terminateChildSession
            ?? (sessionId => ChildSessionService.TerminateChildSession(wait: false, sessionId));
        _clock = clock ?? TimeProvider.System;
        Credentials = credentials ?? new ChildSessionCredentialStore(logger);
    }

    internal event EventHandler<ChildSessionSnapshot>? StateChanged;

    // The optional Windows logon saved in Settings, used for RDP logon and the saved-account status.
    internal ChildSessionCredentialStore Credentials { get; }

    internal Func<bool> ShouldMuteAudio { get; set; } = () => true;

    internal ChildSessionSnapshot Snapshot { get; private set; } = ChildSessionSnapshot.Empty;

    internal bool HasChildSession => QueryChildSessionId() is not null;

    internal uint? DetectExistingSession()
    {
        try {
            var sessionId = QueryChildSessionId();
            if (sessionId is null) {
                UpdateState(ChildSessionState.NotRunning, null, 0, "未检测到桌面分身");
                return null;
            }

            UpdateState(ChildSessionState.Existing, sessionId, 0, "检测到已有桌面分身，正在恢复连接");
            return sessionId;
        } catch (Exception exception) {
            _logger.Error("检测已有 Child Session 失败。", exception);
            UpdateState(ChildSessionState.Faulted, null, 0, exception.GetBaseException().Message);
            return null;
        }
    }

    internal async Task<uint> EnsureConnectedAsync(bool showPreview, CancellationToken cancellationToken = default)
    {
        RdpActiveXHost.BeforeConnect?.Invoke();
        await _operationLock.WaitAsync(cancellationToken);
        try {
            ThrowIfDisposed();
            uint? currentSessionId = null;
            var savedCredentialSubmitted = false;
            try {
                currentSessionId = QueryChildSessionId();
                var connectedState = SafeConnectedState();
                if (_service?.ChildSessionId is uint connectedId && currentSessionId == connectedId
                    && Snapshot.State == ChildSessionState.Connected && connectedState == 1) {
                    // A window the user is already watching stays; only a hidden one stays hidden.
                    SetPreviewVisibility(showPreview || Snapshot.PreviewVisible);
                    _logger.Debug($"复用已连接的 Child Session {connectedId}，show={showPreview}。");
                    return connectedId;
                }

                DisposePreview(disconnect: true);
                UpdateState(
                    ChildSessionState.Connecting, currentSessionId, 0,
                    currentSessionId is null ? "正在创建桌面分身" : "正在恢复桌面分身连接");

                _logger.Info("检测并启用 Child Session 支持（需要管理员权限）。");
                _logger.Debug($"ChildSessionsEnabled(before)={ChildSessionService.IsChildSessionsEnabled()}，"
                              + $"RdpPort={ChildSessionService.GetRdpPort()}，"
                              + $"RdpWrapper={ChildSessionService.IsRdpWrapPresent()}（仅信息）。");
                ChildSessionService.EnsureChildSessionsEnabled();

                var preview = new RdpPreviewWindow();
                var service = new ChildSessionService(preview);
                preview.Host.ConnectionFailed += OnConnectionFailed;
                preview.Host.Diagnostic += OnRdpDiagnostic;
                preview.Closing += OnPreviewClosing;
                preview.InteractiveChanged += OnPreviewInteractiveChanged;
                preview.Host.UserInteractionNeeded += OnUserInteractionNeeded;
                _previewWindow = preview;
                _service = service;

                // Read just before connecting, so the password is held only for this logon attempt.
                var credential = Credentials.Load();
                // AxHost creation and interactive credential prompts require a shown native window. Without a saved
                // credential Windows may ask the user to sign in, so that window stays visible. With one, a hidden
                // connection waits off screen and comes forward only when Windows asks the user for something.
                if (showPreview || credential is null) {
                    preview.Show();
                    preview.Activate();
                } else {
                    preview.ShowOffscreen();
                }
                _logger.Info("正在连接 RDP Child Session（固定 1920×1080 @ 100%，SmartSizing 仅用于预览）。");
                if (credential is not null) {
                    savedCredentialSubmitted = true;
                    _logger.Info("将向 RDP 提交设置中保存的 Windows 登录凭据，登录结果以 RDP 登录完成为准。");
                }
                await service.ConnectAsync(cancellationToken, credential, ShouldMuteAudio());
                if (preview.Host.FrameBufferRedirectionWarning is { } warning) {
                    _logger.Warn(warning);
                } else if (preview.Host.FrameBufferRedirectionEnabled) {
                    _logger.Info("RDP 本机共享帧缓冲已请求并通过属性读回核验。");
                }

                var sessionId = service.ChildSessionId
                    ?? throw new InvalidOperationException("RDP 登录完成后未取得 childSessionId。");
                _logger.Info($"Child Session 已连接：childSessionId={sessionId}，ConnectedState={service.ConnectedState}"
                    + (savedCredentialSubmitted ? "（本次 RDP 登录提交了保存的 Windows 登录凭据）。" : "。"));
                LogSessionDisplay(sessionId);
                if (preview.Host.SavedCredentialRejected) {
                    _logger.Warn("Windows 未接受保存的登录凭据，本次通过 Windows 登录界面手动完成登录。"
                        + "如果密码已更改，请在“设置 → 桌面分身”中更新。");
                }
                SetPreviewVisibility(showPreview);
                return sessionId;
            } catch (Exception exception) {
                // A failed hidden connection must not leave a window nobody can see.
                if (_previewWindow is { Offscreen: true } waiting) {
                    waiting.HideViewing();
                }
                var actualException = exception.GetBaseException();
                if (actualException is COMException comException && unchecked((uint)comException.ErrorCode) == 0x80040111) {
                    var descriptiveException = new InvalidOperationException(
                        "初始化 RDP ActiveX 控件失败 (0x80040111 CLASS_E_CLASSNOTAVAILABLE)。"
                        + "系统无法提供请求的远程桌面类工厂，请确认系统远程桌面组件完整且显卡驱动正常。",
                        exception);
                    _logger.Error("RDP Child Session 创建或恢复失败。", descriptiveException);
                    UpdateState(
                        ChildSessionState.Faulted, SafeChildSessionId(currentSessionId),
                        SafeConnectedState(), descriptiveException.Message);
                    throw descriptiveException;
                }

                _logger.Error("RDP Child Session 创建或恢复失败。", exception);
                var detail = exception.GetBaseException().Message
                    + (savedCredentialSubmitted ? SavedCredentialFailureHint : string.Empty);
                UpdateState(
                    ChildSessionState.Faulted, SafeChildSessionId(currentSessionId), SafeConnectedState(), detail);
                if (savedCredentialSubmitted) {
                    // Error dialogs show the innermost message, so the hint goes without an inner exception; the
                    // original failure is logged above.
                    throw exception is ChildSessionConnectionException failure
                        ? new ChildSessionConnectionException(detail, failure.ConnectionNotEstablished)
                        : new InvalidOperationException(detail);
                }
                throw;
            }
        } finally {
            _operationLock.Release();
        }
    }

    // Shows the window without changing the mode of an already visible one.
    internal void ShowPreview()
    {
        if (_previewWindow is null || SafeConnectedState() != 1) {
            throw new InvalidOperationException("桌面分身尚未建立 RDP 连接，请先创建或恢复连接。");
        }

        SetPreviewVisibility(show: true);
    }

    internal void HidePreview()
    {
        if (_previewWindow is null || SafeConnectedState() != 1) {
            return;
        }

        SetPreviewVisibility(show: false);
    }

    // verifiedSessionId, when given, is the Child Session the caller has already verified; only that one is logged
    // off. If WTS reports another one inside the operation lock, nothing changes and this returns false.
    internal async Task<bool> TerminateAsync(
        uint? verifiedSessionId = null, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken);
        uint? sessionId = null;
        try {
            ThrowIfDisposed();
            sessionId = _getChildSessionId();
            if (verifiedSessionId is uint verified && sessionId != verified) {
                _logger.Warn($"结束请求：Child Session 已不是核验过的 {verified}"
                    + $"{AppLogger.Field("current", sessionId)}，未注销。");
                return false;
            }
            UpdateState(ChildSessionState.Disconnecting, sessionId, SafeConnectedState(), "正在结束桌面分身");
            _logger.Info(sessionId is null
                ? "结束请求：当前没有 Child Session。"
                : $"正在断开 RDP 并注销 Child Session {sessionId}。");

            var timer = Stopwatch.StartNew();
            DisposePreview(disconnect: true);
            _logger.Debug($"结束桌面分身：RDP 宿主已释放（{timer.ElapsedMilliseconds}ms），开始等待 WTS 注销。");
            timer.Restart();
            if (sessionId is uint target) {
                await LogoffAndConfirmAsync(target);
            }
            _logger.Debug($"结束桌面分身：WTS 注销等待已完成（{timer.ElapsedMilliseconds}ms）。");
            _logger.Info(sessionId is null
                ? "当前无 Child Session 需要注销。"
                : $"已注销 Child Session {sessionId.Value}。");
            ConfirmNotRunning();
            return true;
        } catch (Exception exception) {
            _logger.Error("结束 Child Session 失败。", exception);
            UpdateState(
                ChildSessionState.Faulted, exception is TimeoutException ? sessionId : SafeChildSessionId(sessionId),
                SafeConnectedState(), exception.GetBaseException().Message);
            throw;
        } finally {
            _operationLock.Release();
        }
    }

    internal void ConfirmNotRunning() => UpdateState(ChildSessionState.NotRunning, null, 0, "未运行");

    public void Dispose()
    {
        if (_disposed) {
            return;
        }

        _disposed = true;
        DisposePreview(disconnect: true);
        _operationLock.Dispose();
    }

    private void SetPreviewVisibility(bool show)
    {
        if (_previewWindow is null || _service is null) {
            return;
        }

        var connectedState = SafeConnectedState();
        if (connectedState != 1) {
            throw new InvalidOperationException(
                $"RDP 当前未处于已连接状态（ConnectedState={connectedState}），需要重新建立连接。");
        }

        if (show) {
            _previewWindow.ShowViewing();
        } else {
            _previewWindow.HideViewing();
        }

        var sessionId = _service.ChildSessionId ?? SafeChildSessionId(Snapshot.ChildSessionId);
        UpdateState(
            ChildSessionState.Connected, sessionId, connectedState,
            show ? "已连接，子桌面可见" : "已连接，子桌面已隐藏", previewVisible: show);
    }

    private void OnPreviewClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_disposed || Snapshot.State == ChildSessionState.Disconnecting) {
            return;
        }

        e.Cancel = true;
        _previewWindow?.HideViewing();
        var connectedState = SafeConnectedState();
        if (connectedState != 1) {
            _logger.Info($"关闭子桌面窗口已转换为隐藏；RDP 当前状态为 {connectedState}，保留现有故障/连接中状态。");
            return;
        }

        UpdateState(
            ChildSessionState.Connected,
            _service?.ChildSessionId ?? SafeChildSessionId(Snapshot.ChildSessionId), connectedState,
            "已连接，子桌面已隐藏");
        _logger.Info("关闭子桌面窗口已转换为隐藏；RDP 连接保持存活。");
    }

    private void OnConnectionFailed(object? sender, ChildSessionConnectionFailedEventArgs e)
    {
        _logger.Error(
            $"RDP 状态异常：{e.Message.ReplaceLineEndings(" ").Replace("  ", " ")}；ErrorCode={e.ErrorCode}"
            + (e.ExtendedErrorCode is int extended ? $"；ExtendedErrorCode={extended}" : string.Empty));
        UpdateState(
            ChildSessionState.Faulted, SafeChildSessionId(Snapshot.ChildSessionId),
            SafeConnectedState(), e.Message.Replace(Environment.NewLine, " "));
    }

    private void DisposePreview(bool disconnect)
    {
        var preview = _previewWindow;
        var service = _service;
        _previewWindow = null;
        _service = null;

        if (preview is null) {
            return;
        }

        preview.Host.ConnectionFailed -= OnConnectionFailed;
        preview.Host.UserInteractionNeeded -= OnUserInteractionNeeded;
        preview.Closing -= OnPreviewClosing;
        preview.InteractiveChanged -= OnPreviewInteractiveChanged;
        if (disconnect) {
            try {
                service?.Disconnect();
                _logger.Debug("已请求断开 RDP ActiveX 连接。");
            } catch (Exception exception) {
                _logger.Warn("断开 RDP ActiveX 时发生可忽略异常。", exception);
            }
        }

        // Closing the window disposes the RDP host.
        preview.Close();
        preview.Host.Diagnostic -= OnRdpDiagnostic;
    }

    private void OnUserInteractionNeeded(object? sender, EventArgs e)
    {
        if (_previewWindow?.ShowIfOffscreen() == true) {
            _logger.Info("Windows 正等待用户在分身窗口中操作，已显示分身窗口。");
        }
    }

    private void OnRdpDiagnostic(LogLevel level, string message)
    {
        switch (level) {
            case LogLevel.Debug:
                _logger.Debug(message);
                break;
            case LogLevel.Info:
                _logger.Info(message);
                break;
            default:
                _logger.Warn(message);
                break;
        }
    }

    // The connect settings request 1920×1080; this records what Windows reports for the session it created.
    private void LogSessionDisplay(uint sessionId)
    {
        var display = ChildSessionNativeMethods.TryGetClientDisplay(sessionId, out var error);
        var session = AppLogger.Field("session", sessionId);
        _logger.Info(display is var (width, height, colorDepth)
            ? $"Child Session 显示参数{session}{AppLogger.Field("display", $"{width}x{height}")}"
                + AppLogger.Field("colorDepth", colorDepth)
            : $"Child Session 显示参数不可用{session}{AppLogger.Field("win32Error", error)}");
    }

    private int SafeConnectedState()
    {
        try {
            return _service?.ConnectedState ?? 0;
        } catch (Exception exception) {
            _logger.Debug($"读取 RDP ConnectedState 失败：{exception.GetBaseException().Message}");
            return 0;
        }
    }

    private uint? SafeChildSessionId(uint? fallback)
    {
        try {
            return QueryChildSessionId();
        } catch (Exception exception) {
            _logger.Warn("读取 Child Session ID 失败，状态展示保留最近一次已知值。", exception);
            return fallback;
        }
    }

    // WTSGetChildSessionId can keep reporting a Child Session whose RDP logon failed after that session is gone.
    // Such an ID counts as absent only when a successful session enumeration omits it; otherwise it still counts.
    internal uint? QueryChildSessionId(bool requireEnumeration = false)
    {
        if (_getChildSessionId() is not uint sessionId) {
            return null;
        }

        IReadOnlyCollection<uint> sessions;
        try {
            sessions = _enumerateSessions();
        } catch (Exception exception) when (!requireEnumeration) {
            _logger.Warn($"无法枚举 Windows Session，按 Child Session {sessionId} 仍存在处理。", exception);
            return sessionId;
        }

        if (sessions.Contains(sessionId)) {
            return sessionId;
        }

        _logger.Warn($"WTS 仍报告 Child Session {sessionId}，但 Windows 中已没有该 Session，按不存在处理。");
        return null;
    }

    private async Task LogoffAndConfirmAsync(uint sessionId)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60), _clock);
        var token = deadline.Token;
        try {
            await Task.Run(async () => {
                try {
                    _terminateChildSession(sessionId);
                } catch (Exception exception) when (IsChildSessionProvenAbsent()) {
                    _logger.Warn("注销 Child Session 时 Windows 已报告没有分身。", exception);
                }
                while (!token.IsCancellationRequested && _enumerateSessions().Contains(sessionId)) {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), _clock, token);
                }
                token.ThrowIfCancellationRequested();
            }, token).WaitAsync(token);
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw new TimeoutException($"等待 Child Session {sessionId} 注销超过 60 秒。");
        }
    }

    private bool IsChildSessionProvenAbsent()
    {
        try {
            return QueryChildSessionId() is null;
        } catch (Exception exception) {
            _logger.Warn("注销失败后无法重新读取 Child Session ID。", exception);
            return false;
        }
    }

    private void UpdateState(
        ChildSessionState state, uint? sessionId, int connectedState, string detail, bool previewVisible = false)
    {
        previewVisible &= state == ChildSessionState.Connected;
        var inputUnlocked = previewVisible && _previewWindow?.Interactive == true;
        var previous = Snapshot;
        Snapshot = new ChildSessionSnapshot(state, sessionId, connectedState, detail, previewVisible, inputUnlocked);
        if (Snapshot != previous) {
            // The state can stay the same while its details change; a from equal to the to would only mislead.
            var from = previous.State == state ? null : (ChildSessionState?)previous.State;
            _logger.Info($"Child Session 状态变化{AppLogger.Field("from", from)}{AppLogger.Field("to", state)}"
                + $"{AppLogger.Field("session", sessionId)}{AppLogger.Field("connected", connectedState)}"
                + $"{AppLogger.Field("visible", previewVisible)}{AppLogger.Field("inputUnlocked", inputUnlocked)}"
                + AppLogger.Field("detail", detail.ReplaceLineEndings(" ")));
        }
        StateChanged?.Invoke(this, Snapshot);
    }

    // The window raises this only on a real change; republishing the state picks up the new input lock.
    private void OnPreviewInteractiveChanged(object? sender, EventArgs e) => UpdateState(
        Snapshot.State, Snapshot.ChildSessionId, Snapshot.RdpConnectedState, Snapshot.Detail, Snapshot.PreviewVisible);

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
