using System;
using System.IO;
using System.Runtime.InteropServices;

namespace CleanApp;

internal sealed class MinimumWindowSize
{
    private const uint WmGetMinMaxInfo = 0x0024;
    private const uint WmDpiChanged = 0x02E0, WmSetIcon = 0x0080, WmNcDestroy = 0x0082;
    private IntPtr _smallIcon, _largeIcon;
    private readonly IntPtr _window;
    private readonly SubclassProc _callback;

    public MinimumWindowSize(IntPtr window)
    {
        _window = window;
        _callback = WindowProcedure;
        if (!SetWindowSubclass(window, _callback, UIntPtr.Zero, UIntPtr.Zero))
            throw new InvalidOperationException("Could not set the minimum window size.");
        ApplyIcons();
    }

    public void Remove()
    {
        RemoveWindowSubclass(_window, _callback, UIntPtr.Zero);
        if (_smallIcon != IntPtr.Zero) DestroyIcon(_smallIcon);
        if (_largeIcon != IntPtr.Zero) DestroyIcon(_largeIcon);
        _smallIcon = _largeIcon = IntPtr.Zero;
    }

    private void ApplyIcons()
    {
        // Set separate native handles so the caption never shrinks the taskbar bitmap.
        uint dpi = GetDpiForWindow(_window);
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "SweepingC.ico");
        SetIcon(0, GetSystemMetricsForDpi(49, dpi), ref _smallIcon); // SM_CXSMICON
        SetIcon(1, GetSystemMetricsForDpi(11, dpi), ref _largeIcon); // SM_CXICON

        void SetIcon(int kind, int size, ref IntPtr current)
        {
            var icon = LoadImageW(IntPtr.Zero, path, 1, size, size, 0x10); // IMAGE_ICON, LR_LOADFROMFILE
            if (icon == IntPtr.Zero) return;
            SendMessageW(_window, WmSetIcon, kind, icon);
            if (current != IntPtr.Zero) DestroyIcon(current);
            current = icon;
        }
    }

    private IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        var result = DefSubclassProc(window, message, wParam, lParam);
        if (message == WmDpiChanged) ApplyIcons();
        if (message == WmNcDestroy) Remove();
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
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImageW(IntPtr instance, string path, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr kind, IntPtr icon);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
