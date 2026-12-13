using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using PokerAssistant.Config;
using PokerAssistant.Core;

namespace PokerAssistant.Agent;

public sealed class AgentSettingsStore
{
    public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PokerAssistant", "Agent");
    private readonly string _directory;
    public string LastError { get; private set; } = "";
    public AgentSettingsStore(string directory) => _directory = directory;

    public AgentConfiguration Load(string profileName)
    {
        LastError = "";
        var configuration = new AgentConfiguration { ProfileName = profileName };
        try
        {
            string path = ConfigPath(profileName);
            if (File.Exists(path)) configuration = JsonSerializer.Deserialize<AgentConfiguration>(File.ReadAllText(path)) ?? configuration;
            if (configuration.ProfileName != profileName) throw new InvalidDataException("에이전트 설정의 게임 프로필이 다릅니다.");
            if (configuration.Buttons == null || configuration.BetInputRegion == null)
                throw new InvalidDataException("에이전트 버튼 또는 입력칸 설정이 손상되었습니다.");
            if (configuration.Buttons.Any(binding => binding == null || binding.Bounds == null ||
                    !Enum.IsDefined(binding.Action) || binding.Action == PlayerActionType.Unknown ||
                    binding.Enabled && !ProfileManager.IsValidRegion(binding.Bounds)) ||
                configuration.Buttons.GroupBy(binding => binding.Action).Any(group => group.Count() > 1))
                throw new InvalidDataException("에이전트 버튼 목록에 빈 항목·중복 행동·잘못된 영역이 있습니다. 버튼을 다시 보정하세요.");
            var input = configuration.BetInputRegion;
            if (input.Bounds == null || input.Enabled && !ProfileManager.IsValidRegion(input.Bounds) ||
                !double.IsFinite(input.MinimumConfidence) || input.MinimumConfidence is < 0 or > 1 ||
                !double.IsFinite(configuration.MinimumConfidence) || configuration.MinimumConfidence is < 0 or > 1 ||
                !double.IsFinite(configuration.MaximumActionAmount) || configuration.MaximumActionAmount < 0 ||
                configuration.MinimumExamples < 1 || configuration.MaximumActionsPerSession < 1 || configuration.MaximumFrameAge <= TimeSpan.Zero)
                throw new InvalidDataException("에이전트 입력칸·신뢰도·실행 한도 설정이 올바르지 않습니다.");
        }
        catch (Exception ex) { LastError = ex.Message; configuration = new() { ProfileName = profileName }; }
        foreach (var action in Enum.GetValues<PlayerActionType>().Where(a => a != PlayerActionType.Unknown))
            if (!configuration.Buttons.Any(b => b.Action == action)) configuration.Buttons.Add(new AgentButtonBinding { Action = action });
        return configuration;
    }

    public void Save(AgentConfiguration configuration)
    {
        Directory.CreateDirectory(_directory);
        string path = ConfigPath(configuration.ProfileName);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(configuration, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, true);
            LastError = "";
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private string ConfigPath(string profileName) => Path.Combine(_directory, "controls-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profileName)))[..16] + ".json");
}
