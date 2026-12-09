using System;
using System.Drawing;
using System.Runtime.InteropServices;
using Accessibility;

internal static class MsaaProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromPoint(NativePoint point,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible accessible, IntPtr child);

    [DllImport("oleacc.dll")]
    private static extern int WindowFromAccessibleObject([MarshalAs(UnmanagedType.Interface)] IAccessible accessible,
        out IntPtr window);

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(IntPtr variant);

    public static void Inspect(Point point, Rectangle expected, string expectedName)
    {
        var variant = Marshal.AllocCoTaskMem(32);
        try
        {
            for (var i = 0; i < 32; i++) Marshal.WriteByte(variant, i, 0);
            var hr = AccessibleObjectFromPoint(new NativePoint { X = point.X, Y = point.Y }, out var accessible, variant);
            Console.WriteLine($"msaaHitHresult={unchecked((uint)hr):X8}; objectAvailable={accessible is not null}");
            if (hr < 0 || accessible is null) return;
            object child = Marshal.GetObjectForNativeVariant(variant) ?? 0;
            accessible.accLocation(out var x, out var y, out var width, out var height, child);
            var bounds = new Rectangle(x, y, width, height);
            var windowResult = WindowFromAccessibleObject(accessible, out var handle);
            Console.WriteLine($"msaaChildType={child.GetType().Name}; msaaBoundsMatchButton={bounds == expected}; msaaBoundsContainPoint={bounds.Contains(point)}; msaaNameMatches={accessible.get_accName(child) == expectedName}; windowAvailable={windowResult >= 0 && handle != IntPtr.Zero}");
        }
        catch (Exception error)
        {
            Console.WriteLine($"msaaReadError={error.GetType().Name}; hresult={unchecked((uint)error.HResult):X8}");
        }
        finally
        {
            VariantClear(variant);
            Marshal.FreeCoTaskMem(variant);
        }
    }
}
