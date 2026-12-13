using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using PokerAssistant.Config;
using PokerAssistant.Core;
using PokerAssistant.Engine;
using Tesseract;
using ImageFormat = System.Drawing.Imaging.ImageFormat;

namespace PokerAssistant.Vision;

public record OcrTextResult(string Text, double Confidence);
public record OcrRegionReadout(string Name, bool Enabled, string Text, double Confidence, string Status);

/// <summary>보정된 화면 영역의 영문·한글 텍스트를 읽습니다. 읽지 못한 값을 기본값으로 대체하지 않습니다.</summary>
public sealed class TableContextRecognitionService : IDisposable
{
    private readonly object _gate = new();
    private readonly string _dataDirectory;
    private readonly Func<Bitmap, OcrTextResult>? _recognizer;
    private readonly Dictionary<string, (string Hash, OcrTextResult Result)> _cache = new();
    private TesseractEngine? _engine;
    private TesseractEngine? _latinAmountEngine;
    private string? _initializationError;
    private bool _disposed;
    private readonly List<OcrRegionReadout> _readouts = new();
    public IReadOnlyList<OcrRegionReadout> LastReadouts { get { lock (_gate) return _readouts.ToArray(); } }

    public TableContextRecognitionService(string? dataDirectory = null)
        => _dataDirectory = dataDirectory ?? Path.Combine(AppContext.BaseDirectory, "Assets", "Ocr", "tessdata");

    // 실제 게임 이미지 없이도 ROI·파서·단위 변환을 재현할 수 있는 테스트 경계입니다.
    public TableContextRecognitionService(Func<Bitmap, OcrTextResult> recognizer) : this()
        => _recognizer = recognizer ?? throw new ArgumentNullException(nameof(recognizer));

    public TableState Recognize(Bitmap frame, GameProfile profile)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(profile);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _readouts.Clear();
            var warnings = new List<string>();
            var confidences = new List<double>();
            double? bigBlind = profile.AmountsDisplayedInBigBlinds ? 1 : null;
            var blindText = ReadRegion(frame, profile.BigBlindRegion, "빅블라인드", warnings);
            if (!profile.AmountsDisplayedInBigBlinds && blindText != null)
                bigBlind = ParseAmount(blindText.Text, false, null);
            if (bigBlind is <= 0) bigBlind = null;

            double? Amount(OcrTextResult? text, string name, bool allowZero = true)
            {
                if (text == null) return null;
                double? amount = ParseAmount(text.Text, profile.AmountsDisplayedInBigBlinds, bigBlind);
                if (!amount.HasValue || (!allowZero && amount.Value <= 0))
                {
                    warnings.Add($"{name} 금액/단위를 확인하지 못했습니다: {text.Text}");
                    return null;
                }
                confidences.Add(text.Confidence);
                return amount;
            }

            var potText = ReadRegion(frame, new OcrRegionConfig { Enabled = true, Bounds = profile.PotRegion }, "팟", warnings);
            double? pot = Amount(potText, "팟", false);
            var callText = ReadRegion(frame, profile.CallAmountRegion, "콜 금액", warnings);
            double? call = callText != null && ParseAction(callText.Text) == PlayerActionType.Check
                ? 0 : Amount(callText, "콜");
            var heroStack = Amount(ReadRegion(frame, profile.HeroStackRegion, "내 스택", warnings), "내 스택", false);
            double? heroCommittedBet = null;
            PlayerActionType heroAction = PlayerActionType.Unknown;
            double heroActionConfidence = 0;

            bool heroTurn = false;
            if (profile.ActionButtonsOcrEnabled)
            {
                var buttons = ReadRegion(frame, new OcrRegionConfig { Enabled = true, Bounds = profile.ActionButtonsRegion }, "액션 버튼", warnings);
                if (buttons != null)
                {
                    var controls = ParseActionButtons(buttons.Text, profile.AmountsDisplayedInBigBlinds, bigBlind);
                    heroTurn = controls.IsHeroTurn;
                    if (!call.HasValue && heroTurn) call = controls.CallAmount;
                }
            }

            var positionText = ReadRegion(frame, profile.PositionRegion, "내 포지션", warnings);
            Position? position = positionText == null ? null : ParsePosition(positionText.Text);
            if (position.HasValue) confidences.Add(positionText!.Confidence);
            else if (positionText != null) warnings.Add($"포지션을 확인하지 못했습니다: {positionText.Text}");

            var countText = ReadRegion(frame, profile.OpponentCountRegion, "상대 수", warnings);
            int? opponentCount = countText == null ? null : ParseOpponentCount(countText.Text);
            if (opponentCount.HasValue) confidences.Add(countText!.Confidence);
            else if (countText != null) warnings.Add($"상대 수를 확인하지 못했습니다: {countText.Text}");

