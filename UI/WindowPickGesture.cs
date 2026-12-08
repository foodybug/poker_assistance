namespace PokerAssistant.UI;

public enum WindowPickState { WaitingForRelease, WaitingForPress, Selected, Cancelled, TimedOut }

public readonly record struct WindowPickResult(WindowPickState State, int? ScreenX, int? ScreenY, string Reason);

/// <summary>
/// 창 선택을 시작한 클릭을 소비하지 않고 다음 물리 클릭 한 번을 선택 이벤트로 만듭니다.
/// 네이티브 입력/창 조작은 하지 않으며, 커서 좌표와 버튼 상태는 호출자가 전달합니다.
/// </summary>
public sealed class WindowPickGesture
{
    private readonly object _gate = new();
    private readonly DateTime _openedAtUtc;
    private readonly TimeSpan _timeout;
    private DateTime _lastObservedAtUtc;
    private WindowPickState _state;
    private WindowPickResult? _result;

    public WindowPickGesture(DateTime openedAtUtc, bool initiallyLeftDown, TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        if (_timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout), "선택 제한 시간은 양수여야 합니다.");
        _openedAtUtc = _lastObservedAtUtc = openedAtUtc;
        _state = initiallyLeftDown ? WindowPickState.WaitingForRelease : WindowPickState.WaitingForPress;
    }

    public WindowPickState State { get { lock (_gate) return _state; } }
    public WindowPickResult? Result { get { lock (_gate) return _result; } }
    public bool IsCompleted { get { lock (_gate) return _result.HasValue; } }

    /// <summary>새로 종료된 경우에만 결과를 반환합니다. 종료 후의 Update/Cancel은 항상 null입니다.</summary>
    public WindowPickResult? Update(DateTime nowUtc, bool leftDown, bool escapeDown, int screenX, int screenY, bool windowAvailable = true)
    {
        lock (_gate)
        {
            if (_result.HasValue) return null;
            if (escapeDown) return Complete(WindowPickState.Cancelled, null, null, "Escape로 창 선택을 취소했습니다.");
            if (!windowAvailable) return Complete(WindowPickState.Cancelled, null, null, "선택 안내 또는 소유 창이 종료되었습니다.");
            // 재전달된 이전 시각의 폴링 결과로 클릭/제한 시간을 바꾸지 않습니다.
            if (nowUtc < _lastObservedAtUtc) return null;
            _lastObservedAtUtc = nowUtc;
            if (nowUtc - _openedAtUtc >= _timeout)
                return Complete(WindowPickState.TimedOut, null, null, "창 선택 제한 시간이 지났습니다.");
            if (_state == WindowPickState.WaitingForRelease)
            {
                if (!leftDown) _state = WindowPickState.WaitingForPress;
                return null;
            }
            if (leftDown)
                return Complete(WindowPickState.Selected, screenX, screenY, "새 물리 클릭 위치를 선택했습니다.");
            return null;
        }
    }

    public WindowPickResult? Cancel(string reason = "창 선택을 취소했습니다.")
    {
        lock (_gate)
        {
            if (_result.HasValue) return null;
            return Complete(WindowPickState.Cancelled, null, null, string.IsNullOrWhiteSpace(reason) ? "창 선택을 취소했습니다." : reason);
        }
    }

    private WindowPickResult Complete(WindowPickState state, int? x, int? y, string reason)
    {
        _state = state;
        var result = new WindowPickResult(state, x, y, reason);
        _result = result;
        return result;
    }
}
