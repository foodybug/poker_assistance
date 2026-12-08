using Microsoft.ML.Data;
using PokerAssistant.Core;
using PokerAssistant.Engine;

namespace PokerAssistant.Agent;

/// <summary>의사결정 전 정보만 사용하는 특징. 카드 순서와 전체 무늬 이름 치환에 불변입니다.</summary>
public sealed class DecisionFeatures
{
    public const int SchemaVersion = 1;
    public const int FeatureCount = 61;
    public const string SchemaId = "poker-before-61-v1";

    [VectorType(FeatureCount)]
    public float[] Features { get; set; } = new float[FeatureCount];
    public string Label { get; set; } = "";

    public static bool TryCreate(TableState state, out DecisionFeatures row, out string reason)
    {
        row = new();
        if (!ValidState(state, out reason)) return false;
        try
        {
            var vector = new List<double>(FeatureCount);
            var hero = state.HeroCards.OrderByDescending(c => c.Rank).ToArray();
            var board = state.BoardCards;
            int high = (int)hero[0].Rank, low = (int)hero[1].Rank;
            vector.AddRange(new double[] { (int)state.Street / 3.0, high / 14.0, low / 14.0,
                high == low ? 1 : 0, hero[0].Suit == hero[1].Suit ? 1 : 0, (high - low) / 12.0 });
            for (int rank = 2; rank <= 14; rank++) vector.Add(board.Count(c => (int)c.Rank == rank) / 4.0);
            vector.AddRange(board.GroupBy(c => c.Suit).Select(g => g.Count() / 5.0).OrderByDescending(v => v)
                .Concat(Enumerable.Repeat(0.0, 4)).Take(4));
            vector.AddRange(hero.Select(c => board.Count(b => b.Suit == c.Suit) / 5.0).OrderByDescending(v => v));
            var all = hero.Concat(board).ToArray();
            vector.Add(all.GroupBy(c => c.Suit).Max(g => g.Count()) / 7.0);
            vector.Add(board.GroupBy(c => c.Rank).Any(g => g.Count() >= 2) ? 1 : 0);
            vector.Add(board.GroupBy(c => c.Rank).Any(g => g.Count() >= 3) ? 1 : 0);
            var ranks = board.Select(c => (int)c.Rank).ToHashSet();
            if (ranks.Contains(14)) ranks.Add(1);
            vector.Add(Enumerable.Range(1, 10).Max(start => ranks.Count(r => r >= start && r < start + 5)) / 5.0);
            vector.Add(board.Count == 0 ? 0 : board.Max(c => (int)c.Rank) / 14.0);
            var hand = HandEvaluator.Evaluate(all);
            vector.Add((int)hand.HandType / 9.0);
            vector.Add(board.Count == 5 && hand.Score > HandEvaluator.Evaluate(board).Score ? 1 : 0);
            for (int position = 0; position < 6; position++) vector.Add((int)state.HeroPosition!.Value == position ? 1 : 0);
            vector.Add(state.OpponentCount!.Value / 9.0);
            for (int action = 0; action < 7; action++) vector.Add((int)state.LastOpponentAction == action ? 1 : 0);
            double pot = state.PotSize!.Value, call = state.CallAmount!.Value;
            vector.Add(call / (pot + call));
            vector.Add(state.HeroStack.HasValue ? LogRatio(state.HeroStack.Value, pot) : 0);
            vector.Add(state.HeroStack.HasValue ? 1 : 0);
            vector.Add(state.EffectiveStack.HasValue ? LogRatio(state.EffectiveStack.Value, pot) : 0);
            vector.Add(state.EffectiveStack.HasValue ? 1 : 0);
            vector.Add(state.BigBlind.HasValue ? LogRatio(pot, state.BigBlind.Value) : 0);
            vector.Add(state.BigBlind.HasValue ? 1 : 0);
            vector.Add(state.BigBlind.HasValue ? LogRatio(call, state.BigBlind.Value) : 0);
            vector.Add(state.OpponentBetAmount.HasValue ? LogRatio(state.OpponentBetAmount.Value, pot) : 0);
            vector.Add(state.OpponentBetAmount.HasValue ? 1 : 0);
            vector.Add(state.HeroCommittedBet.HasValue ? LogRatio(state.HeroCommittedBet.Value, pot) : 0);
            vector.Add(state.HeroCommittedBet.HasValue ? 1 : 0);
            var history = state.ActionHistory.Where(h => h.ObservedAtUtc <= state.ObservedAtUtc && h.Street <= state.Street)
                .GroupBy(h => h.ObservedAtUtc).Where(g => g.Count() == 1).Select(g => g.Single())
                .DistinctBy(h => (h.SeatIndex, h.Street, h.Action, h.Amount)).ToArray();
            vector.Add(Math.Min(8, history.Count(h => h.Street == state.Street && h.Action is PlayerActionType.Bet or PlayerActionType.Raise or PlayerActionType.AllIn)) / 8.0);
            vector.Add(Math.Min(8, history.Where(h => h.Street < state.Street && h.Action is PlayerActionType.Raise or PlayerActionType.AllIn)
                .Sum(h => Math.Pow(.6, (int)state.Street - (int)h.Street))) / 8.0);
            vector.Add(HasActiveAllIn(state) ? 1 : 0);
            if (vector.Count != FeatureCount || vector.Any(v => !double.IsFinite(v) || Math.Abs(v) > float.MaxValue))
            { reason = "특징 값이 유효한 수치 범위를 벗어났습니다."; return false; }
            row.Features = vector.Select(v => (float)v).ToArray();
            reason = "";
            return true;
        }
        catch (ArgumentException exception) { reason = exception.Message; return false; }
        catch (InvalidOperationException exception) { reason = exception.Message; return false; }
    }