            var seats = new List<PlayerObservation>();
            var players = new List<PlayerObservation>();
            var occupiedSeats = new HashSet<int>();
            var dealerSeats = new List<int>();
            var configuredSeats = (profile.SeatRegions ?? new()).Where(s => s.Enabled).OrderBy(s => s.SeatIndex).ToList();
            if (configuredSeats.Select(s => s.SeatIndex).Distinct().Count() != configuredSeats.Count)
            {
                warnings.Add("좌석 번호가 중복되어 좌석 컨텍스트를 보류했습니다.");
                configuredSeats.Clear();
            }
            var visualDealer = profile.VisualDealerDetectionEnabled
                ? DealerButtonDetector.Detect(frame, configuredSeats) : new DealerButtonObservation(null, 0, "");
            if (profile.VisualDealerDetectionEnabled)
                _readouts.Add(new("딜러 D 표식", true, visualDealer.SeatIndex?.ToString() ?? "", visualDealer.Confidence, visualDealer.Diagnostic));
            foreach (var seat in configuredSeats)
            {
                string name = $"좌석 {seat.SeatIndex}";
                var nameText = ReadRegion(frame, seat.NameRegion, $"{name} 이름", warnings);
                var alternateNameText = ReadRegion(frame, seat.AlternateNameRegion, $"{name} 보조 이름", warnings);
                var actionText = ReadRegion(frame, seat.ActionRegion, $"{name} 액션", warnings);
                var betText = ReadRegion(frame, seat.BetRegion, $"{name} 베팅", warnings);
                var stackText = ReadRegion(frame, seat.StackRegion, $"{name} 스택", warnings);
                var alternateStackText = ReadRegion(frame, seat.AlternateStackRegion, $"{name} 보조 스택", warnings);
                var dealerText = ReadRegion(frame, seat.DealerRegion, $"{name} 딜러 버튼", warnings);
                var action = actionText == null ? PlayerActionType.Unknown : ParseAction(actionText.Text);
                var bet = Amount(betText, $"{name} 베팅");
                var stack = Amount(stackText, $"{name} 스택");
                var alternateStack = Amount(alternateStackText, $"{name} 보조 스택");
                if (stack.HasValue && alternateStack.HasValue && Math.Abs(stack.Value - alternateStack.Value) > Math.Max(.01, stack.Value * .005))
                {
                    warnings.Add($"{name}의 두 스택 영역 값이 달라 스택을 재확인합니다.");
                    stack = null; stackText = null;
                }
                else if (!stack.HasValue && alternateStack.HasValue) { stack = alternateStack; stackText = alternateStackText; }
                var visualPresence = SeatVisualRecognition.ReadPresence(frame, seat.PresenceRegion);
                var visualCards = SeatVisualRecognition.ReadCards(frame, seat.CardsRegion);
                var playerNameText = new[] { nameText, alternateNameText }.Where(readout => readout != null && ValidPlayerName(readout.Text))
                    .OrderByDescending(readout => readout!.Confidence).FirstOrDefault();
                bool dealer = visualDealer.SeatIndex == seat.SeatIndex || dealerText != null && IsDealerButton(dealerText.Text);
                double dealerConfidence = dealer ? Math.Max(visualDealer.SeatIndex == seat.SeatIndex ? visualDealer.Confidence : 0, dealerText?.Confidence ?? 0)
                    : visualDealer.SeatIndex.HasValue ? visualDealer.Confidence : 0;
                if (dealer) dealerSeats.Add(seat.SeatIndex);
                double occupiedConfidence = new[] { stack.HasValue ? stackText?.Confidence ?? 0 : 0, playerNameText?.Confidence ?? 0,
                    action != PlayerActionType.Unknown ? actionText?.Confidence ?? 0 : 0, visualCards.Confidence,
                    dealer && visualPresence.Seated != false ? dealerConfidence : 0 }.Max();
                bool conflictingPresence = visualPresence.Seated == false && occupiedConfidence >= .65;
                bool? seated = conflictingPresence ? null : visualPresence.Seated == false ? false : occupiedConfidence >= .65 ? true : null;
                double seatedConfidence = conflictingPresence ? 0 : seated == false ? visualPresence.Confidence : occupiedConfidence;
                if (conflictingPresence) warnings.Add($"{name}의 빈자리 표식과 플레이어 근거가 충돌하여 착석 여부를 재확인합니다.");
                if (seated == true) occupiedSeats.Add(seat.SeatIndex);
                // 남은 스택은 착석의 근거일 뿐 현재 핸드 참여의 근거가 아닙니다.
                bool? active = seated == false || action == PlayerActionType.Fold ? false
                    : action != PlayerActionType.Unknown || visualCards.HasCards ? true : null;
                double activeConfidence = seated == false ? seatedConfidence
                    : action != PlayerActionType.Unknown ? actionText?.Confidence ?? 0 : visualCards.Confidence;
                var validReads = new[] { playerNameText, actionText, betText, stackText, dealerText }.Where(r => r != null).ToArray();
                double confidence = validReads.Length == 0 ? 0 : validReads.Average(r => r!.Confidence);
                var player = new PlayerObservation
                {
                    SeatIndex = seat.SeatIndex, IsHero = seat.IsHero, Name = seated == false ? "" : playerNameText?.Text.Trim() ?? "",
                    IsSeated = seated, IsActive = active, IsDealer = dealer ? true : visualDealer.SeatIndex.HasValue ? false : null,
                    Action = seated == false ? PlayerActionType.Unknown : action, BetAmount = seated == false ? null : bet,
                    Stack = seated == false ? null : stack, Confidence = Math.Max(confidence, Math.Max(seatedConfidence, dealerConfidence)),
                    ActionConfidence = seated == false || action == PlayerActionType.Unknown ? 0 : actionText?.Confidence ?? 0,
                    BetConfidence = seated != false && bet.HasValue ? betText?.Confidence ?? 0 : 0,
                    StackConfidence = seated != false && stack.HasValue ? stackText?.Confidence ?? 0 : 0,
                    SeatingConfidence = seatedConfidence, ActiveConfidence = activeConfidence,
                    DealerConfidence = dealerConfidence, NameConfidence = seated == false ? 0 : playerNameText?.Confidence ?? 0,
                    RawText = string.Join(" | ", validReads.Select(r => r!.Text))
                };
                players.Add(player);
                if (seat.IsHero)
                {
                    if (seated != false)
                    {
                        if (player.StackConfidence >= .65) heroStack ??= stack;
                        heroCommittedBet = player.BetConfidence >= .65 ? bet : null;
                        heroAction = action;
                        heroActionConfidence = player.ActionConfidence ?? 0;
                    }
                    continue;
                }
                seats.Add(player);
            }

