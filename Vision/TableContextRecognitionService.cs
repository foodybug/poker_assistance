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

/// <summary>보정된 화면 영역의 영문·한글 텍스트를 읽습니다. 읽지 못한 값을 기본값으로 대체하지 않습니다.</summary>
public sealed class TableContextRecognitionService : IDisposable
{
    private readonly object _gate = new();
    private readonly string _dataDirectory;
    private readonly Func<Bitmap, OcrTextResult>? _recognizer;
    private readonly Dictionary<string, (string Hash, OcrTextResult Result)> _cache = new();
    private TesseractEngine? _engine;
    private string? _initializationError;
    private bool _disposed;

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
            var occupiedSeats = new HashSet<int>();
            var dealerSeats = new List<int>();
            var configuredSeats = (profile.SeatRegions ?? new()).Where(s => s.Enabled).OrderBy(s => s.SeatIndex).ToList();
            if (configuredSeats.Select(s => s.SeatIndex).Distinct().Count() != configuredSeats.Count)
            {
                warnings.Add("좌석 번호가 중복되어 좌석 컨텍스트를 보류했습니다.");
                configuredSeats.Clear();
            }
            foreach (var seat in configuredSeats)
            {
                string name = $"좌석 {seat.SeatIndex}";
                var actionText = ReadRegion(frame, seat.ActionRegion, $"{name} 액션", warnings);
                var betText = ReadRegion(frame, seat.BetRegion, $"{name} 베팅", warnings);
                var stackText = ReadRegion(frame, seat.StackRegion, $"{name} 스택", warnings);
                var dealerText = ReadRegion(frame, seat.DealerRegion, $"{name} 딜러 버튼", warnings);
                var action = actionText == null ? PlayerActionType.Unknown : ParseAction(actionText.Text);
                var bet = Amount(betText, $"{name} 베팅");
                var stack = Amount(stackText, $"{name} 스택");
                bool dealer = dealerText != null && IsDealerButton(dealerText.Text);
                if (dealer) dealerSeats.Add(seat.SeatIndex);
                if (stack.HasValue || action != PlayerActionType.Unknown || dealer) occupiedSeats.Add(seat.SeatIndex);
                // 남은 스택은 착석의 근거일 뿐 현재 핸드 참여의 근거가 아닙니다.
                bool? active = action == PlayerActionType.Fold ? false
                    : action != PlayerActionType.Unknown ? true : null;
                var validReads = new[] { actionText, betText, stackText, dealerText }.Where(r => r != null).ToArray();
                double confidence = validReads.Length == 0 ? 0 : validReads.Average(r => r!.Confidence);
                if (seat.IsHero)
                {
                    heroStack ??= stack;
                    heroCommittedBet = bet;
                    heroAction = action;
                    heroActionConfidence = actionText?.Confidence ?? 0;
                    continue;
                }
                seats.Add(new PlayerObservation
                {
                    SeatIndex = seat.SeatIndex, IsActive = active, Action = action,
                    BetAmount = bet, Stack = stack, Confidence = confidence,
                    RawText = string.Join(" | ", validReads.Select(r => r!.Text))
                });
            }

