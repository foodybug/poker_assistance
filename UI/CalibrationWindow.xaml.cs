using System;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using PokerAssistant.Config;
using PokerAssistant.Vision;

namespace PokerAssistant.UI;

public partial class CalibrationWindow : Window
{
    private readonly GameProfile _profile;
    private readonly Func<GameProfile, bool> _onSaved;
    private Bitmap? _currentCapture;
    private IntPtr _targetHwnd;
    private bool _hasCaptureTarget;

    public CalibrationWindow(GameProfile profile, Action<GameProfile> onSaved)
        : this(profile, updated => { onSaved(updated); return true; }) { }

    public CalibrationWindow(GameProfile profile, Func<GameProfile, bool> onSaved)
    {
        InitializeComponent();
        // 취소나 저장 실패로 현재 사용 중인 프로필을 미리 바꾸지 않습니다.
        _profile = JsonSerializer.Deserialize<GameProfile>(JsonSerializer.Serialize(profile))!;
        _onSaved = onSaved;

        LoadSlidersFromProfile();
        Loaded += (_, _) => CapturePokerWindow();
    }

    public void SetCaptureTarget(IntPtr targetHwnd)
    {
        _targetHwnd = targetHwnd;
        _hasCaptureTarget = true;
    }

    private void LoadSlidersFromProfile()
    {
        HeroXSlider.Value = _profile.HeroCardsRegion.X;
        HeroYSlider.Value = _profile.HeroCardsRegion.Y;
        HeroWSlider.Value = _profile.HeroCardsRegion.Width;
        HeroHSlider.Value = _profile.HeroCardsRegion.Height;

        BoardXSlider.Value = _profile.BoardCardsRegion.X;
        BoardYSlider.Value = _profile.BoardCardsRegion.Y;
        BoardWSlider.Value = _profile.BoardCardsRegion.Width;
        BoardHSlider.Value = _profile.BoardCardsRegion.Height;

        TimerXSlider.Value = _profile.TimerGaugeRegion.X;
        TimerYSlider.Value = _profile.TimerGaugeRegion.Y;
        TimerWSlider.Value = _profile.TimerGaugeRegion.Width;
        TimerHSlider.Value = _profile.TimerGaugeRegion.Height;
    }

    private void CapturePokerWindow()
    {
        _currentCapture?.Dispose();
        _currentCapture = null;
        string diagnostic = "대상 게임 창을 먼저 지정하세요.";
        if (_hasCaptureTarget && _targetHwnd != IntPtr.Zero)
        {
            _currentCapture = ScreenCaptureService.CaptureWindow(_targetHwnd, out diagnostic);
        }
        else if (!_hasCaptureTarget)
        {
            var windows = ScreenCaptureService.FindWindows(_profile.TargetWindowKeyword);
            if (windows.Count > 0) _currentCapture = ScreenCaptureService.CaptureWindow(windows[0].Hwnd, out diagnostic);
        }
        else
        {
            var bounds = ScreenCaptureService.GetDesktopBounds();
            _currentCapture = ScreenCaptureService.CaptureDesktopRegion(
                new System.Drawing.Rectangle(bounds.Left, bounds.Top, bounds.Width, bounds.Height), out diagnostic);
        }

        CapturedImage.Source = null;
        CaptureStatusText.Text = diagnostic;

        if (_currentCapture != null)
        {
            var hBitmap = _currentCapture.GetHbitmap();
            try
            {
                var wpfBitmap = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions()
                );
                CapturedImage.Source = wpfBitmap;
            }
            finally
            {
                DeleteObject(hBitmap);
            }
        }

