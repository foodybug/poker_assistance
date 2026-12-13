using System.Drawing;
using System.Drawing.Imaging;
using Microsoft.ML;
using OpenCvSharp;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

public static class VisionRegressionTests
{
    public static int RunAllTests()
    {
        int failed = 0;
        void Check(string name, Action test)
        {
            try { test(); Console.WriteLine($"[PASS] Vision: {name}"); }
            catch (Exception ex) { failed++; Console.WriteLine($"[FAIL] Vision: {name}: {ex.Message}"); }
        }

        Check("ML 확률은 재정규화하지 않음", () =>
        {
            Require(Math.Abs(OnnxInferenceService.ProbabilityConfidence(new[] { .85f, .1f, .05f }) - .85) < 1e-6, "확률이 변형됨");
            var context = OnnxModelBuilder.GetMLContext();
            var model = context.Model.Load(OnnxModelBuilder.RankModelPath, out _);
            using var engine = context.Model.CreatePredictionEngine<OnnxModelBuilder.CardSample, OnnxModelBuilder.CardPrediction>(model);
            var prediction = engine.Predict(new OnnxModelBuilder.CardSample());
            Require(Math.Abs(prediction.Score.Sum() - 1) < .001, "모델 Score가 클래스 확률이 아님");
        });

        Check("병렬 추론이 같은 결과를 반환", () =>
        {
            var inference = OnnxInferenceService.Instance;
            inference.Initialize();
            using var glyph = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
            Cv2.PutText(glyph, "A", new OpenCvSharp.Point(5, 27), HersheyFonts.HersheySimplex, 1, Scalar.All(255), 2);
            var expected = inference.PredictRank(glyph);
            Require(expected.Rank.HasValue && expected.Confidence > 0, "모델 추론 실패");
            Parallel.For(0, 16, _ =>
            {
                var actual = inference.PredictRank(glyph);
                Require(actual.Rank == expected.Rank && Math.Abs(actual.Confidence - expected.Confidence) < 1e-6, "병렬 추론 불일치");
            });
        });

        Check("4색 배경 덱의 랭크와 무늬 모두 일치", () =>
        {
            using var bitmap = DrawBoard(coloredBackground: true);
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(bitmap);
            AssertCards(result.Cards, ExpectedBoard());
            Require(result.IsComplete && result.Confidence >= .55, result.Diagnostics);
        });

        Check("2색 덱의 검정 클로버와 빨강 다이아 구분", () =>
        {
            using var bitmap = DrawBoard(coloredBackground: false);
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(bitmap);
            Require(result.Cards.SequenceEqual(ExpectedBoard()), result.Diagnostics);
            Require(result.IsComplete, result.Diagnostics);
        });

        Check("어두운 저대비 카드도 같은 랭크와 무늬", () =>
        {
            using var bitmap = DrawBoard(coloredBackground: false);
            for (int y = 0; y < bitmap.Height; y++)
                for (int x = 0; x < bitmap.Width; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    bitmap.SetPixel(x, y, System.Drawing.Color.FromArgb(35 + (int)(pixel.R * .35), 35 + (int)(pixel.G * .35), 35 + (int)(pixel.B * .35)));
                }
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(bitmap);
            Require(result.Cards.SequenceEqual(ExpectedBoard()) && result.IsComplete, result.Diagnostics);
        });

        Check("부분 보드는 프리플랍으로 바뀌지 않음", () =>
        {
            using var bitmap = DrawBoard(coloredBackground: false, count: 2);
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(bitmap);
            Require(result.Cards.Count == 2 && !result.IsComplete && result.Confidence == 0, result.Diagnostics);
        });

        Check("비어 있는 슬롯 테두리는 정상적인 빈 보드", () =>
        {
            using var bitmap = Solid(250, 70, System.Drawing.Color.FromArgb(24, 40, 30));
            using (var graphics = Graphics.FromImage(bitmap))
            using (var pen = new Pen(System.Drawing.Color.FromArgb(40, 60, 48), 1.5f))
                for (int index = 0; index < 5; index++) graphics.DrawRectangle(pen, 5 + index * 50, 5, 40, 60);
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(bitmap);
            Require(result.Cards.Count == 0 && result.IsComplete, result.Diagnostics);
        });

        Check("문자가 가려진 카드 얼굴을 빈 보드로 간주하지 않음", () =>
        {
            using var bitmap = Solid(250, 70, System.Drawing.Color.FromArgb(24, 40, 30));
            using (var graphics = Graphics.FromImage(bitmap))
                for (int index = 0; index < 3; index++) graphics.FillRectangle(System.Drawing.Brushes.White, 5 + index * 50, 5, 40, 60);
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(bitmap);
            Require(result.Cards.Count == 0 && !result.IsComplete, result.Diagnostics);
        });

        Check("중복 카드는 유효한 보드가 아님", () =>
        {
            using var bitmap = DrawBoard(coloredBackground: false, duplicate: true);
            var result = CardRecognitionEngine.DetectBoardCardsDetailed(bitmap);
            Require(result.Cards.Count == 4 && !result.IsComplete, result.Diagnostics);
        });

        Check("무늬 없는 숫자를 스페이드로 채우지 않음", () =>
        {
            using var bitmap = new Bitmap(160, 100, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(System.Drawing.Color.DarkGreen);
                using var font = new Font("Arial", 18, FontStyle.Bold);
                for (int index = 0; index < 2; index++)
                {
                    graphics.FillRectangle(System.Drawing.Brushes.White, 10 + index * 75, 10, 65, 85);
                    graphics.DrawString(index == 0 ? "A" : "K", font, System.Drawing.Brushes.Black, 14 + index * 75, 12);
                }
            }
            var result = CardRecognitionEngine.DetectHeroCardsDetailed(bitmap);
            Require(!result.IsComplete && result.Cards.Count == 0, result.Diagnostics);
        });

        Check("균일한 녹색 화면은 턴으로 감지하지 않음", () =>
        {
            using var detector = new TurnDetector(new GameProfile());
            using var green = Solid(101, 51, System.Drawing.Color.FromArgb(0, 128, 0));
            DateTime now = DateTime.UtcNow;
            for (int sample = 0; sample < 40; sample++)
                Require(!detector.ObserveActivity(green, green, now.AddMilliseconds(sample * 140)).IsActive, "정적 배경 턴 오탐");
        });

        Check("턴 변화는 연속 확인하고 정지 후 해제", () =>
        {
            using var detector = new TurnDetector(new GameProfile());
            using var dark = Solid(101, 51, System.Drawing.Color.Black);
            using var orange = Solid(101, 51, System.Drawing.Color.Orange);
            DateTime now = DateTime.UtcNow;
            Require(!detector.ObserveActivity(dark, dark, now).IsActive, "초기 상태");
            Require(!detector.ObserveActivity(orange, orange, now.AddMilliseconds(140)).IsActive, "단일 샘플 트리거");
            Require(detector.ObserveActivity(orange, orange, now.AddMilliseconds(280)).IsActive, "연속 변화 미감지");
            detector.ObserveActivity(orange, orange, now.AddSeconds(3));
            detector.ObserveActivity(orange, orange, now.AddSeconds(3.2));
            Require(!detector.ObserveActivity(orange, orange, now.AddSeconds(3.4)).IsActive, "변화 없는 턴 유지");
        });

        Check("명시적으로 선택한 바탕화면 대상 보존", () =>
        {
            using var detector = new TurnDetector(new GameProfile { TargetWindowKeyword = "poker" });
            detector.SetTargetWindow(IntPtr.Zero);
            Require(detector.HasExplicitTarget && detector.TargetHwnd == IntPtr.Zero, "바탕화면 선택 손실");
        });

        Check("실패한 검정 캡처를 인식 입력으로 쓰지 않음", () =>
        {
            using var blank = Solid(100, 80, System.Drawing.Color.Black);
            Require(!ScreenCaptureService.IsFrameUsable(blank), "빈 프레임 허용");
            using (var graphics = Graphics.FromImage(blank)) graphics.FillRectangle(System.Drawing.Brushes.White, 20, 20, 30, 30);
            Require(ScreenCaptureService.IsFrameUsable(blank), "정상 대비 프레임 거부");
        });

        Check("잘못된 영역 좌표를 조용히 대체하지 않음", () =>
        {
            using var bitmap = Solid(100, 80, System.Drawing.Color.Black);
            bool rejected = false;
            try { using var crop = ScreenCaptureService.CropRegion(bitmap, float.NaN, 0, .5f, .5f); }
            catch (ArgumentOutOfRangeException) { rejected = true; }
            Require(rejected, "NaN 영역 허용");
        });

        Check("창 미지정과 잘못된 화면 크기는 원인을 함께 반환", () =>
        {
            using var missingWindow = ScreenCaptureService.CaptureWindow(IntPtr.Zero, out string windowReason);
            Require(missingWindow == null && windowReason.Contains("지정"), "창 미지정 사유 누락");
            using var invalidDesktop = ScreenCaptureService.CaptureDesktopRegion(System.Drawing.Rectangle.Empty, out string desktopReason);
            Require(invalidDesktop == null && desktopReason.Contains("크기"), "0 크기 캡처를 임의의 1px 이미지로 대체하거나 사유 누락");
        });

        return failed;
    }

