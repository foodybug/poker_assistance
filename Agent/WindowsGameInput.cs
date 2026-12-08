using System.Globalization;
using System.Runtime.InteropServices;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Vision;

namespace PokerAssistant.Agent;

public readonly record struct AgentWindowBounds(int Left, int Top, int Width, int Height);
public readonly record struct AgentWindowSnapshot(IntPtr Handle, uint ProcessId, AgentWindowBounds Bounds);

/// <summary>테스트에서는 이 경계를 대체하여 SendInput을 호출하지 않습니다.</summary>
public interface IWindowsGamePlatform
{
    bool TryGetTarget(AgentTarget target, out AgentWindowSnapshot snapshot, out string reason);
    bool IsPointOnTarget(AgentTarget target, int screenX, int screenY);
    bool Click(int screenX, int screenY);
    bool SelectAll();
    bool TypeText(string text);
}

/// <summary>이미 전경에 있는 지정 창에만 입력합니다. 창 활성화 API는 사용하지 않습니다.</summary>
public sealed class WindowsGameInput : IGameInput
{
    public static readonly UIntPtr InjectedInputTag = new(0x504B4153u);
    private readonly IWindowsGamePlatform _platform;
    private readonly Func<DateTime> _clock;
    private readonly object _sessionSync = new();
    private AgentTarget? _armedTarget;
    private AgentRunMode _armedMode;
    private long _generation;

