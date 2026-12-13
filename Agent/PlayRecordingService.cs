using System.Globalization;
using PokerAssistant.Core;

namespace PokerAssistant.Agent;

/// <summary>클릭 의도와 실제 화면에서 확인한 행동을 분리합니다. 미확정 클릭은 학습 라벨이 아닙니다.</summary>
public sealed class PlayRecordingService
{
    private readonly object _gate = new();
    private readonly PlayJournal _journal;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _maximumFrameAge;
    private readonly TimeSpan _confirmationTimeout;
    private readonly Dictionary<Guid, RecordedPlay> _plays = new();
    private readonly HashSet<string> _capturedDecisions = new(StringComparer.Ordinal);
    private readonly Queue<string> _capturedDecisionOrder = new();
    private readonly Queue<BeforeSnapshot> _snapshots = new();
    private Guid _sessionId;
    private DateTime _sessionStartedAtUtc;
    private Guid _trackingId = Guid.NewGuid();
    private string _profileName = "";
    private string _handId = "";
    private string _decisionId = "";
    private string _decisionSignature = "";
    private int _handNumber, _decisionNumber;
    private double? _logicalHeroCommittedBet;
    private TableState? _latest;
    private TableState? _lastStableCards;
    private AgentTarget? _target;
    private RecordedPlay? _pending;
    private AgentTarget? _pendingTarget;
    private string _evidenceKey = "";
    private int _evidenceCount;
    private DateTime _lastEvidenceAt;
    private string _lastStatus = "기록 중지";
    private record BeforeSnapshot(TableState State, AgentTarget Target, string HandId, string DecisionId);

