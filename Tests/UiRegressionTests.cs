using System.Windows;
using PokerAssistant.UI;
using PokerAssistant.Core;
using PokerAssistant.Engine;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

public static class UiRegressionTests
{
    public static int RunAllTests()
    {
        int failed = 0;
        void Check(bool condition, string name)
        {
            Console.WriteLine($"[{(condition ? "PASS" : "FAIL")}] {name}");
            if (!condition) failed++;
        }
        var target = new Rect(100, 200, 1000, 800);
        Check(!RegionGeometry.TryNormalize(new Rect(1200, 300, 100, 100), target, out _), "창 밖의 영역은 예외 없이 거부");
        Check(!RegionGeometry.TryNormalize(new Rect(1100, 1000, 50, 50), target, out _), "오른쪽 아래 경계 밖의 영역 거부");
        Check(RegionGeometry.TryNormalize(new Rect(50, 150, 150, 150), target, out var clipped) && clipped.X == 0 && clipped.Y == 0 && Math.Abs(clipped.Width - .1) < .001, "일부만 겹친 선택은 교차 영역으로 보정");
        Check(RegionGeometry.TryNormalize(new Rect(200, 280, 300, 160), target, out var valid) && Math.Abs(valid.X - .1) < .001 && Math.Abs(valid.Height - .2) < .001, "픽셀 좌표의 비율 변환");
        Check(ManualAmountParser.Parse("0") == 0 && ManualAmountParser.Parse("32,5") == 32.5 && ManualAmountParser.Parse("50,000") == 50000, "수동 금액의 0·소수 쉼표·천 단위 처리");
        Check(ManualAmountParser.Parse("1,23,45") == null && ManualAmountParser.Parse("NaN") == null && ManualAmountParser.Parse("-10") == null, "잘못된 수동 금액 보류");
        var now = DateTime.UtcNow;
        var context = new TableState { PotSize = 100, CallAmount = 0, HeroStack = 500, HeroPosition = Position.BTN,
            OpponentCount = 1, ContextConfidence = 1, IsHeroTurn = false };
        var failedCards = new CardRecognitionEngine.RecognitionResult(new(), new(), 0, 0, false, false, "인식 실패", "") { IsValid = false };
        var hero = new[] { new Card(Rank.Ace, Suit.Spades), new Card(Rank.King, Suit.Hearts) };
        var observation = TableObservationAssembler.Compose(context, failedCards, now, hero, Array.Empty<Card>());
        Check(observation.CardConfidence == 1 && observation.HeroCards.SequenceEqual(hero) && observation.PotSize == 100,
            "카드 OCR 실패에도 수동 카드와 자동 상황을 추적기 전에 결합");
        Check(observation.ObservedAtUtc == now && !observation.IsHeroTurn, "캡처 시각과 명시적인 내 턴 판정 보존");
        var tracker = new TableStateTracker(utcNow: () => now.AddMilliseconds(100));
        tracker.Update(observation);
        var stabilized = tracker.Update(observation with { ObservedAtUtc = now.AddMilliseconds(50) });
        Check(stabilized.IsStable && stabilized.PotSize == 100 && stabilized.CallAmount == 0,
            "수동 카드 + 화면 컨텍스트의 프레임 합의가 가능");
        return failed;
    }
}
