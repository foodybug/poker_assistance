using System.Drawing;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Engine;
using PokerAssistant.Vision;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;

namespace PokerAssistant;

public partial class MainWindow
{
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private readonly SemaphoreSlim _visionGate = new(1, 1);
    private readonly TableContextRecognitionService _contextRecognition = new();
    private readonly TableStateTracker _stateTracker = new();
    private readonly System.Windows.Threading.DispatcherTimer _inputDebounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly System.Windows.Threading.DispatcherTimer _freshnessTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private TableState _latestState = new();
    private int _requestVersion;
    private int _targetVersion;
    private int _trackerVersion = -1;
    private bool _applyingInputs;
    private bool _closing;
    private bool _manualSession;
    private bool _pendingManualCapture;
    private int _pendingManualAttempt;

    private record FrameReadout(TableState State, TableState RawState, string Diagnostics, BitmapSource? Hero,
        BitmapSource? Board, BitmapSource? Gauge, BitmapSource? Pot);

    private void InitializeAnalysisControls()
    {
        _inputDebounce.Tick += (_, _) => { _inputDebounce.Stop(); RunAnalysis(); };
        _freshnessTimer.Tick += (_, _) =>
        {
            if (!_closing && !(ManualCardsCheck.IsChecked == true && ManualContextCheck.IsChecked == true) &&
                DateTime.UtcNow - _latestState.ObservedAtUtc > TimeSpan.FromSeconds(5))
                ShowWaiting("화면 정보가 오래되었습니다. 다시 캡처하세요.");
        };
        _freshnessTimer.Start();
        ManualContextCheck.Checked += AnalysisMode_Changed;
        ManualContextCheck.Unchecked += AnalysisMode_Changed;
        ManualCardsCheck.Checked += AnalysisMode_Changed;
        ManualCardsCheck.Unchecked += AnalysisMode_Changed;
        BigBlindDisplayCheck.IsChecked = _profileManager.CurrentProfile.AmountsDisplayedInBigBlinds;
        BigBlindDisplayCheck.Checked += AmountUnit_Changed;
        BigBlindDisplayCheck.Unchecked += AmountUnit_Changed;
        OpponentActionComboBox.SelectionChanged += PotSettings_Changed;
        ShowWaiting("게임 창과 인식 영역을 지정하세요. 미확인 정보는 수동 입력할 수 있습니다.");
    }

    private void LoadSmokeTestState()
    {
        _applyingInputs = true;
        _currentHeroCards = new() { new(Rank.Ace, Suit.Spades), new(Rank.King, Suit.Spades) };
        _currentBoardCards = new() { new(Rank.Queen, Suit.Spades), new(Rank.Jack, Suit.Hearts), new(Rank.Two, Suit.Spades) };
        ManualCardsCheck.IsChecked = ManualContextCheck.IsChecked = true;
        PotSizeInput.Text = "40"; CallAmountInput.Text = "10"; HeroStackInput.Text = "100";
        EffectiveStackInput.Text = "80"; BigBlindInput.Text = "2"; OpponentCountInput.Text = "2"; OpponentBetInput.Text = "10";
        SelectComboValue(PositionComboBox, "BTN"); SelectComboValue(OpponentActionComboBox, "Bet");
        _manualSession = true;
        _applyingInputs = false;
        RunAnalysis();
    }

    private void ResetObservedState()
    {
        InvalidateAgentTarget("대상·프로필·인식 영역이 변경되어 에이전트를 중지했습니다.");
        _targetVersion++;
        _requestVersion++;
        _latestState = new();
        _manualSession = false;
        if (ManualCardsCheck.IsChecked != true)
        {
            _currentHeroCards.Clear();
            _currentBoardCards.Clear();
            RenderCards();
        }
        ShowWaiting("대상 또는 영역이 변경되어 화면을 다시 확인하고 있습니다.");
    }

