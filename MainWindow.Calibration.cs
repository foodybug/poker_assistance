using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PokerAssistant.Config;
using PokerAssistant.UI;

namespace PokerAssistant;

public partial class MainWindow
{
    private void ApplyPortraitPlayerRegions_Click(object sender, RoutedEventArgs e)
    {
        WplLayoutPreset.ApplyPortraitPlayerRegions(_profileManager.CurrentProfile, overwrite: true);
        ResetObservedState();
        if (!_profileManager.SaveProfile())
            MessageBox.Show(_profileManager.LastError, "좌석 보정 저장 실패", MessageBoxButton.OK, MessageBoxImage.Warning);
        _ = CaptureAndAnalyzeAsync();
    }

    private void ApplyPortraitRegions_Click(object sender, RoutedEventArgs e)
    {
        WplLayoutPreset.ApplyPortraitRegions(_profileManager.CurrentProfile);
        ResetObservedState();
        if (!_profileManager.SaveProfile())
            MessageBox.Show(_profileManager.LastError, "보정 저장 실패", MessageBoxButton.OK, MessageBoxImage.Warning);
        _ = CaptureAndAnalyzeAsync();
    }

    private void OpenRegionSelector(string title, System.Windows.Media.Color color, Action<RectF> apply)
    {
        bool periodic = _periodicTimer.IsEnabled;
        bool monitoring = _turnDetector?.IsMonitoring == true;
        _periodicTimer.Stop();
        _turnDetector?.StopMonitoring();
        _requestVersion++;
        try
        {
            var overlay = new RegionSelectorOverlay(title, _turnDetector?.TargetHwnd ?? IntPtr.Zero, color, rect =>
            {
                apply(rect);
                ResetObservedState();
                if (!_profileManager.SaveProfile()) throw new InvalidOperationException(_profileManager.LastError);
            });
            overlay.ShowDialog();
        }
        finally
        {
            if (periodic) _periodicTimer.Start();
            if (monitoring) _turnDetector?.StartMonitoring();
            _ = CaptureAndAnalyzeAsync();
        }
    }

    private void SetContextRegion_Click(object sender, RoutedEventArgs e)
    {
        string tag = (sender as Button)?.Tag?.ToString() ?? "";
        var profile = _profileManager.CurrentProfile;
        if (tag == "Buttons")
        {
            OpenRegionSelector("내 액션 버튼 (체크·콜 및 금액)", Colors.Cyan, rect => { profile.ActionButtonsRegion = rect; profile.ActionButtonsOcrEnabled = true; });
            return;
        }
        var region = tag switch
        {
            "Call" => profile.CallAmountRegion, "Stack" => profile.HeroStackRegion,
            "Position" => profile.PositionRegion, "Opponents" => profile.OpponentCountRegion,
            "Blind" => profile.BigBlindRegion, _ => null
        };
        if (region == null) return;
        OpenRegionSelector((sender as Button)?.Content?.ToString() ?? tag, Colors.Cyan, rect => { region.Bounds = rect; region.Enabled = true; });
    }

    private void SetSeatRegion_Click(object sender, RoutedEventArgs e)
    {
        int index = SeatCalibrationComboBox.SelectedIndex;
        if (index < 0) return;
        var profile = _profileManager.CurrentProfile;
        var seat = profile.SeatRegions.FirstOrDefault(s => s.SeatIndex == index);
        if (seat == null)
        {
            seat = new SeatRegionConfig { SeatIndex = index, IsHero = index == 0 };
            profile.SeatRegions.Add(seat);
        }
        string tag = (sender as Button)?.Tag?.ToString() ?? "";
        var region = tag switch { "Dealer" => seat.DealerRegion, "Action" => seat.ActionRegion, "Bet" => seat.BetRegion,
            "Stack" => seat.StackRegion, "Name" => seat.NameRegion, "Presence" => seat.PresenceRegion, "Cards" => seat.CardsRegion, _ => null };
        if (region == null) return;
        OpenRegionSelector($"좌석 {index} · {(sender as Button)?.Content}", Colors.Gold, rect =>
        {
            region.Bounds = rect;
            region.Enabled = true;
            seat.Enabled = true;
        });
    }

    private void ResetContextRegions_Click(object sender, RoutedEventArgs e)
    {
        var p = _profileManager.CurrentProfile;
        p.CallAmountRegion = new(); p.HeroStackRegion = new(); p.PositionRegion = new();
        p.OpponentCountRegion = new(); p.BigBlindRegion = new();
        p.SeatRegions = Enumerable.Range(0, 6).Select(i => new SeatRegionConfig { SeatIndex = i, IsHero = i == 0 }).ToList();
        ResetObservedState();
        if (!_profileManager.SaveProfile())
            MessageBox.Show(_profileManager.LastError, "보정 저장 실패", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