    private static Card[] ExpectedBoard() => new[]
    {
        new Card(Rank.Ace, Suit.Diamonds), new Card(Rank.King, Suit.Hearts),
        new Card(Rank.Queen, Suit.Clubs), new Card(Rank.Jack, Suit.Spades)
    };

    private static Bitmap DrawBoard(bool coloredBackground, int count = 4, bool duplicate = false)
    {
        var bitmap = new Bitmap(250, 70, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(System.Drawing.Color.FromArgb(20, 35, 25));
        using var rankFont = new Font("Arial", 16, FontStyle.Bold);
        using var suitFont = new Font("Segoe UI Symbol", 14, FontStyle.Bold);
        string[] ranks = { "A", "K", "Q", "J" }, symbols = { "♦", "♥", "♣", "♠" };
        System.Drawing.Color[] colors =
        {
            System.Drawing.Color.FromArgb(30, 95, 220), System.Drawing.Color.FromArgb(215, 35, 45),
            System.Drawing.Color.FromArgb(25, 145, 50), System.Drawing.Color.FromArgb(65, 70, 75)
        };
        for (int index = 0; index < count; index++)
        {
            int source = duplicate && index == 1 ? 0 : index;
            using var background = new SolidBrush(coloredBackground ? colors[source] : System.Drawing.Color.White);
            using var foreground = new SolidBrush(coloredBackground ? System.Drawing.Color.White : source <= 1 ? System.Drawing.Color.Red : System.Drawing.Color.Black);
            graphics.FillRectangle(background, 5 + index * 50, 5, 40, 60);
            graphics.DrawString(ranks[source], rankFont, foreground, 8 + index * 50, 6);
            graphics.DrawString(symbols[source], suitFont, foreground, 8 + index * 50, 28);
        }
        return bitmap;
    }

    private static Bitmap Solid(int width, int height, System.Drawing.Color color)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(color);
        return bitmap;
    }

    private static void AssertCards(IEnumerable<Card> actual, IEnumerable<Card> expected)
        => Require(actual.SequenceEqual(expected), $"기대 {string.Join(", ", expected)}, 실제 {string.Join(", ", actual)}");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
