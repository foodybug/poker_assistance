using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using PokerAssistant.Config;
using PokerAssistant.Core;

namespace PokerAssistant.Vision;

public class CardRecognitionEngine
{
    public record RecognitionResult(
        List<Card> HeroCards,
        List<Card> BoardCards,
        double PotAmount,
        double CallAmount,
        bool HeroDetected,
        bool BoardDetected,
        string StatusMessage,
        string DiagnosticDetails
    )
    {
        public double HeroConfidence { get; init; }
        public double BoardConfidence { get; init; }
        public double PotConfidence { get; init; }
        public bool IsValid { get; init; }
    }

    public record CardDetection(List<Card> Cards, double Confidence, bool IsComplete, string Diagnostics);
    private record CardObservation(Card? Card, double Confidence, bool HasEvidence, string Diagnostic);

    // Standardized 32x32 Aspect-Ratio Preserved Templates for all 13 ranks and 4 suits (폴백용)
    private static readonly Dictionary<Rank, List<Mat>> RankTemplates = GenerateStandardRankTemplates();
    private static readonly Dictionary<Suit, List<Mat>> SuitTemplates = GenerateStandardSuitTemplates();

    // ONNX 추론 서비스 싱글톤 (비동기 초기화: 앱 시작 시 백그라운드로 빌드)
    private static readonly OnnxInferenceService OnnxService = InitOnnxService();

    private static OnnxInferenceService InitOnnxService()
    {
        var svc = OnnxInferenceService.Instance;
        // 백그라운드에서 초기화 (UI 블로킹 방지)
        System.Threading.Tasks.Task.Run(() =>
        {
            try { svc.Initialize(); }
            catch (Exception ex)
            {
                Console.WriteLine($"[CardRecognitionEngine] ONNX 초기화 실패 (폴백 모드 사용): {ex.Message}");
            }
        });
        return svc;
    }

