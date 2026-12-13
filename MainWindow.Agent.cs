using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PokerAssistant.Agent;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Vision;

namespace PokerAssistant;

public partial class MainWindow
{
    private PlayJournal? _playJournal;
    private PlayRecordingService? _playRecorder;
    private ImitationLearningService? _personalLearning;
    private WindowsGameInput? _gameInput;
    private AgentExecutionService? _agentExecution;
    private HumanClickObserver? _humanObserver;
    private AgentSettingsStore? _agentSettings;
    private AgentConfiguration _agentConfiguration = new();
    private readonly System.Windows.Threading.DispatcherTimer _agentHeartbeat = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private CancellationTokenSource _agentCancellation = new();
    private bool _agentRunning;
    private bool _agentTraining;
    private bool _agentControlsUpdating;
    private long _agentEpoch;
    private long _agentSessionVersion;
    private Guid _agentRunId;
    private string _agentProfile = "";
    private LearnedAction? _latestPersonalPrediction;
    private DateTime _lastAgentPredictionAt;
    private string _lastAgentDataKey = "";
    private string _lastJournalStamp = "";
    private bool _agentApprovalWaiting;
    private TableState _agentObservedState = new();
    private AgentAuditTrail? _agentAudit;
    private record AgentActionContext(Guid SessionId, string HandId, long SessionVersion);
    private AgentActionContext? _pendingApprovalContext;
    private record PlayListItem(Guid Id, string Label);

    private void InitializeAgentControls()
    {
        try
        {
            string directory = App.IsSmokeTest ? Path.Combine(AppContext.BaseDirectory, "agent-smoke-data") : AgentSettingsStore.DefaultDirectory;
            _agentSettings = new(directory);
            _playJournal = new(directory);
            _playRecorder = new(_playJournal);
            _agentAudit = new(_playJournal);
            _personalLearning = new(Path.Combine(directory, "models"));
            _gameInput = new();
            _gameInput.AmountVerifierAsync = VerifyAgentAmountAsync;
            _gameInput.RevalidateAsync = RevalidateAgentRequestAsync;
            _agentExecution = new(_gameInput) { RevalidateAsync = RevalidateAgentRequestAsync };
            _humanObserver = new();
            _humanObserver.ClickObserved += click => Dispatcher.BeginInvoke(new Action(() => HandleHumanClick(click)));
            _humanObserver.EmergencyStopRequested += () =>
            {
                _agentExecution?.Disarm("F8 정지 요청");
                Dispatcher.BeginInvoke(new Action(() => StopAllAgentWork("F8로 중지했습니다.")));
            };
            _agentHeartbeat.Tick += (_, _) => { if (_agentRunning || _playRecorder?.IsRecording == true) ExecutePeriodicUpdate(); };
            LoadAgentProfile();
            RefreshAgentRecords();
        }
        catch (Exception ex) { AgentStatusText.Text = $"에이전트 초기화 실패: {ex.Message}"; }
    }

    private void LoadAgentProfile()
    {
        if (_agentSettings == null) return;
        StopAgentSession("게임 프로필을 다시 불러왔습니다.");
        _agentProfile = _profileManager.CurrentProfile.Name;
        _agentConfiguration = _agentSettings.Load(_agentProfile);
        string unit = _profileManager.CurrentProfile.AmountsDisplayedInBigBlinds ? "BB" : "칩";
        if (_agentConfiguration.AmountUnit != unit) _agentConfiguration.MaximumActionAmount = 0;
        _agentConfiguration.AmountUnit = unit;
        _agentControlsUpdating = true;
        try
        {
            AgentMinimumExamplesInput.Text = _agentConfiguration.MinimumExamples.ToString(CultureInfo.InvariantCulture);
            AgentConfidenceInput.Text = _agentConfiguration.MinimumConfidence.ToString(CultureInfo.InvariantCulture);
            AgentMaximumAmountInput.Text = _agentConfiguration.MaximumActionAmount.ToString(CultureInfo.InvariantCulture);
            AgentMaximumActionsInput.Text = _agentConfiguration.MaximumActionsPerSession.ToString(CultureInfo.InvariantCulture);
            AgentRaiseToCheck.IsChecked = _agentConfiguration.BetInputIsRaiseTo;
            AgentAllowAllInCheck.IsChecked = _agentConfiguration.AllowAllIn;
        }
        finally { _agentControlsUpdating = false; }
        try
        {
            AgentTrainingStatusText.Text = _agentTraining ? "개인 모델 학습 중입니다. 완료 후 선택한 프로필에 적용됩니다." : _personalLearning?.LastLoadErrors.Count > 0
                ? string.Join("\n", _personalLearning.LastLoadErrors.Take(2)) : "확정된 내 플레이를 모은 뒤 학습하세요.";
        }
        catch (Exception ex) { AgentTrainingStatusText.Text = $"개인 모델 불러오기: {ex.Message}"; }
        if (_agentSettings.LastError.Length > 0) AgentStatusText.Text = _agentSettings.LastError;
    }

