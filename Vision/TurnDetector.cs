using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;
using System.Threading.Tasks;
using PokerAssistant.Config;

namespace PokerAssistant.Vision;

public class TurnDetector : IDisposable
{
    private readonly GameProfile _profile;
    private CancellationTokenSource? _cts;
    private volatile bool _isMyTurn = false;
    private IntPtr _targetHwnd = IntPtr.Zero;

    private volatile bool _explicitTarget;
    private int _targetVersion;
    private readonly object _activityLock = new();
    private readonly MotionTracker _gaugeMotion = new();
    private readonly MotionTracker _buttonMotion = new();
    private DateTime _lastMotion = DateTime.MinValue;
    private int _positiveSamples, _negativeSamples;
    private bool _activityActive;

    public event Action<Bitmap>? TurnStarted;
    public event Action? TurnEnded;
    public event Action<string>? StatusMessageUpdated;
    public event Action<Bitmap?, double, double, bool>? TurnSampleUpdated;

    public double Threshold { get; set; } = 0.03; // Default 3.0% sensitivity
    public bool IsMonitoring => _cts != null && !_cts.IsCancellationRequested;
    public bool IsMyTurn => _isMyTurn;
    public IntPtr TargetHwnd => _targetHwnd;
    public bool HasExplicitTarget => _explicitTarget;
    public string LastCaptureDiagnostic { get; private set; } = "아직 화면을 캡처하지 않았습니다.";

    public TurnDetector(GameProfile profile)
    {
        _profile = profile;
    }

    public void SetTargetWindow(IntPtr hWnd)
    {
        _targetHwnd = hWnd;
        _explicitTarget = true;
        Interlocked.Increment(ref _targetVersion);
        _isMyTurn = false;
        ResetActivity();
    }