            // 미보정 좌석도 '미확인' 관측으로 남겨 일부 좌석만으로 상대 수를 단정하지 않습니다.
            foreach (var seat in (profile.SeatRegions ?? new()).Where(s => !s.IsHero && !s.Enabled))
                if (seats.All(s => s.SeatIndex != seat.SeatIndex))
                    seats.Add(new PlayerObservation { SeatIndex = seat.SeatIndex });
            bool allSeatsCalibrated = configuredSeats.Count == (profile.SeatRegions?.Count ?? 0) && configuredSeats.Count >= 2;
            var heroSeats = configuredSeats.Where(s => s.IsHero).ToArray();
            if (heroSeats.Length != 1) heroCommittedBet = null;
            if (heroSeats.Length != 1) { heroAction = PlayerActionType.Unknown; heroActionConfidence = 0; }
            if (!position.HasValue && heroSeats.Length == 1 && dealerSeats.Count == 1 &&
                allSeatsCalibrated && occupiedSeats.Count == configuredSeats.Count)
            {
                position = PositionFromDealer(configuredSeats.Select(s => s.SeatIndex).ToArray(),
                    heroSeats[0].SeatIndex, dealerSeats[0], profile.SeatOrderClockwise);
            }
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
                BigBlind = bigBlind, AmountUnit = profile.AmountsDisplayedInBigBlinds ? "BB" : "칩",
                HeroPosition = position, OpponentCount = opponentCount, Opponents = seats,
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
            return ReadRegion(frame, region, "에이전트 금액 입력", new List<string>());
        }
    }

    private OcrTextResult? ReadRegion(Bitmap frame, OcrRegionConfig? region, string name, List<string> warnings)
    {
        if (region?.Enabled != true) return null;
        var r = region.Bounds;
        if (r == null || !float.IsFinite(r.X) || !float.IsFinite(r.Y) || !float.IsFinite(r.Width) || !float.IsFinite(r.Height) ||
            r.X < 0 || r.Y < 0 || r.Width <= 0 || r.Height <= 0 || r.X + r.Width > 1.001 || r.Y + r.Height > 1.001)
        {
            warnings.Add($"{name} 영역을 먼저 보정하세요.");
            return null;
        }
        int x = (int)(frame.Width * r.X), y = (int)(frame.Height * r.Y);
        int w = Math.Min(frame.Width - x, (int)(frame.Width * r.Width));
        int h = Math.Min(frame.Height - y, (int)(frame.Height * r.Height));
        if (w < 4 || h < 4) { warnings.Add($"{name} 영역 해상도가 부족합니다."); return null; }
        try
        {
            using var crop = frame.Clone(new Rectangle(x, y, w, h), PixelFormat.Format24bppRgb);
            using var sourceBytes = new MemoryStream();
            crop.Save(sourceBytes, ImageFormat.Png);
            string hash = Convert.ToHexString(SHA256.HashData(sourceBytes.ToArray()));
            string key = $"{x},{y},{w},{h}";
            OcrTextResult result;
            if (_cache.TryGetValue(key, out var cached) && cached.Hash == hash) result = cached.Result;
            else
            {
                result = _recognizer != null ? _recognizer(crop) : ReadTesseract(crop);
                if (_cache.Count > 128) _cache.Clear();
                _cache[key] = (hash, result);
            }
            if (!string.IsNullOrWhiteSpace(_initializationError)) warnings.Add(_initializationError);
            double minimum = double.IsFinite(region.MinimumConfidence) ? Math.Clamp(region.MinimumConfidence, 0.3, 1) : 0.65;
            if (string.IsNullOrWhiteSpace(result.Text) || !double.IsFinite(result.Confidence) || result.Confidence < minimum)
            {
                warnings.Add($"{name} OCR 미확정 ({result.Confidence:P0}).");
                return null;
            }
            return result with { Text = Regex.Replace(result.Text, @"\s+", " ").Trim(), Confidence = Math.Clamp(result.Confidence, 0, 1) };
        }
        catch (Exception ex)
        {
            warnings.Add($"{name} OCR 오류: {ex.Message}");
            return null;
        }
    }

    private OcrTextResult ReadTesseract(Bitmap crop)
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
        int scale = Math.Clamp(72 / Math.Max(1, crop.Height), 1, 4);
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
        using var page = _engine.Process(pix, PageSegMode.SingleLine);
        return new(page.GetText() ?? "", page.GetMeanConfidence());
    }

    public static PlayerActionType ParseAction(string? text)
    {
        string s = text ?? "";
        if (Regex.IsMatch(s, @"\bALL[\s-]*IN\b|올\s*인", RegexOptions.IgnoreCase)) return PlayerActionType.AllIn;
        if (Regex.IsMatch(s, @"\bRAISE(?:D)?\b|레이즈|레이스|따당", RegexOptions.IgnoreCase)) return PlayerActionType.Raise;
        if (Regex.IsMatch(s, @"\bFOLD(?:ED)?\b|폴드|다이", RegexOptions.IgnoreCase)) return PlayerActionType.Fold;
        if (Regex.IsMatch(s, @"\bCHECK(?:ED)?\b|체크", RegexOptions.IgnoreCase)) return PlayerActionType.Check;
        if (Regex.IsMatch(s, @"\bCALL(?:ED)?\b|콜", RegexOptions.IgnoreCase)) return PlayerActionType.Call;
        if (Regex.IsMatch(s, @"\bBET\b|베팅|벳", RegexOptions.IgnoreCase)) return PlayerActionType.Bet;
        return PlayerActionType.Unknown;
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
        bool fold = Regex.IsMatch(s, @"\bFOLD\b|다이|폴드", RegexOptions.IgnoreCase);
        bool check = Regex.IsMatch(s, @"\bCHECK\b|체크", RegexOptions.IgnoreCase);
        bool call = Regex.IsMatch(s, @"\bCALL\b|콜", RegexOptions.IgnoreCase);
        bool aggressive = Regex.IsMatch(s, @"\b(?:RAISE|BET|ALL[\s-]*IN)\b|레이즈|베팅|올\s*인", RegexOptions.IgnoreCase);
        bool isTurn = fold && (check || call) && aggressive;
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
            _cache.Clear();
        }
    }
}