    private async Task CaptureAndAnalyzeAsync(bool manual = false, Bitmap? suppliedFrame = null, DateTime? frameCapturedAtUtc = null, int confirmationAttempt = 0)
    {
        if (!manual && ManualCardsCheck.IsChecked == true && ManualContextCheck.IsChecked == true)
        {
            suppliedFrame?.Dispose();
            return;
        }
        if (_closing || _selectingWindow) { suppliedFrame?.Dispose(); return; }
        if (!await _captureGate.WaitAsync(0))
        {
            suppliedFrame?.Dispose();
            if (manual) { _pendingManualCapture = true; _pendingManualAttempt = confirmationAttempt; _requestVersion++; }
            return;
        }
        int version = ++_requestVersion;
        int targetVersion = _targetVersion;
        var detector = _turnDetector;
        bool manualCards = ManualCardsCheck.IsChecked == true;
        var manualHero = manualCards ? _currentHeroCards.ToArray() : null;
        var manualBoard = manualCards ? _currentBoardCards.ToArray() : null;
        bool retryManual = false;
        // 보정 중에 프로필이 바뀌더라도 한 프레임은 동일한 좌표로 읽습니다.
        var profile = JsonSerializer.Deserialize<GameProfile>(JsonSerializer.Serialize(_profileManager.CurrentProfile))!;
        try
        {
            var readout = await Task.Run(() =>
            {
                _visionGate.Wait();
                try
                {
                if (_closing || targetVersion != Volatile.Read(ref _targetVersion)) return null;
                using var frame = suppliedFrame ?? detector?.CaptureCurrentTarget();
                if (frame == null) return null;
                DateTime capturedAtUtc = suppliedFrame == null ? DateTime.UtcNow : frameCapturedAtUtc ?? DateTime.UtcNow;
                if (_trackerVersion != targetVersion)
                {
                    _stateTracker.Reset();
                    _trackerVersion = targetVersion;
                }
                var cards = CardRecognitionEngine.RecognizeTableState(frame, profile);
                var context = _contextRecognition.Recognize(frame, profile);
                var observation = TableObservationAssembler.Compose(context, cards, capturedAtUtc, manualHero, manualBoard);
                if (_closing || targetVersion != Volatile.Read(ref _targetVersion)) return null;
                var state = _stateTracker.Update(observation);
                return new FrameReadout(state, observation, cards.DiagnosticDetails,
                    CropPreview(frame, profile.HeroCardsRegion), CropPreview(frame, profile.BoardCardsRegion),
                    CropPreview(frame, profile.TimerGaugeRegion), CropPreview(frame, profile.PotRegion));
                }
                finally { _visionGate.Release(); }
            });
            if (_closing || version != _requestVersion || targetVersion != _targetVersion) return;
            if (readout == null)
            {
                _latestState = new();
                ShowWaiting("선택한 창의 화면을 읽지 못했습니다. 최소화·다른 창의 가림을 해제하고, 게임은 창 모드로 표시한 뒤 다시 캡처하세요.");
                PeriodicStatusText.Text = "창은 지정되었으나 화면 캡처 실패 · 창 모드와 가림 상태를 확인하세요.";
                return;
            }
            _latestState = readout.State;
            _manualSession = manual;
            ObservePersonalPlay(readout.State, readout.RawState);
            retryManual = manual && confirmationAttempt < 2 && (!readout.State.IsStable || readout.State.ContextConfidence == 0);
            HeroPreviewImage.Source = readout.Hero;
            BoardPreviewImage.Source = readout.Board;
            GaugePreviewImage.Source = readout.Gauge;
            PotPreviewImage.Source = readout.Pot;
            HeroInspectText.Text = $"{string.Join(" ", readout.State.HeroCards)} · 신뢰도 {readout.State.CardConfidence:P0}";
            HeroInspectText.ToolTip = readout.Diagnostics;
            BoardInspectText.Text = $"보드 {readout.State.BoardCards.Count}장 · {(readout.State.IsStable ? "프레임 일치" : "재확인 중")}";
            PotInspectText.Text = readout.State.PotSize.HasValue ? $"팟 {readout.State.PotSize:0.##} {readout.State.AmountUnit}" : "팟 미확인";
            TimerInspectText.Text = readout.State.IsHeroTurn ? "내 턴 관측" : "내 턴 재확인 중";
            if (ManualContextCheck.IsChecked != true) ApplyObservedInputs(readout.State);
            await AnalyzeStateAsync(ReadEffectiveState(manual), version);
            if (!_closing && version == _requestVersion) await HandleAgentObservationAsync(readout.State, readout.RawState);
            if (!_closing && version == _requestVersion)
                PeriodicStatusText.Text = $"화면 확인 {DateTime.Now:HH:mm:ss} · {(readout.State.IsStable ? "카드 안정" : "다음 프레임 확인 중")}";
        }
        catch (Exception ex)
        {
            StopAgentSession("화면 분석 오류로 실행을 중지했습니다.");
            LogStartup($"[Analysis] {ex}");
            if (!_closing && version == _requestVersion) ShowWaiting($"화면 분석 실패: {ex.Message}");
        }
        finally
        {
            _captureGate.Release();
            if (_pendingManualCapture && !_closing)
            {
                _pendingManualCapture = false;
                _ = CaptureAndAnalyzeAsync(true, confirmationAttempt: _pendingManualAttempt);
            }
            else if (retryManual && !_closing)
            {
                await Task.Delay(180);
                if (version == _requestVersion) _ = CaptureAndAnalyzeAsync(true, confirmationAttempt: confirmationAttempt + 1);
            }
        }
    }

