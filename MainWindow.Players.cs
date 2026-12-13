using PokerAssistant.Core;
using System.Globalization;
using System.Windows;

namespace PokerAssistant;

public partial class MainWindow
{
    internal sealed record PlayerRow(int SeatIndex, string Seat, string Position, string Name,
        string Action, string Bet, string Stack, string State, string Confidence, string Details);

    private void RenderPlayers(TableState state)
    {
        var bySeat = state.Players.GroupBy(player => player.SeatIndex).ToDictionary(group => group.Key, group => group.First());
        var seatNumbers = _profileManager.CurrentProfile.SeatRegions.Select(seat => seat.SeatIndex)
            .Concat(bySeat.Keys).Distinct().OrderBy(index => index).ToArray();
        if (seatNumbers.Length == 0) seatNumbers = Enumerable.Range(0, 6).ToArray();
        var rows = seatNumbers.Select(index =>
        {
            bySeat.TryGetValue(index, out var player);
            bool hero = player?.IsHero ?? _profileManager.CurrentProfile.SeatRegions.Any(seat => seat.SeatIndex == index && seat.IsHero);
            bool empty = player?.IsSeated == false;
            string position = player?.Position?.ToString() ?? "미확인";
            if (state.PlayerPositionsConfirmed && state.Players.Count(p => p.IsSeated == true) == 2 && position == "BTN") position = "BTN/SB";
            if (!state.PlayerPositionsConfirmed && player?.Position != null) position += "?";
            string action = empty ? "—" : PlayerActionText(player?.Action ?? PlayerActionType.Unknown);
            string participation = empty ? "빈자리" : player?.Action == PlayerActionType.Fold ? "폴드"
                : player?.IsActive == true ? "참여" : player?.IsSeated == true ? "착석" : "미확인";
            return new PlayerRow(index, hero ? $"{index} · 나" : index.ToString(CultureInfo.InvariantCulture),
                empty ? "—" : position, empty ? "—" : string.IsNullOrWhiteSpace(player?.Name) ? $"좌석 {index}" : player.Name,
                action, empty ? "—" : NumberText(player?.BetAmount), empty ? "—" : NumberText(player?.Stack), participation,
                PlayerCoverage(player, state.PlayerPositionsConfirmed),
                PlayerDetails(player, state.PlayerPositionsConfirmed));
        }).ToArray();
        PlayersGrid.ItemsSource = rows;
        PlayersGrid.Opacity = 1;
        bool configured = _profileManager.CurrentProfile.SeatRegions.Any(seat => seat.Enabled);
        PlayerTrackingStatusText.Text = !configured ? "좌석 영역 미설정 · WPL 6좌석 기본 영역을 적용하거나 각 좌석을 보정하세요."
            : state.PlayerTrackingStatus + (state.PlayerPositionsConfirmed ? " · 포지션 확정" : " · 딜러/착석 재확인 중") + $" · 금액 {state.AmountUnit}";
        PlayerTrackingStatusText.Foreground = state.PlayerPositionsConfirmed
            ? System.Windows.Media.Brushes.LightGreen : System.Windows.Media.Brushes.LightSlateGray;
        var ordered = state.PlayerActionHistory.OrderByDescending(action => action.ObservedAtUtc).Take(12).ToArray();
        var simultaneous = state.PlayerActionHistory.GroupBy(action => action.ObservedAtUtc)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        PlayerActionHistoryText.Text = ordered.Length == 0 ? "행동 표식이 서로 다른 프레임에서 확인되면 이번 핸드의 관측 이력이 표시됩니다."
            : string.Join("\n", ordered.Select(action =>
                $"{StreetText(action.Street)} · {action.Position?.ToString() ?? "포지션 미확인"} · " +
                $"{(string.IsNullOrWhiteSpace(action.PlayerName) ? $"좌석 {action.SeatIndex}" : action.PlayerName)}: " +
                $"{PlayerActionText(action.Action)}{(action.Amount.HasValue && action.Action is (PlayerActionType.Bet or PlayerActionType.Raise or PlayerActionType.Call or PlayerActionType.AllIn) ? $" · 총 {action.Amount:0.##} {state.AmountUnit}" : "")}" +
                (simultaneous.Contains(action.ObservedAtUtc) ? " · 같은 프레임 관측/순서 미확정" : "")));
    }

    private static string PlayerCoverage(PlayerObservation? player, bool positionsConfirmed)
    {
        if (player == null) return "0/5";
        if (player.IsSeated == false) return "1/1";
        int confirmed = (player.IsSeated.HasValue ? 1 : 0)
            + (positionsConfirmed && player.Position.HasValue ? 1 : 0)
            + (player.Action != PlayerActionType.Unknown ? 1 : 0)
            + (player.BetAmount.HasValue ? 1 : 0) + (player.Stack.HasValue ? 1 : 0);
        return $"{confirmed}/5";
    }

    private static string PlayerRecognitionSummary(TableState state) => state.Players.Count == 0 ? "" :
        $" · 좌석 {state.Players.Count(player => player.IsSeated.HasValue)}/{state.Players.Count}" +
        (state.PlayerPositionsConfirmed ? " · 포지션 확인" : " · 포지션 재확인 중");

    private static string PlayerDetails(PlayerObservation? player, bool positionsConfirmed)
    {
        if (player == null) return "확인 항목: 착석·포지션·행동·총베팅·스택. 영역을 보정하면 화면에서 읽은 값이 표시됩니다.";
        string Field(string label, bool known, double? confidence) =>
            $"{label}: {(known ? $"확인 ({Math.Clamp(confidence ?? player.Confidence, 0, 1):P0})" : "미확인")}";
        return string.Join("\n", new[]
        {
            "확인 수는 착석·포지션·행동·총베팅·스택 기준입니다. 값마다 개별 신뢰도와 프레임 합의를 적용합니다.",
            Field("착석", player.IsSeated.HasValue, player.SeatingConfidence),
            $"포지션: {(positionsConfirmed && player.Position.HasValue ? "확인" : "딜러/착석 재확인 중")}",
            Field("행동", player.Action != PlayerActionType.Unknown, player.ActionConfidence),
            Field("총베팅", player.BetAmount.HasValue, player.BetConfidence),
            Field("스택", player.Stack.HasValue, player.StackConfidence),
            player.RawText
        });
    }

    private void MarkPlayersExpired(string reason)
    {
        PlayersGrid.Opacity = .55;
        PlayerTrackingStatusText.Text = reason + " · 아래는 이전 관측입니다.";
        PlayerTrackingStatusText.Foreground = System.Windows.Media.Brushes.Orange;
    }

    private static string PlayerActionText(PlayerActionType action) => action switch
    {
        PlayerActionType.Fold => "폴드", PlayerActionType.Check => "체크", PlayerActionType.Call => "콜",
        PlayerActionType.Bet => "베팅", PlayerActionType.Raise => "레이즈", PlayerActionType.AllIn => "올인", _ => "미확인"
    };

    private static string StreetText(GameStreet street) => street switch
    {
        GameStreet.Flop => "플랍", GameStreet.Turn => "턴", GameStreet.River => "리버", _ => "프리플랍"
    };
}
