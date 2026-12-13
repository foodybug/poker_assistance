namespace PokerAssistant.Vision;

/// <summary>로비나 안내 페이지보다 실제 홀덤 테이블 제목을 먼저 선택합니다.</summary>
public static class TargetWindowPriority
{
    public static int Score(string title)
    {
        if (title.Contains("[홀덤]", StringComparison.OrdinalIgnoreCase)) return 200;
        if (title.Contains("홀덤", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("hold'em", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("holdem", StringComparison.OrdinalIgnoreCase)) return 100;
        if (title.Trim().Equals("WPL", StringComparison.OrdinalIgnoreCase) ||
            title.Trim().Equals("[WPLPoker] WPL", StringComparison.OrdinalIgnoreCase)) return 5;
        return new[] { "WPL", "poker", "포커", "netmarble", "winjoy" }
            .Any(word => title.Contains(word, StringComparison.OrdinalIgnoreCase)) ? 20 : 0;
    }
}
