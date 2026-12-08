using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.ML;
using Microsoft.ML.Data;
using PokerAssistant.Core;

namespace PokerAssistant.Agent;

/// <summary>확정된 본인 행동을 모방합니다. 수익 최적화, GTO, 실전 성능 검증을 제공하지 않습니다.</summary>
public sealed class ImitationLearningService : IDisposable
{
    private const int BundleVersion = 1;
    private const int MinimumClassExamples = 3;
    private const int MinimumSupportingExamples = 5;
    private const double MinimumSimilarity = .8;
    private const double MinimumConfidence = .8;
    private const double MinimumHoldoutAccuracy = .65;
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly MLContext _ml = new(seed: 151);
    private readonly Dictionary<string, LoadedModel> _models = new(StringComparer.Ordinal);
    private string[] _loadErrors = Array.Empty<string>();
    private bool _disposed;

    public IReadOnlyList<string> LastLoadErrors { get { lock (_gate) return _loadErrors.ToArray(); } }

    public ImitationLearningService(string modelDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        _directory = Path.GetFullPath(modelDirectory);
        Load();
    }

    public TrainingReport Train(IReadOnlyList<RecordedPlay> plays, string profileName, int minimumExamples = 20)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (plays == null || string.IsNullOrWhiteSpace(profileName) || minimumExamples < 1)
                return Failure("학습 기록·프로필·최소 사례 수를 확인하세요.");
            profileName = profileName.Trim();
            int minimum = Math.Max(20, minimumExamples);
            var samples = CollectExamples(plays, profileName).OrderBy(s => s.AtUtc).TakeLast(50_000).ToArray();
            if (samples.Length < minimum)
                return Failure($"확정된 HumanClick/ManualLabel의 유효 사례가 {samples.Length}개입니다. 최소 {minimum}개가 필요합니다. Agent/Simulation/Pending/Rejected 기록은 제외했습니다.", samples.Length);
            var classes = samples.GroupBy(s => s.Action).ToArray();
            if (classes.Length < 2 || classes.Any(c => c.Count() < MinimumClassExamples))
                return Failure($"최소 두 행동 클래스와 클래스마다 {MinimumClassExamples}개 이상의 사례가 필요합니다.", samples.Length);
            LoadedModel? next = null;
            try
            {
                var evaluation = EvaluateHoldout(samples, minimum);
                var fit = Fit(samples);
                byte[] modelBytes;
                using (var stream = new MemoryStream()) { _ml.Model.Save(fit.Model, fit.Schema, stream); modelBytes = stream.ToArray(); }
                var metadata = new ModelMetadata
                {
                    Version = BundleVersion, FeatureSchema = DecisionFeatures.SchemaId,
                    FeatureVersion = DecisionFeatures.SchemaVersion, FeatureCount = DecisionFeatures.FeatureCount,
                    ProfileName = profileName, ModelId = Guid.NewGuid().ToString("N"), TrainedAtUtc = DateTime.UtcNow,
                    MinimumExamples = minimum, Labels = fit.Labels, Examples = samples,
                    ValidationCount = evaluation.Count, ValidationAccuracy = evaluation.Accuracy,
                    EvaluationMethod = evaluation.Method, ModelSha256 = Convert.ToHexString(SHA256.HashData(modelBytes))
                };
                next = CreateLoaded(fit.Model, metadata);
                SaveAtomically(metadata, modelBytes);
                if (_models.Remove(profileName, out var old)) old.Dispose();
                _models[profileName] = next;
                next = null;
                string validation = evaluation.Accuracy.HasValue
                    ? $"{evaluation.Method} {evaluation.Count}개 정확도 {evaluation.Accuracy:P1}. 분리 평가 후 전체 사례로 다시 학습했습니다."
                    : $"분리 평가 불가: {evaluation.Method}. 정확도는 미확인(null)이며 실행을 보류합니다.";
                return new TrainingReport
                {
                    Success = true, ModelId = metadata.ModelId, TrainingCount = samples.Length,
                    ValidationCount = evaluation.Count, ValidationAccuracy = evaluation.Accuracy, TrainedAtUtc = metadata.TrainedAtUtc,
                    Message = $"행동 모방 모델을 저장했습니다. {validation} 학습 성공은 수익성·실전 성능 검증을 뜻하지 않습니다."
                };
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                next?.Dispose();
                return Failure($"모델 학습/저장 실패: {exception.Message}. 기존에 저장된 모델은 유지됩니다.", samples.Length);
            }
        }
    }

    public LearnedAction Predict(TableState state, string profileName)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrWhiteSpace(profileName) || !_models.TryGetValue(profileName.Trim(), out var model))
                return Abstain("이 프로필의 학습 모델이 없습니다.");
            LearnedAction Hold(string reason, double confidence = 0, double similarity = 0, int support = 0,
                IReadOnlyDictionary<PlayerActionType, double>? probabilities = null) =>
                Abstain(reason, model.Metadata.ModelId, confidence, similarity, support, probabilities) with { TrainingExamples = model.Metadata.Examples.Length };
            if (!DecisionFeatures.TryCreate(state, out var row, out string invalid)) return Hold(invalid);
            if (DateTime.UtcNow - state.ObservedAtUtc > TimeSpan.FromSeconds(5) || state.ObservedAtUtc - DateTime.UtcNow > TimeSpan.FromSeconds(1))
                return Hold("현재 프레임이 오래되었거나 시각을 확인할 수 없습니다.");
            try
            {
                var context = model.Metadata.Examples.Where(s => DecisionFeatures.SameContext(row.Features, s.Features)).ToArray();
                if (context.Length < MinimumSupportingExamples)
                    return Hold("현재 스트리트·포지션·상대 액션·정보 유무와 맞는 사례가 부족합니다.");
                if (DecisionFeatures.OutsideContext(row.Features, context.Select(s => s.Features).ToArray()))
                    return Hold("팟 오즈·SPR·BB 기준 금액이 학습한 컨텍스트 범위를 벗어났습니다.");
                var allNeighbors = context.Select(s => (Sample: s, Similarity: DecisionFeatures.Similarity(row.Features, s.Features)))
                    .Where(s => s.Similarity >= MinimumSimilarity).OrderByDescending(s => s.Similarity).ToArray();
                var neighbors = allNeighbors.Take(20).ToArray();
                double similarity = allNeighbors.Length == 0 ? 0 : allNeighbors[0].Similarity;
                if (allNeighbors.Length < MinimumSupportingExamples)
                    return Hold("유사한 본인 사례가 부족하여 모방 실행을 보류합니다.", similarity: similarity);
                // PredictionEngine은 thread-safe가 아니므로 이 서비스의 단일 잠금 안에서만 사용합니다.
                var output = model.Engine.Predict(row);
                var probabilities = Probabilities(output, model.Metadata.Labels);
                if (probabilities.Count == 0 || !Enum.TryParse<PlayerActionType>(output.PredictedLabel, out var action) || !probabilities.TryGetValue(action, out double probability))
                    return Hold("모델의 클래스 확률/스키마를 확인하지 못했습니다.");
                var sameAction = neighbors.Where(n => n.Sample.Action == action).ToArray();
                int supporting = allNeighbors.Count(n => n.Sample.Action == action);
                double agreement = sameAction.Sum(n => n.Similarity) / neighbors.Sum(n => n.Similarity);
                double confidence = Math.Min(probability, agreement);
                if (supporting < MinimumSupportingExamples || confidence < MinimumConfidence)
                    return Hold("모델 확률과 유사한 본인 사례의 행동 합의가 충분하지 않습니다.", confidence, similarity, supporting, probabilities);
                double? amount = PredictAmount(action, state, sameAction.Select(n => n.Sample).ToArray());
                if (!DecisionFeatures.TryValidateAction(state, action, amount, out string illegal))
                    return Hold($"예측 행동의 합법성 확인 실패: {illegal}", confidence, similarity, supporting, probabilities);
                if (model.Metadata.ValidationAccuracy is not double accuracy || model.Metadata.ValidationCount < 5)
                    return Hold("세션/핸드 단위 분리 검증이 없어 실행을 보류합니다. 학습 성공은 실전 검증이 아닙니다.", confidence, similarity, supporting, probabilities);
                if (accuracy < MinimumHoldoutAccuracy)
                    return Hold("분리 검증의 행동 모방 정확도가 실행 기준에 미치지 못합니다.", confidence, similarity, supporting, probabilities);
                return new LearnedAction
                {
                    Action = action, Amount = amount, Confidence = confidence, Similarity = similarity,
                    SupportingExamples = supporting, TrainingExamples = model.Metadata.Examples.Length, CanExecute = true, ModelId = model.Metadata.ModelId,
                    Probabilities = probabilities,
                    Reason = $"확정된 본인 행동 {supporting}개의 유사 사례 중 가까운 최대 20개로 합의/금액을 추정했습니다. {model.Metadata.EvaluationMethod} 정확도 {accuracy:P1}는 기록 재현 지표이며 수익성·실전 검증이 아닙니다."
                };
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { return Hold($"모델 예측 실패: {exception.Message}"); }
        }
    }

    public void Load()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var item in _models.Values) item.Dispose();
            _models.Clear();
            var errors = new List<string>();
            if (!Directory.Exists(_directory)) { _loadErrors = Array.Empty<string>(); return; }
            try
            {
                foreach (string file in Directory.EnumerateFiles(_directory, "*.paimodel", SearchOption.TopDirectoryOnly))
                {
                    LoadedModel? loaded = null;
                    try
                    {
                        using var archive = ZipFile.OpenRead(file);
                        var metadataEntry = archive.GetEntry("metadata.json") ?? throw new InvalidDataException("메타데이터가 없습니다.");
                        var modelEntry = archive.GetEntry("model.zip") ?? throw new InvalidDataException("ML 모델이 없습니다.");
                        if (metadataEntry.Length > 128 * 1024 * 1024 || modelEntry.Length > 32 * 1024 * 1024)
                            throw new InvalidDataException("모델 묶음이 허용 크기를 초과합니다.");
                        ModelMetadata metadata;
                        using (var input = metadataEntry.Open()) metadata = JsonSerializer.Deserialize<ModelMetadata>(input) ?? throw new InvalidDataException("메타데이터가 비어 있습니다.");
                        ValidateMetadata(metadata);
                        if (!string.Equals(Path.GetFileName(file), ProfileFileName(metadata.ProfileName), StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("프로필과 모델 파일명이 다릅니다.");
                        using var modelBuffer = new MemoryStream();
                        using (var input = modelEntry.Open()) input.CopyTo(modelBuffer);
                        byte[] bytes = modelBuffer.ToArray();
                        if (!string.Equals(metadata.ModelSha256, Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.Ordinal))
                            throw new InvalidDataException("모델과 메타데이터 해시가 다릅니다.");
                        modelBuffer.Position = 0;
                        var transformer = _ml.Model.Load(modelBuffer, out _);
                        loaded = CreateLoaded(transformer, metadata);
                        if (_models.Remove(metadata.ProfileName, out var old)) old.Dispose();
                        _models[metadata.ProfileName] = loaded;
                        loaded = null;
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    { loaded?.Dispose(); errors.Add($"{Path.GetFileName(file)}: {exception.Message}"); }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { errors.Add($"모델 디렉터리를 읽지 못했습니다: {exception.Message}"); }
            _loadErrors = errors.ToArray();
        }
    }

    private static IEnumerable<TrainingExample> CollectExamples(IReadOnlyList<RecordedPlay> plays, string profile)
    {
        foreach (var play in plays.Where(p => p != null).GroupBy(p => p.Id).Select(g => g.OrderByDescending(p => p.RecordedAtUtc).First()))
        {
            if (play.Confirmation != PlayConfirmation.Confirmed || play.Source is not (PlaySource.HumanClick or PlaySource.ManualLabel) ||
                !string.Equals(play.ProfileName?.Trim(), profile, StringComparison.Ordinal) || play.Before == null ||
                play.Before.ObservedAtUtc - play.RecordedAtUtc > TimeSpan.FromSeconds(1) ||
                !DecisionFeatures.TryCreate(play.Before, out var row, out _) ||
                !DecisionFeatures.TryValidateAction(play.Before, play.Action, play.Amount, out _)) continue;
            double? amount = play.Amount ?? (play.Action == PlayerActionType.Call ? play.Before.CallAmount : 0);
            double? potRatio = amount.HasValue ? amount.Value / play.Before.PotSize!.Value : null;
            double? bbRatio = amount.HasValue && play.Before.BigBlind.HasValue ? amount.Value / play.Before.BigBlind.Value : null;
            if (potRatio.HasValue && !double.IsFinite(potRatio.Value) || bbRatio.HasValue && !double.IsFinite(bbRatio.Value)) continue;
            yield return new TrainingExample
            {
                Features = row.Features, Action = play.Action, AtUtc = play.RecordedAtUtc,
                OriginalId = play.Id, Source = play.Source, Confirmation = play.Confirmation,
                SessionKey = play.SessionId == Guid.Empty ? "" : Hash(play.SessionId.ToString("N")),
                HandKey = string.IsNullOrWhiteSpace(play.HandId) ? "" : Hash($"{play.SessionId:N}|{play.HandId}"),
                AmountPotRatio = potRatio, AmountBbRatio = bbRatio
            };
        }
    }

    private (ITransformer Model, DataViewSchema Schema, string[] Labels) Fit(IReadOnlyList<TrainingExample> examples)
    {
        var rows = examples.OrderBy(s => s.Action.ToString(), StringComparer.Ordinal).Select(s =>
            new DecisionFeatures { Features = s.Features, Label = s.Action.ToString() }).ToArray();
        var data = _ml.Data.LoadFromEnumerable(rows);
        var pipeline = _ml.Transforms.Conversion.MapValueToKey("Label", "Label")
            .Append(_ml.Transforms.NormalizeMinMax("Features"))
            .Append(_ml.MulticlassClassification.Trainers.SdcaMaximumEntropy(labelColumnName: "Label", featureColumnName: "Features", maximumNumberOfIterations: 150))
            .Append(_ml.Transforms.Conversion.MapKeyToValue("PredictedLabel"));
        return (pipeline.Fit(data), data.Schema, rows.Select(r => r.Label).Distinct(StringComparer.Ordinal).ToArray());
    }

    private (int Count, double? Accuracy, string Method) EvaluateHoldout(TrainingExample[] samples, int minimum)
    {
        Func<TrainingExample, string> key;
        string method;
        if (samples.All(s => s.SessionKey.Length > 0) && samples.Select(s => s.SessionKey).Distinct().Count() >= 2)
        { key = s => s.SessionKey; method = "세션 단위 시간순 holdout"; }
        else if (samples.All(s => s.HandKey.Length > 0) && samples.Select(s => s.HandKey).Distinct().Count() >= 3)
        { key = s => s.HandKey; method = "핸드 단위 시간순 holdout"; }
        else return (0, null, "독립 세션/핸드 식별자가 부족합니다");
        var groups = samples.GroupBy(key).OrderBy(g => g.Max(s => s.AtUtc)).ThenBy(g => g.Key, StringComparer.Ordinal).ToArray();
        for (int held = 1; held < groups.Length; held++)
        {
            var validation = groups.TakeLast(held).SelectMany(g => g).ToArray();
            var training = groups.Take(groups.Length - held).SelectMany(g => g).ToArray();
            if (validation.Length < Math.Max(5, samples.Length / 5)) continue;
            if (validation.Length > samples.Length * .4 || training.Length < Math.Max(10, minimum / 2)) break;
            if (validation.Select(s => s.Action).Distinct().Count() < 2 || training.Select(s => s.Action).Distinct().Count() != samples.Select(s => s.Action).Distinct().Count() ||
                training.GroupBy(s => s.Action).Any(g => g.Count() < MinimumClassExamples)) continue;
            try
            {
                var fit = Fit(training);
                using var engine = _ml.Model.CreatePredictionEngine<DecisionFeatures, ModelPrediction>(fit.Model);
                int correct = validation.Count(s => engine.Predict(new DecisionFeatures { Features = s.Features }).PredictedLabel == s.Action.ToString());
                if (fit.Model is IDisposable disposable) disposable.Dispose();
                return (validation.Length, (double)correct / validation.Length, method);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { return (0, null, $"{method} 평가 실패: {exception.Message}"); }
        }
        return (0, null, $"{method}에 필요한 클래스/사례를 분리할 수 없습니다");
    }

    private LoadedModel CreateLoaded(ITransformer transformer, ModelMetadata metadata)
    {
        var engine = _ml.Model.CreatePredictionEngine<DecisionFeatures, ModelPrediction>(transformer);
        try
        {
            var output = engine.Predict(new DecisionFeatures { Features = metadata.Examples[0].Features });
            if (Probabilities(output, metadata.Labels).Count != metadata.Labels.Length) throw new InvalidDataException("모델 클래스와 특징 스키마가 일치하지 않습니다.");
            return new LoadedModel(transformer, engine, metadata);
        }
        catch { engine.Dispose(); if (transformer is IDisposable disposable) disposable.Dispose(); throw; }
    }

    private static IReadOnlyDictionary<PlayerActionType, double> Probabilities(ModelPrediction output, string[] labels)
    {
        if (output.Score.Length != labels.Length || output.Score.Any(v => !float.IsFinite(v) || v < 0)) return new Dictionary<PlayerActionType, double>();
        double sum = output.Score.Sum(v => (double)v);
        if (sum < .95 || sum > 1.05) return new Dictionary<PlayerActionType, double>();
        int best = Array.IndexOf(output.Score, output.Score.Max());
        if (labels[best] != output.PredictedLabel) return new Dictionary<PlayerActionType, double>();
        var result = new Dictionary<PlayerActionType, double>();
        for (int i = 0; i < labels.Length; i++)
        {
            if (!Enum.TryParse<PlayerActionType>(labels[i], out var action) || action == PlayerActionType.Unknown || !Enum.IsDefined(action)) return new Dictionary<PlayerActionType, double>();
            result[action] = output.Score[i] / sum;
        }
        return result;
    }

    private static double? PredictAmount(PlayerActionType action, TableState state, IReadOnlyList<TrainingExample> examples)
    {
        if (action is PlayerActionType.Check or PlayerActionType.Fold) return 0;
        if (action == PlayerActionType.Call) return state.CallAmount;
        if (action == PlayerActionType.AllIn) return state.HeroStack;
        var ratios = examples.Select(s => state.Street == GameStreet.Preflop && state.BigBlind.HasValue ? s.AmountBbRatio : s.AmountPotRatio)
            .Where(v => v.HasValue && double.IsFinite(v.Value) && v > 0).Select(v => v!.Value).OrderBy(v => v).ToArray();
        if (ratios.Length < MinimumSupportingExamples) return null;
        double median = ratios.Length % 2 == 0 ? (ratios[ratios.Length / 2 - 1] + ratios[ratios.Length / 2]) / 2 : ratios[ratios.Length / 2];
        return median * (state.Street == GameStreet.Preflop && state.BigBlind.HasValue ? state.BigBlind.Value : state.PotSize!.Value);
    }

    private void SaveAtomically(ModelMetadata metadata, byte[] model)
    {
        Directory.CreateDirectory(_directory);
        string target = Path.Combine(_directory, ProfileFileName(metadata.ProfileName));
        string temporary = Path.Combine(_directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var entry = archive.CreateEntry("model.zip", CompressionLevel.Optimal).Open()) entry.Write(model);
                    using (var entry = archive.CreateEntry("metadata.json", CompressionLevel.Optimal).Open()) JsonSerializer.Serialize(entry, metadata);
                }
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(target)) File.Replace(temporary, target, null);
            else File.Move(temporary, target);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void ValidateMetadata(ModelMetadata metadata)
    {
        if (metadata.Version != BundleVersion || metadata.FeatureVersion != DecisionFeatures.SchemaVersion || metadata.FeatureSchema != DecisionFeatures.SchemaId ||
            metadata.FeatureCount != DecisionFeatures.FeatureCount || string.IsNullOrWhiteSpace(metadata.ProfileName) || string.IsNullOrWhiteSpace(metadata.ModelId) ||
            metadata.MinimumExamples < 20 || metadata.Examples == null || metadata.Examples.Length < metadata.MinimumExamples || metadata.Examples.Length > 50_000 ||
            metadata.Labels == null || metadata.Labels.Length < 2 || metadata.Labels.Distinct().Count() != metadata.Labels.Length)
            throw new InvalidDataException("지원하지 않는 모델 버전/스키마/프로필입니다.");
        if (metadata.Examples.Any(s => s.Features == null || s.Features.Length != DecisionFeatures.FeatureCount || s.Features.Any(v => !float.IsFinite(v)) ||
            !Enum.IsDefined(s.Action) || s.Action == PlayerActionType.Unknown || s.Source is not (PlaySource.HumanClick or PlaySource.ManualLabel) || s.Confirmation != PlayConfirmation.Confirmed ||
            s.AmountPotRatio.HasValue && (!double.IsFinite(s.AmountPotRatio.Value) || s.AmountPotRatio < 0) ||
            s.AmountBbRatio.HasValue && (!double.IsFinite(s.AmountBbRatio.Value) || s.AmountBbRatio < 0)) ||
            metadata.Examples.GroupBy(s => s.Action).Any(g => g.Count() < MinimumClassExamples) ||
            !metadata.Labels.SequenceEqual(metadata.Examples.Select(s => s.Action.ToString()).Distinct().OrderBy(s => s, StringComparer.Ordinal)))
            throw new InvalidDataException("학습 사례/클래스 메타데이터가 유효하지 않습니다.");
        if (metadata.ValidationAccuracy.HasValue && (!double.IsFinite(metadata.ValidationAccuracy.Value) || metadata.ValidationAccuracy is < 0 or > 1 || metadata.ValidationCount < 5 || metadata.ValidationCount > metadata.Examples.Length))
            throw new InvalidDataException("분리 검증 메타데이터가 유효하지 않습니다.");
    }

    private static TrainingReport Failure(string message, int count = 0) => new() { Success = false, TrainingCount = count, Message = message };
    private static LearnedAction Abstain(string reason, string modelId = "", double confidence = 0, double similarity = 0, int support = 0,
        IReadOnlyDictionary<PlayerActionType, double>? probabilities = null) => new()
        { Action = PlayerActionType.Unknown, CanExecute = false, Reason = reason, ModelId = modelId, Confidence = confidence, Similarity = similarity,
            SupportingExamples = support, Probabilities = probabilities ?? new Dictionary<PlayerActionType, double>() };
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string ProfileFileName(string profile) => Hash(profile) + ".paimodel";

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var model in _models.Values) model.Dispose();
            _models.Clear();
        }
    }

    public sealed class ModelPrediction
    {
        [ColumnName("PredictedLabel")] public string PredictedLabel { get; set; } = "";
        [ColumnName("Score")] public float[] Score { get; set; } = Array.Empty<float>();
    }
    public sealed class TrainingExample
    {
        public float[] Features { get; set; } = Array.Empty<float>();
        public PlayerActionType Action { get; set; }
        public double? AmountPotRatio { get; set; }
        public double? AmountBbRatio { get; set; }
        public DateTime AtUtc { get; set; }
        public string SessionKey { get; set; } = "";
        public string HandKey { get; set; } = "";
        public Guid OriginalId { get; set; }
        public PlaySource Source { get; set; }
        public PlayConfirmation Confirmation { get; set; }
    }
    public sealed class ModelMetadata
    {
        public int Version { get; set; }
        public string FeatureSchema { get; set; } = "";
        public int FeatureVersion { get; set; }
        public int FeatureCount { get; set; }
        public string ProfileName { get; set; } = "";
        public string ModelId { get; set; } = "";
        public int MinimumExamples { get; set; }
        public DateTime TrainedAtUtc { get; set; }
        public string[] Labels { get; set; } = Array.Empty<string>();
        public TrainingExample[] Examples { get; set; } = Array.Empty<TrainingExample>();
        public int ValidationCount { get; set; }
        public double? ValidationAccuracy { get; set; }
        public string EvaluationMethod { get; set; } = "";
        public string ModelSha256 { get; set; } = "";
    }
    private sealed class LoadedModel : IDisposable
    {
        private readonly ITransformer _transformer;
        public PredictionEngine<DecisionFeatures, ModelPrediction> Engine { get; }
        public ModelMetadata Metadata { get; }
        public LoadedModel(ITransformer transformer, PredictionEngine<DecisionFeatures, ModelPrediction> engine, ModelMetadata metadata)
        { _transformer = transformer; Engine = engine; Metadata = metadata; }
        public void Dispose() { Engine.Dispose(); if (_transformer is IDisposable disposable) disposable.Dispose(); }
    }
}
