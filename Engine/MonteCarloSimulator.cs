using PokerAssistant.Core;

namespace PokerAssistant.Engine;

public record SimulationResult(double WinRate, double TieRate, double LossRate, double Equity,
    int Outs, string HeroCurrentHand, string BoardTexture, int TotalSimulations)
{
    public bool IsValid { get; init; } = true;
    public IReadOnlyList<string> ValidationErrors { get; init; } = Array.Empty<string>();
    public string RangeDescription { get; init; } = "균등 무작위 범위";
    public IReadOnlyList<string> Assumptions { get; init; } = Array.Empty<string>();
    public double EquityStandardError { get; init; }
}

public static class MonteCarloSimulator
{
    public static SimulationResult Run(IReadOnlyList<Card> heroCards, IReadOnlyList<Card> boardCards,
        int opponentCount = 1, int simulations = 5000, int? seed = null, CancellationToken cancellationToken = default) =>
        RunInternal(new TableState { HeroCards = heroCards, BoardCards = boardCards, OpponentCount = opponentCount },
            simulations, seed, null, false, cancellationToken);

    public static SimulationResult Run(TableState state, int simulations = 5000, int? seed = null,
        IReadOnlyList<OpponentRange>? opponentRanges = null, CancellationToken cancellationToken = default) =>
        RunInternal(state, simulations, seed, opponentRanges, true, cancellationToken);

