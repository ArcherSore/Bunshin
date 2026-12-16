using System.ComponentModel;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Gui.Infrastructure;
using Gui.Models;
using DrawingSize = System.Drawing.Size;

namespace Gui.ChildSession;

// Adapted (heavily trimmed) from BetterGI 0.63.0 ChildSessionService.cs.
// The original BetterGI code is licensed under GPL-3.0; see THIRD_PARTY_NOTICES.md.
// This file has been modified and is distributed as part of Bunshin (GPL-3.0-only).
// Dropped: DI/logging/DispatcherTimer/retry-reconnect/InstanceService/Config/WPF window.
// Kept: the connect->await LoginCompleted(timeout 90s)->report failure flow, and the
// enable / query / logoff surface (delegated to ChildSessionNativeMethods).
// All ActiveX access happens on the UI thread (caller is the RdpPreviewWindow, single STA thread).
internal sealed class ChildSessionService
{
    private static readonly DrawingSize DefaultDesktopSize = new(1920, 1080);
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(90);

    private readonly RdpPreviewWindow _window;
    private readonly RdpActiveXHost _host;
    private TaskCompletionSource<bool>? _connectionTcs;
    private ChildSessionConnectionFailedEventArgs? _lastFailure;

    public uint? ChildSessionId { get; private set; }

    public int ConnectedState => _host.ConnectedState;

    public ChildSessionConnectionFailedEventArgs? LastFailure => _lastFailure;

    public ChildSessionService(RdpPreviewWindow window)
    {
        _window = window;
        _host = window.Host;
    }

    public static bool IsChildSessionsEnabled() =>
        ChildSessionNativeMethods.IsChildSessionsEnabled();

    public static void EnsureChildSessionsEnabled()
    {
        if (!ChildSessionNativeMethods.IsChildSessionsEnabled()) {
            ChildSessionNativeMethods.EnableChildSessions();
        }
    }

    public static uint? TryGetChildSessionId() =>
        ChildSessionNativeMethods.TryGetChildSessionId();

    public static IReadOnlyCollection<uint> EnumerateSessionIds() =>
        ChildSessionNativeMethods.EnumerateSessionIds();

    public static int GetRdpPort() =>
        ChildSessionNativeMethods.GetConfiguredRdpPort();

    public static bool IsRdpWrapPresent() =>
        ChildSessionNativeMethods.IsRdpWrapperEnabled();

    public static uint? TerminateChildSession(bool wait, uint? sessionId = null) =>
        ChildSessionNativeMethods.TerminateChildSession(wait, sessionId);

    public async Task ConnectAsync(CancellationToken cancellationToken, ChildSessionCredential? credential, bool muteAudio)
    {
        _lastFailure = null;
        _connectionTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.LoginCompleted += OnLoginCompleted;
        _host.ConnectionFailed += OnConnectionFailed;

        try {
            _host.ConnectToChildSession(DefaultDesktopSize, credential, muteAudio);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ConnectionTimeout);

            bool ok;
            try {
                ok = await _connectionTcs.Task
                    .WaitAsync(timeoutCts.Token)
                    .ConfigureAwait(true);
            } catch (OperationCanceledException) {
                TryDisconnect();
                throw new InvalidOperationException(
                    $"桌面分身连接及登录初始化未能在 {ConnectionTimeout.TotalSeconds:0} 秒内完成。"
                    + "如果弹出了登录窗口，请检查它是否被其他窗口挡住。");
            }

            if (!ok) {
                var failure = _lastFailure;
                TryDisconnect();
                throw new ChildSessionConnectionException(failure);
            }

            ChildSessionId = ChildSessionNativeMethods.TryGetChildSessionId();
        } finally {
            _host.LoginCompleted -= OnLoginCompleted;
            _host.ConnectionFailed -= OnConnectionFailed;
            _connectionTcs = null;
        }
    }

    public void Disconnect() => TryDisconnect();

    private void TryDisconnect()
    {
        try {
            _host.DisconnectSession();
        } catch (Exception exception) when (exception is COMException
                                                or TargetInvocationException
                                                or InvalidOperationException) {
            _host.ReportDiagnostic(LogLevel.Warn, "RDP 断开请求失败，已忽略"
                + AppLogger.Field("error", exception.GetBaseException().Message));
        }
    }

    private void OnLoginCompleted(object? sender, EventArgs e)
    {
        _lastFailure = null;
        _connectionTcs?.TrySetResult(true);
    }

    private void OnConnectionFailed(object? sender, ChildSessionConnectionFailedEventArgs e)
    {
        _lastFailure = e;
        _connectionTcs?.TrySetResult(false);
    }
}

// Identifies an RDP-reported failure before login completes, without changing the connection or recovery flow.
internal sealed class ChildSessionConnectionException(string message, bool connectionNotEstablished = false)
    : InvalidOperationException(message)
{
    public bool ConnectionNotEstablished { get; } = connectionNotEstablished;

    // Only OnDisconnected supplies an extended reason (including zero). Logon and fatal codes have other meanings.
    public ChildSessionConnectionException(ChildSessionConnectionFailedEventArgs? failure)
        : this(failure?.Message ?? "RDP 连接失败。", failure is {
            ExtendedErrorCode: not null, ErrorCode: 260 or 264 or 516 or 520 or 772 or 1028 or 1288 or 2308
        }) { }
}
