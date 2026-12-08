using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

public static class WindowSelectionTests
{
    public static int RunAllTests()
    {
        int passed = 0, failed = 0;
        void Check(string name, Action test)
        {
            try { test(); passed++; Console.WriteLine($"[PASS] Window selection: {name}"); }
            catch (Exception ex) { failed++; Console.WriteLine($"[FAIL] Window selection: {name}: {ex.Message}"); }
        }
        void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        void Select(MockPlatform platform, int expected, int x = 200, int y = 200)
        {
            bool selected = new WindowSelectionService(platform).TrySelect(x, y, out var handle, out string message);
            Require(expected == 0 ? !selected && handle == IntPtr.Zero : selected && handle == (IntPtr)expected, $"기대 {expected}, 실제 {handle}: {message}");
            Require(message.Length > 0, "선택 결과 설명 없음");
        }

        Check("일반 게임 창", () => Select(new MockPlatform(Window(1)), 1));
        Check("비활성 게임을 건너뛴 히트 테스트 보완", () =>
        {
            var platform = new MockPlatform(Window(1) with { IsDisabled = true }, Window(2) with { ProcessName = "chrome" }) { Hit = (IntPtr)2 };
            Select(platform, 1);
        });
        Check("관리자 창의 프로세스 이름·제목이 없어도 실제 PID로 선택", () =>
            Select(new MockPlatform(Window(1) with { ProcessName = "", Title = "", IsDisabled = true }) { Hit = IntPtr.Zero }, 1));
        Check("선택 도우미 자체 팝업은 제외", () => Select(new MockPlatform(Window(9, 777), Window(1)), 1));
        Check("다른 실행 인스턴스의 PokerAssistant 창도 제외", () =>
            Select(new MockPlatform(Window(9) with { ProcessName = "PokerAssistant" }, Window(1)), 1));
        Check("자체 창만 있으면 임의 창으로 대체하지 않음", () => Select(new MockPlatform(Window(9, 777)) { Hit = (IntPtr)9, Foreground = (IntPtr)9 }, 0));
        Check("툴팁은 뒤 게임 창 선택을 방해하지 않음", () =>
            Select(new MockPlatform(Window(9) with { ClassName = "tooltips_class32" }, Window(1)), 1));
        Check("숨겨진 창은 제외", () => Select(new MockPlatform(Window(9) with { IsVisible = false }, Window(1)), 1));
        Check("다른 가상 데스크톱의 cloaked 창은 제외", () => Select(new MockPlatform(Window(9) with { IsCloaked = true }, Window(1)), 1));
        Check("최소화 창은 제외", () => Select(new MockPlatform(Window(9) with { IsMinimized = true }, Window(1)), 1));
        Check("너비가 0인 창은 제외", () => Select(new MockPlatform(Window(1) with { Bounds = new(100, 100, 0, 600) }), 0));
        Check("왼쪽 모니터 음수 좌표", () =>
        {
            var window = Window(1) with { Bounds = new(-1920, -200, 1200, 800), ClientBounds = new(-1912, -170, 1184, 760) };
            Select(new MockPlatform(window, Window(2)), 1, -1800, 50);
        });
        Check("위쪽 모니터 음수 좌표", () =>
        {
            var window = Window(1) with { Bounds = new(0, -1200, 1000, 800), ClientBounds = new(8, -1170, 984, 760) };
            Select(new MockPlatform(window), 1, 100, -1000);
        });
        Check("창 밖 좌표로 선택하지 않음", () => Select(new MockPlatform(Window(1)), 0, 1000, 800));
        Check("오른쪽·아래쪽 경계는 창 외부", () => Select(new MockPlatform(Window(1)), 0, 900, 700));
        Check("바탕화면은 선택하지 않음", () =>
        {
            var desktop = Window(8) with { ClassName = "Progman", ProcessName = "explorer" };
            Select(new MockPlatform(desktop) { Hit = (IntPtr)8, Foreground = (IntPtr)8 }, 0);
        });
        Check("탐색기 뒤쪽의 가려진 게임을 선택하지 않음", () =>
            Select(new MockPlatform(Window(8) with { ProcessName = "explorer", ClassName = "CabinetWClass" }, Window(1)) { Hit = (IntPtr)8 }, 0));
        Check("탐색기 프로세스 이름 조회 실패도 클래스명으로 제외", () =>
            Select(new MockPlatform(Window(8) with { ProcessName = "", ClassName = "CabinetWClass", Title = "" }, Window(1)), 0));
        Check("작업 표시줄은 선택하지 않음", () => Select(new MockPlatform(Window(8) with { ClassName = "Shell_TrayWnd" }), 0));
        Check("일반 브라우저 창도 선택 가능", () =>
            Select(new MockPlatform(Window(1) with { ClassName = "Chrome_WidgetWin_1", ProcessName = "chrome", Title = "browser" }), 1));
        Check("WPL 뒤가 아닌 실제 최상단 브라우저 선택", () =>
            Select(new MockPlatform(Window(2) with { ProcessName = "chrome" }, Window(1)), 2));
        Check("자식 컨트롤 히트는 최상위 게임 창으로 정규화", () =>
        {
            var platform = new MockPlatform(Window(1)) { Order = Array.Empty<IntPtr>(), Hit = (IntPtr)11 };
            platform.Roots[(IntPtr)11] = (IntPtr)1;
            Select(platform, 1);
        });
        Check("소유자가 있는 게임 팝업의 실제 핸들 유지", () =>
            Select(new MockPlatform(Window(2) with { Owner = (IntPtr)1 }, Window(1)), 2));
        Check("클릭을 통과시키는 layered 오버레이는 제외", () =>
            Select(new MockPlatform(Window(9) with { IsInputTransparent = true }, Window(1)), 1));
        Check("일반 layered 게임의 히트가 바탕화면이어도 경계로 선택", () =>
        {
            var desktop = Window(8) with { ClassName = "WorkerW", ProcessName = "explorer" };
            Select(new MockPlatform(Window(1), desktop) { Hit = (IntPtr)8 }, 1);
        });
        Check("열거 실패 시 검증된 직접 히트로 보완", () =>
            Select(new MockPlatform(Window(1)) { ThrowEnumeration = true, Hit = (IntPtr)1 }, 1));
        Check("열거·히트 실패 시 전경 클라이언트 내부만 보완", () =>
            Select(new MockPlatform(Window(1)) { Order = Array.Empty<IntPtr>(), Foreground = (IntPtr)1 }, 1));
        Check("전경 창의 테두리를 클라이언트 내부로 추측하지 않음", () =>
            Select(new MockPlatform(Window(1)) { Order = Array.Empty<IntPtr>(), Foreground = (IntPtr)1 }, 0, 101, 101));
        Check("전경 창 클라이언트 좌표를 모르면 보완하지 않음", () =>
            Select(new MockPlatform(Window(1) with { ClientBounds = null }) { Order = Array.Empty<IntPtr>(), Foreground = (IntPtr)1 }, 0));
        Check("창 종료 경합은 빈 핸들로 실패", () =>
        {
            var platform = new MockPlatform(Window(1));
            platform.OnRead = (window, count) => count >= 2 ? window with { IsWindow = false } : window;
            Select(platform, 0);
        });
        Check("선택 도중 창 이동 경합은 실패", () =>
        {
            var platform = new MockPlatform(Window(1));
            platform.OnRead = (window, count) => count >= 2 ? window with { Bounds = new(1000, 1000, 800, 600) } : window;
            Select(platform, 0);
        });
        Check("재사용된 핸들의 다른 PID는 실패", () =>
        {
            var platform = new MockPlatform(Window(1));
            platform.OnRead = (window, count) => count >= 2 ? window with { ProcessId = 999 } : window;
            Select(platform, 0);
        });
        Check("프로세스 ID 확인 실패를 게임으로 추정하지 않음", () => Select(new MockPlatform(Window(1, 0)), 0));
        Check("루트가 확인되지 않은 자식 창은 제외", () => Select(new MockPlatform(Window(1) with { IsChild = true }), 0));
        Check("스냅샷의 핸들이 요청과 다르면 실패", () =>
        {
            var platform = new MockPlatform(Window(1)); platform.OnRead = (window, _) => window with { Handle = (IntPtr)999 };
            Select(platform, 0);
        });
        Check("예외 발생 시 이전·임의 핸들을 반환하지 않음", () =>
            Select(new MockPlatform(Window(1)) { ThrowRead = true }, 0));
        Check("빈 창 목록은 설명과 함께 실패", () => Select(new MockPlatform(), 0));

        Console.WriteLine($"=== Window selection regression: {passed} passed, {failed} failed; game input 0 ===");
        return failed;
    }

