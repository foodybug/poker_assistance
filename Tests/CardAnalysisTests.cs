using PokerAssistant.Core;
using PokerAssistant.Engine;

namespace PokerAssistant.Tests;

/// <summary>카드 관측 설명과 실제 행동 판단을 분리하는 회귀 검증입니다.</summary>
public static class CardAnalysisTests
{
    public static int RunAllTests()
    {
        int passed = 0, failed = 0;
        void Check(string name, Func<bool> test)
        {
            try
            {
                if (!test()) throw new InvalidOperationException("검증 조건이 일치하지 않습니다.");
                passed++; Console.WriteLine($"[PASS] Card analysis: {name}");
            }
            catch (Exception exception) { failed++; Console.WriteLine($"[FAIL] Card analysis: {name}: {exception.Message}"); }
        }
        var now = new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc);
        TableState State(string hero = "As Ah", string board = "") => new()
        {
            HeroCards = Cards(hero), BoardCards = Cards(board), ObservedAtUtc = now,
            CardConfidence = .99, IsStable = true
        };
        CardAnalysisResult Analyze(TableState state) => CardAnalysisService.Analyze(state, simulations: 37, seed: 19, utcNow: now);

        Check("금액·포지션·내 턴이 없어도 카드 분석과 명시적 인원 가정 제공", () =>
        {
            var state = State();
            var result = Analyze(state);
            return result.HasHeroAnalysis && result.IsObservationConfirmed && result.IsPresentationOnly &&
                result.HeroHandDescription.Contains("포켓 페어") && result.EquityScenarios.Count == 3 &&
                state.PotSize == null && state.CallAmount == null && state.HeroPosition == null && !state.IsHeroTurn;
        });
        Check("잘못된 스택·금액도 카드 전용 시뮬레이션을 차단하지 않음", () =>
        {
            var result = Analyze(State("As Ah", "2c 3d 4h") with
            {
                HeroStack = double.NaN, EffectiveStack = -10, PotSize = -1, CallAmount = null, OpponentCount = 2
            });
            return result.HasHeroAnalysis && result.HasBoardAnalysis && result.EquityScenarios.Count == 1 &&
                result.EquityScenarios[0].Simulation.IsValid && !result.EquityScenarios[0].IsOpponentCountAssumed &&
                result.EquityScenarios[0].OpponentCount == 2;
        });
        Check("미확정 상대 수는 1·2·5명 가정을 별도 라벨과 결과로 유지", () =>
        {
            var result = Analyze(State());
            return result.EquityScenarios.Select(scenario => scenario.OpponentCount).SequenceEqual(new[] { 1, 2, 5 }) &&
                result.EquityScenarios.All(scenario => scenario.IsOpponentCountAssumed && scenario.Label.Contains("미확정") &&
                    scenario.Label.Contains($"{scenario.OpponentCount}명 가정") && scenario.Simulation.TotalSimulations == 37) &&
                result.Assumptions.Any(assumption => assumption.Contains("각각 별도"));
        });
        Check("관측된 상대 2명과 공통 로열 보드의 에퀴티는 3분의 1", () =>
        {
            var result = Analyze(State("2c 3d", "As Ks Qs Js Ts") with { OpponentCount = 2 });
            var scenario = result.EquityScenarios.Single();
            return scenario.OpponentCount == 2 && !scenario.IsOpponentCountAssumed &&
                Math.Abs(scenario.Simulation.Equity - 33.33) < .01 && result.BoardHandDescription.Contains("Royal");
        });
        Check("내 턴이 아닌 상태도 카드 관측 에퀴티를 제공하고 실행 정보는 만들지 않음", () =>
        {
            var result = Analyze(State() with { OpponentCount = 1, IsHeroTurn = false });
            return result.EquityScenarios.Count == 1 && result.IsPresentationOnly &&
                result.Assumptions.Any(assumption => assumption.Contains("행동 EV"));
        });
        Check("카드 없이 플랍만 읽히면 보드 페어와 특성만 관측 분석", () =>
        {
            var result = Analyze(State("", "Qs Qh 2c") with { IsStable = false, CardConfidence = 0 });
            return !result.HasHeroAnalysis && result.HasBoardAnalysis && result.BoardHandDescription.Contains("페어 Q") &&
                result.BoardTexture.Contains("페어 보드") && result.Outs == null && result.EquityScenarios.Count == 0 &&
                !result.IsObservationConfirmed && result.Status.Contains("미확정");
        });
        Check("카드 없이 리버만 읽히면 완성 보드 족보를 보여주고 내 카드를 추정하지 않음", () =>
        {
            var result = Analyze(State("", "As Ks Qs Js Ts"));
            return result.HasBoardAnalysis && result.BoardHandDescription.Contains("Royal") &&
                result.HeroHandDescription == "" && result.EquityScenarios.Count == 0;
        });
        Check("내 카드 한 장은 개인 족보·에퀴티를 만들지 않고 유효 보드는 유지", () =>
        {
            var result = Analyze(State("As", "Qs Qh 2c"));
            return !result.HasHeroAnalysis && result.HasBoardAnalysis && result.EquityScenarios.Count == 0;
        });
        Check("오래된 관측은 확정 에퀴티를 계산하지 않음", () =>
        {
            var result = Analyze(State() with { ObservedAtUtc = now.AddSeconds(-6), OpponentCount = 1 });
            return result.HasHeroAnalysis && !result.IsObservationConfirmed && result.EquityScenarios.Count == 0 &&
                result.Reasons.Any(reason => reason.Contains("오래"));
        });
        Check("미래 시각·불안정 프레임·낮은 신뢰도·NaN 신뢰도는 에퀴티 차단", () =>
            new[]
            {
                State() with { ObservedAtUtc = now.AddSeconds(2) }, State() with { IsStable = false },
                State() with { CardConfidence = .5 }, State() with { CardConfidence = double.NaN }
            }.All(state => Analyze(state).EquityScenarios.Count == 0));
        Check("내 카드와 보드 중복은 관측 족보도 확정하지 않음", () =>
        {
            var result = Analyze(State("As Ah", "As 2c 3d"));
            return !result.HasHeroAnalysis && !result.HasBoardAnalysis && result.EquityScenarios.Count == 0 &&
                result.Reasons.Any(reason => reason.Contains("중복"));
        });
        Check("불완전 보드와 잘못된 카드 코드는 에퀴티를 차단", () =>
            Analyze(State("As Ah", "2c 3d")).EquityScenarios.Count == 0 &&
            Analyze(State() with { HeroCards = new[] { new Card((Rank)99, Suit.Clubs), new Card(Rank.Ace, Suit.Hearts) } })
                .Reasons.Any(reason => reason.Contains("유효하지")));
        Check("플러시 드로우 9 아웃은 잠재 카드 수 가정을 함께 표시", () =>
        {
            var result = Analyze(State("Ah Kh", "9h 4h 2c") with { OpponentCount = 1 });
            return result.Outs == 9 && result.Assumptions.Any(assumption => assumption.Contains("승리를 보장하지"));
        });
        Check("기존 EV 분석 앞에서는 시뮬레이션 없이 족보·보드·아웃만 즉시 계산", () =>
        {
            var result = CardAnalysisService.Analyze(State("Ah Kh", "9h 4h 2c"), utcNow: now, includeEquity: false);
            return result.HasHeroAnalysis && result.HasBoardAnalysis && result.Outs == 9 &&
                result.IsObservationConfirmed && result.EquityScenarios.Count == 0 && result.HeroHandDescription.Length > 0;
        });
        Check("충돌하는 상대 수는 확정 인원으로 표시하지 않음", () =>
        {
            var result = Analyze(State() with
            {
                OpponentCount = 1,
                Opponents = new[] { new PlayerObservation { SeatIndex = 1, IsActive = true },
                    new PlayerObservation { SeatIndex = 2, IsActive = true } }
            });
            return result.EquityScenarios.Count == 3 && result.EquityScenarios.All(scenario => scenario.IsOpponentCountAssumed) &&
                result.Reasons.Any(reason => reason.Contains("참여 좌석"));
        });
        Check("취소된 분석은 족보만의 결과로 성공 반환하지 않고 취소 전파", () =>
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            try { CardAnalysisService.Analyze(State(), cancellationToken: cancellation.Token); return false; }
            catch (OperationCanceledException) { return true; }
        });
        Console.WriteLine($"=== Card analysis: {passed} passed, {failed} failed ===");
        return failed;
    }

    private static Card[] Cards(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(value => Card.TryParse(value) ?? throw new ArgumentException($"잘못된 테스트 카드: {value}")).ToArray();
}