    public WindowsGameInput() : this(new NativeWindowsGamePlatform()) { }
    public WindowsGameInput(IWindowsGamePlatform platform, Func<DateTime>? clock = null)
    {
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public Func<ExecutionRequest, CancellationToken, Task<ExecutionRequest?>>? RevalidateAsync { get; set; }
    /// <summary>입력칸을 다시 OCR한 값이 typedAmount와 일치할 때만 true입니다.</summary>
    public Func<ExecutionRequest, double, CancellationToken, Task<bool>>? AmountVerifierAsync { get; set; }

    internal void ArmSession(AgentTarget target, AgentRunMode mode)
    {
        lock (_sessionSync) { _armedTarget = target; _armedMode = mode; _generation++; }
    }
    internal void DisarmSession()
    {
        lock (_sessionSync) { _armedTarget = null; _generation++; }
    }

    public bool IsTargetReady(AgentTarget target, out string reason)
        => _platform.TryGetTarget(target, out _, out reason);

    public async Task<AgentExecutionResult> ExecuteAsync(ExecutionRequest request, AgentConfiguration configuration, CancellationToken cancellationToken)
    {
        bool inputSent = false;
        try
        {
            if (request.Mode == AgentRunMode.DryRun) return new(true, false, false, "모의 실행: OS 입력 없음");
            long generation;
            lock (_sessionSync)
            {
                if (_armedTarget != request.Target || _armedMode != request.Mode) return Fail("명시적으로 시작한 실제 실행 세션이 없습니다.");
                generation = _generation;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!_platform.TryGetTarget(request.Target, out var initial, out string reason)) return Fail(reason);
            var binding = configuration.Buttons.Where(button => button.Enabled && button.Action == request.Prediction.Action).ToArray();
            if (binding.Length != 1 || !TryPoint(initial.Bounds, binding[0].Bounds, out int actionX, out int actionY)) return Fail("행동 버튼의 좌표가 유효하지 않습니다.");
            if (AgentExecutionService.ValidateAction(request.State, request.Prediction, configuration) is { } invalid) return Fail(invalid);

            async Task<bool> RecheckAsync()
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_sessionSync) if (_generation != generation || _armedTarget != request.Target) return false;
                if (RevalidateAsync is { } revalidate)
                {
                    var fresh = await revalidate(request, cancellationToken).ConfigureAwait(false);
                    if (fresh == null || !AgentExecutionService.SameDecision(request, fresh)) return false;
                    request = fresh;
                }
                var age = _clock() - request.State.ObservedAtUtc;
                if (age < TimeSpan.Zero || age > configuration.MaximumFrameAge || !request.State.IsStable || !request.State.IsHeroTurn ||
                    request.State.Validate().Length > 0 || !ValidConfidence(request.State.CardConfidence) ||
                    !ValidConfidence(request.State.ContextConfidence) || !request.Prediction.CanExecute || !ValidConfidence(request.Prediction.Confidence) ||
                    request.Prediction.TrainingExamples < configuration.MinimumExamples || request.Prediction.SupportingExamples < 5 ||
                    request.State.AmountUnit != configuration.AmountUnit || AgentExecutionService.ValidateAction(request.State, request.Prediction, configuration) != null) return false;
                if (!_platform.TryGetTarget(request.Target, out var current, out _)) return false;
                return current == initial;
            }

            bool ValidConfidence(double value) => double.IsFinite(value) && value >= configuration.MinimumConfidence && value <= 1;

            bool PointReady(RectF region)
            {
                if (!TryPoint(initial.Bounds, region, out int x, out int y)) return false;
                // 중앙만 보이는 작은 팝업을 놓치지 않도록 ROI 내부의 네 모서리도 검사합니다.
                int left = initial.Bounds.Left + (int)(region.X * initial.Bounds.Width);
                int top = initial.Bounds.Top + (int)(region.Y * initial.Bounds.Height);
                int right = initial.Bounds.Left + (int)((region.X + region.Width) * initial.Bounds.Width) - 1;
                int bottom = initial.Bounds.Top + (int)((region.Y + region.Height) * initial.Bounds.Height) - 1;
                return _platform.IsPointOnTarget(request.Target, x, y) &&
                    _platform.IsPointOnTarget(request.Target, left, top) && _platform.IsPointOnTarget(request.Target, right, top) &&
                    _platform.IsPointOnTarget(request.Target, left, bottom) && _platform.IsPointOnTarget(request.Target, right, bottom);
            }

            if (request.Prediction.Action is PlayerActionType.Bet or PlayerActionType.Raise)
            {
                if (AmountVerifierAsync == null) return Fail("금액 입력 후 OCR 재확인 콜백이 없습니다.");
                if (!configuration.BetInputRegion.Enabled || !TryPoint(initial.Bounds, configuration.BetInputRegion.Bounds, out int inputX, out int inputY))
                    return Fail("금액 입력 영역이 유효하지 않습니다.");
                double typedAmount = request.Prediction.Amount!.Value;
                if (configuration.BetInputIsRaiseTo) typedAmount += request.State.HeroCommittedBet!.Value;
                if (!double.IsFinite(typedAmount) || typedAmount <= 0) return Fail("입력할 금액이 유효하지 않습니다.");
                string numericText = typedAmount.ToString("0.#################", CultureInfo.InvariantCulture);
                if (numericText.Length > 32 || !double.TryParse(numericText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double formattedAmount) || formattedAmount != typedAmount)
                    return Fail("입력칸에 금액을 정확한 숫자로 표현할 수 없습니다.");
                if (!await RecheckAsync().ConfigureAwait(false) || !PointReady(configuration.BetInputRegion.Bounds)) return Fail("금액 입력 전에 대상 또는 상태가 변경되었습니다.");
                inputSent = true;
                if (!_platform.Click(inputX, inputY)) return Fail("금액 입력칸 클릭에 실패했습니다.");
                if (!await RecheckAsync().ConfigureAwait(false) || !PointReady(configuration.BetInputRegion.Bounds)) return Fail("금액 입력 중 대상 또는 상태가 변경되었습니다.");
                if (!_platform.SelectAll()) return Fail("금액 선택에 실패했습니다.");
                if (!await RecheckAsync().ConfigureAwait(false) || !PointReady(configuration.BetInputRegion.Bounds)) return Fail("금액 입력 중 대상 또는 상태가 변경되었습니다.");
                if (!_platform.TypeText(numericText)) return Fail("금액 입력에 실패했습니다.");
                if (!await RecheckAsync().ConfigureAwait(false)) return Fail("금액 입력 후 대상 또는 상태가 변경되었습니다.");
                if (!await AmountVerifierAsync(request, typedAmount, cancellationToken).ConfigureAwait(false)) return Fail("입력한 금액과 OCR 재확인 결과가 일치하지 않습니다.");
            }

            if (!await RecheckAsync().ConfigureAwait(false) || !PointReady(binding[0].Bounds)) return Fail("행동 직전 대상 창·좌표·상태가 변경되었습니다.");
            cancellationToken.ThrowIfCancellationRequested();
            inputSent = true;
            if (!_platform.Click(actionX, actionY)) return Fail("행동 버튼 클릭에 실패했습니다.");
            return new(true, true, true, "입력을 전달했습니다. 실제 게임 상태의 변화를 기다립니다.");
        }
        catch (OperationCanceledException) { return Fail("취소되어 추가 입력을 중지했습니다."); }
        catch (Exception ex) { return Fail("입력 오류: " + ex.Message); }