    private static WindowSelectionInfo Window(int id, uint process = 42) => new((IntPtr)id, process, new(100, 100, 800, 600))
    {
        ClientBounds = new(108, 130, 784, 560), ClassName = "PokerGame", ProcessName = "wpl", Title = "WPL game"
    };

    private sealed class MockPlatform : IWindowSelectionPlatform
    {
        private readonly Dictionary<IntPtr, WindowSelectionInfo> _windows;
        private readonly Dictionary<IntPtr, int> _reads = new();
        public uint CurrentProcessId => 777;
        public IReadOnlyList<IntPtr> Order;
        public Dictionary<IntPtr, IntPtr> Roots = new();
        public IntPtr Hit, Foreground;
        public bool ThrowEnumeration, ThrowRead;
        public Func<WindowSelectionInfo, int, WindowSelectionInfo>? OnRead;
        public MockPlatform(params WindowSelectionInfo[] windows)
        {
            _windows = windows.ToDictionary(window => window.Handle);
            Order = windows.Select(window => window.Handle).ToArray();
        }
        public IReadOnlyList<IntPtr> EnumerateWindowsInZOrder() => ThrowEnumeration ? throw new InvalidOperationException("mock enumeration unavailable") : Order;
        public IntPtr WindowFromPoint(int x, int y) => Hit;
        public IntPtr GetRootWindow(IntPtr handle) => Roots.GetValueOrDefault(handle, handle);
        public IntPtr ForegroundWindow => Foreground;
        public bool TryGetWindowInfo(IntPtr handle, out WindowSelectionInfo info)
        {
            if (ThrowRead) throw new InvalidOperationException("mock window unavailable");
            if (!_windows.TryGetValue(handle, out info!)) return false;
            _reads[handle] = _reads.GetValueOrDefault(handle) + 1;
            if (OnRead != null) info = OnRead(info, _reads[handle]);
            return true;
        }
    }
}
