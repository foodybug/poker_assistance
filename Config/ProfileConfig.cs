using System;
using System.IO;
using System.Text.Json;

namespace PokerAssistant.Config;

public record RectF(float X, float Y, float Width, float Height)
{
    public static RectF Zero => new(0, 0, 0, 0);
}

/// <summary>실제로 보정한 영역만 사용합니다. 미설정 영역을 임의 좌표로 추측하지 않습니다.</summary>
public class OcrRegionConfig
{
    public bool Enabled { get; set; }
    public RectF Bounds { get; set; } = RectF.Zero;
    public double MinimumConfidence { get; set; } = 0.65;
}

public class SeatRegionConfig
{
    public int SeatIndex { get; set; }
    public bool IsHero { get; set; }
    public bool Enabled { get; set; }
    public OcrRegionConfig DealerRegion { get; set; } = new();
    public OcrRegionConfig ActionRegion { get; set; } = new();
    public OcrRegionConfig BetRegion { get; set; } = new();
    public OcrRegionConfig StackRegion { get; set; } = new();
    public OcrRegionConfig NameRegion { get; set; } = new();
    public OcrRegionConfig AlternateNameRegion { get; set; } = new();
    public OcrRegionConfig AlternateStackRegion { get; set; } = new();
    public OcrRegionConfig PresenceRegion { get; set; } = new();
    public OcrRegionConfig CardsRegion { get; set; } = new();
}

public class GameProfile
{
    public string Name { get; set; } = "기본 프로필";
    public string TargetWindowKeyword { get; set; } = "";
    
    // Normalized coordinates (0.0f - 1.0f) relative to game window
    // Standard bottom-center seating for Hero & Action Gauge
    public RectF HeroCardsRegion { get; set; } = new(0.35f, 0.62f, 0.30f, 0.24f);
    public RectF BoardCardsRegion { get; set; } = new(0.25f, 0.34f, 0.50f, 0.18f);
    // Bottom-center region (하단 중앙: X 24%~76%, Y 68%~96%) for timer gauge and action controls
    public RectF TimerGaugeRegion { get; set; } = new(0.24f, 0.68f, 0.52f, 0.28f);
    public RectF ActionButtonsRegion { get; set; } = new(0.50f, 0.82f, 0.46f, 0.16f);
    public RectF PotRegion { get; set; } = new(0.38f, 0.22f, 0.24f, 0.08f);

    public OcrRegionConfig CallAmountRegion { get; set; } = new();
    public OcrRegionConfig HeroStackRegion { get; set; } = new();
    public OcrRegionConfig PositionRegion { get; set; } = new();
    public OcrRegionConfig OpponentCountRegion { get; set; } = new();
    public OcrRegionConfig BigBlindRegion { get; set; } = new();
    public List<SeatRegionConfig> SeatRegions { get; set; } = new();
    public bool SeatOrderClockwise { get; set; } = true;
    public bool AmountsDisplayedInBigBlinds { get; set; }
    public bool ActionButtonsOcrEnabled { get; set; } = true;
    public bool VisualDealerDetectionEnabled { get; set; }

    // Turn Detection sensitivity
    public float TurnSaturationThreshold { get; set; } = 0.25f;
    public float TurnBrightnessChangeThreshold { get; set; } = 0.10f;
}

