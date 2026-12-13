using System.Drawing;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using PokerAssistant.Config;

namespace PokerAssistant.Vision;

public static class SeatVisualRecognition
{
    private static readonly Mat EmptyArrow = CreateArrow();

    /// <summary>빈 좌석의 아래 화살표만 false로 확정합니다. 일반 아바타는 추가 OCR 근거를 기다립니다.</summary>
    public static (bool? Seated, double Confidence) ReadPresence(Bitmap frame, OcrRegionConfig region)
    {
        if (!region.Enabled || !ProfileManager.IsValidRegion(region.Bounds)) return (null, 0);
        using var crop = ScreenCaptureService.CropRegion(frame, region.Bounds.X, region.Bounds.Y, region.Bounds.Width, region.Bounds.Height);
        using var mask = new Mat(crop.Height, crop.Width, MatType.CV_8UC1, Scalar.All(0));
        for (int y = 0; y < crop.Height; y++)
            for (int x = 0; x < crop.Width; x++)
            {
                var color = crop.GetPixel(x, y);
                int high = Math.Max(color.R, Math.Max(color.G, color.B)), low = Math.Min(color.R, Math.Min(color.G, color.B));
                if (high - low < 28 && high is >= 70 and <= 220) mask.Set(y, x, (byte)255);
            }
        Cv2.FindContours(mask, out OpenCvSharp.Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            var bounds = Cv2.BoundingRect(contour);
            if (bounds.Width < 10 || bounds.Height < 12 || bounds.Width > crop.Width * .6 || bounds.Height > crop.Height * .65 ||
                (double)bounds.Width / bounds.Height is < .60 or > 1.25) continue;
            using var glyph = new Mat(mask, bounds); using var normalized = DealerButtonDetector.Normalize(glyph);
            double score = DealerButtonDetector.Score(normalized, new[] { EmptyArrow });
            if (score < .82) continue;
            int dark = 0, samples = 0;
            int padding = Math.Max(4, bounds.Width / 3);
            for (int y = Math.Max(0, bounds.Top - padding); y < Math.Min(crop.Height, bounds.Bottom + padding); y++)
                for (int x = Math.Max(0, bounds.Left - padding); x < Math.Min(crop.Width, bounds.Right + padding); x++)
                {
                    if (bounds.Contains(x, y)) continue;
                    var color = crop.GetPixel(x, y); samples++;
                    if (Math.Max(color.R, Math.Max(color.G, color.B)) < 65) dark++;
                }
            if (samples > 0 && (double)dark / samples >= .72) return (false, score);
        }
        return (null, 0);
    }