    private static BitmapSource? CropPreview(Bitmap frame, RectF bounds)
    {
        using var crop = ScreenCaptureService.CropRegion(frame, bounds.X, bounds.Y, bounds.Width, bounds.Height);
        var image = BitmapToBitmapSource(crop);
        image?.Freeze();
        return image;
    }

    private void ApplyObservedInputs(TableState state)
    {
        _applyingInputs = true;
        try
        {
            PotSizeInput.Text = NumberText(state.PotSize);
            CallAmountInput.Text = NumberText(state.CallAmount);
            HeroStackInput.Text = NumberText(state.HeroStack);
            EffectiveStackInput.Text = NumberText(state.EffectiveStack);
            BigBlindInput.Text = NumberText(state.BigBlind);
            OpponentBetInput.Text = NumberText(state.OpponentBetAmount);
            OpponentCountInput.Text = state.OpponentCount?.ToString(CultureInfo.InvariantCulture) ?? "";
            SelectComboValue(PositionComboBox, state.HeroPosition?.ToString() ?? "미확인");
            SelectComboValue(OpponentActionComboBox, state.LastOpponentAction.ToString());
        }
        finally { _applyingInputs = false; }
    }

    private TableState ReadEffectiveState(bool manual)
    {
        var state = _latestState;
        bool manualCards = ManualCardsCheck.IsChecked == true;
        bool manualContext = ManualContextCheck.IsChecked == true;
        if (manualCards)
            state = state with { HeroCards = _currentHeroCards.ToArray(), BoardCards = _currentBoardCards.ToArray(), CardConfidence = 1, IsStable = true };
        if (manualContext)
        {
            Position? position = PositionComboBox.SelectedItem is ComboBoxItem pi && Enum.TryParse<Position>(pi.Content?.ToString(), out var p) ? p : null;
            var actionItem = OpponentActionComboBox.SelectedItem as ComboBoxItem;
            Enum.TryParse<PlayerActionType>(actionItem?.Tag?.ToString() ?? actionItem?.Content?.ToString(), out var action);
            state = state with
            {
                PotSize = ParseOptionalAmount(PotSizeInput.Text), CallAmount = ParseOptionalAmount(CallAmountInput.Text),
                HeroStack = ParseOptionalAmount(HeroStackInput.Text), EffectiveStack = ParseOptionalAmount(EffectiveStackInput.Text),
                BigBlind = BigBlindDisplayCheck.IsChecked == true ? 1 : ParseOptionalAmount(BigBlindInput.Text),
                OpponentBetAmount = ParseOptionalAmount(OpponentBetInput.Text),
                HeroPosition = position, OpponentCount = int.TryParse(OpponentCountInput.Text, out int count) ? count : null,
                LastOpponentAction = action, Opponents = Array.Empty<PlayerObservation>(), ActionHistory = Array.Empty<ActionObservation>(),
                ContextConfidence = 1, AmountUnit = BigBlindDisplayCheck.IsChecked == true ? "BB" : "칩"
            };
        }
        return state with
        {
            IsHeroTurn = manual || state.IsHeroTurn,
            ObservedAtUtc = manualCards && manualContext ? DateTime.UtcNow : state.ObservedAtUtc,
            Status = $"{(manualCards ? "카드 수동" : "카드 화면 인식")} · {(manualContext ? "상황 수동" : "상황 화면 인식")}"
        };
    }