    public static RecognitionResult RecognizeTableState(System.Drawing.Bitmap frame, GameProfile profile, bool recognizeLegacyPot = true,
        CardRecognitionCache? cache = null)
    {
        var heroCards = new List<Card>();
        var boardCards = new List<Card>();
        string status = "";
        string diag = "";

        try
        {
            using var heroBmp = ScreenCaptureService.CropRegion(
                frame,
                profile.HeroCardsRegion.X,
                profile.HeroCardsRegion.Y,
                profile.HeroCardsRegion.Width,
                profile.HeroCardsRegion.Height
            );

            using var boardBmp = ScreenCaptureService.CropRegion(
                frame,
                profile.BoardCardsRegion.X,
                profile.BoardCardsRegion.Y,
                profile.BoardCardsRegion.Width,
                profile.BoardCardsRegion.Height
            );

            CardModelState ModelState() => new(OnnxService.IsInitialized, OnnxService.HasRankModel, OnnxService.HasSuitModel);
            var hero = cache == null ? DetectHeroCardsDetailed(heroBmp)
                : cache.GetOrAdd(heroBmp, CardRegionRole.Hero, ModelState(), DetectHeroCardsDetailed);
            heroCards = hero.Cards;
            diag = hero.Diagnostics;

            bool heroDetected = heroCards.Count >= 2;
            var board = cache == null ? DetectBoardCardsDetailed(boardBmp)
                : cache.GetOrAdd(boardBmp, CardRegionRole.Board, ModelState(), DetectBoardCardsDetailed);
            boardCards = board.Cards;
            diag += " | " + board.Diagnostics;
            bool boardDetected = boardCards.Count >= 3;

            // 실시간 파이프라인의 금액은 TableContextRecognitionService에서 한 번만 읽습니다.
            // 기존 이미지 검증 호출에만 레거시 금액 OCR을 호환용으로 남깁니다.
            PotRecognitionEngine.PotResult? pot = null;
            if (recognizeLegacyPot)
            {
                using var potBmp = ScreenCaptureService.CropRegion(frame, profile.PotRegion.X, profile.PotRegion.Y,
                    profile.PotRegion.Width, profile.PotRegion.Height);
                pot = PotRecognitionEngine.RecognizePot(potBmp);
            }
            double potAmount = pot?.Amount ?? 0;
            bool uniqueCards = heroCards.Concat(boardCards).Distinct().Count() == heroCards.Count + boardCards.Count;
            bool valid = hero.IsComplete && board.IsComplete && uniqueCards;
            if (!uniqueCards) diag += " | 동일 카드 중복: 분석 보류";

            if (heroDetected)
            {
                status = $"내 카드: {string.Join(" ", heroCards)}";
                if (boardDetected) status += $" | 보드: {string.Join(" ", boardCards)}";
                if (potAmount > 0)
                {
                    string potDisplay = potAmount % 1 != 0 
                        ? potAmount.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) 
                        : (potAmount < 1000 ? potAmount.ToString("0") : potAmount.ToString("N0"));
                    status += $" | 팟: {potDisplay}";
                }
            }
            else if (heroCards.Count == 1)
            {
                status = $"내 카드 1장만 인식됨: {heroCards[0]} (카드 영역을 조금 넓혀주세요)";
            }
            else
            {
                status = "내 카드 미인식. [🎴 내 카드 지정] 버튼으로 카드 2장을 드래그해주세요.";
            }
            if (!valid) status += " · 카드 인식 미확정: 부분 인식·중복 또는 영역 보정을 확인하세요.";

            return new RecognitionResult(heroCards, boardCards, potAmount, 0, heroDetected, boardDetected, status, diag)
            {
                HeroConfidence = hero.Confidence,
                BoardConfidence = board.Confidence,
                PotConfidence = pot?.Confidence ?? 0,
                IsValid = valid
            };
        }
        catch (Exception ex)
        {
            return new RecognitionResult(
                new List<Card>(),
                new List<Card>(),
                0, 0, false, false,
                $"인식 오류: {ex.Message}",
                ex.ToString()
            );
        }
    }

    public static (List<Card> Cards, string Diagnostics) DetectHeroCardsWithDiag(System.Drawing.Bitmap heroBmp)
    {
        var detection = DetectHeroCardsDetailed(heroBmp);
        return (detection.Cards, detection.Diagnostics);
    }

    public static CardDetection DetectHeroCardsDetailed(System.Drawing.Bitmap heroBmp)
    {
        var cards = new List<Card>();
        if (heroBmp.Width < 20 || heroBmp.Height < 20)
        {
            return new(cards, 0, false, $"해상도 부족: {heroBmp.Width}x{heroBmp.Height}");
        }

        using var srcMat = BitmapConverter.ToMat(heroBmp);
        int w = srcMat.Width;
        int h = srcMat.Height;

        // Hero Card 1 search zone: Left 55%
        using var c1Mat = new Mat(srcMat, new Rect(0, 0, (int)(w * 0.55), (int)(h * 0.95)));
        var c1 = ExtractCardFromMat(c1Mat, "C1");
        if (c1.Card.HasValue) cards.Add(c1.Card.Value);

        // Hero Card 2 search zone: Right 60% (from 40% to 100%)
        int c2Left = (int)(w * 0.40);
        using var c2Mat = new Mat(srcMat, new Rect(c2Left, 0, w - c2Left, (int)(h * 0.95)));
        var c2 = ExtractCardFromMat(c2Mat, "C2");
        if (c2.Card.HasValue) cards.Add(c2.Card.Value);

        bool complete = cards.Count == 2 && cards.Distinct().Count() == 2;
        string fullDiag = $"[Vision Engine {w}x{h}] {c1.Diagnostic} | {c2.Diagnostic}";
        if (cards.Count == 2 && !complete) fullDiag += " | 내 카드 중복";
        return new(cards, complete ? Math.Min(c1.Confidence, c2.Confidence) : 0, complete, fullDiag);
    }

    public static List<Card> DetectHeroCards(System.Drawing.Bitmap heroBmp)
    {
        return DetectHeroCardsWithDiag(heroBmp).Cards;
    }

    public static List<Card> DetectBoardCards(System.Drawing.Bitmap boardBmp)
        => DetectBoardCardsDetailed(boardBmp).Cards;

    public static CardDetection DetectBoardCardsDetailed(System.Drawing.Bitmap boardBmp)
    {
        var cards = new List<Card>();
        if (boardBmp.Width < 50 || boardBmp.Height < 20) return new(cards, 0, false, "보드 영역 해상도 부족");
        var observations = new List<CardObservation>();

        using var srcMat = BitmapConverter.ToMat(boardBmp);
        int w = srcMat.Width;
        int h = srcMat.Height;
        int slotWidth = w / 5;

        for (int i = 0; i < 5; i++)
        {
            int left = i * slotWidth;
            int right = i == 4 ? w : (i + 1) * slotWidth;
            int slotW = right - left;
            if (slotW < 14) continue;

            using var slotMat = new Mat(srcMat, new Rect(left, 0, slotW, (int)(h * 0.95)));
            var observation = ExtractCardFromMat(slotMat, $"B{i + 1}");
            observations.Add(observation);
            if (observation.Card.HasValue) cards.Add(observation.Card.Value);
        }

        bool contiguous = observations.Take(cards.Count).All(x => x.Card.HasValue);
        bool complete = (cards.Count == 0 || cards.Count is >= 3 and <= 5) && contiguous &&
            cards.Distinct().Count() == cards.Count && observations.All(x => x.Card.HasValue || !x.HasEvidence);
        double confidence = !complete ? 0 : cards.Count == 0 ? 1 : observations.Where(x => x.Card.HasValue).Min(x => x.Confidence);
        string diagnostics = string.Join(" | ", observations.Select(x => x.Diagnostic));
        if (!complete) diagnostics += " | 보드 부분 인식/중복: 분석 보류";
        return new(cards, confidence, complete, diagnostics);
    }

    private static CardObservation ExtractCardFromMat(Mat inputMat, string tag)
    {
        if (inputMat.Width < 12 || inputMat.Height < 12) return new(null, 0, false, $"{tag}: 크기 부족");

        // 1. Precise Card Face Localization
        var cardFaceRect = FindCardFace(inputMat);
        using var mat = new Mat(inputMat, cardFaceRect);
        bool hasFace = HasCardFaceEvidence(inputMat, cardFaceRect);

        if (mat.Width < 12 || mat.Height < 12) return new(null, 0, hasFace, $"{tag}: 카드 영역 부족");

        // 2. Universal Binarization (Foreground glyphs ALWAYS 255, Background 0)
        using var grayMat = new Mat();
        Cv2.CvtColor(mat, grayMat, ColorConversionCodes.BGR2GRAY);

        using var binaryMat = CreateStandardForegroundBinary(grayMat);
        if (binaryMat == null || Cv2.CountNonZero(binaryMat) < 12)
        {
            return new(null, 0, hasFace, $"{tag}: 이진화 유효 픽셀 부족");
        }

        // 3. Find Contours with Two-Level Hierarchy (CComp)
        Cv2.FindContours(
            binaryMat,
            out Point[][] contours,
            out HierarchyIndex[] hierarchy,
            RetrievalModes.CComp,
            ContourApproximationModes.ApproxSimple
        );

        if (contours.Length == 0)
        {
            return new(null, 0, hasFace, $"{tag}: 윤곽선 감지 불가");
        }

        int zoneW = mat.Width;
        int zoneH = mat.Height;

        // 4. Extract Candidate Bounding Boxes
        var baseCandidates = new List<(Rect Box, int ContourIdx)>();
        for (int i = 0; i < contours.Length; i++)
        {
            if (hierarchy[i].Parent != -1) continue; // Only outer contours

            var r = Cv2.BoundingRect(contours[i]);
            int area = r.Width * r.Height;
            double aspect = (double)r.Width / r.Height;

            // Reject card border frame
            if (r.Width >= zoneW * 0.90 && r.Height >= zoneH * 0.90) continue;

            if (r.Width >= 4 && r.Height >= 7 &&
                r.Width <= zoneW * 0.85 && r.Height <= zoneH * 0.85 &&
                aspect >= 0.15 && aspect <= 1.50 && area >= 14)
            {
                baseCandidates.Add((r, i));
            }
        }

        if (baseCandidates.Count == 0)
        {
            return new(null, 0, hasFace, $"{tag}: 글자 후보 없음");
        }

        // 5. Multi-Digit ("10") Pairing
        var candidatesToTest = new List<(Rect Box, bool IsMerged10, int ContourIdx)>();
        foreach (var c in baseCandidates)
        {
            candidatesToTest.Add((c.Box, false, c.ContourIdx));
        }

        for (int i = 0; i < baseCandidates.Count; i++)
        {
            for (int j = 0; j < baseCandidates.Count; j++)
            {
                if (i == j) continue;
                var r1 = baseCandidates[i].Box; // left candidate
                var r2 = baseCandidates[j].Box; // right candidate

                if (r1.Left >= r2.Left) continue;

                int hDist = r2.Left - r1.Right;
                int maxH = Math.Max(r1.Height, r2.Height);
                int minH = Math.Min(r1.Height, r2.Height);
                int vOverlap = Math.Min(r1.Bottom, r2.Bottom) - Math.Max(r1.Top, r2.Top);

                if (hDist >= -4 && hDist <= Math.Max(r1.Width, r2.Width) * 0.85 &&
                    vOverlap >= minH * 0.55 &&
                    (double)minH / maxH >= 0.55)
                {
                    var unionBox = new Rect(
                        Math.Min(r1.Left, r2.Left),
                        Math.Min(r1.Top, r2.Top),
                        Math.Max(r1.Right, r2.Right) - Math.Min(r1.Left, r2.Left),
                        Math.Max(r1.Bottom, r2.Bottom) - Math.Min(r1.Top, r2.Top)
                    );

                    double uAspect = (double)unionBox.Width / unionBox.Height;
                    if (uAspect >= 0.65 && uAspect <= 1.45 && unionBox.Width <= zoneW * 0.88)
                    {
                        candidatesToTest.Add((unionBox, true, -1));
                    }
                }
            }
        }

        // 6. Evaluate all candidates via Multi-Layer Hybrid Classifier
        Rank bestRank = Rank.Ace;
        double maxConfidence = 0.0;
        string bestDiag = "";
        Rect? bestBox = null;

        var evaluated = new List<(Rect Box, bool IsMerged10, EvaluationResult Evaluation)>();
        foreach (var cand in candidatesToTest)
        {
            using var normMat = NormalizeCandidate(binaryMat, cand.Box);
            var eval = EvaluateRankHybrid(normMat, cand.Box, cand.IsMerged10, binaryMat);
            evaluated.Add((cand.Box, cand.IsMerged10, eval));
        }

        var joinedTens = evaluated.Where(c => c.IsMerged10 && c.Evaluation.Rank == Rank.Ten && c.Evaluation.Confidence >= .55)
            .Where(c => baseCandidates.Any(left => baseCandidates.Any(right =>
                left.Box != right.Box && c.Box.Contains(left.Box) && c.Box.Contains(right.Box) &&
                LooksLikeTenDigitPair(binaryMat, left.Box, right.Box)))).ToArray();
        foreach (var cand in evaluated)
        {
            // 10 안의 0을 6/9로, 1을 단독 랭크로 고르는 오류를 막습니다.
            // 실제 두 자리 모양과 템플릿이 함께 확인된 경우에만 구성 숫자를 제외합니다.
            if (!cand.IsMerged10 && joinedTens.Any(ten => ten.Box.Contains(cand.Box))) continue;
            var eval = cand.Evaluation;

            double score = eval.Confidence;
            if (cand.Box.Height >= 14 && cand.Box.Height <= zoneH * 0.70) score += 0.03;
            if (cand.IsMerged10 && eval.Rank == Rank.Ten) score += 0.06;

            if (score > maxConfidence)
            {
                maxConfidence = score;
                bestRank = eval.Rank;
                bestDiag = eval.Diagnostic;
                bestBox = cand.Box;
            }
        }

        if (maxConfidence < 0.48 || bestBox == null)
        {
            bool hasCardEvidence = hasFace || maxConfidence >= 0.35 && HasCardSurfaceColorEvidence(mat);
            return new(null, 0, hasCardEvidence, $"{tag}: 신뢰도 미달 ({maxConfidence:P0})");
        }

        // 7. Universal Robust Suit Classification
        var (detectedSuit, suitConfidence, suitDiag) = ClassifySuitUniversal(mat, binaryMat, bestBox.Value, contours);
        if (!detectedSuit.HasValue || suitConfidence < 0.55)
        {
            // 빈 슬롯의 펠트 로고에도 랭크와 비슷한 글자가 있습니다. 카드 면이나
            // 덱 배경의 면적 근거 없이 글자만 검출한 경우를 부분 카드로 만들지 않습니다.
            bool hasCardEvidence = hasFace || HasCardSurfaceColorEvidence(mat);
            return new(null, 0, hasCardEvidence, hasCardEvidence
                ? $"{tag}: 무늬 미확정 ({suitDiag})"
                : $"{tag}: 빈 슬롯 배경 글자 (카드 면/무늬 근거 없음)");
        }
        var card = new Card(bestRank, detectedSuit.Value);
        double confidence = Math.Min(Math.Clamp(maxConfidence, 0, 1), suitConfidence);
        return new(card, confidence, true, $"{tag}: {card.DisplayText} ({confidence:P0}, {bestDiag}, {suitDiag})");
    }

    private static bool LooksLikeTenDigitPair(Mat binary, Rect left, Rect right)
    {
        if (left.Right > right.Left || left.Width >= right.Width || left.Width > left.Height * .5 ||
            right.Width < right.Height * .30 || right.Width > right.Height * .85) return false;
        using var leftGlyph = NormalizeCandidate(binary, left);
        using var rightGlyph = NormalizeCandidate(binary, right);
        return ExtractTopology(leftGlyph, left, false).HoleCount == 0 &&
            ExtractTopology(rightGlyph, right, false).HoleCount == 1;
    }

    private static Rect FindCardFace(Mat mat)
    {
        if (mat.Width < 25 || mat.Height < 25) return new Rect(0, 0, mat.Width, mat.Height);

        using var gray = new Mat();
        Cv2.CvtColor(mat, gray, ColorConversionCodes.BGR2GRAY);

        // Run Otsu to separate card rectangle from table felt
        using var b1 = new Mat();
        Cv2.Threshold(gray, b1, 0, 255, ThresholdTypes.Otsu);
        using var b2 = new Mat();
        Cv2.BitwiseNot(b1, b2);

        Rect bestRect = new Rect(0, 0, mat.Width, mat.Height);
        int maxArea = 0;

        foreach (var b in new[] { b1, b2 })
        {
            Cv2.FindContours(b, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var c in contours)
            {
                var r = Cv2.BoundingRect(c);

                // Reject full-image background contours
                if (r.Width >= mat.Width * 0.92 && r.Height >= mat.Height * 0.92) continue;

                int area = r.Width * r.Height;
                double aspect = (double)r.Width / r.Height;
                double contourArea = Cv2.ContourArea(c);
                double fillRatio = contourArea / Math.Max(1, area);

                // 카드 면은 슬롯의 상당 부분을 차지합니다. 큰 숫자 '8'의 바깥 윤곽을
                // 카드 사각형으로 자르면 숫자 전체가 테두리로 제거되어 인식이 사라집니다.
                if (r.Width >= mat.Width * 0.45 && r.Height >= mat.Height * 0.65 &&
                    aspect >= 0.35 && aspect <= 1.25 &&
                    fillRatio >= 0.70 &&
                    area > maxArea)
                {
                    maxArea = area;
                    bestRect = r;
                }
            }
        }

        return bestRect;
    }

    private static bool HasCardFaceEvidence(Mat source, Rect face)
    {
        if (face.Width >= source.Width * 0.95 && face.Height >= source.Height * 0.95) return false;
        int inset = Math.Max(2, Math.Min(face.Width, face.Height) / 8);
        if (face.Width <= inset * 2 || face.Height <= inset * 2) return false;
        using var inside = new Mat(source, new Rect(face.X + inset, face.Y + inset, face.Width - 2 * inset, face.Height - 2 * inset));
        Scalar center = Cv2.Mean(inside);
        Scalar border = Scalar.All(0);
        int contrastingCorners = 0;
        foreach (var point in new[] { new Point(0, 0), new Point(source.Width - 2, 0), new Point(0, source.Height - 2), new Point(source.Width - 2, source.Height - 2) })
        {
            using var corner = new Mat(source, new Rect(point.X, point.Y, 2, 2));
            Scalar mean = Cv2.Mean(corner);
            border.Val0 += mean.Val0 / 4; border.Val1 += mean.Val1 / 4; border.Val2 += mean.Val2 / 4;
            if (Math.Pow(center.Val0 - mean.Val0, 2) + Math.Pow(center.Val1 - mean.Val1, 2) + Math.Pow(center.Val2 - mean.Val2, 2) >= 900)
                contrastingCorners++;
        }
        // 화면 가장자리의 그림자/패널과 펠트 사이의 경계도 큰 사각 윤곽입니다.
        // 한쪽 두 모서리만 다른 색인 영역은 카드 면으로 취급하지 않습니다.
        return contrastingCorners >= 3 &&
            Math.Pow(center.Val0 - border.Val0, 2) + Math.Pow(center.Val1 - border.Val1, 2) + Math.Pow(center.Val2 - border.Val2, 2) >= 900;
    }

    private static bool HasCardSurfaceColorEvidence(Mat cardMat)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(cardMat, hsv, ColorConversionCodes.BGR2HSV);
        int insetX = Math.Max(1, cardMat.Width / 6), insetY = Math.Max(1, cardMat.Height / 6);
        using var center = new Mat(hsv, new Rect(insetX, insetY, cardMat.Width - 2 * insetX, cardMat.Height - 2 * insetY));
        int neutral = 0;
        for (int y = 0; y < center.Height; y++)
            for (int x = 0; x < center.Width; x++)
            {
                var pixel = center.At<Vec3b>(y, x);
                if (pixel.Item1 <= 60 && pixel.Item2 >= 25) neutral++;
            }
        // 흰/회색 카드 또는 실제 덱 색이 내부 과반을 차지해야 합니다.
        // 사각 카드 면이 검출된 경우에는 이 색 제한을 적용하지 않습니다.
        return neutral > center.Width * center.Height * 0.55 ||
            HasDominantSuitColor(center, Suit.Hearts) || HasDominantSuitColor(center, Suit.Diamonds) ||
            HasDominantSuitColor(center, Suit.Clubs);
    }

    private static Mat CreateStandardForegroundBinary(Mat grayMat)
    {
        int w = grayMat.Width;
        int h = grayMat.Height;
        Cv2.MinMaxLoc(grayMat, out double minValue, out double maxValue);
        if (maxValue - minValue < 18) return new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        using var contrast = new Mat();
        Cv2.Normalize(grayMat, contrast, 0, 255, NormTypes.MinMax);
        var binary = new Mat();
        Cv2.Threshold(contrast, binary, 0, 255, ThresholdTypes.Otsu | ThresholdTypes.Binary);

        int lightBorder = 0;
        int borderCount = 0;

        for (int y = 0; y < h; y += Math.Max(1, h / 8))
        {
            if (binary.At<byte>(y, 0) != 0) lightBorder++;
            if (binary.At<byte>(y, w - 1) != 0) lightBorder++;
            borderCount += 2;
        }
        for (int x = 0; x < w; x += Math.Max(1, w / 8))
        {
            if (binary.At<byte>(0, x) != 0) lightBorder++;
            if (binary.At<byte>(h - 1, x) != 0) lightBorder++;
            borderCount += 2;
        }

        bool lightBackground = lightBorder > borderCount / 2;
        if (lightBackground) Cv2.BitwiseNot(binary, binary);

        // 큰 조도 차이 때문에 전역 임계값이 배경까지 남기는 경우에만 지역 임계값을 비교합니다.
        double inkRatio = (double)Cv2.CountNonZero(binary) / (w * h);
        if (inkRatio > 0.45 && Math.Min(w, h) >= 15)
        {
            using var adaptive = new Mat();
            int block = Math.Min(31, Math.Min(w, h) | 1);
            if (block > Math.Min(w, h)) block -= 2;
            Cv2.AdaptiveThreshold(contrast, adaptive, 255, AdaptiveThresholdTypes.GaussianC,
                lightBackground ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary, block, lightBackground ? 7 : -7);
            double adaptiveRatio = (double)Cv2.CountNonZero(adaptive) / (w * h);
            if (adaptiveRatio is >= 0.01 and <= 0.40) adaptive.CopyTo(binary);
        }

        // Non-destructive noise removal: remove isolated 1~2px speckles without eroding character strokes or small holes
        Cv2.FindContours(binary, out Point[][] noiseContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var nc in noiseContours)
        {
            var nr = Cv2.BoundingRect(nc);
            if (Cv2.ContourArea(nc) < 2.5 && nr.Width <= 2 && nr.Height <= 2)
            {
                Cv2.DrawContours(binary, new[] { nc }, -1, Scalar.All(0), -1);
            }
        }

        return binary;
    }

    private static Mat NormalizeCandidate(Mat binaryMat, Rect box)
    {
        int bx = Math.Clamp(box.X, 0, binaryMat.Width - 1);
        int by = Math.Clamp(box.Y, 0, binaryMat.Height - 1);
        int bw = Math.Clamp(box.Width, 1, binaryMat.Width - bx);
        int bh = Math.Clamp(box.Height, 1, binaryMat.Height - by);

        using var crop = new Mat(binaryMat, new Rect(bx, by, bw, bh));

        var norm = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));

        double scale = 26.0 / Math.Max(bw, bh);
        int targetW = Math.Clamp((int)Math.Round(bw * scale), 2, 28);
        int targetH = Math.Clamp((int)Math.Round(bh * scale), 2, 28);

        using var resizedCrop = new Mat();
        Cv2.Resize(crop, resizedCrop, new OpenCvSharp.Size(targetW, targetH), interpolation: InterpolationFlags.Area);
        Cv2.Threshold(resizedCrop, resizedCrop, 100, 255, ThresholdTypes.Binary);

        int ox = (32 - targetW) / 2;
        int oy = (32 - targetH) / 2;

        using var roi = new Mat(norm, new Rect(ox, oy, targetW, targetH));
        resizedCrop.CopyTo(roi);

        return norm;
    }

    private record EvaluationResult(Rank Rank, double Confidence, string Diagnostic);

    private static EvaluationResult EvaluateRankHybrid(Mat norm32, Rect origBox, bool isMerged10, Mat binaryMat)
    {
        Rank? mlRank = null;
        double mlConfidence = 0;
        string mlDiagnostic = "ML 미사용";
        if (OnnxService.IsInitialized && OnnxService.HasRankModel)
        {
            (mlRank, mlConfidence, mlDiagnostic) = OnnxService.PredictRank(norm32);
        }

        // ============================================================
        // 2단계: 기존 템플릿 매칭 + 위상학적 불변량 (폴백)
        // ============================================================
        var topo = ExtractTopology(norm32, origBox, isMerged10);

        var tmplScores = new Dictionary<Rank, double>();
        foreach (var (rank, templates) in RankTemplates)
        {
            double bestRankScore = -1.0;
            foreach (var tmpl in templates)
            {
                using var res = new Mat();
                Cv2.MatchTemplate(norm32, tmpl, res, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(res, out _, out double maxVal);
                if (maxVal > bestRankScore) bestRankScore = maxVal;
            }
            tmplScores[rank] = Math.Clamp(bestRankScore, 0.0, 1.0);
        }
        var visualScores = new Dictionary<Rank, double>(tmplScores);
        if (mlRank.HasValue && mlConfidence >= 0.50 && ValidateRankWithTopology(mlRank.Value, topo, isMerged10))
            tmplScores[mlRank.Value] += 0.12 * mlConfidence;

        // 위상학적 불변량 패널티/보너스 적용
        if (topo.HoleCount < 2) tmplScores[Rank.Eight] -= 0.30;
        else tmplScores[Rank.Eight] += 0.35;

        if (isMerged10 || topo.HasDualLobes)
        {
            tmplScores[Rank.Ten] += 0.35;
            tmplScores[Rank.Six] -= 0.35;
            tmplScores[Rank.Queen] -= 0.35;
        }
        else if (topo.AspectRatio <= 0.78)
        {
            tmplScores[Rank.Ten] -= 0.30;
        }

        if (topo.HoleCount >= 1)
        {
            if (topo.HoleY >= 0.55) tmplScores[Rank.Nine] -= 0.35;
            else if (topo.HoleY <= 0.44) tmplScores[Rank.Six] -= 0.35;
        }

        bool isAceFeet = topo.BaselineLeft >= 2 && topo.BaselineRight >= 2;
        bool isFourFoot = topo.BaselineLeft <= 1 && topo.BaselineRight >= 2;

        if (isFourFoot) tmplScores[Rank.Ace] -= 0.35;
        else if (isAceFeet && topo.HorizontalSymmetry >= 0.50) tmplScores[Rank.Four] -= 0.35;

        if (topo.HoleCount == 0)
        {
            if (topo.BottomBarFill >= 0.55) { tmplScores[Rank.Two] += 0.15; tmplScores[Rank.Jack] -= 0.20; }
            if (topo.TopBarFill >= 0.55 && topo.BottomLeftFill < 0.05) { tmplScores[Rank.Seven] += 0.15; tmplScores[Rank.Two] -= 0.20; }
            if (topo.LeftBackboneFill >= 0.60) tmplScores[Rank.King] += 0.15;
            if (topo.BottomLeftFill >= 0.08 && topo.TopBarFill >= 0.40 && topo.BottomRightFill < 0.05) { tmplScores[Rank.Jack] += 0.15; tmplScores[Rank.Two] -= 0.20; }
        }

        Rank bestRank = Rank.Ace;
        double maxConf = -1.0;
        foreach (var (r, score) in tmplScores)
        {
            if (score > maxConf) { maxConf = score; bestRank = r; }
        }

        // 위상 점수는 순위만 보정하고, 보고 신뢰도는 실제 글리프 유사도로 제한합니다.
        double confidence = Math.Clamp(visualScores[bestRank] + (mlRank == bestRank ? 0.05 * mlConfidence : 0), 0, 1);
        string diag = $"앙상블:{bestRank}({confidence:P0}, H:{topo.HoleCount}, {mlDiagnostic})";
        return new EvaluationResult(bestRank, confidence, diag);
    }

    /// <summary>
    /// ONNX 중간 신뢰도 예측을 위상학적 불변량으로 교차 검증합니다.
    /// </summary>
    private static bool ValidateRankWithTopology(Rank rank, TopologyFeatures topo, bool isMerged10)
    {
        return rank switch
        {
            Rank.Eight => topo.HoleCount >= 2,
            Rank.Ten => isMerged10 || topo.HasDualLobes || topo.AspectRatio >= 0.85,
            Rank.Six => topo.HoleCount >= 1 && topo.HoleY >= 0.50,
            Rank.Nine => topo.HoleCount >= 1 && topo.HoleY <= 0.50,
            Rank.Four => topo.BaselineLeft <= 1,
            Rank.Ace => topo.BaselineLeft >= 2 && topo.BaselineRight >= 2,
            _ => true // 나머지는 ONNX 신뢰
        };
    }

    private record TopologyFeatures(
        int HoleCount,
        double HoleY,
        double BottomLeftFill,
        double BottomRightFill,
        double VeryBottomLeftFill,
        double VeryBottomRightFill,
        double BottomCenterFill,
        int BaselineLeft,
        int BaselineRight,
        int BaselineCenter,
        double TopBarFill,
        double BottomBarFill,
        double TopRightFill,
        double LeftBackboneFill,
        double HorizontalSymmetry,
        bool HasDualLobes,
        double AspectRatio
    );

    private static TopologyFeatures ExtractTopology(Mat norm32, Rect origBox, bool isMerged10)
    {
        int totalPx = Cv2.CountNonZero(norm32);
        if (totalPx == 0) totalPx = 1;

        using var padded = new Mat(36, 36, MatType.CV_8UC1, Scalar.All(0));
        using var roi = new Mat(padded, new Rect(2, 2, 32, 32));
        norm32.CopyTo(roi);

        Cv2.FloodFill(padded, new Point(0, 0), Scalar.All(128));

        using var holesMat = new Mat();
        Cv2.InRange(padded, Scalar.All(0), Scalar.All(0), holesMat);

        Cv2.FindContours(holesMat, out Point[][] holeContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        int holeCount = 0;
        double holeYSum = 0;

        foreach (var hc in holeContours)
        {
            var hr = Cv2.BoundingRect(hc);
            double area = Cv2.ContourArea(hc);
            if (area >= 3.0 || (hr.Width >= 2 && hr.Height >= 2 && hr.Width * hr.Height >= 4))
            {
                holeCount++;
                holeYSum += (hr.Y - 2 + hr.Height / 2.0) / 32.0;
            }
        }
        double avgHoleY = holeCount > 0 ? holeYSum / holeCount : 0.50;

        // Bottom Quadrant Fill (Rows 23..31)
        int blPx = 0, brPx = 0;
        for (int y = 23; y < 32; y++)
        {
            for (int x = 0; x < 12; x++)
            {
                if (norm32.At<byte>(y, x) > 100) blPx++;
            }
            for (int x = 20; x < 32; x++)
            {
                if (norm32.At<byte>(y, x) > 100) brPx++;
            }
        }
        double blFill = (double)blPx / totalPx;
        double brFill = (double)brPx / totalPx;

        // Very bottom 4 rows (Rows 27..31) for feet and center detection
        int vblPx = 0, vbrPx = 0, vbcPx = 0;
        for (int y = 27; y < 32; y++)
        {
            for (int x = 0; x < 11; x++)
            {
                if (norm32.At<byte>(y, x) > 100) vblPx++;
            }
            for (int x = 21; x < 32; x++)
            {
                if (norm32.At<byte>(y, x) > 100) vbrPx++;
            }
            for (int x = 12; x < 20; x++)
            {
                if (norm32.At<byte>(y, x) > 100) vbcPx++;
            }
        }
        double vblFill = (double)vblPx / totalPx;
        double vbrFill = (double)vbrPx / totalPx;
        double vbcFill = (double)vbcPx / totalPx;

        // Dynamic baseline feet analysis (A vs 4 vs Q) relative to glyph's horizontal extent
        int glyphMinX = 32, glyphMaxX = 0;
        for (int y = 0; y < 32; y++)
        {
            for (int x = 0; x < 32; x++)
            {
                if (norm32.At<byte>(y, x) > 100)
                {
                    if (x < glyphMinX) glyphMinX = x;
                    if (x > glyphMaxX) glyphMaxX = x;
                }
            }
        }
        int glyphWidth = Math.Max(1, glyphMaxX - glyphMinX + 1);
        int third = Math.Max(1, glyphWidth / 3);
        int leftThirdEnd = glyphMinX + third;
        int rightThirdStart = glyphMaxX - third;

        int baselineLeft = 0, baselineRight = 0, baselineCenter = 0;
        for (int y = 28; y < 32; y++)
        {
            for (int x = glyphMinX; x < leftThirdEnd; x++) if (norm32.At<byte>(y, x) > 100) baselineLeft++;
            for (int x = rightThirdStart; x <= glyphMaxX; x++) if (norm32.At<byte>(y, x) > 100) baselineRight++;
            for (int x = leftThirdEnd; x < rightThirdStart; x++) if (norm32.At<byte>(y, x) > 100) baselineCenter++;
        }

        // Top-Right Quadrant Fill (Rows 2..14, Cols 18..30)
        int trPx = 0;
        for (int y = 2; y < 14; y++)
        {
            for (int x = 18; x < 30; x++)
            {
                if (norm32.At<byte>(y, x) > 100) trPx++;
            }
        }
        double topRightFill = (double)trPx / (12 * 12);

        // Top Bar Fill (Rows 2..8)
        int topPx = 0;
        for (int y = 2; y < 9; y++)
        {
            for (int x = 4; x < 28; x++)
            {
                if (norm32.At<byte>(y, x) > 100) topPx++;
            }
        }
        double topBarFill = (double)topPx / (7 * 24);

        // Bottom Bar Fill (Rows 24..30)
        int botBarPx = 0;
        for (int y = 24; y < 31; y++)
        {
            for (int x = 4; x < 28; x++)
            {
                if (norm32.At<byte>(y, x) > 100) botBarPx++;
            }
        }
        double botBarFill = (double)botBarPx / (7 * 24);

        // Left Backbone Fill (Cols 2..8)
        int leftPx = 0;
        for (int y = 4; y < 28; y++)
        {
            for (int x = 2; x < 9; x++)
            {
                if (norm32.At<byte>(y, x) > 100) leftPx++;
            }
        }
        double leftBackboneFill = (double)leftPx / (24 * 7);

        using var flipped = new Mat();
        Cv2.Flip(norm32, flipped, FlipMode.Y);
        using var symMat = new Mat();
        Cv2.BitwiseAnd(norm32, flipped, symMat);
        double symmetry = (double)Cv2.CountNonZero(symMat) / totalPx;

        int[] colSums = new int[32];
        int maxCol = 0;
        for (int x = 0; x < 32; x++)
        {
            int sum = 0;
            for (int y = 0; y < 32; y++)
            {
                if (norm32.At<byte>(y, x) > 100) sum++;
            }
            colSums[x] = sum;
            if (sum > maxCol) maxCol = sum;
        }

        bool hasDualLobes = isMerged10;
        if (!hasDualLobes && maxCol >= 6)
        {
            int leftMax = 0, rightMax = 0, midMin = maxCol;
            for (int x = 4; x < 14; x++) if (colSums[x] > leftMax) leftMax = colSums[x];
            for (int x = 18; x < 28; x++) if (colSums[x] > rightMax) rightMax = colSums[x];
            for (int x = 12; x < 20; x++) if (colSums[x] < midMin) midMin = colSums[x];

            if (leftMax >= 5 && rightMax >= 5 && midMin <= Math.Min(leftMax, rightMax) * 0.35)
            {
                hasDualLobes = true;
            }
        }

        double aspect = (double)origBox.Width / Math.Max(1, origBox.Height);

        return new TopologyFeatures(
            holeCount,
            avgHoleY,
            blFill,
            brFill,
            vblFill,
            vbrFill,
            vbcFill,
            baselineLeft,
            baselineRight,
            baselineCenter,
            topBarFill,
            botBarFill,
            topRightFill,
            leftBackboneFill,
            symmetry,
            hasDualLobes,
            aspect
        );
    }

    private static (Suit? Suit, double Confidence, string Diag) ClassifySuitUniversal(Mat cardMat, Mat binaryMat, Rect rankBox, Point[][] contours)
    {
        using var hsvMat = new Mat();
        Cv2.CvtColor(cardMat, hsvMat, ColorConversionCodes.BGR2HSV);

        // A. Check if card background itself is colored (Winjoy / WPL 4-Color style)
        int insetX = Math.Max(2, cardMat.Width / 6);
        int insetY = Math.Max(2, cardMat.Height / 6);
        using var centerHsv = new Mat(hsvMat, new Rect(insetX, insetY, Math.Max(2, cardMat.Width - 2 * insetX), Math.Max(2, cardMat.Height - 2 * insetY)));

        var (bgSuit, bgDiag) = DetectSuitFromHSVRegion(centerHsv, null, minThreshold: 18, minVal: 60, minSat: 40);
        // 배경 덱의 색은 내부 영역의 과반을 차지해야 합니다. 작은 색 번짐을 덱 색으로 확정하지 않습니다.
        if (bgSuit.HasValue && HasDominantSuitColor(centerHsv, bgSuit.Value) &&
            (bgSuit != Suit.Spades || HasLightNeutralForeground(hsvMat, binaryMat)))
        {
            return (bgSuit.Value, 0.95, $"배경색({bgSuit.Value}): {bgDiag}");
        }

        // B. Search for the Suit Symbol below the Rank box
        Rect? suitSymbolBox = null;
        int minSuitY = rankBox.Bottom;

        var validContours = new List<Rect>();
        for (int i = 0; i < contours.Length; i++)
        {
            var r = Cv2.BoundingRect(contours[i]);
            if (rankBox.Contains(new Point(r.X + r.Width / 2, r.Y + r.Height / 2))) continue;
            if (r.Width < 4 || r.Height < 4) continue;
            if (r.Width >= cardMat.Width * 0.85 && r.Height >= cardMat.Height * 0.85) continue;
            validContours.Add(r);
        }

        foreach (var r in validContours.OrderBy(r => Math.Abs(r.X - rankBox.X)).ThenBy(r => r.Y))
        {
            if (r.Top >= minSuitY - 1 && r.Top <= minSuitY + rankBox.Height * 2.5 &&
                Math.Abs(r.X - rankBox.X) <= Math.Max(rankBox.Width, cardMat.Width * 0.30) &&
                r.Width <= cardMat.Width * 0.70 && r.Height <= cardMat.Height * 0.70)
            {
                suitSymbolBox = r;
                break;
            }
        }

        if (!suitSymbolBox.HasValue && validContours.Count > 0)
        {
            var candidate = validContours
                .Where(r => r.Top >= rankBox.Bottom && Math.Abs(r.X - rankBox.X) <= cardMat.Width * 0.30)
                .OrderByDescending(r => r.Width * r.Height)
                .FirstOrDefault();
            if (candidate.Width * candidate.Height >= 16)
            {
                suitSymbolBox = candidate;
            }
        }

        if (suitSymbolBox.HasValue)
        {
            var sBox = suitSymbolBox.Value;
            int sx = Math.Clamp(sBox.X, 0, cardMat.Width - 1);
            int sy = Math.Clamp(sBox.Y, 0, cardMat.Height - 1);
            int sw = Math.Clamp(sBox.Width, 1, cardMat.Width - sx);
            int sh = Math.Clamp(sBox.Height, 1, cardMat.Height - sy);

            using var symCropHsv = new Mat(hsvMat, new Rect(sx, sy, sw, sh));
            using var symCropBin = new Mat(binaryMat, new Rect(sx, sy, sw, sh));

            // Shape classification (Clubs, Diamonds, Hearts, Spades)
            var shapeRes = ClassifySuitSymbolShape(symCropBin);

            // Test color of the suit symbol - ONLY on foreground pixels!
            var (symColorSuit, symDiag) = DetectSuitFromHSVRegion(symCropHsv, symCropBin, minThreshold: 8, minVal: 40, minSat: 35);

            // 청색/초록색 심볼은 4색 덱의 명시적인 표식입니다. 빨강/검정은 모양으로 구분합니다.
            if (symColorSuit == Suit.Diamonds) return (Suit.Diamonds, 0.85, $"파란색 다이아(♦): {symDiag}");
            if (symColorSuit == Suit.Clubs) return (Suit.Clubs, 0.85, $"초록색 클로버(♣): {symDiag}");

            // 모양은 2색/4색 덱과 사용자 지정 글자색 모두에서 사용합니다.
            if (shapeRes.BestSuit.HasValue && shapeRes.Confidence >= 0.70)
            {
                return (shapeRes.BestSuit.Value, shapeRes.Confidence, $"심볼형상: {shapeRes.Details}");
            }

            // 4-color deck (Blue Diamonds, Red Hearts, Green Clubs, Slate/Black Spades)
            if (symColorSuit == Suit.Hearts)
            {
                // Distinguish Red Heart vs Red Diamond in 2-color deck
                if (shapeRes.BestSuit == Suit.Diamonds && shapeRes.Confidence > 0.60)
                {
                    return (Suit.Diamonds, shapeRes.Confidence, $"빨간색 다이아(♦): {shapeRes.Details}");
                }
                if (shapeRes.BestSuit == Suit.Hearts && shapeRes.Confidence >= 0.55)
                    return (Suit.Hearts, shapeRes.Confidence, $"빨간색 하트(♥): {symDiag}");
            }
            if (symColorSuit == Suit.Spades)
            {
                if (shapeRes.BestSuit == Suit.Clubs && shapeRes.Confidence > 0.60)
                {
                    return (Suit.Clubs, shapeRes.Confidence, $"검은색 클로버(♣): {shapeRes.Details}");
                }
                if (shapeRes.BestSuit == Suit.Spades && shapeRes.Confidence >= 0.55)
                    return (Suit.Spades, shapeRes.Confidence, $"검은색 스페이드(♠): {symDiag}");
            }

            if (shapeRes.BestSuit.HasValue && shapeRes.Confidence >= 0.60)
            {
                return (shapeRes.BestSuit.Value, shapeRes.Confidence, $"심볼형상: {shapeRes.Details}");
            }
        }

        return (null, 0, "무늬 심볼/배경색 근거 부족");
    }

    private static bool HasDominantSuitColor(Mat hsv, Suit suit)
    {
        int matches = 0;
        for (int y = 0; y < hsv.Height; y++)
            for (int x = 0; x < hsv.Width; x++)
            {
                var p = hsv.At<Vec3b>(y, x);
                bool matching = suit switch
                {
                    Suit.Spades => p.Item1 <= 60 && p.Item2 is >= 25 and <= 160,
                    Suit.Diamonds => p.Item0 is >= 90 and <= 135 && p.Item1 >= 65 && p.Item2 >= 60,
                    Suit.Hearts => (p.Item0 <= 10 || p.Item0 >= 168) && p.Item1 >= 65 && p.Item2 >= 60,
                    Suit.Clubs => p.Item0 is >= 35 and <= 88 && p.Item1 >= 65 && p.Item2 >= 60,
                    _ => false
                };
                if (matching) matches++;
            }
        return matches > hsv.Width * hsv.Height * 0.55;
    }

    private static bool HasLightNeutralForeground(Mat hsv, Mat mask)
    {
        int count = 0, neutral = 0;
        for (int y = 0; y < hsv.Height; y++)
            for (int x = 0; x < hsv.Width; x++)
            {
                if (mask.At<byte>(y, x) == 0) continue;
                count++;
                var p = hsv.At<Vec3b>(y, x);
                if (p.Item1 <= 60 && p.Item2 >= 170) neutral++;
            }
        return count >= 12 && neutral > count * 0.60;
    }

    private record SuitShapeResult(Suit? BestSuit, double Confidence, string Details);

    private static SuitShapeResult ClassifySuitSymbolShape(Mat symBin)
    {
        if (symBin.Width < 4 || symBin.Height < 4) 
            return new SuitShapeResult(null, 0.0, "심볼 크기 부족");

        int bw = symBin.Width;
        int bh = symBin.Height;

        // 32x32 정규화
        using var norm32 = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        double scale = 24.0 / Math.Max(bw, bh);
        int targetW = Math.Clamp((int)Math.Round(bw * scale), 2, 28);
        int targetH = Math.Clamp((int)Math.Round(bh * scale), 2, 28);

        using var resized = new Mat();
        Cv2.Resize(symBin, resized, new OpenCvSharp.Size(targetW, targetH), interpolation: InterpolationFlags.Area);

        int ox = (32 - targetW) / 2;
        int oy = (32 - targetH) / 2;
        using (var roi = new Mat(norm32, new Rect(ox, oy, targetW, targetH)))
        {
            resized.CopyTo(roi);
        }

        Suit? mlSuit = null;
        double mlConfidence = 0;
        if (OnnxService.IsInitialized && OnnxService.HasSuitModel)
        {
            (mlSuit, mlConfidence, _) = OnnxService.PredictSuit(norm32);
        }

        var tmplScores = new Dictionary<Suit, double>();
        foreach (var (suit, tmpls) in SuitTemplates)
        {
            double maxVal = -1.0;
            foreach (var tmpl in tmpls)
            {
                using var res = new Mat();
                Cv2.MatchTemplate(norm32, tmpl, res, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(res, out _, out double v);
                if (v > maxVal) maxVal = v;
            }
            tmplScores[suit] = Math.Clamp(maxVal, 0.0, 1.0);
        }
        var visualScores = new Dictionary<Suit, double>(tmplScores);
        // 서로 비슷한 검정 심볼에서 중간 신뢰도의 모델 추정이 거의 일치하는 템플릿을 뒤집지 않게 합니다.
        double bestVisualScore = visualScores.Values.Max();
        if (mlSuit.HasValue && mlConfidence >= 0.85 && visualScores[mlSuit.Value] >= bestVisualScore - 0.04)
            tmplScores[mlSuit.Value] += 0.06 * mlConfidence;

        // 2. Invariant Geometric Shape Analysis
        int totalPx = Cv2.CountNonZero(norm32);
        if (totalPx == 0) totalPx = 1;

        // Top 25% (Y: 4..11)
        int topCenterPx = 0, topSidesPx = 0;
        for (int y = 4; y < 12; y++)
        {
            for (int x = 12; x < 20; x++)
            {
                if (norm32.At<byte>(y, x) > 100) topCenterPx++;
            }
            for (int x = 4; x < 12; x++)
            {
                if (norm32.At<byte>(y, x) > 100) topSidesPx++;
            }
            for (int x = 20; x < 28; x++)
            {
                if (norm32.At<byte>(y, x) > 100) topSidesPx++;
            }
        }

        // Bottom 25% (Y: 20..28) - check for stem
        int botCenterPx = 0, botSidesPx = 0;
        for (int y = 20; y < 28; y++)
        {
            for (int x = 13; x < 19; x++)
            {
                if (norm32.At<byte>(y, x) > 100) botCenterPx++;
            }
            for (int x = 4; x < 13; x++)
            {
                if (norm32.At<byte>(y, x) > 100) botSidesPx++;
            }
            for (int x = 19; x < 28; x++)
            {
                if (norm32.At<byte>(y, x) > 100) botSidesPx++;
            }
        }

        // Mid height width (Y: 12..20)
        int midSidesPx = 0;
        for (int y = 12; y < 20; y++)
        {
            for (int x = 4; x < 10; x++) if (norm32.At<byte>(y, x) > 100) midSidesPx++;
            for (int x = 22; x < 28; x++) if (norm32.At<byte>(y, x) > 100) midSidesPx++;
        }

        // Convex hull solidity
        Cv2.FindContours(norm32, out Point[][] cnts, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        double maxSolidity = 0.0;
        if (cnts.Length > 0)
        {
            var mainCnt = cnts.OrderByDescending(c => Cv2.ContourArea(c)).First();
            var hull = Cv2.ConvexHull(mainCnt);
            double cArea = Cv2.ContourArea(mainCnt);
            double hArea = Cv2.ContourArea(hull);
            if (hArea > 0) maxSolidity = cArea / hArea;
        }

        // Distinctive geometric features:
        // A. Heart: Top cleft! Top sides have mass, top center is empty or lower than sides.
        bool hasTopCleft = topSidesPx >= 4 && topSidesPx > topCenterPx * 1.15;
        if (hasTopCleft && botCenterPx > 0 && botSidesPx < botCenterPx * 0.6)
        {
            tmplScores[Suit.Hearts] += 0.03;
            tmplScores[Suit.Diamonds] -= 0.03;
            tmplScores[Suit.Spades] -= 0.03;
            tmplScores[Suit.Clubs] -= 0.03;
        }

        // B. Diamond: Pointed apex at top, pointed apex at bottom, NO stem, high solidity (straight rhombus).
        bool hasRhombusApexes = topCenterPx >= 2 && topSidesPx <= topCenterPx * 0.65 &&
                               botCenterPx >= 2 && botSidesPx <= botCenterPx * 0.65 &&
                               midSidesPx >= 4;
        if (hasRhombusApexes && maxSolidity >= 0.78)
        {
            tmplScores[Suit.Diamonds] += 0.03;
            tmplScores[Suit.Hearts] -= 0.03;
            tmplScores[Suit.Clubs] -= 0.03;
            tmplScores[Suit.Spades] -= 0.03;
        }

        // C. Club: Has stem at bottom, side lobes at mid height, and top lobe. Deep indentations (solidity <= 0.78).
        bool hasStem = botCenterPx >= 4 && botSidesPx < botCenterPx * 0.8;
        bool hasSideLobes = midSidesPx >= 6;
        if (hasStem && hasSideLobes && maxSolidity < 0.80)
        {
            tmplScores[Suit.Clubs] += 0.03;
            tmplScores[Suit.Diamonds] -= 0.03;
        }

        // D. Spade: Has pointed top apex AND bottom stem.
        bool hasTopApex = topCenterPx >= 3 && topSidesPx <= topCenterPx * 0.70;
        if (hasTopApex && hasStem && maxSolidity < 0.85)
        {
            tmplScores[Suit.Spades] += 0.02;
            tmplScores[Suit.Diamonds] -= 0.03;
            tmplScores[Suit.Hearts] -= 0.03;
        }

        Suit bestSuit = Suit.Spades;
        double maxConf = -1.0;
        foreach (var (s, sc) in tmplScores)
        {
            if (sc > maxConf)
            {
                maxConf = sc;
                bestSuit = s;
            }
        }

        string diag = $"{bestSuit}(ML:{mlSuit}/{mlConfidence:P0}, T:{string.Join("/", visualScores.Select(p => $"{p.Key}:{p.Value:F2}"))}, Cleft:{hasTopCleft}, Rhombus:{hasRhombusApexes}, Stem:{hasStem}, Sol:{maxSolidity:F2})";
        double confidence = Math.Clamp(visualScores[bestSuit] + (mlSuit == bestSuit ? 0.05 * mlConfidence : 0), 0, 1);
        return new SuitShapeResult(confidence >= 0.55 ? bestSuit : null, confidence, diag);
    }

    private static (Suit? Suit, string Diag) DetectSuitFromHSVRegion(Mat hsvRegion, Mat? mask, int minThreshold, int minVal, int minSat)
    {
        // Real chromatic poker suits (Blue, Red, Green) have high saturation (S >= 65)
        int chromSat = Math.Max(minSat, 65);

        // Blue (♦ Diamonds): H in [90..135]
        using var blueMask = new Mat();
        Cv2.InRange(hsvRegion, new Scalar(90, chromSat, minVal), new Scalar(135, 255, 255), blueMask);
        if (mask != null) Cv2.BitwiseAnd(blueMask, mask, blueMask);
        int bluePx = Cv2.CountNonZero(blueMask);

        // Red (♥ Hearts): H in [0..10] or [168..180] (strict red range, excluding gold/yellow H=25)
        using var red1 = new Mat();
        using var red2 = new Mat();
        using var redMask = new Mat();
        Cv2.InRange(hsvRegion, new Scalar(0, chromSat, minVal), new Scalar(10, 255, 255), red1);
        Cv2.InRange(hsvRegion, new Scalar(168, chromSat, minVal), new Scalar(180, 255, 255), red2);
        Cv2.BitwiseOr(red1, red2, redMask);
        if (mask != null) Cv2.BitwiseAnd(redMask, mask, redMask);
        int redPx = Cv2.CountNonZero(redMask);

        // Green (♣ Clubs): H in [35..88]
        using var greenMask = new Mat();
        Cv2.InRange(hsvRegion, new Scalar(35, chromSat, minVal), new Scalar(88, 255, 255), greenMask);
        if (mask != null) Cv2.BitwiseAnd(greenMask, mask, greenMask);
        int greenPx = Cv2.CountNonZero(greenMask);

        // Dark Gray/Slate/Black (♠ Spades): low saturation S <= 60, V in [0..160] (include pure black V=0 and slate gray V=90)
        using var grayMask = new Mat();
        Cv2.InRange(hsvRegion, new Scalar(0, 0, 0), new Scalar(180, 60, 160), grayMask);
        if (mask != null) Cv2.BitwiseAnd(grayMask, mask, grayMask);
        int grayPx = Cv2.CountNonZero(grayMask);

        string diag = $"B:{bluePx}, R:{redPx}, G:{greenPx}, Gr:{grayPx}";

        int chromaticMax = Math.Max(bluePx, Math.Max(redPx, greenPx));

        // If gray/black pixels strongly dominate over chromatic fringes, it is Spades
        if (grayPx >= minThreshold && grayPx > chromaticMax * 1.4)
        {
            return (Suit.Spades, diag);
        }

        if (chromaticMax >= minThreshold)
        {
            if (bluePx > redPx && bluePx > greenPx) return (Suit.Diamonds, diag);
            if (redPx > bluePx && redPx > greenPx) return (Suit.Hearts, diag);
            if (greenPx > bluePx && greenPx > redPx) return (Suit.Clubs, diag);
        }

        if (grayPx >= minThreshold)
        {
            return (Suit.Spades, diag);
        }

        return (null, diag);
    }

    private static Dictionary<Rank, List<Mat>> GenerateStandardRankTemplates()
    {
        var dict = new Dictionary<Rank, List<Mat>>();
        string[] fontNames = { "Arial", "Segoe UI", "Tahoma", "Trebuchet MS", "Impact", "Arial Black", "Consolas", "Verdana", "Georgia" };
        int[] fontSizes = { 14, 16, 18, 22 };
        var ranks = Enum.GetValues<Rank>();

        foreach (var r in ranks)
        {
            dict[r] = new List<Mat>();
            string str = r switch
            {
                Rank.Ace => "A", Rank.King => "K", Rank.Queen => "Q", Rank.Jack => "J",
                Rank.Ten => "10", Rank.Nine => "9", Rank.Eight => "8", Rank.Seven => "7",
                Rank.Six => "6", Rank.Five => "5", Rank.Four => "4", Rank.Three => "3",
                Rank.Two => "2", _ => "A"
            };

            string[] strs = r == Rank.Ten ? new[] { "10", "T" } : new[] { str };

            foreach (var sToRender in strs)
            {
                foreach (var fontName in fontNames)
                {
                    foreach (var fSize in fontSizes)
                    {
                        foreach (var style in new[] { System.Drawing.FontStyle.Bold, System.Drawing.FontStyle.Regular })
                        {
                            try
                            {
                                using var font = new System.Drawing.Font(fontName, fSize, style);
                                using var bmp = new System.Drawing.Bitmap(64, 64, PixelFormat.Format32bppArgb);
                                using (var g = System.Drawing.Graphics.FromImage(bmp))
                                {
                                    g.Clear(System.Drawing.Color.Black);
                                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;
                                    g.DrawString(sToRender, font, System.Drawing.Brushes.White, 4, 4);
                                }

                                int minX = 64, maxX = 0, minY = 64, maxY = 0;
                                for (int y = 0; y < 64; y++)
                                {
                                    for (int x = 0; x < 64; x++)
                                    {
                                        if (bmp.GetPixel(x, y).R > 100)
                                        {
                                            if (x < minX) minX = x;
                                            if (x > maxX) maxX = x;
                                            if (y < minY) minY = y;
                                            if (y > maxY) maxY = y;
                                        }
                                    }
                                }

                                if (maxX >= minX && maxY >= minY)
                                {
                                    int tw = maxX - minX + 1;
                                    int th = maxY - minY + 1;
                                    using var cropBmp = new System.Drawing.Bitmap(tw, th, PixelFormat.Format32bppArgb);
                                    using (var g2 = System.Drawing.Graphics.FromImage(cropBmp))
                                    {
                                        g2.DrawImage(bmp, new System.Drawing.Rectangle(0, 0, tw, th), new System.Drawing.Rectangle(minX, minY, tw, th), System.Drawing.GraphicsUnit.Pixel);
                                    }

                                    using var tmplMat = BitmapConverter.ToMat(cropBmp);
                                    using var grayMat = new Mat();
                                    Cv2.CvtColor(tmplMat, grayMat, ColorConversionCodes.BGR2GRAY);

                                    var normMat = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
                                    double scale = 26.0 / Math.Max(tw, th);
                                    int targetW = Math.Clamp((int)Math.Round(tw * scale), 2, 28);
                                    int targetH = Math.Clamp((int)Math.Round(th * scale), 2, 28);

                                    using var resized = new Mat();
                                    Cv2.Resize(grayMat, resized, new OpenCvSharp.Size(targetW, targetH), interpolation: InterpolationFlags.Area);

                                    int ox = (32 - targetW) / 2;
                                    int oy = (32 - targetH) / 2;
                                    using var roi = new Mat(normMat, new Rect(ox, oy, targetW, targetH));
                                    resized.CopyTo(roi);

                                    dict[r].Add(normMat);
                                    if (r == Rank.Ten && sToRender == "10")
                                    {
                                        // 세로형 테이블의 좁은 10 글리프도 두 자리 전체로 비교합니다.
                                        foreach (double widthScale in new[] { .60, .75, .90 })
                                        {
                                            int condensedWidth = Math.Max(2, (int)Math.Round(targetW * widthScale));
                                            var condensed = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
                                            using var condensedGlyph = new Mat();
                                            Cv2.Resize(grayMat, condensedGlyph, new OpenCvSharp.Size(condensedWidth, targetH), interpolation: InterpolationFlags.Area);
                                            using var condensedRoi = new Mat(condensed, new Rect((32 - condensedWidth) / 2, oy, condensedWidth, targetH));
                                            condensedGlyph.CopyTo(condensedRoi);
                                            dict[r].Add(condensed);
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
        }

        return dict;
    }

    private static Dictionary<Suit, List<Mat>> GenerateStandardSuitTemplates()
    {
        var dict = new Dictionary<Suit, List<Mat>>();
        string[] fontNames = { "Segoe UI Symbol", "Segoe UI", "Arial", "Lucida Sans Unicode" };
        var suits = Enum.GetValues<Suit>();

        foreach (var s in suits)
        {
            dict[s] = new List<Mat>();
            string symbolStr = s switch
            {
                Suit.Spades => "♠",
                Suit.Hearts => "♥",
                Suit.Diamonds => "♦",
                Suit.Clubs => "♣",
                _ => "♠"
            };

            foreach (var fontName in fontNames)
            {
                foreach (var style in new[] { System.Drawing.FontStyle.Bold, System.Drawing.FontStyle.Regular })
                foreach (int fontSize in new[] { 12, 14, 16, 18, 22 })
                {
                    try
                    {
                        using var font = new System.Drawing.Font(fontName, fontSize, style);
                        using var bmp = new System.Drawing.Bitmap(64, 64, PixelFormat.Format32bppArgb);
                        using (var g = System.Drawing.Graphics.FromImage(bmp))
                        {
                            g.Clear(System.Drawing.Color.Black);
                            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;
                            g.DrawString(symbolStr, font, System.Drawing.Brushes.White, 4, 4);
                        }

                        int minX = 64, maxX = 0, minY = 64, maxY = 0;
                        for (int y = 0; y < 64; y++)
                        {
                            for (int x = 0; x < 64; x++)
                            {
                                if (bmp.GetPixel(x, y).R > 100)
                                {
                                    if (x < minX) minX = x;
                                    if (x > maxX) maxX = x;
                                    if (y < minY) minY = y;
                                    if (y > maxY) maxY = y;
                                }
                            }
                        }

                        if (maxX >= minX && maxY >= minY)
                        {
                            int tw = maxX - minX + 1;
                            int th = maxY - minY + 1;
                            using var cropBmp = new System.Drawing.Bitmap(tw, th, PixelFormat.Format32bppArgb);
                            using (var g2 = System.Drawing.Graphics.FromImage(cropBmp))
                            {
                                g2.DrawImage(bmp, new System.Drawing.Rectangle(0, 0, tw, th), new System.Drawing.Rectangle(minX, minY, tw, th), System.Drawing.GraphicsUnit.Pixel);
                            }

                            using var tmplMat = BitmapConverter.ToMat(cropBmp);
                            using var grayMat = new Mat();
                            Cv2.CvtColor(tmplMat, grayMat, ColorConversionCodes.BGR2GRAY);

                            var normMat = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
                            double scale = 24.0 / Math.Max(tw, th);
                            int targetW = Math.Clamp((int)Math.Round(tw * scale), 2, 28);
                            int targetH = Math.Clamp((int)Math.Round(th * scale), 2, 28);

                            using var resized = new Mat();
                            Cv2.Resize(grayMat, resized, new OpenCvSharp.Size(targetW, targetH), interpolation: InterpolationFlags.Area);

                            int ox = (32 - targetW) / 2;
                            int oy = (32 - targetH) / 2;
                            using var roi = new Mat(normMat, new Rect(ox, oy, targetW, targetH));
                            resized.CopyTo(roi);

                            dict[s].Add(normMat);
                        }
                    }
                    catch { }
                }
            }
        }

        return dict;
    }

    private static double EstimatePotAmount(System.Drawing.Bitmap potBmp)
    {
        if (potBmp == null || potBmp.Width < 10 || potBmp.Height < 10) return 0.0;
        var res = PotRecognitionEngine.RecognizePot(potBmp);
        return res.Amount;
    }
}
