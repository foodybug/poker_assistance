using PokerAssistant.Agent;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Engine;

namespace PokerAssistant.Tests;

/// <summary>모든 입력 경계를 모의 구현으로 대체합니다. 실제 게임·마우스·키보드를 조작하지 않습니다.</summary>
public static class AgentExecutionTests
{
    public static int RunAllTests() => RunAsync().GetAwaiter().GetResult();

    private static async Task<int> RunAsync()
    {
        int passed = 0, failed = 0;
        async Task Check(string name, Func<Task> test)
        {
            try { await test().ConfigureAwait(false); passed++; Console.WriteLine($"[PASS] Agent input: {name}"); }
            catch (Exception ex) { failed++; Console.WriteLine($"[FAIL] Agent input: {name}: {ex.Message}"); }
        }
        void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

        await Check("기본 세션은 비활성", async () =>
        {
            var fixture = new Fixture();
            var result = await fixture.Service.ExecuteAsync(fixture.Request());
            Require(!result.Success && fixture.Input.Calls == 0 && !fixture.Service.IsArmed, result.Message);
        });
        await Check("실제 입력은 이번 세션의 명시적 승인 필요", () =>
        {
            var fixture = new Fixture();
            Require(!fixture.Service.Arm(fixture.Target, fixture.Configuration, AgentRunMode.Automatic), "암묵적 자동 실행 허용");
            return Task.CompletedTask;
        });
        await Check("모의 실행은 입력 인터페이스 호출 0회", async () =>
        {
            var fixture = new Fixture();
            Require(fixture.Service.Arm(fixture.Target, fixture.Configuration, AgentRunMode.DryRun), "모의 세션 설정 실패");
            var result = await fixture.Service.ExecuteAsync(fixture.Request(mode: AgentRunMode.DryRun));
            Require(result.Success && !result.InputSent && fixture.Input.Calls == 0, result.Message);
        });
        await Check("요청으로 모의 세션을 실제 실행으로 승격 불가", async () =>
        {
            var fixture = new Fixture(); fixture.Service.Arm(fixture.Target, fixture.Configuration, AgentRunMode.DryRun);
            Require(!(await fixture.Service.ExecuteAsync(fixture.Request())).Success && fixture.Input.Calls == 0, "모드 승격");
        });
        await Check("승인 모드는 자동 호출로 클릭하지 않음", async () =>
        {
            var fixture = new Fixture(); fixture.Arm(AgentRunMode.ConfirmEach);
            var request = fixture.Request(mode: AgentRunMode.ConfirmEach);
            var result = await fixture.Service.ExecuteAsync(request);
            Require(!result.InputSent && fixture.Service.Pending?.DecisionId == request.DecisionId && fixture.Input.Calls == 0, result.Message);
            Require((await fixture.Service.ConfirmPendingAsync(request.DecisionId)).InputSent, "승인 1회 실행 실패");
            Require(!(await fixture.Service.ConfirmPendingAsync(request.DecisionId)).InputSent && fixture.Input.Calls == 1, "승인 재사용");
        });
        await Check("사용자 승인 후에도 최신 상태를 다시 관측", async () =>
        {
            var fixture = new Fixture(); fixture.Arm(AgentRunMode.ConfirmEach);
            var request = fixture.Request(mode: AgentRunMode.ConfirmEach);
            await fixture.Service.ExecuteAsync(request);
            fixture.Now = fixture.Now.AddSeconds(4);
            fixture.Service.RevalidateAsync = (pending, _) => Task.FromResult<ExecutionRequest?>(pending with { State = pending.State with { ObservedAtUtc = fixture.Now } });
            Require((await fixture.Service.ConfirmPendingAsync(request.DecisionId)).InputSent && fixture.Input.Calls == 1, "최신 재검증 승인 실패");
        });

        (string Name, Func<ExecutionRequest, ExecutionRequest> Change)[] unsafeRequests =
        {
            ("오래된 프레임", request => request with { State = request.State with { ObservedAtUtc = request.State.ObservedAtUtc.AddSeconds(-10) } }),
            ("미래 시각 프레임", request => request with { State = request.State with { ObservedAtUtc = request.State.ObservedAtUtc.AddSeconds(1) } }),
            ("불안정 프레임", request => request with { State = request.State with { IsStable = false } }),
            ("상대 턴", request => request with { State = request.State with { IsHeroTurn = false } }),
            ("카드 미인식", request => request with { State = request.State with { HeroCards = Array.Empty<Card>() } }),
            ("부분 보드", request => request with { State = request.State with { BoardCards = new[] { new Card(Rank.Two, Suit.Clubs) } } }),
            ("낮은 인식 신뢰도", request => request with { State = request.State with { CardConfidence = .2 } }),
            ("NaN 인식 신뢰도", request => request with { State = request.State with { ContextConfidence = double.NaN } }),
            ("낮은 예측 신뢰도", request => request with { Prediction = request.Prediction with { Confidence = .2 } }),
            ("전체 학습 샘플 부족", request => request with { Prediction = request.Prediction with { TrainingExamples = 1 } }),
            ("유사 플레이 지지 사례 부족", request => request with { Prediction = request.Prediction with { SupportingExamples = 1 } }),
            ("모델의 실행 불가 판정", request => request with { Prediction = request.Prediction with { CanExecute = false } }),
            ("프로필 변경", request => request with { Target = request.Target with { ProfileName = "changed" } }),
            ("대상 버전 변경", request => request with { Target = request.Target with { Version = 9 } }),
            ("대상 프로세스 변경", request => request with { Target = request.Target with { ProcessId = 999 } }),
            ("금액 단위 변경", request => request with { State = request.State with { AmountUnit = "BB" } }),
            ("스택 미인식", request => request with { State = request.State with { HeroStack = null } }),
            ("금액 상한 초과", request => request with { State = request.State with { CallAmount = 90 }, Prediction = request.Prediction with { Action = PlayerActionType.Call, Amount = 90 } }),
            ("콜 필요한데 체크", request => request with { State = request.State with { CallAmount = 10 } }),
            ("콜 금액 불일치", request => request with { State = request.State with { CallAmount = 10 }, Prediction = request.Prediction with { Action = PlayerActionType.Call, Amount = 5 } }),
            ("음수 금액", request => request with { Prediction = request.Prediction with { Amount = -1 } }),
            ("허용하지 않은 올인", request => request with { Prediction = request.Prediction with { Action = PlayerActionType.AllIn, Amount = 100 } }),
            ("알 수 없는 행동", request => request with { Prediction = request.Prediction with { Action = PlayerActionType.Unknown } })
        };
        foreach (var test in unsafeRequests)
            await Check(test.Name + " 차단", async () =>
            {
                var fixture = new Fixture(); fixture.Arm();
                var result = await fixture.Service.ExecuteAsync(test.Change(fixture.Request()));
                Require(!result.InputSent && fixture.Input.Calls == 0, result.Message);
            });

        await Check("입력 뒤 관측 승인 전 중복 행동 차단", async () =>
        {
            var fixture = new Fixture(); fixture.Arm(); var request = fixture.Request();
            Require((await fixture.Service.ExecuteAsync(request)).AwaitingObservation, "관측 대기 없음");
            Require(!(await fixture.Service.ExecuteAsync(fixture.Request("other"))).InputSent && fixture.Input.Calls == 1, "관측 전 재실행");
            fixture.Now = fixture.Now.AddMilliseconds(200);
            Require(!fixture.Service.Observe(request.State with { ObservedAtUtc = fixture.Now }, fixture.Target), "내 턴 그대로인데 승인");
            Require(fixture.Service.Observe(request.State with { ObservedAtUtc = fixture.Now, IsHeroTurn = false }, fixture.Target), "턴 종료 승인 실패");
            Require(!(await fixture.Service.ExecuteAsync(request with { State = request.State with { ObservedAtUtc = fixture.Now } })).InputSent, "같은 결정 재사용");
        });
        await Check("최대 행동 횟수 도달 시 중지", async () =>
        {
            var fixture = new Fixture(); fixture.Configuration.MaximumActionsPerSession = 1; fixture.Arm();
            var request = fixture.Request(); await fixture.Service.ExecuteAsync(request); fixture.Now = fixture.Now.AddMilliseconds(200);
            fixture.Service.Observe(request.State with { ObservedAtUtc = fixture.Now, IsHeroTurn = false }, fixture.Target);
            Require(!(await fixture.Service.ExecuteAsync(fixture.Request("other"))).InputSent && fixture.Input.Calls == 1, "횟수 상한 무시");
        });
        await Check("직전 재검증에서 달라진 결정 차단", async () =>
        {
            var fixture = new Fixture(); fixture.Arm();
            fixture.Service.RevalidateAsync = (request, _) => Task.FromResult<ExecutionRequest?>(request with { State = request.State with { PotSize = 999 } });
            Require(!(await fixture.Service.ExecuteAsync(fixture.Request())).InputSent && fixture.Input.Calls == 0, "달라진 상태 실행");
        });
        await Check("전체 학습 20개와 유사 지지 5개를 별도로 검사", async () =>
        {
            var fixture = new Fixture(); fixture.Arm();
            var request = fixture.Request() with { Prediction = fixture.Request().Prediction with { TrainingExamples = 20, SupportingExamples = 5 } };
            Require((await fixture.Service.ExecuteAsync(request)).InputSent, "전체/유사 사례 기준 혼동");
        });
        await Check("동일 의미의 OCR 신뢰도·순서·시각 변화는 허용", async () =>
        {
            var fixture = new Fixture(); fixture.Arm();
            var request = fixture.Request() with { State = fixture.Request().State with
            {
                Opponents = new[] { new PlayerObservation { SeatIndex = 1, IsActive = true, Action = PlayerActionType.Check, Stack = 100, Confidence = .9, RawText = "check" } },
                ActionHistory = new[] { new ActionObservation(1, PlayerActionType.Check, 0, GameStreet.Preflop, fixture.Now.AddSeconds(-1)) }
            } };
            fixture.Service.RevalidateAsync = (pending, _) => Task.FromResult<ExecutionRequest?>(pending with { State = pending.State with
            {
                HeroCards = pending.State.HeroCards.Reverse().ToArray(),
                Opponents = pending.State.Opponents.Select(player => player with { Confidence = .95, RawText = "CHECK" }).ToArray(),
                ActionHistory = pending.State.ActionHistory.Select(history => history with { ObservedAtUtc = history.ObservedAtUtc.AddMilliseconds(10) }).ToArray()
            } });
            Require((await fixture.Service.ExecuteAsync(request)).InputSent && fixture.Input.Calls == 1, "의미가 같은 상태 거부");
        });
        await Check("레이즈 이력이 미확인인 최소 증액은 추측하지 않음", async () =>
        {
            var fixture = new Fixture(); fixture.Arm(); var request = fixture.Raise();
            request = request with { State = request.State with { LastOpponentAction = PlayerActionType.Raise, ActionHistory = Array.Empty<ActionObservation>() } };
            Require(!(await fixture.Service.ExecuteAsync(request)).InputSent && fixture.Input.Calls == 0, "최소 증액 추측");
        });
        await Check("실패한 입력을 자동 재시도하지 않음", async () =>
        {
            var fixture = new Fixture(); fixture.Input.Succeed = false; fixture.Arm();
            await fixture.Service.ExecuteAsync(fixture.Request());
            await fixture.Service.ExecuteAsync(fixture.Request("new-id"));
            Require(!fixture.Service.IsArmed && fixture.Input.Calls == 1, "입력 실패 후 재시도");
        });
        await Check("명시적으로 허용하고 한도 내인 올인만 가능", async () =>
        {
            var fixture = new Fixture(); fixture.Configuration.AllowAllIn = true; fixture.Configuration.MaximumActionAmount = 100; fixture.Arm();
            var request = fixture.Request() with { Prediction = fixture.Request().Prediction with { Action = PlayerActionType.AllIn, Amount = 100 } };
            Require((await fixture.Service.ExecuteAsync(request)).InputSent, "허용된 올인 차단");
        });

        await Check("Windows 입력도 서비스 세션 없이는 전송하지 않음", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform(); var windows = new WindowsGameInput(platform, () => fixture.Now);
            var result = await windows.ExecuteAsync(fixture.Request(), fixture.Configuration, default);
            Require(!result.InputSent && platform.InputOperations == 0, "단독 입력 허용");
        });
        await Check("Windows 모의 실행도 OS 경계 호출 0회", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform(); var windows = new WindowsGameInput(platform, () => fixture.Now);
            var result = await windows.ExecuteAsync(fixture.Request(mode: AgentRunMode.DryRun), fixture.Configuration, default);
            Require(result.Success && !result.InputSent && platform.InputOperations == 0, "모의 OS 입력");
        });
        await Check("최종 재검증의 NaN 신뢰도 차단", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform(); var service = NativeService(fixture, platform, out var windows);
            windows.RevalidateAsync = (request, _) => Task.FromResult<ExecutionRequest?>(request with { State = request.State with { CardConfidence = double.NaN } });
            Require(!(await service.ExecuteAsync(fixture.Request())).InputSent && platform.InputOperations == 0, "최종 NaN 입력");
        });
        await Check("전경이 아닌 대상에는 입력하지 않음", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform { Ready = false }; var service = NativeService(fixture, platform, out _);
            Require(!(await service.ExecuteAsync(fixture.Request())).InputSent && platform.InputOperations == 0, "비전경 입력");
        });
        await Check("ROI가 가려져 있으면 클릭하지 않음", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform { Obscured = true }; var service = NativeService(fixture, platform, out _);
            Require(!(await service.ExecuteAsync(fixture.Request())).InputSent && platform.InputOperations == 0, "가려진 버튼 입력");
        });
        await Check("금액 OCR 확인 없이는 입력칸에도 입력하지 않음", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform(); var service = NativeService(fixture, platform, out _);
            Require(!(await service.ExecuteAsync(fixture.Raise())).InputSent && platform.InputOperations == 0, "검증 콜백 없이 베팅");
        });
        await Check("금액 입력→OCR 확인→행동 클릭 순서", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform(); var service = NativeService(fixture, platform, out var windows);
            windows.AmountVerifierAsync = (_, amount, _) => { platform.Events.Add("verify:" + amount.ToString(System.Globalization.CultureInfo.InvariantCulture)); return Task.FromResult(amount == 35.5); };
            var result = await service.ExecuteAsync(fixture.Raise());
            Require(result.Success && platform.Events.SequenceEqual(new[] { "click", "select-all", "text:35.5", "verify:35.5", "click" }), string.Join(",", platform.Events));
        });
        await Check("OCR 금액 불일치면 행동 클릭하지 않고 세션 중지", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform(); var service = NativeService(fixture, platform, out var windows);
            windows.AmountVerifierAsync = (_, _, _) => Task.FromResult(false);
            var result = await service.ExecuteAsync(fixture.Raise());
            Require(!result.Success && result.InputSent && platform.Clicks == 1 && !service.IsArmed, "불일치 금액 실행");
        });
        await Check("금액 입력 도중 창 이동하면 추가 입력 중지", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform(); var service = NativeService(fixture, platform, out var windows);
            windows.AmountVerifierAsync = (_, _, _) => Task.FromResult(true);
            platform.AfterTyping = () => platform.Bounds = platform.Bounds with { Left = 999 };
            var result = await service.ExecuteAsync(fixture.Raise());
            Require(!result.Success && platform.Clicks == 1 && !service.IsArmed, "이동한 창에 클릭");
        });
        await Check("금액 입력 도중 취소하면 행동 클릭 중지", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform(); var service = NativeService(fixture, platform, out var windows);
            windows.AmountVerifierAsync = (_, _, _) => Task.FromResult(true);
            using var cancellation = new CancellationTokenSource(); platform.AfterTyping = cancellation.Cancel;
            var result = await service.ExecuteAsync(fixture.Raise(), cancellation.Token);
            Require(!result.Success && platform.Clicks == 1 && !service.IsArmed, "취소 후 클릭");
        });
        await Check("금액 입력 도중 세션 해제하면 행동 클릭 중지", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform(); var service = NativeService(fixture, platform, out var windows);
            windows.AmountVerifierAsync = (_, _, _) => Task.FromResult(true);
            platform.AfterTyping = () => service.Disarm("mock F8");
            var result = await service.ExecuteAsync(fixture.Raise());
            Require(!result.Success && platform.Clicks == 1 && !service.IsArmed, "세션 해제 후 클릭");
        });
        await Check("금액 입력 도중 전경 변경하면 행동 클릭 중지", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform(); var service = NativeService(fixture, platform, out var windows);
            windows.AmountVerifierAsync = (_, _, _) => Task.FromResult(true);
            platform.AfterTyping = () => platform.Ready = false;
            var result = await service.ExecuteAsync(fixture.Raise());
            Require(!result.Success && platform.Clicks == 1 && !service.IsArmed, "전경 변경 후 클릭");
        });
        await Check("금액 확인 동안 오래된 프레임이 되면 중지", async () =>
        {
            var fixture = new Fixture(); var platform = new MockPlatform(); var service = NativeService(fixture, platform, out var windows);
            windows.AmountVerifierAsync = (_, _, _) => { fixture.Now = fixture.Now.AddSeconds(10); return Task.FromResult(true); };
            var result = await service.ExecuteAsync(fixture.Raise());
            Require(!result.Success && platform.Clicks == 1, "오래된 최종 상태 실행");
        });
        await Check("주입 입력은 사람 플레이 기록에서 제외", () =>
        {
            Require(HumanClickObserver.ShouldRecord(0, UIntPtr.Zero), "정상 클릭 제외");
            Require(!HumanClickObserver.ShouldRecord(1, UIntPtr.Zero) && !HumanClickObserver.ShouldRecord(2, UIntPtr.Zero) &&
                !HumanClickObserver.ShouldRecord(0, WindowsGameInput.InjectedInputTag), "주입 클릭 기록");
            return Task.CompletedTask;
        });

        Console.WriteLine($"=== Agent input regression: {passed} passed, {failed} failed; native OS input 0 ===");
        return failed;
    }

    private static AgentExecutionService NativeService(Fixture fixture, MockPlatform platform, out WindowsGameInput windows)
    {
        windows = new WindowsGameInput(platform, () => fixture.Now);
        var service = new AgentExecutionService(windows, () => fixture.Now);
        if (!service.Arm(fixture.Target, fixture.Configuration, AgentRunMode.Automatic, explicitSessionArm: true)) throw new InvalidOperationException(service.StopReason);
        return service;
    }

    private sealed class Fixture
    {
        public DateTime Now = new(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
        public AgentTarget Target = new((IntPtr)123, "test", 1) { ProcessId = 42 };
        public AgentConfiguration Configuration = new()
        {
            ProfileName = "test", MaximumActionAmount = 50, MinimumExamples = 20,
            Buttons = Enum.GetValues<PlayerActionType>().Where(action => action != PlayerActionType.Unknown)
                .Select(action => new AgentButtonBinding { Action = action, Enabled = true, Bounds = new(.7f, .8f, .1f, .1f) }).ToList(),
            BetInputRegion = new OcrRegionConfig { Enabled = true, Bounds = new(.2f, .8f, .2f, .1f) }
        };
        public MockInput Input = new();
        public AgentExecutionService Service;
        public Fixture() => Service = new(Input, () => Now);
        public void Arm(AgentRunMode mode = AgentRunMode.Automatic)
        {
            if (!Service.Arm(Target, Configuration, mode, explicitSessionArm: true)) throw new InvalidOperationException(Service.StopReason);
        }
        public ExecutionRequest Request(string id = "decision", AgentRunMode mode = AgentRunMode.Automatic) => new(id, Target,
            new TableState
            {
                HeroCards = new[] { new Card(Rank.Ace, Suit.Spades), new Card(Rank.King, Suit.Hearts) }, PotSize = 100, CallAmount = 0,
                HeroStack = 100, EffectiveStack = 100, HeroCommittedBet = 5, BigBlind = 2, HeroPosition = Position.BTN, OpponentCount = 1,
                IsStable = true, IsHeroTurn = true, CardConfidence = .99, ContextConfidence = .99, ObservedAtUtc = Now
            }, new LearnedAction { Action = PlayerActionType.Check, CanExecute = true, Confidence = .95, SupportingExamples = 30, TrainingExamples = 40, ModelId = "model" }, mode);
        public ExecutionRequest Raise() => Request() with
        {
            State = Request().State with { CallAmount = 10, OpponentBetAmount = 10, LastOpponentAction = PlayerActionType.Bet },
            Prediction = Request().Prediction with { Action = PlayerActionType.Raise, Amount = 30.5 }
        };
    }
    private sealed class MockInput : IGameInput
    {
        public int Calls;
        public bool Succeed = true;
        public bool IsTargetReady(AgentTarget target, out string reason) { reason = ""; return true; }
        public Task<AgentExecutionResult> ExecuteAsync(ExecutionRequest request, AgentConfiguration configuration, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new AgentExecutionResult(Succeed, true, true, Succeed ? "mock" : "mock failure"));
        }
    }
    private sealed class MockPlatform : IWindowsGamePlatform
    {
        public bool Ready = true, Obscured;
        public int Clicks, InputOperations;
        public List<string> Events = new();
        public Action? AfterTyping;
        public AgentWindowBounds Bounds = new(100, 200, 1000, 600);
        public bool TryGetTarget(AgentTarget target, out AgentWindowSnapshot snapshot, out string reason)
        {
            snapshot = new(target.Handle, target.ProcessId, Bounds); reason = Ready ? "" : "mock not foreground"; return Ready;
        }
        public bool IsPointOnTarget(AgentTarget target, int x, int y) => !Obscured;
        public bool Click(int x, int y) { Clicks++; InputOperations++; Events.Add("click"); return true; }
        public bool SelectAll() { InputOperations++; Events.Add("select-all"); return true; }
        public bool TypeText(string text) { InputOperations++; Events.Add("text:" + text); AfterTyping?.Invoke(); return true; }
    }
}
