using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PokerAssistant.Config;
using PokerAssistant.Vision;

namespace PokerAssistant.UI;

public partial class RegionSelectorOverlay : Window
{
    private readonly string _targetRegionName;
    private readonly IntPtr _targetHwnd;
    private readonly Action<RectF> _onRegionSelected;
    private readonly Rect _captureBounds;

    private Point _startPoint;
    private bool _isDragging = false;

    public RegionSelectorOverlay(string targetRegionName, IntPtr targetHwnd, Color boxColor, Action<RectF> onRegionSelected)
    {
        InitializeComponent();
        _targetRegionName = targetRegionName;
        _targetHwnd = targetHwnd;
        _onRegionSelected = onRegionSelected;
        _captureBounds = GetTargetBounds();
        if (_captureBounds.IsEmpty) throw new InvalidOperationException("대상 창의 경계를 읽지 못했습니다. 게임 창을 다시 지정하세요.");

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        SourceInitialized += (_, _) => CoverVirtualDesktop();
        Loaded += (_, _) =>
        {
            CoverVirtualDesktop();
            // 안내문도 대상 게임이 있는 화면에 놓습니다. 바탕화면 대상은 주 모니터에 표시합니다.
            var origin = _targetHwnd == IntPtr.Zero ? new Point(24, 24) : new Point(_captureBounds.Left + 24, _captureBounds.Top + 24);
            var local = OverlayCanvas.PointFromScreen(origin);
            Canvas.SetLeft(InstructionPanel, local.X);
            Canvas.SetTop(InstructionPanel, local.Y);
            Focus();
        };

        InstructionTitle.Text = $"🎯 [{_targetRegionName}]을 마우스로 드래그하여 지정하세요";
        InstructionTitle.Foreground = new SolidColorBrush(boxColor);
        SelectionBox.Stroke = new SolidColorBrush(boxColor);
        SelectionBox.Fill = new SolidColorBrush(Color.FromArgb(50, boxColor.R, boxColor.G, boxColor.B));
    }

    private void Window_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            _isDragging = true;
            _startPoint = e.GetPosition(OverlayCanvas);

            Canvas.SetLeft(SelectionBox, _startPoint.X);
            Canvas.SetTop(SelectionBox, _startPoint.Y);
            SelectionBox.Width = 0;
            SelectionBox.Height = 0;
            SelectionBox.Visibility = Visibility.Visible;
            CaptureMouse();
        }
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isDragging)
        {
            Point currentPoint = e.GetPosition(OverlayCanvas);

            double left = Math.Min(_startPoint.X, currentPoint.X);
            double top = Math.Min(_startPoint.Y, currentPoint.Y);
            double width = Math.Abs(currentPoint.X - _startPoint.X);
            double height = Math.Abs(currentPoint.Y - _startPoint.Y);

            Canvas.SetLeft(SelectionBox, left);
            Canvas.SetTop(SelectionBox, top);
            SelectionBox.Width = width;
            SelectionBox.Height = height;
        }
    }

    private void Window_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging)
        {
            _isDragging = false;
            ReleaseMouseCapture();

            Point endPoint = e.GetPosition(OverlayCanvas);
            double selLeft = Math.Min(_startPoint.X, endPoint.X);
            double selTop = Math.Min(_startPoint.Y, endPoint.Y);
            double selWidth = Math.Abs(endPoint.X - _startPoint.X);
            double selHeight = Math.Abs(endPoint.Y - _startPoint.Y);

            if (selWidth < 10 || selHeight < 10)
            {
                SelectionBox.Visibility = Visibility.Collapsed;
                return;
            }

            // Convert WPF coordinates to physical screen pixels for 100% DPI accuracy
            Point p1 = OverlayCanvas.PointToScreen(new Point(selLeft, selTop));
            Point p2 = OverlayCanvas.PointToScreen(new Point(selLeft + selWidth, selTop + selHeight));
            double physLeft = Math.Min(p1.X, p2.X);
            double physTop = Math.Min(p1.Y, p2.Y);
            double physWidth = Math.Abs(p2.X - p1.X);
            double physHeight = Math.Abs(p2.Y - p1.Y);

            Rect target = GetTargetBounds();
            if (target != _captureBounds)
            {
                SelectionBox.Visibility = Visibility.Collapsed;
                InstructionTitle.Text = "대상 창의 위치·크기가 바뀌었습니다. ESC로 닫고 영역 지정을 다시 시작하세요.";
                return;
            }
            if (!RegionGeometry.TryNormalize(new Rect(physLeft, physTop, physWidth, physHeight), target, out var relativeRect))
            {
                SelectionBox.Visibility = Visibility.Collapsed;
                InstructionTitle.Text = "대상 창 안에 10픽셀 이상의 영역을 지정하세요.";
                return;
            }
            try
            {
                _onRegionSelected(relativeRect);
                Close();
            }
            catch (Exception ex)
            {
                SelectionBox.Visibility = Visibility.Collapsed;
                InstructionTitle.Text = $"영역을 저장하지 못했습니다: {ex.Message}";
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    private void CoverVirtualDesktop()
    {
        var bounds = ScreenCaptureService.GetDesktopBounds();
        SetWindowPos(new WindowInteropHelper(this).Handle, new IntPtr(-1), bounds.Left, bounds.Top, bounds.Width, bounds.Height, 0x0010 | 0x0040);
    }

    private Rect GetTargetBounds()
    {
        var bounds = ScreenCaptureService.GetDesktopBounds();
        if (_targetHwnd != IntPtr.Zero && !ScreenCaptureService.GetWindowBounds(_targetHwnd, out bounds)) return Rect.Empty;
        return bounds.Width > 0 && bounds.Height > 0 ? new Rect(bounds.Left, bounds.Top, bounds.Width, bounds.Height) : Rect.Empty;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
    }
}