            // 미보정 좌석도 '미확인' 관측으로 남겨 일부 좌석만으로 상대 수를 단정하지 않습니다.
            foreach (var seat in (profile.SeatRegions ?? new()).Where(s => !s.IsHero && !s.Enabled))
                if (seats.All(s => s.SeatIndex != seat.SeatIndex))
                {
                    var unknown = new PlayerObservation { SeatIndex = seat.SeatIndex };
                    seats.Add(unknown); players.Add(unknown);
                }
            foreach (var seat in (profile.SeatRegions ?? new()).Where(s => s.IsHero && !s.Enabled))
                players.Add(new PlayerObservation { SeatIndex = seat.SeatIndex, IsHero = true });
            bool allSeatsCalibrated = configuredSeats.Count == (profile.SeatRegions?.Count ?? 0) && configuredSeats.Count >= 2;
            var heroSeats = configuredSeats.Where(s => s.IsHero).ToArray();
            if (heroSeats.Length != 1) heroCommittedBet = null;
            if (heroSeats.Length != 1) { heroAction = PlayerActionType.Unknown; heroActionConfidence = 0; }
            if (players.Any(player => player.IsHero && player.IsSeated == false))
            {
                heroStack = null; heroCommittedBet = null; heroAction = PlayerActionType.Unknown; heroActionConfidence = 0; heroTurn = false;
            }
            int? dealerSeat = dealerSeats.Distinct().Count() == 1 ? dealerSeats[0] : null;
            if (dealerSeat.HasValue && players.Any(player => player.SeatIndex == dealerSeat && player.IsSeated == false))
            {
                warnings.Add("빈 좌석에서 딜러 표식이 검출되어 포지션을 보류합니다."); dealerSeat = null;
                players = players.Select(player => player with { IsDealer = null, DealerConfidence = 0 }).ToList();
                seats = players.Where(player => !player.IsHero).ToList();
            }
            bool allSeatOccupancyKnown = allSeatsCalibrated && players.All(player => player.IsSeated.HasValue && (player.SeatingConfidence ?? player.Confidence) >= .65);
            if (dealerSeat.HasValue && allSeatOccupancyKnown && occupiedSeats.Count >= 2)
            {
                int[] ring = occupiedSeats.OrderBy(index => index).ToArray();
                players = players.Select(player => player with { Position = player.IsSeated == true
                    ? PositionFromDealer(ring, player.SeatIndex, dealerSeat.Value, profile.SeatOrderClockwise) : null }).ToList();
                seats = players.Where(player => !player.IsHero).ToList();
            }
            if (!position.HasValue && heroSeats.Length == 1 && dealerSeat.HasValue &&
                allSeatOccupancyKnown && occupiedSeats.Contains(heroSeats[0].SeatIndex))
            {
                position = players.FirstOrDefault(player => player.IsHero)?.Position;
            }
            if (!opponentCount.HasValue && seats.Count > 0 && seats.All(seat => seat.IsActive.HasValue && (seat.ActiveConfidence ?? seat.Confidence) >= .65))
                opponentCount = seats.Count(seat => seat.IsActive == true);
            if (dealerSeats.Count > 1) warnings.Add("딜러 버튼이 두 좌석 이상에서 읽혀 포지션 추정을 보류했습니다.");
            if (!call.HasValue) warnings.Add("콜 금액을 보정하거나 입력하세요. 체크 가능 여부가 미확인입니다.");
            if (!position.HasValue) warnings.Add("포지션 ROI 또는 좌석별 딜러 버튼을 보정하세요.");
            if (!opponentCount.HasValue) warnings.Add("상대 수 ROI 또는 모든 참여 좌석을 보정하세요.");

