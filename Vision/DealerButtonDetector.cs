using System.Drawing;
using System.Drawing.Imaging;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using PokerAssistant.Config;
using CvPoint = OpenCvSharp.Point;
using CvRect = OpenCvSharp.Rect;

namespace PokerAssistant.Vision;

public record DealerButtonObservation(int? SeatIndex, double Confidence, string Diagnostic);

/// <summary>작은 흰 원 안의 D를 확인하고 가장 가까운 좌석에 연결합니다.</summary>
public static class DealerButtonDetector
{
    private static readonly IReadOnlyDictionary<char, List<Mat>> Templates = BuildTemplates();

    public static DealerButtonObservation Detect(Bitmap frame, IReadOnlyList<SeatRegionConfig> seats)
    {
        if (seats.Count == 0) return new(null, 0, "좌석 영역 미설정");
        using var source = BitmapConverter.ToMat(frame);
        using var bgr = new Mat();
        if (source.Channels() == 4) Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR); else source.CopyTo(bgr);
        using var hsv = new Mat(); using var white = new Mat(); using var gray = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.InRange(hsv, new Scalar(0, 0, 180), new Scalar(180, 75, 255), white);
        Cv2.FindContours(white, out CvPoint[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var candidates = new List<(int Seat, double Confidence)>();
        // 작은 BB 단위 글자의 둥근 구멍은 실제 흰 딜러 원보다 훨씬 작습니다.
        int minimum = Math.Max(7, (int)(frame.Width * .023));
        int maximum = Math.Max(minimum + 4, (int)(frame.Width * .055));
        foreach (var contour in contours)
        {
            var bounds = Cv2.BoundingRect(contour);
            if (bounds.Width < minimum || bounds.Height < minimum || bounds.Width > maximum || bounds.Height > maximum ||
                bounds.X < frame.Width * .08 || bounds.Right > frame.Width * .92 ||
                bounds.Y < frame.Height * .12 || bounds.Bottom > frame.Height * .80) continue;
            double aspect = (double)bounds.Width / bounds.Height;
            double area = Cv2.ContourArea(contour), perimeter = Cv2.ArcLength(contour, true);
            double circularity = perimeter == 0 ? 0 : 4 * Math.PI * area / (perimeter * perimeter);
            if (aspect is < .72 or > 1.35 || circularity < .65) continue;
            using var whiteRegion = new Mat(white, bounds);
            if (Cv2.CountNonZero(whiteRegion) < bounds.Width * bounds.Height * .43) continue;
            using var dark = new Mat(bounds.Height, bounds.Width, MatType.CV_8UC1, Scalar.All(0));
            double centerX = (bounds.Width - 1) / 2.0, centerY = (bounds.Height - 1) / 2.0;
            double radius = Math.Min(bounds.Width, bounds.Height) * .39;
            for (int y = 0; y < bounds.Height; y++)
                for (int x = 0; x < bounds.Width; x++)
                    if ((x - centerX) * (x - centerX) + (y - centerY) * (y - centerY) <= radius * radius &&
                        gray.At<byte>(bounds.Y + y, bounds.X + x) < 130) dark.Set(y, x, (byte)255);
            int ink = Cv2.CountNonZero(dark);
            if (ink < 5 || ink > bounds.Width * bounds.Height * .38) continue;
            using var glyph = Normalize(dark);
            double d = Score(glyph, Templates['D']);
            double other = new[] { 'O', '0', 'P', '8' }.Max(character => Score(glyph, Templates[character]));
            if (d < .56 || d < other + .025) continue;
            double xCenter = (bounds.X + centerX) / frame.Width, yCenter = (bounds.Y + centerY) / frame.Height;
            var nearest = seats.Where(seat => seat.Enabled && seat.PresenceRegion.Enabled && ProfileManager.IsValidRegion(seat.PresenceRegion.Bounds))
                .Select(seat => (Seat: seat.SeatIndex, Distance: Distance(seat.PresenceRegion.Bounds, xCenter, yCenter, frame.Width, frame.Height)))
                .OrderBy(item => item.Distance).ToArray();
            if (nearest.Length == 0 || nearest[0].Distance > frame.Width * .25 ||
                nearest.Length > 1 && nearest[1].Distance - nearest[0].Distance < frame.Width * .025) continue;
            candidates.Add((nearest[0].Seat, Math.Clamp(.45 * d + .55 * circularity, 0, 1)));
        }
        var grouped = candidates.GroupBy(candidate => candidate.Seat).ToArray();
        if (grouped.Length != 1) return new(null, 0, grouped.Length > 1 ? "딜러 D 후보가 여러 좌석에 있어 재확인" : "딜러 D 표식 미확인");
        double confidence = grouped[0].Max(candidate => candidate.Confidence);
        return new(grouped[0].Key, confidence, $"좌석 {grouped[0].Key}의 흰 D 표식 확인 ({confidence:P0})");
    }

    private static double Distance(RectF bounds, double x, double y, int width, int height)
        => Math.Sqrt(Math.Pow((bounds.X + bounds.Width / 2 - x) * width, 2) + Math.Pow((bounds.Y + bounds.Height / 2 - y) * height, 2));

    internal static Mat Normalize(Mat mask)
    {
        int left = mask.Width, top = mask.Height, right = -1, bottom = -1;
        for (int y = 0; y < mask.Height; y++)
            for (int x = 0; x < mask.Width; x++)
            {
                if (mask.At<byte>(y, x) == 0) continue;
                left = Math.Min(left, x); right = Math.Max(right, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y);
            }
        var normalized = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        if (right < left) return normalized;
        int width = right - left + 1, height = bottom - top + 1;
        double scale = 26.0 / Math.Max(width, height);
        int targetW = Math.Max(1, (int)Math.Round(width * scale)), targetH = Math.Max(1, (int)Math.Round(height * scale));
        using var crop = new Mat(mask, new CvRect(left, top, width, height)); using var resized = new Mat();
        Cv2.Resize(crop, resized, new OpenCvSharp.Size(targetW, targetH), 0, 0, InterpolationFlags.Area);
        Cv2.Threshold(resized, resized, 100, 255, ThresholdTypes.Binary);
        using var target = new Mat(normalized, new CvRect((32 - targetW) / 2, (32 - targetH) / 2, targetW, targetH));
        resized.CopyTo(target);
        return normalized;
    }

    internal static double Score(Mat glyph, IEnumerable<Mat> templates)
    {
        int a = Cv2.CountNonZero(glyph); double best = 0;
        foreach (var template in templates)
        {
            using var overlap = new Mat(); Cv2.BitwiseAnd(glyph, template, overlap);
            double dice = 2.0 * Cv2.CountNonZero(overlap) / Math.Max(1, a + Cv2.CountNonZero(template));
            best = Math.Max(best, dice);
        }
        return best;
    }

    private static IReadOnlyDictionary<char, List<Mat>> BuildTemplates()
    {
        var templates = new Dictionary<char, List<Mat>>();
        foreach (char character in new[] { 'D', 'O', '0', 'P', '8' })
        {
            var list = templates[character] = new();
            foreach (string family in new[] { "Arial", "Segoe UI", "Tahoma" })
                foreach (var style in new[] { FontStyle.Regular, FontStyle.Bold })
                {
                    using var bitmap = new Bitmap(64, 64, PixelFormat.Format24bppRgb);
                    using (var graphics = Graphics.FromImage(bitmap))
                    using (var font = new Font(family, 30, style, GraphicsUnit.Pixel))
                    {
                        graphics.Clear(Color.White); graphics.DrawString(character.ToString(), font, Brushes.Black, 8, 8);
                    }
                    using var source = BitmapConverter.ToMat(bitmap); using var gray = new Mat(); using var mask = new Mat();
                    Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY); Cv2.Threshold(gray, mask, 128, 255, ThresholdTypes.BinaryInv);
                    list.Add(Normalize(mask));
                }
        }
        return templates;
    }
}
