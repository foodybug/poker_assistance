using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PokerAssistant.Agent;

/// <summary>사용자 전용 디렉터리의 JSONL 이벤트 로그입니다. 동일 Id의 마지막 이벤트가 현재 기록입니다.</summary>
public sealed class PlayJournal
{
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true
    };
    private readonly string _directory;
    private readonly string _path;
    private readonly object _gate;
    private readonly string _mutexName;
    private string[] _lastErrors = Array.Empty<string>();

    public PlayJournal(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _path = Path.Combine(_directory, "plays.jsonl");
        _gate = Gates.GetOrAdd(_path, _ => new object());
        _mutexName = "Local\\PokerAssistant.PlayJournal." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        Directory.CreateDirectory(_directory);
    }

    public string FilePath => _path;
    public IReadOnlyList<string> LastErrors { get { lock (_gate) return _lastErrors.ToArray(); } }

    public void Append(RecordedPlay play)
    {
        ArgumentNullException.ThrowIfNull(play);
        if (play.Id == Guid.Empty) throw new ArgumentException("플레이 Id는 비어 있을 수 없습니다.", nameof(play));
        byte[] line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(play, JsonOptions) + "\n");
        lock (_gate)
        {
            using var mutex = new Mutex(false, _mutexName);
            bool acquired = Acquire(mutex);
            try
            {
                Directory.CreateDirectory(_directory);
                bool needsSeparator = false;
                if (File.Exists(_path))
                {
                    using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (input.Length > 0)
                    {
                        input.Position = input.Length - 1;
                        needsSeparator = input.ReadByte() != '\n';
                    }
                }
                // 전체 파일을 다시 쓰지 않습니다. 프로세스 mutex로 한 이벤트씩 추가하고 디스크에 flush합니다.
                // 프로세스 종료로 마지막 행이 잘린 경우 다음 이벤트 앞에 경계를 넣고 Load가 손상 행만 건너뜁니다.
                byte[] buffer = needsSeparator ? new byte[line.Length + 1] : line;
                if (needsSeparator) { buffer[0] = (byte)'\n'; Buffer.BlockCopy(line, 0, buffer, 1, line.Length); }
                using var output = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read, 81920, FileOptions.WriteThrough);
                output.Write(buffer);
                output.Flush(flushToDisk: true);
            }
            catch (Exception ex)
            {
                _lastErrors = new[] { $"플레이 기록 저장 실패: {ex.Message}" };
                throw;
            }
            finally
            {
                if (acquired) mutex.ReleaseMutex();
            }
        }
    }

    public IReadOnlyList<RecordedPlay> Load()
    {
        lock (_gate)
        {
            using var mutex = new Mutex(false, _mutexName);
            bool acquired = Acquire(mutex);
            var errors = new List<string>();
            var latest = new Dictionary<Guid, RecordedPlay>();
            try
            {
                if (!File.Exists(_path)) { _lastErrors = Array.Empty<string>(); return Array.Empty<RecordedPlay>(); }
                using var input = new StreamReader(_path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                int number = 0;
                while (input.ReadLine() is { } line)
                {
                    number++;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var play = JsonSerializer.Deserialize<RecordedPlay>(line, JsonOptions);
                        if (play == null || play.Id == Guid.Empty || play.Before == null ||
                            play.Before.HeroCards == null || play.Before.BoardCards == null || play.Before.Opponents == null ||
                            play.Before.ActionHistory == null || play.Before.Warnings == null ||
                            play.After != null && (play.After.HeroCards == null || play.After.BoardCards == null || play.After.Opponents == null ||
                                play.After.ActionHistory == null || play.After.Warnings == null) ||
                            !Enum.IsDefined(play.Source) || !Enum.IsDefined(play.Confirmation) || !Enum.IsDefined(play.Action))
                            throw new JsonException("필수 필드가 올바르지 않습니다.");
                        latest[play.Id] = play;
                    }
                    catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
                    {
                        errors.Add($"{number}행 손상/불완전 이벤트를 건너뛰었습니다: {ex.Message}");
                    }
                }
                _lastErrors = errors.ToArray();
                return latest.Values.OrderBy(p => p.RecordedAtUtc).ThenBy(p => p.Id).ToArray();
            }
            catch (Exception ex)
            {
                _lastErrors = errors.Append($"플레이 기록 읽기 실패: {ex.Message}").ToArray();
                throw;
            }
            finally { if (acquired) mutex.ReleaseMutex(); }
        }
    }

    private static bool Acquire(Mutex mutex)
    {
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(10))) throw new IOException("다른 프로세스의 플레이 기록 저장이 끝나지 않았습니다.");
            return true;
        }
        catch (AbandonedMutexException) { return true; }
    }
}