    private async Task AnalyzeStateAsync(TableState state, int version)
    {
        _currentHeroCards = state.HeroCards.ToList();
        _currentBoardCards = state.BoardCards.ToList();
        RenderCards();
        HeroCardStatusText.Text = $"{state.Status} · {state.CardConfidence:P0}";
        ObservedStateText.Text = $"{state.Street} · {state.HeroPosition?.ToString() ?? "포지션 미확인"} · 상대 {state.OpponentCount?.ToString() ?? "?"}명 · {ActionText(state.LastOpponentAction)}\n" +
            $"{state.AmountUnit} 기준 · 콜 {NumberText(state.CallAmount)} · 유효 스택 {NumberText(state.EffectiveStack ?? state.HeroStack)}";
        var errors = state.Validate().ToList();
        if (!state.IsStable) errors.Insert(0, "여러 프레임에서 동일한 카드를 확인하고 있습니다.");
        if (DateTime.UtcNow - state.ObservedAtUtc > TimeSpan.FromSeconds(5)) errors.Insert(0, "화면 정보가 오래되었습니다. 다시 캡처하세요.");
        if (errors.Count > 0) { ShowWaiting(string.Join("\n", errors.Distinct())); return; }
        ShowWaiting("상대 범위를 반영하여 후보 행동의 EV를 계산하고 있습니다.");
        var result = await Task.Run(() =>
        {
            var simulation = MonteCarloSimulator.Run(state, simulations: 5000);
            return (Simulation: simulation, Advice: GtoStrategyEngine.EvaluateAction(state, simulation));
        });
        if (_closing || version != _requestVersion) return;
        if (DateTime.UtcNow - state.ObservedAtUtc > TimeSpan.FromSeconds(5)) { ShowWaiting("분석 도중 화면 정보가 오래되었습니다. 재확인 중입니다."); return; }
        RenderAdvice(state, result.Simulation, result.Advice);
    }

    private async void AnalyzeCurrentInputs()
    {
        if (!IsLoaded || _closing) return;
        int version = ++_requestVersion;
        try { await AnalyzeStateAsync(ReadEffectiveState(_manualSession || ManualCardsCheck.IsChecked == true), version); }
        catch (Exception ex) { LogStartup($"[Manual analysis] {ex}"); if (version == _requestVersion) ShowWaiting(ex.Message); }
    }

    private void RenderAdvice(TableState state, SimulationResult sim, StrategyAdvice advice)
    {
        ActionTypeText.Text = advice.ActionNameKr;
        var brush = (System.Windows.Media.Brush)new BrushConverter().ConvertFromString(advice.ActionColorHex)!;
        ActionTypeText.Foreground = brush;
        ActionBadgeBorder.BorderBrush = brush;
        EvChipText.Text = advice.IsActionable ? $"추정 EV {advice.ExpectedValue:+0.##;-0.##;0} {state.AmountUnit}" : "EV —";
        EvChipText.Foreground = advice.ExpectedValue >= 0 ? Brushes.LightGreen : Brushes.Salmon;
        BetSizeText.Text = advice.BetSizingRecommendation;
        HeroHandTitleText.Text = $"[{sim.HeroCurrentHand}]";
        EquityText.Text = $"{sim.Equity:F1}%";
        EquityProgressBar.Value = Math.Clamp(sim.Equity, 0, 100);
        PotOddsText.Text = $"{advice.PotOdds:F1}%";
        PotOddsProgressBar.Value = Math.Clamp(advice.PotOdds, 0, 100);
        WinRateText.Text = $"{sim.WinRate:F1}%";
        TieRateText.Text = $"{sim.TieRate:F1}%";
        LossRateText.Text = $"{sim.LossRate:F1}%";
        OutsText.Text = $"{sim.Outs}개";
        BoardTextureText.Text = sim.BoardTexture;
        TacticalReasonText.Text = $"{advice.SummaryReason}\n\n{advice.TacticalDetails}";
        CandidateActionsText.Text = string.Join("\n", advice.CandidateActions.Select(c =>
            $"{c.Name} {c.Amount:0.##} · 추정 EV {c.ExpectedValue:+0.##;-0.##;0} {state.AmountUnit}"));
        AssumptionsText.Text = string.Join("\n", advice.Assumptions.Concat(sim.Assumptions).Concat(state.Warnings).Distinct());
        RecognitionStatusText.Text = $"카드 {state.CardConfidence:P0} · 상황 {state.ContextConfidence:P0} · {sim.TotalSimulations:N0}회 · {sim.RangeDescription}";
    }

