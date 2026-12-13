using PokerAssistant.Core;
using PokerAssistant.Engine;

namespace PokerAssistant.Vision;

/// <summary>본인 카드의 인식 성공과 별도로 좌석·포지션·관측 행동을 추적합니다. 결과는 표시용입니다.</summary>
public sealed class PlayerStateTracker
{
    private readonly object _gate = new();
    private readonly int _requiredAgreement;
    private readonly int _windowSize;
    private readonly TimeSpan _maximumAge;
    private readonly Func<DateTime> _utcNow;
    private readonly Queue<TableState> _samples = new();
    private readonly List<ActionObservation> _history = new();
    private readonly Dictionary<int, string> _lastActions = new();
    private readonly Dictionary<int, string> _suppressedActions = new();
    private readonly Dictionary<int, (bool Active, PlayerActionType Action, double Confidence)> _participation = new();
    private IReadOnlyDictionary<int, Position> _positions = new Dictionary<int, Position>();
    private int? _lastDealer;
    private GameStreet? _street;
    private Card[] _board = Array.Empty<Card>();
    private string? _heroCards;
    private string? _previousHeroAtBoundary;
    private DateTime? _lastFrameAtUtc;
    private long _handVersion;
    private bool _awaitingDealerChange;
    private bool _awaitingBoardReset;
    private Card[] _previousBoardAtBoundary = Array.Empty<Card>();