            if (CommittedBetsMatchCall(call, heroCommittedBet, opponentCount, seats) == false)
            {
                warnings.Add("콜 금액과 좌석별 현재 스트리트 총베팅이 달라 분석을 보류합니다.");
                call = null;
            }
            double? effective = CalculateEffectiveStack(heroStack, call, opponentCount, heroCommittedBet, seats);
            var actions = seats.Where(s => s.Action != PlayerActionType.Unknown).ToArray();
            if (actions.Length > 1) warnings.Add("복수 액션의 시간 순서는 단일 화면에서 확인되지 않습니다.");
            return new TableState
            {
                PotSize = pot, CallAmount = call, HeroStack = heroStack, HeroCommittedBet = heroCommittedBet, EffectiveStack = effective,
                HeroAction = heroAction, HeroActionConfidence = heroActionConfidence,
                HeroSeatIndex = heroSeats.Length == 1 ? heroSeats[0].SeatIndex : 0,
                BigBlind = bigBlind, AmountUnit = profile.AmountsDisplayedInBigBlinds ? "BB" : "칩",
                HeroPosition = position, OpponentCount = opponentCount, Opponents = seats,
                Players = players, DealerSeatIndex = dealerSeat, SeatOrderClockwise = profile.SeatOrderClockwise,
                LastOpponentAction = actions.Length == 1 ? actions[0].Action : PlayerActionType.Unknown,
                OpponentBetAmount = actions.Length == 1 ? actions[0].BetAmount : null,
                ObservedAtUtc = DateTime.UtcNow, IsHeroTurn = heroTurn,
                ContextConfidence = confidences.Count == 0 ? 0 : confidences.Average(),
                Warnings = warnings.Distinct().ToArray(), Status = "화면 컨텍스트 관측"
            };
        }
    }

    public OcrTextResult? ReadConfiguredText(Bitmap frame, OcrRegionConfig region)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ReadRegion(frame, region, "에이전트 금액 입력", new List<string>(), collectDiagnostics: false);
        }
    }

    private OcrTextResult? ReadRegion(Bitmap frame, OcrRegionConfig? region, string name, List<string> warnings, bool collectDiagnostics = true)
    {
        void Report(OcrRegionReadout readout) { if (collectDiagnostics) _readouts.Add(readout); }
        if (region?.Enabled != true)
        {
            Report(new(name, false, "", 0, "영역 미설정"));
            return null;
        }
        var r = region.Bounds;
        if (r == null || !float.IsFinite(r.X) || !float.IsFinite(r.Y) || !float.IsFinite(r.Width) || !float.IsFinite(r.Height) ||
            r.X < 0 || r.Y < 0 || r.Width <= 0 || r.Height <= 0 || r.X + r.Width > 1.001 || r.Y + r.Height > 1.001)
        {
            warnings.Add($"{name} 영역을 먼저 보정하세요.");
            Report(new(name, true, "", 0, "영역 좌표 오류"));
            return null;
        }
        int x = (int)(frame.Width * r.X), y = (int)(frame.Height * r.Y);
        int w = Math.Min(frame.Width - x, (int)(frame.Width * r.Width));
        int h = Math.Min(frame.Height - y, (int)(frame.Height * r.Height));
        if (w < 4 || h < 4) { warnings.Add($"{name} 영역 해상도가 부족합니다."); Report(new(name, true, "", 0, "영역 해상도 부족")); return null; }
        try
        {
            using var crop = frame.Clone(new Rectangle(x, y, w, h), PixelFormat.Format24bppRgb);
            using var sourceBytes = new MemoryStream();
            crop.Save(sourceBytes, ImageFormat.Png);
            string hash = Convert.ToHexString(SHA256.HashData(sourceBytes.ToArray()));
            bool seatAction = name.EndsWith(" 액션", StringComparison.Ordinal);
            bool amountText = name == "팟" || name.EndsWith(" 스택", StringComparison.Ordinal) || name.EndsWith(" 베팅", StringComparison.Ordinal);
            string key = $"{x},{y},{w},{h},{name == "액션 버튼"},{amountText},{seatAction}";
            OcrTextResult result;
            if (_cache.TryGetValue(key, out var cached) && cached.Hash == hash) result = cached.Result;
            else
            {
                result = _recognizer != null ? _recognizer(crop) : ReadTesseract(crop, name == "액션 버튼", amountText, seatAction);
                if (_cache.Count > 128) _cache.Clear();
                _cache[key] = (hash, result);
            }
            if (!string.IsNullOrWhiteSpace(_initializationError)) warnings.Add(_initializationError);
            double minimum = double.IsFinite(region.MinimumConfidence) ? Math.Clamp(region.MinimumConfidence, 0.3, 1) : 0.65;
            if (string.IsNullOrWhiteSpace(result.Text) || !double.IsFinite(result.Confidence) || result.Confidence < minimum)
            {
                warnings.Add($"{name} OCR 미확정 ({result.Confidence:P0}).");
                Report(new(name, true, result.Text.Trim(), result.Confidence, "인식 미확정"));
                return null;
            }
            Report(new(name, true, result.Text.Trim(), result.Confidence, "인식 완료"));
            return result with { Text = Regex.Replace(result.Text, @"\s+", " ").Trim(), Confidence = Math.Clamp(result.Confidence, 0, 1) };
        }
        catch (Exception ex)
        {
            warnings.Add($"{name} OCR 오류: {ex.Message}");
            Report(new(name, true, "", 0, $"OCR 오류: {ex.Message}"));
            return null;
        }
    }

    private OcrTextResult ReadTesseract(Bitmap crop, bool sparseText = false, bool amountText = false, bool actionLabel = false)
    {
        if (_engine == null)
        {
            if (!File.Exists(Path.Combine(_dataDirectory, "eng.traineddata")) ||
                !File.Exists(Path.Combine(_dataDirectory, "kor.traineddata")))
            {
                _initializationError = "영어·한국어 OCR 모델이 없습니다. Assets/Ocr/tessdata를 확인하세요.";
                return new("", 0);
            }
            _engine = new TesseractEngine(_dataDirectory, "eng+kor", EngineMode.LstmOnly);
            _engine.SetVariable("preserve_interword_spaces", "1");
            _engine.SetVariable("user_defined_dpi", "300");
            _initializationError = null;
        }
        int scale = sparseText ? Math.Clamp(120 / Math.Max(1, crop.Height), 2, 4)
            : Math.Clamp(72 / Math.Max(1, crop.Height), 1, 4);
        using var prepared = new Bitmap(crop.Width * scale + 16, crop.Height * scale + 16, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(prepared))
        {
            graphics.Clear(Color.White);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            using var attributes = new ImageAttributes();
            var c = crop.GetPixel(0, 0);
            if ((c.R * 0.299 + c.G * 0.587 + c.B * 0.114) < 128)
            {
                attributes.SetColorMatrix(new ColorMatrix(new[]
                {
                    new float[] { -1, 0, 0, 0, 0 }, new float[] { 0, -1, 0, 0, 0 },
                    new float[] { 0, 0, -1, 0, 0 }, new float[] { 0, 0, 0, 1, 0 }, new float[] { 1, 1, 1, 0, 1 }
                }));
            }
            graphics.DrawImage(crop, new Rectangle(8, 8, crop.Width * scale, crop.Height * scale),
                0, 0, crop.Width, crop.Height, GraphicsUnit.Pixel, attributes);
        }
        using var stream = new MemoryStream();
        prepared.Save(stream, ImageFormat.Bmp);
        using var pix = Pix.LoadFromMemory(stream.ToArray());
        OcrTextResult Read(Pix image, PageSegMode mode)
        {
            using var page = _engine!.Process(image, mode);
            string text = page.GetText() ?? "";
            if (actionLabel)
            {
                var words = new List<(string Text, PlayerActionType Action, double Confidence)>();
                using var iterator = page.GetIterator(); iterator.Begin();
                do
                {
                    string word = iterator.GetText(PageIteratorLevel.Word) ?? "";
                    string normalized = Regex.Replace(word, @"[\s\p{P}]", "");
                    if (!Regex.IsMatch(normalized, @"^(?:폴드|다이|체크|콜|벳|베팅|레이즈|레이스|따당|올인|FOLD(?:ED)?|CHECK(?:ED)?|CALL(?:ED)?|BET|RAISE(?:D)?|ALLIN)$", RegexOptions.IgnoreCase)) continue;
                    words.Add((word, ParseAction(word), iterator.GetConfidence(PageIteratorLevel.Word) / 100.0));
                } while (iterator.Next(PageIteratorLevel.Word));
                var valid = words.Where(word => word.Confidence >= .65 && word.Action != PlayerActionType.Unknown).ToArray();
                if (valid.Select(word => word.Action).Distinct().Count() == 1)
                {
                    var best = valid.OrderByDescending(word => word.Confidence).First();
                    return new(best.Text.Trim(), best.Confidence);
                }
                if (valid.Select(word => word.Action).Distinct().Count() > 1) return new("좌석에 여러 액션 단어가 있어 재확인합니다.", 0);
            }
            return new(text, page.GetMeanConfidence());
        }
        var initial = Read(pix, sparseText ? PageSegMode.SparseText : PageSegMode.SingleLine);
        if (actionLabel)
        {
            if (initial.Confidence >= .85 && ParseAction(initial.Text) != PlayerActionType.Unknown) return initial;
            var actionCandidates = new List<OcrTextResult> { initial };
            using var bubble = SeatVisualRecognition.CropActionBubble(crop);
            // 둥근 표식 테두리가 글자로 합쳐지지 않도록 중앙의 검은 한글을 원래 명암으로 먼저 읽습니다.
            foreach (var preparation in new[] {
                (Source: crop, Centered: true, Invert: true, Scale: 3),
                (Source: crop, Centered: false, Invert: true, Scale: 5),
                (Source: bubble ?? crop, Centered: true, Invert: false, Scale: 3),
                (Source: bubble ?? crop, Centered: false, Invert: true, Scale: 3) })
            {
                using var actionImage = PrepareActionImage(preparation.Source, preparation.Centered, preparation.Invert, preparation.Scale);
                using var actionBytes = new MemoryStream(); actionImage.Save(actionBytes, ImageFormat.Png);
                using var actionPix = Pix.LoadFromMemory(actionBytes.ToArray());
                var candidate = Read(actionPix, PageSegMode.SingleLine);
                actionCandidates.Add(candidate);
                if (candidate.Confidence >= .85 && ParseAction(candidate.Text) != PlayerActionType.Unknown) return candidate;
            }
            if (!actionCandidates.Any(candidate => candidate.Confidence >= .65 && ParseAction(candidate.Text) != PlayerActionType.Unknown))
            {
                // 작은 한글 표식의 아래 획이 테두리와 합쳐질 때 내부 한 단어를 별도로 확인합니다.
                foreach (int actionScale in new[] { 5, 7 })
                {
                    using var actionImage = PrepareActionImage(crop, centered: false, invert: true, actionScale,
                        relativeBounds: new RectangleF(.16f, .28f, .70f, .62f), pixelOffsetHalf: true);
                    using var actionBytes = new MemoryStream(); actionImage.Save(actionBytes, ImageFormat.Png);
                    using var actionPix = Pix.LoadFromMemory(actionBytes.ToArray());
                    var candidate = Read(actionPix, PageSegMode.SingleWord);
                    actionCandidates.Add(candidate);
                    if (candidate.Confidence >= .85 && ParseAction(candidate.Text) != PlayerActionType.Unknown) return candidate;
                }
            }
            var confirmed = actionCandidates.Where(candidate => candidate.Confidence >= .65 && ParseAction(candidate.Text) != PlayerActionType.Unknown).ToArray();
            if (confirmed.Select(candidate => ParseAction(candidate.Text)).Distinct().Count() > 1)
                return new("좌석 액션 OCR 후보가 서로 다릅니다.", 0);
            return (confirmed.Length > 0 ? confirmed : actionCandidates.ToArray()).OrderByDescending(candidate => candidate.Confidence).First();
        }
        if (sparseText)
        {
            var alternative = Read(pix, PageSegMode.SingleLine);
            var buttonReadouts = new List<OcrTextResult> { initial, alternative };
            if (crop.Width >= crop.Height * 4)
            {
                var cellReadouts = new List<OcrTextResult>();
                for (int cell = 0; cell < 2; cell++)
                {
                    int cellWidth = crop.Width / 2;
                    var bounds = new Rectangle(cell * cellWidth + cellWidth / 4, (int)(crop.Height * .13),
                        cellWidth / 2, Math.Max(1, (int)(crop.Height * .74)));
                    using var button = crop.Clone(bounds, PixelFormat.Format24bppRgb);
                    var cellCandidates = new List<OcrTextResult>();
                    foreach (bool grayscale in new[] { false, true })
                    {
                        using var expanded = PrepareOcrImage(button, grayscale, chroma: false, scale: 3);
                        using var bytes = new MemoryStream();
                        expanded.Save(bytes, ImageFormat.Bmp);
                        using var buttonPix = Pix.LoadFromMemory(bytes.ToArray());
                        cellCandidates.Add(Read(buttonPix, PageSegMode.SingleLine));
                        cellCandidates.Add(Read(buttonPix, PageSegMode.SingleBlock));
                    }
                    var recognized = cellCandidates.Where(candidate => candidate.Confidence >= .65 &&
                        ParseAction(candidate.Text) != PlayerActionType.Unknown).OrderByDescending(candidate => candidate.Confidence).FirstOrDefault();
                    if (recognized != null) cellReadouts.Add(recognized);
                }
                if (cellReadouts.Count == 2)
                    buttonReadouts.Add(new(string.Join("\n", cellReadouts.Select(candidate => candidate.Text)),
                        cellReadouts.Min(candidate => candidate.Confidence)));
            }
            var turnCandidates = buttonReadouts.Where(candidate => candidate.Confidence >= .65 &&
                ParseActionButtons(candidate.Text, amountsInBigBlinds: true).IsHeroTurn).ToArray();
            var calls = turnCandidates.Select(candidate => ParseActionButtons(candidate.Text, amountsInBigBlinds: true).CallAmount)
                .Where(amount => amount.HasValue).Select(amount => amount!.Value).Distinct().ToArray();
            if (calls.Length > 1) return new("액션 버튼의 콜 금액 후보가 서로 다릅니다.", 0);
            return (turnCandidates.Length > 0 ? turnCandidates : buttonReadouts.ToArray())
                .OrderByDescending(candidate => candidate.Confidence).First();
        }
        if (!amountText) return initial;

        var candidates = new List<OcrTextResult> { initial, Read(pix, PageSegMode.SparseText) };
        // BB 같은 영문 단위를 한국어 글리프로 합쳐 읽지 않도록 독립 영문 엔진도 같은 픽셀을 확인합니다.
        _latinAmountEngine ??= new TesseractEngine(_dataDirectory, "eng", EngineMode.LstmOnly);
        using (var chroma = PrepareOcrImage(crop, grayscale: false, chroma: true, scale: 6))
        using (var chromaStream = new MemoryStream())
        {
            chroma.Save(chromaStream, ImageFormat.Png);
            using var chromaPix = Pix.LoadFromMemory(chromaStream.ToArray());
            foreach (var mode in new[] { PageSegMode.SingleLine, PageSegMode.SparseText })
            {
                using var page = _latinAmountEngine.Process(chromaPix, mode);
                candidates.Add(new(page.GetText() ?? "", page.GetMeanConfidence()));
            }
        }
        using var foreground = PrepareAmountForeground(crop);
        if (foreground != null)
        {
            using var foregroundStream = new MemoryStream();
            foreground.Save(foregroundStream, ImageFormat.Bmp);
            using var foregroundPix = Pix.LoadFromMemory(foregroundStream.ToArray());
            candidates.Add(Read(foregroundPix, PageSegMode.SingleLine));
            candidates.Add(Read(foregroundPix, PageSegMode.SparseText));
        }
        return SelectConsistentAmountReadout(candidates);
    }

    private static Bitmap PrepareActionImage(Bitmap source, bool centered, bool invert, int scale,
        RectangleF? relativeBounds = null, bool pixelOffsetHalf = false)
    {
        var bounds = relativeBounds is { } normalized
            ? new Rectangle((int)(source.Width * normalized.X), (int)(source.Height * normalized.Y),
                Math.Max(1, (int)(source.Width * normalized.Width)), Math.Max(1, (int)(source.Height * normalized.Height)))
            : centered
            ? new Rectangle((int)(source.Width * .20), (int)(source.Height * .08),
                Math.Max(1, (int)(source.Width * .62)), Math.Max(1, (int)(source.Height * .85)))
            : new Rectangle(0, 0, source.Width, source.Height);
        using var pixels = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        for (int y = 0; y < pixels.Height; y++)
            for (int x = 0; x < pixels.Width; x++)
            {
                var color = source.GetPixel(bounds.X + x, bounds.Y + y);
                int value = (int)(color.R * .299 + color.G * .587 + color.B * .114);
                if (invert) value = 255 - value;
                pixels.SetPixel(x, y, Color.FromArgb(value, value, value));
            }
        var result = new Bitmap(bounds.Width * scale + 32, bounds.Height * scale + 32, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(result); graphics.Clear(Color.White);
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        if (pixelOffsetHalf) graphics.PixelOffsetMode = PixelOffsetMode.Half;
        graphics.DrawImage(pixels, 16, 16, bounds.Width * scale, bounds.Height * scale);
        return result;
    }

    private static Bitmap PrepareOcrImage(Bitmap source, bool grayscale, bool chroma, int scale)
    {
        using var pixels = new Bitmap(source.Width, source.Height, PixelFormat.Format24bppRgb);
        for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
            {
                var color = source.GetPixel(x, y);
                int brightness = (int)(color.R * .299 + color.G * .587 + color.B * .114);
                int saturation = Math.Max(color.R, Math.Max(color.G, color.B)) - Math.Min(color.R, Math.Min(color.G, color.B));
                int value = chroma ? saturation > 45 && brightness > 90 ? 0 : 255 : 255 - brightness;
                pixels.SetPixel(x, y, chroma || grayscale ? Color.FromArgb(value, value, value)
                    : Color.FromArgb(255 - color.R, 255 - color.G, 255 - color.B));
            }
        var result = new Bitmap(source.Width * scale + 32, source.Height * scale + 32, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(result);
        graphics.Clear(Color.White);
        graphics.InterpolationMode = chroma ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
        graphics.DrawImage(pixels, new Rectangle(16, 16, source.Width * scale, source.Height * scale));
        return result;
    }

    // 작은 팟 한 줄의 여백과 어두운 테이블 무늬를 제거합니다. 금액 자체는 OCR 결과로만 판단합니다.
    private static Bitmap? PrepareAmountForeground(Bitmap crop)
    {
        var corner = crop.GetPixel(0, 0);
        double background = corner.R * .299 + corner.G * .587 + corner.B * .114;
        bool dark = background < 128;
        double threshold = dark ? Math.Clamp(background + 50, 110, 200) : Math.Clamp(background - 50, 40, 150);
        using var mask = new Bitmap(crop.Width, crop.Height, PixelFormat.Format24bppRgb);
        int left = crop.Width, top = crop.Height, right = -1, bottom = -1;
        for (int y = 0; y < crop.Height; y++)
            for (int x = 0; x < crop.Width; x++)
            {
                var color = crop.GetPixel(x, y);
                double brightness = color.R * .299 + color.G * .587 + color.B * .114;
                bool ink = dark ? brightness >= threshold : brightness <= threshold;
                mask.SetPixel(x, y, ink ? Color.Black : Color.White);
                if (!ink) continue;
                left = Math.Min(left, x); top = Math.Min(top, y);
                right = Math.Max(right, x); bottom = Math.Max(bottom, y);
            }
        if (right < left || bottom - top < 3) return null;
        int width = right - left + 1, height = bottom - top + 1;
        int scale = Math.Clamp(64 / height, 2, 6);
        var prepared = new Bitmap(width * scale + 16, height * scale + 16, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(prepared);
        graphics.Clear(Color.White);
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        graphics.DrawImage(mask, new Rectangle(8, 8, width * scale, height * scale),
            left, top, width, height, GraphicsUnit.Pixel);
        return prepared;
    }

    internal static OcrTextResult SelectConsistentAmountReadout(IEnumerable<OcrTextResult> readouts)
    {
        var candidates = readouts.ToArray();
        var valid = candidates.Where(candidate => double.IsFinite(candidate.Confidence) && candidate.Confidence >= .65 &&
            IsRecognizableAmountText(candidate.Text)).Select(candidate =>
                (Readout: candidate, Amount: ParseAmount(candidate.Text, amountsInBigBlinds: true)))
            .Where(candidate => candidate.Amount.HasValue).ToArray();
        if (valid.Length > 1)
        {
            double min = valid.Min(candidate => candidate.Amount!.Value), max = valid.Max(candidate => candidate.Amount!.Value);
            if (max - min > Math.Max(.000001, max * .000001))
                return new("금액 OCR 후보가 서로 다릅니다: " + string.Join(" / ", valid.Select(candidate => candidate.Readout.Text.Trim()).Distinct()), 0);
        }
        if (valid.Length > 0) return valid.OrderByDescending(candidate => candidate.Readout.Confidence).First().Readout;
        var unresolved = candidates.OrderByDescending(candidate => double.IsFinite(candidate.Confidence) ? candidate.Confidence : 0).FirstOrDefault() ?? new("", 0);
        return IsRecognizableAmountText(unresolved.Text) ? unresolved : unresolved with { Confidence = 0 };
    }

    private static bool IsRecognizableAmountText(string text)
    {
        string normalized = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        // 임의 잡문자에서 숫자만 주워 금액으로 확정하지 않습니다. 단위/숫자 자체는 치환하지 않습니다.
        return Regex.IsMatch(normalized,
            @"^(?:(?:POT|P0T|팟)\s*[:;：]?\s*|[A-Za-z]{2,8}\s*[:;：]\s*)?[$₩]?\s*(?:\d+(?:[.,]\d+)*\s*(?:BB|K|M|B|천|만|억)?\s*)+$",
            RegexOptions.IgnoreCase);
    }

    public static PlayerActionType ParseAction(string? text)
    {
        string s = Regex.Replace(text ?? "", @"(?<=[가-힣])\s+(?=[가-힣])", "");
        if (Regex.IsMatch(s, @"\bALL[\s-]*IN\b|올\s*인", RegexOptions.IgnoreCase)) return PlayerActionType.AllIn;
        if (Regex.IsMatch(s, @"\bRAISE(?:D)?\b|레이즈|레이스|따당", RegexOptions.IgnoreCase)) return PlayerActionType.Raise;
        if (Regex.IsMatch(s, @"\bFOLD(?:ED)?\b|폴드|다이", RegexOptions.IgnoreCase)) return PlayerActionType.Fold;
        if (Regex.IsMatch(s, @"\bCHECK(?:ED)?\b|체크", RegexOptions.IgnoreCase)) return PlayerActionType.Check;
        if (Regex.IsMatch(s, @"\bCALL(?:ED)?\b|콜", RegexOptions.IgnoreCase)) return PlayerActionType.Call;
        if (Regex.IsMatch(s, @"\bBET\b|베팅|벳", RegexOptions.IgnoreCase)) return PlayerActionType.Bet;
        return PlayerActionType.Unknown;
    }

    private static bool ValidPlayerName(string text)
    {
        string value = text.Trim();
        return value.Length is >= 1 and <= 40 && !value.Contains('%') &&
            (value.Length > 1 || Regex.IsMatch(value, @"^[가-힣]$")) &&
            Regex.IsMatch(value, @"[가-힣A-Za-z_]") && !Regex.IsMatch(value, @"^\s*[\d.,]+\s*BB\s*$", RegexOptions.IgnoreCase) &&
            ParseAction(value) == PlayerActionType.Unknown;
    }

    public static Position? ParsePosition(string? text)
    {
        string s = Regex.Replace(text ?? "", @"\s+", "").ToUpperInvariant();
        if (Regex.IsMatch(s, @"^(?:POSITION[:：]?)?(?:BTN|BUTTON|DEALER|D|버튼|딜러)$")) return Position.BTN;
        if (Regex.IsMatch(s, @"^(?:POSITION[:：]?)?(?:SB|SMALLBLIND|스몰블라인드|소블)$")) return Position.SB;
        if (Regex.IsMatch(s, @"^(?:POSITION[:：]?)?(?:BB|BIGBLIND|빅블라인드|대블)$")) return Position.BB;
        if (Regex.IsMatch(s, @"^(?:POSITION[:：]?)?(?:UTG|UNDERTHEGUN|언더더건)$")) return Position.UTG;
        if (Regex.IsMatch(s, @"^(?:POSITION[:：]?)?(?:CO|CUTOFF|컷오프)$")) return Position.CO;
        if (Regex.IsMatch(s, @"^(?:POSITION[:：]?)?(?:MP|MIDDLE|미들)$")) return Position.MP;
        return null;
    }

    public static int? ParseOpponentCount(string? text)
    {
        var match = Regex.Match(text ?? "", @"^\s*(?:(?:상대|OPPONENTS?)\s*[:：]?\s*)?(\d{1,2})\s*(?:명|인)?\s*$", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out int count) && count is >= 1 and <= 9 ? count : null;
    }

    public static bool IsDealerButton(string? text)
        => Regex.IsMatch((text ?? "").Trim(), @"^(?:D|DEALER|BUTTON|딜러|버튼)$", RegexOptions.IgnoreCase);

    public static Position? PositionFromDealer(IReadOnlyList<int> orderedSeats, int heroSeat, int dealerSeat, bool clockwise = true)
    {
        var ordered = clockwise ? orderedSeats.ToArray() : orderedSeats.Reverse().ToArray();
        if (ordered.Length < 2 || ordered.Distinct().Count() != ordered.Length) return null;
        int hero = Array.IndexOf(ordered, heroSeat), dealer = Array.IndexOf(ordered, dealerSeat);
        if (hero < 0 || dealer < 0) return null;
        int offset = (hero - dealer + ordered.Length) % ordered.Length;
        if (ordered.Length == 2) return offset == 0 ? Position.BTN : Position.BB;
        return offset switch { 0 => Position.BTN, 1 => Position.SB, 2 => Position.BB,
            _ when offset == ordered.Length - 1 => Position.CO, 3 => Position.UTG, _ => Position.MP };
    }

    public static double? ParseAmount(string? text, bool amountsInBigBlinds = false, double? bigBlind = null)
    {
        if (string.IsNullOrWhiteSpace(text) || Regex.IsMatch(text, @"-\s*[\d.,]")) return null;
        var matches = Regex.Matches(text, @"(?<![\d.,])(?<n>\d+(?:[.,]\d+)*|[.,]\d+)\s*(?<u>BB|K|M|B|천|만|억)?", RegexOptions.IgnoreCase);
        if (matches.Count == 0) return null;
        if (matches.Count > 1 && matches.Any(m => m.Groups["u"].Value is not ("천" or "만" or "억"))) return null;
        double sum = 0;
        foreach (Match match in matches)
        {
            string n = match.Groups["n"].Value;
            if (n.Contains(','))
            {
                if (Regex.IsMatch(n, @"^\d{1,3}(?:,\d{3})+(?:\.\d+)?$")) n = n.Replace(",", "");
                else if (!n.Contains('.') && Regex.IsMatch(n, @"^\d*,\d{1,2}$")) n = n.Replace(',', '.');
                else return null;
            }
            if (!double.TryParse(n, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number)) return null;
            string unit = match.Groups["u"].Value.ToUpperInvariant();
            double multiplier = unit switch { "K" or "천" => 1_000, "M" => 1_000_000, "B" => 1_000_000_000,
                "만" => 10_000, "억" => 100_000_000, _ => 1 };
            if (unit == "BB" && !amountsInBigBlinds)
            {
                if (!bigBlind.HasValue || !double.IsFinite(bigBlind.Value) || bigBlind <= 0) return null;
                multiplier = bigBlind.Value;
            }
            sum += number * multiplier;
        }
        return double.IsFinite(sum) && sum >= 0 ? sum : null;
    }

    /// <summary>현재 스트리트 총베팅을 읽은 경우에만 콜 비용과의 일치를 검증합니다.</summary>
    public static bool? CommittedBetsMatchCall(double? callAmount, double? heroCommittedBet, int? opponentCount,
        IReadOnlyList<PlayerObservation> opponents)
    {
        if (!ValidNumber(callAmount, true) || !ValidNumber(heroCommittedBet, true) || opponentCount is null or < 1) return null;
        var active = opponents.Where(p => !p.IsHero && p.IsActive == true).ToArray();
        if (active.Length != opponentCount || active.Any(p => !ValidNumber(p.BetAmount, true))) return null;
        double expected = Math.Max(0, active.Max(p => p.BetAmount!.Value) - heroCommittedBet!.Value);
        return Math.Abs(expected - callAmount!.Value) <= Math.Max(0.01, expected * 0.005);
    }

    /// <summary>추가 투입 한도입니다. 다자는 전원의 현재 스트리트 총베팅이 확인된 경우에만 공통 상한을 반환합니다.</summary>
    public static double? CalculateEffectiveStack(double? heroRemaining, double? callAmount, int? opponentCount,
        double? heroCommittedBet, IReadOnlyList<PlayerObservation> opponents)
    {
        if (!ValidNumber(heroRemaining, false) || !ValidNumber(callAmount, true) || opponentCount is null or < 1) return null;
        var active = opponents.Where(p => !p.IsHero && p.IsActive == true).ToArray();
        if (active.Length != opponentCount || active.Any(p => p.Action == PlayerActionType.AllIn || !ValidNumber(p.Stack, false))) return null;
        bool? matching = CommittedBetsMatchCall(callAmount, heroCommittedBet, opponentCount, opponents);
        if (matching == false) return null;
        if (opponentCount == 1)
        {
            double cap = Math.Min(heroRemaining!.Value, callAmount!.Value + active[0].Stack!.Value);
            return double.IsFinite(cap) && cap > 0 ? cap : null;
        }
        if (matching != true) return null;
        double commonCap = Math.Min(heroRemaining!.Value,
            active.Min(p => p.BetAmount!.Value + p.Stack!.Value - heroCommittedBet!.Value));
        return double.IsFinite(commonCap) && commonCap > 0 ? commonCap : null;
    }

    private static bool ValidNumber(double? value, bool allowZero)
        => value.HasValue && double.IsFinite(value.Value) && (allowZero ? value.Value >= 0 : value.Value > 0);

    public static (bool IsHeroTurn, double? CallAmount) ParseActionButtons(string? text, bool amountsInBigBlinds = false, double? bigBlind = null)
    {
        string s = text ?? "";
        if (Regex.IsMatch(s, @"\b(?:PRE[\s-]*SELECT|AUTO(?:MATIC)?|NEXT\s+ACTION)\b|사전|미리|자동|(?:\bCHECK\b|체크)\s*[/／]\s*(?:\bFOLD\b|폴드|다이)", RegexOptions.IgnoreCase))
            return (false, null);
        bool fold = Regex.IsMatch(s, @"\bFOLD\b|다이|폴드", RegexOptions.IgnoreCase);
        bool check = Regex.IsMatch(s, @"\bCHECK\b|체크", RegexOptions.IgnoreCase);
        bool call = Regex.IsMatch(s, @"\bCALL\b|콜", RegexOptions.IgnoreCase);
        bool aggressive = Regex.IsMatch(s, @"\b(?:RAISE|BET|ALL[\s-]*IN)\b|레이즈|베팅|벳|올\s*인", RegexOptions.IgnoreCase);
        // 무료 체크 상황의 WPL은 폴드 버튼 없이 체크·벳 두 버튼만 표시합니다.
        bool isTurn = aggressive && (fold && (check || call) || check && !call);
        if (!isTurn) return (false, null);
        if (check && !call) return (true, 0);
        var match = Regex.Match(s, @"(?:\bCALL\b|콜)\s*[:：₩$]?\s*(\d+(?:[.,]\d+)*\s*(?:BB|K|M|B|천|만|억)?)", RegexOptions.IgnoreCase);
        return (true, match.Success ? ParseAmount(match.Groups[1].Value, amountsInBigBlinds, bigBlind) : null);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _engine?.Dispose();
            _engine = null;
            _latinAmountEngine?.Dispose();
            _latinAmountEngine = null;
            _cache.Clear();
        }
    }
}
