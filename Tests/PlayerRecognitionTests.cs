using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Engine;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

public static class PlayerRecognitionTests
{
    public static int RunAllTests()
    {
        int passed = 0, failed = 0;
        void Check(string name, Action test)
        {
            try { test(); passed++; Console.WriteLine($"[PASS] Player recognition: {name}"); }
            catch (Exception exception) { failed++; Console.WriteLine($"[FAIL] Player recognition: {name}: {exception.Message}"); }
        }
        string directory = Path.Combine(AppContext.BaseDirectory, "Assets", "TestImages");
        using var dealer = new Bitmap(Path.Combine(directory, "wpl-dealer-marker.png"));
        using var empty = new Bitmap(Path.Combine(directory, "wpl-empty-seat.png"));
        using var cardBack = new Bitmap(Path.Combine(directory, "wpl-card-back.png"));
        GameProfile Profile()
        {
            var result = ProfileManager.GetWinjoyPreset(); WplLayoutPreset.ApplyPortraitPlayerRegions(result); return result;
        }
        Check("좌석 프리셋은 여섯 좌석과 두 가지 하단 이름·스택 배치를 제공", () =>
        {
            var profile = Profile();
            Require(profile.SeatRegions.Count == 6 && profile.SeatRegions.All(seat => seat.Enabled &&
                ProfileManager.IsValidRegion(seat.ActionRegion.Bounds) && ProfileManager.IsValidRegion(seat.StackRegion.Bounds) &&
                ProfileManager.IsValidRegion(seat.PresenceRegion.Bounds) && ProfileManager.IsValidRegion(seat.CardsRegion.Bounds)), "좌석 영역이 없거나 창 밖입니다.");
            Require(profile.SeatRegions.Single(seat => seat.IsHero).AlternateStackRegion.Enabled, "카드 비공개 하단 스택 배치가 없습니다.");
        });
        Check("프리셋 재적용은 사용자가 보정한 기존 영역을 유지", () =>
        {
            var profile = Profile(); var custom = new RectF(.1f, .2f, .1f, .03f);
            profile.SeatRegions[2].ActionRegion.Bounds = custom;
            WplLayoutPreset.ApplyPortraitPlayerRegions(profile);
            Require(profile.SeatRegions[2].ActionRegion.Bounds == custom, "기존 보정을 덮어썼습니다.");
        });
        Check("실제 흰 D 원 표식을 가장 가까운 상단 왼쪽 좌석 2에 연결", () =>
        {
            using var scene = new Bitmap(559, 996, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(scene)) { graphics.Clear(Color.FromArgb(50, 15, 85)); graphics.DrawImageUnscaled(dealer, 147, 319); }
            var result = DealerButtonDetector.Detect(scene, Profile().SeatRegions);
            Require(result.SeatIndex == 2 && result.Confidence >= .65, result.Diagnostic);
        });
        Check("서로 다른 좌석에 D 후보가 두 개면 하나를 임의 선택하지 않음", () =>
        {
            using var scene = new Bitmap(559, 996, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(scene))
            {
                graphics.Clear(Color.FromArgb(50, 15, 85)); graphics.DrawImageUnscaled(dealer, 147, 319); graphics.DrawImageUnscaled(dealer, 381, 319);
            }
            Require(DealerButtonDetector.Detect(scene, Profile().SeatRegions).SeatIndex == null, "복수 딜러를 확정했습니다.");
        });
        Check("D 없는 테이블 글자와 작은 흰 원은 딜러 표식이 아님", () =>
        {
            using var scene = new Bitmap(559, 996, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(scene))
            using (var font = new Font("Arial", 10, FontStyle.Bold))
            {
                graphics.Clear(Color.FromArgb(50, 15, 85)); graphics.FillEllipse(Brushes.White, 154, 326, 18, 18);
                graphics.DrawString("0", font, Brushes.Black, 155, 327);
            }
            Require(DealerButtonDetector.Detect(scene, Profile().SeatRegions).SeatIndex == null, "숫자 0을 D로 읽었습니다.");
        });
        Check("실제 14BB의 B 글자를 다른 좌석의 딜러 원으로 오인하지 않음", () =>
        {
            using var amount = new Bitmap(Path.Combine(directory, "wpl-bet-14bb.png"));
            using var scene = new Bitmap(559, 996, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(scene))
            {
                graphics.Clear(Color.FromArgb(50, 15, 85));
                graphics.DrawImageUnscaled(dealer, 381, 319);
                graphics.DrawImageUnscaled(amount, 144, 288);
            }
            var result = DealerButtonDetector.Detect(scene, Profile().SeatRegions);
            Require(result.SeatIndex == 4 && result.Confidence >= .65, result.Diagnostic);
        });
        Check("실제 빈 좌석 화살표는 미확인 대신 비착석으로 확인", () =>
        {
            var result = SeatVisualRecognition.ReadPresence(empty, new() { Enabled = true, Bounds = new(0, 0, 1, 1) });
            Require(result.Seated == false && result.Confidence >= .65, $"착석={result.Seated}, 신뢰도={result.Confidence:P0}");
        });
        Check("딜러가 아닌 확신으로 다른 좌석을 착석 처리하지 않음", () =>
        {
            using var scene = new Bitmap(559, 996, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(scene))
            {
                graphics.Clear(Color.FromArgb(50, 15, 85)); graphics.DrawImageUnscaled(dealer, 147, 319);
                graphics.DrawImageUnscaled(empty, 239, 729);
            }
            var profile = Profile();
            foreach (var seat in profile.SeatRegions)
            {
                seat.NameRegion.Enabled = seat.AlternateNameRegion.Enabled = seat.ActionRegion.Enabled = false;
                seat.StackRegion.Enabled = seat.AlternateStackRegion.Enabled = seat.BetRegion.Enabled = seat.CardsRegion.Enabled = false;
            }
            using var reader = new TableContextRecognitionService(_ => new("", 0));
            var state = reader.Recognize(scene, profile);
            Require(state.DealerSeatIndex == 2 && state.Players.Single(player => player.SeatIndex == 0).IsSeated == false &&
                state.Players.Where(player => player.SeatIndex is not (0 or 2)).All(player => player.IsSeated == null),
                "딜러 부재의 신뢰도를 착석의 근거로 사용했습니다.");
            profile.SeatRegions[0].StackRegion.Enabled = true;
            profile.AmountsDisplayedInBigBlinds = true;
            using var conflictReader = new TableContextRecognitionService(_ => new("100BB", .98));
            var conflict = conflictReader.Recognize(scene, profile);
            Require(conflict.Players.Single(player => player.SeatIndex == 0).IsSeated == null &&
                conflict.Players.Single(player => player.SeatIndex == 0).Stack == 100 && conflict.Warnings.Any(warning => warning.Contains("충돌")),
                "빈자리 화살표와 확실한 스택이 충돌할 때 플레이어를 삭제했습니다.");
        });
        Check("카드 뒷면은 참여 근거지만 카드 부재는 폴드로 추측하지 않음", () =>
        {
            var region = new OcrRegionConfig { Enabled = true, Bounds = new(0, 0, 1, 1) };
            Require(SeatVisualRecognition.ReadCards(cardBack, region).HasCards, "실제 카드 뒷면을 놓쳤습니다.");
            using var blank = new Bitmap(80, 80);
            using (var graphics = Graphics.FromImage(blank)) graphics.Clear(Color.FromArgb(80, 25, 130));
            Require(!SeatVisualRecognition.ReadCards(blank, region).HasCards, "빈 펠트를 참여 카드로 봤습니다.");
        });
        Check("좌석별 포지션·행동·금액과 본인 포함 전체 관측을 반환", () =>
        {
            using var scenario = new InjectedScenario();
            var state = scenario.Read();
            Require(state.Players.Count == 6 && state.Opponents.Count == 5 && state.DealerSeatIndex == 2, "전체/상대 좌석 구분 또는 딜러가 잘못됐습니다.");
            Require(state.Players.Single(player => player.SeatIndex == 2).Position == Position.BTN &&
                state.Players.Single(player => player.SeatIndex == 3).Position == Position.SB &&
                state.Players.Single(player => player.SeatIndex == 4).Position == Position.BB && state.HeroPosition == Position.MP,
                "딜러 기준 6인 포지션이 잘못됐습니다.");
            var raise = state.Players.Single(player => player.SeatIndex == 5);
            Require(raise.Action == PlayerActionType.Raise && raise.BetAmount == 30 && raise.ActionConfidence >= .65,
                "레이즈 행동·금액이 연결되지 않았습니다.");
        });
        Check("스택 0만으로 올인·참여를 만들지 않으며 폴드 표식을 우선", () =>
        {
            using var scenario = new InjectedScenario(); var state = scenario.Read();
            var zero = state.Players.Single(player => player.SeatIndex == 4);
            Require(zero.IsSeated == true && zero.Stack == 0 && zero.IsActive == null && zero.Action == PlayerActionType.Unknown,
                "스택 0을 올인 또는 참여로 추측했습니다.");
            Require(state.Players.Single(player => player.SeatIndex == 2).IsActive == false, "명시적 폴드를 놓쳤습니다.");
        });
        foreach (var example in new[] { (File: "wpl-player-fold.png", Action: PlayerActionType.Fold),
            (File: "wpl-player-fold-top.png", Action: PlayerActionType.Fold),
            (File: "wpl-player-raise.png", Action: PlayerActionType.Raise), (File: "wpl-player-bet.png", Action: PlayerActionType.Bet) })
        {
            Check($"실제 좌석 표식 native OCR: {example.Action}", () =>
            {
                using var label = new Bitmap(Path.Combine(directory, example.File));
                using var reader = new TableContextRecognitionService();
                var profile = new GameProfile
                {
                    AmountsDisplayedInBigBlinds = true, ActionButtonsOcrEnabled = false, PotRegion = RectF.Zero,
                    SeatRegions = new() { new() { SeatIndex = 1, Enabled = true, ActionRegion = new() { Enabled = true, Bounds = new(0,0,1,1) } } }
                };
                var state = reader.Recognize(label, profile);
                var player = state.Players.Single();
                Require(player.Action == example.Action && player.ActionConfidence >= .65,
                    $"{player.Action} / {player.ActionConfidence:P0} / [{player.RawText}]");
            });
        }
        Console.WriteLine($"=== Player recognition: {passed} passed, {failed} failed ===");
        return failed;
    }

