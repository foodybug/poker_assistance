using PokerAssistant.Config;
using PokerAssistant.Core;

namespace PokerAssistant.Agent;

/// <summary>모델의 제안을 입력으로 바꾸기 전에 세션·상태·금액·중복 실행을 검사합니다.</summary>
public sealed class AgentExecutionService
{
    private readonly IGameInput _input;
    private readonly Func<DateTime> _clock;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _executionGate = new(1, 1);
    private readonly HashSet<string> _usedDecisions = new(StringComparer.Ordinal);
    private CancellationTokenSource _sessionCancellation = new();
    private AgentTarget? _target;
    private AgentConfiguration _configuration = new();
    private AgentRunMode _mode = AgentRunMode.DryRun;
    private bool _armed;
    private long _sessionVersion;
    private int _actionsSent;
    private ExecutionRequest? _pending;
    private ExecutionRequest? _awaitingObservation;
    private DateTime _sentAt;
    private string _stopReason = "실행 세션이 시작되지 않았습니다.";
    private string _lastStatus = "실행 세션이 시작되지 않았습니다.";

    public AgentExecutionService(IGameInput input, Func<DateTime>? clock = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>null을 반환하면 해당 실행을 취소합니다. 최신 프레임으로 같은 결정을 재검증합니다.</summary>
    public Func<ExecutionRequest, CancellationToken, Task<ExecutionRequest?>>? RevalidateAsync { get; set; }
    public bool IsArmed { get { lock (_sync) return _armed; } }
    public AgentRunMode Mode { get { lock (_sync) return _mode; } }
    public ExecutionRequest? Pending { get { lock (_sync) return _pending; } }
    public bool AwaitingObservation { get { lock (_sync) return _awaitingObservation != null; } }
    public int ActionsSent { get { lock (_sync) return _actionsSent; } }
    public int ActionsExecuted => ActionsSent;
    public AgentTarget? Target { get { lock (_sync) return _target; } }
    public string LastStatus { get { lock (_sync) return _lastStatus; } }
    public string StopReason { get { lock (_sync) return _stopReason; } }

    public bool Arm(AgentTarget target, AgentConfiguration configuration, AgentRunMode mode, bool explicitSessionArm = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(configuration);
        Disarm("새 실행 세션을 준비합니다.");
        string? invalid = ValidateConfiguration(target, configuration, mode, explicitSessionArm);
        if (invalid != null) { lock (_sync) _stopReason = invalid; return false; }
        lock (_sync)
        {
            _sessionCancellation = new CancellationTokenSource();
            _target = target;
            _configuration = CopyConfiguration(configuration);
            _mode = mode;
            _armed = true;
            _actionsSent = 0;
            _usedDecisions.Clear();
            _pending = _awaitingObservation = null;
            _stopReason = "";
            _lastStatus = mode == AgentRunMode.DryRun ? "모의 실행 세션" : "실제 입력 세션 시작: 게임 창으로 직접 돌아가세요.";
            _sessionVersion++;
            if (_input is WindowsGameInput windows) windows.ArmSession(target, mode);
            return true;
        }
    }

    public void Disarm(string reason)
    {
        lock (_sync)
        {
            _armed = false;
            _pending = null;
            _stopReason = reason;
            _lastStatus = reason;
            _sessionVersion++;
            _sessionCancellation.Cancel();
            if (_input is WindowsGameInput windows) windows.DisarmSession();
        }
    }

    public Task<AgentExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken = default)
        => TrackResultAsync(ExecuteCoreAsync(request, false, cancellationToken));

    /// <summary>UI의 명시적 승인 버튼에서만 호출합니다. 자동 폴링은 이 메서드를 호출하지 않습니다.</summary>
    public Task<AgentExecutionResult> ConfirmPendingAsync(string decisionId, CancellationToken cancellationToken = default)
    {
        ExecutionRequest? request;
        lock (_sync) request = _pending?.DecisionId == decisionId ? _pending : null;
        return TrackResultAsync(request == null ? Task.FromResult(Reject("승인할 결정이 없거나 이미 처리되었습니다.")) : ExecuteCoreAsync(request, true, cancellationToken));
    }