        UpdateBoxes();
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr hObject);

    private void UpdateBoxes()
    {
        if (PreviewCanvas.ActualWidth <= 0 || PreviewCanvas.ActualHeight <= 0) return;

        double cw = PreviewCanvas.ActualWidth;
        double ch = PreviewCanvas.ActualHeight;

        CapturedImage.Width = cw;
        CapturedImage.Height = ch;

        // Hero
        Canvas.SetLeft(HeroBox, HeroXSlider.Value * cw);
        Canvas.SetTop(HeroBox, HeroYSlider.Value * ch);
        HeroBox.Width = Math.Max(5, HeroWSlider.Value * cw);
        HeroBox.Height = Math.Max(5, HeroHSlider.Value * ch);

        // Board
        Canvas.SetLeft(BoardBox, BoardXSlider.Value * cw);
        Canvas.SetTop(BoardBox, BoardYSlider.Value * ch);
        BoardBox.Width = Math.Max(5, BoardWSlider.Value * cw);
        BoardBox.Height = Math.Max(5, BoardHSlider.Value * ch);

        // Timer
        Canvas.SetLeft(TimerBox, TimerXSlider.Value * cw);
        Canvas.SetTop(TimerBox, TimerYSlider.Value * ch);
        TimerBox.Width = Math.Max(5, TimerWSlider.Value * cw);
        TimerBox.Height = Math.Max(5, TimerHSlider.Value * ch);
    }

    private void Sliders_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateBoxes();
    }

    private void PreviewCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateBoxes();
    }

    private void RefreshCapture_Click(object sender, RoutedEventArgs e)
    {
        CapturePokerWindow();
    }

    private void NetmarblePreset_Click(object sender, RoutedEventArgs e)
    {
        var preset = ProfileManager.GetNetmarblePreset();
        ApplyPreset(preset);
    }

    private void WinjoyPreset_Click(object sender, RoutedEventArgs e)
    {
        var preset = ProfileManager.GetWinjoyPreset();
        ApplyPreset(preset);
    }

    private void ApplyPreset(GameProfile p)
    {
        HeroXSlider.Value = p.HeroCardsRegion.X;
        HeroYSlider.Value = p.HeroCardsRegion.Y;
        HeroWSlider.Value = p.HeroCardsRegion.Width;
        HeroHSlider.Value = p.HeroCardsRegion.Height;

        BoardXSlider.Value = p.BoardCardsRegion.X;
        BoardYSlider.Value = p.BoardCardsRegion.Y;
        BoardWSlider.Value = p.BoardCardsRegion.Width;
        BoardHSlider.Value = p.BoardCardsRegion.Height;

        TimerXSlider.Value = p.TimerGaugeRegion.X;
        TimerYSlider.Value = p.TimerGaugeRegion.Y;
        TimerWSlider.Value = p.TimerGaugeRegion.Width;
        TimerHSlider.Value = p.TimerGaugeRegion.Height;

        UpdateBoxes();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _profile.HeroCardsRegion = ValidBounds(HeroXSlider.Value, HeroYSlider.Value, HeroWSlider.Value, HeroHSlider.Value);
        _profile.BoardCardsRegion = ValidBounds(BoardXSlider.Value, BoardYSlider.Value, BoardWSlider.Value, BoardHSlider.Value);
        _profile.TimerGaugeRegion = ValidBounds(TimerXSlider.Value, TimerYSlider.Value, TimerWSlider.Value, TimerHSlider.Value);

        try
        {
            if (_onSaved(_profile)) Close();
            else MessageBox.Show(this, "영역 설정을 저장하지 못했습니다. 메인 화면의 저장 오류를 확인한 뒤 다시 시도하세요.",
                "보정 저장 실패", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"영역 설정을 저장하지 못했습니다:\n{ex.Message}", "보정 저장 실패", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static RectF ValidBounds(double x, double y, double width, double height)
    {
        x = Math.Clamp(x, 0, .99); y = Math.Clamp(y, 0, .99);
        return new((float)x, (float)y, (float)Math.Clamp(width, .01, 1 - x), (float)Math.Clamp(height, .01, 1 - y));
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _currentCapture?.Dispose();
        base.OnClosed(e);
    }
}
