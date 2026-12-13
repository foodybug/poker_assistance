using System.Configuration;
using System.Data;
using System.Windows;

namespace PokerAssistant;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    public static bool IsSmokeTest { get; private set; }
    public static bool IsCardAnalysisSmokeTest { get; private set; }
    public static bool IsPlayerTrackingSmokeTest { get; private set; }
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        IsCardAnalysisSmokeTest = e.Args.Contains("--smoke-card-analysis");
        IsPlayerTrackingSmokeTest = e.Args.Contains("--smoke-players");
        IsSmokeTest = e.Args.Contains("--smoke-ui") || e.Args.Contains("--smoke-picker") || IsCardAnalysisSmokeTest || IsPlayerTrackingSmokeTest;
        string logPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "startup.log");
        void Log(string msg)
        {
            try { System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {msg}\r\n"); } catch { }
        }

        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            Log($"[FATAL] AppDomain UnhandledException: {args.ExceptionObject}");
            MessageBox.Show($"오류가 발생하여 프로그램을 시작할 수 없습니다:\r\n{args.ExceptionObject}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
        };

        DispatcherUnhandledException += (s, args) =>
        {
            Log($"[ERROR] DispatcherUnhandledException: {args.Exception}");
            if (IsSmokeTest || e.Args.Contains("--test"))
            {
                Console.Error.WriteLine(args.Exception);
                args.Handled = true;
                Shutdown(1);
                return;
            }
            MessageBox.Show($"UI 스레드 오류가 발생했습니다:\r\n{args.Exception.Message}\r\n{args.Exception.StackTrace}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        Log("App.OnStartup started");

        if (e.Args.FirstOrDefault() == "--export-player-profile")
        {
            bool valid = e.Args.Length == 2 || e.Args.Length == 3 && e.Args[2] == "--overwrite-seat-regions";
            Environment.Exit(valid ? Vision.RecognitionDiagnostics.ExportPlayerProfile(e.Args[1],
                overwriteSeatRegions: e.Args.Length == 3) : 1);
            return;
        }

        if (e.Args.FirstOrDefault() == "--diagnose-image")
        {
            Environment.Exit(Vision.RecognitionDiagnostics.Run(e.Args));
            return;
        }

        if (e.Args.Length > 0 && e.Args[0] == "--test")
        {
            Log("Running verification tests...");
            string group = e.Args.ElementAtOrDefault(1) ?? "all";
            var suites = new Dictionary<string, Func<int>>
            {
                ["legacy"] = Tests.VerificationTest.RunAllTests,
                ["engine"] = Tests.EngineRegressionTests.RunAllTests,
                ["vision"] = Tests.VisionRegressionTests.RunAllTests,
                ["context"] = Tests.TableContextRegressionTests.RunAllTests,
                ["ui"] = Tests.UiRegressionTests.RunAllTests,
                ["recording"] = Tests.PlayRecordingTests.RunAllTests,
                ["learning"] = Tests.ImitationLearningTests.RunAllTests,
                ["agent"] = Tests.AgentExecutionTests.RunAllTests,
                ["agent-integration"] = Tests.AgentIntegrationTests.RunAllTests,
                ["agent-audit"] = Tests.AgentAuditTests.RunAllTests,
                ["window-selection"] = Tests.WindowSelectionTests.RunAllTests,
                ["window-gesture"] = Tests.WindowPickerGestureTests.RunAllTests,
                ["configuration"] = Tests.ConfigurationRegressionTests.RunAllTests,
                ["recognition-pipeline"] = Tests.RecognitionPipelineTests.RunAllTests,
                ["wpl-cards"] = Tests.WplCardRegressionTests.RunAllTests,
                ["wpl-amounts"] = Tests.WplAmountRegressionTests.RunAllTests,
                ["card-analysis"] = Tests.CardAnalysisTests.RunAllTests,
                ["wpl-flop"] = Tests.WplFlopRegressionTests.RunAllTests,
                ["wpl-turn"] = Tests.WplTurnRecognitionTests.RunAllTests,
                ["player-tracking"] = Tests.PlayerTrackingTests.RunAllTests,
                ["player-recognition"] = Tests.PlayerRecognitionTests.RunAllTests
            };
            int result = 0;
            if (group != "all" && !suites.ContainsKey(group)) result = 1;
            foreach (var suite in suites.Where(s => group == "all" || s.Key == group))
            {
                Console.WriteLine($"\n--- {suite.Key} ---");
                try { result += suite.Value(); }
                catch (Exception ex) { Console.Error.WriteLine($"[FAIL] {suite.Key}: {ex}"); result++; }
            }
            Console.WriteLine($"=== Test run {(result == 0 ? "PASS" : "FAIL")} ({result} suite/assertion failures) ===");
            Log($"Tests completed with exit code: {result}");
            Environment.Exit(result);
            return;
        }

        if (e.Args.Contains("--smoke-picker"))
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int result = Tests.WindowPickerUiTests.RunAllTests();
            Shutdown(result);
            return;
        }

        if (e.Args.Contains("--smoke-ui") || IsCardAnalysisSmokeTest || IsPlayerTrackingSmokeTest)
        {
            base.OnStartup(e);
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            DateTime smokeStarted = DateTime.UtcNow;
            bool cardSmokeMotionEnded = false;
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(IsCardAnalysisSmokeTest || IsPlayerTrackingSmokeTest ? .25 : 2) };
            timer.Tick += (_, _) =>
            {
                if (IsCardAnalysisSmokeTest && string.IsNullOrWhiteSpace(window.CardAnalysisDetailsText.Text) &&
                    DateTime.UtcNow - smokeStarted < TimeSpan.FromSeconds(8)) return;
                if (IsCardAnalysisSmokeTest && !cardSmokeMotionEnded &&
                    !string.IsNullOrWhiteSpace(window.CardAnalysisDetailsText.Text))
                {
                    cardSmokeMotionEnded = true;
                    window.OnTurnEnded();
                    return;
                }
                timer.Stop();
                try
                {
                    if (IsPlayerTrackingSmokeTest)
                    {
                        var rows = window.PlayersGrid.Items.Cast<MainWindow.PlayerRow>().ToArray();
                        if (rows.Length != 6 || !rows.Any(row => row.SeatIndex == 2 && row.Position == "BTN" && row.Action == "폴드") ||
                            !rows.Any(row => row.SeatIndex == 0 && row.State == "빈자리") ||
                            !window.PlayerActionHistoryText.Text.Contains("BTN"))
                            throw new InvalidOperationException("내 카드 없이 플레이어 포지션·행동 이력이 표시되지 않았습니다.");
                    }
                    else if (IsCardAnalysisSmokeTest)
                    {
                        if (!window.ActionTypeText.Text.Contains("카드 분석 완료") ||
                            !new[] { "1명 가정", "2명 가정", "5명 가정" }.All(window.CardAnalysisDetailsText.Text.Contains) ||
                            !window.AnalysisRequirementsText.Text.Contains("상대 수") ||
                            !string.IsNullOrWhiteSpace(window.CandidateActionsText.Text))
                            throw new InvalidOperationException("컨텍스트·내 턴 미확정 상태에서 카드 분석/인원별 가정이 표시되지 않았습니다.");
                    }
                    else if (string.IsNullOrWhiteSpace(window.CandidateActionsText.Text))
                        throw new InvalidOperationException("수동 상태에서 후보 EV 결과가 표시되지 않았습니다.");
                    window.UpdateLayout();
                    if (IsPlayerTrackingSmokeTest)
                    {
                        window.PlayerRecognitionPanel.BringIntoView();
                        window.UpdateLayout();
                    }
                    if (IsCardAnalysisSmokeTest)
                    {
                        var badgePosition = window.ActionBadgeBorder.TranslatePoint(new Point(0, 0), window.MainScrollViewer);
                        window.MainScrollViewer.ScrollToVerticalOffset(window.MainScrollViewer.VerticalOffset + badgePosition.Y - 150);
                        window.UpdateLayout();
                    }
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth,
                        (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(window);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    string smokeName = IsPlayerTrackingSmokeTest ? "ui_smoke_players" : IsCardAnalysisSmokeTest ? "ui_smoke_cards" : "ui_smoke";
                    using var stream = System.IO.File.Create(System.IO.Path.Combine(AppContext.BaseDirectory, smokeName + ".png"));
                    encoder.Save(stream);
                    window.MainScrollViewer.ScrollToBottom();
                    window.UpdateLayout();
                    var bottom = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth,
                        (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bottom.Render(window);
                    var bottomEncoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    bottomEncoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bottom));
                    using var bottomStream = System.IO.File.Create(System.IO.Path.Combine(AppContext.BaseDirectory, smokeName + "_bottom.png"));
                    bottomEncoder.Save(bottomStream);
                    Console.WriteLine("[PASS] WPF UI rendered (synthetic manual state)");
                    Shutdown(0);
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
            };
            timer.Start();
            return;
        }

        Exit += (s, args) =>
        {
            Log($"App.Exit event fired with code: {args.ApplicationExitCode}");
        };

        base.OnStartup(e);
        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
        Log("base.OnStartup completed");
    }
}