    private static SimulationResult RunInternal(TableState state, int simulations, int? seed,
        IReadOnlyList<OpponentRange>? suppliedRanges, bool estimateRanges, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (state == null || state.HeroCards == null || state.BoardCards == null)
            return Invalid("카드 상태가 없습니다.");
        var errors = state.Validate(false).ToList();
        if (state.OpponentCount is null or < 1 or > 9) errors.Add("상대 수는 1~9명이어야 합니다.");
        if (simulations is < 1 or > 1_000_000) errors.Add("시뮬레이션 수는 1~1,000,000이어야 합니다.");
        if (errors.Count > 0) return Invalid(errors.ToArray());
        int opponentCount = state.OpponentCount!.Value;
        int confirmedActive = state.Opponents.Count(o => !o.IsHero && o.IsActive == true && o.Action != PlayerActionType.Fold);
        if (confirmedActive > opponentCount)
            return Invalid($"확인된 활성 상대 {confirmedActive}명이 입력/인식된 상대 수 {opponentCount}명보다 많습니다. 컨텍스트를 확인하세요.");
        var hero = state.HeroCards.ToArray();
        var board = state.BoardCards.ToArray();
        var known = hero.Concat(board).ToHashSet();
        if (52 - known.Count < 5 - board.Length + 2 * opponentCount)
            return Invalid("상대 및 보드를 구성할 카드가 부족합니다.");
        var snapshot = state with { HeroCards = hero, BoardCards = board };
        var ranges = suppliedRanges ?? (estimateRanges ? OpponentRangeEstimator.Estimate(snapshot) : UniformRanges(known, opponentCount));
        if (ranges.Count != opponentCount) return Invalid("상대 수와 범위 수가 다릅니다.");
        var samplers = new List<RangeSampler>();
        foreach (var range in ranges)
        {
            if (range == null || range.Combos == null) return Invalid("유효하지 않은 상대 범위입니다.");
            if (range.Combos.Any(c => !ValidCard(c.First) || !ValidCard(c.Second) || c.First == c.Second ||
                !double.IsFinite(c.Weight) || c.Weight <= 0))
                return Invalid($"{range.Name}: 조합 및 가중치가 유효하지 않습니다.");
            var legal = range.Combos.Where(c => !known.Contains(c.First) && !known.Contains(c.Second)).ToArray();
            if (legal.Length == 0) return Invalid($"{range.Name}: 알려진 카드와 겹치지 않는 조합이 없습니다.");
            samplers.Add(new RangeSampler(legal));
        }
        if (samplers.SelectMany(s => s.Combos.SelectMany(c => new[] { c.First, c.Second })).Distinct().Count() < opponentCount * 2)
            return Invalid("상대 범위끼리 카드가 겹쳐 유효한 배분을 만들 수 없습니다.");
        bool uniformFullDeck = samplers.All(s => s.IsUniformFullDeck(52 - known.Count));
        var unseen = Deck.FullDeck.Where(c => !known.Contains(c)).ToArray();

        int wins = 0, ties = 0, losses = 0, failed = 0;
        double shareSum = 0, shareSquaredSum = 0;
        int actualSeed = seed ?? Random.Shared.Next();
        int workers = Math.Min(Math.Max(1, Environment.ProcessorCount), simulations);
        object sync = new();
        Parallel.For(0, workers, new ParallelOptions { CancellationToken = cancellationToken }, worker =>
        {
            int localWins = 0, localTies = 0, localLosses = 0, localFailed = 0;
            double localShare = 0, localSquared = 0;
            int start = (int)((long)worker * simulations / workers);
            int end = (int)((long)(worker + 1) * simulations / workers);
            var opponentHands = new WeightedHoleCards[opponentCount];
            for (int i = start; i < end; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rng = new Random(unchecked((int)((uint)actualSeed + 0x9E3779B9u * (uint)(i + 1))));
                var used = new HashSet<Card>(known);
                bool allocated = false;
                if (uniformFullDeck)
                {
                    var shuffled = (Card[])unseen.Clone();
                    for (int p = 0; p < opponentCount * 2; p++)
                    {
                        int pick = rng.Next(p, shuffled.Length);
                        (shuffled[p], shuffled[pick]) = (shuffled[pick], shuffled[p]);
                    }
                    for (int p = 0; p < opponentCount; p++)
                    {
                        opponentHands[p] = new(shuffled[p * 2], shuffled[p * 2 + 1]);
                        used.Add(shuffled[p * 2]); used.Add(shuffled[p * 2 + 1]);
                    }
                    allocated = true;
                }
                // 독립 가중 범위를 함께 뽑고 충돌 시 전체 재시도하여 순차 배분 편향을 피합니다.
                for (int attempt = 0; attempt < 2000 && !allocated; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    used.Clear(); used.UnionWith(known);
                    allocated = true;
                    for (int opponent = 0; opponent < opponentCount; opponent++)
                    {
                        var pair = samplers[opponent].Sample(rng);
                        if (!used.Add(pair.First) || !used.Add(pair.Second)) { allocated = false; break; }
                        opponentHands[opponent] = pair;
                    }
                }
                if (!allocated) { localFailed++; continue; }
                var available = Deck.FullDeck.Where(c => !used.Contains(c)).ToArray();
                var completedBoard = new Card[5];
                Array.Copy(board, completedBoard, board.Length);
                for (int b = board.Length; b < 5; b++)
                {
                    int next = b - board.Length;
                    int pick = rng.Next(next, available.Length);
                    (available[next], available[pick]) = (available[pick], available[next]);
                    completedBoard[b] = available[next];
                }
                var full = new Card[7];
                Array.Copy(completedBoard, 0, full, 2, 5);
                full[0] = hero[0]; full[1] = hero[1];
                int heroScore = HandEvaluator.Evaluate(full).Score;
                int tiedOpponents = 0;
                bool lost = false;
                foreach (var pair in opponentHands)
                {
                    full[0] = pair.First; full[1] = pair.Second;
                    int opponentScore = HandEvaluator.Evaluate(full).Score;
                    if (opponentScore > heroScore) { lost = true; break; }
                    if (opponentScore == heroScore) tiedOpponents++;
                }
                double share = lost ? 0 : 1.0 / (tiedOpponents + 1);
                if (lost) localLosses++;
                else if (tiedOpponents > 0) localTies++;
                else localWins++;
                localShare += share;
                localSquared += share * share;
            }
            lock (sync)
            {
                wins += localWins; ties += localTies; losses += localLosses; failed += localFailed;
                shareSum += localShare; shareSquaredSum += localSquared;
            }
        });
        int total = wins + ties + losses;
        if (failed > 0 || total != simulations)
            return Invalid($"상대 범위의 카드 충돌로 {failed}회의 배분이 실패했습니다. 범위를 넓혀 주세요.");
        double mean = shareSum / total;
        return new SimulationResult(Math.Round(wins * 100.0 / total, 2), Math.Round(ties * 100.0 / total, 2),
            Math.Round(losses * 100.0 / total, 2), Math.Round(mean * 100, 2), CalculateOuts(hero, board),
            HandEvaluator.Evaluate(hero.Concat(board).ToArray()).Description, AnalyzeBoardTexture(board), total)
        {
            RangeDescription = string.Join(" / ", ranges.Select(r => r.Name)),
            EquityStandardError = Math.Sqrt(Math.Max(0, shareSquaredSum / total - mean * mean) / total) * 100,
            Assumptions = new[]
            {
                suppliedRanges != null ? "사용자가 지정한 가중 카드 범위를 사용했습니다." : estimateRanges
                    ? "관측 액션과 시간 순서가 확정된 이전 스트리트 이력을 감쇠 누적한 휴리스틱 범위입니다. 동시 관측 이력의 순서는 추측하지 않으며 실제 상대 범위를 보장하지 않습니다."
                    : "모든 상대가 남은 두 장을 균등하게 보유한다고 가정했습니다.",
                "에퀴티는 현재 범위와 공통 팟의 쇼다운 지분입니다. 레이크·사이드팟·향후 베팅은 포함하지 않습니다.",
                "아웃은 다음 한 장으로 내 카드가 기여하는 셋 또는 스트레이트 이상을 만드는 잠재 카드 수이며 승리를 보장하지 않습니다.",
                suppliedRanges != null ? "지정한 범위의 순서를 상대 슬롯 순서로 사용했습니다." : !estimateRanges
                    ? "기존 카드 목록 호출에서 지정한 상대 수를 사용했습니다. 좌석별 관측은 없습니다."
                    : state.Opponents.Count == 0 && state.LastOpponentAction != PlayerActionType.Unknown
                        ? "좌석 관측 없는 수동 상황에서는 마지막 단일 액션을 익명 상대 1명에게 적용하며 나머지는 균등 범위입니다."
                        : $"확인된 활성 좌석 {confirmedActive}명을 우선 보존했습니다. 나머지 {opponentCount - confirmedActive}명은 상대 수 입력/ROI에 따른 익명 균등 범위이며 특정 미확인 좌석과 연결하지 않습니다."
            }
        };
    }

