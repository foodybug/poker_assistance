using System.IO;
using System.IO.Compression;
using System.Text.Json;
using PokerAssistant.Agent;
using PokerAssistant.Core;
using PokerAssistant.Engine;

namespace PokerAssistant.Tests;

public static class ImitationLearningTests
{
    public static int RunAllTests()
    {
        int failed = 0, passed = 0;
        string temporary = Path.Combine(Path.GetTempPath(), "poker-imitation-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        void Check(string name, Func<bool> test)
        {
            try { if (!test()) throw new InvalidOperationException("검증 조건 불일치"); passed++; Console.WriteLine($"[PASS] Imitation: {name}"); }
            catch (Exception exception) { failed++; Console.WriteLine($"[FAIL] Imitation: {name}: {exception.Message}"); }
        }
        try
        {
            Check("카드 순서·전체 무늬 이름 변경에 특징 불변", () =>
            {
                var state = State() with { HeroCards = Cards("As Qs"), BoardCards = Cards("7s 7h 2d") };
                Card Rotate(Card card) => card with { Suit = (Suit)(((int)card.Suit + 1) % 4) };
                var reordered = state with { HeroCards = state.HeroCards.Reverse().Select(Rotate).ToArray(), BoardCards = state.BoardCards.Reverse().Select(Rotate).ToArray() };
                return DecisionFeatures.TryCreate(state, out var a, out _) && DecisionFeatures.TryCreate(reordered, out var b, out _) && a.Features.SequenceEqual(b.Features);
            });
            Check("콜·체크·스택 초과·최소 레이즈 합법성", () =>
                !DecisionFeatures.TryValidateAction(State(), PlayerActionType.Check, 0, out _) &&
                !DecisionFeatures.TryValidateAction(State() with { CallAmount = 0 }, PlayerActionType.Call, 0, out _) &&
                !DecisionFeatures.TryValidateAction(State(), PlayerActionType.Raise, 15, out _) &&
                !DecisionFeatures.TryValidateAction(State(), PlayerActionType.Raise, 2000, out _) &&
                !DecisionFeatures.TryValidateAction(State(), PlayerActionType.Bet, 30, out _) &&
                DecisionFeatures.TryValidateAction(State(), PlayerActionType.Raise, 30, out _));
            Check("이전 스트리트 다자 올인 합법성 보류", () =>
                !DecisionFeatures.TryValidateAction(State() with { BoardCards = Cards("Qs 7h 2d"), OpponentCount = 2,
                    ActionHistory = new[] { new ActionObservation(1, PlayerActionType.AllIn, 100, GameStreet.Preflop, DateTime.UnixEpoch) } }, PlayerActionType.Call, 10, out _));
            using (var sparse = new ImitationLearningService(Path.Combine(temporary, "sparse")))
            {
                Check("적은 사례는 모델 생성·실행 보류", () => !sparse.Train(Data().Take(19).ToArray(), Profile).Success && !sparse.Predict(State(), Profile).CanExecute);
                Check("한 행동 클래스 및 극소수 두 번째 클래스 거부", () =>
                {
                    var only = Data().Where(p => p.Action == PlayerActionType.Call).ToArray();
                    var minority = only.Concat(Data().Where(p => p.Action == PlayerActionType.Fold).Take(1)).ToArray();
                    return !sparse.Train(only, Profile).Success && !sparse.Train(minority, Profile).Success;
                });
            }
            string mainDirectory = Path.Combine(temporary, "main");
            using var service = new ImitationLearningService(mainDirectory);
            var data = Data();
            var contaminated = data.Concat(data.Select(p => p with { Id = Guid.NewGuid(), Source = PlaySource.Agent }))
                .Concat(data.Select(p => p with { Id = Guid.NewGuid(), Source = PlaySource.Simulation }))
                .Concat(data.Select(p => p with { Id = Guid.NewGuid(), Confirmation = PlayConfirmation.Pending }))
                .Concat(data.Select(p => p with { Id = Guid.NewGuid(), Confirmation = PlayConfirmation.Rejected }))
                .Concat(data.Select(p => p with { Id = Guid.NewGuid(), ProfileName = "다른 프로필" })).ToArray();
            TrainingReport report = service.Train(contaminated, Profile);
            Check("확정 본인 HumanClick/ManualLabel만 학습하고 After는 무시", () => report.Success && report.TrainingCount == 40);
            Check("세션 단위 holdout 평가와 학습/실전 구분", () => report.ValidationCount == 10 && report.ValidationAccuracy >= .9 && report.Message.Contains("실전"));
            Check("충분히 유사한 본인 Call 행동 예측", () =>
            {
                var prediction = service.Predict(State(), Profile);
                return prediction.CanExecute && prediction.Action == PlayerActionType.Call && prediction.Amount == 10 && prediction.SupportingExamples >= 5 && prediction.Confidence >= .8;
            });
            Check("확정 본인 Fold 행동도 별도 클래스 예측", () =>
            {
                var prediction = service.Predict(State() with { HeroCards = Cards("7c 2d") }, Profile);
                return prediction.CanExecute && prediction.Action == PlayerActionType.Fold && prediction.Amount == 0;
            });
            Check("동일 BB·팟 비율의 금액 스케일 변경 허용", () =>
            {
                var prediction = service.Predict(Scaled(), Profile);
                return prediction.CanExecute && prediction.Action == PlayerActionType.Call && prediction.Amount == 20;
            });
            Check("관측하지 않은 포지션·프로필은 보류", () => !service.Predict(State() with { HeroPosition = Position.UTG }, Profile).CanExecute && !service.Predict(State(), "다른 프로필").CanExecute);
            Check("SPR 컨텍스트 외삽은 보류", () => !service.Predict(State() with { HeroStack = 1_000_000, EffectiveStack = 1_000_000 }, Profile).CanExecute);
            Check("오래된 프레임과 미확정 내 차례 보류", () =>
                !service.Predict(State() with { ObservedAtUtc = DateTime.UtcNow.AddSeconds(-10) }, Profile).CanExecute &&
                !service.Predict(State() with { IsHeroTurn = false }, Profile).CanExecute);
            Check("스키마·모델·메타데이터를 단일 원자적 묶음으로 저장", () => Directory.GetFiles(mainDirectory, "*.paimodel").Length == 1 && Directory.GetFiles(mainDirectory, "*.tmp").Length == 0);
            Check("재시작 Load 후 동일 모델/행동 복원", () =>
            {
                using var loaded = new ImitationLearningService(mainDirectory);
                var prediction = loaded.Predict(State(), Profile);
                return loaded.LastLoadErrors.Count == 0 && prediction.CanExecute && prediction.Action == PlayerActionType.Call && prediction.ModelId == report.ModelId;
            });
            Check("동시 예측을 직렬 보호하여 클래스/금액 혼합 방지", () =>
            {
                int bad = 0;
                Parallel.For(0, 12, _ => { var prediction = service.Predict(State(), Profile); if (!prediction.CanExecute || prediction.Action != PlayerActionType.Call || prediction.Amount != 10) Interlocked.Increment(ref bad); });
                return bad == 0;
            });
            Check("재학습 실패 시 기존 저장 모델 보존", () => !service.Train(data.Take(2).ToArray(), Profile).Success && service.Predict(State(), Profile).ModelId == report.ModelId);
            string bundle = Directory.GetFiles(mainDirectory, "*.paimodel").Single();
            byte[] goodBundle = File.ReadAllBytes(bundle);
            Check("손상된 묶음은 예외 전파 없이 로드/실행 보류", () =>
            {
                try
                {
                    File.WriteAllText(bundle, "broken");
                    using var loaded = new ImitationLearningService(mainDirectory);
                    return loaded.LastLoadErrors.Count == 1 && !loaded.Predict(State(), Profile).CanExecute;
                }
                finally { File.WriteAllBytes(bundle, goodBundle); }
            });
            Check("알 수 없는 모델 스키마 버전 거부", () =>
            {
                try
                {
                    using (var archive = ZipFile.Open(bundle, ZipArchiveMode.Update))
                    {
                        var old = archive.GetEntry("metadata.json")!;
                        ImitationLearningService.ModelMetadata metadata;
                        using (var input = old.Open()) metadata = JsonSerializer.Deserialize<ImitationLearningService.ModelMetadata>(input)!;
                        old.Delete(); metadata.FeatureVersion++;
                        using var output = archive.CreateEntry("metadata.json").Open(); JsonSerializer.Serialize(output, metadata);
                    }
                    using var loaded = new ImitationLearningService(mainDirectory);
                    return loaded.LastLoadErrors.Count == 1 && !loaded.Predict(State(), Profile).CanExecute;
                }
                finally { File.WriteAllBytes(bundle, goodBundle); }
            });
            Check("폐기된 서비스는 예측 거부", () =>
            {
                var disposed = new ImitationLearningService(mainDirectory); disposed.Dispose();
                try { disposed.Predict(State(), Profile); return false; } catch (ObjectDisposedException) { return true; }
            });
            using (var unvalidated = new ImitationLearningService(Path.Combine(temporary, "no-holdout")))
            {
                var sameHand = Data().Select(p => p with { SessionId = Guid.Parse("00000001-0000-0000-0000-000000000000"), HandId = "same-hand" }).ToArray();
                var noValidation = unvalidated.Train(sameHand, Profile);
                Check("동일 핸드 반복을 독립 검증으로 가장하지 않음", () => noValidation.Success && noValidation.ValidationAccuracy == null && noValidation.ValidationCount == 0 && !unvalidated.Predict(State(), Profile).CanExecute);
            }
            using (var sizing = new ImitationLearningService(Path.Combine(temporary, "sizing")))
            {
                var labels = Data().Select(p => p.Action == PlayerActionType.Call ? p with { Action = PlayerActionType.Raise, Amount = 30 } : p).ToArray();
                var sizingReport = sizing.Train(labels, Profile);
                Check("레이즈 추가 투입액을 BB 정규화 유사사례 median으로 예측", () =>
                {
                    var prediction = sizing.Predict(Scaled(), Profile);
                    return sizingReport.Success && prediction.CanExecute && prediction.Action == PlayerActionType.Raise && Math.Abs(prediction.Amount!.Value - 60) < .001;
                });
            }
            int supportFailures = RunSupportCountTests();
            failed += supportFailures; passed += 2 - supportFailures;
            int foldFailures = RunFreeFoldTest();
            failed += foldFailures; passed += 1 - foldFailures;
        }
        finally
        {
            string full = Path.GetFullPath(temporary), tempRoot = Path.GetFullPath(Path.GetTempPath());
            if (!tempRoot.EndsWith(Path.DirectorySeparatorChar)) tempRoot += Path.DirectorySeparatorChar;
            if (full.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
        Console.WriteLine($"=== Imitation learning: {passed} passed, {failed} failed ===");
        return failed;
    }

    public static int RunSupportCountTests()
    {
        int failed = 0;
        string directory = Path.Combine(Path.GetTempPath(), "poker-imitation-support-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var small = new ImitationLearningService(Path.Combine(directory, "small"));
            var twenty = Data().Take(20).Select((p, i) => p with { SessionId = new Guid(i / 4 + 1, 0, 0, new byte[8]) }).ToArray();
            var report = small.Train(twenty, Profile);
            var prediction = small.Predict(State(), Profile);
            if (!report.Success || !prediction.CanExecute || prediction.TrainingExamples != 20 || prediction.SupportingExamples != 10)
            { failed++; Console.WriteLine($"[FAIL] Imitation: 전체 학습20/행동별 지지10 분리: {report.Message} / {prediction.Reason}"); }
            else Console.WriteLine("[PASS] Imitation: 전체 학습20과 행동별 지지10을 구분하여 실행 가능");
            using var large = new ImitationLearningService(Path.Combine(directory, "large"));
            var seed = Data();
            DateTime start = DateTime.UtcNow.AddMinutes(-10);
            var many = Enumerable.Range(0, 120).Select(i => seed[i % seed.Length] with
            {
                Id = Guid.NewGuid(), SessionId = new Guid(i / 20 + 1, 0, 0, new byte[8]), HandId = $"many-{i}",
                RecordedAtUtc = start.AddSeconds(i), Before = seed[i % seed.Length].Before with { ObservedAtUtc = start.AddSeconds(i).AddMilliseconds(-100) }
            }).ToArray();
            var manyReport = large.Train(many, Profile, minimumExamples: 50);
            var supported = large.Predict(State(), Profile);
            if (!manyReport.Success || !supported.CanExecute || supported.TrainingExamples != 120 || supported.SupportingExamples != 60)
            { failed++; Console.WriteLine($"[FAIL] Imitation: 근접 전체 지지60 집계: {manyReport.Message} / {supported.Reason}"); }
            else Console.WriteLine("[PASS] Imitation: 가까운20개 추정과 별도로 전체 근접 동일행동60개 집계");
        }
        catch (Exception exception) { failed++; Console.WriteLine($"[FAIL] Imitation: 지지 사례 수 검사: {exception.Message}"); }
        finally { DeleteTestDirectory(directory); }
        return failed;
    }

    public static int RunFreeFoldTest()
    {
        string directory = Path.Combine(Path.GetTempPath(), "poker-imitation-freefold-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var service = new ImitationLearningService(directory);
            var data = Data().Select(p => p with
            {
                Before = p.Before with { CallAmount = 0, LastOpponentAction = PlayerActionType.Check, OpponentBetAmount = 0 },
                Action = p.Action == PlayerActionType.Call ? PlayerActionType.Check : PlayerActionType.Fold, Amount = 0
            }).ToArray();
            var report = service.Train(data, Profile);
            var state = State() with { HeroCards = Cards("7c 2d"), CallAmount = 0, LastOpponentAction = PlayerActionType.Check, OpponentBetAmount = 0 };
            var prediction = service.Predict(state, Profile);
            if (!DecisionFeatures.TryValidateAction(state, PlayerActionType.Fold, 0, out _) ||
                DecisionFeatures.TryValidateAction(state, PlayerActionType.Fold, 1, out _) || !report.Success ||
                !prediction.CanExecute || prediction.Action != PlayerActionType.Fold || prediction.Amount != 0)
                throw new InvalidOperationException($"{report.Message} / {prediction.Reason}");
            Console.WriteLine("[PASS] Imitation: 무료 Fold 본인 선택도 수익성 교정 없이 모방하고 비용 있는 Fold는 거부");
            return 0;
        }
        catch (Exception exception) { Console.WriteLine($"[FAIL] Imitation: 무료 Fold 모방: {exception.Message}"); return 1; }
        finally { DeleteTestDirectory(directory); }
    }

    private static void DeleteTestDirectory(string directory)
    {
        string full = Path.GetFullPath(directory), tempRoot = Path.GetFullPath(Path.GetTempPath());
        if (!tempRoot.EndsWith(Path.DirectorySeparatorChar)) tempRoot += Path.DirectorySeparatorChar;
        if (full.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(full)) Directory.Delete(full, recursive: true);
    }

    private const string Profile = "WPL 6인 본인 기록";
    private static RecordedPlay[] Data()
    {
        DateTime start = DateTime.UtcNow.AddMinutes(-10);
        return Enumerable.Range(0, 40).Select(i =>
        {
            bool strong = i % 2 == 0;
            DateTime at = start.AddSeconds(i);
            return new RecordedPlay
            {
                SessionId = new Guid(i / 10 + 1, 0, 0, new byte[8]), HandId = $"hand-{i}", ProfileName = Profile,
                RecordedAtUtc = at, Before = State() with { HeroCards = strong ? Cards("As Ah") : Cards("7c 2d"), ObservedAtUtc = at.AddMilliseconds(-100) },
                After = new TableState { PotSize = double.NaN, HeroCards = Cards("2s 2s") },
                Action = strong ? PlayerActionType.Call : PlayerActionType.Fold, Amount = strong ? 10 : 0,
                Source = i % 3 == 0 ? PlaySource.ManualLabel : PlaySource.HumanClick, Confirmation = PlayConfirmation.Confirmed
            };
        }).ToArray();
    }
    private static TableState State() => new()
    {
        HeroCards = Cards("As Ah"), BoardCards = Array.Empty<Card>(), PotSize = 100, CallAmount = 10,
        HeroStack = 1000, EffectiveStack = 1000, HeroCommittedBet = 0, BigBlind = 2, HeroPosition = Position.BTN,
        OpponentCount = 1, LastOpponentAction = PlayerActionType.Bet, OpponentBetAmount = 10,
        IsStable = true, IsHeroTurn = true, CardConfidence = 1, ContextConfidence = 1, ObservedAtUtc = DateTime.UtcNow
    };
    private static TableState Scaled() => State() with { PotSize = 200, CallAmount = 20, HeroStack = 2000, EffectiveStack = 2000, BigBlind = 4, OpponentBetAmount = 20 };
    private static Card[] Cards(string value) => value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => Card.TryParse(s)!.Value).ToArray();
}
