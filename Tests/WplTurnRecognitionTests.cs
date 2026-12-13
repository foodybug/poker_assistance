using System.Drawing;
using System.IO;
using PokerAssistant.Config;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

public static class WplTurnRecognitionTests
{
    public static int RunAllTests()
    {
        int passed = 0, failed = 0;
        void Check(string name, Action test)
        {
            try { test(); Console.WriteLine($"[PASS] WPL turn: {name}"); passed++; }
            catch (Exception ex) { Console.WriteLine($"[FAIL] WPL turn: {name}: {ex.Message}"); failed++; }
        }
        Check("폴드 없는 실제 체크·벳 두 버튼에서 체크 비용 0 확인", () =>
        {
            foreach (string text in new[] { "체크 벳 1BB", "체크\n벳\n1BB", "Check Bet 1BB" })
            {
                var controls = TableContextRecognitionService.ParseActionButtons(text, amountsInBigBlinds: true);
                Require(controls.IsHeroTurn && controls.CallAmount == 0, text);
            }
        });
        Check("금액 있는 콜은 기존 폴드·콜·레이즈 세 버튼을 확인", () =>
        {
            var controls = TableContextRecognitionService.ParseActionButtons("폴드 콜 2.5BB 레이즈", amountsInBigBlinds: true);
            Require(controls.IsHeroTurn && controls.CallAmount == 2.5, "유료 콜 인식 실패");
            Require(!TableContextRecognitionService.ParseActionButtons("콜 2.5BB 레이즈", true).IsHeroTurn,
                "불완전한 유료 콜 컨트롤을 내 턴으로 판단했습니다.");
        });
        Check("사전·자동 체크/폴드 선택지는 공격 단어가 함께 보여도 내 턴으로 사용하지 않음", () =>
        {
            foreach (string text in new[] { "Check / Fold", "Check / Fold Bet 10", "체크 / 폴드 벳 1BB",
                "사전 체크 벳", "미리 체크 베팅", "AUTO Check Bet", "PRESELECT Check Bet" })
                Require(!TableContextRecognitionService.ParseActionButtons(text, true).IsHeroTurn, text);
        });
        Check("세로 WPL 기본 액션 영역은 하단 버튼과 일치하며 금액 단위를 추정하지 않음", () =>
        {
            var profile = ProfileManager.GetWinjoyPreset();
            WplLayoutPreset.ApplyPortraitRegions(profile);
            Require(profile.ActionButtonsRegion.Y > .92f && profile.ActionButtonsRegion.Width > .95f &&
                profile.ActionButtonsOcrEnabled && !profile.AmountsDisplayedInBigBlinds && !profile.OpponentCountRegion.Enabled,
                "하단 버튼 기본 영역 또는 미확인 값 정책이 달라졌습니다.");
        });
        Check("OCR의 고신뢰 금액 후보가 충돌하면 임의로 높은 확률 값을 선택하지 않음", () =>
        {
            var conflict = TableContextRecognitionService.SelectConsistentAmountReadout(new[]
            {
                new OcrTextResult("Pot: 5BB", .95), new OcrTextResult("Pot: 6BB", .8)
            });
            Require(conflict.Confidence == 0 && conflict.Text.Contains("후보"), "충돌한 금액이 확정되었습니다.");
            var agreed = TableContextRecognitionService.SelectConsistentAmountReadout(new[]
            {
                new OcrTextResult("Pot: 5BB", .95), new OcrTextResult("5 BB", .8), new OcrTextResult("6BB", .3)
            });
            Require(agreed.Text == "Pot: 5BB" && agreed.Confidence == .95, "저신뢰 후보가 정상 합의를 덮었습니다.");
            var gibberish = TableContextRecognitionService.SelectConsistentAmountReadout(new[]
            {
                new OcrTextResult("ㆍ\n\noT\n\n588", .99)
            });
            Require(gibberish.Confidence == 0, "잡문자 원문에서 588만 추출해 유효 금액으로 확정했습니다.");
        });
        Check("익명 실제 Pot 5BB 작은 이미지에서 native OCR 65% 이상으로 5 확인", () =>
        {
            using var image = Fixture("wpl-pot-5bb.png");
            var profile = new GameProfile { PotRegion = new(0, 0, 1, 1), ActionButtonsOcrEnabled = false,
                AmountsDisplayedInBigBlinds = true };
            using var reader = new TableContextRecognitionService();
            var state = reader.Recognize(image, profile);
            var pot = reader.LastReadouts.Single(readout => readout.Name == "팟");
            Require(state.PotSize == 5 && pot.Confidence >= .65, $"팟={state.PotSize}; {pot.Status}; [{pot.Text}] {pot.Confidence:P0}");
        });
        Check("익명 실제 WPL 체크·벳 footer에서 native OCR로 내 턴과 콜 0 확인", () =>
        {
            using var image = Fixture("wpl-footer-check-bet.png");
            var profile = new GameProfile { ActionButtonsRegion = new(0, 0, 1, 1), ActionButtonsOcrEnabled = true,
                PotRegion = new(0, 0, .01f, .01f), AmountsDisplayedInBigBlinds = true };
            using var reader = new TableContextRecognitionService();
            var state = reader.Recognize(image, profile);
            var buttons = reader.LastReadouts.Single(readout => readout.Name == "액션 버튼");
            Require(state.IsHeroTurn && state.CallAmount == 0 && buttons.Confidence >= .65,
                $"턴={state.IsHeroTurn}, 콜={state.CallAmount}; [{buttons.Text}] {buttons.Confidence:P0}");
        });
        Console.WriteLine($"=== WPL turn recognition: {passed} passed, {failed} failed; game capture/input 0 ===");
        return failed;
    }

    private static Bitmap Fixture(string fileName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "TestImages", fileName);
        if (!File.Exists(path)) throw new FileNotFoundException("익명 OCR 회귀 이미지가 빌드 출력에 없습니다.", path);
        return new Bitmap(path);
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
