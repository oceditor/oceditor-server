using System.Security.Cryptography;
using System.Text;

namespace OcEditor.Server;

/// <summary>与 @oceditor/core utils/id.ts 完全一致的 ID 生成（ULID）与时间格式。</summary>
public static class Ids
{
    private const string EncodingChars = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int TimeLength = 10;
    private const int RandomLength = 16;

    public static string Ulid(long timestamp = 0)
    {
        if (timestamp == 0) timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var time = new StringBuilder(TimeLength);
        var rest = timestamp;
        for (var index = 0; index < TimeLength; index++)
        {
            var mod = (int)(rest % 32);
            time.Insert(0, EncodingChars[mod]);
            rest = (rest - mod) / 32;
        }

        var bytes = RandomNumberGenerator.GetBytes(RandomLength);
        var random = new StringBuilder(RandomLength);
        foreach (var value in bytes) random.Append(EncodingChars[value % 32]);
        return time.Append(random).ToString();
    }

    public static string New(string prefix) => $"{prefix}_{Ulid()}";

    /// <summary>ISO-8601 毫秒精度（与 JS Date.toISOString 输出一致）。</summary>
    public static string NowIso() =>
        DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