    private async Task<AgentExecutionResult> TrackResultAsync(Task<AgentExecutionResult> execution)
    {
        var result = await execution.ConfigureAwait(false);
        lock (_sync) _lastStatus = result.Message;
        return result;
    }

    /// <summary>실행 뒤 실제로 턴이 종료된 최신 관측만 다음 실행을 허용합니다.</summary>
    public bool Observe(TableState state, AgentTarget target)
    {
        lock (_sync)
        {
            if (_awaitingObservation == null || target != _awaitingObservation.Target || !state.IsStable ||
                state.ObservedAtUtc <= _sentAt || !IsFresh(state, _configuration) || state.IsHeroTurn) return false;
            _awaitingObservation = null;
            return true;
        }
    }

    private async Task<AgentExecutionResult> ExecuteCoreAsync(ExecutionRequest request, bool confirmed, CancellationToken cancellationToken)
    {
        bool entered = false;
        try
        {
            await _executionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            AgentConfiguration configuration;
            long version;
            CancellationToken sessionToken;
            lock (_sync)
            {
                string? invalid = ValidateRequest(request, confirmed && RevalidateAsync != null);
                if (invalid != null) return Reject(invalid);
                if (confirmed && (_pending?.DecisionId != request.DecisionId || _mode != AgentRunMode.ConfirmEach))
                    return Reject("승인은 현재 대기 중인 결정 한 건에만 적용됩니다.");
                if (!confirmed && _pending != null) return Reject("이전 결정의 사용자 승인을 기다리고 있습니다.");
                if (_mode == AgentRunMode.ConfirmEach && !confirmed)
                {
                    _pending = Snapshot(request);
                    return new(false, false, false, "한 번 실행하려면 사용자 승인이 필요합니다.");
                }
                if (confirmed) _pending = null;
                configuration = _configuration;
                version = _sessionVersion;
                sessionToken = _sessionCancellation.Token;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionToken);
            var token = linked.Token;
            token.ThrowIfCancellationRequested();
            request = Snapshot(request);
            if (RevalidateAsync is { } revalidate)
            {
                var fresh = await revalidate(request, token).ConfigureAwait(false);
                if (fresh == null || !SameDecision(request, fresh)) return Reject("실행 직전 상태가 바뀌어 결정을 취소했습니다.");
                request = Snapshot(fresh);
            }
            lock (_sync)
            {
                if (version != _sessionVersion) return Reject("실행 세션이 변경되었습니다.");
                string? invalid = ValidateRequest(request);
                if (invalid != null) return Reject(invalid);
                _usedDecisions.Add(request.DecisionId);
                if (_mode == AgentRunMode.DryRun)
                    return new(true, false, false, $"모의 실행: {request.Prediction.Action}, 실제 입력 0회");
            }
            token.ThrowIfCancellationRequested();
            if (!_input.IsTargetReady(request.Target, out string reason))
                return Reject($"대상 창이 입력 준비 상태가 아닙니다: {reason}");

            var result = await _input.ExecuteAsync(request, configuration, token).ConfigureAwait(false);
            lock (_sync)
            {
                if (result.InputSent)
                {
                    _actionsSent++;
                    _awaitingObservation = request;
                    _sentAt = _clock();
                }
                if (!result.Success) Disarm("입력 실패로 실행을 중지했습니다. 자동으로 재시도하지 않습니다. " + result.Message);
            }
            return result with { AwaitingObservation = result.InputSent };
        }
        catch (OperationCanceledException)
        {
            Disarm("취소되어 실행을 중지했습니다. 자동으로 재시도하지 않습니다.");
            return Reject("실행이 취소되었습니다.");
        }
        catch (Exception ex)
        {
            Disarm("입력 오류로 실행을 중지했습니다. 자동으로 재시도하지 않습니다.");
            return Reject("실행 오류: " + ex.Message);
        }
        finally { if (entered) _executionGate.Release(); }
    }

