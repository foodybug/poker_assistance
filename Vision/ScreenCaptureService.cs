using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace PokerAssistant.Vision;

public class ScreenCaptureService
{
    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT Point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint GA_ROOT = 2;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    public static IntPtr GetRootWindowFromPoint(int screenX, int screenY)
    {
        var pt = new POINT { X = screenX, Y = screenY };
        IntPtr hwnd = WindowFromPoint(pt);
        if (hwnd != IntPtr.Zero)
        {
            IntPtr root = GetAncestor(hwnd, GA_ROOT);
            if (root != IntPtr.Zero) return root;
        }
        return hwnd;
    }

    public static string GetWindowDisplay(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return "기본 바탕화면 (전체 화면)";
        var sb = new StringBuilder(256);
        GetWindowText(hWnd, sb, 256);
        string title = sb.ToString();

        uint pid = 0;
        GetWindowThreadProcessId(hWnd, out pid);
        string procName = "";
        if (pid > 0)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return string.IsNullOrEmpty(procName) ? $"창 (0x{hWnd:X})" : $"[{procName}] (0x{hWnd:X})";
        }
        return string.IsNullOrEmpty(procName) ? title : $"[{procName}] {title}";
    }

    public static List<(IntPtr Hwnd, string Title)> FindWindows(string keywordFilter)
    {
        var results = new List<(IntPtr Hwnd, string Title)>();
        var keywords = keywordFilter.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        EnumWindows((hWnd, lParam) =>
        {
            if (!IsWindowVisible(hWnd)) return true;

            GetWindowRect(hWnd, out RECT r);
            if (r.Width < 150 || r.Height < 100) return true;

            uint pid = 0;
            GetWindowThreadProcessId(hWnd, out pid);
            string procName = "";
            if (pid > 0)
            {
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    procName = proc.ProcessName;
                }
                catch { }
            }

            // Exclude common system background noise
            if (procName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                procName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                procName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                procName.Equals("PokerAssistant", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var sb = new StringBuilder(256);
            GetWindowText(hWnd, sb, 256);
            string title = sb.ToString();

            string display = GetWindowDisplay(hWnd);

            if (keywords.Length == 0)
            {
                results.Add((hWnd, display));
            }
            else
            {
                bool matched = false;
                foreach (var kw in keywords)
                {
                    if (procName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                        title.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }
                }
                if (matched)
                {
                    results.Add((hWnd, display));
                }
            }
            return true;
        }, IntPtr.Zero);

        return results;
    }

    public static bool GetWindowBounds(IntPtr hWnd, out RECT rect)
    {
        rect = default;
        if (hWnd == IntPtr.Zero) return false;
        int hr = DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>());
        if (hr == 0 && rect.Width > 0 && rect.Height > 0)
        {
            return true;
        }
        return GetWindowRect(hWnd, out rect) && rect.Width > 0 && rect.Height > 0;
    }

    public static Bitmap? CaptureWindow(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !IsWindowVisible(hWnd) || IsIconic(hWnd)) return null;

        if (!GetWindowBounds(hWnd, out RECT rect) || rect.Width <= 20 || rect.Height <= 20)
        {
            return null;
        }

        // 화면 좌표 복사보다 창 자체의 렌더링을 우선합니다. 가려진 창도 다른 앱의 픽셀이 섞이지 않습니다.
        if (GetWindowRect(hWnd, out RECT windowRect) && windowRect.Width > 20 && windowRect.Height > 20)
        {
            using var rendered = new Bitmap(windowRect.Width, windowRect.Height, PixelFormat.Format32bppArgb);
            bool printed = false;
            try
            {
                using var graphics = Graphics.FromImage(rendered);
                IntPtr hdc = graphics.GetHdc();
                try { printed = PrintWindow(hWnd, hdc, 2); }
                finally { graphics.ReleaseHdc(hdc); }
            }
            catch { }
            int x = rect.Left - windowRect.Left, y = rect.Top - windowRect.Top;
            if (printed && x >= 0 && y >= 0 && x + rect.Width <= rendered.Width && y + rect.Height <= rendered.Height)
            {
                var crop = rendered.Clone(new Rectangle(x, y, rect.Width, rect.Height), PixelFormat.Format32bppArgb);
                if (IsFrameUsable(crop)) return crop;
                crop.Dispose();
            }
        }

        // PrintWindow를 지원하지 않는 앱은 창이 실제로 보일 때만 화면 복사를 허용합니다.
        if (!IsWindowUnobscured(hWnd, rect)) return null;
        var visible = CaptureDesktopRegion(new Rectangle(rect.Left, rect.Top, rect.Width, rect.Height));
        if (visible != null && !IsFrameUsable(visible))
        {
            visible.Dispose();
            return null;
        }
        return visible;
    }

    private static bool IsWindowUnobscured(IntPtr target, RECT bounds)
    {
        for (int row = 0; row < 9; row++)
            for (int col = 0; col < 9; col++)
            {
                var point = new POINT
                {
                    X = bounds.Left + (int)((col + 0.5) * bounds.Width / 9),
                    Y = bounds.Top + (int)((row + 0.5) * bounds.Height / 9)
                };
                var visible = WindowFromPoint(point);
                if (visible == IntPtr.Zero || (visible != target && GetAncestor(visible, GA_ROOT) != target)) return false;
            }
        return true;
    }

    internal static bool IsFrameUsable(Bitmap bitmap)
    {
        if (bitmap.Width < 20 || bitmap.Height < 20) return false;
        int minimum = 255, maximum = 0;
        double sum = 0, sumSquares = 0;
        int count = 0;
        for (int y = 0; y < bitmap.Height; y += Math.Max(1, bitmap.Height / 32))
            for (int x = 0; x < bitmap.Width; x += Math.Max(1, bitmap.Width / 32))
            {
                var pixel = bitmap.GetPixel(x, y);
                int value = (pixel.R * 30 + pixel.G * 59 + pixel.B * 11) / 100;
                minimum = Math.Min(minimum, value);
                maximum = Math.Max(maximum, value);
                sum += value; sumSquares += value * value; count++;
            }
        return maximum - minimum >= 12 && sumSquares / count - Math.Pow(sum / count, 2) >= 4;
    }

    public static Bitmap? CaptureDesktopRegion(Rectangle region)
    {
        int w = Math.Max(1, region.Width);
        int h = Math.Max(1, region.Height);
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        try
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(region.Left, region.Top, 0, 0, region.Size, CopyPixelOperation.SourceCopy);
            }
        }
        catch
        {
            bmp.Dispose();
            return null;
        }
        return bmp;
    }

    public static Bitmap CropRegion(Bitmap source, float rx, float ry, float rw, float rh)
    {
        if (!float.IsFinite(rx) || !float.IsFinite(ry) || !float.IsFinite(rw) || !float.IsFinite(rh) ||
            rx < 0 || ry < 0 || rw <= 0 || rh <= 0 || rx + rw > 1.001f || ry + rh > 1.001f)
            throw new ArgumentOutOfRangeException(nameof(rx), "캡처 영역은 화면 내부의 유효한 비율이어야 합니다.");
        int x = Math.Max(0, (int)(source.Width * rx));
        int y = Math.Max(0, (int)(source.Height * ry));
        int w = Math.Min(source.Width - x, (int)(source.Width * rw));
        int h = Math.Min(source.Height - y, (int)(source.Height * rh));

        if (w <= 0 || h <= 0) return new Bitmap(10, 10);

        var rect = new Rectangle(x, y, w, h);
        return source.Clone(rect, source.PixelFormat);
    }
}