    public PlayRecordingService(PlayJournal journal, Func<DateTime>? utcNow = null,
        TimeSpan? maximumFrameAge = null, TimeSpan? confirmationTimeout = null)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _maximumFrameAge = maximumFrameAge ?? TimeSpan.FromSeconds(2);
        _confirmationTimeout = confirmationTimeout ?? TimeSpan.FromSeconds(8);
        if (_maximumFrameAge <= TimeSpan.Zero || _confirmationTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumFrameAge));
        foreach (var play in _journal.Load())
        {
            var recovered = play.Confirmation == PlayConfirmation.Pending
                ? play with { Confirmation = PlayConfirmation.Rejected, Note = AddNote(play.Note, "이전 실행에서 실제 행동이 확인되지 않아 보류 기록을 종료했습니다.") }
                : play;
            if (recovered != play) _journal.Append(recovered);
            _plays[recovered.Id] = recovered;
        }
    }

    public bool IsRecording { get { lock (_gate) return _sessionId != Guid.Empty; } }
    public Guid SessionId { get { lock (_gate) return _sessionId; } }
    public string CurrentHandId { get { lock (_gate) return _handId; } }
    public string DecisionId { get { lock (_gate) return _decisionId; } }
    public string CurrentDecisionId => DecisionId;
    public RecordedPlay? Pending { get { lock (_gate) return _pending; } }
    public string LastStatus { get { lock (_gate) return _lastStatus; } }
    public IReadOnlyList<RecordedPlay> Plays { get { lock (_gate) return _plays.Values.OrderBy(p => p.RecordedAtUtc).ToArray(); } }

    public Guid StartSession(string profileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        lock (_gate)
        {
            RejectPending("기록 세션이 변경되었습니다.");
            ResetTracking();
            _sessionId = Guid.NewGuid();
            _sessionStartedAtUtc = _utcNow();
            _trackingId = _sessionId;
            _profileName = profileName;
            _lastStatus = "실제 플레이 기록 중";
            return _sessionId;
        }
    }

    public void StopSession()
    {
        lock (_gate)
        {
            RejectPending("확인 전에 기록을 중지했습니다.");
            _sessionId = Guid.Empty;
            _sessionStartedAtUtc = DateTime.MinValue;
            _profileName = "";
            ResetTracking();
            _lastStatus = "기록 중지";
        }
    }

    // 기록 스위치가 꺼져 있어도 실행기가 동일 의사결정인지 확인할 수 있도록 키를 추적합니다.
    public void Observe(TableState state, AgentTarget target)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(target);
        lock (_gate)
        {
            ExpirePending();
            if (_target != null && !SameTarget(_target, target))
            {
                RejectPending("대상 창·프로필·보정 버전이 변경되었습니다.");
                ResetTracking();
            }
            _target = target;
            if (_latest != null && state.ObservedAtUtc < _latest.ObservedAtUtc) return;
            var snapshot = Snapshot(state);
            bool stableCards = snapshot.IsStable && (snapshot with { HeroStack = null, EffectiveStack = null }).Validate(false).Length == 0;
            if (stableCards)
            {
                if (_lastStableCards != null && IsNewHand(_lastStableCards, snapshot))
                {
                    RejectPending("클릭한 핸드가 끝나거나 새 핸드가 시작되었습니다.");
                    BeginHand();
                }
                if (_handId.Length == 0) BeginHand();
                _lastStableCards = snapshot with { HeroPosition = snapshot.HeroPosition ?? _lastStableCards?.HeroPosition };
            }
            if (snapshot.HeroCommittedBet.HasValue && double.IsFinite(snapshot.HeroCommittedBet.Value) && snapshot.HeroCommittedBet >= 0)
                _logicalHeroCommittedBet = snapshot.HeroCommittedBet;
            string signature = LogicalDecisionSignature(snapshot, _logicalHeroCommittedBet);
            if (stableCards && snapshot.Validate().Length == 0 && snapshot.ContextConfidence >= 0.5 &&
                (_decisionId.Length == 0 || signature != _decisionSignature))
            {
                _decisionSignature = signature;
                _decisionId = $"{_handId}:{snapshot.Street}:{++_decisionNumber}:{snapshot.ActionHistory.Count}";
            }
            _latest = snapshot;
            _snapshots.Enqueue(new BeforeSnapshot(snapshot, target, _handId, _decisionId));
            while (_snapshots.Count > 64 || _snapshots.Count > 0 && _utcNow() - _snapshots.Peek().State.ObservedAtUtc > _maximumFrameAge)
                _snapshots.Dequeue();
        }
    }

    /// <summary>늦게 전달된 실제 클릭도 클릭 당시의 체크/콜 비용으로 분류할 수 있도록 합니다.</summary>
    public TableState? GetStateBefore(AgentTarget target, DateTime clickAtUtc)
    {
        lock (_gate)
        {
            var entry = FindBefore(target, clickAtUtc);
            return entry != null && _target != null && SameTarget(_target, target) &&
                _utcNow() - clickAtUtc <= _maximumFrameAge && clickAtUtc - entry.State.ObservedAtUtc <= _maximumFrameAge
                ? Snapshot(entry.State) : null;
        }
    }

    public RecordedPlay? CaptureHumanAction(AgentTarget target, PlayerActionType action, double? amount, DateTime clickAtUtc)
    {
        lock (_gate) return Capture(target, action, amount, clickAtUtc, PlaySource.HumanClick);
    }

    public RecordedPlay? RecordExternalAction(AgentTarget target, PlayerActionType action, double? amount,
        PlaySource source, DateTime atUtc)
    {
        lock (_gate)
        {
            if (source is not (PlaySource.Agent or PlaySource.Simulation))
                throw new ArgumentException("외부 실행 출처는 Agent 또는 Simulation이어야 합니다.", nameof(source));
            var play = Capture(target, action, amount, atUtc, source);
            if (play != null && source == PlaySource.Simulation)
            {
                play = play with { Confirmation = PlayConfirmation.Rejected, Note = "입력을 보내지 않은 시뮬레이션입니다. 학습에 사용하지 않습니다." };
                Store(play);
                ClearPending();
            }
            return play;
        }
    }

    private RecordedPlay? Capture(AgentTarget target, PlayerActionType action, double? amount, DateTime atUtc, PlaySource source)
    {
        ExpirePending();
        var entry = source == PlaySource.HumanClick ? FindBefore(target, atUtc) : LatestBefore();
        if (!EligibleBefore(target, atUtc, entry, out string reason)) { _lastStatus = reason; return null; }
        if (_capturedDecisions.Contains(entry!.DecisionId) && _pending?.DecisionId != entry.DecisionId)
        { _lastStatus = "이 의사결정은 이미 기록했습니다."; return null; }
        bool previousHand = entry.HandId != _handId;
        bool anotherDecisionPending = _pending != null && _pending.DecisionId != entry.DecisionId;
        if (_pending != null && !previousHand && !anotherDecisionPending)
        {
            if (_pending.Action == action) { _lastStatus = "이미 같은 결정의 실제 행동을 확인하고 있습니다. 중복 클릭을 건너뜁니다."; return null; }
            RejectPending("확인 전에 서로 다른 행동 버튼을 눌러 실제 행동을 구분할 수 없습니다.");
            _lastStatus = "다른 행동 클릭이 겹쳤습니다. 새 화면을 확인한 뒤 기록하세요.";
            return null;
        }
        if (!LegalLabel(entry.State, action, amount, allowUnknownAmount: true, out amount, out reason)) { _lastStatus = reason; return null; }
        bool cannotVerify = previousHand || anotherDecisionPending;
        var play = new RecordedPlay
        {
            SessionId = _sessionId, HandId = entry.HandId, DecisionId = entry.DecisionId, ProfileName = target.ProfileName,
            RecordedAtUtc = atUtc, Before = Snapshot(entry.State), Action = action, Amount = amount,
            Source = source, Confirmation = cannotVerify ? PlayConfirmation.Rejected : PlayConfirmation.Pending,
            Note = previousHand ? "이전 핸드의 지연 전달된 클릭입니다. 클릭 전 상태를 보존하고 자동 확인에서 제외했습니다."
                : anotherDecisionPending ? "다른 의사결정의 후속 화면을 확인 중에 과거 클릭이 전달되어 자동 확인에서 제외했습니다."
                : "버튼 클릭 관측. 실제 행동은 아직 확인하지 않았습니다."
        };
        Store(play);
        RememberCapturedDecision(entry.DecisionId);
        if (cannotVerify) { _lastStatus = play.Note; return play; }
        _pending = play;
        _pendingTarget = target;
        ClearEvidence();
        _lastStatus = "클릭 기록 보류 · 후속 화면으로 실제 행동을 확인 중";
        return play;
    }

    public RecordedPlay? ConfirmPending(TableState after)
    {
        ArgumentNullException.ThrowIfNull(after);
        lock (_gate)
        {
            var expired = ExpirePending();
            if (expired != null) return expired;
            if (_pending == null) return null;
            if (_pendingTarget == null || _target == null || !SameTarget(_pendingTarget, _target)) return RejectPending("클릭 대상이 변경되었습니다.");
            if (_pending.HandId != _handId) return RejectPending("클릭 당시의 핸드가 끝나 실제 행동을 자동 확인하지 않습니다.");
            var play = _pending;
            var before = play.Before;
            DateTime now = _utcNow();
            if (after.ObservedAtUtc <= play.RecordedAtUtc || after.ObservedAtUtc > now.AddMilliseconds(250) ||
                now - after.ObservedAtUtc > _maximumFrameAge) { _lastStatus = "클릭 이후의 최신 화면을 기다립니다."; return null; }
            if (after.AmountUnit != before.AmountUnit) return RejectPending("행동 확인 중 금액 단위가 변경되었습니다.");
            bool credibleCards = double.IsFinite(after.CardConfidence) && after.CardConfidence >= 0.65 &&
                (after with { HeroStack = null, EffectiveStack = null }).Validate(false).Length == 0;
            if (credibleCards && !SameHero(before, after)) return RejectPending("클릭 당시와 다른 홀카드가 관측되었습니다.");
            if (credibleCards && before.BoardCards.Count == 0 && after.BoardCards.Count == 0 && before.HeroPosition.HasValue &&
                after.HeroPosition.HasValue && before.HeroPosition != after.HeroPosition)
                return RejectPending("클릭 당시와 다른 프리플랍 포지션이 관측되었습니다.");
            if (credibleCards && (after.BoardCards.Count < before.BoardCards.Count ||
                !before.BoardCards.SequenceEqual(after.BoardCards.Take(before.BoardCards.Count))))
                return RejectPending("클릭 당시의 핸드·보드가 변경되었습니다.");

            bool explicitAction = after.HeroAction != PlayerActionType.Unknown && after.HeroActionConfidence >= 0.7 &&
                (after.HeroAction != before.HeroAction || before.HeroActionConfidence < 0.7);
            if (explicitAction && after.HeroAction != play.Action)
                return RejectPending($"실제 내 액션({after.HeroAction})이 클릭한 버튼({play.Action})과 다릅니다.");
            if (!double.IsFinite(after.ContextConfidence) || after.ContextConfidence < 0.65) return null;

            double? actualAmount = null;
            if (play.Action is PlayerActionType.Fold or PlayerActionType.Check)
            {
                if (!explicitAction) { _lastStatus = "체크·폴드의 명시적 내 액션 표식 또는 수동 확인을 기다립니다."; return null; }
                if (Decrease(before.HeroStack, after.HeroStack) is > 0 ||
                    before.Street == after.Street && Increase(before.HeroCommittedBet, after.HeroCommittedBet) is > 0)
                { ClearEvidence(); _lastStatus = "체크·폴드 표식과 실제 투입액이 달라 수동 확인이 필요합니다."; return null; }
                actualAmount = 0;
            }
            else
            {
                if (!credibleCards) return null;
                double? stackDelta = Decrease(before.HeroStack, after.HeroStack);
                double? betDelta = before.Street == after.Street ? Increase(before.HeroCommittedBet, after.HeroCommittedBet) : null;
                if (stackDelta.HasValue && betDelta.HasValue && !Close(stackDelta.Value, betDelta.Value))
                {
                    ClearEvidence();
                    _lastStatus = "스택 변화와 현재 베팅 변화가 달라 추가 화면을 기다립니다.";
                    return null;
                }
                actualAmount = stackDelta is > 0 ? stackDelta : betDelta is > 0 ? betDelta : null;
                if (!actualAmount.HasValue && !stackDelta.HasValue && !betDelta.HasValue && explicitAction && play.Action == PlayerActionType.Call)
                    actualAmount = before.CallAmount;
                if (actualAmount is not > 0) { _lastStatus = "실제 추가 투입액을 확인하는 중입니다."; return null; }
                if (play.Amount.HasValue && !Close(play.Amount.Value, actualAmount.Value))
                {
                    ClearEvidence();
                    _lastStatus = "예상 금액과 실제 투입액이 달라 수동 확인이 필요합니다.";
                    return null;
                }
                if (!LegalLabel(before, play.Action, actualAmount, false, out actualAmount, out string reason))
                {
                    ClearEvidence();
                    _lastStatus = reason;
                    return null;
                }
                if (play.Action == PlayerActionType.AllIn &&
                    !(before.HeroStack.HasValue && Close(before.HeroStack.Value, actualAmount!.Value)) &&
                    !(explicitAction && after.HeroStack == 0)) return null;
            }

            string evidence = $"{play.Action}|{actualAmount?.ToString("R", CultureInfo.InvariantCulture)}";
            if (after.ObservedAtUtc <= _lastEvidenceAt) return null;
            if (evidence == _evidenceKey) _evidenceCount++;
            else { _evidenceKey = evidence; _evidenceCount = 1; }
            _lastEvidenceAt = after.ObservedAtUtc;
            if (_evidenceCount < 2) { _lastStatus = "실제 행동의 후속 화면 일치 확인 중 (1/2)"; return null; }
            var confirmed = play with
            {
                Amount = actualAmount, After = Snapshot(after), Confirmation = PlayConfirmation.Confirmed,
                Note = AddNote(play.Note, "서로 다른 후속 프레임 2개에서 실제 액션·투입액을 확인했습니다.")
            };
            Store(confirmed);
            ClearPending();
            _lastStatus = "실제 플레이 확인 완료";
            return confirmed;
        }
    }

    public RecordedPlay? Confirm(Guid id, bool confirmed, string? note = null)
        => Confirm(id, confirmed, null, note);

    public RecordedPlay? Confirm(Guid id, bool confirmed, double? observedAmount, string? note = null)
    {
        lock (_gate)
        {
            // 같은 journal에 실행기가 직접 남긴 Agent/Simulation 이벤트도 수동 검토할 수 있습니다.
            var play = _journal.Load().FirstOrDefault(p => p.Id == id);
            if (play == null) { _lastStatus = "확인할 플레이 기록이 없습니다."; return null; }
            _plays[id] = play;
            double? amount = observedAmount ?? play.Amount;
            if (confirmed && !LegalLabel(play.Before, play.Action, amount, false, out amount, out string reason))
            { _lastStatus = reason; return null; }
            var updated = play with
            {
                Amount = amount, Confirmation = confirmed ? PlayConfirmation.Confirmed : PlayConfirmation.Rejected,
                Note = AddNote(play.Note, string.IsNullOrWhiteSpace(note) ? confirmed ? "사용자가 실제 행동을 수동 확인했습니다." : "사용자가 실제 행동 기록을 제외했습니다." : note)
            };
            Store(updated);
            if (_pending?.Id == id) ClearPending();
            _lastStatus = confirmed ? "실제 행동 수동 확인 완료" : "실제 행동 기록 제외";
            return updated;
        }
    }

    public RecordedPlay? AddManualLabel(AgentTarget target, PlayerActionType action, double? amount,
        DateTime? atUtc = null, string? note = null)
    {
        lock (_gate)
        {
            DateTime at = atUtc ?? _utcNow();
            if (!EligibleBefore(target, at, LatestBefore(), out string reason)) { _lastStatus = reason; return null; }
            if (_pending != null) { _lastStatus = "먼저 보류 중인 실제 클릭을 확인하거나 제외하세요."; return null; }
            if (_capturedDecisions.Contains(_decisionId)) { _lastStatus = "이미 기록한 의사결정입니다."; return null; }
            if (!LegalLabel(_latest!, action, amount, false, out amount, out reason)) { _lastStatus = reason; return null; }
            var play = new RecordedPlay
            {
                SessionId = _sessionId, HandId = _handId, DecisionId = _decisionId, ProfileName = target.ProfileName,
                RecordedAtUtc = at, Before = Snapshot(_latest!), Action = action, Amount = amount,
                Source = PlaySource.ManualLabel, Confirmation = PlayConfirmation.Confirmed,
                Note = note ?? "사용자가 실제로 한 행동을 수동으로 기록했습니다."
            };
            Store(play);
            RememberCapturedDecision(_decisionId);
            _lastStatus = "실제 플레이 수동 기록 완료";
            return play;
        }
    }

    private bool EligibleBefore(AgentTarget target, DateTime atUtc, BeforeSnapshot? entry, out string reason)
    {
        if (_sessionId == Guid.Empty) { reason = "플레이 기록이 꺼져 있습니다."; return false; }
        if (entry == null || _target == null || !SameTarget(_target, target) || !SameTarget(entry.Target, target) || target.Handle == IntPtr.Zero ||
            target.ProfileName != _profileName) { reason = "기록 중인 게임 창·프로필·버전과 일치하지 않습니다."; return false; }
        var before = entry.State;
        if (!before.IsStable || !before.IsHeroTurn || before.Validate().Length > 0 || entry.DecisionId.Length == 0 ||
            !double.IsFinite(before.CardConfidence) || before.CardConfidence < 0.65 ||
            !double.IsFinite(before.ContextConfidence) || before.ContextConfidence < 0.5)
        { reason = "클릭 전 카드·상황·내 턴을 확인해야 합니다."; return false; }
        if (atUtc < _sessionStartedAtUtc || before.ObservedAtUtc > atUtc || atUtc - before.ObservedAtUtc > _maximumFrameAge ||
            atUtc > _utcNow().AddMilliseconds(250) || _utcNow() - atUtc > _maximumFrameAge)
        { reason = "클릭 전 화면이 오래되었거나 클릭 시각과 맞지 않습니다."; return false; }
        reason = "";
        return true;
    }

    private static bool LegalLabel(TableState before, PlayerActionType action, double? inputAmount,
        bool allowUnknownAmount, out double? amount, out string reason)
    {
        amount = inputAmount;
        if (inputAmount.HasValue && (!double.IsFinite(inputAmount.Value) || inputAmount.Value < 0))
        { reason = "행동 금액은 유한한 0 이상이어야 합니다."; return false; }
        if (action is PlayerActionType.Fold or PlayerActionType.Check)
        {
            if (inputAmount is > 0) { reason = "체크·폴드는 추가 투입액 0입니다."; return false; }
            if (action == PlayerActionType.Check && before.CallAmount != 0)
            { reason = "콜 비용이 있는 상황에서 체크 라벨을 기록할 수 없습니다."; return false; }
            amount = 0;
        }
        else if (action == PlayerActionType.Call)
        {
            if (before.CallAmount is not > 0) { reason = "실제 콜 비용을 확인해야 합니다."; return false; }
            amount ??= before.CallAmount;
            if (!Close(amount!.Value, before.CallAmount.Value)) { reason = "콜 라벨의 실제 투입액과 콜 비용이 다릅니다."; return false; }
        }
        else if (action is PlayerActionType.Bet or PlayerActionType.Raise or PlayerActionType.AllIn)
        {
            if (action == PlayerActionType.Bet && before.CallAmount != 0)
            { reason = "상대 베팅을 앞둔 행동은 베팅이 아니라 레이즈입니다."; return false; }
            if (action == PlayerActionType.Raise && before.CallAmount is not > 0)
            { reason = "콜 비용이 없는 상황은 베팅으로 기록하세요."; return false; }
            if (amount.HasValue && amount <= 0) { reason = "베팅·레이즈·올인의 실제 추가 투입액이 필요합니다."; return false; }
            if (!allowUnknownAmount && !amount.HasValue)
            { reason = "실제로 추가 투입한 금액을 입력해야 학습 라벨을 확정할 수 있습니다."; return false; }
            if (action == PlayerActionType.Raise && amount.HasValue && amount <= before.CallAmount)
            { reason = "레이즈의 추가 투입액은 현재 콜 비용보다 커야 합니다."; return false; }
            if (action == PlayerActionType.AllIn && amount.HasValue && before.HeroStack.HasValue && !Close(amount.Value, before.HeroStack.Value))
            { reason = "올인 금액이 클릭 전 남은 스택과 다릅니다."; return false; }
        }
        else { reason = "확인되지 않은 액션은 기록하지 않습니다."; return false; }
        if (before.HeroStack.HasValue && amount.HasValue && amount.Value > before.HeroStack.Value + 0.01)
        { reason = "실제 투입액이 클릭 전 남은 스택보다 큽니다."; return false; }
        reason = "";
        return true;
    }

    private RecordedPlay? ExpirePending()
        => _pending != null && _utcNow() - _pending.RecordedAtUtc > _confirmationTimeout
            ? RejectPending("정해진 시간 안에 실제 행동을 확인하지 못했습니다.") : null;

    private RecordedPlay? RejectPending(string reason)
    {
        if (_pending == null) return null;
        var rejected = _pending with { Confirmation = PlayConfirmation.Rejected, Note = AddNote(_pending.Note, reason) };
        Store(rejected);
        ClearPending();
        _lastStatus = reason;
        return rejected;
    }

    private void Store(RecordedPlay play)
    {
        _journal.Append(play);
        _plays[play.Id] = play;
    }

    private void BeginHand()
    {
        _handId = $"{_trackingId:N}:{++_handNumber}";
        _decisionNumber = 0;
        _logicalHeroCommittedBet = null;
        _decisionId = _decisionSignature = "";
    }

    private void ResetTracking()
    {
        _trackingId = Guid.NewGuid();
        _handNumber = _decisionNumber = 0;
        _logicalHeroCommittedBet = null;
        _handId = _decisionId = _decisionSignature = "";
        _latest = _lastStableCards = null;
        _target = null;
        _capturedDecisions.Clear();
        _capturedDecisionOrder.Clear();
        _snapshots.Clear();
    }

    private BeforeSnapshot? FindBefore(AgentTarget target, DateTime atUtc)
        => _snapshots.Reverse().FirstOrDefault(s => SameTarget(s.Target, target) && s.State.ObservedAtUtc <= atUtc);

    private BeforeSnapshot? LatestBefore() => _latest == null || _target == null ? null : new(_latest, _target, _handId, _decisionId);

    private void RememberCapturedDecision(string id)
    {
        if (!_capturedDecisions.Add(id)) return;
        _capturedDecisionOrder.Enqueue(id);
        while (_capturedDecisionOrder.Count > 256) _capturedDecisions.Remove(_capturedDecisionOrder.Dequeue());
    }

    private void ClearPending() { _pending = null; _pendingTarget = null; ClearEvidence(); }
    private void ClearEvidence() { _evidenceKey = ""; _evidenceCount = 0; _lastEvidenceAt = DateTime.MinValue; }
    private static string AddNote(string previous, string note) => string.IsNullOrWhiteSpace(previous) ? note : previous + " " + note;
    private static bool SameTarget(AgentTarget a, AgentTarget b) => a == b;
    private static bool SameHero(TableState a, TableState b) => a.HeroCards.OrderBy(c => c.ToString()).SequenceEqual(b.HeroCards.OrderBy(c => c.ToString()));

    private static bool IsNewHand(TableState before, TableState after)
        => !SameHero(before, after) || after.BoardCards.Count < before.BoardCards.Count ||
            !before.BoardCards.SequenceEqual(after.BoardCards.Take(before.BoardCards.Count)) ||
            before.BoardCards.Count == 0 && after.BoardCards.Count == 0 && before.HeroPosition.HasValue &&
            after.HeroPosition.HasValue && before.HeroPosition != after.HeroPosition;

    private static string LogicalDecisionSignature(TableState state, double? heroCommittedBet)
        => string.Join(",", state.HeroCards.OrderBy(c => c.ToString())) + "|" + string.Join(",", state.BoardCards) +
            $"|{state.Street}|{Number(state.CallAmount)}|{Number(heroCommittedBet)}|{state.ActionHistory.Count}";
    private static string Number(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "?";
    private static bool Close(double a, double b) => double.IsFinite(a) && double.IsFinite(b) && Math.Abs(a - b) <= Math.Max(0.01, Math.Abs(b) * 0.005);
    private static double? Decrease(double? before, double? after)
        => before.HasValue && after.HasValue && double.IsFinite(before.Value) && double.IsFinite(after.Value) && before >= 0 && after >= 0 && before >= after
            ? before.Value - after.Value : null;
    private static double? Increase(double? before, double? after)
        => before.HasValue && after.HasValue && double.IsFinite(before.Value) && double.IsFinite(after.Value) && before >= 0 && after >= 0 && after >= before
            ? after.Value - before.Value : null;

    private static TableState Snapshot(TableState state) => state with
    {
        HeroCards = state.HeroCards.ToArray(), BoardCards = state.BoardCards.ToArray(),
        Opponents = state.Opponents.ToArray(), ActionHistory = state.ActionHistory.ToArray(),
        Players = state.Players?.ToArray() ?? Array.Empty<PlayerObservation>(),
        PlayerActionHistory = state.PlayerActionHistory?.ToArray() ?? Array.Empty<ActionObservation>(), Warnings = state.Warnings.ToArray()
    };
}