public class ProfileManager
{
    private static readonly string DefaultConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PokerAssistant",
        "profiles.json"
    );

    private readonly string _configPath;
    public string ConfigurationPath => _configPath;
    public string LastError { get; private set; } = "";

    public GameProfile CurrentProfile { get; set; }

    public ProfileManager(string? configPath = null)
    {
        _configPath = Path.GetFullPath(configPath ?? DefaultConfigPath);
        CurrentProfile = GetWinjoyPreset(); // Default to Winjoy / WPL
    }

    public static GameProfile GetNetmarblePreset()
    {
        return new GameProfile
        {
            Name = "넷마블 포커 (Netmarble)",
            TargetWindowKeyword = "netmarble;넷마블;포커;골드윙",
            HeroCardsRegion = new(0.35f, 0.62f, 0.30f, 0.24f),
            BoardCardsRegion = new(0.25f, 0.34f, 0.50f, 0.18f),
            // 타겟 윈도우 하단 중앙 기준 타이머 및 액션 감시 (X: 24%~76%, Y: 68%~96%)
            TimerGaugeRegion = new(0.24f, 0.68f, 0.52f, 0.28f),
            ActionButtonsRegion = new(0.50f, 0.82f, 0.46f, 0.16f),
            PotRegion = new(0.38f, 0.22f, 0.24f, 0.08f)
        };
    }

    public static GameProfile GetWinjoyPreset()
    {
        return new GameProfile
        {
            Name = "윈조이 포커 (Winjoy / WPL)",
            TargetWindowKeyword = "wpl;wplpoker;winjoy;윈조이;엠게임;포커",
            SeatRegions = Enumerable.Range(0, 6).Select(i => new SeatRegionConfig
            {
                SeatIndex = i, IsHero = i == 0
            }).ToList(),
            HeroCardsRegion = new(0.35f, 0.62f, 0.30f, 0.24f),
            BoardCardsRegion = new(0.25f, 0.34f, 0.50f, 0.18f),
            // 타겟 윈도우 하단 중앙 기준 타이머 및 액션 감시 (X: 24%~76%, Y: 68%~96%)
            TimerGaugeRegion = new(0.24f, 0.68f, 0.52f, 0.28f),
            ActionButtonsRegion = new(0.50f, 0.82f, 0.46f, 0.16f),
            PotRegion = new(0.38f, 0.22f, 0.24f, 0.08f)
        };
    }

    public static GameProfile GetCustomPreset()
    {
        return new GameProfile
        {
            Name = "사용자 정의 (Custom)",
            TargetWindowKeyword = "",
            HeroCardsRegion = new(0.35f, 0.62f, 0.30f, 0.24f),
            BoardCardsRegion = new(0.25f, 0.34f, 0.50f, 0.18f),
            TimerGaugeRegion = new(0.24f, 0.68f, 0.52f, 0.28f),
            ActionButtonsRegion = new(0.50f, 0.82f, 0.46f, 0.16f),
            PotRegion = new(0.38f, 0.22f, 0.24f, 0.08f)
        };
    }

    public bool SaveProfile()
    {
        LastError = "";
        string temporary = _configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            ValidateProfile(CurrentProfile);
            string? dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(CurrentProfile, new JsonSerializerOptions { WriteIndented = true });
            // 완성된 파일만 교체하여 쓰기 실패 시 기존 보정 파일을 보존합니다.
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false), leaveOpen: true))
                {
                    writer.Write(json);
                    writer.Flush();
                }
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _configPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"보정 설정을 저장하지 못했습니다: {ex.Message}";
            return false;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch { /* 원래 저장 실패 사유를 유지합니다. */ }
        }
    }

    public bool LoadProfile()
    {
        LastError = "";
        try
        {
            if (!File.Exists(_configPath)) return true;
            string json = File.ReadAllText(_configPath);
            var loaded = JsonSerializer.Deserialize<GameProfile>(json)
                ?? throw new InvalidDataException("프로필 내용이 비어 있습니다.");
            ValidateProfile(loaded);
            CurrentProfile = loaded;
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"보정 설정을 불러오지 못했습니다. 현재 프로필을 유지합니다: {ex.Message}";
            return false;
        }
    }

    public static bool IsValidRegion(RectF? bounds) => bounds != null &&
        float.IsFinite(bounds.X) && float.IsFinite(bounds.Y) && float.IsFinite(bounds.Width) && float.IsFinite(bounds.Height) &&
        bounds.X >= 0 && bounds.Y >= 0 && bounds.Width > 0 && bounds.Height > 0 &&
        bounds.X + bounds.Width <= 1.000001f && bounds.Y + bounds.Height <= 1.000001f;

    private static void ValidateProfile(GameProfile profile)
    {
        if (profile == null || string.IsNullOrWhiteSpace(profile.Name) || profile.TargetWindowKeyword == null)
            throw new InvalidDataException("프로필 이름 또는 대상 창 설정이 올바르지 않습니다.");
        if (new[] { profile.HeroCardsRegion, profile.BoardCardsRegion, profile.TimerGaugeRegion, profile.ActionButtonsRegion, profile.PotRegion }
            .Any(bounds => !IsValidRegion(bounds)))
            throw new InvalidDataException("카드·보드·타이머·액션·팟 영역은 게임 창 안의 유효한 사각형이어야 합니다.");
        ValidateOcrRegion(profile.CallAmountRegion);
        ValidateOcrRegion(profile.HeroStackRegion);
        ValidateOcrRegion(profile.PositionRegion);
        ValidateOcrRegion(profile.OpponentCountRegion);
        ValidateOcrRegion(profile.BigBlindRegion);
        if (profile.SeatRegions == null || profile.SeatRegions.Any(seat => seat == null))
            throw new InvalidDataException("좌석 설정이 손상되었습니다.");
        if (profile.SeatRegions.Any(seat => seat.SeatIndex is < 0 or > 9) ||
            profile.SeatRegions.GroupBy(seat => seat.SeatIndex).Any(group => group.Count() > 1) ||
            profile.SeatRegions.Count(seat => seat.IsHero) > 1)
            throw new InvalidDataException("좌석 번호 또는 내 좌석 설정이 중복되거나 올바르지 않습니다.");
        foreach (var seat in profile.SeatRegions)
        {
            ValidateOcrRegion(seat.DealerRegion);
            ValidateOcrRegion(seat.ActionRegion);
            ValidateOcrRegion(seat.BetRegion);
            ValidateOcrRegion(seat.StackRegion);
            ValidateOcrRegion(seat.NameRegion);
            ValidateOcrRegion(seat.AlternateNameRegion);
            ValidateOcrRegion(seat.AlternateStackRegion);
            ValidateOcrRegion(seat.PresenceRegion);
            ValidateOcrRegion(seat.CardsRegion);
        }
        if (!float.IsFinite(profile.TurnSaturationThreshold) || profile.TurnSaturationThreshold is < 0 or > 1 ||
            !float.IsFinite(profile.TurnBrightnessChangeThreshold) || profile.TurnBrightnessChangeThreshold is < 0 or > 1)
            throw new InvalidDataException("턴 감지 기준은 0에서 1 사이여야 합니다.");
    }

    private static void ValidateOcrRegion(OcrRegionConfig? region)
    {
        if (region == null || region.Bounds == null || !double.IsFinite(region.MinimumConfidence) || region.MinimumConfidence is < 0 or > 1 ||
            region.Enabled && !IsValidRegion(region.Bounds))
            throw new InvalidDataException("OCR 영역 또는 신뢰도 설정이 올바르지 않습니다. 해당 영역을 다시 보정하세요.");
    }
}
