using PokerAssistant.Core;

namespace PokerAssistant.Engine;

public enum ActionType { Fold, Check, Call, RaiseSmall, RaiseMedium, RaiseLarge, AllIn, Wait }
public enum Position { UTG, MP, CO, BTN, SB, BB }

/// <param name="Amount">지금부터 추가로 투입하는 금액. 레이즈는 콜 금액을 포함합니다.</param>
public record ActionEvCandidate(ActionType Action, string Name, double Amount, double ExpectedValue,
    double FoldProbability, string Reason)
{
    public double CalledEquity { get; init; }
    public bool IsEstimate { get; init; } = true;
}

public record StrategyAdvice(ActionType RecommendedAction, string ActionNameKr, string ActionColorHex,
    double PotOdds, double Equity, double ExpectedValue, string SummaryReason, string TacticalDetails,
    string BetSizingRecommendation)
{
    public IReadOnlyList<ActionEvCandidate> CandidateActions { get; init; } = Array.Empty<ActionEvCandidate>();
    public IReadOnlyList<string> Assumptions { get; init; } = Array.Empty<string>();
    public bool IsEstimate { get; init; } = true;
    public bool IsActionable { get; init; }
}

/// <summary>
/// 기존 호출 이름을 보존한 추정 EV 비교기입니다. 균형 전략/GTO 솔버가 아닙니다.
/// PotSize는 상대의 현재 베팅까지 포함한 현재 팟입니다.
/// EffectiveStack은 이번 결정에서 콜을 포함하여 추가 투입 가능한 공통 한도입니다.
/// </summary>
public static class GtoStrategyEngine
{
    public static StrategyAdvice EvaluateAction(IReadOnlyList<Card> heroCards, IReadOnlyList<Card> boardCards,
        SimulationResult sim, double potSize = double.NaN, double callAmount = double.NaN,
        Position position = Position.BTN, double heroStack = double.NaN) =>
        EvaluateAction(new TableState
        {
            HeroCards = heroCards, BoardCards = boardCards, PotSize = double.IsFinite(potSize) ? potSize : null,
            CallAmount = double.IsFinite(callAmount) ? callAmount : null, HeroPosition = position,
            HeroStack = double.IsFinite(heroStack) ? heroStack : null,
            EffectiveStack = null, OpponentCount = 1, IsStable = true, IsHeroTurn = true
        }, sim);

