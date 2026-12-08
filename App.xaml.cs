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
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        IsSmokeTest = e.Args.Contains("--smoke-ui") || e.Args.Contains("--smoke-picker");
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
                ["window-gesture"] = Tests.WindowPickerGestureTests.RunAllTests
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

        if (e.Args.Contains("--smoke-ui"))
        {
            base.OnStartup(e);
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    if (string.IsNullOrWhiteSpace(window.CandidateActionsText.Text))
                        throw new InvalidOperationException("수동 상태에서 후보 EV 결과가 표시되지 않았습니다.");
                    window.UpdateLayout();
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth,
                        (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(window);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var stream = System.IO.File.Create(System.IO.Path.Combine(AppContext.BaseDirectory, "ui_smoke.png"));
                    encoder.Save(stream);
                    window.MainScrollViewer.ScrollToBottom();
                    window.UpdateLayout();
                    var bottom = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth,
                        (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bottom.Render(window);
                    var bottomEncoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    bottomEncoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bottom));
                    using var bottomStream = System.IO.File.Create(System.IO.Path.Combine(AppContext.BaseDirectory, "ui_smoke_bottom.png"));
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

