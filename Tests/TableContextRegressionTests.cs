using System.Drawing;
using System.Drawing.Imaging;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Engine;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

public static class TableContextRegressionTests
{
    public static int RunAllTests()
    {
        int failed = 0, passed = 0;
        void Check(bool condition, string name)
        {
            if (condition) { passed++; Console.WriteLine($"[PASS] Context: {name}"); }
            else { failed++; Console.WriteLine($"[FAIL] Context: {name}"); }
        }
        bool Near(double? actual, double expected) => actual.HasValue && Math.Abs(actual.Value - expected) < 0.001;
        Check(Near(TableContextRecognitionService.ParseAmount("콜 0"), 0), "콜 0 유지");
        Check(Near(TableContextRecognitionService.ParseAmount("POT: 1,500.5"), 1500.5), "천 단위와 소수점");
        Check(Near(TableContextRecognitionService.ParseAmount("32,5BB", true), 32.5), "BB 소수점 쉼표");
        Check(Near(TableContextRecognitionService.ParseAmount("2억 5000만"), 250_000_000), "한국어 복합 금액");
        Check(Near(TableContextRecognitionService.ParseAmount("2.5M"), 2_500_000), "영문 금액 단위");
        Check(Near(TableContextRecognitionService.ParseAmount("2.5BB", false, 200), 500), "BB를 칩으로 변환");
        Check(TableContextRecognitionService.ParseAmount("2.5BB") == null, "블라인드 미확인 BB 보류");
        Check(TableContextRecognitionService.ParseAmount("-25") == null, "음수 금액 보류");
        Check(TableContextRecognitionService.ParseAmount("call 20 raise 60") == null, "복수 금액 추측 금지");
        Check(TableContextRecognitionService.ParseAmount("1,23,45") == null, "잘못된 구분자 보류");
        Check(TableContextRecognitionService.ParseAction("올 인 25BB") == PlayerActionType.AllIn, "한글 올인");
        Check(TableContextRecognitionService.ParseAction("RAISED 1,500") == PlayerActionType.Raise, "영문 레이즈");
        Check(TableContextRecognitionService.ParseAction("폴드") == PlayerActionType.Fold, "한글 폴드");
        Check(TableContextRecognitionService.ParsePosition("스몰 블라인드") == Position.SB, "한글 포지션");
        Check(TableContextRecognitionService.ParsePosition("BTN") == Position.BTN, "버튼 포지션");
        Check(TableContextRecognitionService.ParsePosition("random BB 100") == null, "일반 텍스트 포지션 오인 방지");
        Check(TableContextRecognitionService.ParseOpponentCount("상대: 5명") == 5, "상대 인원 파싱");
        Check(TableContextRecognitionService.ParseOpponentCount("players 6") == null, "전체 인원을 상대 수로 오인 금지");
        Check(TableContextRecognitionService.ParseOpponentCount("0") == null, "상대 0 보류");
        Check(TableContextRecognitionService.IsDealerButton("D"), "딜러 D 표식");
        Check(!TableContextRecognitionService.IsDealerButton("DEAD"), "일반 단어를 딜러로 오인 금지");
        Check(TableContextRecognitionService.PositionFromDealer(new[] { 0, 1, 2, 3, 4, 5 }, 0, 0) == Position.BTN, "6인 딜러 포지션");
        Check(TableContextRecognitionService.PositionFromDealer(new[] { 0, 1, 2, 3, 4, 5 }, 0, 5) == Position.SB, "6인 시계방향 스몰블라인드");
        Check(TableContextRecognitionService.PositionFromDealer(new[] { 0, 1, 2, 3, 4, 5 }, 0, 1, false) == Position.SB, "반시계방향 좌석");
        var checkControls = TableContextRecognitionService.ParseActionButtons("Fold Check Bet 50");
        Check(checkControls.IsHeroTurn && checkControls.CallAmount == 0, "체크 버튼과 행동 컨트롤");
        var callControls = TableContextRecognitionService.ParseActionButtons("폴드 콜 2.5BB 레이즈", true);
        Check(callControls.IsHeroTurn && Near(callControls.CallAmount, 2.5), "한글 콜 버튼 금액");
        Check(!TableContextRecognitionService.ParseActionButtons("Check / Fold").IsHeroTurn, "사전 체크/폴드 옵션을 내 턴으로 오인 금지");

        DateTime now = new(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc);
        var tracker = new TableStateTracker(utcNow: () => now);
        var hero = new[] { new Card(Rank.Ace, Suit.Spades), new Card(Rank.King, Suit.Hearts) };
        var flop = new[] { new Card(Rank.Queen, Suit.Clubs), new Card(Rank.Jack, Suit.Diamonds), new Card(Rank.Two, Suit.Hearts) };
        TableState Frame(IReadOnlyList<Card>? board = null) => new()
        {
            HeroCards = hero, BoardCards = board ?? Array.Empty<Card>(),
            PotSize = 100, CallAmount = 0, HeroStack = 500, EffectiveStack = 300,
            HeroPosition = Position.BTN, OpponentCount = 1, CardConfidence = 0.95, ContextConfidence = 0.95,
            ObservedAtUtc = now, IsHeroTurn = true,
            Opponents = new[] { new PlayerObservation { SeatIndex = 1, IsActive = true, Action = PlayerActionType.Check, BetAmount = 0, Stack = 300, Confidence = 0.95 } }
        };
        TableState Next(TableState frame) { now = now.AddMilliseconds(200); return frame with { ObservedAtUtc = now }; }
        Check(!tracker.Update(Frame()).IsStable, "첫 프레임 분석 보류");
        Check(!tracker.Update(Frame()).IsStable, "동일 프레임 재전달은 합의로 계산하지 않음");
        var stable = tracker.Update(Next(Frame()));
        Check(stable.IsStable && stable.Validate().Length == 0 && stable.CallAmount == 0, "2프레임 카드·컨텍스트 합의");
        Check(stable.ActionHistory.Count == 1, "합의된 상대 액션 기록");
        Check(tracker.Update(Next(Frame())).ActionHistory.Count == 1, "정지된 액션 표식 중복 기록 방지");
        var wrongHero = new[] { new Card(Rank.Three, Suit.Spades), new Card(Rank.Four, Suit.Hearts) };
        Check(!tracker.Update(Next(Frame() with { HeroCards = wrongHero })).IsStable, "단일 카드 오인 프레임 보류");
        Check(tracker.Update(Next(Frame())).IsStable, "다수 합의 카드로 복구");
        Check(!tracker.Update(Next(Frame() with { CardConfidence = 0 })).IsStable, "미확정 카드 신뢰도 0 강제 보류");
        Check(!tracker.Update(Next(Frame())).IsStable, "카드 실패 후 재합의 필요");
        Check(tracker.Update(Next(Frame())).IsStable, "카드 실패 후 재합의 완료");
        var duplicate = Frame() with { BoardCards = new[] { hero[0], flop[1], flop[2] } };
        Check(!tracker.Update(Next(duplicate)).IsStable, "내 카드·보드 중복 차단");
        Check(!tracker.Update(Next(Frame(flop))).IsStable, "플랍 전이 첫 프레임 보류");
        var stableFlop = tracker.Update(Next(Frame(flop)));
        Check(stableFlop.IsStable && stableFlop.Street == GameStreet.Flop, "합법적 프리플랍→플랍 전이");
        var changedFlop = new[] { new Card(Rank.Nine, Suit.Clubs), flop[1], flop[2] };
        tracker.Update(Next(Frame(changedFlop)));
        Check(!tracker.Update(Next(Frame(changedFlop))).IsStable, "공개 보드 변경은 다수 프레임이어도 차단");
        var turn = flop.Concat(new[] { new Card(Rank.Five, Suit.Spades) }).ToArray();
        tracker.Update(Next(Frame(turn)));
        Check(tracker.Update(Next(Frame(turn))).IsStable, "합법적 플랍→턴 전이");
        tracker.Update(Next(Frame(flop)));
        Check(!tracker.Update(Next(Frame(flop))).IsStable, "턴→플랍 축소 차단");
        tracker.Update(Next(Frame() with { HeroCards = wrongHero, Opponents = Array.Empty<PlayerObservation>() }));
        var nextHand = tracker.Update(Next(Frame() with { HeroCards = wrongHero, Opponents = Array.Empty<PlayerObservation>() }));
        Check(nextHand.IsStable && nextHand.ActionHistory.Count == 0 && nextHand.Status.Contains("새 핸드"), "보드 초기화+새 핸드에서 액션 이력 리셋");
        now = now.AddSeconds(10);
        var stale = tracker.Update(nextHand);
        Check(!stale.IsStable && stale.PotSize == null && stale.ActionHistory.Count == 0, "오래된 프레임·컨텍스트·이력 사용 차단");

        tracker.Reset();
        tracker.Update(Frame());
        tracker.Update(Next(Frame()));
        var contextOutlier = tracker.Update(Next(Frame() with { PotSize = 1000 }));
        Check(contextOutlier.IsStable && contextOutlier.PotSize == null, "단일 프레임 금액 오인 보류");
        Check(Near(tracker.Update(Next(Frame() with { PotSize = 1000 })).PotSize, 1000), "새 금액 합의 후 반영");
        Check(tracker.Update(Next(Frame() with { PotSize = null })).PotSize == null, "현재 금액 미인식을 과거 값으로 대체 금지");
        var uncertainContext = tracker.Update(Next(Frame() with { ContextConfidence = 0.1 }));
        Check(uncertainContext.IsStable && uncertainContext.PotSize == null && uncertainContext.CallAmount == null,
            "현재 컨텍스트 저신뢰도를 과거 합의로 덮어쓰지 않음");

        tracker.Reset();
        var twoActions = Frame() with
        {
            Opponents = new[]
            {
                new PlayerObservation { SeatIndex = 1, Action = PlayerActionType.Call, BetAmount = 20, Confidence = 0.99 },
                new PlayerObservation { SeatIndex = 2, Action = PlayerActionType.Raise, BetAmount = 50, Confidence = 0.99 }
            }
        };
        tracker.Update(twoActions);
        var ambiguousActions = tracker.Update(Next(twoActions));
        Check(ambiguousActions.ActionHistory.Count == 2 && ambiguousActions.LastOpponentAction == PlayerActionType.Unknown,
            "동시 관측한 복수 액션의 마지막 순서를 추측하지 않음");
        Check(tracker.Update(Next(twoActions)).LastOpponentAction == PlayerActionType.Unknown,
            "다음 정지 프레임에서도 불확실한 액션 순서 유지");

        tracker.Reset();
        var firstBet = Frame() with
        {
            HeroCommittedBet = 0, CallAmount = 10,
            Opponents = new[] { new PlayerObservation { SeatIndex = 1, Action = PlayerActionType.Bet,
                BetAmount = 10, Stack = 300, IsActive = true, Confidence = 0.99 } }
        };
        tracker.Update(firstBet);
        tracker.Update(Next(firstBet));
        var heroRaise = firstBet with { HeroCommittedBet = 30, HeroAction = PlayerActionType.Raise,
            HeroActionConfidence = 0.99, HeroStack = 470, CallAmount = 0 };
        var unconfirmedHero = tracker.Update(Next(heroRaise));
        Check(!unconfirmedHero.ActionHistory.Any(a => a.IsHero), "본인 액션도 한 프레임만으로 이력 확정하지 않음");
        var confirmedHero = tracker.Update(Next(heroRaise));
        Check(confirmedHero.ActionHistory.Count(a => a.IsHero) == 1 &&
            confirmedHero.ActionHistory.Single(a => a.IsHero).Amount == 30 &&
            confirmedHero.LastOpponentAction == PlayerActionType.Unknown,
            "합의된 본인 총베팅·액션을 역할 구분하여 저장하고 마지막 상대 액션으로 표시하지 않음");
        Check(tracker.Update(Next(heroRaise)).ActionHistory.Count(a => a.IsHero) == 1, "정지된 본인 레이즈 표식 중복 저장 방지");
        var opponentReraise = heroRaise with { CallAmount = 20,
            Opponents = new[] { firstBet.Opponents[0] with { Action = PlayerActionType.Raise, BetAmount = 50, Stack = 260 } } };
        tracker.Update(Next(opponentReraise));
        var confirmedReraise = tracker.Update(Next(opponentReraise));
        Check(confirmedReraise.ActionHistory.Count == 3 && confirmedReraise.LastOpponentAction == PlayerActionType.Raise &&
            confirmedReraise.OpponentBetAmount == 50 && BettingRules.MinimumRaiseIncrement(confirmedReraise) == 20,
            "화면 합의 경로의 상대10→본인30→상대50 이력에서 최소 증액 20 보존");
        var lowConfidenceHero = tracker.Update(Next(opponentReraise with { HeroActionConfidence = 0.1 }));
        Check(lowConfidenceHero.HeroAction == PlayerActionType.Unknown && lowConfidenceHero.ActionHistory.Count == 3,
            "현재 본인 액션 저신뢰도를 과거 합의로 덮어쓰지 않음");

        tracker.Reset();
        var simultaneousHero = opponentReraise with { HeroAction = PlayerActionType.Raise, HeroActionConfidence = .99 };
        tracker.Update(simultaneousHero with { ObservedAtUtc = now });
        var sameFrameAggression = tracker.Update(Next(simultaneousHero));
        Check(sameFrameAggression.ActionHistory.Count == 2 && sameFrameAggression.LastOpponentAction == PlayerActionType.Unknown &&
            BettingRules.MinimumRaiseIncrement(sameFrameAggression) == null,
            "본인·상대 공격을 한 화면에서 처음 확인하면 순서를 임의로 확정하지 않음");

        tracker.Reset();
        tracker.Update(Frame());
        tracker.Update(Next(Frame()));
        Check(!tracker.Update(Next(Frame() with { IsHeroTurn = false })).IsHeroTurn,
            "현재 턴 표식이 사라지면 과거 true 합의로 내 턴을 유지하지 않음");

        tracker.Reset();
        var foldedSeat = new PlayerObservation { SeatIndex = 2, Action = PlayerActionType.Fold, IsActive = false, Stack = 200, Confidence = 0.99 };
        var liveSeat = new PlayerObservation { SeatIndex = 1, Action = PlayerActionType.Bet, IsActive = true, BetAmount = 60, Stack = 50, Confidence = 0.99 };
        var participation = Frame() with { OpponentCount = null, Opponents = new[] { liveSeat, foldedSeat } };
        tracker.Update(participation);
        var participantState = tracker.Update(Next(participation));
        Check(participantState.OpponentCount == 1 && participantState.Opponents.Single(p => p.SeatIndex == 2).IsActive == false,
            "안정된 명시적 액션 전체로 남은 상대 수 확인");
        var labelsGone = participation with
        {
            Opponents = new[] { liveSeat with { Action = PlayerActionType.Unknown, IsActive = null },
                foldedSeat with { Action = PlayerActionType.Unknown, IsActive = null } }
        };
        tracker.Update(Next(labelsGone));
        var persistedFold = tracker.Update(Next(labelsGone));
        Check(persistedFold.OpponentCount == 1 && persistedFold.Opponents.Single(p => p.SeatIndex == 2).IsActive == false,
            "폴드 표식이 사라져도 같은 핸드에서 비참여 상태 유지");
        var impossibleRejoin = labelsGone with { Opponents = new[] { liveSeat, foldedSeat with { Action = PlayerActionType.Call, IsActive = true } } };
        tracker.Update(Next(impossibleRejoin));
        var blockedRejoin = tracker.Update(Next(impossibleRejoin));
        Check(blockedRejoin.OpponentCount == 1 && blockedRejoin.Opponents.Single(p => p.SeatIndex == 2).Action == PlayerActionType.Fold,
            "폴드한 좌석의 재참여 OCR을 새 핸드 전까지 무시");
        tracker.Update(Next(labelsGone with { BoardCards = flop }));
        var foldOnNextStreet = tracker.Update(Next(labelsGone with { BoardCards = flop }));
        Check(foldOnNextStreet.ActionHistory.Count(a => a.SeatIndex == 2 && a.Action == PlayerActionType.Fold) == 1,
            "새 스트리트에서 이전 폴드를 다시 행동한 것으로 기록하지 않음");
        var resetParticipation = labelsGone with { HeroCards = wrongHero };
        tracker.Update(Next(resetParticipation));
        var clearedParticipation = tracker.Update(Next(resetParticipation));
        Check(clearedParticipation.IsStable && clearedParticipation.OpponentCount == null && clearedParticipation.Opponents.All(p => p.IsActive == null),
            "새 핸드에서 이전 참여·폴드·상대 수 초기화");

        tracker.Reset();
        var conflictingCount = participation with { OpponentCount = 2 };
        tracker.Update(conflictingCount with { ObservedAtUtc = now });
        var countConflict = tracker.Update(Next(conflictingCount));
        Check(countConflict.OpponentCount == null && countConflict.Warnings.Any(w => w.Contains("달라")),
            "별도 상대 수 ROI와 전체 좌석 참여 상태 충돌 시 보류");

        tracker.Reset();
        var headsUpBet = Frame() with { HeroStack = 100, CallAmount = 60, EffectiveStack = 50, Opponents = new[] { liveSeat } };
        tracker.Update(headsUpBet);
        Check(Near(tracker.Update(Next(headsUpBet)).EffectiveStack, 100), "헤즈업 유효 스택에 현재 콜 비용 포함");
        tracker.Reset();
        var multiwayBet = headsUpBet with { OpponentCount = 2, Opponents = new[] { liveSeat, liveSeat with { SeatIndex = 2, Stack = 70 } } };
        tracker.Update(multiwayBet with { ObservedAtUtc = now });
        Check(tracker.Update(Next(multiwayBet)).EffectiveStack == null, "다자 매칭 베팅 미확인 시 유효 스택 추측 금지");
        tracker.Reset();
        var allInSeat = liveSeat with { Action = PlayerActionType.AllIn, Stack = 0 };
        var allInState = headsUpBet with { OpponentCount = null, Opponents = new[] { allInSeat } };
        tracker.Update(allInState with { ObservedAtUtc = now });
        var confirmedAllIn = tracker.Update(Next(allInState));
        Check(confirmedAllIn.OpponentCount == 1 && confirmedAllIn.Opponents[0].IsActive == true && confirmedAllIn.EffectiveStack == null,
            "남은 스택 0 올인 상대는 참여 유지하며 유효 스택 0으로 콜을 차단하지 않음");
        var allInLabelGone = allInState with { BoardCards = flop, Opponents = new[] { allInSeat with { Action = PlayerActionType.Unknown, IsActive = null } } };
        tracker.Update(Next(allInLabelGone));
        var priorStreetAllIn = tracker.Update(Next(allInLabelGone));
        Check(priorStreetAllIn.Opponents[0].IsActive == true && priorStreetAllIn.Opponents[0].Action == PlayerActionType.AllIn &&
            priorStreetAllIn.ActionHistory.Count(a => a.Action == PlayerActionType.AllIn) == 1,
            "이전 스트리트 올인 표식이 사라져도 올인·참여 상태와 단일 이력 유지");

        tracker.Reset();
        var sameBetOnFlop = Frame(flop) with { Opponents = new[] { liveSeat with { Action = PlayerActionType.Bet, BetAmount = 10 } } };
        tracker.Update(sameBetOnFlop);
        tracker.Update(Next(sameBetOnFlop));
        var sameBetOnTurn = sameBetOnFlop with { BoardCards = turn };
        tracker.Update(Next(sameBetOnTurn));
        var streetActions = tracker.Update(Next(sameBetOnTurn));
        Check(streetActions.ActionHistory.Count == 2 && streetActions.ActionHistory.Select(a => a.Street).Distinct().Count() == 2,
            "새 스트리트의 같은 좌석·액션·금액을 별도 액션으로 기록");

        tracker.Reset();
        tracker.Update(Frame());
        tracker.Update(Next(Frame()));
        var sameCardsNewDealer = Frame() with
        {
            HeroPosition = Position.SB, OpponentCount = null,
            Opponents = new[] { new PlayerObservation { SeatIndex = 1, Stack = 300, Confidence = 0.99 } }
        };
        tracker.Update(Next(sameCardsNewDealer));
        var confirmedNewDealer = tracker.Update(Next(sameCardsNewDealer));
        Check(confirmedNewDealer.IsStable && confirmedNewDealer.Status.Contains("새 핸드") &&
            confirmedNewDealer.ActionHistory.Count == 0 && confirmedNewDealer.OpponentCount == null,
            "같은 프리플랍 카드라도 포지션 이동 다수 합의 시 새 핸드로 참여·이력 초기화");

        var committedOpponents = new[]
        {
            liveSeat with { BetAmount = 80, Stack = 120 },
            liveSeat with { SeatIndex = 2, Action = PlayerActionType.Call, BetAmount = 60, Stack = 300 }
        };
        var committedMultiway = Frame() with
        {
            HeroStack = 200, HeroCommittedBet = 20, CallAmount = 60, EffectiveStack = null,
            OpponentCount = 2, Opponents = committedOpponents
        };
        tracker.Reset();
        tracker.Update(committedMultiway);
        var commonCap = tracker.Update(Next(committedMultiway));
        Check(commonCap.HeroCommittedBet == 20 && commonCap.EffectiveStack == 180 && commonCap.CallAmount == 60,
            "다자 공통 유효 한도=min(heroRemaining,oppBet+oppRemaining-heroBet)");
        tracker.Reset();
        var missingHeroBet = committedMultiway with { HeroCommittedBet = null };
        tracker.Update(missingHeroBet with { ObservedAtUtc = now });
        Check(tracker.Update(Next(missingHeroBet)).EffectiveStack == null, "다자 내 현재 총베팅 미확인은 공통 한도 보류");
        tracker.Reset();
        var missingOpponentBet = committedMultiway with { Opponents = new[] { committedOpponents[0], committedOpponents[1] with { BetAmount = null } } };
        tracker.Update(missingOpponentBet with { ObservedAtUtc = now });
        Check(tracker.Update(Next(missingOpponentBet)).EffectiveStack == null, "다자 상대 한 명의 총베팅 미확인도 공통 한도 보류");
        tracker.Reset();
        var callMismatch = committedMultiway with { CallAmount = 50 };
        tracker.Update(callMismatch with { ObservedAtUtc = now });
        var blockedMismatch = tracker.Update(Next(callMismatch));
        Check(blockedMismatch.EffectiveStack == null && blockedMismatch.CallAmount == null && blockedMismatch.Warnings.Any(w => w.Contains("총베팅")),
            "현재 총베팅 차이와 콜 금액이 불일치하면 콜·공통 한도 보류");
        tracker.Reset();
        var committedAllIn = committedMultiway with { Opponents = new[] { committedOpponents[0] with { Action = PlayerActionType.AllIn, Stack = 0 }, committedOpponents[1] } };
        tracker.Update(committedAllIn with { ObservedAtUtc = now });
        Check(tracker.Update(Next(committedAllIn)).EffectiveStack == null, "다자 올인 스택 0은 공통 공격 한도 추정에서 제외");
        tracker.Reset();
        var noCommittedBets = committedMultiway with { HeroCommittedBet = 0, CallAmount = 0,
            Opponents = committedOpponents.Select(p => p with { BetAmount = 0 }).ToArray() };
        tracker.Update(noCommittedBets with { ObservedAtUtc = now });
        Check(tracker.Update(Next(noCommittedBets)).EffectiveStack == 120, "현재 총베팅 0도 정상이며 다자 첫 베팅 한도 확인");
        Check(TableContextRecognitionService.CalculateEffectiveStack(200, 0, 2, 150,
            new[] { committedOpponents[0] with { Stack = 20 }, committedOpponents[1] }) == null,
            "현재 투입 차감 후 음수 공통 한도는 보류");

        try
        {
            using var fixture = new Bitmap(200, 100, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(fixture)) g.Clear(Color.White);
            var profile = ProfileManager.GetWinjoyPreset();
            profile.PotRegion = new RectF(0, 0, 1, 1);
            profile.ActionButtonsOcrEnabled = false;
            using var service = new TableContextRecognitionService(_ => new OcrTextResult("Pot: 10BB", 0.99));
            var result = service.Recognize(fixture, profile);
            Check(result.PotSize == null && result.OpponentCount == null && result.HeroPosition == null,
                "미보정 컨텍스트·단위는 추측하지 않음");
            profile.AmountsDisplayedInBigBlinds = true;
            result = service.Recognize(fixture, profile);
            Check(Near(result.PotSize, 10) && result.AmountUnit == "BB" && result.BigBlind == 1, "명시적 BB 모드 금액 일치");
            profile.CallAmountRegion = new OcrRegionConfig { Enabled = true, Bounds = new RectF(1, 0, 0.1f, 0.1f) };
            result = service.Recognize(fixture, profile);
            Check(result.CallAmount == null && result.Warnings.Any(w => w.Contains("보정")), "범위 밖 ROI 안전 보류");
            using var uncertain = new TableContextRecognitionService(_ => new OcrTextResult("5000", 0.3));
            Check(uncertain.Recognize(fixture, profile).PotSize == null, "저신뢰도 OCR 보류");

            var seatProfile = new GameProfile
            {
                PotRegion = new RectF(0, 0, 1, 1), ActionButtonsOcrEnabled = false,
                SeatRegions = new() { new SeatRegionConfig { SeatIndex = 0, IsHero = true },
                    new SeatRegionConfig { SeatIndex = 1, Enabled = true,
                        StackRegion = new() { Enabled = true, Bounds = new RectF(0, 0, 1, 1) } } }
            };
            using var stackOnlyService = new TableContextRecognitionService(_ => new OcrTextResult("100", 0.99));
            var stackOnly = stackOnlyService.Recognize(fixture, seatProfile);
            Check(stackOnly.Opponents[0].Stack == 100 && stackOnly.Opponents[0].IsActive == null && stackOnly.OpponentCount == null,
                "스택 숫자는 착석 근거이며 핸드 참여·상대 수 근거가 아님");
            tracker.Reset();
            var unknownSeatFrame = stackOnly with { HeroCards = hero, CardConfidence = 1, ObservedAtUtc = now };
            tracker.Update(unknownSeatFrame);
            Check(tracker.Update(Next(unknownSeatFrame)).OpponentCount == null, "미확인 좌석이 있으면 tracker도 상대 수를 추측하지 않음");
            seatProfile.SeatRegions[1].ActionRegion = new() { Enabled = true, Bounds = new RectF(0, 0, 1, 1) };
            using var allInService = new TableContextRecognitionService(_ => new OcrTextResult("All-in 0", 0.99));
            var allInReadout = allInService.Recognize(fixture, seatProfile);
            Check(allInReadout.Opponents[0].Action == PlayerActionType.AllIn && allInReadout.Opponents[0].Stack == 0 && allInReadout.Opponents[0].IsActive == true,
                "OCR의 올인·스택 0은 명시적 참여 관측");
        }
        catch (Exception ex) { Check(false, $"OCR 주입 fixture 예외: {ex}"); }

        try
        {
            using var moneyFrame = new Bitmap(800, 100, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(moneyFrame))
                for (int i = 0; i < 8; i++)
                {
                    using var brush = new SolidBrush(Color.FromArgb(100 + i, 100, 100));
                    g.FillRectangle(brush, i * 100, 0, 100, 100);
                }
            OcrRegionConfig Region(int i) => new() { Enabled = true, Bounds = new RectF(i / 8f, 0, 1 / 8f, 1) };
            var moneyProfile = new GameProfile
            {
                PotRegion = Region(0).Bounds, CallAmountRegion = Region(1), HeroStackRegion = Region(2),
                OpponentCountRegion = Region(3), PositionRegion = Region(6), ActionButtonsOcrEnabled = false,
                SeatRegions = new()
                {
                    new SeatRegionConfig { SeatIndex = 0, IsHero = true, Enabled = true, StackRegion = Region(2), BetRegion = Region(7) },
                    new SeatRegionConfig { SeatIndex = 1, Enabled = true, StackRegion = Region(4), ActionRegion = Region(5) }
                }
            };
            using var moneyService = new TableContextRecognitionService(bmp => new OcrTextResult(bmp.GetPixel(0, 0).R switch
            {
                100 => "Pot 160", 101 => "Call 60", 102 => "100", 103 => "1", 104 => "50", 105 => "Bet 60", 106 => "BTN", 107 => "0", _ => ""
            }, 0.99));
            var moneyState = moneyService.Recognize(moneyFrame, moneyProfile);
            Check(moneyState.HeroStack == 100 && moneyState.HeroCommittedBet == 0 && moneyState.CallAmount == 60 && moneyState.EffectiveStack == 100,
                "실제 ROI 서비스가 내 총베팅을 읽고 헤즈업 유효 스택에 콜 비용 포함");
        }
        catch (Exception ex) { Check(false, $"유효 스택 ROI fixture 예외: {ex}"); }

        // 배포되는 실제 native 엔진·영문/한글 모델을 함께 검증합니다.
        try
        {
            using var service = new TableContextRecognitionService();
            foreach (var example in new[] { (Text: "Pot 125", Font: "Arial", Korean: false), (Text: "콜 25", Font: "Malgun Gothic", Korean: true) })
            {
                using var image = new Bitmap(360, 90, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(image))
                {
                    g.Clear(Color.White);
                    using var font = new Font(example.Font, 26, FontStyle.Bold);
                    g.DrawString(example.Text, font, Brushes.Black, 16, 16);
                }
                var profile = new GameProfile { PotRegion = new RectF(0, 0, 1, 1), ActionButtonsOcrEnabled = false };
                if (example.Korean) profile.CallAmountRegion = new() { Enabled = true, Bounds = new RectF(0, 0, 1, 1) };
                var result = service.Recognize(image, profile);
                Check(example.Korean ? Near(result.CallAmount, 25) : Near(result.PotSize, 125),
                    $"실제 {(example.Korean ? "한국어" : "영어")} OCR 모델/네이티브 엔진: {string.Join("; ", result.Warnings)}");
            }
        }
        catch (Exception ex) { Check(false, $"실제 OCR fixture 예외: {ex}"); }
        Console.WriteLine($"=== Table context regression: {passed} passed, {failed} failed ===");
        return failed;
    }
}
