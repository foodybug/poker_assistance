using PokerAssistant.Core;
using PokerAssistant.Engine;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

public static class PlayerTrackingTests
{
    public static int RunAllTests()
    {
        int passed = 0, failed = 0;
        void Check(string name, Action test)
        {
            try { test(); Console.WriteLine($"[PASS] Player tracking: {name}"); passed++; }
            catch (Exception ex) { Console.WriteLine($"[FAIL] Player tracking: {name}: {ex.Message}"); failed++; }
        }
        PlayerObservation[] Seats(int dealer = 2) => Enumerable.Range(0, 6).Select(index => new PlayerObservation
        {
            SeatIndex = index, IsHero = index == 0, IsSeated = true, IsDealer = index == dealer,
            Name = $"좌석{index}", Confidence = .99
        }).ToArray();
        DateTime now = new(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc);
        TableState Frame(PlayerObservation[]? players = null, int? dealer = 2) => new()
        {
            Players = players ?? Seats(dealer ?? 2), DealerSeatIndex = dealer,
            BoardConfidence = .99, ObservedAtUtc = now,
            HeroCards = Array.Empty<Card>(), BoardCards = Array.Empty<Card>()
        };
        TableState Next(TableState frame) { now = now.AddMilliseconds(200); return frame with { ObservedAtUtc = now }; }
        PlayerStateTracker Tracker() => new(utcNow: () => now);
        TableState Confirm(PlayerStateTracker tracker, TableState frame) { tracker.Update(Next(frame)); return tracker.Update(Next(frame)); }
        PlayerObservation Seat(TableState state, int index) => state.Players.Single(player => player.SeatIndex == index);

        Check("6인 BTN·SB·BB·UTG·MP·CO를 딜러 기준으로 배정", () =>
        {
            var map = TablePositions.Map(Seats(), 2);
            Require(map[2] == Position.BTN && map[3] == Position.SB && map[4] == Position.BB &&
                map[5] == Position.UTG && map[0] == Position.MP && map[1] == Position.CO, "6인 위치 불일치");
        });
        Check("빈 본인 좌석은 제외하고 폴드한 딜러는 5인 포지션에 유지", () =>
        {
            var players = Seats(); players[0] = players[0] with { IsSeated = false };
            players[2] = players[2] with { Action = PlayerActionType.Fold, IsActive = false };
            var map = TablePositions.Map(players, 2);
            Require(!map.ContainsKey(0) && map[2] == Position.BTN && map[3] == Position.SB &&
                map[4] == Position.BB && map[5] == Position.UTG && map[1] == Position.CO, "빈 좌석/폴드 처리 불일치");
        });
        Check("2~4인 포지션과 반대 방향의 비연속 좌석 배치", () =>
        {
            var pair = Seats().Take(2).ToArray();
            Require(TablePositions.Map(pair, 0)[0] == Position.BTN && TablePositions.Map(pair, 0)[1] == Position.BB, "헤즈업 BTN/SB 불일치");
            var three = TablePositions.Map(Seats().Take(3).ToArray(), 0);
            Require(three[0] == Position.BTN && three[1] == Position.SB && three[2] == Position.BB, "3인 불일치");
            var four = Seats().Where(player => player.SeatIndex is 0 or 2 or 4 or 5).ToArray();
            var reverse = TablePositions.Map(four, 4, clockwise: false);
            Require(reverse[4] == Position.BTN && reverse[2] == Position.SB && reverse[0] == Position.BB && reverse[5] == Position.CO,
                "4인 방향 불일치");
        });
        Check("미확인 착석·딜러·중복 좌석은 임의 포지션을 만들지 않음", () =>
        {
            var players = Seats(); players[5] = players[5] with { IsSeated = null };
            Require(TablePositions.Map(players, 2).Count == 0 && TablePositions.Map(Seats(), null).Count == 0 &&
                TablePositions.Map(new[] { Seats()[0], Seats()[0] }, 0).Count == 0, "미확인 배치 확정");
        });
        Check("본인 카드가 없어도 2프레임으로 좌석·포지션·행동을 확인", () =>
        {
            var tracker = Tracker(); var players = Seats();
            players[1] = players[1] with { Action = PlayerActionType.Raise, BetAmount = 10, IsActive = true };
            var frame = Frame(players);
            var first = tracker.Update(Next(frame));
            Require(!first.PlayerPositionsConfirmed && first.PlayerActionHistory.Count == 0, "첫 프레임 확정");
            var stable = tracker.Update(Next(frame));
            Require(stable.PlayersConfirmed && stable.PlayerPositionsConfirmed && stable.HeroCards.Count == 0 &&
                Seat(stable, 1).Position == Position.CO && stable.PlayerActionHistory.Single().Action == PlayerActionType.Raise &&
                stable.PlayerActionHistory.Single().Position == Position.CO, "카드 없는 좌석 추적 실패");
        });
        Check("기존 카드 추적기가 보류해도 표시용 플레이어 추적은 남김", () =>
        {
            var tracker = new TableStateTracker(utcNow: () => now); var players = Seats();
            players[4] = players[4] with { Action = PlayerActionType.Check, IsActive = true, BetAmount = 0 };
            tracker.Update(Next(Frame(players)));
            var stable = tracker.Update(Next(Frame(players)));
            Require(!stable.IsStable && stable.Opponents.Count == 0 && stable.ActionHistory.Count == 0 &&
                stable.PlayerPositionsConfirmed && stable.PlayerActionHistory.Count == 1 && Seat(stable, 4).Action == PlayerActionType.Check,
                "엄격 상태와 표시용 상태가 분리되지 않음");
        });
        Check("스택 신뢰도가 높아도 낮은 액션·베팅 신뢰도를 확정하지 않음", () =>
        {
            var tracker = Tracker(); var players = Seats();
            players[1] = players[1] with { Action = PlayerActionType.Raise, ActionConfidence = .1,
                BetAmount = 50, BetConfidence = .1, Stack = 200, StackConfidence = .99 };
            var stable = Confirm(tracker, Frame(players));
            Require(Seat(stable, 1).Stack == 200 && Seat(stable, 1).Action == PlayerActionType.Unknown &&
                Seat(stable, 1).BetAmount == null && stable.PlayerActionHistory.Count == 0, "필드 신뢰도 혼합");
        });
        Check("같은 시각 프레임과 정지된 표식은 이력을 중복 추가하지 않음", () =>
        {
            var tracker = Tracker(); var players = Seats(); players[1] = players[1] with { Action = PlayerActionType.Check };
            var stable = Confirm(tracker, Frame(players));
            Require(tracker.Update(stable).PlayerActionHistory.Count == 1 &&
                tracker.Update(Next(Frame(players))).PlayerActionHistory.Count == 1, "중복 이력");
        });
        Check("엄격한 계산 경로도 이름 신뢰도로 약한 액션·금액·참여를 승격하지 않음", () =>
        {
            var tracker = new TableStateTracker(utcNow: () => now);
            var opponent = Seats()[1] with
            {
                NameConfidence = .99, Confidence = .99, Action = PlayerActionType.Raise, ActionConfidence = .4,
                BetAmount = 20, BetConfidence = .4, Stack = 100, StackConfidence = .4,
                IsActive = true, ActiveConfidence = .4
            };
            var frame = Frame() with
            {
                HeroCards = Cards("As Kh"), CardConfidence = .99, ContextConfidence = .99,
                PotSize = 30, CallAmount = 0, HeroStack = 200, HeroPosition = Position.BTN,
                OpponentCount = 1, Opponents = new[] { opponent }, IsHeroTurn = true
            };
            tracker.Update(Next(frame));
            var weak = tracker.Update(Next(frame));
            Require(weak.IsStable && weak.Opponents.Single().Action == PlayerActionType.Unknown &&
                weak.Opponents.Single().BetAmount == null && weak.Opponents.Single().Stack == null &&
                weak.Opponents.Single().IsActive == null && weak.ActionHistory.Count == 0, "메타데이터 신뢰도로 엄격 액션 승격");
            opponent = opponent with { ActionConfidence = .99, BetConfidence = .99, StackConfidence = .99, ActiveConfidence = .99 };
            tracker.Update(Next(frame with { Opponents = new[] { opponent } }));
            var strong = tracker.Update(Next(frame with { Opponents = new[] { opponent } }));
            Require(strong.Opponents.Single().Action == PlayerActionType.Raise && strong.Opponents.Single().BetAmount == 20 &&
                strong.Opponents.Single().Stack == 100 && strong.Opponents.Single().IsActive == true && strong.ActionHistory.Count == 1,
                "실제 필드 합의 후에도 엄격 상태 미확정");
            var currentWeak = tracker.Update(Next(frame));
            Require(currentWeak.Opponents.Single().Action == PlayerActionType.Unknown && currentWeak.Opponents.Single().BetAmount == null &&
                currentWeak.Opponents.Single().Stack == null && currentWeak.ActionHistory.Count == 1, "현재 약한 필드를 과거 합의로 덮어쓰기");
        });
        Check("확정된 비참여·빈자리는 이전 참여를 덮고 폴드와 과거 포지션은 보존", () =>
        {
            var tracker = new TableStateTracker(utcNow: () => now); var players = Seats();
            players[1] = players[1] with { Action = PlayerActionType.Call, BetAmount = 20, IsActive = true };
            players[4] = players[4] with { Action = PlayerActionType.Fold, IsActive = false };
            players[5] = players[5] with { Action = PlayerActionType.AllIn, IsActive = true };
            TableState StrictFrame() => Frame(players) with
            {
                HeroCards = Cards("As Kh"), CardConfidence = .99, ContextConfidence = .99,
                PotSize = 30, CallAmount = 0, HeroStack = 200, HeroPosition = Position.BTN,
                Opponents = players.Where(player => player.SeatIndex is 1 or 4 or 5).ToArray()
            };
            TableState ConfirmStrict() { tracker.Update(Next(StrictFrame())); return tracker.Update(Next(StrictFrame())); }
            var old = ConfirmStrict();
            players[1] = players[1] with { Action = PlayerActionType.Unknown, IsActive = null, BetAmount = null };
            var uncertain = ConfirmStrict();
            Require(Seat(uncertain, 1).IsActive == true && uncertain.Opponents.Single(player => player.SeatIndex == 1).IsActive == true,
                "미확정 참여의 같은 핸드 합의 소실");
            players[1] = players[1] with { IsActive = false };
            var inactive = ConfirmStrict();
            Require(Seat(inactive, 1).IsActive == false && Seat(inactive, 1).Action == PlayerActionType.Unknown &&
                inactive.Opponents.Single(player => player.SeatIndex == 1).IsActive == false &&
                inactive.Opponents.Single(player => player.SeatIndex == 1).Action == PlayerActionType.Unknown,
                "확정 false를 이전 true로 덮거나 가짜 폴드 생성");
            players[1] = players[1] with { IsSeated = false };
            var empty = ConfirmStrict();
            var strictEmpty = empty.Opponents.Single(player => player.SeatIndex == 1);
            Require(Seat(empty, 1).IsSeated == false && Seat(empty, 1).IsActive == false &&
                strictEmpty.IsSeated == false && strictEmpty.IsActive == false && empty.OpponentCount == 1 &&
                Seat(empty, 1).Position == Seat(old, 1).Position && empty.PlayerHandVersion == old.PlayerHandVersion &&
                empty.ActionHistory.Count == old.ActionHistory.Count && empty.PlayerActionHistory.Count == old.PlayerActionHistory.Count &&
                Seat(empty, 4).IsSeated == true && Seat(empty, 4).Action == PlayerActionType.Fold &&
                Seat(empty, 5).Action == PlayerActionType.AllIn && Seat(empty, 5).IsActive == true,
                "빈자리/폴드/포지션/과거 이력 구분 실패");
            players[4] = players[4] with { IsSeated = false, Action = PlayerActionType.Unknown, IsActive = false };
            players[5] = players[5] with { IsSeated = false, Action = PlayerActionType.Unknown, IsActive = false };
            var temporarilyEmpty = ConfirmStrict();
            Require(Seat(temporarilyEmpty, 4).Action == PlayerActionType.Unknown && Seat(temporarilyEmpty, 4).IsActive == false &&
                Seat(temporarilyEmpty, 5).Action == PlayerActionType.Unknown && Seat(temporarilyEmpty, 5).IsActive == false,
                "빈자리에 과거 폴드·올인 표식 표시");
            players[4] = players[4] with { IsSeated = true, Action = PlayerActionType.Check, IsActive = true };
            players[5] = players[5] with { IsSeated = true, Action = PlayerActionType.Check, IsActive = true };
            var returned = ConfirmStrict();
            Require(Seat(returned, 4).Action == PlayerActionType.Fold && Seat(returned, 4).IsActive == false &&
                Seat(returned, 5).Action == PlayerActionType.AllIn && Seat(returned, 5).IsActive == true &&
                returned.Opponents.Single(player => player.SeatIndex == 4).Action == PlayerActionType.Fold &&
                returned.Opponents.Single(player => player.SeatIndex == 5).Action == PlayerActionType.AllIn &&
                returned.ActionHistory.Count == old.ActionHistory.Count && returned.PlayerActionHistory.Count == old.PlayerActionHistory.Count,
                "같은 핸드의 일시적인 빈자리로 폴드·올인 기록 유실");
        });
        Check("뒤늦게 읽힌 같은 액션 금액은 새 행동 대신 원래 이벤트 보완", () =>
        {
            var tracker = Tracker(); var players = Seats(); players[1] = players[1] with { Action = PlayerActionType.Call };
            var first = Confirm(tracker, Frame(players)); DateTime actionAt = first.PlayerActionHistory.Single().ObservedAtUtc;
            players[1] = players[1] with { BetAmount = 20 };
            var refined = Confirm(tracker, Frame(players));
            Require(refined.PlayerActionHistory.Count == 1 && refined.PlayerActionHistory[0].Amount == 20 &&
                refined.PlayerActionHistory[0].ObservedAtUtc == actionAt, "금액 재인식 중복 행동");
        });
        Check("동시 확인한 본인·상대 행동은 같은 시각으로 순서 모호함 유지", () =>
        {
            var tracker = Tracker(); var players = Seats();
            players[0] = players[0] with { Action = PlayerActionType.Check };
            players[2] = players[2] with { Action = PlayerActionType.Bet, BetAmount = 20 };
            var state = Confirm(tracker, Frame(players));
            Require(state.PlayerActionHistory.Count == 2 && state.PlayerActionHistory.Count(action => action.IsHero) == 1 &&
                state.PlayerActionHistory.Select(action => action.ObservedAtUtc).Distinct().Count() == 1, "좌석 순서로 시간 조작");
        });
        Check("보드 일부 인식 중 액션 표식은 보여도 잘못된 프리플랍 이력은 만들지 않음", () =>
        {
            var tracker = Tracker(); var players = Seats(); players[1] = players[1] with { Action = PlayerActionType.Call };
            var frame = Frame(players) with { BoardCards = Cards("As Kh") };
            var partial = Confirm(tracker, frame);
            Require(Seat(partial, 1).Action == PlayerActionType.Call && partial.PlayerActionHistory.Count == 0,
                "부분 보드를 프리플랍으로 기록");
            var flop = Confirm(tracker, frame with { BoardCards = Cards("As Kh 2d") });
            Require(flop.PlayerActionHistory.Single().Street == GameStreet.Flop, "플랍 스트리트 누락");
        });
        Check("수동 보드 신뢰도 0은 좌석은 확인하되 행동 스트리트를 확정하지 않음", () =>
        {
            var tracker = Tracker(); var players = Seats(); players[1] = players[1] with { Action = PlayerActionType.Raise };
            var state = Confirm(tracker, Frame(players) with { BoardConfidence = 0, BoardCards = Cards("As Kh 2d") });
            Require(state.PlayerPositionsConfirmed && state.PlayerActionHistory.Count == 0 && Seat(state, 1).Action == PlayerActionType.Raise,
                "수동 보드를 실제 스트리트로 확정");
        });
        Check("폴드·올인은 표식이 사라져도 같은 핸드의 참여 상태 유지", () =>
        {
            var tracker = Tracker(); var players = Seats();
            players[1] = players[1] with { Action = PlayerActionType.Fold, IsActive = false };
            players[4] = players[4] with { Action = PlayerActionType.AllIn, IsActive = true };
            Confirm(tracker, Frame(players));
            players[1] = players[1] with { Action = PlayerActionType.Unknown, IsActive = null };
            players[4] = players[4] with { Action = PlayerActionType.Unknown, IsActive = null };
            var gone = Confirm(tracker, Frame(players));
            Require(Seat(gone, 1).Action == PlayerActionType.Fold && Seat(gone, 1).IsActive == false &&
                Seat(gone, 4).Action == PlayerActionType.AllIn && Seat(gone, 4).IsActive == true && gone.PlayerActionHistory.Count == 2,
                "이미 확인된 참여 상태 소실");
        });
        Check("딜러 이동 두 프레임으로 새 핸드 이력·폴드를 초기화", () =>
        {
            var tracker = Tracker(); var players = Seats(); players[1] = players[1] with { Action = PlayerActionType.Fold, IsActive = false };
            var old = Confirm(tracker, Frame(players));
            var next = Seats(3); var state = Confirm(tracker, Frame(next, 3));
            Require(state.PlayerHandVersion > old.PlayerHandVersion && state.PlayerActionHistory.Count == 0 &&
                Seat(state, 1).IsActive == null && Seat(state, 3).Position == Position.BTN, "새 핸드 초기화 실패");
        });
        Check("새 딜러 때 남은 이전 폴드 표식을 새 핸드 액션으로 재사용하지 않음", () =>
        {
            var tracker = Tracker(); var players = Seats(); players[1] = players[1] with { Action = PlayerActionType.Fold, IsActive = false };
            Confirm(tracker, Frame(players));
            players = players.Select(player => player with { IsDealer = player.SeatIndex == 3 }).ToArray();
            var state = Confirm(tracker, Frame(players, 3));
            Require(Seat(state, 1).Action == PlayerActionType.Unknown && Seat(state, 1).IsActive == null && state.PlayerActionHistory.Count == 0,
                "이전 핸드 폴드 표식 재사용");
        });
        Check("핸드 도중 자리 이탈로 기존 포지션을 재배분하지 않음", () =>
        {
            var tracker = Tracker(); var players = Seats(); var old = Confirm(tracker, Frame(players));
            players[5] = players[5] with { IsSeated = false };
            var changed = Confirm(tracker, Frame(players));
            Require(Seat(old, 0).Position == Position.MP && Seat(changed, 0).Position == Position.MP &&
                changed.PlayerHandVersion == old.PlayerHandVersion, "중간 빈 자리로 포지션 변경");
        });
        Check("스트리트가 바뀌면 같은 체크도 새 스트리트 행동으로 기록", () =>
        {
            var tracker = Tracker(); var players = Seats(); players[1] = players[1] with { Action = PlayerActionType.Check, BetAmount = 0 };
            Confirm(tracker, Frame(players));
            var flop = Confirm(tracker, Frame(players) with { BoardCards = Cards("As Kh 2d") });
            Require(flop.PlayerActionHistory.Count == 2 && flop.PlayerActionHistory[0].Street == GameStreet.Preflop &&
                flop.PlayerActionHistory[1].Street == GameStreet.Flop, "스트리트 경계 소실");
        });
        Check("보드 초기화 두 프레임은 딜러가 가려져도 새 핸드를 확인", () =>
        {
            var tracker = Tracker(); var players = Seats(); players[1] = players[1] with { Action = PlayerActionType.Check };
            var old = Confirm(tracker, Frame(players) with { BoardCards = Cards("As Kh 2d") });
            var raw = Seats().Select(player => player with { IsDealer = null, DealerConfidence = 0 }).ToArray();
            var next = Confirm(tracker, Frame(raw, null));
            Require(next.PlayerHandVersion > old.PlayerHandVersion && next.PlayerActionHistory.Count == 0 && !next.PlayerPositionsConfirmed,
                "보드 초기화 후 이전 핸드 재사용");
        });
        Check("반환한 배열은 이후 호출자의 리스트 변경으로 추적 상태를 변조하지 않음", () =>
        {
            var tracker = Tracker(); var players = Seats(); players[1] = players[1] with { Action = PlayerActionType.Call };
            var state = Confirm(tracker, Frame(players));
            players[1] = players[1] with { Action = PlayerActionType.Fold };
            Require(Seat(state, 1).Action == PlayerActionType.Call, "호출자 리스트 별칭");
            var saved = state.PlayerActionHistory.ToArray();
            Confirm(tracker, Frame(players));
            Require(saved[0].Action == PlayerActionType.Call && saved[0].Position == Position.CO, "과거 위치 스냅샷 변조");
        });
        Check("같은 핸드에서 늦게 확인한 포지션·이름은 미확정 이력만 보완", () =>
        {
            var tracker = Tracker();
            var players = Seats().Select(player => player with { IsDealer = null, DealerConfidence = 0 }).ToArray();
            players[1] = players[1] with { Name = "", NameConfidence = 0, Action = PlayerActionType.Call };
            var unknown = Confirm(tracker, Frame(players, null));
            Require(unknown.PlayerActionHistory.Single().Position == null && unknown.PlayerActionHistory[0].PlayerName == "", "미확정 이력 선확정");
            players = Seats(); players[1] = players[1] with { Name = "확인한이름", Action = PlayerActionType.Call };
            var resolved = Confirm(tracker, Frame(players));
            Require(resolved.PlayerActionHistory.Count == 1 && resolved.PlayerActionHistory[0].Position == Position.CO &&
                resolved.PlayerActionHistory[0].PlayerName == "확인한이름" && unknown.PlayerActionHistory[0].Position == null,
                "늦은 포지션/이름 보완 또는 이전 스냅샷 보존 실패");
            players[1] = players[1] with { Name = "다른이름" };
            var changed = Confirm(tracker, Frame(players));
            Require(changed.PlayerActionHistory[0].PlayerName == "확인한이름", "이미 기록한 다른 사람 이름 덮어쓰기");
        });
        Check("보드 초기화 뒤 늦게 이동한 딜러는 새 핸드를 두 번 초기화하지 않음", () =>
        {
            var tracker = Tracker(); var players = Seats();
            Confirm(tracker, Frame(players) with { BoardCards = Cards("As Kh 2d") });
            var next = Confirm(tracker, Frame(players));
            players = Seats(3); players[1] = players[1] with { Action = PlayerActionType.Bet, BetAmount = 10 };
            var moved = Confirm(tracker, Frame(players, 3));
            Require(moved.PlayerHandVersion == next.PlayerHandVersion && moved.PlayerPositionsConfirmed &&
                moved.PlayerActionHistory.Count == 1 && Seat(moved, 3).Position == Position.BTN, "늦은 딜러 이동으로 핸드 중복 초기화");
        });
        Check("오래된 좌석 프레임은 위치와 이력을 모두 현재 값으로 사용하지 않음", () =>
        {
            var tracker = Tracker(); var players = Seats(); players[1] = players[1] with { Action = PlayerActionType.Call };
            var state = Confirm(tracker, Frame(players)); now = now.AddSeconds(6);
            var stale = tracker.Update(state);
            Require(!stale.PlayerPositionsConfirmed && stale.PlayerActionHistory.Count == 0 && stale.Players.All(player => player.Position == null),
                "오래된 위치 이력 재사용");
        });
        Check("먼저 이동한 딜러와 늦은 보드 초기화는 핸드 한 번만 갱신", () =>
        {
            var tracker = Tracker(); var players = Seats(); players[1] = players[1] with { Action = PlayerActionType.Check };
            var flop = Frame(players) with { BoardCards = Cards("As Kh 2d"), HeroCards = Cards("Qc Jh"), CardConfidence = .99 };
            var old = Confirm(tracker, flop);
            players = Seats(3); players[1] = players[1] with { Action = PlayerActionType.Bet, BetAmount = 10 };
            var dealerMoved = Confirm(tracker, Frame(players, 3) with { BoardCards = flop.BoardCards,
                HeroCards = flop.HeroCards, CardConfidence = .99 });
            Require(dealerMoved.PlayerHandVersion == old.PlayerHandVersion + 1 && dealerMoved.PlayerPositionsConfirmed &&
                dealerMoved.PlayerActionHistory.Count == 0, "이전 보드를 새 핸드 플랍으로 기록");
            var boardCleared = Confirm(tracker, Frame(players, 3) with { HeroCards = flop.HeroCards, CardConfidence = .99 });
            Require(boardCleared.PlayerHandVersion == dealerMoved.PlayerHandVersion && boardCleared.PlayerPositionsConfirmed &&
                boardCleared.PlayerActionHistory.Count == 1 && boardCleared.PlayerActionHistory[0].Street == GameStreet.Preflop &&
                Seat(boardCleared, 3).Position == Position.BTN, "늦은 보드 초기화로 핸드/포지션 이중 초기화");
            var newHero = Confirm(tracker, Frame(players, 3) with { HeroCards = Cards("7c 3c"), CardConfidence = .99 });
            Require(newHero.PlayerHandVersion == boardCleared.PlayerHandVersion, "늦게 배분된 본인 카드로 핸드를 다시 초기화");
        });
        Console.WriteLine($"=== Player tracking: {passed} passed, {failed} failed ===");
        return failed;
    }

    private static Card[] Cards(string value) => value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(item => Card.TryParse(item)!.Value).ToArray();
    private static void Require(bool condition, string reason) { if (!condition) throw new InvalidOperationException(reason); }
}