    private string? ValidateRequest(ExecutionRequest request, bool allowFreshRevalidation = false)
    {
        if (!_armed) return _stopReason.Length > 0 ? _stopReason : "실행 세션이 비활성 상태입니다.";
        if (string.IsNullOrWhiteSpace(request.DecisionId)) return "결정 ID가 없습니다.";
        if (_target != request.Target || request.Mode != _mode) return "대상 창·프로필·버전 또는 실행 모드가 세션과 다릅니다.";
        if (_awaitingObservation != null) return "이전 입력이 게임에 반영되었는지 관측 중입니다.";
        if (_usedDecisions.Contains(request.DecisionId)) return "이미 처리한 결정입니다. 재실행하지 않습니다.";
        if (_actionsSent >= _configuration.MaximumActionsPerSession) return "세션의 최대 행동 횟수에 도달했습니다.";
        if (!request.State.IsStable || !request.State.IsHeroTurn) return "안정적으로 확인된 내 턴이 아닙니다.";
        if (!allowFreshRevalidation && !IsFresh(request.State, _configuration)) return "프레임이 오래되었거나 시각이 유효하지 않습니다.";
        var errors = request.State.Validate();
        if (errors.Length > 0) return string.Join(" ", errors);
        double threshold = _configuration.MinimumConfidence;
        if (!FiniteAtLeast(request.State.CardConfidence, threshold) || !FiniteAtLeast(request.State.ContextConfidence, threshold))
            return "카드 또는 상황 인식의 신뢰도가 부족합니다.";
        if (!request.Prediction.CanExecute || !FiniteAtLeast(request.Prediction.Confidence, threshold)) return "학습 모델의 실행 신뢰도가 부족합니다.";
        if (request.Prediction.TrainingExamples < _configuration.MinimumExamples) return "확인된 전체 학습 샘플이 부족합니다.";
        if (request.Prediction.SupportingExamples < 5) return "확인된 유사 플레이 지지 사례가 부족합니다.";
        if (string.IsNullOrWhiteSpace(request.Prediction.ModelId)) return "검증된 학습 모델 ID가 없습니다.";
        if (request.State.HeroStack is not > 0 || !double.IsFinite(request.State.HeroStack.Value)) return "내 스택을 확인해야 합니다.";
        if (!string.Equals(request.State.AmountUnit, _configuration.AmountUnit, StringComparison.Ordinal)) return "관측 금액 단위가 실행 설정과 다릅니다.";
        if (_configuration.Buttons.Count(button => button.Enabled && button.Action == request.Prediction.Action) != 1)
            return "해당 행동의 버튼 영역을 정확히 하나 지정해야 합니다.";
        return ValidateAction(request.State, request.Prediction, _configuration);
    }

