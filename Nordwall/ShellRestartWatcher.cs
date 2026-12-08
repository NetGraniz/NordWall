using System.Runtime.InteropServices;

namespace Nordwall;

/// <summary>
/// Receives Explorer's broadcast when the taskbar is recreated. A hidden
/// top-level window (not HWND_MESSAGE) is necessary for broadcast delivery.
/// No additional message loop, timer, or thread is created.
/// </summary>
internal sealed class ShellRestartWatcher : NativeWindow, IDisposable
{
    private readonly uint _taskbarCreated;
    private readonly Action _onRestart;

    public ShellRestartWatcher(Action onRestart)
    {
        _onRestart = onRestart;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        if (_taskbarCreated != 0)
        {
            CreateHandle(new CreateParams
            {
                Caption = "Nordwall shell notifications",
                Style = unchecked((int)0x80000000), // WS_POPUP, hidden
                ExStyle = 0x08000080 // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            });
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (_taskbarCreated != 0 && m.Msg == (int)_taskbarCreated)
            _onRestart();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
            DestroyHandle();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
}
