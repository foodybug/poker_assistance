using System.Drawing;
using System.IO;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

/// <summary>식별 정보가 없는 실제 WPL 카드 영역으로 글리프 분리 회귀를 검증합니다.</summary>
public static class WplCardRegressionTests
{
    public static int RunAllTests()
    {
        int failed = 0;
        void Check(string name, Action test)
        {
            try { test(); Console.WriteLine($"[PASS] WPL cards: {name}"); }
            catch (Exception ex) { failed++; Console.WriteLine($"[FAIL] WPL cards: {name}: {ex.Message}"); }
        }
        OnnxInferenceService.Instance.Initialize();
        string directory = Path.Combine(AppContext.BaseDirectory, "Assets", "TestImages");
        using var hero = new Bitmap(Path.Combine(directory, "wpl-folded-hero.png"));
        using var board = new Bitmap(Path.Combine(directory, "wpl-river-board.png"));
        var expectedHero = new[] { new Card(Rank.Ten, Suit.Diamonds), new Card(Rank.Three, Suit.Diamonds) };
        var expectedBoard = new[] { new Card(Rank.Two, Suit.Hearts), new Card(Rank.Ten, Suit.Clubs),
            new Card(Rank.Eight, Suit.Hearts), new Card(Rank.Five, Suit.Hearts), new Card(Rank.Seven, Suit.Diamonds) };

        Check("어두워진 내 카드 10의 0을 6으로 읽지 않음", () =>
        {
            var result = CardRecognitionEngine.DetectHeroCardsDetailed(hero);
            Require(result.IsComplete && result.Confidence >= .65 && result.Cards.SequenceEqual(expectedHero), result.Diagnostics);
        });
        Check("큰 8을 카드 테두리로 제거하지 않고 5장 모두 확인", () =>
        {
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(board);
            Require(result.IsComplete && result.Confidence >= .65 && result.Cards.SequenceEqual(expectedBoard), result.Diagnostics);
        });

        using var combined = new Bitmap(512, 256);
        using (var graphics = Graphics.FromImage(combined))
        {
            graphics.Clear(Color.Black);
            graphics.DrawImageUnscaled(board, 0, 0);
            graphics.DrawImageUnscaled(hero, 0, 128);
        }
        var profile = new GameProfile
        {
            HeroCardsRegion = new RectF(0, .5f, 145f / 512, 109f / 256),
            BoardCardsRegion = new RectF(0, 0, 352f / 512, 86f / 256),
            PotRegion = RectF.Zero
        };
        Check("실시간 카드 분석은 레거시 팟 OCR·팟 좌표에 의존하지 않음", () =>
        {
            var result = CardRecognitionEngine.RecognizeTableState(combined, profile, recognizeLegacyPot: false);
            Require(result.IsValid && result.HeroCards.SequenceEqual(expectedHero) && result.BoardCards.SequenceEqual(expectedBoard) &&
                result.PotAmount == 0 && result.PotConfidence == 0, result.DiagnosticDetails);
        });
        Check("보드 일부 미인식을 인식 완료로 표시하지 않음", () =>
        {
            using (var graphics = Graphics.FromImage(combined)) graphics.FillRectangle(Brushes.DarkRed, 140, 0, 70, 86);
            var result = CardRecognitionEngine.RecognizeTableState(combined, profile, recognizeLegacyPot: false);
            Require(!result.IsValid && result.StatusMessage.Contains("미확정"), result.StatusMessage);
        });
        return failed;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
