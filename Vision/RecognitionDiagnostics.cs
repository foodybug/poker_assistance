using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Encodings.Web;
using PokerAssistant.Config;
using PokerAssistant.Core;

namespace PokerAssistant.Vision;

/// <summary>게임에 입력하지 않고 저장된 이미지의 인식 단계와 OCR 원문을 점검합니다.</summary>
public static class RecognitionDiagnostics
{
    public static int ExportPlayerProfile(string path, bool overwriteSeatRegions = false)
    {
        try
        {
            var current = new ProfileManager();
            if (!current.LoadProfile()) throw new InvalidDataException(current.LastError);
            WplLayoutPreset.ApplyPortraitPlayerRegions(current.CurrentProfile, overwrite: overwriteSeatRegions);
            var export = new ProfileManager(path) { CurrentProfile = current.CurrentProfile };
            if (!export.SaveProfile()) throw new InvalidDataException(export.LastError);
            Console.WriteLine($"좌석 보정 프로필 저장: {export.ConfigurationPath}");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine($"좌석 프로필 생성 실패: {ex.Message}"); return 1; }
    }

    public static string Describe(TableState state, IReadOnlyList<OcrRegionReadout> readouts, string cardDetails)
    {
        var lines = new List<string>();
        lines.AddRange(readouts.Select(r => $"{r.Name}: {r.Status}" +
            (r.Enabled ? $" · {r.Confidence:P0} · 원문 [{r.Text}]" : " · 상황/좌석 영역 보정에서 지정")));
        lines.AddRange(state.Warnings.Select(w => $"확인 필요: {w}"));
        lines.Add("카드 상세: " + cardDetails);
        return string.Join(Environment.NewLine, lines.Distinct());
    }

    public static int Run(string[] args)
    {
        try
        {
            if (args.Length < 2) throw new ArgumentException("사용법: --diagnose-image <이미지 경로> [프로필 JSON 경로]");
            var manager = new ProfileManager();
            manager.LoadProfile();
            var profile = args.Length > 2
                ? JsonSerializer.Deserialize<GameProfile>(File.ReadAllText(args[2])) ?? throw new InvalidDataException("프로필이 비어 있습니다.")
                : manager.CurrentProfile;
            using var frame = new Bitmap(args[1]);
            OnnxInferenceService.Instance.Initialize();
            var elapsed = Stopwatch.StartNew();
            var cards = CardRecognitionEngine.RecognizeTableState(frame, profile, recognizeLegacyPot: false);
            double cardMilliseconds = elapsed.Elapsed.TotalMilliseconds;
            using var contextReader = new TableContextRecognitionService();
            elapsed.Restart();
            var context = contextReader.Recognize(frame, profile);
            double contextMilliseconds = elapsed.Elapsed.TotalMilliseconds;
            var state = TableObservationAssembler.Compose(context, cards, DateTime.UtcNow);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Frame = new { frame.Width, frame.Height },
                TimingMilliseconds = new { Cards = Math.Round(cardMilliseconds), Context = Math.Round(contextMilliseconds) },
                Hero = state.HeroCards.Select(c => c.ToString()), Board = state.BoardCards.Select(c => c.ToString()),
                state.CardConfidence, state.PotSize, state.CallAmount, state.HeroStack, state.AmountUnit,
                state.IsHeroTurn, state.HeroPosition, state.OpponentCount,
                state.Players, state.DealerSeatIndex,
                Readouts = contextReader.LastReadouts, state.Warnings,
                Cards = cards.DiagnosticDetails,
                Missing = state.Validate(),
                Note = "단일 이미지 진단은 프레임 합의·실제 내 턴·입력 성공을 검증하지 않습니다."
            }, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine($"이미지 인식 진단 실패: {ex.Message}"); return 1; }
    }
}
