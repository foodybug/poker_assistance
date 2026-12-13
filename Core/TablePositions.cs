using PokerAssistant.Engine;

namespace PokerAssistant.Core;

/// <summary>착석한 좌석의 순서와 딜러로만 포지션을 계산합니다. 폴드 여부는 자리 배치에 영향이 없습니다.</summary>
public static class TablePositions
{
    public static IReadOnlyDictionary<int, Position> Map(IReadOnlyList<PlayerObservation> players,
        int? dealerSeatIndex, bool clockwise = true)
    {
        if (players == null || players.Count == 0 || players.Any(player => player == null || !player.IsSeated.HasValue) ||
            players.GroupBy(player => player.SeatIndex).Any(group => group.Count() > 1) || !dealerSeatIndex.HasValue)
            return new Dictionary<int, Position>();
        var seats = players.Where(player => player.IsSeated == true).Select(player => player.SeatIndex)
            .OrderBy(seat => seat).ToArray();
        if (!clockwise) Array.Reverse(seats);
        if (seats.Length is < 2 or > 6 || !seats.Contains(dealerSeatIndex.Value))
            return new Dictionary<int, Position>();
        int dealer = Array.IndexOf(seats, dealerSeatIndex.Value);
        Position[] order = seats.Length switch
        {
            2 => new[] { Position.BTN, Position.BB },
            3 => new[] { Position.BTN, Position.SB, Position.BB },
            4 => new[] { Position.BTN, Position.SB, Position.BB, Position.CO },
            5 => new[] { Position.BTN, Position.SB, Position.BB, Position.UTG, Position.CO },
            _ => new[] { Position.BTN, Position.SB, Position.BB, Position.UTG, Position.MP, Position.CO }
        };
        return Enumerable.Range(0, seats.Length).ToDictionary(offset => seats[(dealer + offset) % seats.Length],
            offset => order[offset]);
    }
}
