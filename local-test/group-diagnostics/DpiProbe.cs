using System;
using System.Runtime.InteropServices;

internal static class DpiProbe
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    public static bool EnablePerMonitorDpi() => SetProcessDpiAwarenessContext(new IntPtr(-4));
}