    private void ShowWaiting(string reason)
    {
        ActionTypeText.Text = "분석 대기";
        ActionTypeText.Foreground = Brushes.LightSlateGray;
        ActionBadgeBorder.BorderBrush = Brushes.SlateGray;
        EvChipText.Text = "EV —";
        BetSizeText.Text = "—";
        HeroHandTitleText.Text = "";
        EquityText.Text = PotOddsText.Text = WinRateText.Text = TieRateText.Text = LossRateText.Text = "—";
        EquityProgressBar.Value = PotOddsProgressBar.Value = 0;
        OutsText.Text = "—";
        TacticalReasonText.Text = reason;
        CandidateActionsText.Text = "";
        AssumptionsText.Text = "";
        RecognitionStatusText.Text = string.Join(" · ", _latestState.Warnings);
    }

    private void AnalysisMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _applyingInputs) return;
        StopAgentSession("카드·상황 입력 모드가 변경되어 에이전트를 중지했습니다.");
        if (sender == ManualContextCheck && ManualContextCheck.IsChecked != true) ApplyObservedInputs(_latestState);
        if (sender == ManualCardsCheck)
        {
            ResetObservedState();
            _ = CaptureAndAnalyzeAsync();
        }
        _requestVersion++;
        _inputDebounce.Stop();
        _inputDebounce.Start();
    }

    private void AmountUnit_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _applyingInputs) return;
        _profileManager.CurrentProfile.AmountsDisplayedInBigBlinds = BigBlindDisplayCheck.IsChecked == true;
        // 수동 숫자에 단위만 바꿔 붙이는 것을 막습니다.
        ClearAmountInputs();
        _profileManager.SaveProfile();
        ResetObservedState();
        _ = CaptureAndAnalyzeAsync();
    }

    private static string NumberText(double? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";

    private void ClearAmountInputs()
    {
        bool wasApplying = _applyingInputs;
        _applyingInputs = true;
        try
        {
            PotSizeInput.Clear(); CallAmountInput.Clear(); HeroStackInput.Clear();
            EffectiveStackInput.Clear(); BigBlindInput.Clear(); OpponentBetInput.Clear();
        }
        finally { _applyingInputs = wasApplying; }
    }
    private static double? ParseOptionalAmount(string text) => ManualAmountParser.Parse(text);

    private static void SelectComboValue(ComboBox combo, string value)
    {
        foreach (ComboBoxItem item in combo.Items)
            if ((item.Tag?.ToString() ?? item.Content?.ToString()) == value) { combo.SelectedItem = item; return; }
        combo.SelectedIndex = 0;
    }

    private static string ActionText(PlayerActionType action) => action switch
    {
        PlayerActionType.Fold => "상대 폴드", PlayerActionType.Check => "상대 체크", PlayerActionType.Call => "상대 콜",
        PlayerActionType.Bet => "상대 베팅", PlayerActionType.Raise => "상대 레이즈", PlayerActionType.AllIn => "상대 올인", _ => "상대 액션 미확인"
    };
}