    internal static string? ValidateAction(TableState state, LearnedAction prediction, AgentConfiguration configuration)
    {
        if (!DecisionFeatures.TryValidateAction(state, prediction.Action, prediction.Amount, out string legality)) return legality;
        var action = prediction.Action;
        if (!Enum.IsDefined(action) || action == PlayerActionType.Unknown) return "알 수 없는 행동입니다.";
        if (prediction.Amount.HasValue && (!double.IsFinite(prediction.Amount.Value) || prediction.Amount < 0)) return "행동 금액이 유효하지 않습니다.";
        double call = state.CallAmount ?? double.NaN;
        if (action == PlayerActionType.Check && call != 0) return "콜 금액이 있으면 체크할 수 없습니다.";
        if (action is PlayerActionType.Fold or PlayerActionType.Check)
            return prediction.Amount is > 0 ? "폴드·체크에 금액을 입력할 수 없습니다." : null;
        if (state.HeroStack is not > 0 || !double.IsFinite(state.HeroStack.Value)) return "실행 전 내 스택을 확인해야 합니다.";
        double stack = state.HeroStack.Value;
        double amount = action switch
        {
            PlayerActionType.Call => Math.Min(call, stack),
            PlayerActionType.AllIn => stack,
            _ => prediction.Amount ?? double.NaN
        };
        if (!double.IsFinite(amount) || amount <= 0 || amount > stack + 1e-6) return "행동 금액이 스택 범위에 맞지 않습니다.";
        if (amount > configuration.MaximumActionAmount + 1e-6) return "한 번의 행동 금액 상한을 초과합니다.";
        if ((action == PlayerActionType.AllIn || amount >= stack - 1e-6) && !configuration.AllowAllIn) return "올인 실행이 허용되지 않았습니다.";
        if (action == PlayerActionType.Call && (call <= 0 || prediction.Amount.HasValue && Math.Abs(prediction.Amount.Value - amount) > 1e-6))
            return "학습한 콜 금액과 현재 필요한 금액이 다릅니다.";
        if (action == PlayerActionType.Bet && call > 0) return "콜해야 하는 상황에서는 베팅 대신 레이즈를 사용해야 합니다.";
        if (action == PlayerActionType.Raise && (call <= 0 || amount <= call)) return "레이즈 금액은 현재 콜 금액보다 커야 합니다.";
        if (action is PlayerActionType.Bet or PlayerActionType.Raise)
        {
            if (!configuration.BetInputRegion.Enabled || !ValidRegion(configuration.BetInputRegion.Bounds)) return "금액 입력 영역을 지정해야 합니다.";
            if (configuration.BetInputIsRaiseTo && (state.HeroCommittedBet is null || state.HeroCommittedBet < 0 || !double.IsFinite(state.HeroCommittedBet.Value)))
                return "현재 스트리트의 기존 투입 금액을 확인해야 합니다.";
        }
        return null;
    }

    private bool IsFresh(TableState state, AgentConfiguration configuration)
    {
        TimeSpan age = _clock() - state.ObservedAtUtc;
        return age >= TimeSpan.Zero && age <= configuration.MaximumFrameAge;
    }

    private static bool FiniteAtLeast(double value, double threshold) => double.IsFinite(value) && value >= threshold && value <= 1;
    internal static bool ValidRegion(RectF region) => float.IsFinite(region.X) && float.IsFinite(region.Y) && float.IsFinite(region.Width) && float.IsFinite(region.Height) &&
        region.X >= 0 && region.Y >= 0 && region.Width > 0 && region.Height > 0 && region.X + region.Width <= 1 && region.Y + region.Height <= 1;

    private static string? ValidateConfiguration(AgentTarget target, AgentConfiguration configuration, AgentRunMode mode, bool explicitSessionArm)
    {
        if (!Enum.IsDefined(mode)) return "실행 모드가 유효하지 않습니다.";
        if (mode != AgentRunMode.DryRun && !explicitSessionArm) return "실제 입력에는 이번 세션의 명시적 실행 승인이 필요합니다.";
        if (target.Handle == IntPtr.Zero || target.ProcessId == 0 || string.IsNullOrWhiteSpace(target.ProfileName) || target.Version < 0) return "유효한 대상 창과 프로세스를 지정해야 합니다.";
        if (configuration.ProfileName != target.ProfileName) return "설정과 대상 창의 프로필이 다릅니다.";
        if (!double.IsFinite(configuration.MinimumConfidence) || configuration.MinimumConfidence is < .5 or > 1 || configuration.MinimumExamples < 1 ||
            !double.IsFinite(configuration.MaximumActionAmount) || configuration.MaximumActionAmount < 0 || configuration.MaximumActionsPerSession < 1 ||
            configuration.MaximumFrameAge <= TimeSpan.Zero || configuration.MaximumFrameAge > TimeSpan.FromSeconds(5)) return "실행 한도·신뢰도 설정이 유효하지 않습니다.";
        if (configuration.Buttons.Any(button => button.Enabled && (!Enum.IsDefined(button.Action) || button.Action == PlayerActionType.Unknown || !ValidRegion(button.Bounds))))
            return "행동 버튼의 영역이 유효하지 않습니다.";
        return null;
    }

