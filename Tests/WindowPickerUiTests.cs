using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PokerAssistant.UI;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

/// <summary>--smoke-picker 전용 STA WPF 검증. 실제 마우스/키보드 입력이나 다른 프로세스 조작은 하지 않습니다.</summary>
internal static class WindowPickerUiTests
{
    private static readonly bool VerboseTrace = Environment.GetEnvironmentVariable("POKER_PICKER_UI_TRACE") == "1";
    internal static int RunAllTests()
    {
        if (Application.Current == null || !App.IsSmokeTest || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            Console.WriteLine("[FAIL] Picker UI: STA WPF Application과 App.IsSmokeTest=true인 --smoke-picker 분기가 필요합니다.");
            return 1;
        }
        var app = Application.Current;
        var oldShutdown = app.ShutdownMode;
        var oldMain = app.MainWindow;
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        int passed = 0, failed = 0;
        var testWindows = new List<Window>();
        void Check(string name, Action test)
        {
            Trace($"test begin: {name}");
            try { test(); passed++; Console.WriteLine($"[PASS] Picker UI: {name}"); }
            catch (Exception exception) { failed++; Console.WriteLine($"[FAIL] Picker UI: {name}: {exception}"); }
            finally
            {
                Trace($"test cleanup begin: {name}");
                foreach (var picker in app.Windows.OfType<WindowPickerOverlay>().ToArray()) Close(picker);
                foreach (var window in testWindows.ToArray()) Close(window);
                testWindows.Clear();
                Trace($"test cleanup returned: {name}");
            }
        }
        Window Owner()
        {
            Trace("synthetic owner constructor begin");
            var owner = new Window { Title = "Picker synthetic owner", Width = 320, Height = 160,
                Left = 40, Top = 40, ShowInTaskbar = false, ShowActivated = false, Background = Brushes.White };
            testWindows.Add(owner);
            Trace("synthetic owner Show begin"); owner.Show(); Trace("synthetic owner Show returned");
            Trace("synthetic owner loaded pump begin"); PumpUntil(() => owner.IsLoaded, TimeSpan.FromSeconds(2)); Trace("synthetic owner loaded pump returned");
            return owner;
        }
        MainWindow Main()
        {
            var main = new MainWindow { ShowActivated = false, ShowInTaskbar = false };
            testWindows.Add(main); app.MainWindow = main; main.Show();
            PumpUntil(() => main.IsLoaded, TimeSpan.FromSeconds(3));
            return main;
        }
        try
        {
            Check("합성 ESC는 Closing/Closed 각 1회, owner 입력 활성 상태 복구", () =>
            {
                var owner = Owner();
                var picker = new WindowPickerOverlay() { Owner = owner };
                int closing = 0, closed = 0;
                picker.Closing += (_, _) => closing++;
                picker.Closed += (_, _) => closed++;
                Dialog(picker, () => RaiseEscape(picker));
                Assert(closing == 1 && closed == 1 && !picker.IsVisible && picker.PickedHwnd == IntPtr.Zero, "ESC 종료 횟수 또는 취소 결과가 올바르지 않습니다.");
                Assert(IsWindowEnabled(new WindowInteropHelper(owner).Handle), "모달 종료 후 owner가 비활성 상태로 남았습니다.");
                Assert(!app.Windows.OfType<WindowPickerOverlay>().Any(), "ESC 종료 뒤 picker 창이 남았습니다.");
            });
            Check("짧은 제한 시간의 모달 picker가 자동 종료되고 잔류하지 않음", () =>
            {
                var owner = Owner();
                var picker = new WindowPickerOverlay(TimeSpan.FromMilliseconds(60)) { Owner = owner };
                int closed = 0; picker.Closed += (_, _) => closed++;
                var elapsed = Stopwatch.StartNew(); Dialog(picker);
                Assert(closed == 1 && elapsed.Elapsed < TimeSpan.FromSeconds(2) && picker.PickedHwnd == IntPtr.Zero && picker.ResultMessage.Contains("시간", StringComparison.Ordinal),
                    "시간 초과 결과 또는 종료가 확인되지 않았습니다.");
                Assert(!app.Windows.OfType<WindowPickerOverlay>().Any(), "시간 초과 뒤 picker가 남았습니다.");
            });
            Check("alpha 1 배경·선택 입력 차단 스타일·가상 데스크톱 전체 경계", () =>
            {
                var owner = Owner();
                var picker = new WindowPickerOverlay() { Owner = owner };
                Dialog(picker, () =>
                {
                    var background = picker.Background as SolidColorBrush;
                    Assert(background?.Color.A == 1, "기존 어두운 전면 배경 대신 alpha=1이어야 합니다.");
                    Assert(!picker.ShowInTaskbar && picker.ShowActivated, "선택 입력 차단창의 활성/작업표시줄 상태가 잘못되었습니다.");
                    IntPtr handle = new WindowInteropHelper(picker).Handle;
                    long extended = IntPtr.Size == 8 ? GetWindowLongPtr(handle, -20).ToInt64() : GetWindowLong(handle, -20);
                    const long transparent = 0x20, noActivate = 0x08000000, layered = 0x00080000;
                    Assert((extended & transparent) == 0 && (extended & noActivate) == 0 && (extended & layered) != 0,
                        "선택 클릭을 차단해야 하므로 layered 창에 transparent/noactivate 스타일이 있으면 안 됩니다.");
                    Assert(GetWindowRect(handle, out var bounds), "합성 picker의 native 경계를 읽지 못했습니다.");
                    int x = GetSystemMetrics(76), y = GetSystemMetrics(77), width = GetSystemMetrics(78), height = GetSystemMetrics(79);
                    Console.WriteLine($"[INFO] Picker UI native bounds: desktop=({x},{y},{width},{height}), picker=({bounds.Left},{bounds.Top},{bounds.Right - bounds.Left},{bounds.Bottom - bounds.Top})");
                    Assert(width > 0 && height > 0 && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top &&
                        Math.Abs((long)bounds.Left - x) <= 2 && Math.Abs((long)bounds.Top - y) <= 2 &&
                        Math.Abs((long)bounds.Right - ((long)x + width)) <= 2 && Math.Abs((long)bounds.Bottom - ((long)y + height)) <= 2,
                        "native picker 경계가 가상 데스크톱 전체 물리 경계와 일치하지 않습니다(DPI/배치 시점 확인 필요).");
                    IntPtr ownerHandle = new WindowInteropHelper(owner).Handle;
                    Assert(ScreenCaptureService.GetWindowBounds(ownerHandle, out var ownerBounds), "합성 owner의 native 경계를 읽지 못했습니다.");
                    Assert(!ScreenCaptureService.IsWindowUnobscured(ownerHandle, ownerBounds),
                        "자체 alpha 1 선택 차폐창도 owner의 캡처 픽셀을 가리는 창으로 인정해야 합니다.");
                    RaiseEscape(picker);
                });
            });
            Check("합성 topmost 5×5px 가림도 보이는 창 복사 가드가 놓치지 않음", () =>
            {
                var owner = Owner();
                owner.Topmost = true;
                IntPtr ownerHandle = new WindowInteropHelper(owner).Handle;
                ScreenCaptureService.GetWindowThreadProcessId(ownerHandle, out uint ownerProcess);
                Assert(ownerProcess == (uint)Environment.ProcessId, "합성 owner가 현재 프로세스에 속하지 않습니다.");
                Assert(SetWindowPos(ownerHandle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040),
                    "합성 owner의 topmost 배치를 적용하지 못했습니다.");
                Assert(ScreenCaptureService.GetWindowBounds(ownerHandle, out var ownerBounds), "합성 owner 경계가 없습니다.");
                Assert(ScreenCaptureService.IsWindowUnobscured(ownerHandle, ownerBounds), "5px popup 전 기준 owner가 이미 가려져 있어 가림 검증을 할 수 없습니다.");
                var popup = new Window
                {
                    Title = "Picker synthetic 5px occluder", Owner = owner, Width = 5, Height = 5,
                    WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false, ShowActivated = false, Topmost = true, Background = Brushes.Red
                };
                testWindows.Add(popup);
                popup.Show();
                PumpUntil(() => popup.IsLoaded, TimeSpan.FromSeconds(2));
                IntPtr popupHandle = new WindowInteropHelper(popup).Handle;
                ScreenCaptureService.GetWindowThreadProcessId(popupHandle, out uint popupProcess);
                Assert(popupProcess == (uint)Environment.ProcessId, "5px 가림 창이 현재 프로세스에 속하지 않습니다.");
                // 실제 화면 픽셀을 읽지 않고, 본인 합성 HWND의 위치/크기만 물리 5px로 정합니다.
                int left = ownerBounds.Left + (ownerBounds.Right - ownerBounds.Left) / 3;
                int top = ownerBounds.Top + (ownerBounds.Bottom - ownerBounds.Top) / 3;
                Assert(SetWindowPos(popupHandle, new IntPtr(-1), left, top, 5, 5, 0x0010 | 0x0040), "합성 5px 가림 창 배치 실패");
                Assert(GetWindowRect(popupHandle, out var popupBounds) && popupBounds.Right - popupBounds.Left == 5 && popupBounds.Bottom - popupBounds.Top == 5,
                    "합성 가림 창이 native 5×5px가 아닙니다.");
                Assert(!ScreenCaptureService.IsWindowUnobscured(ownerHandle, ownerBounds), "점 표본 사이의 작은 topmost 가림을 놓쳤습니다.");
                Close(popup);
                Assert(ScreenCaptureService.IsWindowUnobscured(ownerHandle, ownerBounds), "합성 가림 창 종료 후에도 기준 owner가 가림 상태로 남았습니다.");
            });
            Check("선택 취소 버튼의 합성 Routed Click도 모달 창을 정리", () =>
            {
                var owner = Owner();
                var picker = new WindowPickerOverlay() { Owner = owner };
                int closed = 0; picker.Closed += (_, _) => closed++;
                Dialog(picker, () =>
                {
                    var cancel = LogicalChildren<Button>(picker).Single(button => button.Content?.ToString()?.Contains("취소", StringComparison.Ordinal) == true);
                    cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, cancel));
                });
                Assert(closed == 1 && picker.PickedHwnd == IntPtr.Zero && picker.ResultMessage.Contains("취소", StringComparison.Ordinal) &&
                    !app.Windows.OfType<WindowPickerOverlay>().Any(), "취소 버튼 이벤트 뒤 picker가 정리되지 않았습니다.");
            });
            Check("초기 Loaded 이전 owner.Close 경로도 SourceInitialized 구독으로 모달 frame 정리", () =>
            {
                var owner = Owner();
                var picker = new WindowPickerOverlay() { Owner = owner };
                int closed = 0;
                owner.Closing += (_, args) => Trace($"owner Closing cancel={args.Cancel}");
                owner.Closed += (_, _) => Trace("owner Closed");
                picker.Closing += (_, args) => Trace($"owned picker Closing cancel={args.Cancel}");
                picker.Closed += (_, _) => { closed++; Trace("owned picker Closed"); };
                Trace("owner-close test: entering modal dialog");
                Dialog(picker, () => { Trace("owner.Close begin"); owner.Close(); Trace("owner.Close returned"); });
                Trace("owner-close test: modal dialog returned");
                Assert(closed == 1 && !picker.IsVisible && !app.Windows.OfType<WindowPickerOverlay>().Any(), "owner 종료 후 모달 창이 남았습니다.");
            });
            Check("MainWindow에서 연속 선택 버튼 호출도 picker는 한 개", () =>
            {
                var main = Main();
                var pickButton = main.FindName("PickWindowBtn") as Button ?? throw new InvalidOperationException("선택 버튼을 찾지 못했습니다.");
                Assert(pickButton.IsEnabled, "선택 전 버튼이 비활성 상태입니다.");
                bool firstReturned = false, secondReturned = false, secondPosted = false, flagSeen = false, disabledSeen = false;
                int maximum = 0;
                Exception? failure = null;
                var monitor = Timer(TimeSpan.FromMilliseconds(10), () =>
                {
                    var pickers = app.Windows.OfType<WindowPickerOverlay>().Where(p => p.Owner == main && p.IsVisible).ToArray();
                    maximum = Math.Max(maximum, pickers.Length);
                    if (pickers.Length == 0) return;
                    flagSeen |= main.IsWindowPickerOpen;
                    disabledSeen |= !pickButton.IsEnabled;
                    if (secondPosted) return;
                    secondPosted = true;
                    main.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { main.OpenWindowPickerForTest(); } catch (Exception exception) { failure = exception; }
                        finally { secondReturned = true; }
                    }));
                });
                var closer = OneShot(TimeSpan.FromMilliseconds(300), () =>
                {
                    foreach (var picker in app.Windows.OfType<WindowPickerOverlay>().Where(p => p.Owner == main).Reverse().ToArray()) RaiseEscape(picker);
                });
                try
                {
                    main.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { main.OpenWindowPickerForTest(); } catch (Exception exception) { failure = exception; }
                        finally { firstReturned = true; }
                    }));
                    PumpUntil(() => firstReturned && secondReturned, TimeSpan.FromSeconds(3), () => ClosePickers(main));
                }
                finally { monitor.Stop(); closer.Stop(); ClosePickers(main); }
                if (failure != null) throw failure;
                Assert(flagSeen && disabledSeen && pickButton.IsEnabled && maximum == 1 && !main.IsWindowPickerOpen,
                    "중복 모달/열림 플래그 또는 선택 버튼의 disabled→enabled 복구가 올바르지 않습니다.");
                Assert(!app.Windows.OfType<WindowPickerOverlay>().Any(), "중복 호출 뒤 잔류 picker가 있습니다.");
            });
            Check("MainWindow에서 열기·취소를 반복해도 창과 플래그 누적 없음", () =>
            {
                var main = Main();
                for (int i = 0; i < 3; i++)
                {
                    var cancel = OneShot(TimeSpan.FromMilliseconds(80), () =>
                    {
                        foreach (var picker in app.Windows.OfType<WindowPickerOverlay>().Where(p => p.Owner == main).ToArray()) RaiseEscape(picker);
                    });
                    var watchdog = OneShot(TimeSpan.FromSeconds(2), () => ClosePickers(main));
                    try { main.OpenWindowPickerForTest(); }
                    finally { cancel.Stop(); watchdog.Stop(); ClosePickers(main); }
                    Assert(!main.IsWindowPickerOpen && !app.Windows.OfType<WindowPickerOverlay>().Any(), "반복 취소 뒤 창/열림 상태가 남았습니다.");
                }
            });
            Check("MainWindow 자체 종료 후 picker 열린 상태가 남지 않음", () =>
            {
                var main = Main();
                bool wasOpen = false;
                var closeOwner = OneShot(TimeSpan.FromMilliseconds(100), () => { wasOpen = main.IsWindowPickerOpen; main.Close(); });
                var watchdog = OneShot(TimeSpan.FromSeconds(2), () => ClosePickers(main));
                try { main.OpenWindowPickerForTest(); }
                finally { closeOwner.Stop(); watchdog.Stop(); ClosePickers(main); }
                Assert(wasOpen && !main.IsWindowPickerOpen && !app.Windows.OfType<WindowPickerOverlay>().Any(), "MainWindow 종료 후 picker가 정리되지 않았습니다.");
            });
        }
        finally
        {
            foreach (var picker in app.Windows.OfType<WindowPickerOverlay>().ToArray()) Close(picker);
            foreach (var window in testWindows) Close(window);
            if (oldMain != null && app.Windows.Cast<Window>().Contains(oldMain)) app.MainWindow = oldMain;
            app.ShutdownMode = oldShutdown;
        }
        Console.WriteLine($"=== Window picker WPF UI: {passed} passed, {failed} failed; native input sent 0 ===");
        return failed;
    }

    private static void Dialog(WindowPickerOverlay picker, Action? action = null)
    {
        Exception? failure = null;
        bool expired = false;
        DispatcherTimer? actor = action == null ? null : OneShot(TimeSpan.FromMilliseconds(60), () =>
        {
            try { Trace("dialog action begin"); action(); Trace("dialog action returned"); }
            catch (Exception exception) { failure = exception; Trace($"dialog action error: {exception.Message}"); Close(picker); }
        });
        var watchdog = OneShot(TimeSpan.FromSeconds(2), () => { expired = true; Trace("dialog watchdog: Close begin"); Close(picker); Trace("dialog watchdog: Close returned"); });
        try { Trace("ShowDialog begin"); picker.ShowDialog(); Trace("ShowDialog returned"); }
        finally { Trace("dialog finally begin"); actor?.Stop(); watchdog.Stop(); Close(picker); Trace("dialog finally returned"); }
        if (failure != null) throw failure;
        Assert(!expired, "모달 picker가 2초 watchdog 전까지 종료되지 않았습니다.");
    }
    private static void RaiseEscape(Window window)
    {
        var source = PresentationSource.FromVisual(window);
        if (source == null) throw new InvalidOperationException("표시된 합성 창의 PresentationSource가 없습니다.");
        var preview = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        window.RaiseEvent(preview);
        if (window.IsVisible)
            window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent });
    }
    private static DispatcherTimer OneShot(TimeSpan interval, Action action)
    {
        DispatcherTimer? timer = null;
        timer = Timer(interval, () => { timer!.Stop(); action(); });
        return timer;
    }
    private static DispatcherTimer Timer(TimeSpan interval, Action action)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = interval };
        timer.Tick += (_, _) => action(); timer.Start(); return timer;
    }
    private static void PumpUntil(Func<bool> done, TimeSpan limit, Action? timedOut = null)
    {
        if (done()) return;
        var frame = new DispatcherFrame();
        var watch = Stopwatch.StartNew();
        bool expired = false;
        var timer = Timer(TimeSpan.FromMilliseconds(10), () =>
        {
            if (done()) frame.Continue = false;
            else if (watch.Elapsed >= limit) { expired = true; timedOut?.Invoke(); frame.Continue = false; }
        });
        try { Dispatcher.PushFrame(frame); } finally { timer.Stop(); }
        Assert(!expired && done(), "합성 UI의 디스패처 작업이 제한 시간 안에 끝나지 않았습니다.");
    }
    private static void ClosePickers(Window owner)
    {
        foreach (var picker in Application.Current.Windows.OfType<WindowPickerOverlay>().Where(p => p.Owner == owner).Reverse().ToArray()) Close(picker);
    }
    private static void Close(Window window)
    {
        Trace($"Close helper enumerate begin: {window.GetType().Name} [{window.Title}]");
        bool present = Application.Current.Windows.Cast<Window>().Contains(window);
        Trace($"Close helper enumerate returned: present={present}");
        if (present)
        {
            Trace($"Close native begin: {window.GetType().Name} [{window.Title}]");
            window.Close();
            Trace($"Close native returned: {window.GetType().Name} [{window.Title}]");
        }
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static IEnumerable<T> LogicalChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            if (child is T match) yield return match;
            foreach (var descendant in LogicalChildren<T>(child)) yield return descendant;
        }
    }
    private static void Trace(string message)
    {
        if (VerboseTrace) Console.WriteLine($"[TRACE] Picker UI {DateTime.UtcNow:HH:mm:ss.fff}: {message}");
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
