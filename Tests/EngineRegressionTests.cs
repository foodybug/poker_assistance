using PokerAssistant.Core;
using PokerAssistant.Engine;

namespace PokerAssistant.Tests;

/// <summary>화면/OCR/개인 파일 없이 실행하는 계산·상황 회귀 검증. 반환값은 실패 수입니다.</summary>
public static class EngineRegressionTests
{
    public static int RunAllTests()
    {
        int failed = 0, passed = 0;
        void Check(string name, Func<bool> test)
        {
            try
            {
                if (!test()) throw new InvalidOperationException("검증 조건이 일치하지 않습니다.");
                passed++; Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception exception) { failed++; Console.WriteLine($"[FAIL] {name}: {exception.Message}"); }
        }
        Check("트리플 A2 키커가 KQ를 이김", () => Eval("3s 3h 3d As 2h").Score > Eval("3s 3h 3d Ks Qh").Score);
        Check("동일 핸드 무늬 순서가 점수에 영향 없음", () => Eval("As Ah Ks Qh Jd").Score == Eval("Ad Ac Kd Qc Jh").Score);
        Check("5하이 스트레이트보다 6하이가 높음", () => Eval("6s 5h 4d 3c 2s").Score > Eval("As 5h 4d 3c 2s").Score);
        Check("7장 중 최고 풀하우스 선택", () => Eval("As Ah Ad Ks Kh Kd 2s").Score == Eval("As Ah Ad Ks Kh").Score);
        Check("페어 키커 사전순 보존", () => Eval("4s 4h As 3d 2c").Score > Eval("4s 4h Ks Qd Jc").Score);
        Check("잘못된 중복 평가 거부", () => Throws(() => Eval("As As Kh Qd Jc")));
        Check("8장 묵시적 잘라내기 거부", () => Throws(() => Eval("As Ah Ks Kh Qs Qh Js Jh")));
        Check("전체 덱 외부 변경 방지", () => Deck.FullDeck is not Card[] && Deck.FullDeck.Count == 52);

        Check("내 카드 누락 계산 거부", () => !MonteCarloSimulator.Run(Array.Empty<Card>(), Cards("As Ks Qs Js Ts")).IsValid);
        Check("보드 1장 계산 거부", () => !MonteCarloSimulator.Run(Cards("As Ah"), Cards("2s")).IsValid);
        Check("내 카드/보드 중복 계산 거부", () => !MonteCarloSimulator.Run(Cards("As Ah"), Cards("As 2d 3h")).IsValid);
        Check("상대 0명 계산 거부", () => !MonteCarloSimulator.Run(Cards("As Ah"), Cards(""), opponentCount: 0).IsValid);
        Check("지원 최대 상대 수 9명 계산", () => MonteCarloSimulator.Run(Cards("As Ah"), Cards(""), opponentCount: 9, simulations: 37, seed: 123).TotalSimulations == 37);
        Check("시뮬레이션 0회 거부", () => !MonteCarloSimulator.Run(Cards("As Ah"), Cards(""), simulations: 0).IsValid);
        Check("단 1회도 실제 실행", () =>
        {
            var result = MonteCarloSimulator.Run(Cards("As Ah"), Cards(""), simulations: 1, seed: 7);
            return result.IsValid && result.TotalSimulations == 1 && Near(result.WinRate + result.TieRate + result.LossRate, 100);
        });
        Check("분할 나머지와 시드 재현", () =>
        {
            var a = MonteCarloSimulator.Run(Cards("As Ah"), Cards(""), simulations: 501, seed: 19);
            var b = MonteCarloSimulator.Run(Cards("As Ah"), Cards(""), simulations: 501, seed: 19);
            return a.IsValid && a.TotalSimulations == 501 && a.Equity == b.Equity && a.TieRate == b.TieRate;
        });
        Check("부분 타이는 실제 동점자 수로 분배", () =>
        {
            var state = State("As Kh", "2s 2h 2d 2c 3s") with { OpponentCount = 2 };
            var result = MonteCarloSimulator.Run(state, 101, 8, new[] { Range("Ah Qd"), Range("Js Tc") });
            return result.IsValid && result.TieRate == 100 && Near(result.Equity, 50);
        });
        Check("세 명 공유 로열플러시는 3분의 1", () =>
        {
            var state = State("2c 3d", "As Ks Qs Js Ts") with { OpponentCount = 2 };
            var result = MonteCarloSimulator.Run(state, 101, 8, new[] { Range("4h 5h"), Range("6d 7d") });
            return result.IsValid && result.TieRate == 100 && Near(result.Equity, 33.33);
        });
        Check("차단된 상대 범위 거부", () => !MonteCarloSimulator.Run(State("As Kh", ""), 10, 8, new[] { Range("As Ah") }).IsValid);
        Check("서로 겹친 상대 강제 범위 거부", () => !MonteCarloSimulator.Run(State("As Kh", "") with { OpponentCount = 2 },
            10, 8, new[] { Range("Qs Qh"), Range("Qs Qh") }).IsValid);
        Check("범위 가중치가 승률에 반영", () =>
        {
            var state = State("Ks Kh", "9s 7h 5d 3c 2s");
            var aa = Cards("Ah Ad"); var qq = Cards("Qh Qd");
            var tough = new OpponentRange("AA 중심", new[] { new WeightedHoleCards(aa[0], aa[1], 9), new WeightedHoleCards(qq[0], qq[1], 1) });
            var loose = new OpponentRange("QQ 중심", new[] { new WeightedHoleCards(aa[0], aa[1], 1), new WeightedHoleCards(qq[0], qq[1], 9) });
            var a = MonteCarloSimulator.Run(state, 501, 22, new[] { tough });
            var b = MonteCarloSimulator.Run(state, 501, 22, new[] { loose });
            return a.IsValid && b.IsValid && a.Equity < 20 && b.Equity > 80;
        });
        Check("빈 드로우는 보드 페어를 아웃으로 세지 않음", () => MonteCarloSimulator.CalculateOuts(Cards("7c 2d"), Cards("As Kh 9s")) == 0);
        Check("플러시 드로우 9 아웃", () => MonteCarloSimulator.CalculateOuts(Cards("Ah Kh"), Cards("9h 4h 2c")) == 9);
        Check("양방향 스트레이트 8 아웃", () => MonteCarloSimulator.CalculateOuts(Cards("8c 7d"), Cards("6s 5h Qc")) == 8);

        Check("콜 EV와 팟 오즈가 같은 현재 팟 정의 사용", () =>
        {
            var result = GtoStrategyEngine.EvaluateAction(State("7c 2d", "As Kh 9s") with { PotSize = 100, CallAmount = 100 }, Sim(40));
            var call = result.CandidateActions.Single(c => c.Action == ActionType.Call);
            return result.RecommendedAction == ActionType.Fold && Near(result.PotOdds, 50) && Near(call.ExpectedValue, -20);
        });
        Check("콜 금액 0은 체크 후보", () =>
        {
            var result = GtoStrategyEngine.EvaluateAction(State("7c 2d", "As Kh 9s") with { CallAmount = 0, BigBlind = null }, Sim(20));
            return result.RecommendedAction == ActionType.Check && !result.CandidateActions.Any(c => c.Action == ActionType.Call);
        });
        Check("공유 로열 보드에서 불필요한 올인 안 함", () =>
        {
            var state = State("2c 3d", "As Ks Qs Js Ts") with { PotSize = 200, CallAmount = 100, LastOpponentAction = PlayerActionType.Bet, OpponentBetAmount = 100 };
            var result = GtoStrategyEngine.EvaluateAction(state, Sim(50, 100));
            return result.RecommendedAction == ActionType.Call && result.CandidateActions.All(c => c.FoldProbability == 0);
        });
        Check("내 카드 없으면 추천 대기", () => GtoStrategyEngine.EvaluateAction(State("", "As Ks Qs Js Ts"), Sim(0)).RecommendedAction == ActionType.Wait);
        Check("불안정 프레임은 추천 대기", () => GtoStrategyEngine.EvaluateAction(State("As Ah", "") with { IsStable = false }, Sim(85)).RecommendedAction == ActionType.Wait);
        Check("내 차례 아니면 추천 대기", () => GtoStrategyEngine.EvaluateAction(State("As Ah", "") with { IsHeroTurn = false }, Sim(85)).RecommendedAction == ActionType.Wait);
        Check("미확인 팟 임의 대체 금지", () => GtoStrategyEngine.EvaluateAction(State("As Ah", "") with { PotSize = null }, Sim(85)).RecommendedAction == ActionType.Wait);
        Check("유료 콜 스택 미확인 대기", () => GtoStrategyEngine.EvaluateAction(State("As Ah", "") with { HeroStack = null }, Sim(85)).RecommendedAction == ActionType.Wait);
        Check("유효 스택 미확인 시 공격 생략", () => GtoStrategyEngine.EvaluateAction(State("As Ah", "") with { EffectiveStack = null }, Sim(85))
            .CandidateActions.All(c => c.Action is ActionType.Fold or ActionType.Call));
        Check("상대 올인은 폴드 확률/공격 후보 없음", () => GtoStrategyEngine.EvaluateAction(State("As Ah", "") with { LastOpponentAction = PlayerActionType.AllIn }, Sim(85))
            .CandidateActions.All(c => c.FoldProbability == 0 && c.Action is ActionType.Fold or ActionType.Call));
        Check("다자 올인 사이드팟을 임의 계산하지 않음", () => GtoStrategyEngine.EvaluateAction(State("As Ah", "") with
            { LastOpponentAction = PlayerActionType.AllIn, OpponentCount = 5 }, Sim(85)).RecommendedAction == ActionType.Wait);
        Check("스택 초과 콜 사이드팟 추측 금지", () => GtoStrategyEngine.EvaluateAction(State("As Ah", "") with { CallAmount = 2000 }, Sim(85)).RecommendedAction == ActionType.Wait);
        Check("최소 레이즈 미만 숏스택 올인은 후보에 포함", () => GtoStrategyEngine.EvaluateAction(State("As Ah", "") with
            { HeroStack = 15, EffectiveStack = 15, LastOpponentAction = PlayerActionType.Bet, OpponentBetAmount = 10 }, Sim(85))
            .CandidateActions.Any(c => c.Action == ActionType.AllIn && Near(c.Amount, 15)));
        Check("레이즈 이력의 최소 증액/스택 한도 준수", () =>
        {
            var state = State("As Ah", "") with { CallAmount = 30, ActionHistory = History() };
            var result = GtoStrategyEngine.EvaluateAction(state, Sim(85));
            return result.CandidateActions.Any(c => c.Action == ActionType.RaiseMedium) && result.CandidateActions
                .Where(c => c.Action is ActionType.RaiseSmall or ActionType.RaiseMedium or ActionType.RaiseLarge or ActionType.AllIn)
                .All(c => c.Amount >= 50 && c.Amount <= 1000);
        });
        Check("본인 레이즈를 포함한 10→30→50 이력의 최소 증액은 20", () =>
        {
            var state = State("As Ah", "") with
            {
                PotSize = 40, CallAmount = 20, HeroCommittedBet = 30,
                LastOpponentAction = PlayerActionType.Raise, OpponentBetAmount = 50,
                ActionHistory = new[]
                {
                    new ActionObservation(1, PlayerActionType.Bet, 10, GameStreet.Preflop, DateTime.UnixEpoch),
                    new ActionObservation(0, PlayerActionType.Raise, 30, GameStreet.Preflop, DateTime.UnixEpoch.AddSeconds(1)) { IsHero = true },
                    new ActionObservation(1, PlayerActionType.Raise, 50, GameStreet.Preflop, DateTime.UnixEpoch.AddSeconds(2))
                }
            };
            var advice = GtoStrategyEngine.EvaluateAction(state, Sim(85));
            return BettingRules.MinimumRaiseIncrement(state) == 20 &&
                advice.CandidateActions.Any(c => c.Action == ActionType.RaiseSmall && Near(c.Amount, 40)) &&
                Agent.DecisionFeatures.TryValidateAction(state, PlayerActionType.Raise, 40, out _) &&
                !Agent.DecisionFeatures.TryValidateAction(state, PlayerActionType.Raise, 39, out _);
        });
        Check("본인과 상대 공격이 같은 시각이면 최소 레이즈와 실행을 보류", () =>
        {
            var state = State("As Ah", "") with
            {
                CallAmount = 20, LastOpponentAction = PlayerActionType.Raise, OpponentBetAmount = 50,
                ActionHistory = new[]
                {
                    new ActionObservation(0, PlayerActionType.Raise, 30, GameStreet.Preflop, DateTime.UnixEpoch) { IsHero = true },
                    new ActionObservation(1, PlayerActionType.Raise, 50, GameStreet.Preflop, DateTime.UnixEpoch)
                }
            };
            return BettingRules.MinimumRaiseIncrement(state) == null &&
                GtoStrategyEngine.EvaluateAction(state, Sim(85)).CandidateActions.All(c => c.Action is ActionType.Call or ActionType.Fold) &&
                !Agent.DecisionFeatures.TryValidateAction(state, PlayerActionType.Raise, 100, out _);
        });
        Check("본인 이력을 상대 범위·압박 특징·상대 올인으로 사용하지 않음", () =>
        {
            var state = State("As Ah", "") with { CallAmount = 0, OpponentCount = 2 };
            var heroHistory = state with
            {
                ActionHistory = new[] { new ActionObservation(1, PlayerActionType.AllIn, 30,
                    GameStreet.Preflop, DateTime.UnixEpoch) { IsHero = true } },
                Opponents = new[] { new PlayerObservation { SeatIndex = 1, Action = PlayerActionType.Unknown, IsActive = true } }
            };
            var baseline = state with { Opponents = heroHistory.Opponents };
            Agent.DecisionFeatures.TryCreate(baseline, out var before, out _);
            Agent.DecisionFeatures.TryCreate(heroHistory, out var after, out _);
            return GtoStrategyEngine.EvaluateAction(heroHistory, Sim(85)).IsActionable &&
                before.Features.SequenceEqual(after.Features) &&
                OpponentRangeEstimator.Estimate(heroHistory)[0].Combos.All(c => c.Weight == 1);
        });
        Check("새 최소 증액 계산에서도 잔여 15의 숏스택 올인은 유지", () =>
        {
            var state = State("As Ah", "") with
            {
                HeroStack = 15, EffectiveStack = 15, LastOpponentAction = PlayerActionType.Bet, OpponentBetAmount = 10
            };
            return BettingRules.MinimumRaiseIncrement(state) == 10 &&
                Agent.DecisionFeatures.TryValidateAction(state, PlayerActionType.AllIn, 15, out _) &&
                GtoStrategyEngine.EvaluateAction(state, Sim(85)).CandidateActions.Any(c => c.Action == ActionType.AllIn && c.Amount == 15);
        });
        Check("6인 테이블 BTN과 UTG 추정이 다름", () =>
        {
            var state = State("As Qs", "") with { OpponentCount = 5, CallAmount = 0, HeroPosition = Position.BTN };
            var btn = GtoStrategyEngine.EvaluateAction(state, Sim(35));
            var utg = GtoStrategyEngine.EvaluateAction(state with { HeroPosition = Position.UTG }, Sim(35));
            var a = btn.CandidateActions.Single(c => c.Action == ActionType.RaiseMedium);
            var b = utg.CandidateActions.Single(c => c.Action == ActionType.RaiseMedium);
            return a.FoldProbability > b.FoldProbability && !Near(a.ExpectedValue, b.ExpectedValue, .00001);
        });
        Check("실제 상대 수가 전원 폴드 확률에 반영", () =>
        {
            var state = State("As Qs", "") with { CallAmount = 0 };
            var a = GtoStrategyEngine.EvaluateAction(state, Sim(60)).CandidateActions.Single(c => c.Action == ActionType.RaiseMedium);
            var b = GtoStrategyEngine.EvaluateAction(state with { OpponentCount = 5 }, Sim(35)).CandidateActions.Single(c => c.Action == ActionType.RaiseMedium);
            return a.FoldProbability > b.FoldProbability;
        });
        Check("낮은 SPR에서 폴드 확률 감소", () =>
        {
            var state = State("As Qs", "") with { CallAmount = 0 };
            var deep = GtoStrategyEngine.EvaluateAction(state, Sim(60)).CandidateActions.Single(c => c.Action == ActionType.RaiseSmall);
            var shortStack = GtoStrategyEngine.EvaluateAction(state with { HeroStack = 100, EffectiveStack = 100 }, Sim(60))
                .CandidateActions.Single(c => c.Action == ActionType.RaiseSmall);
            return shortStack.FoldProbability < deep.FoldProbability;
        });
        Check("6인 Raise/AllIn 추정 범위 및 이력 반영", () =>
        {
            var state = State("Ks Kh", "") with { OpponentCount = 5, LastOpponentAction = PlayerActionType.Raise };
            var raised = OpponentRangeEstimator.Estimate(state);
            var shoved = OpponentRangeEstimator.Estimate(state with { LastOpponentAction = PlayerActionType.AllIn });
            var q = Cards("As Ah");
            double Weight(OpponentRange r) => r.Combos.Single(c => c.First == q[0] && c.Second == q[1] || c.First == q[1] && c.Second == q[0]).Weight;
            return raised.Count == 5 && shoved.Count == 5 && Weight(shoved[0]) > Weight(raised[0]) &&
                raised[0].Combos.Select(c => c.Weight).Distinct().Count() > 1;
        });
        Check("후보별 EV와 추정 가정 노출", () =>
        {
            var result = GtoStrategyEngine.EvaluateAction(State("As Qs", "") with { CallAmount = 0 }, Sim(60));
            return result.IsActionable && result.IsEstimate && result.CandidateActions.Count >= 5 && result.Assumptions.Any(a => a.Contains("GTO"));
        });
        int historyFailures = RunContextHistoryTests();
        passed += 5 - historyFailures;
        failed += historyFailures;
        int seatFailures = RunSeatAssignmentTests();
        passed += 2 - seatFailures;
        failed += seatFailures;
        Console.WriteLine($"=== Engine regression: {passed} passed, {failed} failed ===");
        return failed;
    }