    public PlayerStateTracker(int requiredAgreement = 2, int windowSize = 3,
        TimeSpan? maximumAge = null, Func<DateTime>? utcNow = null)
    {
        if (requiredAgreement < 2 || windowSize < requiredAgreement || requiredAgreement <= windowSize / 2)
            throw new ArgumentOutOfRangeException(nameof(requiredAgreement));
        _requiredAgreement = requiredAgreement;
        _windowSize = windowSize;
        _maximumAge = maximumAge ?? TimeSpan.FromSeconds(5);
        if (_maximumAge <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maximumAge));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public TableState Update(TableState observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        lock (_gate)
        {
            DateTime now = _utcNow();
            var rawPlayers = observation.Players?.ToArray() ?? Array.Empty<PlayerObservation>();
            if (rawPlayers.Length == 0)
                return Result(observation, Array.Empty<PlayerObservation>(), null, false, false, "좌석 인식 영역을 설정하세요.");
            if (rawPlayers.Any(player => player == null || player.SeatIndex is < 0 or > 9) ||
                rawPlayers.GroupBy(player => player.SeatIndex).Any(group => group.Count() > 1) ||
                rawPlayers.Count(player => player.IsHero) > 1)
                return Result(observation, Array.Empty<PlayerObservation>(), null, false, false, "중복되거나 손상된 좌석 관측입니다.");
            if (now - observation.ObservedAtUtc > _maximumAge || observation.ObservedAtUtc - now > TimeSpan.FromSeconds(1))
            {
                ResetInternal();
                return Result(observation, rawPlayers.Select(Unknown).ToArray(), null, false, false, "좌석 관측이 오래되었거나 시각이 올바르지 않습니다.");
            }
            if (_lastFrameAtUtc.HasValue && observation.ObservedAtUtc <= _lastFrameAtUtc)
                return Result(observation, rawPlayers.Select(Unknown).ToArray(), null, false, false, "이전·중복 프레임은 좌석 합의에 사용하지 않습니다.");
            if (_lastFrameAtUtc.HasValue && observation.ObservedAtUtc - _lastFrameAtUtc > _maximumAge)
                ResetInternal();
            _lastFrameAtUtc = observation.ObservedAtUtc;
            observation = observation with
            {
                Players = rawPlayers, HeroCards = observation.HeroCards.ToArray(), BoardCards = observation.BoardCards.ToArray()
            };
            _samples.Enqueue(observation);
            while (_samples.Count > _windowSize || _samples.Count > 0 && now - _samples.Peek().ObservedAtUtc > _maximumAge)
                _samples.Dequeue();
            var samples = _samples.ToArray();
            var players = rawPlayers.OrderBy(player => player.SeatIndex)
                .Select(player => Stabilize(player, samples)).ToArray();
            int? dealer = CurrentDealer(observation);
            if (!dealer.HasValue || samples.Count(sample => CurrentDealer(sample) == dealer) < _requiredAgreement)
                dealer = null;
            bool boardConfirmed = ValidBoard(observation) && samples.Count(sample => ValidBoard(sample) &&
                sample.BoardCards.SequenceEqual(observation.BoardCards)) >= _requiredAgreement;
            bool heroConfirmed = ValidHero(observation) && samples.Count(sample => ValidHero(sample) &&
                HeroKey(sample) == HeroKey(observation)) >= _requiredAgreement;
            bool boardReset = boardConfirmed && _board.Length > 0 && observation.BoardCards.Count == 0;
            bool heroChanged = heroConfirmed && _heroCards != null && _heroCards != HeroKey(observation) &&
                boardConfirmed && observation.BoardCards.Count == 0;
            bool dealerChanged = dealer.HasValue && _lastDealer.HasValue && dealer != _lastDealer;
            bool dealerCompletesBoundary = dealerChanged && _awaitingDealerChange;
            bool newHand = boardReset || heroChanged || dealerChanged && !dealerCompletesBoundary;
            if (newHand)
            {
                // 새 딜러가 보일 때 이전 핸드의 정지된 Fold/AllIn 표식을 새 행동으로 재기록하지 않습니다.
                var oldKeys = _history.GroupBy(action => action.SeatIndex).ToDictionary(group => group.Key,
                    group => $"{group.Last().Action}|{group.Last().Amount?.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}");
                var previousBoard = _board.ToArray();
                string? previousHero = _heroCards ?? _previousHeroAtBoundary;
                bool delayedBoard = dealerChanged && previousBoard.Length > 0 &&
                    (!boardConfirmed || observation.BoardCards.SequenceEqual(previousBoard));
                ClearHand();
                _awaitingDealerChange = !dealerChanged && _lastDealer.HasValue && (boardReset || heroChanged);
                _awaitingBoardReset = delayedBoard;
                _previousBoardAtBoundary = delayedBoard ? previousBoard : Array.Empty<Card>();
                _previousHeroAtBoundary = previousHero;
                foreach (var player in players.Where(player => player.Action != PlayerActionType.Unknown))
                    if (oldKeys.TryGetValue(player.SeatIndex, out string? old) &&
                        old == ActionKey(player))
                        _suppressedActions[player.SeatIndex] = ActionKey(player);
                _handVersion++;
            }
            else if (dealerCompletesBoundary)
            {
                // 보드 초기화보다 늦게 딜러가 이동한 것은 같은 새 핸드의 배치 확정입니다.
                _positions = new Dictionary<int, Position>();
                _awaitingDealerChange = false;
            }
            if (dealer.HasValue) _lastDealer = dealer;
            bool validStreet = boardConfirmed;
            if (_awaitingBoardReset)
            {
                if (boardConfirmed && !observation.BoardCards.SequenceEqual(_previousBoardAtBoundary))
                {
                    _awaitingBoardReset = false;
                    _previousBoardAtBoundary = Array.Empty<Card>();
                }
                else validStreet = false;
            }
            if (validStreet && _board.Length > 0 && observation.BoardCards.Count > 0 &&
                (observation.BoardCards.Count < _board.Length || !_board.SequenceEqual(observation.BoardCards.Take(_board.Length))))
                validStreet = false;
            if (validStreet)
            {
                GameStreet street = observation.Street;
                if (_street != street) _lastActions.Clear();
                _street = street;
                _board = observation.BoardCards.ToArray();
                if (heroConfirmed && !_awaitingDealerChange &&
                    (_previousHeroAtBoundary == null || HeroKey(observation) != _previousHeroAtBoundary || observation.BoardCards.Count > 0))
                {
                    _heroCards = HeroKey(observation);
                    _previousHeroAtBoundary = null;
                }
                if (_handVersion == 0) _handVersion = 1;
            }
            var currentMap = _awaitingDealerChange ? new Dictionary<int, Position>()
                : TablePositions.Map(players, dealer, observation.SeatOrderClockwise);
            // 핸드 중 퇴장/새 착석으로 이미 정해진 포지션을 다시 배분하지 않습니다.
            if (_positions.Count == 0 && currentMap.Count > 0)
            {
                _positions = currentMap;
                if (_handVersion == 0) _handVersion = 1;
            }
            bool positionsConfirmed = _positions.Count > 0 && dealer.HasValue && dealer == _lastDealer &&
                players.All(player => player.IsSeated.HasValue);
            bool seatedConfirmed = players.Length > 0 && players.All(player => player.IsSeated.HasValue);
            var stabilized = new List<PlayerObservation>();
            foreach (var player in players)
            {
                var current = player with
                {
                    Position = _positions.TryGetValue(player.SeatIndex, out var position) ? position : null,
                    IsDealer = dealer.HasValue ? player.SeatIndex == dealer.Value : null
                };
                if (_suppressedActions.TryGetValue(player.SeatIndex, out string? suppressed))
                {
                    if (current.Action != PlayerActionType.Unknown && ActionKey(current) != suppressed ||
                        current.Action == PlayerActionType.Unknown && current.IsActive == true)
                        _suppressedActions.Remove(player.SeatIndex);
                    else current = current with { Action = PlayerActionType.Unknown, IsActive = null, ActionConfidence = 0 };
                }
                if (current.IsSeated == false)
                {
                    current = current with { IsActive = false, Action = PlayerActionType.Unknown, ActionConfidence = 0, BetAmount = null };
                    if (!_participation.TryGetValue(player.SeatIndex, out var previousParticipation) ||
                        previousParticipation.Action is not (PlayerActionType.Fold or PlayerActionType.AllIn))
                        _participation[player.SeatIndex] = (false, PlayerActionType.Unknown, current.SeatingConfidence ?? current.Confidence);
                }
                else if (_participation.TryGetValue(player.SeatIndex, out var participation) &&
                    participation.Action is PlayerActionType.Fold or PlayerActionType.AllIn)
                    current = current with { IsActive = participation.Active, Action = participation.Action,
                        ActionConfidence = participation.Confidence };
                else if (current.Action == PlayerActionType.Fold)
                {
                    current = current with { IsActive = false };
                    _participation[player.SeatIndex] = (false, current.Action, current.ActionConfidence ?? current.Confidence);
                }
                else if (current.Action == PlayerActionType.AllIn)
                {
                    current = current with { IsActive = true };
                    _participation[player.SeatIndex] = (true, current.Action, current.ActionConfidence ?? current.Confidence);
                }
                else if (current.IsActive.HasValue)
                    _participation[player.SeatIndex] = (current.IsActive.Value, PlayerActionType.Unknown, current.ActiveConfidence ?? current.Confidence);
                else if (_participation.TryGetValue(player.SeatIndex, out var active))
                    current = current with { IsActive = active.Active };

                if (validStreet && _street.HasValue && current.IsSeated != false && current.Action != PlayerActionType.Unknown)
                {
                    string key = $"{_street}|{ActionKey(current)}";
                    int previousIndex = _history.FindLastIndex(action => action.SeatIndex == current.SeatIndex &&
                        action.IsHero == current.IsHero && action.Street == _street && action.Action == current.Action);
                    bool refined = previousIndex >= 0 && _history[previousIndex].Amount == null && current.BetAmount.HasValue &&
                        _lastActions.TryGetValue(current.SeatIndex, out string? previousKey) && previousKey == $"{_street}|{current.Action}|";
                    if (refined)
                    {
                        _history[previousIndex] = _history[previousIndex] with { Amount = current.BetAmount };
                        _lastActions[current.SeatIndex] = key;
                    }
                    bool repeatedTerminal = current.Action is PlayerActionType.Fold or PlayerActionType.AllIn &&
                        _history.Any(action => action.SeatIndex == current.SeatIndex && action.IsHero == current.IsHero && action.Action == current.Action);
                    if (!refined && !repeatedTerminal && (!_lastActions.TryGetValue(current.SeatIndex, out string? previous) || previous != key))
                    {
                        _lastActions[current.SeatIndex] = key;
                        _history.Add(new ActionObservation(current.SeatIndex, current.Action, current.BetAmount,
                            _street.Value, observation.ObservedAtUtc)
                        {
                            IsHero = current.IsHero, Position = positionsConfirmed ? current.Position : null, PlayerName = current.Name
                        });
                    }
                }
                stabilized.Add(current);
            }
            // 같은 핸드에서 늦게 확정된 위치/이름은 이전의 미확정 항목만 보완합니다.
            // 이미 기록한 다른 이름이나 위치는 현재 화면으로 덮어쓰지 않습니다.
            for (int index = 0; index < _history.Count; index++)
            {
                var action = _history[index];
                var player = stabilized.SingleOrDefault(current => current.SeatIndex == action.SeatIndex && current.IsHero == action.IsHero);
                if (player == null) continue;
                _history[index] = action with
                {
                    Position = action.Position ?? (positionsConfirmed ? player.Position : null),
                    PlayerName = string.IsNullOrWhiteSpace(action.PlayerName) ? player.Name : action.PlayerName
                };
            }
            if (_history.Count > 256) _history.RemoveRange(0, _history.Count - 256);
            string status = newHand ? "새 핸드 · 좌석 행동 추적" : positionsConfirmed ? "좌석·포지션 확인" : "딜러·착석 좌석 확인 중";
            if (!validStreet) status += " · 보드 미확정으로 행동 이력 추가 대기";
            return Result(observation, stabilized.ToArray(), dealer, seatedConfirmed, positionsConfirmed, status);
        }
    }