    public static StrategyAdvice EvaluateAction(TableState state, SimulationResult sim)
    {
        if (state == null || state.HeroCards == null || state.BoardCards == null)
            return Waiting("테이블 상태가 없습니다.");
        var validation = state.Validate().ToList();
        int confirmedActive = state.Opponents.Count(o => !o.IsHero && o.IsActive == true && o.Action != PlayerActionType.Fold);
        if (state.OpponentCount.HasValue && confirmedActive > state.OpponentCount.Value)
            validation.Add($"확인된 활성 상대 {confirmedActive}명이 입력/인식된 상대 수 {state.OpponentCount.Value}명보다 많습니다.");
        if (state.HeroPosition.HasValue && !Enum.IsDefined(state.HeroPosition.Value)) validation.Add("유효하지 않은 포지션입니다.");
        if (state.BigBlind.HasValue && (!double.IsFinite(state.BigBlind.Value) || state.BigBlind.Value <= 0)) validation.Add("빅블라인드는 양수여야 합니다.");
        if (!state.IsStable) validation.Add("카드와 상황이 안정될 때까지 기다립니다.");
        if (!state.IsHeroTurn) validation.Add("내 차례로 확인되지 않았습니다.");
        if (sim == null || !sim.IsValid || sim.TotalSimulations < 1 || !double.IsFinite(sim.Equity) || sim.Equity is < 0 or > 100)
            validation.AddRange(sim?.ValidationErrors.Count > 0 ? sim.ValidationErrors : new[] { "유효한 에퀴티 계산이 필요합니다." });
        if (validation.Count > 0) return Waiting(string.Join(" ", validation.Distinct()));

        double pot = state.PotSize!.Value, call = state.CallAmount!.Value;
        double equity = sim!.Equity / 100;
        int opponents = state.OpponentCount!.Value;
        var assumptions = sim.Assumptions.Concat(state.Warnings).ToList();
        assumptions.Add("현재 팟에는 상대의 현재 베팅이 이미 포함됩니다. 콜 EV = 에퀴티 × (현재 팟 + 콜) − 콜입니다.");
        assumptions.Add("아래 EV는 이후 추가 베팅 없이 쇼다운하는 단일 의사결정 모형입니다. 레이크·사이드팟은 계산하지 않습니다.");
        if (call > 0 && !state.HeroStack.HasValue)
            return Waiting("콜 지불 가능 여부를 확인할 내 남은 스택을 입력하세요.", assumptions);
        if (state.HeroStack.HasValue && call > state.HeroStack.Value)
            return Waiting("콜 금액이 남은 스택보다 큽니다. 부분 올인의 공통 팟/사이드팟을 확인해야 합니다.", assumptions);
        if (state.EffectiveStack.HasValue && call > state.EffectiveStack.Value)
            return Waiting("콜 금액이 유효 스택보다 큽니다. 유효 스택과 사이드팟을 확인하세요.", assumptions);
        if (!double.IsFinite(pot + call)) return Waiting("팟과 콜 금액이 계산 가능한 범위를 벗어났습니다.", assumptions);

        var candidates = new List<ActionEvCandidate>();
        double potOdds = call > 0 ? call / (pot + call) * 100 : 0;
        if (call > 0)
        {
            candidates.Add(new(ActionType.Fold, "폴드", 0, 0, 0, "이미 낸 금액은 매몰비용이며 이번 결정의 추가 손익은 0입니다."));
            candidates.Add(new(ActionType.Call, "콜", call, equity * (pot + call) - call, 0,
                "현재 상대 범위에 대한 공통 팟 지분으로 계산한 콜 EV입니다.") { CalledEquity = sim.Equity });
        }
        else candidates.Add(new(ActionType.Check, "체크", 0, equity * pot, 0,
            "추가 비용 없이 현재 에퀴티를 실현한다는 가정입니다.") { CalledEquity = sim.Equity });

        bool sharedBoard = state.BoardCards.Count == 5 &&
            HandEvaluator.Evaluate(state.HeroCards.Concat(state.BoardCards).ToArray()).Score == HandEvaluator.Evaluate(state.BoardCards).Score;
        if (sharedBoard) assumptions.Add("현재 최선의 5장은 보드 공통 패입니다. 내 홀카드만의 몬스터 핸드로 평가하지 않습니다.");
        var inactiveSeats = state.Opponents.Where(p => p.IsHero || p.IsActive == false || p.Action == PlayerActionType.Fold)
            .Select(p => p.SeatIndex).ToHashSet();
        var streetHistory = state.ActionHistory.Where(h => h.Street == state.Street).OrderBy(h => h.ObservedAtUtc).ToArray();
        bool anyAllIn = state.LastOpponentAction == PlayerActionType.AllIn ||
            state.Opponents.Any(p => !p.IsHero && p.IsActive != false && p.Action == PlayerActionType.AllIn) ||
            // 올인은 다음 스트리트에도 유지됩니다. 표식이 사라져 Unknown이 되어도 폴드로 간주하지 않습니다.
            state.ActionHistory.Any(h => h.Action == PlayerActionType.AllIn && !inactiveSeats.Contains(h.SeatIndex));
        if (anyAllIn && opponents > 1)
            return Waiting("다자 올인은 각 상대의 누적 투입액과 사이드팟이 필요합니다. 현재 정보만으로 액션 EV를 비교하지 않습니다.", assumptions);
        bool fullStacks = state.HeroStack.HasValue && state.EffectiveStack.HasValue;
        double? minimumIncrement = MinimumIncrement(state, streetHistory, call);
        if (call > 0 && HasAmbiguousAggression(streetHistory))
            assumptions.Add("같은 시각에 여러 베팅·레이즈를 관측하여 실제 행동 순서를 확정할 수 없습니다. 최소 레이즈가 미확정이므로 공격 후보를 생략했습니다.");
        if (!fullStacks) assumptions.Add("내 남은 스택 또는 유효 스택이 미확인되어 레이즈·올인 비교를 생략했습니다.");
        if (minimumIncrement == null) assumptions.Add(call > 0
            ? "직전 완전한 베팅/레이즈 증액을 확인하지 못해 최소 레이즈를 보장할 수 없습니다. 공격 후보를 생략했습니다."
            : "빅블라인드가 미확인되어 최소 베팅 금액을 보장할 수 없습니다. 공격 후보를 생략했습니다.");
        if (anyAllIn) assumptions.Add("이미 올인한 상대는 폴드하지 않습니다. 사이드팟 정보가 없어 추가 공격 후보를 생략했습니다.");
        if (fullStacks && minimumIncrement.HasValue && !anyAllIn)
        {
            double cap = Math.Min(state.HeroStack!.Value, state.EffectiveStack!.Value);
            double spr = cap / pot;
            assumptions.Add($"유효 스택/팟(SPR) {spr:F2}, {state.HeroPosition}, 상대 {opponents}명을 사용했습니다.");
            assumptions.Add("베팅 EV의 폴드 확률과 콜 시 에퀴티 할인은 액션·포지션·SPR·보드 연결성에 따른 휴리스틱 추정입니다. 관측된 빈도나 GTO 확률이 아닙니다.");
            assumptions.Add("공격 후보는 최소 1명이 추가 증액에 콜하는 공통 팟 모형입니다. 다자 에퀴티를 보수적으로 유지하며 복수 콜러의 추가 금액은 수익으로 가산하지 않습니다.");
            var sizes = new[] { (ActionType.RaiseSmall, .33), (ActionType.RaiseMedium, .5), (ActionType.RaiseLarge, .75), (ActionType.RaiseLarge, 1.0) };
            var considered = new HashSet<double>();
            foreach (var (action, fraction) in sizes)
            {
                double amount = call + Math.Max(minimumIncrement.Value, (pot + call) * fraction);
                if (amount >= cap - Math.Max(1e-12, cap * 1e-10) || amount <= call || !considered.Add(amount)) continue;
                AddAttack(action, call > 0 ? $"레이즈 {fraction:P0} 팟" : $"베팅 {fraction:P0} 팟", amount);
            }
            bool shortAllIn = cap == state.HeroStack.Value && cap > call && cap - call < minimumIncrement.Value;
            if (cap > call && (cap - call >= minimumIncrement.Value || shortAllIn) && considered.Add(cap))
            {
                AddAttack(ActionType.AllIn, shortAllIn ? "숏스택 올인" : cap == state.HeroStack.Value ? "올인" : "유효 스택 베팅", cap);
                if (shortAllIn) assumptions.Add("최소 레이즈 증액에 못 미치는 숏스택 올인은 상대의 재레이즈 권리를 다시 열지 않습니다.");
            }

            void AddAttack(ActionType action, string name, double amount)
            {
                double increment = amount - call;
                double ratio = increment / (pot + call);
                var orderedHistory = state.ActionHistory.GroupBy(h => h.ObservedAtUtc).Where(g => g.Count() == 1)
                    .Select(g => g.Single()).Where(h => h.Street <= state.Street && h.ObservedAtUtc <= state.ObservedAtUtc)
                    .DistinctBy(h => (h.SeatIndex, h.Street, h.Action, h.Amount)).ToArray();
                int raises = orderedHistory.Count(h => h.Street == state.Street && h.Action is PlayerActionType.Raise or PlayerActionType.AllIn);
                double pressure = state.LastOpponentAction switch
                {
                    PlayerActionType.Raise => .18,
                    PlayerActionType.Bet => .08,
                    _ => 0
                };
                double priorPressure = orderedHistory.Where(h => h.Street < state.Street && h.Action is PlayerActionType.Raise or PlayerActionType.AllIn)
                    .Sum(h => .04 * Math.Pow(.6, (int)state.Street - (int)h.Street));
                pressure += Math.Min(.16, raises * .04 + priorPressure) + Math.Min(.12, call / pot * .08);
                double positionEffect = state.HeroPosition switch
                { Position.BTN => .06, Position.CO => .035, Position.UTG => -.04, Position.SB => -.05, _ => 0 };
                bool wet = sim.BoardTexture.Contains("연결성 높음") || state.BoardCards.GroupBy(c => c.Suit).Any(g => g.Count() >= 3);
                double perOpponentFold = Math.Clamp(.24 + .3 * ratio / (1 + ratio) + positionEffect - pressure -
                    (spr < 1.5 ? .1 : 0) - (wet ? .04 : 0), .02, .7);
                double foldProbability = sharedBoard ? 0 : Math.Pow(perOpponentFold, opponents);
                double tightening = 1 + Math.Min(3, ratio) * .65 + pressure + (wet ? .12 : 0) + (opponents - 1) * .08;
                double calledEquity = sharedBoard ? equity : equity / (equity + (1 - equity) * tightening);
                double showdownPot = pot + amount + increment;
                double ev = foldProbability * pot + (1 - foldProbability) * (calledEquity * showdownPot - amount);
                candidates.Add(new(action, name, amount, ev, foldProbability * 100,
                    $"전원 폴드 {foldProbability:P1}, 콜 시 에퀴티 {calledEquity:P1} 가정. 상대 {opponents}명, {state.HeroPosition}, SPR {spr:F2}, {sim.BoardTexture}.")
                { CalledEquity = calledEquity * 100 });
            }
        }
        candidates = candidates.Where(c => double.IsFinite(c.ExpectedValue)).ToList();
        if (candidates.Count == 0) return Waiting("금액이 계산 가능한 범위를 벗어났습니다.", assumptions);
        var best = candidates[0];
        double tolerance = Math.Max(1e-9, pot * .002);
        foreach (var candidate in candidates.Skip(1))
            if (candidate.ExpectedValue > best.ExpectedValue + tolerance ||
                Math.Abs(candidate.ExpectedValue - best.ExpectedValue) <= tolerance && candidate.Amount < best.Amount)
                best = candidate;
        string color = best.Action switch
        { ActionType.Fold => "#E53E3E", ActionType.Check => "#718096", ActionType.Call => "#3182CE", ActionType.AllIn => "#D69E2E", _ => "#805AD5" };
        return new(best.Action, best.Name, color, Math.Round(potOdds, 2), sim.Equity,
            Math.Round(best.ExpectedValue, 2), $"현재 가정에서 {best.Name}의 추정 EV가 가장 높습니다.",
            $"{sim.HeroCurrentHand} · {sim.BoardTexture}\n{best.Reason}\n상대 범위: {sim.RangeDescription}",
            best.Amount > 0 ? $"추가 투입 {best.Amount:N2}" : "추가 투입 0")
        {
            CandidateActions = candidates.OrderByDescending(c => c.ExpectedValue).ToArray(),
            Assumptions = assumptions.Distinct().ToArray(), IsActionable = true
        };
    }

