using System.Drawing;
using System.IO;
using PokerAssistant.Config;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

/// <summary>실제 WPL의 현재 전체 팟 라벨을 native OCR로 검증합니다.</summary>
public static class WplAmountRegressionTests
{
    public static int RunAllTests()
    {
        int failed = 0;
        void Check(string name, Action test)
        {
            try { test(); Console.WriteLine($"[PASS] WPL amounts: {name}"); }
            catch (Exception ex) { failed++; Console.WriteLine($"[FAIL] WPL amounts: {name}: {ex.Message}"); }
        }

        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "TestImages", "wpl-current-pot.png");
        using var label = new Bitmap(path);
        using var recognizer = new TableContextRecognitionService();
        Check("실제 작은 Pot 라벨의 현재 전체 팟 70BB를 읽음", () =>
        {
            var state = recognizer.Recognize(label, Profile(new RectF(0, 0, 1, 1)));
            var readout = recognizer.LastReadouts.Single(r => r.Name == "팟");
            Require(state.PotSize == 70 && readout.Confidence >= .65 && readout.Text.Contains("70"),
                $"현재 팟 {state.PotSize}, 원문 [{readout.Text}], 신뢰도 {readout.Confidence:P0}");
        });

        using var scene = new Bitmap(256, 128);
        using (var graphics = Graphics.FromImage(scene))
        using (var font = new Font("Arial", 20, FontStyle.Bold))
        {
            graphics.Clear(Color.FromArgb(78, 36, 125));
            graphics.DrawImageUnscaled(label, 0, 0);
            // 중앙의 큰 숫자는 이미 모인 팟이며, 상대가 방금 베팅한 금액은 작은 전체 팟에만 포함됩니다.
            graphics.DrawString("35BB", font, Brushes.Yellow, 20, 52);
        }
        Check("중앙 큰 35BB가 있어도 작은 라벨의 전체 팟 70BB를 사용", () =>
        {
            var region = new RectF(0, 0, label.Width / 256f, label.Height / 128f);
            var state = recognizer.Recognize(scene, Profile(region));
            Require(state.PotSize == 70 && state.PotSize != 35, $"중앙 이전 팟을 선택했습니다: {state.PotSize}");
        });
        Check("현재 전체 팟 영역 미설정을 중앙 숫자로 대체하지 않음", () =>
        {
            var state = recognizer.Recognize(scene, Profile(RectF.Zero));
            Require(state.PotSize == null, $"미보정 현재 팟을 임의 금액으로 채웠습니다: {state.PotSize}");
        });
        return failed;
    }

    private static GameProfile Profile(RectF potRegion) => new()
    {
        Name = "WPL 전체 팟 회귀", AmountsDisplayedInBigBlinds = true,
        PotRegion = potRegion, ActionButtonsOcrEnabled = false
    };

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
