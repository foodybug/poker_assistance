using System.IO;
using System.Text;
using PokerAssistant.Agent;
using PokerAssistant.Core;
using PokerAssistant.Engine;

namespace PokerAssistant.Tests;

public static class PlayRecordingTests
{
    public static int RunAllTests()
    {
        int passed = 0, failed = 0;
        void Check(bool condition, string name)
        {
            if (condition) { passed++; Console.WriteLine($"[PASS] Play: {name}"); }
            else { failed++; Console.WriteLine($"[FAIL] Play: {name}"); }
        }
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "PokerAssistant.PlayTests"));
        string root = Path.GetFullPath(Path.Combine(parent, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        DateTime now = new(2026, 12, 8, 1, 0, 0, DateTimeKind.Utc);
        var target = new AgentTarget(new IntPtr(12345), "WPL 6인", 1);
        var hero = new[] { new Card(Rank.Ace, Suit.Spades), new Card(Rank.King, Suit.Hearts) };
        TableState State(double call = 20) => new()
        {
            HeroCards = hero.ToArray(), PotSize = 100, CallAmount = call, HeroStack = 100, HeroCommittedBet = 10,
            HeroPosition = Position.BTN, OpponentCount = 1, CardConfidence = .99, ContextConfidence = .99,
            IsStable = true, IsHeroTurn = true, ObservedAtUtc = now
        };
        (PlayJournal Journal, PlayRecordingService Service) NewService(string name, bool start = true)
        {
            var journal = new PlayJournal(Path.Combine(root, name));
            var service = new PlayRecordingService(journal, () => now);
            if (start) service.StartSession(target.ProfileName);
            return (journal, service);
        }
        TableState After(TableState before, double amount, PlayerActionType action = PlayerActionType.Unknown)
        {
            now = now.AddMilliseconds(150);
            return before with
            {
                HeroStack = before.HeroStack - amount, HeroCommittedBet = before.HeroCommittedBet + amount,
                HeroAction = action, HeroActionConfidence = action == PlayerActionType.Unknown ? 0 : .99,
                IsStable = false, IsHeroTurn = false, ObservedAtUtc = now
            };
        }
        RecordedPlay? TwoAfter(PlayRecordingService service, TableState before, double amount, PlayerActionType action = PlayerActionType.Unknown)
        {
            service.ConfirmPending(After(before, amount, action));
            return service.ConfirmPending(After(before, amount, action));
        }
        bool TrainingLabel(RecordedPlay p) => p.Confirmation == PlayConfirmation.Confirmed && p.Source is PlaySource.HumanClick or PlaySource.ManualLabel;

        try
        {
            var journal = new PlayJournal(Path.Combine(root, "journal"));
            var record = new RecordedPlay { SessionId = Guid.NewGuid(), Action = PlayerActionType.Call, Amount = 20, Before = State(), Confirmation = PlayConfirmation.Pending };
            journal.Append(record);
            journal.Append(record with { Confirmation = PlayConfirmation.Confirmed, Note = "실제 행동 확인" });
            Check(journal.Load().Count == 1 && journal.Load()[0].Confirmation == PlayConfirmation.Confirmed, "JSONL 동일 Id 최신 이벤트 upsert");
            File.AppendAllText(journal.FilePath, "{ invalid event }\n{\"Id\":", Encoding.UTF8);
            Check(journal.Load().Count == 1 && journal.LastErrors.Count == 2, "손상 행·잘린 마지막 행을 건너뛰고 복구 오류 노출");
            journal.Append(record with { Id = Guid.NewGuid() });
            Check(journal.Load().Count == 2 && journal.LastErrors.Count == 2, "잘린 마지막 행 뒤에도 다음 이벤트를 분리하여 저장");
            var secondWriter = new PlayJournal(Path.Combine(root, "journal"));
            Parallel.For(0, 24, i => (i % 2 == 0 ? journal : secondWriter).Append(record with { Id = Guid.NewGuid(), Note = i.ToString() }));
            Check(journal.Load().Count == 26 && journal.LastErrors.Count == 2, "복수 journal 인스턴스·스레드 동시 append 손실 방지");
            var invalidSchema = new PlayJournal(Path.Combine(root, "invalid-schema"));
            File.WriteAllText(invalidSchema.FilePath, $"{{\"Id\":\"{Guid.NewGuid()}\",\"Before\":{{\"HeroCards\":null}}}}\n");
            Check(invalidSchema.Load().Count == 0 && invalidSchema.LastErrors.Count == 1, "JSON 문법이 맞아도 snapshot 필수 목록 손상은 복구에서 제외");

            var off = NewService("off", false);
            var observed = State();
            off.Service.Observe(observed, target);
            string decision = off.Service.DecisionId;
            Check(decision.Length > 0 && off.Service.CurrentHandId.Length > 0 && off.Journal.Load().Count == 0, "기록 OFF 상태에서도 실행용 핸드·결정 키 추적");
            now = now.AddMilliseconds(100);
            off.Service.Observe(observed with { ObservedAtUtc = now, CardConfidence = .95, ContextConfidence = .8, HeroStack = 99.9, HeroCommittedBet = null, Status = "다른 표시" }, target);
            Check(off.Service.DecisionId == decision, "시각·신뢰도·표시·스택 미세 변화로 동일 결정 키를 바꾸지 않음");
            off.Service.Observe(observed with { ObservedAtUtc = now, IsHeroTurn = false }, target);
            off.Service.Observe(observed with { ObservedAtUtc = now, IsHeroTurn = true }, target);
            Check(off.Service.DecisionId == decision, "같은 논리 상태의 일시적 턴 표식 누락으로 실행 키를 갱신하지 않음");
            Check(off.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now) == null && off.Journal.Load().Count == 0, "기록 OFF에서는 클릭을 저장하지 않음");

            var call = NewService("call");
            var before = State();
            call.Service.Observe(before, target);
            var pending = call.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now);
            Check(pending?.Confirmation == PlayConfirmation.Pending && !TrainingLabel(pending), "버튼 클릭만으로 학습 라벨을 확정하지 않음");
            Check(call.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now) == null && call.Journal.Load().Count == 1, "중복 클릭을 추가 기록하지 않음");
            var firstAfter = After(before, 20);
            Check(call.Service.ConfirmPending(firstAfter) == null && call.Service.Pending != null, "후속 화면 첫 프레임은 검증 대기");
            Check(call.Service.ConfirmPending(firstAfter) == null && call.Service.Pending != null, "같은 후속 프레임을 두 번 보내도 확정하지 않음");
            var confirmedCall = call.Service.ConfirmPending(After(before, 20));
            Check(confirmedCall?.Confirmation == PlayConfirmation.Confirmed && confirmedCall.Amount == 20 && confirmedCall.Before.HeroStack == 100 && confirmedCall.After?.HeroStack == 80,
                "서로 다른 후속 프레임의 실제 콜 투입액 확인 및 클릭 전 상태 보존");
            Check(call.Journal.Load().Count == 1 && TrainingLabel(call.Journal.Load()[0]), "확인 이벤트는 기존 Id를 갱신하고 실제 인간 라벨만 학습 가능");

            foreach (var example in new[] { (Name: "bet", Action: PlayerActionType.Bet, Call: 0d, Amount: 30d),
                (Name: "raise", Action: PlayerActionType.Raise, Call: 20d, Amount: 60d),
                (Name: "allin", Action: PlayerActionType.AllIn, Call: 20d, Amount: 100d) })
            {
                var setup = NewService(example.Name);
                before = State(example.Call);
                setup.Service.Observe(before, target);
                var p = setup.Service.CaptureHumanAction(target, example.Action, null, now);
                var result = TwoAfter(setup.Service, before, example.Amount);
                Check(p?.Amount == null && result?.Confirmation == PlayConfirmation.Confirmed && result.Amount == example.Amount,
                    $"{example.Action} amount null 클릭의 실제 추가 투입액 자동 확인");
            }

            foreach (var example in new[] { (Name: "check", Action: PlayerActionType.Check, Call: 0d), (Name: "fold", Action: PlayerActionType.Fold, Call: 20d) })
            {
                var setup = NewService(example.Name);
                before = State(example.Call);
                setup.Service.Observe(before, target);
                setup.Service.CaptureHumanAction(target, example.Action, null, now);
                TwoAfter(setup.Service, before, 0);
                Check(setup.Service.Pending?.Confirmation == PlayConfirmation.Pending, $"{example.Action} 화면 금액 무변화만으로 행동 확정 금지");
                var result = TwoAfter(setup.Service, before, 0, example.Action);
                Check(result?.Confirmation == PlayConfirmation.Confirmed && result.Amount == 0, $"{example.Action} 명시적 내 액션 후속 관측으로만 자동 확인");
            }

            var oldCheck = NewService("old-check");
            before = State(0) with { HeroAction = PlayerActionType.Check, HeroActionConfidence = .99 };
            oldCheck.Service.Observe(before, target);
            oldCheck.Service.CaptureHumanAction(target, PlayerActionType.Check, null, now);
            Check(TwoAfter(oldCheck.Service, before, 0, PlayerActionType.Check) == null && oldCheck.Service.Pending != null,
                "클릭 전부터 남아 있던 체크 표식을 새 행동으로 오인하지 않음");

            var mismatched = NewService("opposite");
            before = State(); mismatched.Service.Observe(before, target);
            mismatched.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now);
            Check(mismatched.Service.ConfirmPending(After(before, 20, PlayerActionType.Raise))?.Confirmation == PlayConfirmation.Rejected,
                "관측된 실제 액션이 클릭 라벨과 반대면 제외");

            var targetChange = NewService("target");
            before = State(); targetChange.Service.Observe(before, target);
            targetChange.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now);
            targetChange.Service.Observe(State(), target with { Version = 2 });
            Check(targetChange.Journal.Load()[0].Confirmation == PlayConfirmation.Rejected && targetChange.Service.Pending == null,
                "대상 보정 버전 변경 시 보류 클릭 제외");

            var handChange = NewService("hand");
            before = State(); handChange.Service.Observe(before, target);
            handChange.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now);
            handChange.Service.Observe(State() with { HeroCards = new[] { new Card(Rank.Three, Suit.Clubs), new Card(Rank.Four, Suit.Hearts) } }, target);
            Check(handChange.Journal.Load()[0].Confirmation == PlayConfirmation.Rejected, "새 홀카드 핸드로 바뀌면 보류 클릭 제외");

            var sameCards = NewService("same-cards");
            before = State(); sameCards.Service.Observe(before, target);
            string hand = sameCards.Service.CurrentHandId;
            sameCards.Service.Observe(State() with { HeroPosition = null }, target);
            sameCards.Service.Observe(State() with { HeroPosition = Position.SB }, target);
            Check(sameCards.Service.CurrentHandId != hand, "프리플랍 같은 홀카드 연속 배분도 확인된 포지션 이동으로 핸드 분리");

            var timeout = NewService("timeout");
            before = State(); timeout.Service.Observe(before, target);
            timeout.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now);
            now = now.AddSeconds(9);
            Check(timeout.Service.ConfirmPending(State())?.Confirmation == PlayConfirmation.Rejected, "시간 초과 클릭은 자동 학습에서 제외");

            var restart = NewService("restart");
            before = State(); restart.Service.Observe(before, target);
            restart.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now);
            _ = new PlayRecordingService(restart.Journal, () => now);
            Check(restart.Journal.Load()[0].Confirmation == PlayConfirmation.Rejected, "앱 재시작의 미확정 클릭은 확인 완료로 복원하지 않음");

            var manual = NewService("manual");
            before = State(0); manual.Service.Observe(before, target);
            var manualPending = manual.Service.CaptureHumanAction(target, PlayerActionType.Bet, null, now);
            Check(manual.Service.Confirm(manualPending!.Id, true) == null, "베팅 실제 금액 없는 수동 확인은 학습 확정 불가");
            var manuallyConfirmed = manual.Service.Confirm(manualPending.Id, true, 45, "실제로 45 추가 투입");
            Check(manuallyConfirmed?.Amount == 45 && manuallyConfirmed.Confirmation == PlayConfirmation.Confirmed && manual.Journal.Load().Count == 1,
                "사용자 확인 금액으로 실제 베팅 라벨 수정·확정");

            var label = NewService("manual-label");
            before = State(0); label.Service.Observe(before, target);
            Check(label.Service.AddManualLabel(target, PlayerActionType.Bet, null) == null, "수동 실제 라벨도 베팅 금액 미확인은 보류");
            var manualLabel = label.Service.AddManualLabel(target, PlayerActionType.Bet, 30);
            Check(manualLabel?.Source == PlaySource.ManualLabel && TrainingLabel(manualLabel), "실제로 한 행동의 명시적 사용자 라벨만 학습 후보");

            var agent = NewService("agent");
            before = State(); agent.Service.Observe(before, target);
            agent.Service.RecordExternalAction(target, PlayerActionType.Call, null, PlaySource.Agent, now);
            var agentPlay = TwoAfter(agent.Service, before, 20);
            Check(agentPlay?.Source == PlaySource.Agent && !TrainingLabel(agentPlay), "에이전트 실행은 실제 확인되어도 인간 학습 라벨에서 제외");
            var simulation = NewService("simulation");
            before = State(); simulation.Service.Observe(before, target);
            var dryRun = simulation.Service.RecordExternalAction(target, PlayerActionType.Call, null, PlaySource.Simulation, now);
            Check(dryRun?.Source == PlaySource.Simulation && !TrainingLabel(dryRun) && simulation.Service.Pending == null,
                "Dry run은 인간 학습·후속 실제 행동 확인에서 제외");

            var stale = NewService("stale");
            stale.Service.Observe(State() with { ObservedAtUtc = now.AddSeconds(-3) }, target);
            Check(stale.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now) == null, "오래된 클릭 전 화면에서 인간 행동 라벨 생성 금지");
            stale.Service.Observe(State() with { IsHeroTurn = false }, target);
            Check(stale.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now) == null, "내 턴 미확인 화면에서 라벨 생성 금지");
            stale.Service.Observe(State(), target);
            Check(stale.Service.CaptureHumanAction(target with { Handle = new IntPtr(999) }, PlayerActionType.Call, null, now) == null,
                "다른 게임 창 클릭을 현재 상황에 결합하지 않음");
            Check(stale.Service.CaptureHumanAction(target, PlayerActionType.Check, 0, now) == null,
                "콜 비용이 있는 상황에 잘못된 체크 라벨 기록 금지");

            var conflictingMoney = NewService("money-lag");
            before = State(); conflictingMoney.Service.Observe(before, target);
            conflictingMoney.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now);
            var badMoney = After(before, 20) with { HeroCommittedBet = 35 };
            Check(conflictingMoney.Service.ConfirmPending(badMoney) == null && conflictingMoney.Service.Pending != null,
                "스택·베팅 변화 불일치는 확정하지 않고 다음 화면 대기");
            Check(TwoAfter(conflictingMoney.Service, before, 20)?.Confirmation == PlayConfirmation.Confirmed, "후속 금액이 일치한 뒤에만 복구·확정");

            var badOcr = NewService("bad-after-ocr");
            before = State(); badOcr.Service.Observe(before, target);
            badOcr.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now);
            var unreadAfter = After(before, 20) with { HeroCards = Array.Empty<Card>(), CardConfidence = 0 };
            Check(badOcr.Service.ConfirmPending(unreadAfter) == null && badOcr.Service.Pending != null,
                "후속 카드 OCR 실패를 확정된 핸드 변경으로 오인하지 않음");
            Check(TwoAfter(badOcr.Service, before, 20)?.Confirmation == PlayConfirmation.Confirmed, "후속 카드 OCR 복구 후 실제 금액 일치로 확인");

            var foldedCards = NewService("folded-cards");
            before = State() with { BoardCards = new[] { new Card(Rank.Queen, Suit.Clubs), new Card(Rank.Seven, Suit.Diamonds), new Card(Rank.Two, Suit.Hearts) } };
            foldedCards.Service.Observe(before, target);
            foldedCards.Service.CaptureHumanAction(target, PlayerActionType.Fold, null, now);
            var gone = After(before, 0, PlayerActionType.Fold) with { HeroCards = Array.Empty<Card>(), BoardCards = Array.Empty<Card>(), CardConfidence = 0 };
            foldedCards.Service.ConfirmPending(gone);
            now = now.AddMilliseconds(150);
            var foldConfirmed = foldedCards.Service.ConfirmPending(gone with { ObservedAtUtc = now });
            Check(foldConfirmed?.Confirmation == PlayConfirmation.Confirmed, "폴드로 카드가 사라져도 명시적 내 폴드 관측으로 실제 행동 확인");

            var oppositeClicks = NewService("opposite-clicks");
            before = State(); oppositeClicks.Service.Observe(before, target);
            oppositeClicks.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now);
            Check(oppositeClicks.Service.CaptureHumanAction(target, PlayerActionType.Raise, 60, now) == null &&
                oppositeClicks.Journal.Load()[0].Confirmation == PlayConfirmation.Rejected, "서로 다른 행동 클릭이 겹치면 추측 학습하지 않음");

            var mutable = NewService("snapshot");
            var mutableCards = hero.ToList();
            var mutablePlayers = new List<PlayerObservation> { new() { SeatIndex = 2, Name = "플레이어 2", Position = Position.BTN } };
            var mutablePlayerHistory = new List<ActionObservation>
            {
                new(2, PlayerActionType.Check, 0, GameStreet.Flop, now) { Position = Position.BTN, PlayerName = "플레이어 2" }
            };
            before = State() with { HeroCards = mutableCards, Players = mutablePlayers, PlayerActionHistory = mutablePlayerHistory };
            mutable.Service.Observe(before, target);
            var immutableBefore = mutable.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now);
            mutableCards.Clear();
            mutablePlayers.Clear();
            mutablePlayerHistory.Clear();
            Check(immutableBefore?.Before.HeroCards.Count == 2, "기록 전 호출자 리스트 변경이 클릭 전 snapshot을 변조하지 않음");
            Check(immutableBefore?.Before.Players.Count == 1 && immutableBefore.Before.PlayerActionHistory.Count == 1 &&
                immutableBefore.Before.PlayerActionHistory[0].Position == Position.BTN,
                "플레이어와 포지션별 행동 이력도 클릭 전 snapshot으로 보존");

            var delayed = NewService("delayed-hook");
            before = State(); delayed.Service.Observe(before, target);
            string originalDecision = delayed.Service.DecisionId;
            DateTime clickAt = now.AddMilliseconds(50);
            now = now.AddMilliseconds(150);
            delayed.Service.Observe(before with { HeroStack = 80, HeroCommittedBet = 30, CallAmount = 0, IsHeroTurn = false, ObservedAtUtc = now }, target);
            Check(delayed.Service.GetStateBefore(target, clickAt)?.CallAmount == 20, "지연된 버튼 분류도 클릭 전 콜 비용을 조회");
            var delayedPlay = delayed.Service.CaptureHumanAction(target, PlayerActionType.Call, null, clickAt);
            Check(delayedPlay?.Before.HeroStack == 100 && delayedPlay.Before.CallAmount == 20 && delayedPlay.DecisionId == originalDecision,
                "post-click 관측이 먼저 도착해도 이전 snapshot·decision을 함께 보존");
            Check(TwoAfter(delayed.Service, before, 20)?.Confirmation == PlayConfirmation.Confirmed,
                "지연 전달 클릭도 원래 Before의 실제 후속 금액으로 검증");
            Check(delayed.Service.CaptureHumanAction(target, PlayerActionType.Call, null, clickAt) == null && delayed.Journal.Load().Count == 1,
                "과거 decision의 중복 클릭도 다시 기록하지 않음");

            var delayedHand = NewService("delayed-hand");
            before = State(); delayedHand.Service.Observe(before, target);
            string originalHand = delayedHand.Service.CurrentHandId;
            originalDecision = delayedHand.Service.DecisionId;
            clickAt = now.AddMilliseconds(50);
            now = now.AddMilliseconds(150);
            delayedHand.Service.Observe(State() with { HeroCards = new[] { new Card(Rank.Five, Suit.Clubs), new Card(Rank.Six, Suit.Hearts) } }, target);
            var oldHandClick = delayedHand.Service.CaptureHumanAction(target, PlayerActionType.Call, null, clickAt);
            Check(oldHandClick?.HandId == originalHand && oldHandClick.DecisionId == originalDecision && oldHandClick.Before.HeroCards.SequenceEqual(before.HeroCards) &&
                oldHandClick.Confirmation == PlayConfirmation.Rejected && delayedHand.Service.Pending == null,
                "새 핸드 이후 전달된 클릭에 새 HandId를 붙이거나 자동 학습하지 않음");

            var interleaved = NewService("interleaved-clicks");
            before = State(); interleaved.Service.Observe(before, target);
            clickAt = now.AddMilliseconds(50);
            now = now.AddMilliseconds(150);
            var newHandState = State() with { HeroCards = new[] { new Card(Rank.Seven, Suit.Clubs), new Card(Rank.Eight, Suit.Hearts) } };
            interleaved.Service.Observe(newHandState, target);
            var currentPending = interleaved.Service.CaptureHumanAction(target, PlayerActionType.Call, null, now);
            var interleavedOld = interleaved.Service.CaptureHumanAction(target, PlayerActionType.Call, null, clickAt);
            Check(interleavedOld?.Confirmation == PlayConfirmation.Rejected && interleaved.Service.Pending?.Id == currentPending?.Id,
                "이전 핸드 지연 클릭이 현재 핸드의 pending을 취소하거나 대체하지 않음");
            Check(interleaved.Service.CaptureHumanAction(target, PlayerActionType.Call, null, clickAt) == null &&
                TwoAfter(interleaved.Service, newHandState, 20)?.Id == currentPending?.Id,
                "과거 중복 클릭을 무시하고 현재 핸드의 실제 행동만 확인");

            var recycled = NewService("recycled-pid");
            var pidTarget = target with { ProcessId = 11 };
            recycled.Service.Observe(State(), pidTarget);
            recycled.Service.CaptureHumanAction(pidTarget, PlayerActionType.Call, null, now);
            recycled.Service.Observe(State(), pidTarget with { ProcessId = 12 });
            Check(recycled.Journal.Load()[0].Confirmation == PlayConfirmation.Rejected && recycled.Service.GetStateBefore(pidTarget, now) == null,
                "HWND·버전이 같아도 PID가 바뀌면 이전 대상 snapshot·pending을 사용하지 않음");

            var previousSession = NewService("previous-session-click");
            before = State(); previousSession.Service.Observe(before, target);
            clickAt = now.AddMilliseconds(50);
            now = now.AddMilliseconds(150);
            previousSession.Service.StopSession(); previousSession.Service.StartSession(target.ProfileName);
            previousSession.Service.Observe(before, target);
            Check(previousSession.Service.CaptureHumanAction(target, PlayerActionType.Call, null, clickAt) == null,
                "새 기록 세션에 이전 세션의 지연 클릭을 결합하지 않음");
        }
        catch (Exception ex) { Check(false, $"기록 회귀 테스트 예외: {ex}"); }
        finally
        {
            string checkedPath = Path.GetFullPath(root);
            if (checkedPath.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(Path.GetFileName(checkedPath), "N", out _))
            {
                try { Directory.Delete(checkedPath, recursive: true); } catch { }
            }
        }
        Console.WriteLine($"=== Play recording regression: {passed} passed, {failed} failed ===");
        return failed;
    }
}
