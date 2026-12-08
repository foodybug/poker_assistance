using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PokerAssistant.Config;
using PokerAssistant.Vision;

namespace PokerAssistant.UI;

public partial class RegionSelectorOverlay : Window
{
    private readonly string _targetRegionName;
    private readonly IntPtr _targetHwnd;
    private readonly Action<RectF> _onRegionSelected;

    private Point _startPoint;
    private bool _isDragging = false;

    public RegionSelectorOverlay(string targetRegionName, IntPtr targetHwnd, Color boxColor, Action<RectF> onRegionSelected)
    {
        InitializeComponent();
        _targetRegionName = targetRegionName;
        _targetHwnd = targetHwnd;
        _onRegionSelected = onRegionSelected;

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
            Point p1 = PointToScreen(new Point(selLeft, selTop));
            Point p2 = PointToScreen(new Point(selLeft + selWidth, selTop + selHeight));
            double physLeft = Math.Min(p1.X, p2.X);
            double physTop = Math.Min(p1.Y, p2.Y);
            double physWidth = Math.Abs(p2.X - p1.X);
            double physHeight = Math.Abs(p2.Y - p1.Y);

            Rect target;
            if (_targetHwnd != IntPtr.Zero)
            {
                if (!ScreenCaptureService.GetWindowBounds(_targetHwnd, out var bounds)) return;
                target = new Rect(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
            }
            else
            {
                target = new Rect(0, 0, GetSystemMetrics(0), GetSystemMetrics(1));
            }
            if (!RegionGeometry.TryNormalize(new Rect(physLeft, physTop, physWidth, physHeight), target, out var relativeRect))
            {
                SelectionBox.Visibility = Visibility.Collapsed;
                InstructionTitle.Text = "대상 창 안에 10픽셀 이상의 영역을 지정하세요.";
                return;
            }
            _onRegionSelected?.Invoke(relativeRect);
            Close();
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
    }
}
