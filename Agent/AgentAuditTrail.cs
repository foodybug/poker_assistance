using System.Globalization;
using PokerAssistant.Core;

namespace PokerAssistant.Agent;

/// <summary>에이전트의 입력 시도와 실제 관측 결과를 구분하는 감사 기록. 사람 학습 라벨로 승격하지 않습니다.</summary>
public sealed class AgentAuditTrail
{
    private readonly object _gate = new();
    private readonly PlayJournal _journal;
    private readonly Func<DateTime> _clock;
    private readonly Dictionary<Guid, RecordedPlay> _records = new();
    private readonly Dictionary<string, Guid> _decisions = new(StringComparer.Ordinal);
    private RecordedPlay? _pending;
    private AgentTarget? _pendingTarget;
    private string _evidenceKey = "";
    private int _evidenceCount;
    private DateTime _lastEvidenceAt;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan MaximumFrameAge = TimeSpan.FromSeconds(2);

    public AgentAuditTrail(PlayJournal journal, Func<DateTime>? clock = null)
    { _journal = journal ?? throw new ArgumentNullException(nameof(journal)); _clock = clock ?? (() => DateTime.UtcNow); }

    public IReadOnlyList<RecordedPlay> Records
    {
        get { lock (_gate) { Expire(); return _records.Values.OrderBy(p => p.RecordedAtUtc).Select(Snapshot).ToArray(); } }
    }