    private static double? MinimumIncrement(TableState state, IReadOnlyList<ActionObservation> history, double call)
    {
        if (call == 0) return state.BigBlind is > 0 && double.IsFinite(state.BigBlind.Value) ? state.BigBlind : null;
        if (HasAmbiguousAggression(history)) return null;
        var aggressive = history.Where(h => h.Action is PlayerActionType.Bet or PlayerActionType.Raise or PlayerActionType.AllIn &&
            h.Amount is > 0 && double.IsFinite(h.Amount.Value)).ToArray();
        if (aggressive.Length > 0)
        {
            var last = aggressive[^1];
            if (state.LastOpponentAction == PlayerActionType.Raise && last.Action != PlayerActionType.Raise) return null;
            if (state.OpponentBetAmount is > 0 && double.IsFinite(state.OpponentBetAmount.Value) &&
                Math.Abs(state.OpponentBetAmount.Value - last.Amount!.Value) > 1e-8) return null;
            if (last.Action == PlayerActionType.Bet) return last.Amount;
            double prior = aggressive.Take(aggressive.Length - 1).Select(h => h.Amount!.Value).DefaultIfEmpty(0).Max();
            if (prior > 0 && last.Amount > prior) return last.Amount - prior;
        }
        if (state.LastOpponentAction == PlayerActionType.Bet && state.OpponentBetAmount is > 0 &&
            double.IsFinite(state.OpponentBetAmount.Value)) return state.OpponentBetAmount;
        return null;
    }

    private static bool HasAmbiguousAggression(IEnumerable<ActionObservation> history) => history
        .Where(h => h.Action is PlayerActionType.Bet or PlayerActionType.Raise or PlayerActionType.AllIn)
        .GroupBy(h => h.ObservedAtUtc).Any(group => group.Count() > 1);

    private static StrategyAdvice Waiting(string reason, IEnumerable<string>? assumptions = null) =>
        new(ActionType.Wait, "확인 대기", "#718096", 0, 0, 0, reason, reason, "미확인")
        { Assumptions = (assumptions ?? Array.Empty<string>()).ToArray(), IsActionable = false };
}
