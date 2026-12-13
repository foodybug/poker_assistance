using PokerAssistant.Engine;

namespace PokerAssistant.Core;

public enum PlayerActionType { Unknown, Fold, Check, Call, Bet, Raise, AllIn }
public enum GameStreet { Preflop, Flop, Turn, River }

public record PlayerObservation
{
    public int SeatIndex { get; init; }
    public bool IsHero { get; init; }
    public string Name { get; init; } = "";
    public bool? IsSeated { get; init; }
    public bool? IsDealer { get; init; }
    public Position? Position { get; init; }
    public bool? IsActive { get; init; }
    public PlayerActionType Action { get; init; }
    public double? BetAmount { get; init; }
    public double? Stack { get; init; }
    public double Confidence { get; init; }
    // null은 기존 기록의 통합 신뢰도 사용을 뜻합니다. 새 인식기는 필드별 실패를 0으로 표시합니다.
    public double? ActionConfidence { get; init; }
    public double? ActiveConfidence { get; init; }
    public double? BetConfidence { get; init; }
    public double? StackConfidence { get; init; }
    public double? SeatingConfidence { get; init; }
    public double? DealerConfidence { get; init; }
    public double? NameConfidence { get; init; }
    public string RawText { get; init; } = "";
}

public record ActionObservation(int SeatIndex, PlayerActionType Action, double? Amount,
    GameStreet Street, DateTime ObservedAtUtc)
{
    // 기존 기록은 상대 액션만 담으므로 기본 false로 역호환합니다.
    public bool IsHero { get; init; }
    public Position? Position { get; init; }
    public string PlayerName { get; init; } = "";
}

/// <summary>동일한 프레임에서 확인한 정보. 미인식 금액/포지션은 null로 유지합니다.</summary>
public record TableState
{
    public IReadOnlyList<Card> HeroCards { get; init; } = Array.Empty<Card>();
    public IReadOnlyList<Card> BoardCards { get; init; } = Array.Empty<Card>();
    public double? PotSize { get; init; }
    public double? CallAmount { get; init; }
    public double? HeroStack { get; init; }
    public double? HeroCommittedBet { get; init; }
    public int HeroSeatIndex { get; init; }
    public PlayerActionType HeroAction { get; init; }
    public double HeroActionConfidence { get; init; }
    public double? EffectiveStack { get; init; }
    public double? BigBlind { get; init; }
    public string AmountUnit { get; init; } = "칩";
    public Position? HeroPosition { get; init; }
    public int? OpponentCount { get; init; }
    public PlayerActionType LastOpponentAction { get; init; }
    public double? OpponentBetAmount { get; init; }
    public IReadOnlyList<PlayerObservation> Opponents { get; init; } = Array.Empty<PlayerObservation>();
    // 카드·내 턴 확정과 분리된 화면 표시용 좌석 추적입니다. 실행용 Opponents를 대체하지 않습니다.
    public IReadOnlyList<PlayerObservation> Players { get; init; } = Array.Empty<PlayerObservation>();
    public IReadOnlyList<ActionObservation> PlayerActionHistory { get; init; } = Array.Empty<ActionObservation>();
    public int? DealerSeatIndex { get; init; }
    public bool SeatOrderClockwise { get; init; } = true;
    public long PlayerHandVersion { get; init; }
    public bool PlayersConfirmed { get; init; }
    public bool PlayerPositionsConfirmed { get; init; }
    public string PlayerTrackingStatus { get; init; } = "";
    public IReadOnlyList<ActionObservation> ActionHistory { get; init; } = Array.Empty<ActionObservation>();
    public DateTime ObservedAtUtc { get; init; } = DateTime.UtcNow;
    public double CardConfidence { get; init; }
    public double? BoardConfidence { get; init; }
    public double ContextConfidence { get; init; }
    public bool IsStable { get; init; }
    public bool IsHeroTurn { get; init; }
    public string Status { get; init; } = "";
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public GameStreet Street => BoardCards.Count switch
    {
        3 => GameStreet.Flop, 4 => GameStreet.Turn, 5 => GameStreet.River, _ => GameStreet.Preflop
    };

    public string[] Validate(bool requireContext = true)
    {
        var errors = new List<string>();
        if (HeroCards.Count != 2) errors.Add("내 카드 2장을 확인해야 합니다.");
        if (BoardCards.Count is not (0 or 3 or 4 or 5)) errors.Add("보드는 0·3·4·5장이어야 합니다.");
        var known = HeroCards.Concat(BoardCards).ToArray();
        if (known.Distinct().Count() != known.Length) errors.Add("내 카드와 보드에 중복 카드가 있습니다.");
        if (known.Any(c => (int)c.Rank < 2 || (int)c.Rank > 14 || (int)c.Suit < 0 || (int)c.Suit > 3))
            errors.Add("유효하지 않은 카드가 있습니다.");
        if (requireContext)
        {
            if (!ValidAmount(PotSize, false)) errors.Add("현재 팟을 확인하거나 입력하세요.");
            if (!ValidAmount(CallAmount, true)) errors.Add("콜 금액을 확인하거나 입력하세요. 체크 가능 시 0입니다.");
            if (OpponentCount is null or < 1 or > 9) errors.Add("상대 수를 확인하거나 입력하세요.");
            if (HeroPosition is null) errors.Add("내 포지션을 확인하거나 선택하세요.");
        }
        if (HeroStack.HasValue && !ValidAmount(HeroStack, false)) errors.Add("스택은 양수여야 합니다.");
        if (EffectiveStack.HasValue && !ValidAmount(EffectiveStack, false)) errors.Add("유효 스택은 양수여야 합니다.");
        return errors.ToArray();
    }

    private static bool ValidAmount(double? value, bool allowZero) =>
        value.HasValue && double.IsFinite(value.Value) && (allowZero ? value >= 0 : value > 0);
}
