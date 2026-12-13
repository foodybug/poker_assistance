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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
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
    private static extern IntPtr GetTopWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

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
        return new WindowSelectionService().TrySelect(screenX, screenY, out var window, out _) ? window : IntPtr.Zero;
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
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;

            if (!GetWindowBounds(hWnd, out RECT r)) return true;
            if (r.Width < 150 || r.Height < 100) return true;

            uint pid = 0;
            GetWindowThreadProcessId(hWnd, out pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return true;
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

    /// <summary>모든 모니터를 포함하는 물리 픽셀 경계. 보정과 분석이 같은 좌표계를 사용합니다.</summary>
    public static RECT GetDesktopBounds() => new()
    {
        Left = GetSystemMetrics(76),
        Top = GetSystemMetrics(77),
        Right = GetSystemMetrics(76) + GetSystemMetrics(78),
        Bottom = GetSystemMetrics(77) + GetSystemMetrics(79)
    };

    public static Bitmap? CaptureWindow(IntPtr hWnd) => CaptureWindow(hWnd, out _);

    public static Bitmap? CaptureWindow(IntPtr hWnd, out string diagnostic)
    {
        diagnostic = "";
        if (hWnd == IntPtr.Zero) { diagnostic = "대상 게임 창을 먼저 지정하세요."; return null; }
        if (!IsWindowVisible(hWnd)) { diagnostic = "대상 창이 닫혔거나 숨겨져 있습니다. 창을 다시 지정하세요."; return null; }
        if (IsIconic(hWnd)) { diagnostic = "대상 창이 최소화되어 있습니다. 게임 창을 복원하세요."; return null; }

        if (!GetWindowBounds(hWnd, out RECT rect) || rect.Width <= 20 || rect.Height <= 20)
        {
            diagnostic = "대상 창의 크기와 위치를 확인하지 못했습니다. 게임을 창 모드로 표시하고 다시 지정하세요.";
            return null;
        }
        GetWindowThreadProcessId(hWnd, out uint targetProcessId);
        if (targetProcessId == 0) { diagnostic = "대상 창의 프로세스를 확인하지 못했습니다. 창을 다시 지정하세요."; return null; }

        // GPU 게임이 PrintWindow를 처리하지 않거나 오래 대기하는 경우를 피합니다.
        // 실제로 가려지지 않은 창만 화면에서 먼저 읽으며, 선택 차폐창/HUD도 가림으로 취급합니다.
        if (IsWindowUnobscured(hWnd, rect))
        {
            var screenFrame = CaptureDesktopRegion(new Rectangle(rect.Left, rect.Top, rect.Width, rect.Height));
            if (screenFrame != null && IsFrameUsable(screenFrame) && IsSameVisibleTarget(hWnd, targetProcessId, rect))
            {
                diagnostic = $"화면 복사 성공 · {rect.Width}×{rect.Height}px";
                return screenFrame;
            }
            screenFrame?.Dispose();
        }

        if (!IsSameTarget(hWnd, targetProcessId, rect)) { diagnostic = "캡처 도중 대상 창이 이동·종료되거나 프로세스가 바뀌었습니다. 다시 캡처하세요."; return null; }
        // 가려진 창은 자체 렌더링으로만 읽습니다. 다른 앱의 픽셀이 섞이지 않습니다.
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
                if (IsFrameUsable(crop) && IsSameTarget(hWnd, targetProcessId, rect))
                {
                    diagnostic = $"창 자체 렌더링 성공 · {rect.Width}×{rect.Height}px";
                    return crop;
                }
                crop.Dispose();
            }
        }

        // PrintWindow를 지원하지 않는 앱은 창이 실제로 보일 때만 화면 복사를 허용합니다.
        if (!IsWindowUnobscured(hWnd, rect))
        {
            diagnostic = "게임 창이 다른 창에 가려져 있고 창 자체 캡처도 지원되지 않습니다. 이 앱과 다른 창을 게임 바깥으로 옮기세요.";
            return null;
        }
        var visible = CaptureDesktopRegion(new Rectangle(rect.Left, rect.Top, rect.Width, rect.Height));
        if (visible != null && (!IsFrameUsable(visible) || !IsSameVisibleTarget(hWnd, targetProcessId, rect)))
        {
            visible.Dispose();
            diagnostic = "캡처가 검정·단색이거나 캡처 도중 창이 바뀌었습니다. 게임을 창 모드로 표시하고 화면 캡처 제한을 확인하세요.";
            return null;
        }
        diagnostic = visible == null ? "화면 복사에 실패했습니다. 잠금 화면·원격 세션·게임의 캡처 제한을 확인하세요."
            : $"화면 복사 성공 · {rect.Width}×{rect.Height}px";
        return visible;
    }

    private static bool IsSameTarget(IntPtr target, uint processId, RECT bounds)
    {
        GetWindowThreadProcessId(target, out uint currentProcessId);
        return currentProcessId == processId && IsWindowVisible(target) && !IsIconic(target) &&
            GetWindowBounds(target, out var current) && current.Left == bounds.Left && current.Top == bounds.Top &&
            current.Right == bounds.Right && current.Bottom == bounds.Bottom;
    }

    private static bool IsSameVisibleTarget(IntPtr target, uint processId, RECT bounds) =>
        IsSameTarget(target, processId, bounds) && IsWindowUnobscured(target, bounds);

    internal static bool IsWindowUnobscured(IntPtr target, RECT bounds)
    {
        // 점 표본은 작은 HUD를 놓치고 WindowFromPoint는 비활성 게임을 건너뛸 수 있습니다.
        // 실제 Z 순서에서 대상보다 앞에 있는 모든 창과의 사각형 교차를 확인합니다.
        var visited = new HashSet<IntPtr>();
        for (IntPtr window = GetTopWindow(IntPtr.Zero); window != IntPtr.Zero && visited.Count < 10000 && visited.Add(window); window = GetWindow(window, 2))
        {
            if (window == target) return IsWindowVisible(target) && !IsIconic(target);
            if (!IsWindowVisible(window) || IsIconic(window)) continue;
            if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            if (!GetWindowBounds(window, out var other))
            {
                if (GetWindowRect(window, out var raw) && (raw.Width <= 0 || raw.Height <= 0)) continue;
                return false;
            }
            if (other.Left < bounds.Right && other.Right > bounds.Left && other.Top < bounds.Bottom && other.Bottom > bounds.Top)
                return false; // 자체 HUD와 선택창도 캡처 픽셀을 가리는 창입니다.
        }
        return false;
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

    public static Bitmap? CaptureDesktopRegion(Rectangle region) => CaptureDesktopRegion(region, out _);

    public static Bitmap? CaptureDesktopRegion(Rectangle region, out string diagnostic)
    {
        diagnostic = "";
        if (region.Width <= 0 || region.Height <= 0)
        {
            diagnostic = "캡처할 화면의 물리 픽셀 크기가 유효하지 않습니다.";
            return null;
        }
        int w = region.Width;
        int h = region.Height;
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        try
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(region.Left, region.Top, 0, 0, region.Size, CopyPixelOperation.SourceCopy);
            }
        }
        catch (Exception ex)
        {
            bmp.Dispose();
            diagnostic = $"화면 복사 실패: {ex.Message}";
            return null;
        }
        diagnostic = $"바탕화면 복사 성공 · {w}×{h}px";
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
