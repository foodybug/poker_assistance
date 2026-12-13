using PokerAssistant.Core;

namespace PokerAssistant.Engine;

public record CardEquityScenario(int OpponentCount, bool IsOpponentCountAssumed, string Label,
    SimulationResult Simulation);

/// <summary>화면 표시용 카드 관측 결과입니다. 실행 요청이나 행동 추천으로 변환하지 않습니다.</summary>
public record CardAnalysisResult
{
    public bool IsPresentationOnly => true;
    public bool HasHeroAnalysis { get; init; }
    public bool HasBoardAnalysis { get; init; }
    public bool IsObservationConfirmed { get; init; }
    public string Status { get; init; } = "카드 관측 대기";
    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();
    public string HeroHandDescription { get; init; } = "";
    public string BoardHandDescription { get; init; } = "";
    public string BoardTexture { get; init; } = "";
    public int? Outs { get; init; }
    // 상대 수 미확정일 때 한 값을 실제 에퀴티로 오해하지 않도록 시나리오 목록만 제공합니다.
    public IReadOnlyList<CardEquityScenario> EquityScenarios { get; init; } = Array.Empty<CardEquityScenario>();
    public IReadOnlyList<string> Assumptions { get; init; } = Array.Empty<string>();
}

/// <summary>돈·포지션·턴 정보 없이 가능한 관측 분석. 실제 행동 실행의 검증 경로와 분리합니다.</summary>
public static class CardAnalysisService
{
    public static CardAnalysisResult Analyze(TableState state, int simulations = 1500, int? seed = null,
        DateTime? utcNow = null, CancellationToken cancellationToken = default, bool includeEquity = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (state == null || state.HeroCards == null || state.BoardCards == null)
            return Invalid("카드 관측 목록을 확인할 수 없습니다.");

        var hero = state.HeroCards.ToArray();
        var board = state.BoardCards.ToArray();
        var known = hero.Concat(board).ToArray();
        if (known.Any(card => (int)card.Rank is < 2 or > 14 || (int)card.Suit is < 0 or > 3))
            return Invalid("유효하지 않은 카드 관측이 있어 다시 읽어야 합니다.");
        if (known.Distinct().Count() != known.Length)
            return Invalid("내 카드와 보드에 중복 카드가 있어 분석을 보류합니다.");
        if (hero.Length > 2 || board.Length is not (0 or 3 or 4 or 5))
            return Invalid("내 카드는 최대 2장, 보드는 0·3·4·5장인 관측이 필요합니다.");

        var reasons = new List<string>();
        var assumptions = new List<string>
        {
            "카드·보드 관측을 설명하는 표시용 결과입니다. 팟 오즈·행동 EV·베팅 금액을 제안하지 않습니다."
        };
        bool hasHero = hero.Length == 2;
        bool hasBoard = board.Length >= 3;
        var age = (utcNow ?? DateTime.UtcNow) - state.ObservedAtUtc;
        bool fresh = age <= TimeSpan.FromSeconds(5) && age >= TimeSpan.FromSeconds(-1);
        bool confident = double.IsFinite(state.CardConfidence) && state.CardConfidence >= 0.65 && state.CardConfidence <= 1;
        bool confirmed = fresh && confident && state.IsStable && (hasHero || hasBoard);
        if (!fresh) reasons.Add("관측이 오래되었거나 시각이 올바르지 않아 에퀴티를 계산하지 않았습니다.");
        if (!confident) reasons.Add("카드 인식 신뢰도가 부족하여 미확정 관측만 표시합니다.");
        if (!state.IsStable) reasons.Add("서로 다른 여러 프레임의 카드 합의가 필요합니다.");
        if (!hasHero) reasons.Add("내 카드 2장이 확인되면 개인 족보·아웃·에퀴티를 계산할 수 있습니다.");

        string heroHand = hasHero ? HandEvaluator.Evaluate(hero.Concat(board).ToArray()).Description : "";
        string boardHand = hasBoard ? DescribeBoardHand(board) : "";
        string texture = board.Length == 0 ? hasHero ? "프리플랍 (Preflop)" : "" : MonteCarloSimulator.AnalyzeBoardTexture(board);
        int? outs = hasHero && board.Length is 3 or 4 ? MonteCarloSimulator.CalculateOuts(hero, board) : null;
        if (outs.HasValue)
            assumptions.Add("아웃은 관측 카드에서 다음 한 장으로 내 카드가 기여하는 셋 또는 스트레이트 이상을 만드는 잠재 카드 수입니다. 승리를 보장하지 않습니다.");
        if (!confirmed && (hasHero || hasBoard))
            assumptions.Add("족보와 보드 특성도 현재 미확정 관측 카드에 대한 설명이며 확정된 게임 상태를 뜻하지 않습니다.");

        var scenarios = new List<CardEquityScenario>();
        if (hasHero && confirmed && includeEquity)
        {
            bool countKnown = state.OpponentCount is >= 1 and <= 9;
            int activeCount = state.Opponents?.Count(opponent => opponent != null && !opponent.IsHero &&
                opponent.IsActive == true && opponent.Action != PlayerActionType.Fold) ?? 0;
            if (countKnown && activeCount > state.OpponentCount!.Value)
            {
                countKnown = false;
                reasons.Add("상대 수와 확인된 참여 좌석 수가 달라 실제 상대 수를 확정하지 않았습니다.");
            }
            if (!countKnown)
                assumptions.Add("실제 상대 수가 미확정입니다. 아래 1명·2명·5명 결과는 각각 별도의 인원 가정이며 실제 승률 한 값으로 합치지 않습니다.");
            assumptions.Add("모든 상대가 남은 두 장을 균등하게 보유한다고 가정한 쇼다운 팟 지분입니다. 관측 액션의 가중 범위·레이크·사이드팟·향후 베팅은 반영하지 않습니다.");
            foreach (int count in countKnown ? new[] { state.OpponentCount!.Value } : new[] { 1, 2, 5 })
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 카드 배열 경로로 호출하여 미확정/잘못된 금액·스택이 카드 분석을 막지 않게 합니다.
                var simulation = MonteCarloSimulator.Run(hero, board, count, simulations, seed, cancellationToken);
                if (!simulation.IsValid)
                {
                    reasons.AddRange(simulation.ValidationErrors);
                    continue;
                }
                scenarios.Add(new(count, !countKnown,
                    countKnown ? $"관측된 상대 {count}명 · 균등 범위 가정"
                        : $"상대 수 미확정 · {count}명 가정 · 균등 범위", simulation));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!utcNow.HasValue && confirmed && DateTime.UtcNow - state.ObservedAtUtc > TimeSpan.FromSeconds(5))
        {
            confirmed = false;
            scenarios.Clear();
            reasons.Add("계산 중 관측 화면이 오래되어 에퀴티를 표시하지 않습니다. 새 화면으로 다시 확인하세요.");
            assumptions.Add("족보와 보드 특성은 이전 관측 카드에 대한 설명이며 현재 게임 상태로 확정하지 않습니다.");
        }
        string status = scenarios.Count > 0 ? "카드 분석 완료 · 인원별 가정 에퀴티"
            : hasHero || hasBoard ? confirmed ? "카드 관측 분석 완료" : "미확정 카드 관측 분석"
            : "카드 관측 대기";
        return new CardAnalysisResult
        {
            HasHeroAnalysis = hasHero, HasBoardAnalysis = hasBoard, IsObservationConfirmed = confirmed,
            HeroHandDescription = heroHand, BoardHandDescription = boardHand, BoardTexture = texture, Outs = outs,
            EquityScenarios = scenarios.ToArray(), Reasons = reasons.Distinct().ToArray(),
            Assumptions = assumptions.ToArray(), Status = status
        };
    }

    private static string DescribeBoardHand(IReadOnlyList<Card> board)
    {
        if (board.Count == 5) return HandEvaluator.Evaluate(board).Description;
        var groups = board.GroupBy(card => card.Rank).OrderByDescending(group => group.Count())
            .ThenByDescending(group => group.Key).ToArray();
        string kind = groups[0].Count() switch
        {
            4 => $"포카드 {groups[0].First().RankDisplay}",
            3 => $"트리플 {groups[0].First().RankDisplay}",
            2 => groups.Count(group => group.Count() == 2) == 2 ? "투 페어" : $"페어 {groups[0].First().RankDisplay}",
            _ => "페어 없음"
        };
        return $"보드 {board.Count}장 부분 족보 · {kind}";
    }

    private static CardAnalysisResult Invalid(string reason) => new()
    {
        Status = "카드 관측 재확인 필요", Reasons = new[] { reason },
        Assumptions = new[] { "유효한 카드 관측이 확인될 때까지 에퀴티와 행동 계산에 사용하지 않습니다." }
    };
}
