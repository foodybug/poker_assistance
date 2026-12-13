using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using PokerAssistant.Core;
using PokerAssistant.Engine;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

/// <summary>카드 영역만 보존한 실제 WPL 플랍으로 빈 슬롯의 로고 오탐을 검증합니다.</summary>
public static class WplFlopRegressionTests
{
    public static int RunAllTests()
    {
        int failed = 0;
        void Check(string name, Action test)
        {
            try { test(); Console.WriteLine($"[PASS] WPL flop: {name}"); }
            catch (Exception ex) { failed++; Console.WriteLine($"[FAIL] WPL flop: {name}: {ex.Message}"); }
        }
        OnnxInferenceService.Instance.Initialize();
        using var board = new Bitmap(Path.Combine(AppContext.BaseDirectory, "Assets", "TestImages", "wpl-flop-board.png"));
        var expected = new[] { new Card(Rank.Three, Suit.Diamonds), new Card(Rank.Ten, Suit.Hearts),
            new Card(Rank.Four, Suit.Diamonds) };

        Check("실제 플랍 뒤의 WPL 로고를 네 번째 부분 카드로 보지 않음", () =>
        {
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(board);
            Require(result.IsComplete && result.Confidence >= .65 && result.Cards.SequenceEqual(expected), result.Diagnostics);
        });
        Check("펠트 로고만 있는 슬롯은 빈 보드로 확인", () =>
        {
            using var empty = new Bitmap(board.Width, board.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(empty))
            {
                graphics.DrawImageUnscaled(board, 0, 0);
                for (int slot = 0; slot < 3; slot++)
                    graphics.DrawImage(board, new Rectangle(slot * 70, 0, 70, board.Height),
                        new Rectangle(210, 0, 70, board.Height), GraphicsUnit.Pixel);
            }
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(empty);
            Require(result.IsComplete && result.Cards.Count == 0, result.Diagnostics);
        });
        Check("로고 위치에 실제 카드 면이 있으면 글자가 없어도 분석 보류", () =>
        {
            using var coveredCard = (Bitmap)board.Clone();
            using (var graphics = Graphics.FromImage(coveredCard))
                graphics.FillRectangle(Brushes.White, 215, 4, 60, 74);
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(coveredCard);
            Require(!result.IsComplete && result.Confidence == 0, result.Diagnostics);
        });
        Check("실제 플랍 카드가 한 장 가려지면 두 장 보드를 완료 처리하지 않음", () =>
        {
            using var partial = (Bitmap)board.Clone();
            using (var graphics = Graphics.FromImage(partial))
                graphics.DrawImage(board, new Rectangle(70, 0, 70, board.Height),
                    new Rectangle(210, 0, 70, board.Height), GraphicsUnit.Pixel);
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(partial);
            Require(!result.IsComplete && result.Confidence == 0, result.Diagnostics);
        });
        Check("빈 슬롯 로고가 있는 플랍도 서로 다른 프레임 두 번으로 안정화", () =>
        {
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(board);
            DateTime now = DateTime.UtcNow;
            var tracker = new TableStateTracker(utcNow: () => now.AddSeconds(1));
            var observation = new TableState
            {
                HeroCards = new[] { new Card(Rank.Seven, Suit.Clubs), new Card(Rank.Three, Suit.Clubs) },
                BoardCards = result.Cards, CardConfidence = result.Confidence, ObservedAtUtc = now
            };
            Require(!tracker.Update(observation).IsStable, "첫 프레임을 즉시 확정했습니다.");
            Require(tracker.Update(observation with { ObservedAtUtc = now.AddMilliseconds(200) }).IsStable, result.Diagnostics);
        });
        Check("실제 플랍은 상황 보정·내 턴 확인 없이도 원 페어와 인원별 가정 에퀴티 표시", () =>
        {
            var cards = CardRecognitionEngine.DetectBoardCardsDetailed(board);
            DateTime now = DateTime.UtcNow;
            var tracker = new TableStateTracker(utcNow: () => now.AddSeconds(1));
            var observation = new TableState
            {
                HeroCards = new[] { new Card(Rank.Seven, Suit.Clubs), new Card(Rank.Three, Suit.Clubs) },
                BoardCards = cards.Cards, CardConfidence = cards.Confidence, ObservedAtUtc = now,
                IsHeroTurn = false
            };
            tracker.Update(observation);
            var stable = tracker.Update(observation with { ObservedAtUtc = now.AddMilliseconds(200) });
            var analysis = CardAnalysisService.Analyze(stable, simulations: 37, seed: 42, utcNow: now.AddSeconds(1));
            Require(stable.PotSize == null && stable.CallAmount == null && stable.OpponentCount == null &&
                stable.HeroPosition == null && !stable.IsHeroTurn, "미설정 상황이나 내 턴을 임의로 채웠습니다.");
            Require(analysis.IsObservationConfirmed && analysis.HeroHandDescription.Contains("원 페어") &&
                analysis.HeroHandDescription.Contains("3") &&
                analysis.EquityScenarios.Select(scenario => scenario.OpponentCount).SequenceEqual(new[] { 1, 2, 5 }) &&
                analysis.EquityScenarios.All(scenario => scenario.IsOpponentCountAssumed),
                $"{cards.Diagnostics} / {analysis.Status} / {analysis.HeroHandDescription}");
        });
        return failed;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
