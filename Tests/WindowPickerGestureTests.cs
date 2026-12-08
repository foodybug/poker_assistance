using PokerAssistant.UI;

namespace PokerAssistant.Tests;

public static class WindowPickerGestureTests
{
    public static int RunAllTests()
    {
        int passed = 0, failed = 0;
        DateTime start = new(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
        void Check(string name, Func<bool> test)
        {
            try { if (!test()) throw new InvalidOperationException("상태/선택 이벤트가 일치하지 않습니다."); passed++; Console.WriteLine($"[PASS] Window picker: {name}"); }
            catch (Exception exception) { failed++; Console.WriteLine($"[FAIL] Window picker: {name}: {exception.Message}"); }
        }
        Check("Windows 좌우 버튼 교환 설정에 맞춰 논리적 주 버튼 확인", () =>
            WindowPickerOverlay.SelectionButtonKey(false) == 0x01 && WindowPickerOverlay.SelectionButtonKey(true) == 0x02);
        Check("시작 버튼을 누르고 있는 동안은 선택하지 않음", () =>
        {
            var gesture = new WindowPickGesture(start, initiallyLeftDown: true);
            return Enumerable.Range(1, 5).All(i => gesture.Update(start.AddMilliseconds(i * 50), true, false, 100, 200) == null) &&
                gesture.State == WindowPickState.WaitingForRelease && !gesture.IsCompleted;
        });
        Check("시작 클릭을 놓은 뒤 다음 down 한 번만 선택", () =>
        {
            var gesture = new WindowPickGesture(start, true);
            gesture.Update(start.AddMilliseconds(10), true, false, 10, 20);
            gesture.Update(start.AddMilliseconds(20), false, false, 10, 20);
            if (gesture.State != WindowPickState.WaitingForPress) return false;
            var selected = gesture.Update(start.AddMilliseconds(30), true, false, 400, 500);
            return selected is { State: WindowPickState.Selected, ScreenX: 400, ScreenY: 500 } && gesture.IsCompleted &&
                gesture.Update(start.AddMilliseconds(40), true, false, 600, 700) == null &&
                gesture.Update(start.AddMilliseconds(50), false, false, 600, 700) == null &&
                gesture.Update(start.AddMilliseconds(60), true, false, 600, 700) == null && gesture.Result == selected;
        });
        Check("시작 때 버튼이 up이면 첫 다음 down 허용", () =>
        {
            var gesture = new WindowPickGesture(start, false);
            return gesture.State == WindowPickState.WaitingForPress && gesture.Update(start.AddMilliseconds(1), true, false, 1, 2) is { State: WindowPickState.Selected };
        });
        Check("반복 up 또는 과거 폴링은 선택 이벤트가 아님", () =>
        {
            var gesture = new WindowPickGesture(start, false);
            gesture.Update(start.AddSeconds(1), false, false, 0, 0);
            if (gesture.Update(start.AddMilliseconds(500), true, false, 1, 2) != null) return false;
            return gesture.Update(start.AddSeconds(2), false, false, 0, 0) == null && !gesture.IsCompleted;
        });
        Check("Escape는 release를 기다리지 않고 즉시 취소", () =>
        {
            var gesture = new WindowPickGesture(start, true);
            var result = gesture.Update(start, true, true, 10, 20);
            return result is { State: WindowPickState.Cancelled, ScreenX: null, ScreenY: null } &&
                gesture.Update(start.AddSeconds(1), false, false, 0, 0) == null;
        });
        Check("기본 30초 경계에서 한 번만 시간 초과", () =>
        {
            var gesture = new WindowPickGesture(start, false);
            if (gesture.Update(start.AddMilliseconds(29999), false, false, 0, 0) != null) return false;
            var result = gesture.Update(start.AddSeconds(30), true, false, 1, 2);
            return result is { State: WindowPickState.TimedOut } && gesture.State == WindowPickState.TimedOut &&
                gesture.Update(start.AddSeconds(31), true, false, 3, 4) == null && gesture.Cancel() == null;
        });
        Check("소유/안내 창이 사라지면 클릭 대신 취소", () =>
        {
            var gesture = new WindowPickGesture(start, false);
            return gesture.Update(start.AddSeconds(1), true, false, 1, 2, windowAvailable: false) is { State: WindowPickState.Cancelled };
        });
        Check("명시적 취소 후 선택·재취소 이벤트 중복 없음", () =>
        {
            var gesture = new WindowPickGesture(start, false);
            var cancelled = gesture.Cancel("대상이 변경되었습니다.");
            return cancelled is { State: WindowPickState.Cancelled, Reason: "대상이 변경되었습니다." } &&
                gesture.Cancel("두 번째 취소") == null && gesture.Update(start.AddSeconds(1), true, false, 1, 2) == null && gesture.Result == cancelled;
        });
        Check("멀티 모니터의 음수 화면 좌표를 그대로 보존", () =>
        {
            var gesture = new WindowPickGesture(start, false);
            return gesture.Update(start.AddSeconds(1), true, false, -1600, -250) is { State: WindowPickState.Selected, ScreenX: -1600, ScreenY: -250 };
        });
        Check("동시 종료 요청도 결과 한 번만 발생", () =>
        {
            var gesture = new WindowPickGesture(start, false);
            int results = 0;
            Parallel.For(0, 20, i => { if (gesture.Update(start.AddSeconds(1), true, false, i, i).HasValue) Interlocked.Increment(ref results); });
            return results == 1 && gesture.Result is { State: WindowPickState.Selected } && gesture.Cancel() == null;
        });
        Console.WriteLine($"=== Window picker gesture: {passed} passed, {failed} failed ===");
        return failed;
    }
}
