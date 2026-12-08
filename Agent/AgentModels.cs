using PokerAssistant.Config;
using PokerAssistant.Core;

namespace PokerAssistant.Agent;

public enum AgentRunMode { DryRun, ConfirmEach, Automatic }
public enum PlaySource { HumanClick, ManualLabel, Agent, Simulation }
public enum PlayConfirmation { Pending, Confirmed, Rejected }

public record RecordedPlay
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid SessionId { get; init; }
    public string HandId { get; init; } = "";
    public string DecisionId { get; init; } = "";
    public string ProfileName { get; init; } = "";
    public DateTime RecordedAtUtc { get; init; } = DateTime.UtcNow;
    public TableState Before { get; init; } = new();
    public TableState? After { get; init; }
    public PlayerActionType Action { get; init; }
    /// <summary>이번 행동으로 추가 투입한 금액입니다. 레이즈는 콜을 포함합니다.</summary>
    public double? Amount { get; init; }
    public PlaySource Source { get; init; }
    public PlayConfirmation Confirmation { get; init; }
    public string Note { get; init; } = "";
}

public record LearnedAction
{
    public PlayerActionType Action { get; init; }
    public double? Amount { get; init; }
    public double Confidence { get; init; }
    public double Similarity { get; init; }
    public int SupportingExamples { get; init; }
    public int TrainingExamples { get; init; }
    public bool CanExecute { get; init; }
    public string Reason { get; init; } = "";
    public string ModelId { get; init; } = "";
    public IReadOnlyDictionary<PlayerActionType, double> Probabilities { get; init; } = new Dictionary<PlayerActionType, double>();
}

public record TrainingReport
{
    public bool Success { get; init; }
    public string ModelId { get; init; } = "";
    public int TrainingCount { get; init; }
    public int ValidationCount { get; init; }
    public double? ValidationAccuracy { get; init; }
    public DateTime TrainedAtUtc { get; init; } = DateTime.UtcNow;
    public string Message { get; init; } = "";
}

public class AgentButtonBinding
{
    public PlayerActionType Action { get; set; }
    public bool Enabled { get; set; }
    public RectF Bounds { get; set; } = RectF.Zero;
}

public class AgentConfiguration
{
    public List<AgentButtonBinding> Buttons { get; set; } = new();
    public OcrRegionConfig BetInputRegion { get; set; } = new();
    /// <summary>게임의 금액 입력칸이 현재 스트리트 총액(raise to)인지 여부입니다.</summary>
    public bool BetInputIsRaiseTo { get; set; } = true;
    public double MinimumConfidence { get; set; } = .8;
    public int MinimumExamples { get; set; } = 20;
    public double MaximumActionAmount { get; set; } = 0;
    public int MaximumActionsPerSession { get; set; } = 100;
    public bool AllowAllIn { get; set; }
    public TimeSpan MaximumFrameAge { get; set; } = TimeSpan.FromSeconds(2);
    public string ProfileName { get; set; } = "";
    public string AmountUnit { get; set; } = "칩";
}

public record AgentTarget(IntPtr Handle, string ProfileName, long Version)
{
    public uint ProcessId { get; init; }
}
public record ExecutionRequest(string DecisionId, AgentTarget Target, TableState State,
    LearnedAction Prediction, AgentRunMode Mode);
public record AgentExecutionResult(bool Success, bool InputSent, bool AwaitingObservation, string Message);

public interface IGameInput
{
    /// <summary>현재 전경/좌표/가림을 검사합니다. 대상 창을 강제로 전경으로 바꾸지 않습니다.</summary>
    bool IsTargetReady(AgentTarget target, out string reason);
    Task<AgentExecutionResult> ExecuteAsync(ExecutionRequest request, AgentConfiguration configuration, CancellationToken cancellationToken);
}

public record ObservedHumanClick(int ScreenX, int ScreenY, IntPtr WindowHandle, DateTime AtUtc, bool IsInjected);