    public RecordedPlay Record(ExecutionRequest request, AgentExecutionResult result, Guid runId, string handId)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate)
        {
            Expire();
            string key = $"{runId:N}|{request.Target.Handle}|{request.Target.ProcessId}|{request.Target.Version}|{request.Target.ProfileName}|{request.DecisionId}";
            if (_decisions.TryGetValue(key, out Guid existing))
            {
                if (_pending?.Id == existing && !result.Success) Reject("같은 실행의 후속 결과가 실패로 보고되었습니다. " + result.Message);
                return Snapshot(_records[existing]);
            }
            ClosePending("다음 실행 시도가 시작되기 전까지 이전 행동이 확인되지 않았습니다.");
            var before = SnapshotState(request.State);
            double? amount = request.Prediction.Amount;
            string? invalid = null;
            if (runId == Guid.Empty || string.IsNullOrWhiteSpace(handId) || string.IsNullOrWhiteSpace(request.DecisionId)) invalid = "실행 세션·핸드·의사결정 식별자가 없습니다.";
            if (request.Target.Handle == IntPtr.Zero || request.Target.ProcessId == 0 || request.Target.Version < 0 || string.IsNullOrWhiteSpace(request.Target.ProfileName)) invalid = "입력 대상 창·프로세스·프로필을 확인할 수 없습니다.";
            if (amount.HasValue && (!double.IsFinite(amount.Value) || amount.Value < 0)) { invalid = "요청한 추가 투입액이 유효하지 않습니다."; amount = null; }
            if (invalid == null && !DecisionFeatures.TryValidateAction(request.State, request.Prediction.Action, amount, out string legality)) invalid = legality;
            if (invalid == null)
            {
                amount = request.Prediction.Action switch
                {
                    PlayerActionType.Call => request.State.CallAmount,
                    PlayerActionType.Fold or PlayerActionType.Check => 0,
                    _ => amount
                };
                if (!amount.HasValue) invalid = "실제로 요청한 추가 투입액이 없습니다.";
            }
            bool simulation = request.Mode == AgentRunMode.DryRun && !result.InputSent;
            bool pending = result.Success && result.InputSent && request.Mode != AgentRunMode.DryRun && invalid == null;
            string note = simulation ? "모의 실행으로 실제 게임 입력이 없습니다. 사람 학습에서 제외합니다."
                : !result.Success && result.InputSent ? "입력 일부를 보낸 뒤 실패했습니다. 자동으로 실행 성공으로 간주하지 않습니다."
                : pending ? "에이전트 입력 성공 보고. 실제 행동과 투입액은 후속 화면 확인 전까지 미확정입니다."
                : "실제 입력 성공을 확인하지 못했거나 요청 상태가 유효하지 않습니다.";
            if (request.Mode == AgentRunMode.DryRun && result.InputSent) note += " 모의 실행 설정과 실제 입력 보고가 서로 다릅니다.";
            if (invalid != null) note += " " + invalid;
            note += $" 모델 {request.Prediction.ModelId}. {result.Message}";
            var record = new RecordedPlay
            {
                SessionId = runId, HandId = handId ?? "", DecisionId = request.DecisionId,
                ProfileName = request.Target.ProfileName, RecordedAtUtc = _clock(), Before = before,
                Action = request.Prediction.Action, Amount = amount,
                Source = simulation ? PlaySource.Simulation : PlaySource.Agent,
                Confirmation = pending ? PlayConfirmation.Pending : PlayConfirmation.Rejected, Note = note
            };
            Store(record);
            _decisions[key] = record.Id;
            if (pending) { _pending = record; _pendingTarget = request.Target with { }; ClearEvidence(); }
            return Snapshot(record);
        }
    }

    public void Observe(TableState raw, AgentTarget target)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(target);
        lock (_gate)
        {
            Expire();
            if (_pending == null) return;
            if (_pendingTarget == null || !SameTarget(_pendingTarget, target)) { Reject("확인 중 대상 창·PID·버전·프로필이 변경되었습니다."); return; }
            DateTime now = _clock();
            if (raw.ObservedAtUtc <= _pending.RecordedAtUtc || raw.ObservedAtUtc <= _lastEvidenceAt ||
                raw.ObservedAtUtc - now > TimeSpan.FromMilliseconds(250) || now - raw.ObservedAtUtc > MaximumFrameAge) return;
            var before = _pending.Before;
            if (raw.AmountUnit != before.AmountUnit) { Reject("행동 확인 중 금액 단위가 변경되었습니다."); return; }
            if (raw.HeroCards == null || raw.BoardCards == null || raw.Opponents == null || raw.ActionHistory == null) { ClearEvidence(); return; }
            bool credibleCards = double.IsFinite(raw.CardConfidence) && raw.CardConfidence >= .65 &&
                (raw with { HeroStack = null, EffectiveStack = null }).Validate(false).Length == 0;
            if (credibleCards && NewHand(before, raw)) { Reject("입력한 핸드의 카드·보드·프리플랍 포지션이 변경되었습니다.", raw); return; }
            if (!double.IsFinite(raw.ContextConfidence) || raw.ContextConfidence < .65) { ClearEvidence(); return; }
            bool explicitAction = raw.HeroAction != PlayerActionType.Unknown && Enum.IsDefined(raw.HeroAction) &&
                double.IsFinite(raw.HeroActionConfidence) && raw.HeroActionConfidence >= .7 &&
                (raw.HeroAction != before.HeroAction || !double.IsFinite(before.HeroActionConfidence) || before.HeroActionConfidence < .7);
            if (explicitAction && raw.HeroAction != _pending.Action) { Reject($"실제 내 액션 {raw.HeroAction}이 요청 {_pending.Action}과 다릅니다.", raw); return; }

            double? stackDelta = Decrease(before.HeroStack, raw.HeroStack);
            double? betDelta = before.Street == raw.Street ? Increase(before.HeroCommittedBet, raw.HeroCommittedBet) : null;
            if (stackDelta.HasValue && betDelta.HasValue && !Close(stackDelta.Value, betDelta.Value)) { ClearEvidence(); return; }
            double expected = _pending.Amount!.Value;
            double? actual;
            if (_pending.Action is PlayerActionType.Fold or PlayerActionType.Check)
            {
                if (!explicitAction) { ClearEvidence(); return; }
                actual = stackDelta is > 0 ? stackDelta : betDelta is > 0 ? betDelta : 0;
            }
            else
            {
                if (!credibleCards) { ClearEvidence(); return; }
                actual = stackDelta is > 0 ? stackDelta : betDelta is > 0 ? betDelta : null;
                // 표식이나 턴 종료만으로 실제 지불 금액을 추측하지 않습니다.
                if (!actual.HasValue) { ClearEvidence(); return; }
            }
            bool matches = Close(actual.Value, expected);
            string evidence = $"{_pending.Action}|{actual.Value.ToString("R", CultureInfo.InvariantCulture)}|{matches}";
            if (evidence == _evidenceKey) _evidenceCount++;
            else { _evidenceKey = evidence; _evidenceCount = 1; }
            _lastEvidenceAt = raw.ObservedAtUtc;
            if (_evidenceCount < 2) return;
            if (!matches) { Reject($"요청 추가 투입액 {expected:R}과 두 후속 화면의 실제 투입액 {actual:R}이 다릅니다.", raw, actual); return; }
            var confirmed = _pending with
            {
                Confirmation = PlayConfirmation.Confirmed, After = SnapshotState(raw), Amount = actual,
                Note = AddNote(_pending.Note, "서로 다른 최신 후속 프레임 2개에서 실제 내 행동/투입액을 확인했습니다. 출처는 Agent이며 사람 학습에서 제외합니다.")
            };
            Store(confirmed);
            ClearPending();
        }
    }

    public void ClosePending(string reason)
    { lock (_gate) { if (_pending != null) Reject(string.IsNullOrWhiteSpace(reason) ? "실제 행동 확인 전에 감사 기록을 종료했습니다." : reason); } }

    private void Expire() { if (_pending != null && _clock() - _pending.RecordedAtUtc >= Timeout) Reject("8초 안에 실제 행동과 추가 투입액을 확인하지 못했습니다."); }
    private void Reject(string reason, TableState? after = null, double? actualAmount = null)
    {
        if (_pending == null) return;
        var rejected = _pending with
        {
            Confirmation = PlayConfirmation.Rejected, After = after == null ? _pending.After : SnapshotState(after),
            Amount = actualAmount ?? _pending.Amount, Note = AddNote(_pending.Note, reason)
        };
        Store(rejected);
        ClearPending();
    }
    private void Store(RecordedPlay play) { _journal.Append(play); _records[play.Id] = play; }
    private void ClearPending() { _pending = null; _pendingTarget = null; ClearEvidence(); }
    private void ClearEvidence() { _evidenceKey = ""; _evidenceCount = 0; _lastEvidenceAt = DateTime.MinValue; }
    private static bool SameTarget(AgentTarget first, AgentTarget second) => first.Handle == second.Handle && first.ProcessId == second.ProcessId &&
        first.Version == second.Version && first.ProfileName == second.ProfileName;
    private static bool NewHand(TableState before, TableState after) =>
        !before.HeroCards.OrderBy(c => c.ToString()).SequenceEqual(after.HeroCards.OrderBy(c => c.ToString())) ||
        after.BoardCards.Count < before.BoardCards.Count || !before.BoardCards.SequenceEqual(after.BoardCards.Take(before.BoardCards.Count)) ||
        before.BoardCards.Count == 0 && after.BoardCards.Count == 0 && before.HeroPosition.HasValue && after.HeroPosition.HasValue && before.HeroPosition != after.HeroPosition;
    private static double? Decrease(double? before, double? after) => FiniteNonnegative(before) && FiniteNonnegative(after) && before >= after ? before - after : null;
    private static double? Increase(double? before, double? after) => FiniteNonnegative(before) && FiniteNonnegative(after) && after >= before ? after - before : null;
    private static bool FiniteNonnegative(double? value) => value.HasValue && double.IsFinite(value.Value) && value >= 0;
    private static bool Close(double first, double second) => double.IsFinite(first) && double.IsFinite(second) && Math.Abs(first - second) <= Math.Max(1e-6, Math.Abs(second) * .001);
    private static string AddNote(string old, string note) => string.IsNullOrWhiteSpace(old) ? note : old + " " + note;
    private static double? Finite(double? value) => value.HasValue && double.IsFinite(value.Value) ? value : null;
    private static double Confidence(double value) => double.IsFinite(value) ? value : 0;
    private static RecordedPlay Snapshot(RecordedPlay play) => play with { Before = SnapshotState(play.Before), After = play.After == null ? null : SnapshotState(play.After) };
    private static TableState SnapshotState(TableState state) => state with
    {
        HeroCards = state.HeroCards?.ToArray() ?? Array.Empty<Card>(), BoardCards = state.BoardCards?.ToArray() ?? Array.Empty<Card>(),
        Opponents = state.Opponents?.Where(p => p != null).Select(p => p with { BetAmount = Finite(p.BetAmount), Stack = Finite(p.Stack), Confidence = Confidence(p.Confidence) }).ToArray() ?? Array.Empty<PlayerObservation>(),
        ActionHistory = state.ActionHistory?.Where(h => h != null).Select(h => h with { Amount = Finite(h.Amount) }).ToArray() ?? Array.Empty<ActionObservation>(),
        Players = state.Players?.Where(p => p != null).Select(p => p with
        {
            BetAmount = Finite(p.BetAmount), Stack = Finite(p.Stack), Confidence = Confidence(p.Confidence),
            ActionConfidence = Finite(p.ActionConfidence), ActiveConfidence = Finite(p.ActiveConfidence),
            BetConfidence = Finite(p.BetConfidence), StackConfidence = Finite(p.StackConfidence),
            SeatingConfidence = Finite(p.SeatingConfidence), DealerConfidence = Finite(p.DealerConfidence), NameConfidence = Finite(p.NameConfidence)
        }).ToArray() ?? Array.Empty<PlayerObservation>(),
        PlayerActionHistory = state.PlayerActionHistory?.Where(h => h != null).Select(h => h with { Amount = Finite(h.Amount) }).ToArray() ?? Array.Empty<ActionObservation>(),
        Warnings = state.Warnings?.ToArray() ?? Array.Empty<string>(), PotSize = Finite(state.PotSize), CallAmount = Finite(state.CallAmount), HeroStack = Finite(state.HeroStack),
        HeroCommittedBet = Finite(state.HeroCommittedBet), EffectiveStack = Finite(state.EffectiveStack), BigBlind = Finite(state.BigBlind),
        OpponentBetAmount = Finite(state.OpponentBetAmount), CardConfidence = Confidence(state.CardConfidence), ContextConfidence = Confidence(state.ContextConfidence), HeroActionConfidence = Confidence(state.HeroActionConfidence)
    };
}
