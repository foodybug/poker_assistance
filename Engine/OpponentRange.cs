using PokerAssistant.Core;

namespace PokerAssistant.Engine;

/// <summary>실제 카드 조합과 상대적 가중치. 가중치는 관측 빈도나 GTO 확률을 의미하지 않습니다.</summary>
public readonly record struct WeightedHoleCards(Card First, Card Second, double Weight = 1);

public sealed record OpponentRange(string Name, IReadOnlyList<WeightedHoleCards> Combos);

/// <summary>액션을 이용한 휴리스틱 범위. 학습/보정된 상대 모델이 아닙니다.</summary>
public static class OpponentRangeEstimator
{
    public static IReadOnlyList<OpponentRange> Estimate(TableState state)
    {
        int count = state.OpponentCount ?? 0;
        if (count is < 1 or > 9) return Array.Empty<OpponentRange>();
        var excluded = state.HeroCards.Concat(state.BoardCards).ToHashSet();
        var cards = Deck.FullDeck.Where(c => !excluded.Contains(c)).ToArray();
        var observations = state.Opponents.Where(o => !o.IsHero && o.IsActive == true && o.Action != PlayerActionType.Fold)
            .OrderBy(o => o.SeatIndex).ToArray();
        if (observations.Length > count) return Array.Empty<OpponentRange>();
        // 같은 프레임에서 여러 액션을 처음 본 경우에는 좌석 순서가 행동 순서가 아닙니다.
        var orderedHistory = state.ActionHistory.GroupBy(h => h.ObservedAtUtc).Where(g => g.Count() == 1)
            .Select(g => g.Single()).Where(h => !h.IsHero && h.ObservedAtUtc <= state.ObservedAtUtc && h.Street <= state.Street)
            .OrderBy(h => h.ObservedAtUtc).ToArray();
        var ranges = new List<OpponentRange>();
        for (int opponent = 0; opponent < count; opponent++)
        {
            var observation = opponent < observations.Length ? observations[opponent] : null;
            // 활성 여부 미확인 좌석에 상대 수 ROI의 익명 슬롯을 임의로 연결하지 않습니다.
            // 좌석 관측 자체가 없는 수동 상황에서만 마지막 단일 액션을 익명 상대 1명에게 적용합니다.
            var action = observation?.Action ?? (state.Opponents.Count == 0 && opponent == 0 ? state.LastOpponentAction : PlayerActionType.Unknown);
            var evidence = observation == null ? Array.Empty<ActionObservation>() : orderedHistory
                .Where(h => h.SeatIndex == observation.SeatIndex && h.Action is not (PlayerActionType.Unknown or PlayerActionType.Fold))
                .DistinctBy(h => (h.Street, h.Action, h.Amount)).ToArray();
            int raises = evidence.Count(h => h.Street == state.Street && h.Action is PlayerActionType.Raise or PlayerActionType.AllIn);
            // 현재 표식이 사라져도 확정된 과거 범위는 유지하되, 과거 Raise를 현재 액션으로 표시하지 않습니다.
            var lastEvidence = evidence.LastOrDefault();
            var prior = evidence.Where(h => !(h == lastEvidence && h.Street == state.Street && h.Action == action))
                .GroupBy(h => h.Street).SelectMany(g => g.TakeLast(3)).ToArray();
            var combos = new List<WeightedHoleCards>();
            for (int i = 0; i < cards.Length; i++)
            for (int j = i + 1; j < cards.Length; j++)
            {
                double strength = Strength(cards[i], cards[j], state.BoardCards);
                double weight = ActionWeight(action, strength, raises);
                foreach (var fact in prior)
                {
                    int boardCount = fact.Street switch { GameStreet.Flop => 3, GameStreet.Turn => 4, GameStreet.River => 5, _ => 0 };
                    if (boardCount > state.BoardCards.Count) continue;
                    double strengthThen = Strength(cards[i], cards[j], state.BoardCards.Take(boardCount).ToArray());
                    double decay = .75 * Math.Pow(.6, (int)state.Street - (int)fact.Street);
                    weight *= Math.Pow(ActionWeight(fact.Action, strengthThen, 0), decay);
                }
                combos.Add(new(cards[i], cards[j], weight));
            }
            string label = action == PlayerActionType.Unknown ? prior.Length == 0 ? "현재 액션 미확인 · 균등 무작위 범위" : "현재 액션 미확인" : $"관측 {action} 표식";
            label += prior.Length == 0 ? "" : $" · 확정 이력 {string.Join(", ", prior.Select(h => $"{h.Street} {h.Action}"))} 감쇠 반영";
            if (action != PlayerActionType.Unknown || prior.Length > 0) label += "(범위 추정)";
            string source = observation != null ? $"좌석 {observation.SeatIndex}" : "좌석 미확정 · 익명 상대";
            ranges.Add(new OpponentRange($"상대 {opponent + 1} ({source}): {label}", combos));
        }
        return ranges;
    }

    private static double ActionWeight(PlayerActionType action, double strength, int raises) => action switch
    {
        PlayerActionType.AllIn => .005 + 12 * Math.Pow(strength, 7),
        PlayerActionType.Raise => .03 + 8 * Math.Pow(strength, 4 + Math.Min(raises, 2)),
        PlayerActionType.Bet => .2 + 3 * Math.Pow(strength, 2),
        PlayerActionType.Call => .4 + 1.5 * strength,
        PlayerActionType.Check => 1.2 - .4 * strength,
        _ => 1
    };

    private static double Strength(Card first, Card second, IReadOnlyList<Card> board)
    {
        int high = Math.Max((int)first.Rank, (int)second.Rank);
        int low = Math.Min((int)first.Rank, (int)second.Rank);
        if (board.Count == 0)
        {
            if (high == low) return .5 + high / 28.0;
            return Math.Clamp(high / 14.0 * .4 + low / 14.0 * .25 +
                (first.Suit == second.Suit ? .08 : 0) + (high - low <= 2 ? .08 : 0), .05, .95);
        }
        var all = new[] { first, second }.Concat(board).ToArray();
        var score = HandEvaluator.Evaluate(all);
        double value = score.HandType switch
        {
            HandType.HighCard => .12 + high / 14.0 * .08,
            HandType.OnePair => .35,
            HandType.TwoPair => .55,
            HandType.ThreeOfAKind => .68,
            HandType.Straight => .78,
            HandType.Flush => .87,
            HandType.FullHouse => .94,
            _ => .99
        };
        if (score.HandType == HandType.OnePair && new[] { first, second }.Any(c => board.Any(b => b.Rank == c.Rank)))
            value += high >= board.Max(c => (int)c.Rank) ? .17 : .05;
        if (board.Count < 5 && all.GroupBy(c => c.Suit).Any(g => g.Count() == 4)) value += .12;
        return Math.Clamp(value, .02, 1);
    }
}
