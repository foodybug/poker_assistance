using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PokerAssistant.Agent;

/// <summary>좌클릭 완료 좌표와 F8 정지 신호만 관측합니다. 키보드 입력 내용은 수집하지 않습니다.</summary>
public sealed class HumanClickObserver : IDisposable
{
    private const int WhMouseLl = 14, WmLeftButtonUp = 0x0202, WmHotKey = 0x0312, WmQuit = 0x0012;
    private const int HotKeyId = 0x5041;
    private readonly object _sync = new();
    private Thread? _thread;
    private uint _threadId;
    private volatile bool _running;
    private long _generation;
    private HookProc? _hookProcedure;
    private IntPtr _hook;

    public event Action<ObservedHumanClick>? ClickObserved;
    public event Action? EmergencyStopRequested;
    public bool IsRunning => _running;

    public void Start()
    {
        lock (_sync)
        {
            if (_running) return;
            if (_thread is { IsAlive: true }) throw new InvalidOperationException("이전 입력 관측 스레드가 종료 중입니다.");
            using var ready = new ManualResetEventSlim();
            void SignalReady() { try { ready.Set(); } catch (ObjectDisposedException) { } }
            Exception? startupFailure = null;
            long generation = Interlocked.Increment(ref _generation);
            _thread = new Thread(() =>
            {
                bool hotKeyRegistered = false;
                try
                {
                    _threadId = GetCurrentThreadId();
                    PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // PostThreadMessage를 받을 메시지 큐를 만듭니다.
                    _hookProcedure = MouseHook;
                    _hook = SetWindowsHookEx(WhMouseLl, _hookProcedure, GetModuleHandle(null), 0);
                    if (_hook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "마우스 관측을 시작할 수 없습니다.");
                    hotKeyRegistered = RegisterHotKey(IntPtr.Zero, HotKeyId, 0x4000, 0x77); // MOD_NOREPEAT, F8
                    if (!hotKeyRegistered) throw new Win32Exception(Marshal.GetLastWin32Error(), "전역 F8 정지 키를 등록할 수 없습니다.");
                    if (generation != Volatile.Read(ref _generation)) throw new OperationCanceledException();
                    _running = true;
                    SignalReady();
                    while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
                    {
                        if (message.Message == WmHotKey && message.WParam == (UIntPtr)HotKeyId)
                            QueueNotification(generation, () => EmergencyStopRequested?.Invoke());
                        TranslateMessage(ref message);
                        DispatchMessage(ref message);
                    }
                }
                catch (Exception ex) { startupFailure = ex; SignalReady(); }
                finally
                {
                    _running = false;
                    if (hotKeyRegistered) UnregisterHotKey(IntPtr.Zero, HotKeyId);
                    if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
                    _hook = IntPtr.Zero;
                    _hookProcedure = null;
                    _threadId = 0;
                }
            }) { IsBackground = true, Name = "PokerAssistant human click observer" };
            _thread.Start();
            if (!ready.Wait(TimeSpan.FromSeconds(3)))
            {
                Interlocked.Increment(ref _generation);
                if (_threadId != 0) PostThreadMessage(_threadId, WmQuit, UIntPtr.Zero, IntPtr.Zero);
                throw new TimeoutException("입력 관측을 시작하는 데 시간이 초과되었습니다.");
            }
            if (startupFailure != null) throw new InvalidOperationException(startupFailure.Message, startupFailure);
        }
    }

    public void Stop()
    {
        Thread? thread;
        lock (_sync)
        {
            _running = false;
            Interlocked.Increment(ref _generation);
            if (_threadId != 0) PostThreadMessage(_threadId, WmQuit, UIntPtr.Zero, IntPtr.Zero);
            thread = _thread;
        }
        if (thread != null && thread != Thread.CurrentThread) thread.Join(TimeSpan.FromSeconds(2));
    }

    private IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && wParam == (IntPtr)WmLeftButtonUp && _running)
            {
                var data = Marshal.PtrToStructure<MouseHookData>(lParam);
                if (ShouldRecord(data.Flags, data.ExtraInfo))
                {
                    IntPtr window = WindowFromPoint(data.Point);
                    IntPtr root = window == IntPtr.Zero ? IntPtr.Zero : GetAncestor(window, 2);
                    var observed = new ObservedHumanClick(data.Point.X, data.Point.Y, root == IntPtr.Zero ? window : root, DateTime.UtcNow, false);
                    QueueNotification(Volatile.Read(ref _generation), () => ClickObserved?.Invoke(observed));
                }
            }
        }
        catch { /* 후크에서 예외가 입력 체인을 막지 않게 합니다. */ }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private void QueueNotification(long generation, Action callback)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (!_running || generation != Volatile.Read(ref _generation)) return;
            try { callback(); } catch { }
        });
    }

    public void Dispose() => Stop();

    internal static bool ShouldRecord(uint flags, UIntPtr extraInfo) => (flags & 0x03) == 0 && extraInfo != WindowsGameInput.InjectedInputTag;

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseHookData { public NativePoint Point; public uint MouseData, Flags, Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeMessage { public IntPtr Window; public uint Message; public UIntPtr WParam; public IntPtr LParam; public uint Time; public NativePoint Point; public uint Private; }
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int hook, HookProc callback, IntPtr module, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool PeekMessage(out NativeMessage message, IntPtr window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern int GetMessage(out NativeMessage message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref NativeMessage message);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref NativeMessage message);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostThreadMessage(uint threadId, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint virtualKey);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
}
