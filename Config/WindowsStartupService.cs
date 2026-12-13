using System.IO;
using Microsoft.Win32;

namespace PokerAssistant.Config;

/// <summary>실제 시작 프로그램 설정과 회귀 테스트의 가짜 저장소를 분리합니다.</summary>
public interface IStartupRegistrationStore
{
    string? ReadRunCommand();
    void WriteRunCommand(string? command);
    bool LegacyShortcutExists { get; }
    void DeleteLegacyShortcut();
}

/// <summary>등록은 HKCU Run 한 곳으로 통일하고 이전 시작 폴더 바로가기를 정리합니다.</summary>
public sealed class WindowsStartupService
{
    private readonly IStartupRegistrationStore _store;
    public WindowsStartupService(IStartupRegistrationStore? store = null) => _store = store ?? new WindowsStartupRegistrationStore();

    public bool IsEnabled(out string error)
    {
        error = "";
        try { return !string.IsNullOrWhiteSpace(_store.ReadRunCommand()) || _store.LegacyShortcutExists; }
        catch (Exception ex) { error = $"시작 프로그램 설정을 확인하지 못했습니다: {ex.Message}"; return false; }
    }

    public bool SetEnabled(bool enabled, string executablePath, out string error)
    {
        error = "";
        if (enabled)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(executablePath) || executablePath.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
                    throw new InvalidDataException("실행 파일 경로가 올바르지 않습니다.");
                string fullPath = Path.GetFullPath(executablePath);
                if (!fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
                    throw new FileNotFoundException("시작 프로그램에 등록할 실행 파일을 찾지 못했습니다.", fullPath);
                // 바로가기 제거에 실패하면 이중 등록을 추가하지 않습니다.
                _store.DeleteLegacyShortcut();
                _store.WriteRunCommand($"\"{fullPath}\"");
                return true;
            }
            catch (Exception ex) { error = $"시작 프로그램을 등록하지 못했습니다: {ex.Message}"; return false; }
        }

        var errors = new List<string>();
        try { _store.WriteRunCommand(null); } catch (Exception ex) { errors.Add(ex.Message); }
        try { _store.DeleteLegacyShortcut(); } catch (Exception ex) { errors.Add(ex.Message); }
        if (errors.Count == 0) return true;
        error = $"시작 프로그램을 완전히 해제하지 못했습니다: {string.Join("; ", errors)}";
        return false;
    }

    private sealed class WindowsStartupRegistrationStore : IStartupRegistrationStore
    {
        private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "PokerAssistant";
        private static string ShortcutPath
        {
            get
            {
                string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                if (string.IsNullOrWhiteSpace(startup)) throw new DirectoryNotFoundException("Windows 시작 폴더를 찾지 못했습니다.");
                return Path.Combine(startup, "PokerAssistant.lnk");
            }
        }
        public string? ReadRunCommand()
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(ValueName) as string;
        }
        public void WriteRunCommand(string? command)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
                ?? throw new IOException("시작 프로그램 레지스트리를 열지 못했습니다.");
            if (command == null) key.DeleteValue(ValueName, throwOnMissingValue: false);
            else key.SetValue(ValueName, command, RegistryValueKind.String);
        }
        public bool LegacyShortcutExists => File.Exists(ShortcutPath);
        public void DeleteLegacyShortcut() => File.Delete(ShortcutPath);
    }
}
