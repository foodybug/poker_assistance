namespace PokerAssistant.Config;

/// <summary>세로형 WPL에서 보정을 시작할 기본 영역입니다. 값·좌석은 실제 화면으로 별도 확인합니다.</summary>
public static class WplLayoutPreset
{
    /// <summary>내 카드 영역과 별도로 실제 6좌석의 표식·금액을 보정할 출발점을 설정합니다.</summary>
    public static void ApplyPortraitPlayerRegions(GameProfile profile, bool overwrite = false)
    {
        var positions = new[]
        {
            // 이름, 스택, 행동, 베팅, 아바타, 카드. 좌석 0부터 화면에서 시계 방향입니다.
            new[] { new RectF(.29f,.816f,.31f,.024f), new RectF(.29f,.842f,.31f,.030f), new RectF(.20f,.688f,.40f,.045f), new RectF(.37f,.635f,.25f,.043f), new RectF(.27f,.690f,.40f,.115f), new RectF(.41f,.705f,.37f,.115f) },
            new[] { new RectF(.045f,.570f,.22f,.025f), new RectF(.075f,.596f,.17f,.024f), new RectF(.05f,.482f,.16f,.036f), new RectF(.245f,.540f,.13f,.018f), new RectF(.065f,.495f,.20f,.083f), new RectF(.055f,.493f,.195f,.080f) },
            new[] { new RectF(.065f,.324f,.23f,.023f), new RectF(.095f,.348f,.17f,.024f), new RectF(.070f,.237f,.145f,.031f), new RectF(.245f,.292f,.13f,.023f), new RectF(.085f,.250f,.20f,.080f), new RectF(.070f,.286f,.075f,.047f) },
            new[] { new RectF(.40f,.147f,.22f,.022f), new RectF(.43f,.169f,.16f,.024f), new RectF(.492f,.057f,.13f,.032f), new RectF(.44f,.214f,.13f,.023f), new RectF(.420f,.073f,.18f,.075f), new RectF(.395f,.106f,.075f,.046f) },
            new[] { new RectF(.735f,.324f,.245f,.023f), new RectF(.755f,.348f,.18f,.024f), new RectF(.815f,.237f,.145f,.032f), new RectF(.655f,.292f,.10f,.023f), new RectF(.765f,.250f,.20f,.080f), new RectF(.735f,.252f,.195f,.080f) },
            new[] { new RectF(.775f,.573f,.13f,.021f), new RectF(.79f,.596f,.115f,.024f), new RectF(.835f,.482f,.145f,.031f), new RectF(.655f,.536f,.10f,.023f), new RectF(.765f,.495f,.20f,.083f), new RectF(.735f,.493f,.22f,.080f) }
        };
        profile.SeatRegions ??= new();
        for (int index = 0; index < positions.Length; index++)
        {
            var seat = profile.SeatRegions.FirstOrDefault(s => s.SeatIndex == index);
            if (seat == null) { seat = new() { SeatIndex = index, IsHero = index == 0 }; profile.SeatRegions.Add(seat); }
            seat.Enabled = true;
            void Apply(OcrRegionConfig region, RectF bounds)
            {
                if (overwrite || !region.Enabled) { region.Bounds = bounds; region.Enabled = true; }
            }
            Apply(seat.NameRegion, positions[index][0]); Apply(seat.StackRegion, positions[index][1]);
            Apply(seat.ActionRegion, positions[index][2]); Apply(seat.BetRegion, positions[index][3]);
            Apply(seat.PresenceRegion, positions[index][4]); Apply(seat.CardsRegion, positions[index][5]);
            if (index == 0)
            {
                Apply(seat.AlternateNameRegion, new(.40f,.785f,.21f,.023f));
                Apply(seat.AlternateStackRegion, new(.40f,.807f,.21f,.028f));
            }
        }
        profile.VisualDealerDetectionEnabled = true;
    }

    public static void ApplyPortraitRegions(GameProfile profile)
    {
        profile.HeroCardsRegion = new(.515f, .710f, .26f, .11f);
        profile.BoardCardsRegion = new(.208f, .370f, .63f, .087f);
        // 중앙의 큰 숫자는 진행 중 베팅을 아직 합산하지 않을 수 있습니다.
        // 상대의 현재 베팅을 포함한 위쪽 'Pot: ...' 한 줄을 읽습니다.
        profile.PotRegion = new(.350f, .245f, .400f, .022f);
        profile.HeroStackRegion = new() { Enabled = true, Bounds = new(.305f, .842f, .15f, .030f) };
        // 세로형 WPL은 내 턴에 창 맨 아래 '체크 / 벳' 두 버튼을 표시합니다.
        profile.ActionButtonsRegion = new(.015f, .925f, .970f, .062f);
        profile.ActionButtonsOcrEnabled = true;
        // 금액 단위는 실제 화면을 확인해서 설정합니다.
    }
}