    internal static bool SameDecision(ExecutionRequest before, ExecutionRequest after) =>
        before.DecisionId == after.DecisionId && before.Target == after.Target && before.Mode == after.Mode &&
        before.Prediction.Action == after.Prediction.Action && before.Prediction.Amount == after.Prediction.Amount && before.Prediction.ModelId == after.Prediction.ModelId &&
        SameCards(before.State.HeroCards, after.State.HeroCards) && SameCards(before.State.BoardCards, after.State.BoardCards) &&
        before.State.PotSize == after.State.PotSize && before.State.CallAmount == after.State.CallAmount && before.State.HeroStack == after.State.HeroStack &&
        before.State.HeroCommittedBet == after.State.HeroCommittedBet && before.State.HeroSeatIndex == after.State.HeroSeatIndex &&
        before.State.BigBlind == after.State.BigBlind && before.State.AmountUnit == after.State.AmountUnit &&
        before.State.EffectiveStack == after.State.EffectiveStack && before.State.HeroPosition == after.State.HeroPosition && before.State.OpponentCount == after.State.OpponentCount &&
        before.State.LastOpponentAction == after.State.LastOpponentAction && before.State.OpponentBetAmount == after.State.OpponentBetAmount &&
        before.State.ActionHistory.OrderBy(history => history.ObservedAtUtc).Select(history => (history.SeatIndex, history.IsHero, history.Action, history.Amount, history.Street))
            .SequenceEqual(after.State.ActionHistory.OrderBy(history => history.ObservedAtUtc).Select(history => (history.SeatIndex, history.IsHero, history.Action, history.Amount, history.Street))) &&
        before.State.Opponents.OrderBy(player => player.SeatIndex).Select(player => (player.SeatIndex, player.IsHero, player.IsActive, player.Action, player.BetAmount, player.Stack))
            .SequenceEqual(after.State.Opponents.OrderBy(player => player.SeatIndex).Select(player => (player.SeatIndex, player.IsHero, player.IsActive, player.Action, player.BetAmount, player.Stack)));

    private static bool SameCards(IReadOnlyList<Card> first, IReadOnlyList<Card> second) => first.OrderBy(card => card.Rank).ThenBy(card => card.Suit)
        .SequenceEqual(second.OrderBy(card => card.Rank).ThenBy(card => card.Suit));

    private static AgentConfiguration CopyConfiguration(AgentConfiguration source) => new()
    {
        Buttons = source.Buttons.Select(button => new AgentButtonBinding { Action = button.Action, Enabled = button.Enabled, Bounds = button.Bounds with { } }).ToList(),
        BetInputRegion = new OcrRegionConfig { Enabled = source.BetInputRegion.Enabled, Bounds = source.BetInputRegion.Bounds with { }, MinimumConfidence = source.BetInputRegion.MinimumConfidence },
        BetInputIsRaiseTo = source.BetInputIsRaiseTo, MinimumConfidence = source.MinimumConfidence, MinimumExamples = source.MinimumExamples,
        MaximumActionAmount = source.MaximumActionAmount, MaximumActionsPerSession = source.MaximumActionsPerSession, AllowAllIn = source.AllowAllIn,
        MaximumFrameAge = source.MaximumFrameAge, ProfileName = source.ProfileName, AmountUnit = source.AmountUnit
    };

    private static ExecutionRequest Snapshot(ExecutionRequest request) => request with
    {
        State = request.State with { HeroCards = request.State.HeroCards.ToArray(), BoardCards = request.State.BoardCards.ToArray(),
            Opponents = request.State.Opponents.ToArray(), ActionHistory = request.State.ActionHistory.ToArray(),
            Players = request.State.Players?.ToArray() ?? Array.Empty<PlayerObservation>(),
            PlayerActionHistory = request.State.PlayerActionHistory?.ToArray() ?? Array.Empty<ActionObservation>(),
            Warnings = request.State.Warnings.ToArray() },
        Prediction = request.Prediction with { Probabilities = request.Prediction.Probabilities.ToDictionary(pair => pair.Key, pair => pair.Value) }
    };

    private static AgentExecutionResult Reject(string message) => new(false, false, false, message);
}
