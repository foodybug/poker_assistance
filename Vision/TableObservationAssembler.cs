using PokerAssistant.Core;

namespace PokerAssistant.Vision;

/// <summary>수동 카드와 화면 상황을 추적기에 넣기 전에 동일한 관측으로 합칩니다.</summary>
public static class TableObservationAssembler
{
    public static TableState Compose(TableState context, CardRecognitionEngine.RecognitionResult cards,
        DateTime capturedAtUtc, IReadOnlyList<Card>? manualHero = null, IReadOnlyList<Card>? manualBoard = null)
    {
        bool manual = manualHero != null && manualBoard != null;
        return context with
        {
            HeroCards = (manual ? manualHero! : cards.HeroCards).ToArray(),
            BoardCards = (manual ? manualBoard! : cards.BoardCards).ToArray(),
            CardConfidence = manual ? 1 : cards.IsValid ? Math.Min(cards.HeroConfidence, cards.BoardConfidence) : 0,
            // 수동 보드로 실제 플레이어 행동의 스트리트를 만들어 내지 않습니다.
            BoardConfidence = manual ? 0 : cards.BoardConfidence,
            // 움직임 감지는 캡처 계기이며 자동 추천의 내 턴 확정 근거로 사용하지 않습니다.
            IsHeroTurn = context.IsHeroTurn,
            ObservedAtUtc = capturedAtUtc,
            Warnings = context.Warnings.Concat(manual || cards.IsValid ? Array.Empty<string>() : new[] { cards.StatusMessage }).ToArray()
        };
    }
}