    public static int RunContextHistoryTests()
    {
        int failed = 0;
        void Check(string name, Func<bool> test)
        {
            try { if (!test()) throw new InvalidOperationException("검증 조건 불일치"); Console.WriteLine($"[PASS] {name}"); }
            catch (Exception exception) { failed++; Console.WriteLine($"[FAIL] {name}: {exception.Message}"); }
        }
        Check("동시 관측 레이즈는 좌석 순서를 실제 순서로 사용하지 않음", () =>
        {
            var state = State("As Kh", "") with { PotSize = 110, CallAmount = 100, OpponentCount = 2,
                ActionHistory = new[]
                {
                    new ActionObservation(1, PlayerActionType.Raise, 100, GameStreet.Preflop, DateTime.UnixEpoch),
                    new ActionObservation(2, PlayerActionType.Bet, 10, GameStreet.Preflop, DateTime.UnixEpoch)
                } };
            var ambiguous = GtoStrategyEngine.EvaluateAction(state, Sim(80));
            var ordered = state with { ActionHistory = new[]
            {
                new ActionObservation(2, PlayerActionType.Bet, 10, GameStreet.Preflop, DateTime.UnixEpoch),
                new ActionObservation(1, PlayerActionType.Raise, 100, GameStreet.Preflop, DateTime.UnixEpoch.AddSeconds(1))
            } };
            var confirmed = GtoStrategyEngine.EvaluateAction(ordered, Sim(80));
            return ambiguous.CandidateActions.All(c => c.Action is ActionType.Call or ActionType.Fold) &&
                ambiguous.Assumptions.Any(a => a.Contains("같은 시각")) &&
                confirmed.CandidateActions.Where(c => c.Action is not (ActionType.Call or ActionType.Fold)).All(c => c.Amount >= 190) &&
                confirmed.CandidateActions.Any(c => c.Action == ActionType.RaiseSmall);
        });
        Check("프리플랍 확정 Raise 범위를 플랍 Unknown에서도 감쇠 유지", () =>
        {
            var state = State("As Kh", "Qs 7h 2d") with { CallAmount = 0,
                Opponents = new[] { new PlayerObservation { SeatIndex = 1, IsActive = true, Action = PlayerActionType.Unknown } },
                ActionHistory = new[] { new ActionObservation(1, PlayerActionType.Raise, 100, GameStreet.Preflop, DateTime.UnixEpoch) } };
            var range = OpponentRangeEstimator.Estimate(state)[0];
            var baseline = OpponentRangeEstimator.Estimate(state with { ActionHistory = Array.Empty<ActionObservation>() })[0];
            return range.Name.Contains("현재 액션 미확인") && range.Name.Contains("Preflop Raise") &&
                !range.Combos.Select(c => c.Weight).SequenceEqual(baseline.Combos.Select(c => c.Weight));
        });
        Check("순서 불명 이전 액션은 범위 이력 증거에서 제외", () =>
        {
            var state = State("As Kh", "Qs 7h 2d") with { CallAmount = 0,
                Opponents = new[] { new PlayerObservation { SeatIndex = 1, IsActive = true, Action = PlayerActionType.Unknown } },
                ActionHistory = new[]
                {
                    new ActionObservation(1, PlayerActionType.Raise, 100, GameStreet.Preflop, DateTime.UnixEpoch),
                    new ActionObservation(2, PlayerActionType.Bet, 10, GameStreet.Preflop, DateTime.UnixEpoch)
                } };
            var range = OpponentRangeEstimator.Estimate(state)[0];
            return range.Name.Contains("현재 액션 미확인") && range.Combos.All(c => c.Weight == 1);
        });
        Check("현재 폴드 좌석을 활성 상대 범위로 되살리지 않음", () =>
        {
            var state = State("As Kh", "") with { OpponentCount = 1,
                Opponents = new[]
                {
                    new PlayerObservation { SeatIndex = 1, IsActive = null, Action = PlayerActionType.Fold },
                    new PlayerObservation { SeatIndex = 2, IsActive = true, Action = PlayerActionType.Unknown }
                },
                ActionHistory = new[] { new ActionObservation(1, PlayerActionType.Raise, 100, GameStreet.Preflop, DateTime.UnixEpoch) } };
            var range = OpponentRangeEstimator.Estimate(state)[0];
            return range.Name.Contains("현재 액션 미확인") && !range.Name.Contains("Raise") && range.Combos.All(c => c.Weight == 1);
        });
        failed += RunPastStreetAllInTest();
        Console.WriteLine($"=== Context history regression: {5 - failed} passed, {failed} failed ===");
        return failed;
    }