    public void StartMonitoring()
    {
        if (IsMonitoring) return;

        var cancellation = new CancellationTokenSource();
        _cts = cancellation;
        var token = cancellation.Token;

        _ = Task.Run(async () =>
        {
            StatusMessageUpdated?.Invoke("자동 턴 모니터링 활성화됨 (게이지/타이머 감시 중)");

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(140, token);
                    CheckTurnState(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    StatusMessageUpdated?.Invoke($"모니터링 알림: {ex.Message}");
                }
            }
        }, token).ContinueWith(_ => cancellation.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public void StopMonitoring()
    {
        var cancellation = _cts;
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        _cts = null;
        _isMyTurn = false;
        ResetActivity();
        StatusMessageUpdated?.Invoke("모니터링 중지됨");
    }

    public void ForceTrigger()
    {
        Bitmap? frame = CaptureCurrentTarget();
        if (frame != null)
        {
            _isMyTurn = true;
            if (TurnStarted is { } started) started(frame);
            else frame.Dispose();
        }
    }

    public Bitmap? CaptureCurrentTarget() => CaptureCurrentTarget(out _);

    public Bitmap? CaptureCurrentTarget(out string diagnostic)
    {
        Bitmap? frame;
        if (_explicitTarget)
        {
            frame = _targetHwnd != IntPtr.Zero ? ScreenCaptureService.CaptureWindow(_targetHwnd, out diagnostic) : CaptureDesktop(out diagnostic);
        }
        else if (_targetHwnd != IntPtr.Zero) frame = ScreenCaptureService.CaptureWindow(_targetHwnd, out diagnostic);
        else if (!string.IsNullOrEmpty(_profile.TargetWindowKeyword))
        {
            var windows = ScreenCaptureService.FindWindows(_profile.TargetWindowKeyword);
            if (windows.Count > 0)
            {
                _targetHwnd = windows[0].Hwnd;
                frame = ScreenCaptureService.CaptureWindow(_targetHwnd, out diagnostic);
            }
            else { frame = null; diagnostic = "설정한 키워드와 일치하는 게임 창이 없습니다. 창 찍기로 직접 지정하세요."; }
        }
        else frame = CaptureDesktop(out diagnostic);
        LastCaptureDiagnostic = diagnostic;
        return frame;
    }

    private static Bitmap? CaptureDesktop(out string diagnostic)
    {
        var bounds = ScreenCaptureService.GetDesktopBounds();
        return ScreenCaptureService.CaptureDesktopRegion(new Rectangle(bounds.Left, bounds.Top, bounds.Width, bounds.Height), out diagnostic);
    }

    private void CheckTurnState(CancellationToken token)
    {
        int targetVersion = Volatile.Read(ref _targetVersion);
        if (token.IsCancellationRequested) return;
        using var fullBmp = CaptureCurrentTarget();
        if (fullBmp == null || fullBmp.Width < 100 || fullBmp.Height < 100)
        {
            ResetActivity();
            if (_isMyTurn && !token.IsCancellationRequested)
            {
                _isMyTurn = false;
                TurnEnded?.Invoke();
            }
            return;
        }

        // Check Timer Gauge Region
        using var gaugeBmp = ScreenCaptureService.CropRegion(
            fullBmp,
            _profile.TimerGaugeRegion.X,
            _profile.TimerGaugeRegion.Y,
            _profile.TimerGaugeRegion.Width,
            _profile.TimerGaugeRegion.Height
        );

        // Check Action Button Region
        using var buttonsBmp = ScreenCaptureService.CropRegion(
            fullBmp,
            _profile.ActionButtonsRegion.X,
            _profile.ActionButtonsRegion.Y,
            _profile.ActionButtonsRegion.Width,
            _profile.ActionButtonsRegion.Height
        );

        if (token.IsCancellationRequested || targetVersion != Volatile.Read(ref _targetVersion)) return;
        var activity = ObserveActivity(gaugeBmp, buttonsBmp, DateTime.UtcNow);
        double combinedScore = activity.Score;
        bool turnActive = activity.IsActive;

        // Clone small preview for UI display
        Bitmap? previewClone = null;
        try
        {
            previewClone = (Bitmap)gaugeBmp.Clone();
        }
        catch { }

        if (TurnSampleUpdated is { } sampleUpdated) sampleUpdated(previewClone, combinedScore, Threshold, turnActive);
        else previewClone?.Dispose();
        if (token.IsCancellationRequested || targetVersion != Volatile.Read(ref _targetVersion)) return;

        if (turnActive)
        {
            // 두 샘플의 변화가 확인된 진입 시에만 알립니다. 정적인 색으로 반복 트리거하지 않습니다.
            if (!_isMyTurn)
            {
                _isMyTurn = true;

                var captureClone = (Bitmap)fullBmp.Clone();
                StatusMessageUpdated?.Invoke($"내 턴 감지됨! (활동도: {combinedScore:P1}) - 즉시 분석 실행");
                if (TurnStarted is { } started) started(captureClone);
                else captureClone.Dispose();
            }
        }
        else
        {
            if (_isMyTurn)
            {
                _isMyTurn = false;
                StatusMessageUpdated?.Invoke("상대 턴 / 대기 중");
                TurnEnded?.Invoke();
            }
        }
    }

    internal (double Score, bool IsActive) ObserveActivity(Bitmap gauge, Bitmap buttons, DateTime now)
    {
        lock (_activityLock)
        {
            double motion = Math.Max(_gaugeMotion.Measure(gauge), _buttonMotion.Measure(buttons));
            double color = Math.Max(EvaluateColorActivity(gauge), EvaluateColorActivity(buttons));
            double threshold = Math.Clamp(Threshold, 0.001, 1);
            if (motion >= threshold && color >= threshold) _lastMotion = now;
            bool evidence = color >= threshold && now - _lastMotion <= TimeSpan.FromSeconds(1.5);
            if (evidence) { _positiveSamples++; _negativeSamples = 0; }
            else { _negativeSamples++; _positiveSamples = 0; }
            if (_positiveSamples >= 2) _activityActive = true;
            if (_negativeSamples >= 3) _activityActive = false;
            return (evidence ? Math.Min(color, Math.Max(motion, threshold)) : 0, _activityActive);
        }
    }

    private void ResetActivity()
    {
        lock (_activityLock)
        {
            _gaugeMotion.Reset(); _buttonMotion.Reset();
            _lastMotion = DateTime.MinValue;
            _positiveSamples = _negativeSamples = 0;
            _activityActive = false;
        }
    }

    private sealed class MotionTracker
    {
        private byte[]? _previous;
        private int _width, _height;
        public void Reset() { _previous = null; _width = _height = 0; }

        public unsafe double Measure(Bitmap bitmap)
        {
            int width = bitmap.Width, height = bitmap.Height;
            var current = new byte[((width + 1) / 2) * ((height + 1) / 2)];
            bool comparable = _previous != null && _width == width && _height == height;
            var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            int index = 0, changed = 0;
            try
            {
                for (int y = 0; y < height; y += 2)
                {
                    byte* row = (byte*)data.Scan0 + y * data.Stride;
                    for (int x = 0; x < width; x += 2)
                    {
                        byte value = (byte)((row[x * 4 + 2] * 30 + row[x * 4 + 1] * 59 + row[x * 4] * 11) / 100);
                        current[index] = value;
                        if (comparable && Math.Abs(value - _previous![index]) > 20) changed++;
                        index++;
                    }
                }
            }
            finally { bitmap.UnlockBits(data); }
            _previous = current; _width = width; _height = height;
            return comparable && index > 0 ? (double)changed / index : 0;
        }
    }

    private unsafe double EvaluateColorActivity(Bitmap bmp)
    {
        if (bmp.Width == 0 || bmp.Height == 0) return 0;

        BitmapData data = bmp.LockBits(
            new Rectangle(0, 0, bmp.Width, bmp.Height),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb
        );

        int activeCount = 0;
        int sampledTotal = 0;

        try
        {
            byte* scan0 = (byte*)data.Scan0;
            int stride = data.Stride;

            for (int y = 0; y < bmp.Height; y += 2)
            {
                byte* row = scan0 + (y * stride);
                for (int x = 0; x < bmp.Width; x += 2)
                {
                    sampledTotal++;
                    byte b = row[x * 4];
                    byte g = row[x * 4 + 1];
                    byte r = row[x * 4 + 2];

                    int max = Math.Max(r, Math.Max(g, b));
                    int min = Math.Min(r, Math.Min(g, b));
                    int delta = max - min;

                    // Vivid colors (Yellow, Orange, Green, Cyan, Red) typical of action timer & buttons
                    if (max > 100 && delta > 30)
                    {
                        activeCount++;
                    }
                }
            }

            return sampledTotal > 0 ? (double)activeCount / sampledTotal : 0;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    public void Dispose()
    {
        StopMonitoring();
    }
}