    public static int CalculateOuts(IReadOnlyList<Card> heroCards, IReadOnlyList<Card> boardCards)
    {
        if (heroCards == null || boardCards == null || heroCards.Count != 2 || boardCards.Count is not (3 or 4)) return 0;
        var state = new TableState { HeroCards = heroCards, BoardCards = boardCards };
        if (state.Validate(false).Length > 0) return 0;
        var known = heroCards.Concat(boardCards).ToHashSet();
        var current = HandEvaluator.Evaluate(known.ToArray());
        int outs = 0;
        foreach (var candidate in Deck.FullDeck.Where(c => !known.Contains(c)))
        {
            var nextBoard = boardCards.Append(candidate).ToArray();
            var improved = HandEvaluator.Evaluate(heroCards.Concat(nextBoard).ToArray());
            if (improved.HandType <= current.HandType) continue;
            bool completesDraw = improved.HandType >= HandType.Straight ||
                improved.HandType == HandType.ThreeOfAKind && heroCards.Any(c => c.Rank == candidate.Rank);
            if (!completesDraw) continue;
            if (nextBoard.Length == 5 && improved.Score <= HandEvaluator.Evaluate(nextBoard).Score) continue;
            outs++;
        }
        return outs;
    }

    public static string AnalyzeBoardTexture(IReadOnlyList<Card> board)
    {
        if (board.Count < 3) return "프리플랍 (Preflop)";
        var labels = new List<string>();
        int suitCount = board.GroupBy(c => c.Suit).Max(g => g.Count());
        if (board.GroupBy(c => c.Rank).Any(g => g.Count() >= 2)) labels.Add("페어 보드");
        labels.Add(suitCount == board.Count ? "모노톤" : suitCount >= 3 ? "3장 이상 같은 무늬" : suitCount == 2 ? "투 톤" : "레인보우");
        var ranks = board.Select(c => (int)c.Rank).ToHashSet();
        if (ranks.Contains(14)) ranks.Add(1);
        bool connected = Enumerable.Range(1, 10).Any(start => ranks.Count(r => r >= start && r < start + 5) >= 3);
        labels.Add(connected ? "연결성 높음" : "연결성 낮음");
        return string.Join(" · ", labels);
    }

    private static SimulationResult Invalid(params string[] errors) => new(0, 0, 0, 0, 0, "계산 대기", "미확인", 0)
    { IsValid = false, ValidationErrors = errors, RangeDescription = "계산되지 않음" };

    private static bool ValidCard(Card card) => (int)card.Rank is >= 2 and <= 14 && (int)card.Suit is >= 0 and <= 3;

    private static IReadOnlyList<OpponentRange> UniformRanges(HashSet<Card> known, int count)
    {
        var cards = Deck.FullDeck.Where(c => !known.Contains(c)).ToArray();
        var combos = new List<WeightedHoleCards>();
        for (int i = 0; i < cards.Length; i++) for (int j = i + 1; j < cards.Length; j++) combos.Add(new(cards[i], cards[j]));
        return Enumerable.Range(1, count).Select(i => new OpponentRange($"상대 {i}: 균등 무작위 범위", combos)).ToArray();
    }

    private sealed class RangeSampler
    {
        public WeightedHoleCards[] Combos { get; }
        private readonly double[] _cumulative;
        public RangeSampler(WeightedHoleCards[] combos)
        {
            Combos = combos;
            _cumulative = new double[combos.Length];
            double maximum = combos.Max(c => c.Weight), sum = 0;
            for (int i = 0; i < combos.Length; i++) { sum += combos[i].Weight / maximum; _cumulative[i] = sum; }
        }
        public WeightedHoleCards Sample(Random random)
        {
            double value = random.NextDouble() * _cumulative[^1];
            int index = Array.BinarySearch(_cumulative, value);
            if (index < 0) index = ~index;
            return Combos[Math.Min(index, Combos.Length - 1)];
        }
        public bool IsUniformFullDeck(int cardCount)
        {
            if (Combos.Length != cardCount * (cardCount - 1) / 2 || Combos.Any(c => c.Weight != Combos[0].Weight)) return false;
            int Id(Card card) => ((int)card.Rank - 2) * 4 + (int)card.Suit;
            return Combos.Select(c => Math.Min(Id(c.First), Id(c.Second)) * 52 + Math.Max(Id(c.First), Id(c.Second))).Distinct().Count() == Combos.Length;
        }
    }
}