    private sealed class InjectedScenario : IDisposable
    {
        private readonly Bitmap _frame = new(1000, 700, PixelFormat.Format24bppRgb);
        private readonly Dictionary<int, string> _texts = new();
        private readonly GameProfile _profile = ProfileManager.GetWinjoyPreset();
        public InjectedScenario()
        {
            _profile.ActionButtonsOcrEnabled = false; _profile.VisualDealerDetectionEnabled = false;
            int marker = 10;
            using var graphics = Graphics.FromImage(_frame); graphics.Clear(Color.Black);
            OcrRegionConfig Region(int seat, int row, string text)
            {
                int id = marker++; _texts[id] = text;
                var bounds = new RectF(.02f + seat * .15f, .02f + row * .075f, .10f, .04f);
                using var brush = new SolidBrush(Color.FromArgb(id, 0, 0));
                graphics.FillRectangle(brush, (int)(_frame.Width * bounds.X), (int)(_frame.Height * bounds.Y),
                    (int)(_frame.Width * bounds.Width), (int)(_frame.Height * bounds.Height));
                return new() { Enabled = true, Bounds = bounds };
            }
            foreach (var seat in _profile.SeatRegions)
            {
                int index = seat.SeatIndex; seat.Enabled = true;
                seat.NameRegion = Region(index, 0, $"관측자_{index}");
                seat.StackRegion = Region(index, 1, index == 4 ? "0BB" : "100BB");
                seat.ActionRegion = Region(index, 2, index switch { 2 => "폴드", 3 => "체크", 5 => "레이즈", _ => "" });
                seat.BetRegion = Region(index, 3, index == 5 ? "30BB" : "0BB");
                seat.DealerRegion = Region(index, 4, index == 2 ? "D" : "");
            }
            _profile.AmountsDisplayedInBigBlinds = true;
        }
        public TableState Read()
        {
            using var reader = new TableContextRecognitionService(bitmap =>
            {
                string text = _texts.GetValueOrDefault(bitmap.GetPixel(0, 0).R, "");
                return new(text, text.Length > 0 ? .98 : 0);
            });
            return reader.Recognize(_frame, _profile);
        }
        public void Dispose() => _frame.Dispose();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
