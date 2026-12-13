using System;
using System.Runtime.InteropServices;

namespace CleanApp;

internal sealed class MinimumWindowSize
{
    private const uint WmGetMinMaxInfo = 0x0024;
    private readonly IntPtr _window;
    private readonly SubclassProc _callback;

    public MinimumWindowSize(IntPtr window)
    {
        _window = window;
        _callback = WindowProcedure;
        if (!SetWindowSubclass(window, _callback, UIntPtr.Zero, UIntPtr.Zero))
            throw new InvalidOperationException("Could not set the minimum window size.");
    }

    public void Remove() => RemoveWindowSubclass(_window, _callback, UIntPtr.Zero);

    private IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        var result = DefSubclassProc(window, message, wParam, lParam);
        if (message == WmGetMinMaxInfo)
        {
            var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            var scale = GetDpiForWindow(window) / 96.0;
            info.MinTrackSize.X = (int)Math.Ceiling(640 * scale);
            info.MinTrackSize.Y = (int)Math.Ceiling(480 * scale);
            Marshal.StructureToPtr(info, lParam, false);
        }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MinMaxInfo
    {
        public Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }
    private delegate IntPtr SubclassProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr window, SubclassProc callback, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr window, SubclassProc callback, UIntPtr id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
}