    /// <summary>추가 투입액 기준의 합법성 검사. 미확인 금액을 임의로 채우거나 금액을 자동 보정하지 않습니다.</summary>
    public static bool TryValidateAction(TableState state, PlayerActionType action, double? amount, out string reason)
    {
        if (!ValidState(state, out reason)) return false;
        if (!Enum.IsDefined(action) || action == PlayerActionType.Unknown) { reason = "행동을 확인하지 못했습니다."; return false; }
        if (amount.HasValue && (!double.IsFinite(amount.Value) || amount.Value < 0)) { reason = "추가 투입 금액이 유효하지 않습니다."; return false; }
        double call = state.CallAmount!.Value;
        bool allIn = HasActiveAllIn(state);
        if (allIn && state.OpponentCount > 1) { reason = "다자 올인의 사이드팟 정보가 없어 실행을 보류합니다."; return false; }
        if (action == PlayerActionType.Check)
        {
            if (call != 0 || amount is > 0) { reason = "콜 금액이 남아 있으면 체크할 수 없습니다."; return false; }
            reason = ""; return true;
        }
        if (action == PlayerActionType.Fold)
        {
            if (amount is > 0) { reason = "폴드는 추가 투입 비용이 0이어야 합니다."; return false; }
            reason = ""; return true;
        }
        if (!state.HeroStack.HasValue) { reason = "내 남은 스택을 확인해야 합니다."; return false; }
        double stack = state.HeroStack.Value;
        if (call > stack) { reason = "스택보다 큰 콜의 부분 올인/사이드팟은 지원하지 않습니다."; return false; }
        if (state.EffectiveStack.HasValue && call > state.EffectiveStack.Value)
        { reason = "콜 금액이 확인된 공통 유효 한도보다 큽니다."; return false; }
        if (action == PlayerActionType.Call)
        {
            if (call <= 0 || amount.HasValue && !Near(amount.Value, call)) { reason = "콜은 현재 콜 금액과 일치해야 합니다."; return false; }
            reason = ""; return true;
        }
        if (!amount.HasValue || amount <= 0 || amount > stack + Tolerance(stack))
        { reason = "베팅 추가 투입액이 없거나 남은 스택을 초과합니다."; return false; }
        if (action == PlayerActionType.AllIn && !Near(amount.Value, stack))
        { reason = "올인 추가 투입액은 내 남은 스택과 일치해야 합니다."; return false; }
        if (action == PlayerActionType.AllIn && Near(amount.Value, call)) { reason = ""; return true; }
        if (allIn) { reason = "이미 올인한 상대에게 추가 공격을 실행하지 않습니다."; return false; }
        if (!state.EffectiveStack.HasValue || amount > state.EffectiveStack.Value + Tolerance(state.EffectiveStack.Value))
        { reason = "공통 유효 한도를 확인하지 못했거나 추가 투입액이 한도를 초과합니다."; return false; }
        if (action == PlayerActionType.Bet && call > 0 || action == PlayerActionType.Raise && call == 0)
        { reason = "현재 콜 금액과 베팅/레이즈 행동이 일치하지 않습니다."; return false; }
        var minimum = MinimumIncrement(state);
        if (!minimum.HasValue) { reason = "최소 베팅/레이즈 증액이 미확인입니다."; return false; }
        double increment = amount.Value - call;
        bool shortAllIn = action == PlayerActionType.AllIn && amount.Value > call && Near(amount.Value, stack);
        if (increment <= 0 || increment + Tolerance(minimum.Value) < minimum.Value && !shortAllIn)
        { reason = "최소 베팅/레이즈 증액에 미치지 못합니다."; return false; }
        reason = "";
        return true;
    }

    internal static bool SameContext(float[] first, float[] second) =>
        first.Length == FeatureCount && second.Length == FeatureCount && first[0] == second[0] &&
        Enumerable.Range(32, 6).All(i => first[i] == second[i]) &&
        Math.Abs(first[38] - second[38]) <= 1.01 / 9 &&
        Enumerable.Range(39, 7).All(i => first[i] == second[i]) &&
        new[] { 48, 50, 52, 55, 57, 60 }.All(i => first[i] == second[i]);

    internal static double Similarity(float[] first, float[] second)
    {
        double sum = 0;
        for (int i = 0; i < FeatureCount; i++) sum += Math.Pow(first[i] - second[i], 2);
        return Math.Exp(-6 * Math.Sqrt(sum / FeatureCount));
    }