    public static int RunPastStreetAllInTest()
    {
        const string name = "이전 스트리트 올인은 Unknown에서도 유지하고 명시적 폴드 좌석은 제외";
        try
        {
            var state = State("As Kh", "Qs 7h 2d") with
            {
                OpponentCount = 2, LastOpponentAction = PlayerActionType.Unknown,
                Opponents = new[]
                {
                    new PlayerObservation { SeatIndex = 1, IsActive = true, Action = PlayerActionType.Unknown, Stack = 0 },
                    new PlayerObservation { SeatIndex = 2, IsActive = true, Action = PlayerActionType.Unknown, Stack = 1000 }
                },
                ActionHistory = new[] { new ActionObservation(1, PlayerActionType.AllIn, 100, GameStreet.Preflop, DateTime.UnixEpoch) }
            };
            var activeAllIn = GtoStrategyEngine.EvaluateAction(state, Sim(80));
            var folded = state with
            {
                OpponentCount = 1, Opponents = new[]
                {
                    state.Opponents[0] with { IsActive = false, Action = PlayerActionType.Fold },
                    state.Opponents[1]
                }
            };
            var excluded = GtoStrategyEngine.EvaluateAction(folded, Sim(80));
            if (activeAllIn.RecommendedAction != ActionType.Wait || !activeAllIn.SummaryReason.Contains("다자 올인") || !excluded.IsActionable)
                throw new InvalidOperationException("이전 스트리트 올인/폴드 제외 조건이 일치하지 않습니다.");
            Console.WriteLine($"[PASS] {name}");
            return 0;
        }
        catch (Exception exception) { Console.WriteLine($"[FAIL] {name}: {exception.Message}"); return 1; }
    }

