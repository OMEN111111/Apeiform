using System.Runtime.InteropServices;

namespace Apeiform.Desktop;

internal sealed partial class MainWindow
{
    private const int ResizeBorder = 5;
    private const int NonClientSize = 0x0083;
    private const int NonClientHitTest = 0x0084;
    private const int GetMinMaxInfo = 0x0024;
    private bool wasMaximized;

    protected override CreateParams CreateParams
    {
        get
        {
            const int sizingFrame = 0x00040000;
            const int systemMenu = 0x00080000;
            const int windowButtons = 0x00030000;
            var parameters = base.CreateParams;
            parameters.Style |= sizingFrame | systemMenu | windowButtons;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        const int borderColor = 34;
        uint noBorderColor = 0xFFFFFFFE;
        _ = DwmSetWindowAttribute(Handle, borderColor, ref noBorderColor, sizeof(uint));
        UpdateResizeBorder();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateResizeBorder();
        bool maximized = WindowState == FormWindowState.Maximized;
        if (wasMaximized == maximized)
            return;
        wasMaximized = maximized;
        if (frontendReady)
            Post(new { version = BridgeVersion, @event = "windowChanged", maximized });
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        UpdateResizeBorder();
    }

    protected override void WndProc(ref Message message)
    {
        // The native frame still supplies sizing and system commands. The WebView draws the title bar.
        if (message.Msg == NonClientSize)
        {
            message.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref message);
        if (message.Msg == GetMinMaxInfo && message.LParam != IntPtr.Zero)
        {
            var screen = Screen.FromHandle(message.HWnd);
            var area = screen.WorkingArea;
            var limits = Marshal.PtrToStructure<MinMax>(message.LParam);
            limits.MaxPosition = new Point(area.X - screen.Bounds.X, area.Y - screen.Bounds.Y);
            limits.MaxSize = area.Size;
            Marshal.StructureToPtr(limits, message.LParam, false);
        }
        if (message.Msg != NonClientHitTest || WindowState != FormWindowState.Normal || message.Result != (IntPtr)1)
            return;
        long coordinates = message.LParam.ToInt64();
        var point = PointToClient(new Point(unchecked((short)coordinates), unchecked((short)(coordinates >> 16))));
        int border = Padding.Left;
        bool left = point.X < border, top = point.Y < border;
        bool right = point.X >= ClientSize.Width - border, bottom = point.Y >= ClientSize.Height - border;
        message.Result = (IntPtr)(top ? left ? 13 : right ? 14 : 12 :
            bottom ? left ? 16 : right ? 17 : 15 : left ? 10 : right ? 11 : 1);
    }

    private void UpdateResizeBorder()
    {
        if (!IsHandleCreated)
            return;
        var padding = new Padding(WindowState == FormWindowState.Maximized ? 0 : LogicalToDeviceUnits(ResizeBorder));
        if (Padding != padding)
            Padding = padding;
    }

    private void UpdateFrameColor() => BackColor = preferences.Value.Theme == "light"
        ? Color.FromArgb(244, 246, 241)
        : Color.FromArgb(25, 28, 26);

    private void ToggleMaximized() => WindowState = WindowState == FormWindowState.Maximized
        ? FormWindowState.Normal
        : FormWindowState.Maximized;

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMax
    {
        public Point Reserved;
        public Size MaxSize;
        public Point MaxPosition;
        public Size MinTrackSize;
        public Size MaxTrackSize;
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref uint value, int size);

    private sealed record DesktopAction(string Action);
}
