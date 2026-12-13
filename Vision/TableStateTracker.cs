using PokerAssistant.Core;
using PokerAssistant.Engine;

namespace PokerAssistant.Vision;

/// <summary>
/// 카드와 각 컨텍스트 값을 여러 프레임에서 확인합니다.
/// IsStable은 카드 합의/전이 검증을 의미하며, 최종 분석 전 TableState.Validate도 통과해야 합니다.
/// </summary>
public sealed class TableStateTracker
{
    private readonly object _gate = new();
    private readonly int _requiredAgreement;
    private readonly int _windowSize;
    private readonly TimeSpan _maximumAge;
    private readonly Func<DateTime> _utcNow;
    private readonly Queue<TableState> _samples = new();
    private readonly List<ActionObservation> _history = new();
    private readonly Dictionary<(bool IsHero, int SeatIndex), string> _lastActionBySeat = new();
    private readonly Dictionary<int, bool> _activeBySeat = new();
    private TableState? _accepted;
    private ActionObservation? _lastUnambiguousAction;
    private Position? _handPosition;
    private readonly PlayerStateTracker _playerTracker;

    public TableStateTracker(int requiredAgreement = 2, int windowSize = 3,
        TimeSpan? maximumAge = null, Func<DateTime>? utcNow = null)
    {
        if (requiredAgreement < 2 || windowSize < requiredAgreement || requiredAgreement <= windowSize / 2)
            throw new ArgumentOutOfRangeException(nameof(requiredAgreement), "합의 수는 창 크기의 과반이면서 2 이상이어야 합니다.");
        _requiredAgreement = requiredAgreement;
        _windowSize = windowSize;
        _maximumAge = maximumAge ?? TimeSpan.FromSeconds(5);
        if (_maximumAge <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maximumAge));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _playerTracker = new(requiredAgreement, windowSize, _maximumAge, _utcNow);
    }

    public TableState Update(TableState observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        lock (_gate)
        {
            var players = _playerTracker.Update(observation);
            var strict = UpdateCards(observation);
            return strict with
            {
                Players = players.Players.ToArray(), PlayerActionHistory = players.PlayerActionHistory.ToArray(),
                DealerSeatIndex = players.DealerSeatIndex, PlayerHandVersion = players.PlayerHandVersion,
                PlayersConfirmed = players.PlayersConfirmed, PlayerPositionsConfirmed = players.PlayerPositionsConfirmed,
                PlayerTrackingStatus = players.PlayerTrackingStatus
            };
        }
    }

    private TableState UpdateCards(TableState observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        lock (_gate)
        {
            DateTime now = _utcNow();
            observation = observation with
            {
                HeroCards = observation.HeroCards.ToArray(), BoardCards = observation.BoardCards.ToArray(),
                Opponents = observation.Opponents.ToArray(), Warnings = observation.Warnings.ToArray(),
                Players = observation.Players.ToArray()
            };
            if (now - observation.ObservedAtUtc > _maximumAge || observation.ObservedAtUtc - now > TimeSpan.FromSeconds(1))
            {
                ResetInternal();
                return Hold(observation, "관측 프레임이 오래되었거나 시각이 올바르지 않습니다. 다시 캡처하세요.", clearContext: true);
            }
            if (_accepted != null && observation.ObservedAtUtc < _accepted.ObservedAtUtc)
                return Hold(observation, "이전 시각 프레임은 현재 상태에 반영하지 않습니다.", clearContext: true);
            if (_samples.Count > 0 && observation.ObservedAtUtc <= _samples.Last().ObservedAtUtc)
                return Hold(observation, "동일하거나 이전 프레임으로 합의 수를 늘릴 수 없습니다.", clearContext: true);
            if (_accepted != null && observation.ObservedAtUtc - _accepted.ObservedAtUtc > _maximumAge)
                ResetInternal();
            while (_samples.Count > 0 && now - _samples.Peek().ObservedAtUtc > _maximumAge) _samples.Dequeue();

            var cardErrors = (observation with { HeroStack = null, HeroCommittedBet = null, EffectiveStack = null }).Validate(false);
            if (cardErrors.Length > 0 || !double.IsFinite(observation.CardConfidence) || observation.CardConfidence < 0.65)
            {
                _samples.Clear();
                string reason = cardErrors.Length > 0 ? string.Join(" ", cardErrors) : "카드 인식 신뢰도가 부족합니다.";
                return Hold(observation, reason, clearContext: true);
            }

            _samples.Enqueue(observation);
            while (_samples.Count > _windowSize) _samples.Dequeue();
            string key = CardKey(observation);
            var agreeingCards = _samples.Where(s => CardKey(s) == key).ToArray();
            if (agreeingCards.Length < _requiredAgreement)
                return Hold(observation, $"카드 프레임 합의 대기 ({agreeingCards.Length}/{_requiredAgreement}).", clearContext: true);

            bool newHand = false;
            bool streetChanged = _accepted != null && _accepted.Street != observation.Street;
            if (_accepted != null)
            {
                string? transitionError = CheckTransition(_accepted, observation, out newHand);
                if (transitionError != null) return Hold(observation, transitionError, clearContext: true);
                if (!newHand && _accepted.BoardCards.Count == 0 && observation.BoardCards.Count == 0 &&
                    _handPosition.HasValue && observation.HeroPosition.HasValue && _handPosition != observation.HeroPosition &&
                    agreeingCards.Count(s => s.ContextConfidence >= 0.5 && s.HeroPosition == observation.HeroPosition) >= _requiredAgreement)
                {
                    // 같은 홀카드가 연속 배분되어도 확인된 딜러/포지션 이동은 새 핸드의 근거입니다.
                    newHand = true;
                    agreeingCards = agreeingCards.Where(s => s.ContextConfidence >= 0.5 && s.HeroPosition == observation.HeroPosition).ToArray();
                }
            }
            if (newHand)
            {
                _history.Clear();
                _lastActionBySeat.Clear();
                _activeBySeat.Clear();
                _lastUnambiguousAction = null;
                _handPosition = null;
                // 이전 핸드의 금액/상대 액션이 새 핸드 합의에 섞이지 않도록 합니다.
                var newSamples = agreeingCards.ToArray();
                _samples.Clear();
                foreach (var sample in newSamples) _samples.Enqueue(sample);
            }
            else if (streetChanged)
            {
                _lastActionBySeat.Clear();
                _lastUnambiguousAction = null;
            }

            var contextSamples = double.IsFinite(observation.ContextConfidence) && observation.ContextConfidence >= 0.5
                ? agreeingCards.Where(s => s.AmountUnit == observation.AmountUnit &&
                    double.IsFinite(s.ContextConfidence) && s.ContextConfidence >= 0.5).ToArray()
                : Array.Empty<TableState>();
            var warnings = observation.Warnings.ToList();
            var opponents = StabilizeOpponents(observation, contextSamples, warnings);
            if (contextSamples.Length < _requiredAgreement)
                warnings.Add("화면 컨텍스트 프레임 합의 대기: 미확정 값은 분석에 사용하지 않습니다.");
            var stable = observation with
            {
                PotSize = AgreeAmount(observation.PotSize, contextSamples.Select(s => s.PotSize), false),
                CallAmount = AgreeAmount(observation.CallAmount, contextSamples.Select(s => s.CallAmount)),
                HeroStack = AgreeAmount(observation.HeroStack, contextSamples.Select(s => s.HeroStack), false),
                HeroCommittedBet = AgreeAmount(observation.HeroCommittedBet, contextSamples.Select(s => s.HeroCommittedBet)),
                HeroAction = double.IsFinite(observation.HeroActionConfidence) && observation.HeroActionConfidence >= 0.65
                    ? AgreeValue<PlayerActionType>(observation.HeroAction,
                    contextSamples.Where(s => s.HeroSeatIndex == observation.HeroSeatIndex &&
                        double.IsFinite(s.HeroActionConfidence) && s.HeroActionConfidence >= 0.65)
                        .Select(s => (PlayerActionType?)s.HeroAction)) ?? PlayerActionType.Unknown
                    : PlayerActionType.Unknown,
                EffectiveStack = AgreeAmount(observation.EffectiveStack, contextSamples.Select(s => s.EffectiveStack), false),
                BigBlind = AgreeAmount(observation.BigBlind, contextSamples.Select(s => s.BigBlind), false),
                HeroPosition = AgreeValue(observation.HeroPosition, contextSamples.Select(s => s.HeroPosition)),
                OpponentCount = AgreeValue(observation.OpponentCount, contextSamples.Select(s => s.OpponentCount)),
                Opponents = opponents,
                IsStable = true,
                IsHeroTurn = observation.IsHeroTurn && agreeingCards.Count(s => s.IsHeroTurn) >= _requiredAgreement,
                ContextConfidence = contextSamples.Length >= _requiredAgreement ? contextSamples.Average(s => s.ContextConfidence) : 0,
                Warnings = warnings.Distinct().ToArray(),
                Status = newHand ? "새 핸드 확인 · 카드 합의 완료" : "카드 합의 완료"
            };
            int? observedCount = stable.OpponentCount;
            int? trackedCount = opponents.Count > 0 && opponents.All(p => p.IsActive.HasValue)
                ? opponents.Count(p => p.IsActive == true) : null;
            if (trackedCount.HasValue && observedCount.HasValue && trackedCount != observedCount)
            {
                warnings.Add($"상대 수 ROI({observedCount})와 좌석별 참여 상태({trackedCount})가 달라 분석을 보류합니다.");
                observedCount = null;
            }
            else if (!observedCount.HasValue && trackedCount is >= 1 and <= 9) observedCount = trackedCount;
            if (trackedCount == 0) warnings.Add("현재 핸드에 남은 상대가 없습니다. 다음 핸드를 확인하세요.");
            if (TableContextRecognitionService.CommittedBetsMatchCall(stable.CallAmount, stable.HeroCommittedBet, observedCount, opponents) == false)
            {
                warnings.Add("콜 금액과 좌석별 현재 스트리트 총베팅이 달라 분석을 보류합니다.");
                stable = stable with { CallAmount = null };
            }
            double? effectiveStack = TableContextRecognitionService.CalculateEffectiveStack(
                stable.HeroStack, stable.CallAmount, observedCount, stable.HeroCommittedBet, opponents);
            stable = stable with { OpponentCount = observedCount, EffectiveStack = effectiveStack, Warnings = warnings.Distinct().ToArray() };

            var changed = new List<ActionObservation>();
            var changedAll = new List<ActionObservation>();
            if (stable.HeroAction != PlayerActionType.Unknown)
            {
                string heroKey = $"{stable.HeroAction}|{stable.HeroCommittedBet?.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}";
                var heroSeat = (true, stable.HeroSeatIndex);
                if (!_lastActionBySeat.TryGetValue(heroSeat, out string? previousHero) || previousHero != heroKey)
                {
                    _lastActionBySeat[heroSeat] = heroKey;
                    var heroAction = new ActionObservation(stable.HeroSeatIndex, stable.HeroAction, stable.HeroCommittedBet,
                        stable.Street, observation.ObservedAtUtc) { IsHero = true };
                    _history.Add(heroAction);
                    changedAll.Add(heroAction);
                }
            }
            else if (contextSamples.Count(s => s.HeroAction == PlayerActionType.Unknown) >= _requiredAgreement)
                _lastActionBySeat.Remove((true, stable.HeroSeatIndex));
            foreach (var opponent in opponents.OrderBy(s => s.SeatIndex))
            {
                if (opponent.Action is PlayerActionType.Fold or PlayerActionType.AllIn &&
                    _history.Any(a => !a.IsHero && a.SeatIndex == opponent.SeatIndex && a.Action == opponent.Action)) continue;
                if (opponent.Action == PlayerActionType.Unknown)
                {
                    int unknownCount = contextSamples.Count(s => s.Opponents.Any(p => p.SeatIndex == opponent.SeatIndex && p.Action == PlayerActionType.Unknown));
                    if (unknownCount >= _requiredAgreement) _lastActionBySeat.Remove((false, opponent.SeatIndex));
                    continue;
                }
                string actionKey = $"{opponent.Action}|{opponent.BetAmount?.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}";
                if (_lastActionBySeat.TryGetValue((false, opponent.SeatIndex), out string? last) && last == actionKey) continue;
                _lastActionBySeat[(false, opponent.SeatIndex)] = actionKey;
                var action = new ActionObservation(opponent.SeatIndex, opponent.Action, opponent.BetAmount,
                    stable.Street, observation.ObservedAtUtc);
                _history.Add(action);
                changed.Add(action);
                changedAll.Add(action);
            }
            if (_history.Count > 256) _history.RemoveRange(0, _history.Count - 256);
            // 여러 좌석의 표식이 동시에 바뀐 화면에서는 가장 나중 행동한 사람을 추측하지 않습니다.
            if (changedAll.Count == 1 && changed.Count == 1) _lastUnambiguousAction = changed[0];
            else if (changedAll.Count > 0 || _lastUnambiguousAction?.Street != stable.Street) _lastUnambiguousAction = null;
            var latest = _lastUnambiguousAction;
            stable = stable with
            {
                ActionHistory = _history.ToArray(),
                LastOpponentAction = latest?.Action ?? PlayerActionType.Unknown,
                OpponentBetAmount = latest?.Amount
            };
            _accepted = stable;
            if (stable.HeroPosition.HasValue) _handPosition = stable.HeroPosition;
            return stable;
        }
    }

    private IReadOnlyList<PlayerObservation> StabilizeOpponents(TableState current, TableState[] samples, List<string> warnings)
    {
        if (!double.IsFinite(current.ContextConfidence) || current.ContextConfidence is < .5 or > 1)
            return Array.Empty<PlayerObservation>();
        var result = new List<PlayerObservation>();
        foreach (var seat in current.Opponents.Where(s => !s.IsHero))
        {
            var reads = samples.SelectMany(s => s.Opponents.Where(p => p.SeatIndex == seat.SeatIndex && !p.IsHero)).ToArray();
            var action = seat.Action != PlayerActionType.Unknown && Enum.IsDefined(seat.Action) && TrustedSeatField(seat.ActionConfidence, seat) &&
                reads.Count(p => TrustedSeatField(p.ActionConfidence, p) && p.Action == seat.Action) >= _requiredAgreement
                ? seat.Action : PlayerActionType.Unknown;
            bool? active = TrustedSeatField(seat.ActiveConfidence, seat)
                ? AgreeValue(seat.IsActive, reads.Where(p => TrustedSeatField(p.ActiveConfidence, p)).Select(p => p.IsActive)) : null;
            bool? seated = TrustedSeatField(seat.SeatingConfidence, seat)
                ? AgreeValue(seat.IsSeated, reads.Where(p => TrustedSeatField(p.SeatingConfidence, p)).Select(p => p.IsSeated)) : null;
            double? bet = TrustedSeatField(seat.BetConfidence, seat)
                ? AgreeAmount(seat.BetAmount, reads.Where(p => TrustedSeatField(p.BetConfidence, p)).Select(p => p.BetAmount)) : null;
            double? stack = TrustedSeatField(seat.StackConfidence, seat)
                ? AgreeAmount(seat.Stack, reads.Where(p => TrustedSeatField(p.StackConfidence, p)).Select(p => p.Stack)) : null;
            bool alreadyAllIn = _history.Any(a => !a.IsHero && a.SeatIndex == seat.SeatIndex && a.Action == PlayerActionType.AllIn);
            bool alreadyFolded = _history.Any(a => !a.IsHero && a.SeatIndex == seat.SeatIndex && a.Action == PlayerActionType.Fold);
            if (seated == false)
            {
                action = PlayerActionType.Unknown;
                active = false;
                bet = null;
                _activeBySeat[seat.SeatIndex] = false;
            }
            else if (alreadyAllIn)
            {
                action = PlayerActionType.AllIn;
                active = true;
                _activeBySeat[seat.SeatIndex] = true;
            }
            else if (alreadyFolded)
            {
                if (action is not (PlayerActionType.Unknown or PlayerActionType.Fold))
                    warnings.Add($"좌석 {seat.SeatIndex}는 이번 핸드에서 이미 폴드하여 이후 액션 표식을 무시했습니다.");
                action = PlayerActionType.Fold;
                active = false;
            }
            else if (action == PlayerActionType.Fold)
            {
                active = false;
                _activeBySeat[seat.SeatIndex] = false;
            }
            else if (active.HasValue) _activeBySeat[seat.SeatIndex] = active.Value;
            else if (_activeBySeat.TryGetValue(seat.SeatIndex, out bool previousActive)) active = previousActive;
            result.Add(seat with
            {
                Action = action,
                BetAmount = bet,
                Stack = stack,
                ActionConfidence = action == PlayerActionType.Unknown ? 0 : seat.ActionConfidence ?? seat.Confidence,
                BetConfidence = bet.HasValue ? seat.BetConfidence ?? seat.Confidence : 0,
                StackConfidence = stack.HasValue ? seat.StackConfidence ?? seat.Confidence : 0,
                IsSeated = seated,
                IsActive = active,
                Confidence = reads.Length >= _requiredAgreement ? reads.Average(p => p.Confidence) : 0
            });
        }
        return result;
    }

    private static bool TrustedSeatField(double? fieldConfidence, PlayerObservation seat)
    {
        double confidence = fieldConfidence ?? seat.Confidence;
        return double.IsFinite(confidence) && confidence is >= .65 and <= 1;
    }

    private double? AgreeAmount(double? current, IEnumerable<double?> values, bool allowZero = true)
    {
        if (!current.HasValue || !double.IsFinite(current.Value) || (allowZero ? current < 0 : current <= 0)) return null;
        double tolerance = Math.Max(0.01, Math.Abs(current.Value) * 0.005);
        var matching = values.Where(v => v.HasValue && double.IsFinite(v.Value) && Math.Abs(v.Value - current.Value) <= tolerance)
            .Select(v => v!.Value).OrderBy(v => v).ToArray();
        return matching.Length >= _requiredAgreement ? matching[matching.Length / 2] : null;
    }

    private T? AgreeValue<T>(T? current, IEnumerable<T?> values) where T : struct
        => current.HasValue && values.Count(v => v.HasValue && EqualityComparer<T>.Default.Equals(v.Value, current.Value)) >= _requiredAgreement ? current : null;

    private static string? CheckTransition(TableState previous, TableState current, out bool newHand)
    {
        newHand = false;
        bool sameHero = previous.HeroCards.OrderBy(c => c.ToString()).SequenceEqual(current.HeroCards.OrderBy(c => c.ToString()));
        if (current.BoardCards.Count == 0 && (previous.BoardCards.Count > 0 || !sameHero))
        {
            newHand = true;
            return null;
        }
        if (!sameHero) return "진행 중 핸드에서 내 카드가 변경되었습니다. 새 핸드/영역 보정을 확인하세요.";
        if (current.BoardCards.Count < previous.BoardCards.Count)
            return "보드가 비정상적으로 축소되었습니다. 프리플랍 새 핸드 확인 전까지 분석을 보류합니다.";
        if (!previous.BoardCards.SequenceEqual(current.BoardCards.Take(previous.BoardCards.Count)))
            return "이미 공개된 보드 카드가 변경되었습니다. 카드 인식이 안정될 때까지 분석을 보류합니다.";
        return null;
    }

    private TableState Hold(TableState observation, string warning, bool clearContext)
    {
        var held = observation with
        {
            IsStable = false, IsHeroTurn = false,
            ActionHistory = _history.ToArray(), Status = "분석 보류",
            Warnings = observation.Warnings.Append(warning).Distinct().ToArray()
        };
        return clearContext ? held with
        {
            PotSize = null, CallAmount = null, HeroStack = null, HeroCommittedBet = null, EffectiveStack = null, BigBlind = null,
            HeroPosition = null, OpponentCount = null, ContextConfidence = 0,
            Opponents = Array.Empty<PlayerObservation>(), LastOpponentAction = PlayerActionType.Unknown, OpponentBetAmount = null
        } : held;
    }

    private static string CardKey(TableState state)
        => string.Join(",", state.HeroCards.OrderBy(c => c.ToString())) + "|" + string.Join(",", state.BoardCards);

    public void Reset()
    {
        lock (_gate) { ResetInternal(); _playerTracker.Reset(); }
    }

    private void ResetInternal()
    {
        _samples.Clear();
        _history.Clear();
        _lastActionBySeat.Clear();
        _activeBySeat.Clear();
        _accepted = null;
        _lastUnambiguousAction = null;
        _handPosition = null;
    }
}