    private AgentTarget CurrentAgentTarget()
    {
        IntPtr handle = _turnDetector?.TargetHwnd ?? IntPtr.Zero;
        uint process = 0;
        if (handle != IntPtr.Zero) ScreenCaptureService.GetWindowThreadProcessId(handle, out process);
        return new(handle, _profileManager.CurrentProfile.Name, _agentEpoch) { ProcessId = process };
    }

    private bool ReadAgentConfiguration(out string error)
    {
        error = "";
        if (!int.TryParse(AgentMinimumExamplesInput.Text, out int minimum) || minimum < 20 || minimum > 50000)
            error = "학습 최소 사례 수는 20~50,000 사이의 정수여야 합니다.";
        double? confidence = ManualAmountParser.Parse(AgentConfidenceInput.Text);
        double? maximum = ManualAmountParser.Parse(AgentMaximumAmountInput.Text);
        if (confidence is null or < .5 or > 1) error = "최소 신뢰도는 0.5~1 사이여야 합니다.";
        if (maximum == null) error = "1회 최대 추가 투입액을 0 이상으로 입력하세요. 0은 지불 행동을 허용하지 않습니다.";
        if (!int.TryParse(AgentMaximumActionsInput.Text, out int maximumActions) || maximumActions is < 1 or > 10000)
            error = "세션 행동 수는 1~10,000 사이의 정수여야 합니다.";
        if (error.Length > 0) return false;
        _agentConfiguration.MinimumExamples = minimum;
        _agentConfiguration.MinimumConfidence = confidence!.Value;
        _agentConfiguration.MaximumActionAmount = maximum!.Value;
        _agentConfiguration.MaximumActionsPerSession = maximumActions;
        _agentConfiguration.BetInputIsRaiseTo = AgentRaiseToCheck.IsChecked == true;
        _agentConfiguration.AllowAllIn = AgentAllowAllInCheck.IsChecked == true;
        _agentConfiguration.ProfileName = _profileManager.CurrentProfile.Name;
        _agentConfiguration.AmountUnit = _profileManager.CurrentProfile.AmountsDisplayedInBigBlinds ? "BB" : "칩";
        return true;
    }

