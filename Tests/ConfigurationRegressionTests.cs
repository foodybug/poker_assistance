using System.IO;
using System.Text.Json;
using PokerAssistant.Agent;
using PokerAssistant.Config;
using PokerAssistant.Core;

namespace PokerAssistant.Tests;

public static class ConfigurationRegressionTests
{
    public static int RunAllTests()
    {
        int passed = 0, failed = 0;
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "PokerAssistant.ConfigurationTests"));
        string directory = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        void Check(string name, Func<bool> test)
        {
            try
            {
                if (!test()) throw new InvalidOperationException("검증 조건 불일치");
                Console.WriteLine($"[PASS] Configuration: {name}");
                passed++;
            }
            catch (Exception ex) { Console.WriteLine($"[FAIL] Configuration: {name}: {ex.Message}"); failed++; }
        }
        try
        {
            string path = Path.Combine(directory, "profiles.json");
            var manager = new ProfileManager(path);
            manager.CurrentProfile.HeroCardsRegion = new(.1f, .2f, .3f, .4f);
            Check("보정 좌표 저장·재로드 및 임시 파일 정리", () =>
            {
                var loaded = new ProfileManager(path);
                return manager.SaveProfile() && loaded.LoadProfile() &&
                    loaded.CurrentProfile.HeroCardsRegion == manager.CurrentProfile.HeroCardsRegion &&
                    !Directory.GetFiles(directory, "*.tmp").Any();
            });
            Check("교체 저장 실패는 기존 보정 파일 보존·오류 노출", () =>
            {
                string original = File.ReadAllText(path);
                bool saved;
                manager.CurrentProfile.Name = "새 보정";
                using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    saved = manager.SaveProfile();
                return !saved && manager.LastError.Length > 0 && File.ReadAllText(path) == original &&
                    !Directory.GetFiles(directory, "*.tmp").Any();
            });
            Check("창 밖 ROI는 저장 거부하고 기존 보정 보존", () =>
            {
                string original = File.ReadAllText(path);
                manager.CurrentProfile.HeroCardsRegion = new(.9f, .1f, .3f, .3f);
                return !manager.SaveProfile() && manager.LastError.Length > 0 && File.ReadAllText(path) == original;
            });
            Check("손상 JSON은 현재 정상 프로필을 덮어쓰지 않음", () =>
            {
                var good = manager.CurrentProfile = ProfileManager.GetWinjoyPreset();
                File.WriteAllText(path, "{broken");
                return !manager.LoadProfile() && manager.LastError.Length > 0 && ReferenceEquals(manager.CurrentProfile, good);
            });
            Check("null 영역·좌석과 중복 좌석은 로드 단계에서 설명과 함께 거부", () =>
            {
                foreach (string malformed in new[] { "{\"HeroCardsRegion\":null}", "{\"CallAmountRegion\":null}",
                    "{\"SeatRegions\":[null]}", "{\"SeatRegions\":[{\"SeatIndex\":1},{\"SeatIndex\":1}]}" })
                {
                    File.WriteAllText(path, malformed);
                    if (manager.LoadProfile() || manager.LastError.Length == 0) return false;
                }
                return true;
            });
            Check("비활성 OCR 영역은 빈 좌표로 보존·활성 영역은 유효성 검사", () =>
            {
                manager.CurrentProfile = ProfileManager.GetWinjoyPreset();
                if (!manager.SaveProfile()) return false;
                manager.CurrentProfile.CallAmountRegion.Enabled = true;
                return !manager.SaveProfile() && manager.LastError.Length > 0;
            });

            string settingsDirectory = Path.Combine(directory, "agent");
            var settings = new AgentSettingsStore(settingsDirectory);
            const string profile = "설정 회귀 테스트";
            settings.Save(new AgentConfiguration { ProfileName = profile, MaximumActionAmount = 15 });
            string settingsPath = Directory.GetFiles(settingsDirectory, "*.json").Single();
            Check("null 버튼·중복 행동·알 수 없는 행동·잘못된 활성 ROI는 안전한 기본값 복구", () =>
            {
                var malformed = new[]
                {
                    new AgentConfiguration { ProfileName = profile, Buttons = new() { null! } },
                    new AgentConfiguration { ProfileName = profile, Buttons = new() { new() { Action = PlayerActionType.Call }, new() { Action = PlayerActionType.Call } } },
                    new AgentConfiguration { ProfileName = profile, Buttons = new() { new() { Action = (PlayerActionType)999 } } },
                    new AgentConfiguration { ProfileName = profile, Buttons = new() { new() { Action = PlayerActionType.Call, Enabled = true, Bounds = new(-.1f, 0, .2f, .2f) } } }
                };
                foreach (var config in malformed)
                {
                    File.WriteAllText(settingsPath, JsonSerializer.Serialize(config));
                    var recovered = settings.Load(profile);
                    if (recovered.Buttons.Count != 6 || recovered.Buttons.Any(binding => binding.Enabled) ||
                        recovered.MaximumActionAmount != 0 || settings.LastError.Length == 0) return false;
                }
                return true;
            });
            Check("정상 부분 버튼 보정은 유지하고 누락 행동만 비활성 추가", () =>
            {
                var bounds = new RectF(.6f, .8f, .2f, .1f);
                settings.Save(new AgentConfiguration { ProfileName = profile, MaximumActionAmount = 15,
                    Buttons = new() { new() { Action = PlayerActionType.Call, Enabled = true, Bounds = bounds } } });
                var loaded = settings.Load(profile);
                return settings.LastError.Length == 0 && loaded.Buttons.Count == 6 && loaded.MaximumActionAmount == 15 &&
                    loaded.Buttons.Single(binding => binding.Enabled).Bounds == bounds;
            });

            string executable = Path.Combine(directory, "PokerAssistant.exe");
            File.WriteAllText(executable, "fixture, never launched");
            Check("이전 바로가기만 있어도 자동 시작 ON으로 감지·해제는 두 위치 정리", () =>
            {
                var store = new FakeStartupStore { Shortcut = true };
                var startup = new WindowsStartupService(store);
                return startup.IsEnabled(out _) && startup.SetEnabled(false, "", out _) &&
                    !store.Shortcut && store.Command == null && !startup.IsEnabled(out _);
            });
            Check("자동 시작은 바로가기 제거 후 인용된 실행 경로 한 건만 등록", () =>
            {
                var store = new FakeStartupStore { Shortcut = true };
                var startup = new WindowsStartupService(store);
                return startup.SetEnabled(true, executable, out _) && !store.Shortcut &&
                    store.Command == $"\"{executable}\"" && string.Join(",", store.Operations) == "delete-shortcut,write-run";
            });
            Check("이전 바로가기 제거 실패 시 중복 등록을 추가하지 않음", () =>
            {
                var store = new FakeStartupStore { Shortcut = true, FailDelete = true };
                return !new WindowsStartupService(store).SetEnabled(true, executable, out string error) &&
                    error.Length > 0 && store.Command == null && !store.Operations.Contains("write-run");
            });
            Check("한 등록 위치의 해제 실패도 다른 위치 정리를 시도하고 오류 표시", () =>
            {
                var store = new FakeStartupStore { Shortcut = true, FailWrite = true };
                return !new WindowsStartupService(store).SetEnabled(false, "", out string error) &&
                    error.Length > 0 && !store.Shortcut && store.Operations.Contains("delete-shortcut");
            });
            Check("없는 실행 파일은 사용자 시작 설정을 변경하지 않음", () =>
            {
                var store = new FakeStartupStore();
                return !new WindowsStartupService(store).SetEnabled(true, Path.Combine(directory, "missing.exe"), out _) && store.Operations.Count == 0;
            });
        }
        finally
        {
            string full = Path.GetFullPath(directory);
            if (full.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(Path.GetFileName(full), "N", out _) && Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
        Console.WriteLine($"=== Configuration regression: {passed} passed, {failed} failed; native startup changes 0 ===");
        return failed;
    }

    private sealed class FakeStartupStore : IStartupRegistrationStore
    {
        public string? Command;
        public bool Shortcut, FailWrite, FailDelete;
        public readonly List<string> Operations = new();
        public string? ReadRunCommand() => Command;
        public void WriteRunCommand(string? command)
        {
            Operations.Add("write-run");
            if (FailWrite) throw new IOException("가짜 레지스트리 실패");
            Command = command;
        }
        public bool LegacyShortcutExists => Shortcut;
        public void DeleteLegacyShortcut()
        {
            Operations.Add("delete-shortcut");
            if (FailDelete) throw new IOException("가짜 바로가기 실패");
            Shortcut = false;
        }
    }
}