    private PlayerObservation Stabilize(PlayerObservation player, TableState[] samples)
    {
        var reads = samples.SelectMany(sample => sample.Players.Where(read => read.SeatIndex == player.SeatIndex && read.IsHero == player.IsHero)).ToArray();
        bool? seated = Agree(player.IsSeated, reads.Select(read => Trusted(read.SeatingConfidence, read) ? read.IsSeated : null),
            Trusted(player.SeatingConfidence, player));
        var action = player.Action != PlayerActionType.Unknown && Enum.IsDefined(player.Action) && Trusted(player.ActionConfidence, player) &&
            reads.Count(read => Trusted(read.ActionConfidence, read) && read.Action == player.Action) >= _requiredAgreement
            ? player.Action : PlayerActionType.Unknown;
        string name = !string.IsNullOrWhiteSpace(player.Name) && Trusted(player.NameConfidence, player) &&
            reads.Count(read => Trusted(read.NameConfidence, read) && read.Name.Trim() == player.Name.Trim()) >= _requiredAgreement
            ? player.Name.Trim() : "";
        return player with
        {
            Name = name, IsSeated = seated, Position = null, IsDealer = null, Action = action,
            IsActive = Agree(player.IsActive, reads.Select(read => Trusted(read.ActiveConfidence, read) ? read.IsActive : null),
                Trusted(player.ActiveConfidence, player)),
            BetAmount = AgreeAmount(player.BetAmount, reads.Where(read => Trusted(read.BetConfidence, read)).Select(read => read.BetAmount),
                Trusted(player.BetConfidence, player)),
            Stack = AgreeAmount(player.Stack, reads.Where(read => Trusted(read.StackConfidence, read)).Select(read => read.Stack),
                Trusted(player.StackConfidence, player)),
            ActionConfidence = action == PlayerActionType.Unknown ? 0 : player.ActionConfidence ?? player.Confidence
        };
    }

