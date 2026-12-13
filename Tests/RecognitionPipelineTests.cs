using System.Drawing;
using System.Globalization;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Engine;
using PokerAssistant.Vision;

namespace PokerAssistant.Tests;

public static class RecognitionPipelineTests
{
    public static int RunAllTests()
    {
        int passed = 0, failed = 0;
        void Check(string name, Action test)
        {
            try { test(); Console.WriteLine($"[PASS] Recognition pipeline: {name}"); passed++; }
            catch (Exception ex) { Console.WriteLine($"[FAIL] Recognition pipeline: {name}: {ex.Message}"); failed++; }
        }

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var hero = new[] { new Card(Rank.Ace, Suit.Spades), new Card(Rank.King, Suit.Hearts) };
        Check("카드 캐시는 동일 픽셀만 재사용하고 한 픽셀·알파·크기 변경은 재검출", () =>
        {
            var cache = new CardRecognitionCache(); int calls = 0;
            var model = new CardModelState(true, true, true);
            CardRecognitionEngine.CardDetection Detect(Bitmap _) { calls++; return new(hero.ToList(), .99, true, "raw"); }
            using var image = new Bitmap(3, 2, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(image)) graphics.Clear(Color.White);
            cache.GetOrAdd(image, CardRegionRole.Hero, model, Detect);
            using var samePixels = (Bitmap)image.Clone();
            cache.GetOrAdd(samePixels, CardRegionRole.Hero, model, Detect);
            Require(calls == 1, "별도 캡처의 같은 픽셀을 재검출했습니다.");
            image.SetPixel(2, 1, Color.FromArgb(254, 255, 255));
            cache.GetOrAdd(image, CardRegionRole.Hero, model, Detect);
            Require(calls == 2, "끝 행의 한 픽셀 변경을 무시했습니다.");
            using var resized = new Bitmap(2, 3, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            for (int index = 0; index < 6; index++) resized.SetPixel(index % 2, index / 2, image.GetPixel(index % 3, index / 3));
            cache.GetOrAdd(resized, CardRegionRole.Hero, model, Detect);
            Require(calls == 3, "픽셀 배열이 같아도 다른 영역 크기를 재사용했습니다.");
            using var alpha = new Bitmap(3, 2, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            for (int y = 0; y < 2; y++) for (int x = 0; x < 3; x++) alpha.SetPixel(x, y, image.GetPixel(x, y));
            cache.GetOrAdd(alpha, CardRegionRole.Hero, model, Detect);
            Require(calls == 3, "색상이 동일한 24/32비트 이미지의 행 패딩을 픽셀로 취급했습니다.");
            alpha.SetPixel(0, 0, Color.FromArgb(254, 255, 255, 255));
            cache.GetOrAdd(alpha, CardRegionRole.Hero, model, Detect);
            Require(calls == 4, "투명도 변경을 무시했습니다.");
        });
        Check("카드 캐시는 Hero·Board 역할과 모델 준비 상태를 구분", () =>
        {
            var cache = new CardRecognitionCache(); int calls = 0; using var image = new Bitmap(3, 2);
            CardRecognitionEngine.CardDetection Detect(Bitmap _) { calls++; return new(hero.ToList(), .99, true, "raw"); }
            var states = new[] { new CardModelState(false, false, false), new CardModelState(true, false, false),
                new CardModelState(true, true, false), new CardModelState(true, true, true), new CardModelState(true, false, true) };
            foreach (var state in states) cache.GetOrAdd(image, CardRegionRole.Hero, state, Detect);
            cache.GetOrAdd(image, CardRegionRole.Hero, states[^1], Detect);
            cache.GetOrAdd(image, CardRegionRole.Board, states[^1], Detect);
            Require(calls == states.Length + 1, "역할이나 모델 상태가 다른 검출을 재사용했습니다.");
        });
        Check("카드 캐시는 검출 원본과 호출자가 변경한 목록을 내부에 공유하지 않음", () =>
        {
            var cache = new CardRecognitionCache(); using var image = new Bitmap(3, 2);
            var raw = new CardRecognitionEngine.CardDetection(hero.ToList(), .93, true, "진단 보존"); int calls = 0;
            CardRecognitionEngine.CardDetection Detect(Bitmap _) { calls++; return raw; }
            var model = new CardModelState(true, true, true);
            var first = cache.GetOrAdd(image, CardRegionRole.Hero, model, Detect);
            raw.Cards.Clear(); first.Cards.Clear();
            var second = cache.GetOrAdd(image, CardRegionRole.Hero, model, Detect);
            Require(calls == 1 && second.Cards.SequenceEqual(hero) && second.Confidence == .93 && second.IsComplete &&
                second.Diagnostics == "진단 보존", "목록 변경으로 캐시 검출 또는 메타데이터가 손상됐습니다.");
            second.Cards.RemoveAt(0);
            Require(cache.GetOrAdd(image, CardRegionRole.Hero, model, Detect).Cards.SequenceEqual(hero), "반환 목록이 내부 목록과 공유됩니다.");
        });
        Check("카드 캐시는 용량을 제한하고 Reset 중 진행된 검출을 재삽입하지 않음", () =>
        {
            var cache = new CardRecognitionCache(capacity: 2); int calls = 0; var model = new CardModelState(true, true, true);
            using var a = new Bitmap(3, 2); using var b = new Bitmap(3, 2); using var c = new Bitmap(3, 2);
            a.SetPixel(0, 0, Color.Red); b.SetPixel(0, 0, Color.Green); c.SetPixel(0, 0, Color.Blue);
            CardRecognitionEngine.CardDetection Detect(Bitmap _) { calls++; return new(hero.ToList(), .99, true, "raw"); }
            cache.GetOrAdd(a, CardRegionRole.Hero, model, Detect); cache.GetOrAdd(b, CardRegionRole.Hero, model, Detect);
            cache.GetOrAdd(a, CardRegionRole.Hero, model, Detect); cache.GetOrAdd(c, CardRegionRole.Hero, model, Detect);
            cache.GetOrAdd(b, CardRegionRole.Hero, model, Detect);
            Require(calls == 4 && cache.Count == 2, "최근 사용 순서 또는 캐시 용량 제한이 적용되지 않았습니다.");
            cache.Reset();
            cache.GetOrAdd(a, CardRegionRole.Hero, model, crop => { cache.Reset(); return Detect(crop); });
            Require(cache.Count == 0, "Reset 이전에 시작한 검출을 다시 저장했습니다.");
            cache.GetOrAdd(a, CardRegionRole.Hero, model, Detect);
            Require(calls == 6 && cache.Count == 1, "Reset 뒤 같은 이미지의 검출을 다시 수행하지 않았습니다.");
        });
        Check("캐시된 원시 카드는 새 캡처 합의를 유지하며 중복·오래된 시각을 새 프레임으로 바꾸지 않음", () =>
        {
            var cache = new CardRecognitionCache(); using var image = new Bitmap(3, 2); int calls = 0;
            var model = new CardModelState(true, true, true);
            DateTime now = new(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc);
            var tracker = new TableStateTracker(utcNow: () => now);
            TableState Observe()
            {
                var detection = cache.GetOrAdd(image, CardRegionRole.Hero, model,
                    _ => { calls++; return new(hero.ToList(), .99, true, "raw"); });
                return new TableState { HeroCards = detection.Cards, BoardCards = Array.Empty<Card>(), CardConfidence = detection.Confidence,
                    ObservedAtUtc = now, ContextConfidence = .99, PotSize = 100, CallAmount = 0, HeroStack = 200,
                    HeroPosition = Position.BTN, OpponentCount = 1 };
            }
            var first = Observe();
            Require(!tracker.Update(first).IsStable && !tracker.Update(Observe()).IsStable && calls == 1,
                "같은 캡처 시각의 캐시 hit만으로 카드 합의를 채웠습니다.");
            now = now.AddMilliseconds(200); var fresh = Observe(); var confirmed = tracker.Update(fresh);
            Require(confirmed.IsStable && confirmed.ObservedAtUtc == now && first.ObservedAtUtc != now && calls == 1,
                "독립된 최신 캡처의 캐시 hit가 합의에 반영되지 않았습니다.");
            now = now.AddSeconds(6);
            Require(!tracker.Update(fresh).IsStable, "캐시가 오래된 캡처의 시각을 갱신했습니다.");
            Require(!tracker.Update(Observe()).IsStable, "오래된 합의가 새 캡처 한 번으로 복구됐습니다.");
            now = now.AddMilliseconds(200);
            Require(tracker.Update(Observe()).IsStable && calls == 1, "캐시 재사용 뒤 독립 프레임 합의가 복구되지 않았습니다.");
        });
        Check("카드 배열 분석은 이미 취소된 요청을 계산 전에 중단", () =>
            ExpectCanceled(() => MonteCarloSimulator.Run(hero, Array.Empty<Card>(), simulations: 5000,
                cancellationToken: canceled.Token), canceled.Token));
        Check("테이블 상태 분석도 이미 취소된 요청을 계산 전에 중단", () =>
            ExpectCanceled(() => MonteCarloSimulator.Run(new TableState { HeroCards = hero, OpponentCount = 1 },
                simulations: 5000, cancellationToken: canceled.Token), canceled.Token));
        Check("진행 중인 큰 시뮬레이션도 취소하면 중단", () =>
        {
            using var pending = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
            ExpectCanceled(() => MonteCarloSimulator.Run(hero, Array.Empty<Card>(), simulations: 1_000_000,
                cancellationToken: pending.Token), pending.Token);
        });

        using var frame = new Bitmap(200, 100);
        using (var graphics = Graphics.FromImage(frame)) graphics.Clear(Color.DarkBlue);
        GameProfile Profile(bool callEnabled) => new()
        {
            PotRegion = new(0, 0, .2f, .2f), ActionButtonsOcrEnabled = false,
            CallAmountRegion = new() { Enabled = callEnabled, Bounds = new(.4f, 0, .2f, .2f) }
        };

        Check("미설정 ROI는 OCR 실패와 구분하고 보정 위치 안내", () =>
        {
            using var reader = new TableContextRecognitionService(_ => new OcrTextResult("100", .95));
            var state = reader.Recognize(frame, Profile(callEnabled: false));
            var call = reader.LastReadouts.Single(readout => readout.Name == "콜 금액");
            string report = RecognitionDiagnostics.Describe(state, reader.LastReadouts, "카드 테스트");
            Require(!call.Enabled && call.Status == "영역 미설정" && state.CallAmount == null,
                "미보정 영역을 읽은 것으로 표시했습니다.");
            Require(report.Contains("콜 금액: 영역 미설정") && report.Contains("상황/좌석 영역 보정에서 지정"),
                "미보정 영역 안내가 없습니다.");
        });
        Check("활성 ROI의 빈 OCR 원문은 미설정 영역과 구분하여 노출", () =>
        {
            using var reader = new TableContextRecognitionService(_ => new OcrTextResult("", .9));
            var state = reader.Recognize(frame, Profile(callEnabled: true));
            var call = reader.LastReadouts.Single(readout => readout.Name == "콜 금액");
            string report = RecognitionDiagnostics.Describe(state, reader.LastReadouts, "카드 테스트");
            Require(call.Enabled && call.Text == "" && call.Status == "인식 미확정" && state.CallAmount == null,
                "빈 원문을 정상 금액 또는 미보정으로 처리했습니다.");
            Require(report.Contains("콜 금액: 인식 미확정") && report.Contains("원문 []") &&
                report.Contains("확인 필요: 콜 금액 OCR 미확정"), "빈 원문 또는 재확인 사유가 없습니다.");
        });
        Check("낮은 신뢰도 OCR의 원문·확률을 보존하고 금액으로 사용하지 않음", () =>
        {
            const double confidence = .1;
            using var reader = new TableContextRecognitionService(_ => new OcrTextResult("CALL 10", confidence));
            var state = reader.Recognize(frame, Profile(callEnabled: true));
            var call = reader.LastReadouts.Single(readout => readout.Name == "콜 금액");
            string report = RecognitionDiagnostics.Describe(state, reader.LastReadouts, "카드 테스트");
            Require(call.Enabled && call.Status == "인식 미확정" && call.Confidence == confidence && state.CallAmount == null,
                "신뢰도가 부족한 금액을 확정했습니다.");
            Require(report.Contains("원문 [CALL 10]") && report.Contains(confidence.ToString("P0", CultureInfo.CurrentCulture)),
                "재보정에 필요한 OCR 원문 또는 신뢰도가 없습니다.");
        });
        Check("상태 경고와 카드 상세를 함께 표시하고 반복 경고는 한 번만 표시", () =>
        {
            const string warning = "내 카드와 보드에 중복 카드가 있습니다.";
            var state = new TableState { Warnings = new[] { warning, warning, "최신 화면을 다시 캡처하세요." } };
            string report = RecognitionDiagnostics.Describe(state, Array.Empty<OcrRegionReadout>(), "C1: 무늬 미확정");
            Require(report.Split("확인 필요: " + warning).Length == 2 &&
                report.Contains("확인 필요: 최신 화면을 다시 캡처하세요.") && report.Contains("카드 상세: C1: 무늬 미확정"),
                "중복 경고가 남거나 카드 인식 상세가 사라졌습니다.");
        });
        Check("실행 금액 OCR은 화면 프레임의 진단 원문을 변경하지 않음", () =>
        {
            using var reader = new TableContextRecognitionService(_ => new OcrTextResult("100", .95));
            reader.Recognize(frame, Profile(callEnabled: true));
            var original = reader.LastReadouts.ToArray();
            reader.ReadConfiguredText(frame, new() { Enabled = true, Bounds = new(0, 0, .2f, .2f) });
            Require(reader.LastReadouts.SequenceEqual(original), "다른 캡처의 검증 원문이 섞였습니다.");
        });
        Check("자동 대상 선택은 WPL 로비·웹 안내보다 실제 홀덤 테이블 우선", () =>
        {
            int table = TargetWindowPriority.Score("[WPLPoker] [홀덤] 5만, 1000/2000 - 홀덤 피쉬 [44]");
            Require(table > TargetWindowPriority.Score("[WPLPoker] WPL") &&
                table > TargetWindowPriority.Score("대한민국 대표 홀덤 게임 - WPL - Chrome") &&
                table > TargetWindowPriority.Score("WPL"), "로비·브라우저가 실제 테이블보다 우선했습니다.");
        });
        Console.WriteLine($"=== Recognition pipeline: {passed} passed, {failed} failed; live capture/input 0 ===");
        return failed;
    }

    private static void ExpectCanceled(Action operation, CancellationToken expected)
    {
        try { operation(); }
        catch (OperationCanceledException ex) when (ex.CancellationToken == expected) { return; }
        throw new InvalidOperationException("취소된 요청이 계산 결과로 반환되었습니다.");
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
