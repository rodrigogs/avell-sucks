using System;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;

namespace AvellSucks.UI.Services;

/// <summary>
/// Answers "can anybody see the main window right now?" so views can skip pure
/// display work while it can't be seen. Off screen = hidden (tray), minimized, or
/// the session is locked / RDP- or console-disconnected (a disconnected session
/// leaves the window IsVisible=true, so only the session signal catches it).
/// UI-thread object owned by <see cref="MainWindow"/>; <see cref="Changed"/> is
/// raised on the UI thread. It never touches Hide/Show or the tray — it only
/// observes them.
/// </summary>
public sealed class OnScreenGate : IDisposable
{
    private readonly Window _window;
    private bool _sessionActive;
    private bool _onScreen;
    private bool _disposed;

    /// <summary>Raised on the UI thread when <see cref="IsOnScreen"/> flips.</summary>
    public event Action<bool>? Changed;

    public bool IsOnScreen => _onScreen;

    public OnScreenGate(Window window)
    {
        _window = window;
        _sessionActive = QuerySessionConnected();
        _window.IsVisibleChanged += (_, _) => Recompute();
        _window.StateChanged += (_, _) => Recompute();
        // Fail-safe: if a lock/unlock edge was ever missed, the user interacting
        // with the window proves the session is live — never leave it frozen.
        _window.Activated += (_, _) => { _sessionActive = true; Recompute(); };
        SystemEvents.SessionSwitch += OnSessionSwitch;
        _onScreen = Compute();
    }

    // SessionSwitch is raised on the SystemEvents thread — marshal to the UI thread.
    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        bool? active = e.Reason switch
        {
            SessionSwitchReason.SessionLock or SessionSwitchReason.RemoteDisconnect
                or SessionSwitchReason.ConsoleDisconnect => false,
            SessionSwitchReason.SessionUnlock or SessionSwitchReason.RemoteConnect
                or SessionSwitchReason.ConsoleConnect => true,
            _ => null,
        };
        if (active is not bool a) return;
        _window.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _sessionActive = a;
            Recompute();
        });
    }

    private bool Compute() =>
        _sessionActive && _window.IsVisible && _window.WindowState != WindowState.Minimized;

    private void Recompute()
    {
        if (_disposed) return;
        bool now = Compute();
        if (now == _onScreen) return;
        _onScreen = now;
        App.Trace($"OnScreenGate → {(now ? "on screen" : "off screen")}");
        Changed?.Invoke(now);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
    }

    // Seed at startup: treat the session as live unless WTS says it is not
    // connected (failure → assume live, so a visible window is never frozen).
    private static bool QuerySessionConnected()
    {
        try
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, WTS_CURRENT_SESSION, WTSConnectState,
                    out var buf, out _))
                return true;
            try
            {
                int state = Marshal.ReadInt32(buf);
                return state != WTSDisconnected;
            }
            finally { WTSFreeMemory(buf); }
        }
        catch { return true; }
    }

    private const int WTS_CURRENT_SESSION = -1;
    private const int WTSConnectState = 8;   // WTS_INFO_CLASS.WTSConnectState
    private const int WTSDisconnected = 4;   // WTS_CONNECTSTATE_CLASS.WTSDisconnected

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr hServer, int sessionId, int infoClass,
        out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