    /// <summary>명시적 카드 사각형이 있을 때만 참여 근거를 반환합니다. 카드 부재는 폴드 증거가 아닙니다.</summary>
    public static (bool HasCards, double Confidence) ReadCards(Bitmap frame, OcrRegionConfig region)
    {
        if (!region.Enabled || !ProfileManager.IsValidRegion(region.Bounds)) return (false, 0);
        using var crop = ScreenCaptureService.CropRegion(frame, region.Bounds.X, region.Bounds.Y, region.Bounds.Width, region.Bounds.Height);
        using var source = BitmapConverter.ToMat(crop); using var gray = new Mat(); using var edges = new Mat();
        Cv2.CvtColor(source, gray, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        Cv2.Canny(gray, edges, 45, 120);
        Cv2.FindContours(edges, out OpenCvSharp.Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            var bounds = Cv2.BoundingRect(contour);
            double aspect = (double)bounds.Width / bounds.Height;
            if (bounds.Width < 10 || bounds.Height < 14 || aspect is < .40 or > 1.20 ||
                bounds.Height < crop.Height * .28) continue;
            double area = Cv2.ContourArea(contour), perimeter = Cv2.ArcLength(contour, true);
            var polygon = Cv2.ApproxPolyDP(contour, perimeter * .025, true);
            if (polygon.Length != 4 || area < bounds.Width * bounds.Height * .65 || !Cv2.IsContourConvex(polygon)) continue;
            return (true, .85);
        }
        using var bgr = new Mat(); using var hsv = new Mat();
        if (source.Channels() == 4) Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR); else source.CopyTo(bgr);
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        foreach (int surfaceKind in new[] { 4, 0, 1, 2, 3 })
        {
            using var mask = new Mat();
            // 초록/파랑/빨강 카드 면을 보라색 테이블과 분리합니다.
            var low = surfaceKind switch { 4 => new Scalar(90, 15, 85), 0 => new Scalar(0, 0, 70), 1 => new Scalar(35, 100, 85), 2 => new Scalar(88, 100, 85), _ => new Scalar(0, 100, 85) };
            var high = surfaceKind switch { 4 => new Scalar(130, 100, 235), 0 => new Scalar(180, 100, 255), 1 => new Scalar(87, 255, 255), 2 => new Scalar(125, 255, 255), _ => new Scalar(15, 255, 255) };
            Cv2.InRange(hsv, low, high, mask);
            Cv2.FindContours(mask, out OpenCvSharp.Point[][] surfaces, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var surface in surfaces)
            {
                var bounds = Cv2.BoundingRect(surface);
                if (bounds.Width < 16 || bounds.Height < 22 || bounds.Height < crop.Height * .20 ||
                    surfaceKind != 4 && (bounds.Left == 0 || bounds.Top == 0 || bounds.Right >= crop.Width || bounds.Bottom >= crop.Height)) continue;
                var rectangle = Cv2.MinAreaRect(surface);
                double width = rectangle.Size.Width, height = rectangle.Size.Height;
                if (width > height) (width, height) = (height, width);
                if (width / Math.Max(1, height) is < .40 or > .90 || width * height < 150) continue;
                var polygon = Cv2.ApproxPolyDP(surface, Cv2.ArcLength(surface, true) * .025, true);
                if (polygon.Length is < 4 or > 8 || Cv2.ContourArea(surface) / Math.Max(1, width * height) < (surfaceKind == 4 ? .68 : .82)) continue;
                return (true, .85);
            }
        }
        return (false, 0);
    }

    internal static Bitmap? CropActionBubble(Bitmap crop)
    {
        using var mask = new Mat(crop.Height, crop.Width, MatType.CV_8UC1, Scalar.All(0));
        for (int y = 0; y < crop.Height; y++)
            for (int x = 0; x < crop.Width; x++)
            {
                var color = crop.GetPixel(x, y);
                int high = Math.Max(color.R, Math.Max(color.G, color.B)), low = Math.Min(color.R, Math.Min(color.G, color.B));
                double brightness = color.R * .299 + color.G * .587 + color.B * .114;
                if (high - low < 45 && brightness > 75 || high - low >= 75 && brightness > 95) mask.Set(y, x, (byte)255);
            }
        Cv2.FindContours(mask, out OpenCvSharp.Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        OpenCvSharp.Rect? best = null; double bestArea = 0;
        foreach (var contour in contours)
        {
            var bounds = Cv2.BoundingRect(contour);
            double aspect = (double)bounds.Width / bounds.Height, area = Cv2.ContourArea(contour);
            if (bounds.Width < 24 || bounds.Height < 9 || aspect is < 1.7 or > 5.5 ||
                area < bounds.Width * bounds.Height * .60 || area <= bestArea) continue;
            best = bounds; bestArea = area;
        }
        if (!best.HasValue) return null;
        var chosen = best.Value;
        int left = Math.Max(0, chosen.Left - 2), top = Math.Max(0, chosen.Top - 2);
        int right = Math.Min(crop.Width, chosen.Right + 2), bottom = Math.Min(crop.Height, chosen.Bottom + 2);
        return crop.Clone(new Rectangle(left, top, right - left, bottom - top), System.Drawing.Imaging.PixelFormat.Format24bppRgb);
    }

    private static Mat CreateArrow()
    {
        using var arrow = new Mat(36, 36, MatType.CV_8UC1, Scalar.All(0));
        Cv2.FillPoly(arrow, new[] { new[] { new OpenCvSharp.Point(12, 2), new(23, 2), new(23, 17), new(33, 17), new(18, 33), new(3, 17), new(12, 17) } }, Scalar.All(255));
        return DealerButtonDetector.Normalize(arrow);
    }
}
