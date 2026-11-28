using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace LiaDesktop.Services;

/// <summary>Full HWND capture (PrintWindow PW_RENDERFULLCONTENT) — same path as CI smoke layout shots.</summary>
public static class WindowCapture
{
    const uint PwRenderFullContent = 2;

    public static void SaveHwndPng(IntPtr hwnd, string path)
    {
        if (hwnd == IntPtr.Zero) throw new ArgumentException("hwnd");
        if (!GetWindowRect(hwnd, out var r))
            throw new InvalidOperationException("GetWindowRect failed");
        var w = Math.Max(100, r.Right - r.Left);
        var h = Math.Max(100, r.Bottom - r.Top);
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        var hdc = g.GetHdc();
        var ok = false;
        try
        {
            ok = PrintWindow(hwnd, hdc, PwRenderFullContent);
        }
        finally
        {
            g.ReleaseHdc(hdc);
        }
        if (!ok)
        {
            g.CopyFromScreen(r.Left, r.Top, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
        }
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        bmp.Save(path, ImageFormat.Png);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
}