    internal static bool OutsideContext(float[] query, IReadOnlyList<float[]> examples)
    {
        foreach (int i in new[] { 46, 47, 49, 51, 53, 54, 56 })
        {
            double min = examples.Min(e => e[i]), max = examples.Max(e => e[i]);
            double margin = .025 + Math.Max(.04, max - min) * .2;
            if (query[i] < min - margin || query[i] > max + margin) return true;
        }
        return false;
    }

    private static bool ValidState(TableState state, out string reason)
    {
        if (state == null || state.HeroCards == null || state.BoardCards == null || state.Opponents == null || state.ActionHistory == null)
        { reason = "의사결정 전 테이블 정보가 없습니다."; return false; }
        if (state.Opponents.Any(p => p == null) || state.ActionHistory.Any(h => h == null))
        { reason = "좌석/액션 이력에 유효하지 않은 관측이 있습니다."; return false; }
        var errors = state.Validate().ToList();
        if (!state.IsStable || !state.IsHeroTurn) errors.Add("안정된 내 차례의 상태가 필요합니다.");
        if (state.HeroPosition.HasValue && !Enum.IsDefined(state.HeroPosition.Value) || !Enum.IsDefined(state.LastOpponentAction)) errors.Add("포지션/상대 액션이 유효하지 않습니다.");
        if (state.BigBlind.HasValue && (!double.IsFinite(state.BigBlind.Value) || state.BigBlind <= 0)) errors.Add("빅블라인드가 유효하지 않습니다.");
        if (state.OpponentBetAmount.HasValue && (!double.IsFinite(state.OpponentBetAmount.Value) || state.OpponentBetAmount < 0)) errors.Add("상대 베팅이 유효하지 않습니다.");
        if (state.HeroCommittedBet.HasValue && (!double.IsFinite(state.HeroCommittedBet.Value) || state.HeroCommittedBet < 0)) errors.Add("내 현재 총베팅이 유효하지 않습니다.");
        if (state.Opponents.Count(p => !p.IsHero && p.IsActive == true && p.Action != PlayerActionType.Fold) > state.OpponentCount)
            errors.Add("확정 활성 상대 수가 입력된 상대 수보다 많습니다.");
        if (state.PotSize.HasValue && state.CallAmount.HasValue && !double.IsFinite(state.PotSize.Value + state.CallAmount.Value)) errors.Add("팟과 콜 금액의 범위를 확인하세요.");
        reason = string.Join(" ", errors.Distinct());
        return errors.Count == 0;
    }

    private static double? MinimumIncrement(TableState state)
    {
        if (state.CallAmount == 0) return state.BigBlind;
        var history = state.ActionHistory.Where(h => h.Street == state.Street && h.ObservedAtUtc <= state.ObservedAtUtc &&
            h.Action is PlayerActionType.Bet or PlayerActionType.Raise or PlayerActionType.AllIn).OrderBy(h => h.ObservedAtUtc).ToArray();
        if (history.GroupBy(h => h.ObservedAtUtc).Any(g => g.Count() > 1)) return null;
        var aggressive = history.Where(h => h.Amount is > 0 && double.IsFinite(h.Amount.Value)).ToArray();
        if (aggressive.Length > 0)
        {
            var last = aggressive[^1];
            if (state.LastOpponentAction == PlayerActionType.Raise && last.Action != PlayerActionType.Raise) return null;
            if (state.OpponentBetAmount is > 0 && !Near(state.OpponentBetAmount.Value, last.Amount!.Value)) return null;
            if (last.Action == PlayerActionType.Bet) return last.Amount;
            double prior = aggressive.Take(aggressive.Length - 1).Select(h => h.Amount!.Value).DefaultIfEmpty(0).Max();
            if (prior > 0 && last.Amount > prior) return last.Amount - prior;
        }
        return state.LastOpponentAction == PlayerActionType.Bet && state.OpponentBetAmount is > 0 ? state.OpponentBetAmount : null;
    }

    private static bool HasActiveAllIn(TableState state)
    {
        var excluded = state.Opponents.Where(o => o.IsHero || o.IsActive == false || o.Action == PlayerActionType.Fold).Select(o => o.SeatIndex).ToHashSet();
        return state.LastOpponentAction == PlayerActionType.AllIn || state.Opponents.Any(o => !excluded.Contains(o.SeatIndex) && o.Action == PlayerActionType.AllIn) ||
            state.ActionHistory.Any(h => h.Action == PlayerActionType.AllIn && h.ObservedAtUtc <= state.ObservedAtUtc && !excluded.Contains(h.SeatIndex));
    }

    private static double LogRatio(double numerator, double denominator)
    {
        double ratio = numerator / denominator;
        if (!double.IsFinite(ratio) || ratio < 0) throw new ArgumentException("금액 비율을 계산할 수 없습니다.");
        return (ratio > 1e10 ? Math.Log(ratio) : Math.Log(1 + ratio)) / Math.Log(21);
    }
    private static double Tolerance(double value) => Math.Max(1e-9, Math.Abs(value) * 1e-8);
    private static bool Near(double first, double second) => Math.Abs(first - second) <= Tolerance(Math.Max(Math.Abs(first), Math.Abs(second)));
}
