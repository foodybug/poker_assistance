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
    private readonly CardRecognitionCache _cardRecognitionCache = new();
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
    private CancellationTokenSource? _analysisCancellation;
    private CardAnalysisResult? _cachedCardAnalysis;
    private string _cachedCardAnalysisKey = "";
    private bool _analysisExpired;

    private record FrameReadout(TableState State, TableState RawState, CardRecognitionEngine.RecognitionResult Cards,
        string Diagnostics, int Width, int Height, BitmapSource? Hero,
        BitmapSource? Board, BitmapSource? Gauge, BitmapSource? Pot, double ProcessingSeconds);

    private void InitializeAnalysisControls()
    {
        _inputDebounce.Tick += (_, _) => { _inputDebounce.Stop(); RunAnalysis(); };
        _freshnessTimer.Tick += (_, _) =>
        {
            if (!_closing && !(ManualCardsCheck.IsChecked == true && ManualContextCheck.IsChecked == true) &&
                DateTime.UtcNow - _latestState.ObservedAtUtc > TimeSpan.FromSeconds(5))
                ExpireAnalysis("화면 정보가 오래되었습니다. 다시 캡처하세요.");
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
        RenderPlayers(_latestState);
    }

    private void LoadSmokeTestState()
    {
        _applyingInputs = true;
        if (App.IsPlayerTrackingSmokeTest)
        {
            DateTime now = DateTime.UtcNow;
            var players = Enumerable.Range(0, 6).Select(index => new PlayerObservation
            {
                SeatIndex = index, IsHero = index == 0, Name = index == 0 ? "" : $"플레이어 {index}",
                IsSeated = index != 0, IsActive = index is not (0 or 2 or 5), IsDealer = index == 2,
                Action = index is 2 or 5 ? PlayerActionType.Fold : index == 3 ? PlayerActionType.Check
                    : index == 4 ? PlayerActionType.Raise : PlayerActionType.Unknown,
                BetAmount = index == 4 ? 10 : 0, Stack = index == 0 ? null : 100,
                Confidence = .95, ActionConfidence = .95, ActiveConfidence = .95, BetConfidence = .95,
                StackConfidence = .95, SeatingConfidence = .95, DealerConfidence = .95, NameConfidence = .95
            }).ToArray();
            var observation = new TableState
            {
                Players = players, DealerSeatIndex = 2, BoardCards = new[] { new Card(Rank.Three, Suit.Diamonds),
                    new Card(Rank.Ten, Suit.Hearts), new Card(Rank.Four, Suit.Diamonds) },
                BoardConfidence = .95, CardConfidence = 0, ContextConfidence = .95, ObservedAtUtc = now, AmountUnit = "BB"
            };
            _stateTracker.Update(observation);
            _latestState = _stateTracker.Update(observation with { ObservedAtUtc = now.AddMilliseconds(200) });
            WplLayoutPreset.ApplyPortraitPlayerRegions(_profileManager.CurrentProfile, overwrite: true);
            RenderPlayers(_latestState);
            _applyingInputs = false;
            RunAnalysis();
            return;
        }
        if (App.IsCardAnalysisSmokeTest)
        {
            _currentHeroCards = new() { new(Rank.Seven, Suit.Clubs), new(Rank.Three, Suit.Clubs) };
            _currentBoardCards = new() { new(Rank.Three, Suit.Diamonds), new(Rank.Ten, Suit.Hearts), new(Rank.Four, Suit.Diamonds) };
            _latestState = new()
            {
                HeroCards = _currentHeroCards.ToArray(), BoardCards = _currentBoardCards.ToArray(),
                CardConfidence = .95, IsStable = true, IsHeroTurn = false, ObservedAtUtc = DateTime.UtcNow
            };
            _applyingInputs = false;
            RunAnalysis();
            return;
        }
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
        CancelAnalysis();
        InvalidateAgentTarget("대상·프로필·인식 영역이 변경되어 에이전트를 중지했습니다.");
        _targetVersion++;
        _requestVersion++;
        _latestState = new();
        _cachedCardAnalysis = null;
        _cachedCardAnalysisKey = "";
        _analysisExpired = false;
        _manualSession = false;
        if (ManualCardsCheck.IsChecked != true)
        {
            _currentHeroCards.Clear();
            _currentBoardCards.Clear();
            RenderCards();
        }
        ShowWaiting("대상 또는 영역이 변경되어 화면을 다시 확인하고 있습니다.");
        RenderPlayers(_latestState);
        RecognitionSummaryText.Text = "대상·영역 변경 · 다음 캡처를 기다립니다.";
        RecognitionDiagnosticsText.Text = "영역 뷰에서 카드와 숫자가 실제로 보이는지 확인하세요.";
    }

    private void CancelAnalysis() => _analysisCancellation?.Cancel();

    private void ExpireAnalysis(string reason)
    {
        if (_analysisExpired) return;
        _analysisExpired = true;
        CancelAnalysis();
        // 이전 화면의 만료로 이미 진행 중인 더 최신 캡처까지 폐기하지 않습니다.
        // 계산 취소와 각 결과의 관측 시각 검사는 계속 적용합니다.
        _cachedCardAnalysis = null;
        _cachedCardAnalysisKey = "";
        ShowWaiting(reason);
        MarkPlayersExpired("관측 화면 만료");
        ActionTypeText.Text = "화면 갱신 필요";
    }

    private async Task CaptureAndAnalyzeAsync(bool manual = false, Bitmap? suppliedFrame = null, DateTime? frameCapturedAtUtc = null, int confirmationAttempt = 0)
    {
        if (!manual && ManualCardsCheck.IsChecked == true && ManualContextCheck.IsChecked == true &&
            !_profileManager.CurrentProfile.SeatRegions.Any(seat => seat.Enabled))
        {
            suppliedFrame?.Dispose();
            return;
        }
        if (_closing || _selectingWindow) { suppliedFrame?.Dispose(); return; }
        if (!await _captureGate.WaitAsync(0))
        {
            suppliedFrame?.Dispose();
            if (manual) { _pendingManualCapture = true; _pendingManualAttempt = confirmationAttempt; _requestVersion++; CancelAnalysis(); }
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
        try
        {
            var profile = JsonSerializer.Deserialize<GameProfile>(JsonSerializer.Serialize(_profileManager.CurrentProfile))!;
            var readout = await Task.Run(() =>
            {
                _visionGate.Wait();
                try
                {
                if (_closing || targetVersion != Volatile.Read(ref _targetVersion)) { suppliedFrame?.Dispose(); return null; }
                using var frame = suppliedFrame ?? detector?.CaptureCurrentTarget();
                if (frame == null) return null;
                DateTime capturedAtUtc = suppliedFrame == null ? DateTime.UtcNow : frameCapturedAtUtc ?? DateTime.UtcNow;
                var processing = System.Diagnostics.Stopwatch.StartNew();
                var heroPreview = CropPreview(frame, profile.HeroCardsRegion);
                var boardPreview = CropPreview(frame, profile.BoardCardsRegion);
                var gaugePreview = CropPreview(frame, profile.TimerGaugeRegion);
                var potPreview = CropPreview(frame, profile.PotRegion);
                int frameWidth = frame.Width, frameHeight = frame.Height;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closing || version != _requestVersion || targetVersion != _targetVersion) return;
                    HeroPreviewImage.Source = heroPreview; BoardPreviewImage.Source = boardPreview;
                    GaugePreviewImage.Source = gaugePreview; PotPreviewImage.Source = potPreview;
                    RecognitionSummaryText.Text = $"캡처 완료 {frameWidth}×{frameHeight} · 카드와 숫자 확인 중";
                }));
                if (_trackerVersion != targetVersion)
                {
                    _stateTracker.Reset();
                    _cardRecognitionCache.Reset();
                    _trackerVersion = targetVersion;
                }
                var cards = CardRecognitionEngine.RecognizeTableState(frame, profile, recognizeLegacyPot: false, cache: _cardRecognitionCache);
                double cardMilliseconds = processing.Elapsed.TotalMilliseconds;
                var context = _contextRecognition.Recognize(frame, profile);
                double processingSeconds = processing.Elapsed.TotalSeconds;
                var observation = TableObservationAssembler.Compose(context, cards, capturedAtUtc, manualHero, manualBoard);
                if (_closing || targetVersion != Volatile.Read(ref _targetVersion)) return null;
                var state = _stateTracker.Update(observation);
                return new FrameReadout(state, observation, cards,
                    $"처리 시간: 카드 {cardMilliseconds:0}ms · OCR/좌석 {processingSeconds * 1000 - cardMilliseconds:0}ms\n" +
                        RecognitionDiagnostics.Describe(state, _contextRecognition.LastReadouts, cards.DiagnosticDetails),
                    frame.Width, frame.Height, heroPreview, boardPreview, gaugePreview, potPreview, processingSeconds);
                }
                finally { _visionGate.Release(); }
            });
            if (_closing || version != _requestVersion || targetVersion != _targetVersion) return;
            if (readout == null)
            {
                _latestState = new();
                string diagnostic = detector?.LastCaptureDiagnostic ?? "대상 창이 지정되지 않았습니다.";
                HeroPreviewImage.Source = BoardPreviewImage.Source = GaugePreviewImage.Source = PotPreviewImage.Source = null;
                RecognitionSummaryText.Text = "화면 캡처 실패";
                RecognitionDiagnosticsText.Text = diagnostic;
                MarkPlayersExpired("화면 캡처 실패");
                ShowWaiting($"선택한 창의 화면을 읽지 못했습니다. {diagnostic}");
                PeriodicStatusText.Text = "창은 지정되었으나 화면 캡처 실패 · 창 모드와 가림 상태를 확인하세요.";
                return;
            }
            _latestState = readout.State;
            RenderPlayers(readout.State);
            _analysisExpired = false;
            _manualSession = manual;
            ObservePersonalPlay(readout.State, readout.RawState);
            retryManual = manual && confirmationAttempt < 2 && (!readout.State.IsStable || readout.State.ContextConfidence == 0 ||
                _profileManager.CurrentProfile.SeatRegions.Any(seat => seat.Enabled) && !readout.State.PlayersConfirmed);
            HeroPreviewImage.Source = readout.Hero;
            BoardPreviewImage.Source = readout.Board;
            GaugePreviewImage.Source = readout.Gauge;
            PotPreviewImage.Source = readout.Pot;
            HeroInspectText.Text = $"{string.Join(" ", readout.RawState.HeroCards)} · " +
                (manualCards ? "수동 지정" : $"카드 신뢰도 {readout.Cards.HeroConfidence:P0}");
            HeroInspectText.ToolTip = readout.Diagnostics;
            BoardInspectText.Text = $"보드 {readout.RawState.BoardCards.Count}장 · " +
                (manualCards ? "수동 지정" : $"신뢰도 {readout.Cards.BoardConfidence:P0}");
            PotInspectText.Text = readout.RawState.PotSize.HasValue ? $"팟 {readout.RawState.PotSize:0.##} {readout.RawState.AmountUnit}" : "팟 인식 실패 · 상세 확인";
            TimerInspectText.Text = readout.State.IsHeroTurn ? "내 턴 관측" : "내 턴 재확인 중";
            double cardConfidence = Math.Min(readout.Cards.HeroConfidence, readout.Cards.BoardConfidence);
            string cardStatus = !readout.Cards.IsValid ? "카드 영역/부분 인식 확인 필요"
                : cardConfidence < .65 ? $"카드 신뢰도 부족 {cardConfidence:P0} / 필요 65%" : "카드 인식 완료";
            RecognitionSummaryText.Text = $"캡처 {readout.Width}×{readout.Height} · " +
                (manualCards ? "카드 수동 지정" : cardStatus) +
                $" · {(readout.State.IsStable ? "프레임 일치" : "프레임 재확인 중")}" +
                PlayerRecognitionSummary(readout.State) + $" · 처리 {readout.ProcessingSeconds:0.0}초";
            RecognitionDiagnosticsText.Text = readout.Diagnostics;
            if (ManualContextCheck.IsChecked != true) ApplyObservedInputs(readout.State);
            await AnalyzeStateAsync(ReadEffectiveState(manual), version);
            if (!_closing && !_analysisExpired && version == _requestVersion) await HandleAgentObservationAsync(readout.State, readout.RawState);
            if (!_closing && version == _requestVersion)
                PeriodicStatusText.Text = $"화면 확인 {DateTime.Now:HH:mm:ss} · {(readout.State.IsStable ? "카드 안정" : "카드 재확인 중")}" +
                    PlayerRecognitionSummary(readout.State);
        }
        catch (Exception ex)
        {
            StopAgentSession("화면 분석 오류로 실행을 중지했습니다.");
            LogStartup($"[Analysis] {ex}");
            if (!_closing && version == _requestVersion)
            {
                RecognitionSummaryText.Text = "화면 인식 오류 · 상세 확인";
                RecognitionDiagnosticsText.Text = ex.Message;
            }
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
        CancelAnalysis();
        _currentHeroCards = state.HeroCards.ToList();
        _currentBoardCards = state.BoardCards.ToList();
        RenderCards();
        HeroCardStatusText.Text = $"{state.Status} · {state.CardConfidence:P0}";
        ObservedStateText.Text = $"{state.Street} · {state.HeroPosition?.ToString() ?? "포지션 미확인"} · 상대 {state.OpponentCount?.ToString() ?? "?"}명 · {ActionText(state.LastOpponentAction)}\n" +
            $"{state.AmountUnit} 기준 · 콜 {NumberText(state.CallAmount)} · 유효 스택 {NumberText(state.EffectiveStack ?? state.HeroStack)}";
        var errors = state.Validate().ToList();
        if (!double.IsFinite(state.CardConfidence) || state.CardConfidence is < .65 or > 1)
            errors.Insert(0, "카드 인식 신뢰도가 부족합니다. 65% 이상인 카드를 다시 확인합니다.");
        if (!state.IsHeroTurn) errors.Insert(0, "행동 추천은 실제 내 턴 확인이 필요합니다.");
        if (!state.IsStable) errors.Insert(0, "여러 프레임에서 동일한 카드를 확인하고 있습니다.");
        if (DateTime.UtcNow - state.ObservedAtUtc > TimeSpan.FromSeconds(5)) errors.Insert(0, "화면 정보가 오래되었습니다. 다시 캡처하세요.");
        if (state.ObservedAtUtc - DateTime.UtcNow > TimeSpan.FromSeconds(1)) errors.Insert(0, "화면 관측 시각이 올바르지 않습니다. 다시 캡처하세요.");
        var blockers = errors.Distinct().ToArray();
        using var cancellation = new CancellationTokenSource();
        _analysisCancellation = cancellation;
        try
        {
            string cardKey = CardAnalysisKey(state);
            CardAnalysisResult cardAnalysis;
            if (blockers.Length > 0 && _cachedCardAnalysis != null && cardKey == _cachedCardAnalysisKey)
                cardAnalysis = _cachedCardAnalysis;
            else
            {
                // 카드·보드 설명은 금액/포지션/턴 검증과 별도로 제공합니다.
                // 새 카드에 이전 에퀴티가 붙지 않도록 관측 요약을 먼저 표시합니다.
                cardAnalysis = CardAnalysisService.Analyze(state, cancellationToken: cancellation.Token, includeEquity: false);
                RenderCardAnalysis(state, cardAnalysis, blockers);
                if (blockers.Length > 0)
                {
                    if (cardAnalysis.IsObservationConfirmed && cardAnalysis.HasHeroAnalysis)
                        ActionTypeText.Text = "카드 에퀴티 계산 중";
                    cardAnalysis = await Task.Run(() => CardAnalysisService.Analyze(state, simulations: 1500,
                        cancellationToken: cancellation.Token), cancellation.Token);
                    if (_closing || version != _requestVersion) return;
                    _cachedCardAnalysis = cardAnalysis;
                    _cachedCardAnalysisKey = cardKey;
                }
            }
            if (_closing || version != _requestVersion || cancellation.IsCancellationRequested) return;
            if (DateTime.UtcNow - state.ObservedAtUtc > TimeSpan.FromSeconds(5))
            {
                ExpireAnalysis("분석 도중 화면 정보가 오래되었습니다. 다시 확인합니다.");
                return;
            }
            RenderCardAnalysis(state, cardAnalysis, blockers);
            if (blockers.Length > 0) return;
            ActionTypeText.Text = "행동 EV 계산 중";
            var result = await Task.Run(() =>
            {
                var simulation = MonteCarloSimulator.Run(state, simulations: 5000, cancellationToken: cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                return (Simulation: simulation, Advice: GtoStrategyEngine.EvaluateAction(state, simulation));
            }, cancellation.Token);
            if (_closing || version != _requestVersion || cancellation.IsCancellationRequested) return;
            if (DateTime.UtcNow - state.ObservedAtUtc > TimeSpan.FromSeconds(5)) { ExpireAnalysis("분석 도중 화면 정보가 오래되었습니다. 재확인 중입니다."); return; }
            RenderAdvice(state, result.Simulation, result.Advice);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_analysisCancellation, cancellation)) _analysisCancellation = null; }
    }

    private static string CardAnalysisKey(TableState state)
    {
        double age = (DateTime.UtcNow - state.ObservedAtUtc).TotalSeconds;
        return string.Join(",", state.HeroCards.OrderBy(c => c.ToString())) + "|" + string.Join(",", state.BoardCards) +
            $"|{state.OpponentCount}|{state.Opponents.Count(o => !o.IsHero && o.IsActive == true && o.Action != PlayerActionType.Fold)}" +
            $"|{state.IsStable}|{double.IsFinite(state.CardConfidence) && state.CardConfidence is >= .65 and <= 1}|{age is >= -1 and <= 5}";
    }

    private void RenderCardAnalysis(TableState state, CardAnalysisResult result, IReadOnlyList<string> blockers)
    {
        ShowWaiting("");
        ActionTypeText.Text = result.EquityScenarios.Count > 0 ? "카드 분석 완료"
            : result.HasHeroAnalysis ? result.IsObservationConfirmed ? "카드 분석 완료" : "카드 관측 · 재확인 중"
            : result.HasBoardAnalysis ? "보드 관측 분석" : "카드 확인 필요";
        ActionTypeText.Foreground = Brushes.DeepSkyBlue;
        ActionBadgeBorder.BorderBrush = Brushes.DeepSkyBlue;
        HeroHandTitleText.Text = result.HasHeroAnalysis ? result.HeroHandDescription : result.BoardHandDescription;
        OutsText.Text = result.Outs.HasValue ? $"{result.Outs}개" : "—";
        BoardTextureText.Text = result.BoardTexture;
        EquityCaptionText.Text = result.EquityScenarios.Count > 1 ? "상대 수 가정별 참고 에퀴티" : "카드 기준 참고 에퀴티";
        CardAnalysisDetailsText.Text = string.Join("\n", result.EquityScenarios.Select(s =>
            $"{s.Label}: {s.Simulation.Equity:F1}%"));
        EquityProgressBar.Visibility = result.EquityScenarios.Count > 1 ? Visibility.Collapsed : Visibility.Visible;
        if (result.EquityScenarios.Count == 1)
        {
            var simulation = result.EquityScenarios[0].Simulation;
            EquityText.Text = $"{simulation.Equity:F1}%";
            EquityProgressBar.Value = simulation.Equity;
            WinRateText.Text = $"{simulation.WinRate:F1}%";
            TieRateText.Text = $"{simulation.TieRate:F1}%";
            LossRateText.Text = $"{simulation.LossRate:F1}%";
        }
        else if (result.EquityScenarios.Count > 1) EquityText.Text = "아래 가정별 결과";
        if (state.PotSize is > 0 && state.CallAmount is >= 0 &&
            double.IsFinite(state.PotSize.Value + state.CallAmount.Value))
        {
            double odds = state.CallAmount.Value / (state.PotSize.Value + state.CallAmount.Value) * 100;
            PotOddsText.Text = $"{odds:F1}%";
            PotOddsProgressBar.Value = odds;
        }
        AnalysisRequirementsText.Text = blockers.Count > 0
            ? "행동 추천에 필요한 정보: " + string.Join(" · ", blockers.Select(ShortRequirement).Distinct()) : "";
        AnalysisRequirementsText.ToolTip = string.Join("\n", blockers);
        TacticalReasonText.Text = string.Join("\n", new[]
            {
                result.HasHeroAnalysis ? "현재 패: " + result.HeroHandDescription : "",
                result.HasBoardAnalysis ? "보드: " + result.BoardHandDescription + " · " + result.BoardTexture : "",
                result.IsObservationConfirmed ? "서로 다른 프레임에서 카드를 확인했습니다." : "현재 표시된 카드에 대한 미확정 관측입니다."
            }.Where(line => line.Length > 0).Concat(result.Reasons));
        AssumptionsText.Text = string.Join("\n", result.Assumptions);
        RecognitionStatusText.Text = $"카드 {state.CardConfidence:P0} · {result.Status}";
    }

    private static string ShortRequirement(string reason)
    {
        if (reason.Contains("현재 팟")) return "현재 팟";
        if (reason.Contains("콜 금액")) return "콜 금액";
        if (reason.Contains("상대 수")) return "상대 수";
        if (reason.Contains("포지션")) return "내 포지션";
        if (reason.Contains("내 턴")) return "내 턴 확인";
        if (reason.Contains("카드")) return "카드 재확인";
        return reason;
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
        AnalysisRequirementsText.Text = advice.IsActionable ? "" : "행동 추천 보류: " + advice.SummaryReason;
        AnalysisRequirementsText.ToolTip = advice.IsActionable ? null : advice.SummaryReason;
        CardAnalysisDetailsText.Text = "";
        EquityCaptionText.Text = "에퀴티 (관측 상대 범위)";
        EquityProgressBar.Visibility = Visibility.Visible;
        ActionTypeText.Text = advice.IsActionable ? advice.ActionNameKr : "카드 분석 · 추천 보류";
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
        EquityProgressBar.Visibility = Visibility.Visible;
        OutsText.Text = "—";
        BoardTextureText.Text = "";
        CardAnalysisDetailsText.Text = "";
        AnalysisRequirementsText.Text = reason;
        AnalysisRequirementsText.ToolTip = reason;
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
        ResetObservedState();
        if (!_profileManager.SaveProfile())
            MessageBox.Show(_profileManager.LastError, "보정 저장 실패", MessageBoxButton.OK, MessageBoxImage.Warning);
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
