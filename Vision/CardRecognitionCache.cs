using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PokerAssistant.Vision;

public enum CardRegionRole { Hero, Board }

public readonly record struct CardModelState(bool IsInitialized, bool HasRankModel, bool HasSuitModel);

/// <summary>동일한 카드 영역의 원시 검출만 재사용합니다. 프레임 시각이나 테이블 합의는 저장하지 않습니다.</summary>
public sealed class CardRecognitionCache
{
    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> _entries = new();
    private readonly LinkedList<CacheEntry> _recent = new();
    private long _generation;

    private readonly record struct CacheKey(CardRegionRole Role, CardModelState Model, int Width, int Height, string Hash);
    private sealed record CacheEntry(CacheKey Key, byte[] Pixels, CardRecognitionEngine.CardDetection Detection);

    public CardRecognitionCache(int capacity = 32)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public int Count { get { lock (_gate) return _entries.Count; } }

    public CardRecognitionEngine.CardDetection GetOrAdd(Bitmap crop, CardRegionRole role, CardModelState modelState,
        Func<Bitmap, CardRecognitionEngine.CardDetection> detect)
    {
        ArgumentNullException.ThrowIfNull(crop);
        ArgumentNullException.ThrowIfNull(detect);
        if (!Enum.IsDefined(role)) throw new ArgumentOutOfRangeException(nameof(role));
        byte[] pixels = ReadPixels(crop);
        var key = new CacheKey(role, modelState, crop.Width, crop.Height, Convert.ToHexString(SHA256.HashData(pixels)));
        long generation;
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing) && pixels.AsSpan().SequenceEqual(existing.Value.Pixels))
            {
                _recent.Remove(existing);
                _recent.AddFirst(existing);
                return Copy(existing.Value.Detection);
            }
            generation = _generation;
        }

        // 검출 중에도 캡처 대상 변경/종료에서 Reset을 즉시 처리할 수 있습니다.
        var detection = Copy(detect(crop));
        lock (_gate)
        {
            if (generation == _generation)
            {
                if (_entries.Remove(key, out var previous)) _recent.Remove(previous);
                var added = _recent.AddFirst(new CacheEntry(key, pixels, detection));
                _entries.Add(key, added);
                while (_entries.Count > _capacity)
                {
                    var oldest = _recent.Last!;
                    _entries.Remove(oldest.Value.Key);
                    _recent.RemoveLast();
                }
            }
        }
        return Copy(detection);
    }

    public void Reset()
    {
        lock (_gate)
        {
            _generation++;
            _entries.Clear();
            _recent.Clear();
        }
    }

    private static CardRecognitionEngine.CardDetection Copy(CardRecognitionEngine.CardDetection detection)
        => detection with { Cards = detection.Cards.ToList() };

    private static byte[] ReadPixels(Bitmap image)
    {
        int rowLength = checked(image.Width * 4);
        byte[] pixels = new byte[checked(rowLength * image.Height)];
        var format = image.PixelFormat;
        if (format is PixelFormat.Format32bppArgb or PixelFormat.Format32bppRgb or PixelFormat.Format24bppRgb)
        {
            var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, format);
            try
            {
                if (format == PixelFormat.Format24bppRgb)
                {
                    byte[] row = new byte[checked(image.Width * 3)];
                    for (int y = 0; y < image.Height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                        for (int x = 0; x < image.Width; x++)
                        {
                            int offset = y * rowLength + x * 4;
                            pixels[offset] = row[x * 3]; pixels[offset + 1] = row[x * 3 + 1];
                            pixels[offset + 2] = row[x * 3 + 2]; pixels[offset + 3] = 255;
                        }
                    }
                }
                else
                {
                    for (int y = 0; y < image.Height; y++)
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * rowLength, rowLength);
                    if (format == PixelFormat.Format32bppRgb)
                        for (int offset = 3; offset < pixels.Length; offset += 4) pixels[offset] = 255;
                }
            }
            finally { image.UnlockBits(data); }
        }
        else
        {
            for (int y = 0; y < image.Height; y++)
                for (int x = 0; x < image.Width; x++)
                {
                    var color = image.GetPixel(x, y);
                    int offset = y * rowLength + x * 4;
                    pixels[offset] = color.B; pixels[offset + 1] = color.G;
                    pixels[offset + 2] = color.R; pixels[offset + 3] = color.A;
                }
        }
        return pixels;
    }
}