    private void AgentRecording_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _agentControlsUpdating || _playRecorder == null) return;
        try
        {
            if (AgentRecordingCheck.IsChecked == true)
            {
                var target = CurrentAgentTarget();
                if (target.Handle == IntPtr.Zero) throw new InvalidOperationException("먼저 기록할 WPL 게임 창을 지정하세요.");
                _playRecorder.StartSession(target.ProfileName);
                EnsureHumanObserver();
                _agentHeartbeat.Start();
                AgentStatusText.Text = "플레이 기록 중 · 보정한 행동 버튼의 실제 클릭과 후속 화면을 확인합니다.";
            }
            else
            {
                _playRecorder.StopSession();
                if (!_agentRunning) { _humanObserver?.Stop(); _agentHeartbeat.Stop(); }
                AgentStatusText.Text = "플레이 기록을 중지했습니다.";
            }
            RefreshAgentRecords();
        }
        catch (Exception ex)
        {
            _playRecorder.StopSession();
            if (!_agentRunning) _humanObserver?.Stop();
            _agentControlsUpdating = true; AgentRecordingCheck.IsChecked = false; _agentControlsUpdating = false;
            AgentStatusText.Text = ex.Message;
        }
    }

    private void EnsureHumanObserver()
    {
        if (!App.IsSmokeTest && _humanObserver?.IsRunning != true) _humanObserver?.Start();
    }

    private void HandleHumanClick(ObservedHumanClick click)
    {
        if (_closing || click.IsInjected || _playRecorder == null) return;
        var target = CurrentAgentTarget();
        if (target.Handle == IntPtr.Zero || click.WindowHandle != target.Handle ||
            !ScreenCaptureService.GetWindowBounds(target.Handle, out var rect)) return;
        double x = (click.ScreenX - rect.Left) / (double)rect.Width;
        double y = (click.ScreenY - rect.Top) / (double)rect.Height;
        bool Contains(RectF r) => x >= r.X && y >= r.Y && x <= r.X + r.Width && y <= r.Y + r.Height;
        var actions = _agentConfiguration.Buttons.Where(b => b.Enabled && Contains(b.Bounds)).Select(b => b.Action).ToArray();
        bool humanControl = actions.Length > 0 || _agentConfiguration.BetInputRegion.Enabled && Contains(_agentConfiguration.BetInputRegion.Bounds);
        if (humanControl) StopAgentSession("사용자가 게임 입력을 직접 조작했습니다.");
        var beforeClick = _playRecorder.GetStateBefore(target, click.AtUtc);
        // 체크/콜 및 베팅/레이즈가 같은 버튼 위치인 클라이언트는 실제 콜 비용으로 구분합니다.
        actions = actions.Where(a => a switch
        {
            PlayerActionType.Check or PlayerActionType.Bet => beforeClick?.CallAmount == 0,
            PlayerActionType.Call or PlayerActionType.Raise => beforeClick?.CallAmount > 0,
            _ => true
        }).ToArray();
        if (actions.Length != 1) return;
        if (!_playRecorder.IsRecording) return;
        try
        {
            var record = _playRecorder.CaptureHumanAction(target, actions[0], null, click.AtUtc);
            AgentStatusText.Text = record == null ? _playRecorder.LastStatus : "클릭 기록됨 · 실제 행동과 투입액의 후속 화면 확인 중";
            RefreshAgentRecords();
        }
        catch (Exception ex) { AgentStatusText.Text = $"기록 실패: {ex.Message}"; }
    }

    private void ObservePersonalPlay(TableState stable, TableState raw)
    {
        if (_playRecorder == null || _agentExecution == null || _closing) return;
        if (ManualCardsCheck.IsChecked != true && ManualContextCheck.IsChecked != true)
        {
            var target = CurrentAgentTarget();
            _agentObservedState = stable;
            _playRecorder.Observe(stable, target);
            _playRecorder.ConfirmPending(raw);
            _agentExecution.Observe(stable, target);
            _agentAudit?.Observe(raw, target);
            RefreshAgentRecords();
        }
    }

    private async Task HandleAgentObservationAsync(TableState stable, TableState raw)
    {
        if (_playRecorder == null || _agentExecution == null || _personalLearning == null || _closing) return;
        var target = CurrentAgentTarget();
        bool manual = ManualCardsCheck.IsChecked == true || ManualContextCheck.IsChecked == true;
        if (!_agentRunning || !stable.IsStable || stable.Validate().Length > 0 || !stable.IsHeroTurn) return;
        if (_agentExecution.ActionsExecuted >= _agentConfiguration.MaximumActionsPerSession)
        { StopAgentSession("설정한 세션 행동 횟수에 도달했습니다."); return; }
        if (manual) { StopAgentSession("실제 실행은 수동 보완이 없는 화면 판독 상태에서 시작하세요."); return; }
        long epoch = _agentEpoch;
        long sessionVersion = _agentSessionVersion;
        var prediction = await Task.Run(() => _personalLearning.Predict(stable, target.ProfileName));
        if (_closing || !_agentRunning || epoch != _agentEpoch || sessionVersion != _agentSessionVersion) return;
        _latestPersonalPrediction = prediction;
        _lastAgentPredictionAt = DateTime.UtcNow;
        RenderPersonalPrediction(prediction);
        if (_agentExecution.Mode != AgentRunMode.DryRun && !_gameInput!.IsTargetReady(target, out string reason))
        {
            AgentStatusText.Text = "게임 창에 포커스를 주면 실행합니다. " + reason;
            return;
        }
        if (string.IsNullOrWhiteSpace(_playRecorder.DecisionId)) return;
        var request = new ExecutionRequest(_playRecorder.DecisionId, target, stable, prediction, _agentExecution.Mode);
        var actionContext = new AgentActionContext(_agentRunId, _playRecorder.CurrentHandId, sessionVersion);
        var result = await _agentExecution.ExecuteAsync(request, _agentCancellation.Token);
        bool current = epoch == _agentEpoch && sessionVersion == _agentSessionVersion && !_closing;
        if (result.InputSent || current && result.Success)
            RecordAgentResult(request, current ? result : result with { Success = false, Message = "세션 종료 후 도착한 입력 결과로 실제 행동은 미확인입니다." }, actionContext);
        if (!current) return;
        AgentStatusText.Text = result.Message;
        AgentApproveButton.IsEnabled = _agentExecution.Pending != null && !_agentApprovalWaiting;
        if (_agentExecution.Pending != null && _pendingApprovalContext == null) _pendingApprovalContext = actionContext;
        if (!_agentExecution.IsArmed) StopAgentSession(_agentExecution.StopReason);
    }

    private void RecordAgentResult(ExecutionRequest request, AgentExecutionResult result, AgentActionContext context)
    {
        _agentAudit?.Record(request, result, context.SessionId, context.HandId);
        RefreshAgentRecords();
    }

    private void RenderPersonalPrediction(LearnedAction prediction)
    {
        AgentPredictionText.Text = $"내 스타일: {ActionText(prediction.Action).Replace("상대 ", "")} {NumberText(prediction.Amount)} · " +
            $"신뢰도 {prediction.Confidence:P0} · 유사 사례 {prediction.SupportingExamples}\n{prediction.Reason}";
    }

    private async Task<ExecutionRequest?> RevalidateAgentRequestAsync(ExecutionRequest request, CancellationToken token)
    {
        var captureSettings = await Dispatcher.InvokeAsync(() => (Profile: JsonSerializer.Deserialize<GameProfile>(JsonSerializer.Serialize(_profileManager.CurrentProfile))!, Version: _targetVersion));
        var profile = captureSettings.Profile;
        var fresh = await Task.Run(() =>
        {
            _visionGate.Wait(token);
            try
            {
            token.ThrowIfCancellationRequested();
            if (request.Target.Version != Volatile.Read(ref _agentEpoch) || captureSettings.Version != Volatile.Read(ref _targetVersion)) return null;
            using var frame = ScreenCaptureService.CaptureWindow(request.Target.Handle);
            if (frame == null) return null;
            DateTime at = DateTime.UtcNow;
            var cards = CardRecognitionEngine.RecognizeTableState(frame, profile, recognizeLegacyPot: false);
            var context = _contextRecognition.Recognize(frame, profile);
            var observation = TableObservationAssembler.Compose(context, cards, at);
            token.ThrowIfCancellationRequested();
            if (request.Target.Version != Volatile.Read(ref _agentEpoch) || captureSettings.Version != Volatile.Read(ref _targetVersion) || _trackerVersion != captureSettings.Version) return null;
            return _stateTracker.Update(observation);
            }
            finally { _visionGate.Release(); }
        }, token);
        if (fresh == null) return null;
        var prediction = await Task.Run(() => _personalLearning?.Predict(fresh, request.Target.ProfileName), token);
        if (prediction == null) return null;
        return await Dispatcher.InvokeAsync(() =>
        {
            if (_closing || !_agentRunning || request.Target != CurrentAgentTarget() || token.IsCancellationRequested ||
                ManualCardsCheck.IsChecked == true || ManualContextCheck.IsChecked == true ||
                !fresh.IsStable || !fresh.IsHeroTurn || fresh.Validate().Length > 0 || _playRecorder == null) return null;
            _agentObservedState = fresh;
            _playRecorder.Observe(fresh, request.Target);
            if (_playRecorder.DecisionId != request.DecisionId) return null;
            return request with { State = fresh, Prediction = prediction };
        });
    }

    private async Task<bool> VerifyAgentAmountAsync(ExecutionRequest request, double expected, CancellationToken token)
    {
        var region = await Dispatcher.InvokeAsync(() => JsonSerializer.Deserialize<OcrRegionConfig>(JsonSerializer.Serialize(_agentConfiguration.BetInputRegion))!);
        for (int sample = 0; sample < 2; sample++)
        {
            token.ThrowIfCancellationRequested();
            bool matched = await Task.Run(() =>
            {
                if (!_gameInput!.IsTargetReady(request.Target, out _)) return false;
                using var frame = ScreenCaptureService.CaptureWindow(request.Target.Handle);
                if (frame == null) return false;
                var text = _contextRecognition.ReadConfiguredText(frame, region);
                if (text == null || text.Confidence < Math.Max(.8, region.MinimumConfidence)) return false;
                double? amount = TableContextRecognitionService.ParseAmount(text.Text, request.State.AmountUnit == "BB", request.State.BigBlind);
                return amount.HasValue && Math.Abs(amount.Value - expected) <= Math.Max(.0001, Math.Abs(expected) * .000001);
            }, token);
            if (!matched) return false;
            if (sample == 0) await Task.Delay(120, token);
        }
        return true;
    }

    private async void AgentStart_Click(object sender, RoutedEventArgs e)
    {
        if (_agentExecution == null || _personalLearning == null || _agentTraining) { AgentStatusText.Text = "학습이 끝난 뒤 시작하세요."; return; }
        StopAgentSession("새 세션 준비");
        if (!ReadAgentConfiguration(out string error)) { AgentStatusText.Text = error; return; }
        var target = CurrentAgentTarget();
        if (target.Handle == IntPtr.Zero || target.ProcessId == 0) { AgentStatusText.Text = "전체 바탕화면 대신 실제 게임 창을 지정하세요."; return; }
        if (ManualCardsCheck.IsChecked == true || ManualContextCheck.IsChecked == true) { AgentStatusText.Text = "화면 기반 실행에는 카드·상황 수동 보완을 해제하세요."; return; }
        try
        {
            var item = AgentModeComboBox.SelectedItem as ComboBoxItem;
            Enum.TryParse<AgentRunMode>(item?.Tag?.ToString(), out var mode);
            _agentSettings?.Save(_agentConfiguration);
            if (!_agentExecution.Arm(target, _agentConfiguration, mode, explicitSessionArm: true)) { AgentStatusText.Text = _agentExecution.StopReason; return; }
            EnsureHumanObserver();
            _agentCancellation.Dispose(); _agentCancellation = new();
            _agentRunId = Guid.NewGuid(); _agentRunning = true;
            _agentHeartbeat.Start();
            AgentStatusText.Text = mode == AgentRunMode.DryRun ? "모의 실행 시작 · 실제 클릭하지 않습니다." : "세션 시작 · 게임 창으로 복귀하세요. 중지는 F8입니다.";
            await CaptureAndAnalyzeAsync();
        }
        catch (Exception ex) { StopAgentSession($"시작 실패: {ex.Message}"); }
    }

    private async void AgentApprove_Click(object sender, RoutedEventArgs e)
    {
        if (_agentApprovalWaiting) return;
        var pending = _agentExecution?.Pending;
        var actionContext = _pendingApprovalContext;
        if (pending == null || _gameInput == null || actionContext == null) return;
        long epoch = _agentEpoch;
        long sessionVersion = _agentSessionVersion;
        _agentApprovalWaiting = true;
        AgentApproveButton.IsEnabled = false;
        AgentStatusText.Text = "5초 안에 게임 창으로 돌아가세요. 같은 결정만 한 번 실행합니다.";
        var token = _agentCancellation.Token;
        try
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
            {
                if (pending.Target != CurrentAgentTarget()) return;
                if (_gameInput.IsTargetReady(pending.Target, out _))
                {
                    var result = await _agentExecution!.ConfirmPendingAsync(pending.DecisionId, token);
                    bool current = !_closing && epoch == _agentEpoch && sessionVersion == _agentSessionVersion;
                    if (result.InputSent || current && result.Success)
                        RecordAgentResult(pending, current ? result : result with { Success = false, Message = "승인 세션 종료 후 도착한 입력으로 실제 행동은 미확인입니다." }, actionContext);
                    if (!current) return;
                    AgentStatusText.Text = result.Message;
                    _pendingApprovalContext = null;
                    if (!_agentExecution.IsArmed) StopAgentSession(_agentExecution.StopReason);
                    return;
                }
                await Task.Delay(100, token);
            }
            StopAgentSession("승인 후 게임 창 복귀 시간이 지나 중지했습니다.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StopAgentSession(ex.Message); }
        finally
        {
            if (epoch == _agentEpoch && sessionVersion == _agentSessionVersion)
            { _agentApprovalWaiting = false; if (!_closing) AgentApproveButton.IsEnabled = _agentExecution?.Pending != null; }
        }
    }

    private void StopAgentSession(string reason)
    {
        _agentSessionVersion++;
        _agentRunning = false;
        _agentApprovalWaiting = false;
        if (_playRecorder?.IsRecording == true) _agentHeartbeat.Start(); else _agentHeartbeat.Stop();
        _agentCancellation.Cancel();
        _agentExecution?.Disarm(reason);
        _pendingApprovalContext = null;
        try { _agentAudit?.ClosePending(reason); } catch (Exception ex) { LogStartup($"[Agent audit] {ex.Message}"); }
        if (AgentApproveButton != null) AgentApproveButton.IsEnabled = false;
        if (AgentStatusText != null) AgentStatusText.Text = reason;
        if (_playRecorder?.IsRecording != true) _humanObserver?.Stop();
    }

    private void StopAllAgentWork(string reason)
    {
        StopAgentSession(reason);
        try { _playRecorder?.StopSession(); }
        catch (Exception ex) { if (AgentStatusText != null) AgentStatusText.Text = reason + " 기록 종료: " + ex.Message; }
        finally
        {
            _agentControlsUpdating = true;
            if (AgentRecordingCheck != null) AgentRecordingCheck.IsChecked = false;
            _agentControlsUpdating = false;
            _humanObserver?.Stop();
            _agentHeartbeat.Stop();
        }
        RefreshAgentRecords();
    }

    private void AgentStop_Click(object sender, RoutedEventArgs e) => StopAllAgentWork("사용자가 중지했습니다.");

    private async void AgentTrain_Click(object sender, RoutedEventArgs e)
    {
        if (_agentTraining || _personalLearning == null || _playJournal == null) return;
        StopAgentSession("개인 모델 학습 중에는 실행을 중지합니다.");
        if (!ReadAgentConfiguration(out string error)) { AgentStatusText.Text = error; return; }
        _agentTraining = true; AgentTrainButton.IsEnabled = false;
        string profile = _profileManager.CurrentProfile.Name;
        int minimum = _agentConfiguration.MinimumExamples;
        try
        {
            AgentTrainingStatusText.Text = "확정된 사람의 행동으로 모델을 학습하고 별도 핸드/세션을 평가합니다.";
            var report = await Task.Run(() => _personalLearning.Train(_playJournal.Load(), profile, minimum));
            if (_closing) return;
            AgentTrainingStatusText.Text = $"{(report.Success ? "" : "이번 학습 미적용 · 기존 모델 유지.\n")}{report.Message}\n학습 {report.TrainingCount}, 검증 {report.ValidationCount}, " +
                $"검증 정확도 {(report.ValidationAccuracy.HasValue ? report.ValidationAccuracy.Value.ToString("P1") : "미측정")}";
        }
        catch (Exception ex) { AgentTrainingStatusText.Text = $"학습 실패: {ex.Message}"; }
        finally { _agentTraining = false; if (!_closing) AgentTrainButton.IsEnabled = true; }
    }

    private void AgentAddLabel_Click(object sender, RoutedEventArgs e)
    {
        if (_playRecorder == null) return;
        try
        {
            var target = CurrentAgentTarget();
            _agentObservedState = ReadEffectiveState(false);
            _playRecorder.Observe(_agentObservedState, target);
            Enum.TryParse<PlayerActionType>((RecordedActionComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var action);
            var record = _playRecorder.AddManualLabel(target, action, ManualAmountParser.Parse(RecordedAmountInput.Text), note: "사용자가 실제로 선택한 행동으로 직접 표시");
            AgentStatusText.Text = record == null ? _playRecorder.LastStatus : "실제 행동을 수동 기록했습니다.";
            RefreshAgentRecords();
        }
        catch (Exception ex) { AgentStatusText.Text = ex.Message; }
    }

    private void AgentConfirmRecord_Click(object sender, RoutedEventArgs e)
    {
        if (_playRecorder == null || AgentPlaysList.SelectedItem is not PlayListItem item) return;
        try
        {
            _playRecorder.Confirm(item.Id, true, ManualAmountParser.Parse(RecordedAmountInput.Text), "사용자가 실제 행동을 확인");
            AgentStatusText.Text = _playRecorder.LastStatus;
            RefreshAgentRecords();
        }
        catch (Exception ex) { AgentStatusText.Text = ex.Message; }
    }

    private void AgentRejectRecord_Click(object sender, RoutedEventArgs e)
    {
        if (_playRecorder == null || AgentPlaysList.SelectedItem is not PlayListItem item) return;
        try { _playRecorder.Confirm(item.Id, false, "사용자가 학습에서 제외"); RefreshAgentRecords(); }
        catch (Exception ex) { AgentStatusText.Text = ex.Message; }
    }

    private void RefreshAgentRecords()
    {
        if (_playJournal == null || AgentDataStatusText == null) return;
        var file = new FileInfo(_playJournal.FilePath);
        string stamp = _profileManager.CurrentProfile.Name + ":" + (file.Exists ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}" : "empty");
        if (stamp == _lastJournalStamp) return;
        _lastJournalStamp = stamp;
        var plays = (_playRecorder?.Plays ?? Array.Empty<RecordedPlay>()).Concat(_agentAudit?.Records ?? Array.Empty<RecordedPlay>())
            .GroupBy(p => p.Id).Select(g => g.Last()).Where(p => p.ProfileName == _profileManager.CurrentProfile.Name).ToArray();
        int confirmed = plays.Count(p => p.Confirmation == PlayConfirmation.Confirmed && p.Source is PlaySource.HumanClick or PlaySource.ManualLabel);
        int pending = plays.Count(p => p.Confirmation == PlayConfirmation.Pending && p.Source == PlaySource.HumanClick);
        AgentDataStatusText.Text = $"사람의 확정 기록 {confirmed} · 검토 대기 {pending} · 전체 {plays.Length}";
        if (_playJournal.LastErrors.Count > 0) AgentDataStatusText.Text += "\n" + string.Join("\n", _playJournal.LastErrors.Take(2));
        string key = string.Join("|", plays.Select(p => $"{p.Id}:{p.Confirmation}:{p.Amount}"));
        if (key == _lastAgentDataKey) return;
        _lastAgentDataKey = key;
        Guid? selection = (AgentPlaysList.SelectedItem as PlayListItem)?.Id;
        AgentPlaysList.ItemsSource = plays.Where(p => p.Source is PlaySource.HumanClick or PlaySource.ManualLabel)
            .OrderByDescending(p => p.RecordedAtUtc).Take(40).Select(p => new PlayListItem(p.Id,
            $"{p.RecordedAtUtc.ToLocalTime():HH:mm:ss} {p.Action} {NumberText(p.Amount)} · {p.Source} · {p.Confirmation}")).ToArray();
        if (selection.HasValue) AgentPlaysList.SelectedItem = AgentPlaysList.Items.Cast<PlayListItem>().FirstOrDefault(p => p.Id == selection);
    }

    private void AgentRecordSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_playJournal == null || AgentPlaysList.SelectedItem is not PlayListItem item) return;
        var play = _playRecorder?.Plays.FirstOrDefault(p => p.Id == item.Id);
        if (play == null) return;
        var before = play.Before;
        AgentSelectedPlayText.Text = $"{before.Street} · {before.HeroPosition} · 내 카드 {string.Join(" ", before.HeroCards)}\n" +
            $"보드 {string.Join(" ", before.BoardCards)} · 팟 {NumberText(before.PotSize)} · 콜 {NumberText(before.CallAmount)} {before.AmountUnit}\n" +
            $"{play.Action} {NumberText(play.Amount)} · {play.Confirmation}\n{play.Note}";
        RecordedAmountInput.Text = NumberText(play.Amount);
        SelectComboValue(RecordedActionComboBox, play.Action.ToString());
    }

    private void AgentSetButton_Click(object sender, RoutedEventArgs e)
    {
        StopAllAgentWork("실행 버튼 보정 중입니다.");
        if (!Enum.TryParse<PlayerActionType>((sender as Button)?.Tag?.ToString(), out var action)) return;
        OpenRegionSelector($"실제 {action} 버튼 내부", Colors.MediumPurple, region =>
        {
            var button = _agentConfiguration.Buttons.FirstOrDefault(b => b.Action == action);
            if (button == null) { button = new() { Action = action }; _agentConfiguration.Buttons.Add(button); }
            button.Bounds = region; button.Enabled = true;
            _agentSettings?.Save(_agentConfiguration);
        });
    }

    private void AgentSetAmountRegion_Click(object sender, RoutedEventArgs e)
    {
        StopAllAgentWork("금액 입력칸 보정 중입니다.");
        OpenRegionSelector("숫자만 들어가는 베팅 금액 입력칸", Colors.MediumPurple, region =>
        {
            _agentConfiguration.BetInputRegion = new() { Enabled = true, Bounds = region, MinimumConfidence = .8 };
            _agentSettings?.Save(_agentConfiguration);
        });
    }

    private void AgentSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _agentControlsUpdating || _agentSettings == null) return;
        StopAgentSession("에이전트 설정이 변경되어 세션을 중지했습니다.");
    }

    private void AgentOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AgentSettingsStore.DefaultDirectory);
        Process.Start(new ProcessStartInfo(AgentSettingsStore.DefaultDirectory) { UseShellExecute = true });
    }

    private void InvalidateAgentTarget(string reason)
    {
        _agentObservedState = new();
        _agentEpoch++;
        StopAllAgentWork(reason);
        if (_agentSettings != null && _agentProfile != _profileManager.CurrentProfile.Name) LoadAgentProfile();
        string unit = _profileManager.CurrentProfile.AmountsDisplayedInBigBlinds ? "BB" : "칩";
        if (_agentConfiguration.AmountUnit != unit)
        {
            _agentConfiguration.AmountUnit = unit; _agentConfiguration.MaximumActionAmount = 0;
            _agentControlsUpdating = true; AgentMaximumAmountInput.Text = "0"; _agentControlsUpdating = false;
        }
    }

    private void CloseAgentServices()
    {
        StopAllAgentWork("앱을 종료했습니다.");
        _humanObserver?.Dispose();
        _ = Task.Run(() => _personalLearning?.Dispose());
    }
}
