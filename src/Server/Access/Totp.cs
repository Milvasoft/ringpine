using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace LogServer.Access;

/// <summary>Doğrulama uygulaması kodu (RFC 6238): 6 hane, 30 saniye.</summary>
public static class Totp
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private static readonly ConcurrentDictionary<string, long> Used = new();

    public static string NewSecret()
    {
        var b = RandomNumberGenerator.GetBytes(20);
        var s = new StringBuilder(32);
        for (var i = 0; i < 32; i++) { var bit = i * 5; var v = (b[bit / 8] << 8) | (bit / 8 + 1 < b.Length ? b[bit / 8 + 1] : 0); s.Append(Alphabet[(v >> (11 - bit % 8)) & 31]); }
        return s.ToString();
    }

    public static string Code(string secret, long step)
    {
        var key = new byte[secret.Length * 5 / 8];
        for (var i = 0; i < key.Length * 8; i++) if ((Alphabet.IndexOf(secret[i / 5]) >> (4 - i % 5) & 1) == 1) key[i / 8] |= (byte)(128 >> i % 8);
        Span<byte> msg = stackalloc byte[8], h = stackalloc byte[20];
        BinaryPrimitives.WriteInt64BigEndian(msg, step);
        HMACSHA1.HashData(key, msg, h);
        return ((BinaryPrimitives.ReadInt32BigEndian(h[(h[19] & 15)..]) & 0x7fffffff) % 1_000_000).ToString("D6");
    }

    /// <summary>Saat farkı için bir önceki ve sonraki kod da kabul edilir. Aynı kod ikinci kez kabul edilmez.</summary>
    public static bool Check(string userId, string secret, string code, DateTimeOffset now)
    {
        code = code.Replace(" ", "");
        if (secret.Length == 0 || code.Length != 6) return false;
        var step = now.ToUnixTimeSeconds() / 30;
        for (var s = step - 1; s <= step + 1; s++)
        {
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, s)), Encoding.UTF8.GetBytes(code))) continue;
            lock (Used)
            {
                if (Used.TryGetValue(userId, out var last) && s <= last) return false;
                Used[userId] = s;
                return true;
            }
        }

        return false;
    }

    public static string[] NewRecovery() => [.. Enumerable.Range(0, 10).Select(_ => { var h = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(5)); return h[..5] + "-" + h[5..]; })];
    public static string Hash(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code.Trim().ToLowerInvariant())));
}