    public static int RunSeatAssignmentTests()
    {
        int failed = 0;
        try
        {
            var state = State("As Kh", "") with { OpponentCount = 2, Opponents = new[]
            {
                new PlayerObservation { SeatIndex = 1, IsActive = null, Action = PlayerActionType.Unknown },
                new PlayerObservation { SeatIndex = 2, IsActive = null, Action = PlayerActionType.Unknown },
                new PlayerObservation { SeatIndex = 5, IsActive = true, Action = PlayerActionType.Raise, BetAmount = 100 }
            } };
            var ranges = OpponentRangeEstimator.Estimate(state);
            var simulation = MonteCarloSimulator.Run(state, 1, 7);
            if (ranges.Count != 2 || !ranges[0].Name.Contains("좌석 5") || !ranges[0].Name.Contains("Raise") ||
                ranges[0].Combos.All(c => c.Weight == 1) || !ranges[1].Name.Contains("익명") ||
                ranges[1].Combos.Any(c => c.Weight != 1) || !simulation.IsValid || !simulation.Assumptions.Any(a => a.Contains("특정 미확인 좌석과 연결하지 않습니다")))
                throw new InvalidOperationException("확인된 활성 상대가 보존되지 않았거나 미확인 좌석에 범위를 연결했습니다.");
            Console.WriteLine("[PASS] 미확인 앞 좌석보다 뒤의 확정 활성 Raise 좌석 우선 보존");
        }
        catch (Exception exception) { failed++; Console.WriteLine($"[FAIL] 확정 활성 좌석 우선 보존: {exception.Message}"); }
        try
        {
            var state = State("As Kh", "") with { OpponentCount = 1, Opponents = new[]
            {
                new PlayerObservation { SeatIndex = 5, IsActive = true, Action = PlayerActionType.Raise },
                new PlayerObservation { SeatIndex = 6, IsActive = true, Action = PlayerActionType.Check }
            } };
            if (MonteCarloSimulator.Run(state, 1, 7).IsValid || GtoStrategyEngine.EvaluateAction(state, Sim(80)).RecommendedAction != ActionType.Wait)
                throw new InvalidOperationException("상대 수 불일치를 허용했습니다.");
            Console.WriteLine("[PASS] 확정 활성 좌석 수가 입력 상대 수를 초과하면 계산·추천 보류");
        }
        catch (Exception exception) { failed++; Console.WriteLine($"[FAIL] 활성 좌석 수 불일치 거부: {exception.Message}"); }
        Console.WriteLine($"=== Seat assignment regression: {2 - failed} passed, {failed} failed ===");
        return failed;
    }

