using System.Drawing;
using System.IO;
using PokerAssistant.Agent;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Engine;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

public static class AgentIntegrationTests
{
    public static int RunAllTests()
    {
        int failed = 0, passed = 0;
        string parent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "agent-integration-tests"));
        string directory = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        void Check(string name, Func<bool> test)
        {
            try { if (!test()) throw new InvalidOperationException("검증 조건 불일치"); Console.WriteLine($"[PASS] Agent integration: {name}"); passed++; }
            catch (Exception ex) { Console.WriteLine($"[FAIL] Agent integration: {name}: {ex.Message}"); failed++; }
        }
        try
        {
            Directory.CreateDirectory(directory);
            Check("게임 프로필별 설정 저장 및 손상된 설정 복구", () =>
            {
                string settingsDirectory = Path.Combine(directory, "settings");
                var settings = new AgentSettingsStore(settingsDirectory);
                var config = settings.Load("WPL fixture");
                if (config.Buttons.Count != 6 || config.Buttons.Any(b => b.Enabled)) return false;
                config.MaximumActionAmount = 15;
                settings.Save(config);
                if (settings.Load("WPL fixture").MaximumActionAmount != 15) return false;
                File.WriteAllText(Directory.GetFiles(settingsDirectory, "*.json").Single(), "{broken");
                return settings.Load("WPL fixture").MaximumActionAmount == 0 && settings.LastError.Length > 0;
            });
            Check("내 좌석 액션 OCR이 원본 후속 관측에 보존", () =>
            {
                using var image = new Bitmap(200, 100);
                using (var graphics = Graphics.FromImage(image))
                {
                    graphics.Clear(Color.Blue);
                    graphics.FillRectangle(Brushes.Red, 80, 0, 40, 20);
                }
                using var context = new TableContextRecognitionService(crop =>
                    new OcrTextResult(crop.GetPixel(1, 1).R > 200 ? "FOLD" : "Pot 100", .97));
                var profile = new GameProfile
                {
                    PotRegion = new(0, 0, .2f, .2f), ActionButtonsOcrEnabled = false,
                    SeatRegions = new() { new() { SeatIndex = 0, IsHero = true, Enabled = true,
                        ActionRegion = new() { Enabled = true, Bounds = new(.4f, 0, .2f, .2f) } } }
                };
                var raw = context.Recognize(image, profile);
                var missingCards = new CardRecognitionEngine.RecognitionResult(new(), new(), 0, 0, false, false, "없음", "") { IsValid = false };
                var assembled = TableObservationAssembler.Compose(raw, missingCards, DateTime.UtcNow);
                return assembled.HeroAction == PlayerActionType.Fold && assembled.HeroActionConfidence == .97 && assembled.HeroCards.Count == 0;
            });
            Check("사람 기록 → 저장 → 분리 학습 → 재로딩 → 모의 입력 장치의 자동 행동", () =>
            {
                const string profileName = "Agent end-to-end fixture";
                var journal = new PlayJournal(Path.Combine(directory, "plays"));
                var session = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
                for (int i = 0; i < 60; i++)
                {
                    bool strong = i % 2 == 0;
                    DateTime at = DateTime.UtcNow.AddMinutes(-2).AddSeconds(i);
                    var state = State(strong) with { ObservedAtUtc = at };
                    journal.Append(new RecordedPlay
                    {
                        SessionId = session[i / 10], HandId = "hand-" + i, DecisionId = "decision-" + i,
                        ProfileName = profileName, RecordedAtUtc = at,
                        Before = state, Action = strong ? PlayerActionType.Call : PlayerActionType.Fold,
                        Amount = strong ? 10 : 0, Source = PlaySource.ManualLabel, Confirmation = PlayConfirmation.Confirmed
                    });
                }
                string models = Path.Combine(directory, "models");
                using (var learner = new ImitationLearningService(models))
                {
                    var report = learner.Train(journal.Load(), profileName);
                    if (!report.Success || report.ValidationAccuracy is not >= .9) return false;
                }
                using var loaded = new ImitationLearningService(models);
                var query = State(true);
                var prediction = loaded.Predict(query, profileName);
                if (!prediction.CanExecute || prediction.Action != PlayerActionType.Call || prediction.Amount != 10) return false;
                var input = new FakeInput();
                var executor = new AgentExecutionService(input);
                var target = new AgentTarget(new IntPtr(123), profileName, 1) { ProcessId = 99 };
                var configuration = new AgentConfiguration
                {
                    ProfileName = profileName, MinimumExamples = 20, MaximumActionAmount = 15,
                    MaximumActionsPerSession = 1, Buttons = new() { new() { Action = PlayerActionType.Call, Enabled = true, Bounds = new(.6f, .8f, .2f, .1f) } }
                };
                if (!executor.Arm(target, configuration, AgentRunMode.Automatic, explicitSessionArm: true)) return false;
                var request = new ExecutionRequest("test-decision", target, query, prediction, AgentRunMode.Automatic);
                var result = executor.ExecuteAsync(request).GetAwaiter().GetResult();
                var duplicate = executor.ExecuteAsync(request).GetAwaiter().GetResult();
                return result.Success && result.InputSent && !duplicate.InputSent && input.Calls == 1;
            });
        }
        finally
        {
            string resolved = Path.GetFullPath(directory);
            if (resolved.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(Path.GetFileName(resolved), "N", out _) && Directory.Exists(resolved)) Directory.Delete(resolved, true);
        }
        Console.WriteLine($"=== Agent integration: {passed} passed, {failed} failed; native OS input 0 ===");
        return failed;
    }

    private static TableState State(bool strong) => new()
    {
        HeroCards = strong ? new[] { new Card(Rank.Ace, Suit.Spades), new Card(Rank.Ace, Suit.Hearts) }
            : new[] { new Card(Rank.Seven, Suit.Spades), new Card(Rank.Two, Suit.Hearts) },
        PotSize = 100, CallAmount = 10, HeroStack = 200, EffectiveStack = 200, BigBlind = 1, HeroCommittedBet = 0,
        HeroPosition = Position.BTN, OpponentCount = 1, LastOpponentAction = PlayerActionType.Bet, OpponentBetAmount = 10,
        IsStable = true, IsHeroTurn = true, CardConfidence = 1, ContextConfidence = 1, ObservedAtUtc = DateTime.UtcNow
    };

    private sealed class FakeInput : IGameInput
    {
        public int Calls;
        public bool IsTargetReady(AgentTarget target, out string reason) { reason = ""; return true; }
        public Task<AgentExecutionResult> ExecuteAsync(ExecutionRequest request, AgentConfiguration configuration, CancellationToken cancellationToken)
        { Calls++; return Task.FromResult(new AgentExecutionResult(true, true, true, "테스트 장치 · 실제 OS 입력 없음")); }
    }
}
