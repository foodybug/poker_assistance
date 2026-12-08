using System.IO;
using PokerAssistant.Agent;
using PokerAssistant.Core;
using PokerAssistant.Engine;

namespace PokerAssistant.Tests;

public static class AgentAuditTests
{
    public static int RunAllTests()
    {
        int passed = 0, failed = 0;
        void Check(string name, Action<Fixture> test)
        {
            try { using var fixture = new Fixture(); test(fixture); passed++; Console.WriteLine($"[PASS] Audit: {name}"); }
            catch (Exception exception) { failed++; Console.WriteLine($"[FAIL] Audit: {name}: {exception.Message}"); }
        }
        Check("모의 실행은 Simulation/Rejected이며 snapshot과 중복 ID 보호", fixture =>
        {
            var request = fixture.Request("dry", mode: AgentRunMode.DryRun);
            var record = fixture.Audit.Record(request, new(true, false, false, "모의"), fixture.RunId, "hand-fixed");
            var duplicate = fixture.Audit.Record(request, new(true, false, false, "모의"), fixture.RunId, "hand-fixed");
            ((Card[])request.State.HeroCards)[0] = new(Rank.King, Suit.Spades);
            Assert(record.Source == PlaySource.Simulation && record.Confirmation == PlayConfirmation.Rejected && record.Id == duplicate.Id);
            Assert(fixture.Audit.Records.Count == 1 && fixture.Audit.Records[0].Before.HeroCards[0].Rank == Rank.Ace);
            ((Card[])record.Before.HeroCards)[0] = new(Rank.Queen, Suit.Spades);
            Assert(fixture.Audit.Records[0].Before.HeroCards[0].Rank == Rank.Ace && fixture.Journal.Load().Count == 1);
        });
        Check("실제 Call은 턴 종료만으로 확정하지 않고 서로 다른 실제 지불 2프레임으로 upsert", fixture =>
        {
            var request = fixture.Request("call");
            var pending = fixture.Record(request);
            fixture.Observe(request.State with { IsHeroTurn = false }, 50);
            Assert(fixture.Last.Confirmation == PlayConfirmation.Pending);
            var first = request.State with { HeroStack = 990, HeroCommittedBet = 10, IsHeroTurn = false };
            fixture.Observe(first, 100);
            Assert(fixture.Last.Confirmation == PlayConfirmation.Pending);
            fixture.Audit.Observe(first with { ObservedAtUtc = fixture.Now }, fixture.Target);
            Assert(fixture.Last.Confirmation == PlayConfirmation.Pending);
            fixture.Observe(first, 200);
            var confirmed = fixture.Last;
            Assert(confirmed.Id == pending.Id && confirmed.Confirmation == PlayConfirmation.Confirmed && confirmed.Source == PlaySource.Agent && confirmed.Amount == 10);
            Assert(confirmed.After?.HeroStack == 990 && fixture.Journal.Load().Single().Confirmation == PlayConfirmation.Confirmed);
            Assert(confirmed.SessionId == fixture.RunId && confirmed.HandId == "hand-fixed");
        });
        Check("Fold·Check는 새 명시적 HeroAction 2개 없이는 확정하지 않음", fixture =>
        {
            foreach (var action in new[] { PlayerActionType.Fold, PlayerActionType.Check })
            {
                var request = fixture.Request(action.ToString(), action, 0);
                fixture.Record(request);
                fixture.Observe(request.State with { IsHeroTurn = false }, 50);
                Assert(fixture.Last.Confirmation == PlayConfirmation.Pending);
                var after = request.State with { IsHeroTurn = false, HeroAction = action, HeroActionConfidence = .95 };
                fixture.Observe(after, 100); Assert(fixture.Last.Confirmation == PlayConfirmation.Pending);
                fixture.Observe(after, 200); Assert(fixture.Last.Confirmation == PlayConfirmation.Confirmed && fixture.Last.Amount == 0);
            }
        });
        Check("일부 입력 뒤 실패·8초 타임아웃·사용자 중지는 Rejected", fixture =>
        {
            fixture.Audit.Record(fixture.Request("partial"), new(false, true, true, "두 번째 입력 실패"), fixture.RunId, "hand-fixed");
            Assert(fixture.Last.Confirmation == PlayConfirmation.Rejected && fixture.Last.Source == PlaySource.Agent);
            fixture.Record(fixture.Request("timeout"));
            fixture.Now = fixture.Now.AddSeconds(8.1);
            Assert(fixture.Last.Confirmation == PlayConfirmation.Rejected && fixture.Last.Note.Contains("8초"));
            fixture.Record(fixture.Request("stop")); fixture.Audit.ClosePending("사용자가 실행을 중지했습니다.");
            Assert(fixture.Last.Confirmation == PlayConfirmation.Rejected && fixture.Last.Note.Contains("사용자"));
        });
        Check("PID·버전·프로필·핸드 전이가 바뀌면 원래 요청 확인 취소", fixture =>
        {
            foreach (var target in new[] { fixture.Target with { ProcessId = 43 }, fixture.Target with { Version = 2 }, fixture.Target with { ProfileName = "다른 게임" } })
            {
                var request = fixture.Request(Guid.NewGuid().ToString("N")); fixture.Record(request);
                fixture.Observe(request.State with { HeroStack = 990, HeroCommittedBet = 10 }, 100, target);
                Assert(fixture.Last.Confirmation == PlayConfirmation.Rejected);
            }
            var hand = fixture.Request("new-hand"); fixture.Record(hand);
            fixture.Observe(hand.State with { HeroCards = Cards("Ks Kh"), HeroStack = 990, HeroCommittedBet = 10 }, 100);
            Assert(fixture.Last.Confirmation == PlayConfirmation.Rejected && fixture.Last.Note.Contains("핸드"));
        });
        Check("다른 실제 투입액·다른 내 액션은 확인 성공이 아니며 cache는 이번 인스턴스만", fixture =>
        {
            var request = fixture.Request("wrong-amount"); fixture.Record(request);
            var after = request.State with { HeroStack = 980, HeroCommittedBet = 20, IsHeroTurn = false };
            fixture.Observe(after, 100); Assert(fixture.Last.Confirmation == PlayConfirmation.Pending);
            fixture.Observe(after, 200); Assert(fixture.Last.Confirmation == PlayConfirmation.Rejected && fixture.Last.Amount == 20 && fixture.Last.After != null);
            var other = fixture.Request("wrong-action"); fixture.Record(other);
            fixture.Observe(other.State with { HeroAction = PlayerActionType.Raise, HeroActionConfidence = .95, HeroStack = 990, HeroCommittedBet = 10 }, 100);
            Assert(fixture.Last.Confirmation == PlayConfirmation.Rejected && fixture.Last.Note.Contains("Raise"));
            Assert(new AgentAuditTrail(fixture.Journal, () => fixture.Now).Records.Count == 0 && fixture.Journal.Load().Count == 2);
        });
        Console.WriteLine($"=== Agent audit: {passed} passed, {failed} failed ===");
        return failed;
    }

