using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PokerAssistant.Vision;

public readonly record struct WindowSelectionBounds(int Left, int Top, int Width, int Height)
{
    public bool Contains(int x, int y) => Width > 0 && Height > 0 && x >= Left && y >= Top &&
        (long)x < (long)Left + Width && (long)y < (long)Top + Height;
}

public sealed record WindowSelectionInfo(IntPtr Handle, uint ProcessId, WindowSelectionBounds Bounds)
{
    public bool IsWindow { get; init; } = true;
    public bool IsVisible { get; init; } = true;
    public bool IsMinimized { get; init; }
    public bool IsCloaked { get; init; }
    public bool IsChild { get; init; }
    public bool IsDisabled { get; init; }
    public bool IsInputTransparent { get; init; }
    public IntPtr Owner { get; init; }
    public WindowSelectionBounds? ClientBounds { get; init; }
    public string ClassName { get; init; } = "";
    public string ProcessName { get; init; } = "";
    public string Title { get; init; } = "";
}

public interface IWindowSelectionPlatform
{
    uint CurrentProcessId { get; }
    IReadOnlyList<IntPtr> EnumerateWindowsInZOrder();
    IntPtr WindowFromPoint(int screenX, int screenY);
    IntPtr GetRootWindow(IntPtr handle);
    IntPtr ForegroundWindow { get; }
    bool TryGetWindowInfo(IntPtr handle, out WindowSelectionInfo info);
}

