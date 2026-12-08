using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using PokerAssistant.Vision;

namespace PokerAssistant.UI;

/// <summary>선택 클릭을 받는 단일 입력 차단창. 대상 프로그램에 입력을 보내지 않습니다.</summary>
public partial class WindowPickerOverlay : Window
{
    private readonly DispatcherTimer _inputTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly WindowSelectionService _selection = new();
    private readonly TimeSpan _timeout;
    private WindowPickGesture? _gesture;
    private IntPtr _handle;
    private IntPtr _pendingHandle;
    private uint _pendingProcessId;
    private NativePoint _downPoint;
    private string _pendingMessage = "";
    private bool _awaitingRelease;
    private DateTime _openedAtUtc;
    private bool _closed;

    public IntPtr PickedHwnd { get; private set; }
    public string ResultMessage { get; private set; } = "창 선택을 취소했습니다.";

    public WindowPickerOverlay() : this(TimeSpan.FromSeconds(30)) { }

    internal WindowPickerOverlay(TimeSpan timeout)
    {
        InitializeComponent();
        _timeout = timeout;
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            // Loaded보다 먼저 Owner가 닫혀도 WPF 모달 대기를 먼저 종료합니다.
            if (Owner != null) Owner.Closing += Owner_Closing;
            CoverVirtualDesktop();
        };
        Loaded += (_, _) =>
        {
            if (_closed) return;
            _openedAtUtc = DateTime.UtcNow;
            _gesture = new(_openedAtUtc, IsSelectionButtonDown(), _timeout);
            CoverVirtualDesktop();
            PositionInstructions();
            Focus();
            _inputTimer.Start();
        };
        _inputTimer.Tick += (_, _) => ObserveInput();
        Closed += (_, _) =>
        {
            _closed = true;
            _inputTimer.Stop();
            _gesture?.Cancel();
            if (Owner != null) Owner.Closing -= Owner_Closing;
            if (Mouse.Captured == this) Mouse.Capture(null);
        };
    }

    private static bool IsSelectionButtonDown() => (GetAsyncKeyState(SelectionButtonKey(ScreenCaptureService.GetSystemMetrics(23) != 0)) & 0x8000) != 0;
    internal static int SelectionButtonKey(bool buttonsSwapped) => buttonsSwapped ? 0x02 : 0x01;

    private void Owner_Closing(object? sender, System.ComponentModel.CancelEventArgs e) => Finish("프로그램 창이 닫혀 선택을 취소했습니다.");

    private void CoverVirtualDesktop()
    {
        // WPF DIP가 아닌 가상 데스크톱의 물리 경계로 보조 모니터까지 덮습니다.
        SetWindowPos(_handle, new IntPtr(-1), ScreenCaptureService.GetSystemMetrics(76), ScreenCaptureService.GetSystemMetrics(77),
            ScreenCaptureService.GetSystemMetrics(78), ScreenCaptureService.GetSystemMetrics(79), 0x0010 | 0x0040);
    }

    private void PositionInstructions()
    {
        GetPhysicalCursorPos(out var point);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromPoint(point, 2), ref info)) return;
        var location = PointFromScreen(new System.Windows.Point(info.Work.Left + 24, info.Work.Top + 24));
        InstructionPanel.Margin = new Thickness(Math.Max(0, location.X), Math.Max(0, location.Y), 0, 0);
    }

    private bool IsOverInstructions(NativePoint point)
    {
        var local = InstructionPanel.PointFromScreen(new System.Windows.Point(point.X, point.Y));
        return new Rect(0, 0, InstructionPanel.ActualWidth, InstructionPanel.ActualHeight).Contains(local);
    }

    private void ObserveInput(bool? leftDown = null)
    {
        if (_closed || _gesture == null) return;
        bool down = leftDown ?? IsSelectionButtonDown();
        if ((GetAsyncKeyState(0x1B) & 0x8000) != 0) { Finish("ESC로 창 선택을 취소했습니다."); return; }
        if (DateTime.UtcNow - _openedAtUtc >= _timeout)
        {
            Finish("창 선택 시간이 지났습니다. 창 찍기를 다시 누르거나 대상 창 목록에서 선택하세요.");
            return;
        }
        if (Owner != null && !Owner.IsVisible) { Finish("프로그램 창이 닫혀 선택을 취소했습니다."); return; }

        if (_awaitingRelease)
        {
            if (down) return;
            // down과 up 모두 차단창에서 소비한 다음 창을 닫습니다.
            if (_pendingHandle != IntPtr.Zero)
            {
                bool cursorAvailable = GetPhysicalCursorPos(out var releasedAt);
                bool sameSurface = cursorAvailable && GetAncestor(WindowFromPoint(releasedAt), 2) == _handle && GetForegroundWindow() == _handle;
                bool stationary = cursorAvailable && Math.Abs(releasedAt.X - _downPoint.X) <= 8 && Math.Abs(releasedAt.Y - _downPoint.Y) <= 8;
                ScreenCaptureService.GetWindowThreadProcessId(_pendingHandle, out uint currentProcessId);
                if (sameSurface && stationary && currentProcessId == _pendingProcessId &&
                    _selection.TrySelect(releasedAt.X, releasedAt.Y, out var rechecked, out _) && rechecked == _pendingHandle)
                {
                    PickedHwnd = _pendingHandle;
                    Finish(_pendingMessage);
                    return;
                }
                PickerStatusText.Text = "선택 도중 창이나 마우스 위치가 바뀌었습니다. 게임 창 안쪽을 다시 클릭하세요.";
                _pendingHandle = IntPtr.Zero;
            }
            _awaitingRelease = false;
            if (Mouse.Captured == this) Mouse.Capture(null);
            _gesture = new(_openedAtUtc, false, _timeout);
            return;
        }

        if (!GetPhysicalCursorPos(out var point)) return;
        if (down && IsOverInstructions(point)) return;
        var result = _gesture.Update(DateTime.UtcNow, down, false, point.X, point.Y);
        if (result is not { State: WindowPickState.Selected }) return;
        _awaitingRelease = true;
        // 다른 창이 위로 올라오면 실제 게임에 도달한 클릭을 선택으로 인정하지 않습니다.
        if (GetAncestor(WindowFromPoint(point), 2) != _handle || GetForegroundWindow() != _handle)
        {
            PickerStatusText.Text = "선택창이 게임 위에 표시되지 않습니다. 취소 후 대상 창 목록에서 게임을 선택하세요.";
            return;
        }
        if (IsOverInstructions(point)) return;
        if (Owner != null && ScreenCaptureService.GetWindowBounds(new WindowInteropHelper(Owner).Handle, out var ownerBounds) &&
            point.X >= ownerBounds.Left && point.X < ownerBounds.Right && point.Y >= ownerBounds.Top && point.Y < ownerBounds.Bottom)
        {
            PickerStatusText.Text = "이 프로그램 바깥에 보이는 게임 창 안쪽을 선택하세요.";
            return;
        }

        Mouse.Capture(this, CaptureMode.SubTree);
        if (_selection.TrySelect(point.X, point.Y, out var target, out var message))
        {
            _pendingHandle = target;
            _downPoint = point;
            ScreenCaptureService.GetWindowThreadProcessId(target, out _pendingProcessId);
            _pendingMessage = message;
            PickerStatusText.Text = "선택을 확인했습니다. 마우스 버튼을 놓으면 적용합니다.";
        }
        else PickerStatusText.Text = message;
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (InstructionPanel.IsMouseOver) return;
        e.Handled = true;
        if (e.ChangedButton == MouseButton.Left) ObserveInput(true);
    }

    private void Window_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (InstructionPanel.IsMouseOver && !_awaitingRelease) return;
        e.Handled = true;
        if (e.ChangedButton == MouseButton.Left) ObserveInput(false);
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Finish("ESC로 창 선택을 취소했습니다.");
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Finish("창 선택을 취소했습니다.");

    private void Finish(string message)
    {
        if (_closed) return;
        ResultMessage = message;
        _inputTimer.Stop();
        Close(); // MainWindow가 ShowDialog 반환 후에만 대상을 적용합니다.
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetPhysicalCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr handle, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
