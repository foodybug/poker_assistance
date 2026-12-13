using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Engine;
using PokerAssistant.UI;
using PokerAssistant.Vision;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace PokerAssistant;

public partial class MainWindow : Window
{
    private readonly ProfileManager _profileManager = new();
    private TurnDetector? _turnDetector;
    private readonly System.Windows.Threading.DispatcherTimer _periodicTimer = new();
    private List<Card> _currentHeroCards = new();
    private List<Card> _currentBoardCards = new();
    private readonly List<(IntPtr Hwnd, string Title)> _detectedWindows = new();
    private WindowPickerOverlay? _windowPicker;
    private bool _selectingWindow;
    internal bool IsWindowPickerOpen => _selectingWindow;
    internal void OpenWindowPickerForTest() => PickWindow_Click(this, new RoutedEventArgs());

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 0x2;

    private static void LogStartup(string msg)
    {
        try
        {
            string logPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "startup.log");
            System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {msg}\r\n");
        }
        catch { }
    }

    public MainWindow()
    {
        LogStartup("MainWindow ctor: Starting InitializeComponent");
        InitializeComponent();
        LogStartup("MainWindow ctor: InitializeComponent complete");
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Closed += (s, e) => LogStartup("MainWindow Closed");
        Unloaded += (s, e) => LogStartup("MainWindow Unloaded");
        KeyDown += MainWindow_KeyDown;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        LogStartup("MainWindow_Loaded started");
        try
        {
            LogStartup("Loading profile...");
            if (!App.IsSmokeTest && !_profileManager.LoadProfile())
                MessageBox.Show($"저장된 보정 설정을 읽지 못해 기본 영역을 사용합니다.\n{_profileManager.LastError}", "설정 불러오기", MessageBoxButton.OK, MessageBoxImage.Warning);
            PlatformComboBox.SelectedIndex = _profileManager.CurrentProfile.Name.Contains("Netmarble") ? 0 : _profileManager.CurrentProfile.Name.Contains("Winjoy") ? 1 : 2;
            InitializeAnalysisControls();
            InitializeAgentControls();
            if (App.IsSmokeTest) { LoadSmokeTestState(); return; }
            LogStartup("Initializing turn detector...");
            InitTurnDetector();
            LogStartup("Populating windows list...");
            PopulateWindowsList();
            if (TargetWindowComboBox.SelectedIndex >= 0) _turnDetector?.SetTargetWindow(_detectedWindows[TargetWindowComboBox.SelectedIndex].Hwnd);
            LogStartup("Rendering cards...");
            RenderCards();
            LogStartup("Running analysis...");
            RunAnalysis();
            LogStartup("Refreshing inspectors...");
            RefreshInspectors();

            // ⏱️ Start 1-second periodic polling timer
            _periodicTimer.Interval = TimeSpan.FromSeconds(1.0);
            _periodicTimer.Tick += PeriodicTimer_Tick;
            _periodicTimer.Start();

            // Wire up events safely after loaded
            PlatformComboBox.SelectionChanged += Platform_SelectionChanged;
            AutoStartCheck.IsChecked = IsAutoStartEnabled();
            AutoStartCheck.Checked += AutoStart_Changed;
            AutoStartCheck.Unchecked += AutoStart_Changed;
            AutoDetectCheck.Checked += AutoDetect_Changed;
            AutoDetectCheck.Unchecked += AutoDetect_Changed;
            PositionComboBox.SelectionChanged += PotSettings_Changed;
            SensitivityComboBox.SelectionChanged += Sensitivity_SelectionChanged;
            TargetWindowComboBox.SelectionChanged += TargetWindow_SelectionChanged;
            LogStartup("MainWindow_Loaded successfully completed");
        }
        catch (Exception ex)
        {
            LogStartup($"[CRITICAL ERROR in MainWindow_Loaded] {ex}");
            if (App.IsSmokeTest) throw;
            MessageBox.Show($"창 초기화 중 오류가 발생했습니다:\r\n{ex.Message}\r\n{ex.StackTrace}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void MainWindow_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F2)
        {
            ManualCapture_Click(this, new RoutedEventArgs());
        }
    }

    private void InitTurnDetector()
    {
        bool preserveTarget = _turnDetector != null;
        IntPtr currentHwnd = _turnDetector?.TargetHwnd ?? IntPtr.Zero;
        double currentThresh = _turnDetector?.Threshold ?? 0.020;

        _turnDetector?.Dispose();
        _turnDetector = new TurnDetector(_profileManager.CurrentProfile)
        {
            Threshold = currentThresh
        };

        if (preserveTarget)
        {
            _turnDetector.SetTargetWindow(currentHwnd);
        }

        _turnDetector.TurnStarted += OnTurnStarted;
        _turnDetector.TurnEnded += OnTurnEnded;
        _turnDetector.TurnSampleUpdated += OnTurnSampleUpdated;

        if (AutoDetectCheck?.IsChecked == true)
        {
            _turnDetector.StartMonitoring();
        }
    }

    public void PopulateWindowsList()
    {
        var previousTarget = _turnDetector?.TargetHwnd ?? IntPtr.Zero;
        bool preserveTarget = _turnDetector?.HasExplicitTarget == true;
        TargetWindowComboBox.Items.Clear();
        _detectedWindows.Clear();

        // 1. Desktop option
        TargetWindowComboBox.Items.Add("🖥️ 전체 바탕화면 (모니터 전체)");
        _detectedWindows.Add((IntPtr.Zero, "전체 바탕화면"));

        // 2. Discover running game / browser windows
        var windows = ScreenCaptureService.FindWindows("");
        int selectIndex = 0;
        int idx = 1;
        int bestPriority = 0;
        int previousIndex = preserveTarget && previousTarget == IntPtr.Zero ? 0 : -1;

        foreach (var (hwnd, title) in windows)
        {
            _detectedWindows.Add((hwnd, title));
            TargetWindowComboBox.Items.Add(title);

            if (preserveTarget && hwnd == previousTarget) previousIndex = idx;
            int priority = TargetWindowPriority.Score(title);
            if (priority > bestPriority)
            {
                bestPriority = priority;
                selectIndex = idx;
            }
            idx++;
        }

        TargetWindowComboBox.SelectedIndex = previousIndex >= 0 ? previousIndex : selectIndex;
    }

    private void TargetWindow_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || TargetWindowComboBox.SelectedIndex < 0 || TargetWindowComboBox.SelectedIndex >= _detectedWindows.Count) return;

        var selected = _detectedWindows[TargetWindowComboBox.SelectedIndex];
        _turnDetector?.SetTargetWindow(selected.Hwnd);
        ResetObservedState();
        RefreshInspectors();
    }

    private void RefreshWindows_Click(object sender, RoutedEventArgs e)
    {
        PopulateWindowsList();
    }

    private void PickWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _selectingWindow) return;
        _selectingWindow = true;
        PickWindowBtn.IsEnabled = false;
        bool periodic = _periodicTimer.IsEnabled;
        bool monitoring = _turnDetector?.IsMonitoring == true;
        bool freshness = _freshnessTimer.IsEnabled;
        WindowPickerOverlay? overlay = null;
        try
        {
            _periodicTimer.Stop();
            _freshnessTimer.Stop();
            _turnDetector?.StopMonitoring();
            _pendingManualCapture = false;
            ResetObservedState(); // 진행 중 OCR/추천 결과와 기록·자동 입력 세션도 무효화합니다.
            overlay = new WindowPickerOverlay { Owner = this };
            _windowPicker = overlay;
            overlay.ShowDialog();
        }
        catch (Exception ex)
        {
            LogStartup($"[WindowPicker] {ex}");
            ShowWaiting($"창 선택을 시작하지 못했습니다: {ex.Message}");
            return;
        }
        finally
        {
            if (overlay?.IsVisible == true) overlay.Close();
            _windowPicker = null;
            _selectingWindow = false;
            if (!_closing)
            {
                PickWindowBtn.IsEnabled = true;
                if (periodic) _periodicTimer.Start();
                if (freshness) _freshnessTimer.Start();
                if (monitoring) _turnDetector?.StartMonitoring();
            }
        }
        if (_closing || overlay == null) return;
        if (overlay.PickedHwnd == IntPtr.Zero)
        {
            ShowWaiting(overlay.ResultMessage);
            PeriodicStatusText.Text = overlay.ResultMessage;
            return;
        }
        // 선택창을 완전히 닫고 참조/타이머를 정리한 뒤에만 실제 대상을 적용합니다.
        ApplyPickedWindow(overlay.PickedHwnd);
    }

    private void ApplyPickedWindow(IntPtr pickedHwnd)
    {
        ScreenCaptureService.GetWindowThreadProcessId(pickedHwnd, out uint processId);
        if (processId == 0 || processId == (uint)Environment.ProcessId || !ScreenCaptureService.IsWindowVisible(pickedHwnd))
        {
            ShowWaiting("선택한 창이 닫혔거나 사용할 수 없습니다. 다시 선택하세요.");
            return;
        }
        string title = ScreenCaptureService.GetWindowDisplay(pickedHwnd);
        int found = _detectedWindows.FindIndex(window => window.Hwnd == pickedHwnd);
        if (found < 0)
        {
            _detectedWindows.Add((pickedHwnd, title));
            TargetWindowComboBox.Items.Add(title);
            found = _detectedWindows.Count - 1;
        }
        else TargetWindowComboBox.Items[found] = title;
        bool unchanged = TargetWindowComboBox.SelectedIndex == found;
        TargetWindowComboBox.SelectedIndex = found;
        if (unchanged)
        {
            _turnDetector?.SetTargetWindow(pickedHwnd);
            ResetObservedState();
        }
        TargetWindowComboBox.ToolTip = $"선택한 창: {title}\nHWND 0x{pickedHwnd:X} · PID {processId}";
        PeriodicStatusText.Text = $"창 지정 완료: {title} · 화면 확인 중";
        _ = CaptureAndAnalyzeAsync();
    }

    // ==========================================
    // ⭐ [신설] 4대 기준 영역 마우스 직접 지정 기능
    // ==========================================
    private void SetHeroRegion_Click(object sender, RoutedEventArgs e)
    {
        OpenRegionSelector("내 카드 두 장", Color.FromRgb(59, 130, 246), rect => _profileManager.CurrentProfile.HeroCardsRegion = rect);
    }

    private void SetBoardRegion_Click(object sender, RoutedEventArgs e)
    {
        OpenRegionSelector("커뮤니티 카드 다섯 슬롯 전체", Color.FromRgb(16, 185, 129), rect => _profileManager.CurrentProfile.BoardCardsRegion = rect);
    }

    private void SetTimerRegion_Click(object sender, RoutedEventArgs e)
    {
        OpenRegionSelector("내 턴 타이머 / 게이지", Color.FromRgb(239, 68, 68), rect => _profileManager.CurrentProfile.TimerGaugeRegion = rect);
    }

    private void SetPotRegion_Click(object sender, RoutedEventArgs e)
    {
        OpenRegionSelector("상대 베팅을 포함한 현재 팟", Color.FromRgb(245, 158, 11), rect => _profileManager.CurrentProfile.PotRegion = rect);
    }

    // ==========================================
    // ⏱️ [신설] 1초 주기 자동 갱신 엔진 (Periodic Polling)
    // ==========================================
    private void PeriodicTimer_Tick(object? sender, EventArgs e)
    {
        ExecutePeriodicUpdate();
    }

    private void PeriodicUpdateCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_periodicTimer == null) return;
        if (PeriodicUpdateCheck.IsChecked == true)
        {
            _periodicTimer.Start();
            PeriodicPulseDot.Fill = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            PeriodicStatusText.Text = "⏱️ 1초 주기 자동 갱신 동작 중 (보드·내카드·확률)";
            PeriodicStatusText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        }
        else
        {
            _periodicTimer.Stop();
            PeriodicPulseDot.Fill = new SolidColorBrush(Color.FromRgb(107, 114, 128));
            PeriodicStatusText.Text = "⏸️ 1초 자동 갱신 일시정지 (수동 또는 턴 감지)";
            PeriodicStatusText.Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175));
        }
    }

    public void ExecutePeriodicUpdate()
    {
        if (_closing || _selectingWindow) return;
        if (DateTime.UtcNow - _latestState.ObservedAtUtc > TimeSpan.FromSeconds(5) && ManualCardsCheck.IsChecked != true)
            ExpireAnalysis("화면 정보가 오래되어 재확인 중입니다.");
        _ = CaptureAndAnalyzeAsync();
    }

    private static ulong ComputeRegionsSampleHash(Bitmap heroBmp, Bitmap boardBmp, Bitmap potBmp)
    {
        ulong hash = 14695981039346656037UL;
        SampleBmp(heroBmp, ref hash);
        SampleBmp(boardBmp, ref hash);
        SampleBmp(potBmp, ref hash);
        return hash;

        static void SampleBmp(Bitmap bmp, ref ulong h)
        {
            if (bmp == null || bmp.Width < 4 || bmp.Height < 4) return;
            int stepX = Math.Max(1, bmp.Width / 8);
            int stepY = Math.Max(1, bmp.Height / 8);
            for (int y = stepY / 2; y < bmp.Height; y += stepY)
            {
                for (int x = stepX / 2; x < bmp.Width; x += stepX)
                {
                    var c = bmp.GetPixel(x, y);
                    ulong q = (ulong)((c.R >> 3) << 10 | (c.G >> 3) << 5 | (c.B >> 3));
                    h = (h ^ q) * 1099511628211UL;
                }
            }
        }
    }

    // ==========================================
    // ⭐ [강화] 실시간 4대 영역 뷰어 갱신 기능
    // ==========================================
    private void RefreshInspectors_Click(object sender, RoutedEventArgs e)
    {
        RefreshInspectors();
    }

    private void RefreshInspectors()
    {
        if (IsLoaded && !_closing) _ = CaptureAndAnalyzeAsync();
    }

    private void RefreshInspectorsWithFrame(Bitmap fullBmp, CardRecognitionEngine.RecognitionResult? recogResult = null)
    {
        var profile = _profileManager.CurrentProfile;
        HeroPreviewImage.Source = CropPreview(fullBmp, profile.HeroCardsRegion);
        BoardPreviewImage.Source = CropPreview(fullBmp, profile.BoardCardsRegion);
        GaugePreviewImage.Source = CropPreview(fullBmp, profile.TimerGaugeRegion);
        PotPreviewImage.Source = CropPreview(fullBmp, profile.PotRegion);
    }

    // ==========================================
    // ⭐ [신설] 카드 즉시 다시 읽기 기능
    // ==========================================
    private void RereadCards_Click(object sender, RoutedEventArgs e)
    {
        ExecutePeriodicUpdate();
    }

    private void Sensitivity_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_turnDetector == null) return;
        _turnDetector.Threshold = SensitivityComboBox.SelectedIndex switch
        {
            0 => 0.010, // 1.0% 매우 민감
            1 => 0.020, // 2.0% 민감 (기본)
            2 => 0.035, // 3.5% 보통
            3 => 0.050, // 5.0% 안정
            _ => 0.020
        };
    }

    private void OnTurnSampleUpdated(Bitmap? previewBmp, double score, double threshold, bool isTriggered)
    {
        BitmapSource? image = null;
        if (previewBmp != null)
        {
            using (previewBmp) { image = BitmapToBitmapSource(previewBmp); image?.Freeze(); }
        }
        if (_closing) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing) return;
            ActivityScoreText.Text = $"활동도: {score * 100:F1}% / 기준: {threshold * 100:F1}%";
            ActivityProgressBar.Maximum = Math.Max(10, threshold * 150);
            ActivityProgressBar.Value = Math.Min(ActivityProgressBar.Maximum, score * 100);
            ActivityProgressBar.Foreground = isTriggered ? Brushes.LightGreen : Brushes.DeepSkyBlue;
            if (image != null) GaugePreviewImage.Source = image;
        }));
    }

    private static BitmapSource? BitmapToBitmapSource(Bitmap? bmp)
    {
        if (bmp == null) return null;
        IntPtr hBmp = IntPtr.Zero;
        try
        {
            hBmp = bmp.GetHbitmap();
            return Imaging.CreateBitmapSourceFromHBitmap(
                hBmp,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions()
            );
        }
        catch (Exception ex)
        {
            LogStartup($"[BitmapToBitmapSource Error] {ex.Message}");
            return null;
        }
        finally
        {
            if (hBmp != IntPtr.Zero)
            {
                DeleteObject(hBmp);
            }
        }
    }

    private void OnTurnStarted(Bitmap frame)
    {
        DateTime capturedAtUtc = DateTime.UtcNow;
        if (_closing) { frame.Dispose(); return; }
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing) { frame.Dispose(); return; }
            TurnStatusBorder.Background = new SolidColorBrush(Color.FromRgb(6, 78, 59));
            TurnPulseDot.Fill = Brushes.LightGreen;
            TurnStatusText.Text = "화면 변화 감지 · 카드와 버튼 확인 중";
            GaugePercentText.Text = "변화 감지";
            _ = CaptureAndAnalyzeAsync(false, frame, capturedAtUtc);
        }));
    }

    internal void OnTurnEnded()
    {
        if (_closing) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing) return;
            TurnStatusBorder.Background = new SolidColorBrush(Color.FromRgb(31, 41, 55));
            TurnPulseDot.Fill = Brushes.SlateGray;
            TurnStatusText.Text = "화면 변화 대기 · 카드 분석은 계속 표시";
            GaugePercentText.Text = "변화 대기";
            // 움직임이 멈춘 것은 실제 턴 종료의 근거가 아닙니다.
            // 카드 분석과 액션 버튼으로 확인한 상태는 다음 캡처까지 유지합니다.
        }));
    }

    private void RunAnalysis()
    {
        AnalyzeCurrentInputs();
    }

    private void RenderCards()
    {
        HeroCardsPanel.Children.Clear();
        if (_currentHeroCards.Count >= 2)
        {
            foreach (var card in _currentHeroCards)
            {
                HeroCardsPanel.Children.Add(CreateCardControl(card, 52, 70));
            }
        }
        else
        {
            HeroCardsPanel.Children.Add(CreateEmptyCardSlot(52, 70));
            HeroCardsPanel.Children.Add(CreateEmptyCardSlot(52, 70));
        }

        BoardCardsPanel.Children.Clear();
        for (int i = 0; i < 5; i++)
        {
            if (i < _currentBoardCards.Count)
            {
                BoardCardsPanel.Children.Add(CreateCardControl(_currentBoardCards[i], 42, 60));
            }
            else
            {
                BoardCardsPanel.Children.Add(CreateEmptyCardSlot(42, 60));
            }
        }
    }

    private Border CreateCardControl(Card card, double width, double height)
    {
        var cardBrush = (Brush)new BrushConverter().ConvertFromString(card.SuitColorHex)!;
        var border = new Border
        {
            Width = width,
            Height = height,
            Background = cardBrush, // 카드 바탕이 해당 색상 (파랑, 빨강, 초록, 회색)
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(3, 0, 3, 0),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 2, Opacity = 0.35 }
        };

        var grid = new Grid { Margin = new Thickness(width > 50 ? 4 : 3) };
        var textBrush = Brushes.White; // 숫자와 문양은 항상 흰색!

        // 1. Top-Left: 작은 숫자 + 바로 아래 작은 문양 기호
        var topLeftStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };

        var smallRankText = new TextBlock
        {
            Text = card.RankDisplay,
            FontSize = width > 50 ? 15 : 12,
            FontWeight = FontWeights.ExtraBold,
            Foreground = textBrush,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var smallSuitText = new TextBlock
        {
            Text = card.SuitSymbol,
            FontSize = width > 50 ? 13 : 10,
            FontWeight = FontWeights.Bold,
            Foreground = textBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, -2, 0, 0)
        };

        topLeftStack.Children.Add(smallRankText);
        topLeftStack.Children.Add(smallSuitText);
        grid.Children.Add(topLeftStack);

        // 2. Bottom-Right: 비교적 크게 표시되는 우측 하단 숫자 (실제 게임 화면과 1:1 일치)
        var largeRankText = new TextBlock
        {
            Text = card.RankDisplay,
            FontSize = width > 50 ? 32 : 24,
            FontWeight = FontWeights.ExtraBold,
            Foreground = textBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, width > 50 ? 2 : 1, width > 50 ? -2 : -2)
        };

        grid.Children.Add(largeRankText);
        border.Child = grid;

        return border;
    }

    private Border CreateEmptyCardSlot(double width, double height)
    {
        var border = new Border
        {
            Width = width,
            Height = height,
            Background = new SolidColorBrush(Color.FromRgb(26, 34, 48)),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(3, 0, 3, 0),
            BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
            BorderThickness = new Thickness(1)
        };

        var text = new TextBlock
        {
            Text = "+",
            FontSize = 16,
            Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        border.Child = text;
        return border;
    }

    private void ChangeHeroCards_Click(object sender, RoutedEventArgs e)
    {
        var picker = new CardPickerWindow(_currentHeroCards, 2, selected =>
        {
            if (selected.Count >= 2)
            {
                _currentHeroCards = selected.Take(2).ToList();
                ManualCardsCheck.IsChecked = true;
                ResetObservedState();
                HeroCardStatusText.Text = $"내 카드 직접 지정: {string.Join(" ", _currentHeroCards.Select(c => c.DisplayText))}";
                HeroCardStatusText.Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250));
                RenderCards();
                RunAnalysis();
            }
        }, _currentBoardCards);
        picker.Owner = this;
        picker.ShowDialog();
    }

    private void ChangeBoardCards_Click(object sender, RoutedEventArgs e)
    {
        var picker = new CardPickerWindow(_currentBoardCards, 5, selected =>
        {
            _currentBoardCards = selected;
            ManualCardsCheck.IsChecked = true;
            ResetObservedState();
            RenderCards();
            RunAnalysis();
        }, _currentHeroCards);
        picker.Owner = this;
        picker.ShowDialog();
    }

    private void Platform_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || PlatformComboBox == null) return;

        if (PlatformComboBox.SelectedIndex == 0)
        {
            _profileManager.CurrentProfile = ProfileManager.GetNetmarblePreset();
        }
        else if (PlatformComboBox.SelectedIndex == 1)
        {
            _profileManager.CurrentProfile = ProfileManager.GetWinjoyPreset();
        }
        else
        {
            _profileManager.CurrentProfile = ProfileManager.GetCustomPreset();
        }

        _applyingInputs = true;
        if (BigBlindDisplayCheck.IsChecked != _profileManager.CurrentProfile.AmountsDisplayedInBigBlinds) ClearAmountInputs();
        BigBlindDisplayCheck.IsChecked = _profileManager.CurrentProfile.AmountsDisplayedInBigBlinds;
        _applyingInputs = false;
        ResetObservedState();
        InitTurnDetector();
        RefreshInspectors();
    }

    private void AutoDetect_Changed(object sender, RoutedEventArgs e)
    {
        if (_turnDetector == null) return;
        if (AutoDetectCheck.IsChecked == true)
        {
            _turnDetector.StartMonitoring();
        }
        else
        {
            _turnDetector.StopMonitoring();
            OnTurnEnded();
        }
    }

    private void ManualCapture_Click(object sender, RoutedEventArgs e)
    {
        _manualSession = true;
        if (ManualCardsCheck.IsChecked == true && ManualContextCheck.IsChecked == true) RunAnalysis();
        else _ = CaptureAndAnalyzeAsync(true);
    }

    private void Calibration_Click(object sender, RoutedEventArgs e)
    {
        bool periodic = _periodicTimer.IsEnabled;
        bool monitoring = _turnDetector?.IsMonitoring == true;
        _periodicTimer.Stop();
        _turnDetector?.StopMonitoring();
        ResetObservedState();
        try
        {
            var calib = new CalibrationWindow(_profileManager.CurrentProfile, updated =>
            {
                var previous = _profileManager.CurrentProfile;
                _profileManager.CurrentProfile = updated;
                if (!_profileManager.SaveProfile())
                {
                    _profileManager.CurrentProfile = previous;
                    throw new InvalidOperationException(_profileManager.LastError);
                }
                ResetObservedState();
                InitTurnDetector();
                return true;
            });
            calib.SetCaptureTarget(_turnDetector?.TargetHwnd ?? IntPtr.Zero);
            calib.Owner = this;
            calib.ShowDialog();
        }
        finally
        {
            if (periodic) _periodicTimer.Start();
            if (monitoring) _turnDetector?.StartMonitoring();
            RefreshInspectors();
        }
    }

    private void PotSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _closing || _applyingInputs || ManualContextCheck == null) return;
        _applyingInputs = true;
        ManualContextCheck.IsChecked = true;
        _applyingInputs = false;
        _requestVersion++;
        _inputDebounce.Stop();
        _inputDebounce.Start();
    }

    private void DragWindow()
    {
        try
        {
            var helper = new WindowInteropHelper(this);
            ReleaseCapture();
            SendMessage(helper.Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
        }
        catch
        {
            try { DragMove(); } catch { }
        }
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragWindow();
        }
    }

    private void Window_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragWindow();
        }
    }

    private void Topmost_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        TopmostBtn.Foreground = Topmost ? (Brush)new BrushConverter().ConvertFromString("#38BDF8")! : Brushes.Gray;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        CancelAnalysis();
        _windowPicker?.Close();
        _requestVersion++;
        _inputDebounce.Stop();
        _freshnessTimer.Stop();
        _periodicTimer.Stop();
        _turnDetector?.Dispose();
        CloseAgentServices();
        _ = Task.Run(async () =>
        {
            await _captureGate.WaitAsync();
            try { _contextRecognition.Dispose(); } finally { _captureGate.Release(); }
        });
    }

    private static bool IsAutoStartEnabled()
    {
        return new WindowsStartupService().IsEnabled(out _);
    }

    private static bool SetAutoStart(bool enable)
    {
        string executable = System.IO.Path.Combine(AppContext.BaseDirectory, "PokerAssistant.exe");
        bool success = new WindowsStartupService().SetEnabled(enable, executable, out string error);
        if (!success) MessageBox.Show(error, "자동 실행 설정", MessageBoxButton.OK, MessageBoxImage.Warning);
        return success;
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (SetAutoStart(AutoStartCheck.IsChecked == true)) return;
        AutoStartCheck.Checked -= AutoStart_Changed;
        AutoStartCheck.Unchecked -= AutoStart_Changed;
        try { AutoStartCheck.IsChecked = IsAutoStartEnabled(); }
        finally
        {
            AutoStartCheck.Checked += AutoStart_Changed;
            AutoStartCheck.Unchecked += AutoStart_Changed;
        }
    }
}