/// <summary>화면의 물리 좌표에서 보이는 실제 최상위 창을 선택합니다. 포커스·권한을 변경하지 않습니다.</summary>
public sealed class WindowSelectionService
{
    private readonly IWindowSelectionPlatform _platform;
    private static readonly HashSet<string> DesktopClasses = new(StringComparer.OrdinalIgnoreCase) { "Progman", "WorkerW", "#32769" };
    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase) { "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "CabinetWClass", "ExploreWClass" };
    private static readonly HashSet<string> HintClasses = new(StringComparer.OrdinalIgnoreCase) { "tooltips_class32", "SysShadow", "ComboLBox", "IME", "MSCTFIME UI" };
    private static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "TextInputHost", "dwm", "sihost"
    };

    public WindowSelectionService(IWindowSelectionPlatform? platform = null) => _platform = platform ?? new NativePlatform();

    public bool TrySelect(int screenX, int screenY, out IntPtr handle, out string message)
    {
        handle = IntPtr.Zero;
        message = "선택한 위치에서 보이는 프로그램 창을 찾지 못했습니다. 게임 창 내부를 다시 선택하세요.";
        try
        {
            IReadOnlyList<IntPtr> windows;
            try { windows = _platform.EnumerateWindowsInZOrder(); }
            catch { windows = Array.Empty<IntPtr>(); }
            var inspected = new HashSet<IntPtr>();
            foreach (var candidate in windows)
            {
                if (!TryResolve(candidate, screenX, screenY, out var info) || !inspected.Add(info.Handle)) continue;
                var disposition = Classify(info);
                if (disposition == CandidateDisposition.Shell)
                {
                    message = "선택한 위치는 Windows 탐색기 또는 시스템 영역입니다. 게임 창 내부를 선택하세요.";
                    return false; // 탐색기에 가린 뒤쪽 게임 창을 잘못 선택하지 않습니다.
                }
                if (disposition == CandidateDisposition.Desktop) continue;
                if (disposition != CandidateDisposition.Eligible) continue;
                return Finish(info, screenX, screenY, out handle, out message);
            }

            // WindowFromPoint는 비활성·일부 관리자 창을 건너뛸 수 있어 위의 Z 순서/경계 검사를 먼저 합니다.
            var hit = _platform.WindowFromPoint(screenX, screenY);
            if (TryResolve(hit, screenX, screenY, out var direct) && Classify(direct) == CandidateDisposition.Eligible)
                return Finish(direct, screenX, screenY, out handle, out message);

            // 최상위 열거/히트 테스트가 실패한 경우에도 전경 창의 실제 클라이언트 내부일 때만 보완합니다.
            if (TryResolve(_platform.ForegroundWindow, screenX, screenY, out var foreground) &&
                Classify(foreground) == CandidateDisposition.Eligible && foreground.ClientBounds is { } client && client.Contains(screenX, screenY))
                return Finish(foreground, screenX, screenY, out handle, out message);
            if (direct != null && Classify(direct) is CandidateDisposition.Desktop or CandidateDisposition.Shell)
                message = "바탕화면이나 시스템 영역 대신 게임 창 내부를 선택하세요.";
            return false;
        }
        catch (Exception ex)
        {
            handle = IntPtr.Zero;
            message = "창 정보를 확인하지 못했습니다. 게임 창을 보이게 한 뒤 다시 선택하세요. " + ex.Message;
            return false;
        }
    }

    private bool TryResolve(IntPtr candidate, int x, int y, out WindowSelectionInfo info)
    {
        info = null!;
        if (candidate == IntPtr.Zero) return false;
        IntPtr root = _platform.GetRootWindow(candidate);
        if (root == IntPtr.Zero) root = candidate;
        if (!_platform.TryGetWindowInfo(root, out var snapshot) || snapshot.Handle != root || !snapshot.IsWindow ||
            !snapshot.IsVisible || snapshot.IsMinimized || snapshot.IsCloaked || snapshot.IsChild || !snapshot.Bounds.Contains(x, y)) return false;
        info = snapshot;
        return true;
    }

    private CandidateDisposition Classify(WindowSelectionInfo info)
    {
        if (info.ProcessId == _platform.CurrentProcessId || info.ProcessName.Equals("PokerAssistant", StringComparison.OrdinalIgnoreCase) ||
            info.IsInputTransparent || HintClasses.Contains(info.ClassName) ||
            info.ClassName.Contains("tooltip", StringComparison.OrdinalIgnoreCase)) return CandidateDisposition.Skip;
        if (DesktopClasses.Contains(info.ClassName)) return CandidateDisposition.Desktop;
        if (info.ProcessId == 0 || ShellClasses.Contains(info.ClassName) || ShellProcesses.Contains(info.ProcessName)) return CandidateDisposition.Shell;
        return CandidateDisposition.Eligible;
    }

    private bool Finish(WindowSelectionInfo initial, int x, int y, out IntPtr handle, out string message)
    {
        handle = IntPtr.Zero;
        if (!TryResolve(initial.Handle, x, y, out var current) || current.Handle != initial.Handle || current.ProcessId != initial.ProcessId ||
            Classify(current) != CandidateDisposition.Eligible)
        {
            message = "선택 도중 창이 이동하거나 종료되었습니다. 게임 창을 다시 선택하세요.";
            return false;
        }
        handle = current.Handle;
        string name = string.IsNullOrWhiteSpace(current.ProcessName) ? $"PID {current.ProcessId}" : current.ProcessName;
        string title = string.IsNullOrWhiteSpace(current.Title) ? $"창 0x{current.Handle:X}" : current.Title;
        message = $"선택한 창: [{name}] {title}";
        return true;
    }

    private enum CandidateDisposition { Eligible, Skip, Desktop, Shell }

    private sealed class NativePlatform : IWindowSelectionPlatform
    {
        public uint CurrentProcessId => (uint)Environment.ProcessId;
        public IntPtr ForegroundWindow => GetForegroundWindow();
        public IntPtr WindowFromPoint(int screenX, int screenY) => NativeWindowFromPoint(new NativePoint { X = screenX, Y = screenY });
        public IntPtr GetRootWindow(IntPtr handle) => handle == IntPtr.Zero ? IntPtr.Zero : GetAncestor(handle, 2);

        public IReadOnlyList<IntPtr> EnumerateWindowsInZOrder()
        {
            var enumerated = new List<IntPtr>();
            EnumWindows((window, _) => { enumerated.Add(window); return true; }, IntPtr.Zero);
            var allowed = enumerated.ToHashSet();
            var ordered = new List<IntPtr>();
            var visited = new HashSet<IntPtr>();
            for (IntPtr window = GetTopWindow(IntPtr.Zero); window != IntPtr.Zero && visited.Count < 10000 && visited.Add(window); window = GetWindow(window, 2))
                if (allowed.Contains(window)) ordered.Add(window);
            foreach (var window in enumerated) if (!visited.Contains(window)) ordered.Add(window);
            return ordered;
        }

        public bool TryGetWindowInfo(IntPtr handle, out WindowSelectionInfo info)
        {
            info = null!;
            if (handle == IntPtr.Zero || !IsWindow(handle) || !ScreenCaptureService.GetWindowBounds(handle, out var bounds)) return false;
            GetWindowThreadProcessId(handle, out uint processId);
            if (processId == CurrentProcessId)
            {
                // 선택 차폐창·WPF 팝업은 제목 메시지나 프로세스 조회 없이 즉시 제외할 수 있게 합니다.
                info = new(handle, processId, new(bounds.Left, bounds.Top, bounds.Width, bounds.Height))
                { IsWindow = IsWindow(handle), IsVisible = IsWindowVisible(handle), IsMinimized = IsIconic(handle) };
                return info.IsWindow;
            }
            long style = WindowLong(handle, -16), extended = WindowLong(handle, -20);
            var className = new StringBuilder(256); GetClassName(handle, className, className.Capacity);
            var title = new StringBuilder(1024); GetWindowText(handle, title, title.Capacity);
            string processName = "";
            if (processId != 0)
            {
                try { using var process = Process.GetProcessById((int)processId); processName = process.ProcessName; }
                catch { /* 관리자/WPL 창도 프로세스 이름 조회 실패만으로 제외하지 않습니다. */ }
            }
            DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int));
            WindowSelectionBounds? clientBounds = null;
            if (GetClientRect(handle, out var client))
            {
                var topLeft = new NativePoint { X = client.Left, Y = client.Top };
                var bottomRight = new NativePoint { X = client.Right, Y = client.Bottom };
                if (ClientToScreen(handle, ref topLeft) && ClientToScreen(handle, ref bottomRight) && bottomRight.X > topLeft.X && bottomRight.Y > topLeft.Y &&
                    topLeft.X >= bounds.Left - 1 && topLeft.Y >= bounds.Top - 1 && bottomRight.X <= bounds.Right + 1 && bottomRight.Y <= bounds.Bottom + 1)
                    clientBounds = new(topLeft.X, topLeft.Y, bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y);
            }
            info = new(handle, processId, new(bounds.Left, bounds.Top, bounds.Width, bounds.Height))
            {
                IsWindow = IsWindow(handle), IsVisible = IsWindowVisible(handle), IsMinimized = IsIconic(handle), IsCloaked = cloaked != 0,
                IsChild = (style & 0x40000000L) != 0, IsDisabled = (style & 0x08000000L) != 0,
                IsInputTransparent = (extended & 0x00080020L) == 0x00080020L, Owner = GetWindow(handle, 4),
                ClassName = className.ToString(), ProcessName = processName, Title = title.ToString(), ClientBounds = clientBounds
            };
            return info.IsWindow;
        }

        private static long WindowLong(IntPtr handle, int index) => IntPtr.Size == 8 ? GetWindowLongPtr(handle, index).ToInt64() : GetWindowLong(handle, index);
        private delegate bool EnumWindowsProcedure(IntPtr window, IntPtr parameter);
        [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProcedure callback, IntPtr parameter);
        [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", EntryPoint = "WindowFromPoint")] private static extern IntPtr NativeWindowFromPoint(NativePoint point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder buffer, int maximum);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder buffer, int maximum);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out NativeRect rectangle);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    }
}
