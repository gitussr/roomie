using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32;
using Roomie.Core.Profiles;
using Roomie.Network.Profiles;

namespace Roomie.App.Services;

/// <summary>
/// Works out this person's status: Busy if they chose it, otherwise Away while the computer is locked or unused.
/// It reads only how long ago the last key press or mouse movement was, never what it was. Use on the UI thread.
/// </summary>
public sealed partial class ActivityWatcher : IDisposable
{
    /// <summary>Short, so coming back to the computer shows soon.</summary>
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    private readonly PresenceService _presence;
    private readonly DispatcherTimer _timer;
    private bool _isBusy;
    private bool _isLocked;
    private bool _isInCall;

    public ActivityWatcher(PresenceService presence)
    {
        _presence = presence;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = CheckInterval };
        _timer.Tick += (_, _) => Update();
        _timer.Start();
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    /// <summary>Not saved: Busy left on from yesterday would mislead everyone.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            _isBusy = value;
            Update();
        }
    }

    /// <summary>Shows as Busy too. Someone in a call touches neither keyboard nor mouse, and would soon look away.</summary>
    public bool IsInCall
    {
        get => _isInCall;
        set
        {
            _isInCall = value;
            Update();
        }
    }

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _timer.Stop();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)
        {
            var locked = e.Reason == SessionSwitchReason.SessionLock;
            _timer.Dispatcher.BeginInvoke(() =>
            {
                _isLocked = locked;
                Update();
            });
        }
    }

    private void Update() => _presence.SetOwn(PresenceProtocol.Decide(_isBusy || _isInCall, _isLocked, IdleTime()));

    private static TimeSpan IdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };

        // Both counts wrap around after 49 days, and unsigned subtraction still gives the right difference.
        return NativeMethods.GetLastInputInfo(ref info)
            ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time))
            : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    private static partial class NativeMethods
    {
        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool GetLastInputInfo(ref LastInputInfo info);
    }
}