    private static Card[] Cards(string value) => value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => Card.TryParse(s)!.Value).ToArray();
    private static HandScore Eval(string value) => HandEvaluator.Evaluate(Cards(value));
    private static bool Near(double a, double b, double tolerance = .011) => Math.Abs(a - b) <= tolerance;
    private static bool Throws(Action action) { try { action(); return false; } catch (ArgumentException) { return true; } }
    private static OpponentRange Range(string value) { var cards = Cards(value); return new("고정 상대", new[] { new WeightedHoleCards(cards[0], cards[1]) }); }
    private static SimulationResult Sim(double equity, double tie = 0) => new(100 - tie, tie, 0, equity, 0, "검증 핸드", "프리플랍", 1000);
    private static TableState State(string hero, string board) => new()
    {
        HeroCards = Cards(hero), BoardCards = Cards(board), PotSize = 100, CallAmount = 10,
        HeroStack = 1000, EffectiveStack = 1000, BigBlind = 2, OpponentCount = 1,
        HeroPosition = Position.BTN, IsStable = true, IsHeroTurn = true
    };
    private static ActionObservation[] History() => new[]
    {
        new ActionObservation(1, PlayerActionType.Bet, 10, GameStreet.Preflop, DateTime.UnixEpoch),
        new ActionObservation(2, PlayerActionType.Raise, 30, GameStreet.Preflop, DateTime.UnixEpoch.AddSeconds(1))
    };
}