        AgentExecutionResult Fail(string message) => new(false, inputSent, inputSent, message);
    }

    private static bool TryPoint(AgentWindowBounds window, RectF region, out int x, out int y)
    {
        x = y = 0;
        if (!AgentExecutionService.ValidRegion(region) || window.Width < 20 || window.Height < 20 || region.Width * window.Width < 4 || region.Height * window.Height < 4) return false;
        x = Math.Clamp(window.Left + (int)((region.X + region.Width / 2) * window.Width), window.Left, window.Left + window.Width - 1);
        y = Math.Clamp(window.Top + (int)((region.Y + region.Height / 2) * window.Height), window.Top, window.Top + window.Height - 1);
        return true;
    }

    private sealed class NativeWindowsGamePlatform : IWindowsGamePlatform
    {
        public bool TryGetTarget(AgentTarget target, out AgentWindowSnapshot snapshot, out string reason)
        {
            snapshot = default;
            reason = "대상 창이 유효하지 않습니다.";
            if (target.Handle == IntPtr.Zero || target.ProcessId == 0 || !IsWindow(target.Handle) || !IsWindowVisible(target.Handle) || IsIconic(target.Handle)) return false;
            GetWindowThreadProcessId(target.Handle, out uint processId);
            if (processId != target.ProcessId) { reason = "대상 창의 프로세스가 변경되었습니다."; return false; }
            var foreground = GetForegroundWindow();
            if (foreground != target.Handle && GetAncestor(foreground, 2) != target.Handle) { reason = "대상 게임 창으로 직접 돌아가야 합니다."; return false; }
            if (!ScreenCaptureService.GetWindowBounds(target.Handle, out var rectangle) || rectangle.Width < 20 || rectangle.Height < 20) return false;
            snapshot = new(target.Handle, processId, new(rectangle.Left, rectangle.Top, rectangle.Width, rectangle.Height));
            reason = "";
            return true;
        }
        public bool IsPointOnTarget(AgentTarget target, int screenX, int screenY)
        {
            IntPtr window = WindowFromPoint(new NativePoint { X = screenX, Y = screenY });
            return window == target.Handle || window != IntPtr.Zero && GetAncestor(window, 2) == target.Handle;
        }
        public bool Click(int screenX, int screenY)
        {
            int left = GetSystemMetrics(76), top = GetSystemMetrics(77), width = GetSystemMetrics(78), height = GetSystemMetrics(79);
            if (width <= 1 || height <= 1 || screenX < left || screenY < top || screenX >= left + width || screenY >= top + height) return false;
            int x = (int)Math.Round((screenX - left) * 65535.0 / (width - 1)), y = (int)Math.Round((screenY - top) * 65535.0 / (height - 1));
            return Send(new[] { Mouse(x, y, 0x0001 | 0x8000 | 0x4000), Mouse(0, 0, 0x0002), Mouse(0, 0, 0x0004) });
        }
        public bool SelectAll() => Send(new[] { Key(0x11, 0, 0), Key(0x41, 0, 0), Key(0x41, 0, 0x0002), Key(0x11, 0, 0x0002) });
        public bool TypeText(string text)
        {
            if (text.Length == 0 || text.Any(character => !(char.IsAsciiDigit(character) || character == '.'))) return false;
            return Send(text.SelectMany(character => new[] { Key(0, character, 0x0004), Key(0, character, 0x0004 | 0x0002) }).ToArray());
        }
        private static bool Send(NativeInput[] inputs)
        {
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
            if (sent > 0 && sent < inputs.Length)
            {
                // 일부만 전달된 경우 누른 상태의 버튼/수정키만 해제합니다. 행동 입력은 재시도하지 않습니다.
                var releases = new List<NativeInput>();
                if (inputs.Any(input => input.Type == 0 && (input.Union.Mouse.Flags & 0x0002) != 0)) releases.Add(Mouse(0, 0, 0x0004));
                if (inputs.Any(input => input.Type == 1 && input.Union.Keyboard.VirtualKey == 0x11))
                { releases.Add(Key(0x41, 0, 0x0002)); releases.Add(Key(0x11, 0, 0x0002)); }
                var last = inputs[(int)sent - 1];
                if (last.Type == 1 && (last.Union.Keyboard.Flags & 0x0004) != 0 && (last.Union.Keyboard.Flags & 0x0002) == 0)
                    releases.Add(Key(0, last.Union.Keyboard.Scan, 0x0004 | 0x0002));
                if (releases.Count > 0) SendInput((uint)releases.Count, releases.ToArray(), Marshal.SizeOf<NativeInput>());
            }
            return sent == inputs.Length;
        }
        private static NativeInput Mouse(int x, int y, uint flags) => new() { Type = 0, Union = new InputUnion { Mouse = new MouseInput { X = x, Y = y, Flags = flags, ExtraInfo = InjectedInputTag } } };
        private static NativeInput Key(ushort virtualKey, ushort scan, uint flags) => new() { Type = 1, Union = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = virtualKey, Scan = scan, Flags = flags, ExtraInfo = InjectedInputTag } } };

        [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct NativeInput { public uint Type; public InputUnion Union; }
        [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyboardInput Keyboard; }
        [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr ExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort VirtualKey, Scan; public uint Flags, Time; public UIntPtr ExtraInfo; }
        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    }
}