    private T? Agree<T>(T? current, IEnumerable<T?> values, bool trusted) where T : struct =>
        trusted && current.HasValue && values.Count(value => value.HasValue && EqualityComparer<T>.Default.Equals(value.Value, current.Value)) >= _requiredAgreement ? current : null;

    private double? AgreeAmount(double? current, IEnumerable<double?> values, bool trusted) =>
        trusted && current.HasValue && double.IsFinite(current.Value) && current.Value >= 0 &&
        values.Count(value => value.HasValue && double.IsFinite(value.Value) && value.Value >= 0 &&
            Math.Abs(value.Value - current.Value) <= Math.Max(.01, current.Value * .005)) >= _requiredAgreement ? current : null;

    private static bool Trusted(double? field, PlayerObservation player)
    {
        double confidence = field ?? player.Confidence;
        return double.IsFinite(confidence) && confidence is >= .65 and <= 1;
    }

    private static int? CurrentDealer(TableState state)
    {
        var marked = state.Players.Where(player => player.IsDealer == true && Trusted(player.DealerConfidence, player) && player.IsSeated != false).ToArray();
        if (marked.Length > 1) return null;
        if (state.DealerSeatIndex.HasValue)
        {
            var candidate = state.Players.SingleOrDefault(player => player.SeatIndex == state.DealerSeatIndex && player.IsDealer != false &&
                player.IsSeated != false && Trusted(player.DealerConfidence, player));
            return candidate != null && (marked.Length == 0 || marked[0].SeatIndex == candidate.SeatIndex) ? candidate.SeatIndex : null;
        }
        return marked.Length == 1 ? marked[0].SeatIndex : null;
    }

