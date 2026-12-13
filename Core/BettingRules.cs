namespace PokerAssistant.Core;

/// <summary>현재 스트리트의 총베팅 이력으로 계산하는 공통 베팅 규칙입니다.</summary>
public static class BettingRules
{
    public static bool HasAmbiguousAggression(TableState state) => CurrentAggression(state)
        .GroupBy(action => action.ObservedAtUtc).Any(group => group.Count() > 1);

    /// <summary>콜에 더하여 올려야 하는 최소 증액. 순서나 직전 금액이 불명확하면 null입니다.</summary>
    public static double? MinimumRaiseIncrement(TableState state)
    {
        if (state.CallAmount == 0)
            return Positive(state.BigBlind) ? state.BigBlind : null;
        if (state.CallAmount is not > 0 || HasAmbiguousAggression(state)) return null;

        var aggressive = CurrentAggression(state).ToArray();
        if (aggressive.Length > 0)
        {
            var last = aggressive[^1];
            if (last.IsHero || !Positive(last.Amount)) return null;
            if (state.LastOpponentAction == PlayerActionType.Raise && last.Action != PlayerActionType.Raise) return null;
            if (Positive(state.OpponentBetAmount) && !Near(state.OpponentBetAmount!.Value, last.Amount!.Value)) return null;
            if (last.Action == PlayerActionType.Bet) return last.Amount;

            // 본인의 레이즈도 포함한 바로 앞 총베팅을 기준으로 합니다.
            // 이전 공격의 금액 누락은 더 오래된 금액으로 추측하지 않습니다.
            if (aggressive.Length > 1 && aggressive.All(action => Positive(action.Amount)))
            {
                double prior = aggressive[^2].Amount!.Value;
                if (aggressive.Take(aggressive.Length - 1).Any(action => action.Amount > prior)) return null;
                if (last.Amount > prior) return last.Amount - prior;
            }
            return null;
        }
        return state.LastOpponentAction == PlayerActionType.Bet && Positive(state.OpponentBetAmount)
            ? state.OpponentBetAmount : null;
    }

    private static IOrderedEnumerable<ActionObservation> CurrentAggression(TableState state) => state.ActionHistory
        .Where(action => action.Street == state.Street && action.ObservedAtUtc <= state.ObservedAtUtc &&
            action.Action is PlayerActionType.Bet or PlayerActionType.Raise or PlayerActionType.AllIn)
        .OrderBy(action => action.ObservedAtUtc);

    private static bool Positive(double? value) => value.HasValue && double.IsFinite(value.Value) && value > 0;
    private static bool Near(double first, double second) =>
        Math.Abs(first - second) <= Math.Max(1e-8, Math.Max(Math.Abs(first), Math.Abs(second)) * 1e-8);
}
