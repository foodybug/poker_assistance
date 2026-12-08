using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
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