    private static bool ValidBoard(TableState state) => state.BoardCards.Count is 0 or 3 or 4 or 5 &&
        double.IsFinite(state.BoardConfidence ?? state.CardConfidence) && (state.BoardConfidence ?? state.CardConfidence) is >= .65 and <= 1 &&
        state.BoardCards.Distinct().Count() == state.BoardCards.Count && state.BoardCards.All(ValidCard);
    private static bool ValidHero(TableState state) => state.HeroCards.Count == 2 && state.HeroCards.All(ValidCard) &&
        state.HeroCards.Distinct().Count() == 2 && double.IsFinite(state.CardConfidence) && state.CardConfidence is >= .65 and <= 1;
    private static bool ValidCard(Card card) => (int)card.Rank is >= 2 and <= 14 && (int)card.Suit is >= 0 and <= 3;
    private static string HeroKey(TableState state) => string.Join(",", state.HeroCards.OrderBy(card => card.ToString()));
    private static string ActionKey(PlayerObservation player) => $"{player.Action}|{player.BetAmount?.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}";
    private static PlayerObservation Unknown(PlayerObservation player) => player with
    {
        IsSeated = null, IsActive = null, IsDealer = null, Position = null, Action = PlayerActionType.Unknown,
        BetAmount = null, Stack = null, Confidence = 0, ActionConfidence = 0
    };
    private TableState Result(TableState observation, IReadOnlyList<PlayerObservation> players, int? dealer,
        bool confirmed, bool positionsConfirmed, string status) => observation with
    {
        Players = players.ToArray(), PlayerActionHistory = _history.ToArray(), DealerSeatIndex = dealer,
        PlayersConfirmed = confirmed, PlayerPositionsConfirmed = positionsConfirmed,
        PlayerHandVersion = _handVersion, PlayerTrackingStatus = status
    };

    public void Reset() { lock (_gate) ResetInternal(); }
    private void ClearHand()
    {
        _history.Clear(); _lastActions.Clear(); _suppressedActions.Clear(); _participation.Clear();
        _positions = new Dictionary<int, Position>(); _street = null; _board = Array.Empty<Card>(); _heroCards = null; _previousHeroAtBoundary = null;
        _awaitingBoardReset = false; _previousBoardAtBoundary = Array.Empty<Card>();
    }
    private void ResetInternal()
    {
        _samples.Clear(); ClearHand(); _lastDealer = null; _lastFrameAtUtc = null; _handVersion = 0; _awaitingDealerChange = false;
    }
}