    private static void Assert(bool condition) { if (!condition) throw new InvalidOperationException("감사 상태/증거가 일치하지 않습니다."); }
    private static Card[] Cards(string value) => value.Split(' ').Select(s => Card.TryParse(s)!.Value).ToArray();
    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "poker-agent-audit-" + Guid.NewGuid().ToString("N"));
        public DateTime Now = DateTime.UtcNow;
        public Guid RunId { get; } = Guid.NewGuid();
        public AgentTarget Target { get; } = new(new IntPtr(123), "WPL 감사 모형", 1) { ProcessId = 42 };
        public PlayJournal Journal { get; }
        public AgentAuditTrail Audit { get; }
        public RecordedPlay Last => Audit.Records.Last();
        public Fixture() { Journal = new(_directory); Audit = new(Journal, () => Now); }
        public ExecutionRequest Request(string decision, PlayerActionType action = PlayerActionType.Call, double amount = 10, AgentRunMode mode = AgentRunMode.Automatic)
        {
            var state = new TableState
            {
                HeroCards = Cards("As Ah"), BoardCards = Array.Empty<Card>(), PotSize = 100,
                CallAmount = action == PlayerActionType.Check ? 0 : 10, HeroStack = 1000, HeroCommittedBet = 0,
                EffectiveStack = 1000, BigBlind = 2, HeroPosition = Position.BTN, OpponentCount = 1,
                LastOpponentAction = PlayerActionType.Bet, OpponentBetAmount = 10,
                IsStable = true, IsHeroTurn = true, CardConfidence = 1, ContextConfidence = 1, ObservedAtUtc = Now.AddMilliseconds(-100)
            };
            return new(decision, Target, state, new LearnedAction { Action = action, Amount = amount, CanExecute = true, Confidence = .95,
                Similarity = 1, TrainingExamples = 50, SupportingExamples = 25, ModelId = "audit-mock-model" }, mode);
        }
        public RecordedPlay Record(ExecutionRequest request) => Audit.Record(request, new(true, true, true, "모형 입력 성공"), RunId, "hand-fixed");
        public void Observe(TableState state, int milliseconds, AgentTarget? target = null)
        {
            Now = Now.AddMilliseconds(milliseconds);
            Audit.Observe(state with { ObservedAtUtc = Now }, target ?? Target);
        }
        public void Dispose()
        {
            string path = Path.GetFullPath(_directory), root = Path.GetFullPath(Path.GetTempPath());
            if (!root.EndsWith(Path.DirectorySeparatorChar)) root += Path.DirectorySeparatorChar;
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }
}
