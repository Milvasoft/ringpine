using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace LogServer.Ingest;

/// <summary>MessagePack okuyucusu. Yalnızca verilen dilimi okur; bildirilen boyutlar yer ayırmadan önce dilimle karşılaştırılır.</summary>
internal ref struct MsgPack(ReadOnlySpan<byte> data)
{
    public enum Kind { Nil, Bool, Int, UInt, Float, Str, Bin, Array, Map, Ext }
    public const int MaxDepth = 32;
    /// <summary>Dizi ve eşlemeden yazılan JSON'un en uzun hali; alanlar zaten çok daha kısa kesilir.</summary>
    private const int MaxText = 1 << 20;

    private readonly ReadOnlySpan<byte> _b = data;
    private int _i;

    public readonly bool End => _i >= _b.Length;
    public readonly int Position => _i;

    /// <summary>Bir değerin başlığı, içeriğinin baytı ve içindeki değer sayısı. Başlık tamam değilse false.</summary>
    public static bool Header(ReadOnlySpan<byte> b, out Kind kind, out int head, out long body, out long children)
    {
        (kind, head, body, children) = (Kind.Nil, 1, 0, 0);
        if (b.IsEmpty) return false;
        var c = b[0];
        switch (c)
        {
            case <= 0x7f: kind = Kind.UInt; return true;
            case <= 0x8f: kind = Kind.Map; children = (c & 15) * 2; return true;
            case <= 0x9f: kind = Kind.Array; children = c & 15; return true;
            case <= 0xbf: kind = Kind.Str; body = c & 31; return true;
            case 0xc0: return true;
            case 0xc1: throw new BadPayloadException("invalid MessagePack");
            case <= 0xc3: kind = Kind.Bool; return true;
            case <= 0xc6: kind = Kind.Bin; return Size(b, 1 << (c - 0xc4), out head, out body);
            case <= 0xc9: kind = Kind.Ext; if (!Size(b, 1 << (c - 0xc7), out head, out body)) return false; head++; return b.Length >= head;
            case <= 0xcb: kind = Kind.Float; body = c == 0xca ? 4 : 8; return true;
            case <= 0xcf: kind = Kind.UInt; body = 1 << (c - 0xcc); return true;
            case <= 0xd3: kind = Kind.Int; body = 1 << (c - 0xd0); return true;
            case <= 0xd8: kind = Kind.Ext; head = 2; body = 1 << (c - 0xd4); return b.Length >= 2;
            case <= 0xdb: kind = Kind.Str; return Size(b, 1 << (c - 0xd9), out head, out body);
            case <= 0xdd: kind = Kind.Array; return Size(b, c == 0xdc ? 2 : 4, out head, out children);
            case <= 0xdf: kind = Kind.Map; if (!Size(b, c == 0xde ? 2 : 4, out head, out children)) return false; children *= 2; return true;
            default: kind = Kind.Int; return true;
        }
    }

    private static bool Size(ReadOnlySpan<byte> b, int width, out int head, out long n)
    {
        head = 1 + width; n = 0;
        if (b.Length < head) return false;
        n = width == 1 ? b[1] : width == 2 ? BinaryPrimitives.ReadUInt16BigEndian(b[1..]) : BinaryPrimitives.ReadUInt32BigEndian(b[1..]);
        return true;
    }

    public readonly Kind Peek() => Header(_b[_i..], out var k, out _, out _, out _) ? k : throw Bad();

    /// <summary>Sıradaki değer. Metin, bayt ve sayılarda içerik okunur; dizi ve eşlemede yalnızca başlık.</summary>
    /// <param name="count">Dizideki öğe ya da eşlemedeki çift sayısı.</param>
    public Kind Next(out ReadOnlySpan<byte> bytes, out int count)
    {
        var b = _b[_i..];
        if (!Header(b, out var k, out var head, out var body, out var children) || head + body > b.Length || children > b.Length - head) throw Bad();
        // Kısa sayılar ve doğru/yanlış başlığın kendisidir
        bytes = body == 0 && k is Kind.Int or Kind.UInt or Kind.Bool ? b[..1] : b.Slice(head, (int)body);
        count = (int)(k == Kind.Map ? children / 2 : children);
        _i += head + (int)body;
        return k;
    }

    public int Array() => Next(out _, out var n) == Kind.Array ? n : throw Bad();
    public ReadOnlySpan<byte> Bytes() => Next(out var b, out _) is Kind.Str or Kind.Bin ? b : throw Bad();
    public string Text() => Encoding.UTF8.GetString(Bytes());

    public void Skip()
    {
        for (long need = 1; need > 0; need--)
        {
            if (!Header(_b[_i..], out _, out var head, out var body, out var children) || head + body > _b.Length - _i) throw Bad();
            _i += head + (int)body;
            need += children;
        }
    }

    /// <summary>Eşlemedeki ad. Ad olarak eşleme kabul edilmez: iç içe adların tırnakları her katta ikiye katlanır, yüz baytlık ileti belleği doldururdu.</summary>
    public string Key(int depth = 0) => Peek() is Kind.Array or Kind.Map ? throw new BadPayloadException("a map key must be a plain value") : Value(depth);

    /// <summary>Değerin metni; dizi ve eşlemeler JSON olur.</summary>
    public string Value(int depth = 0)
    {
        var k = Next(out var b, out var n);
        switch (k)
        {
            case Kind.Nil: return "";
            case Kind.Bool: return b[0] == 0xc3 ? "true" : "false";
            case Kind.UInt or Kind.Int or Kind.Float: return Number(k, b);
            case Kind.Str or Kind.Bin: return Encoding.UTF8.GetString(b);
            case Kind.Ext: return Time(b) is { } t ? t.ToString("O") : Convert.ToHexStringLower(b.Length > 64 ? b[..64] : b);
        }

        if (depth >= MaxDepth) throw new BadPayloadException("nested too deeply");
        var sb = new StringBuilder().Append(k == Kind.Array ? '[' : '{');
        for (var i = 0; i < n; i++)
        {
            if (sb.Length > MaxText) { for (var left = (n - i) * (k == Kind.Map ? 2L : 1); left > 0; left--) Skip(); sb.Append('…'); break; }
            if (i > 0) sb.Append(',');
            if (k == Kind.Map) sb.Append(Quote(Key(depth + 1))).Append(':');
            var kind = Peek();
            var v = Value(depth + 1);
            // NaN ve sonsuz JSON'da sayı değildir
            sb.Append(kind == Kind.Nil ? "null" : kind is Kind.Array or Kind.Map or Kind.Bool or Kind.Int or Kind.UInt || kind == Kind.Float && char.IsAsciiDigit(v[^1]) ? v : Quote(v));
        }

        return sb.Append(k == Kind.Array ? ']' : '}').ToString();
    }

    private static string Quote(string s) => System.Text.Json.JsonSerializer.Serialize(s.Length > MaxText ? s[..MaxText] : s, Json.Relaxed);

    private static string Number(Kind k, ReadOnlySpan<byte> b)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (k == Kind.Float) return b.Length == 4 ? BinaryPrimitives.ReadSingleBigEndian(b).ToString(inv) : BinaryPrimitives.ReadDoubleBigEndian(b).ToString(inv);
        if (k == Kind.UInt) return (b.Length switch { 1 => b[0], 2 => BinaryPrimitives.ReadUInt16BigEndian(b), 4 => BinaryPrimitives.ReadUInt32BigEndian(b), _ => BinaryPrimitives.ReadUInt64BigEndian(b) }).ToString(inv);
        return (b.Length switch { 1 => (sbyte)b[0], 2 => BinaryPrimitives.ReadInt16BigEndian(b), 4 => BinaryPrimitives.ReadInt32BigEndian(b), _ => BinaryPrimitives.ReadInt64BigEndian(b) }).ToString(inv);
    }

    /// <summary>Kaydın zamanı: tam sayı saniye, ondalık sayı ya da nanosaniyeli EventTime.</summary>
    public DateTime? Time()
    {
        // Fluent Bit 2.1'den beri [zaman, {ek bilgi}] de gönderebilir
        if (Peek() == Kind.Array) { var n = Array(); DateTime? t = null; for (var i = 0; i < n; i++) if (i == 0 && Peek() != Kind.Array) t = Time(); else Skip(); return t; }
        var k = Next(out var b, out _);
        return k == Kind.Ext ? Time(b) : k is Kind.Int or Kind.UInt or Kind.Float && double.TryParse(Number(k, b), System.Globalization.CultureInfo.InvariantCulture, out var s) ? Fields.Time(s) : null;
    }

    private static DateTime? Time(ReadOnlySpan<byte> b) => b.Length == 8 && BinaryPrimitives.ReadUInt32BigEndian(b[4..]) is < 1_000_000_000 and var ns ? DateTime.UnixEpoch.AddSeconds(BinaryPrimitives.ReadUInt32BigEndian(b)).AddTicks(ns / 100) : null;

    private static BadPayloadException Bad() => new("invalid MessagePack");
}

/// <summary>Akıştaki bir değerin nerede bittiğini bulur. Kaldığı yerden sürer; büyük ileti parça parça gelirken baştan taranmaz.</summary>
internal struct MsgPackFrame
{
    private long _need, _at;

    /// <summary>Değer tamamlandıysa uzunluğu, yoksa sıfır.</summary>
    public long Find(ReadOnlySpan<byte> b)
    {
        if (_at == 0) _need = 1;
        while (_need > 0)
        {
            if (_at >= b.Length || !MsgPack.Header(b[(int)_at..], out _, out var head, out var body, out var children)) return 0;
            _at += head + body;
            _need += children - 1;
        }

        if (_at > b.Length) return 0;
        var n = _at;
        (_at, _need) = (0, 0);
        return n;
    }

    public readonly long AtLeast => _at;
}

/// <summary>Fluentd ve Fluent Bit'in "forward" iletileri: tek kayıt, kayıt dizisi, paketlenmiş ve sıkıştırılmış paket.</summary>
public static class ForwardParser
{
    /// <param name="chunk">Gönderen onay istiyorsa partinin kimliği, yoksa boş. İçerik bozuk çıksa bile doludur.</param>
    internal static List<LogEvent> Parse(ReadOnlySpan<byte> message, long max, DateTime now, ref string chunk, Room? room = null)
    {
        var r = new MsgPack(message);
        if (r.Array() < 2) throw new BadPayloadException("not a forward message");
        var tag = r.Text();
        var second = r.Peek();
        var packed = second is MsgPack.Kind.Str or MsgPack.Kind.Bin;
        var single = !packed && (second != MsgPack.Kind.Array || IsTime(r));

        // Seçenekler sonda durur ama paketi açmadan önce gerekir
        var o = r;
        o.Skip();
        if (single) o.Skip();
        var gzip = "";
        var signal = "";
        if (!o.End && o.Peek() == MsgPack.Kind.Map)
        {
            o.Next(out _, out var pairs);
            for (var i = 0; i < pairs; i++)
                switch (o.Key())
                {
                    case "chunk": chunk = o.Text(); break;
                    case "compressed": gzip = o.Value(); break;
                    case "fluent_signal": signal = o.Value(); break;
                    default: o.Skip(); break;
                }
        }

        if (chunk.Length > 1024) throw new BadPayloadException("chunk id is too long");
        // Fluent Bit aynı yoldan metrik (1) ve iz (2) de gönderebilir; bunlar log değildir
        if (signal is not ("" or "0")) throw new BadPayloadException("only logs are accepted here; send metrics and traces over OTLP");
        if (gzip is not ("" or "text" or "gzip")) throw new BadPayloadException($"compression '{gzip}' is not supported: use gzip");

        var list = new List<LogEvent>();
        if (single) { var time = r.Time(); list.Add(Record(ref r, tag, time ?? now)); return list; }
        if (!packed) { var count = r.Array(); for (var i = 0; i < count; i++) Entry(ref r, tag, now, list, room); return list; }
        var body = r.Bytes();
        var p = new MsgPack(gzip == "gzip" ? Inflate(body, max, room) : body);
        while (!p.End) Entry(ref p, tag, now, list, room);
        return list;
    }

    // [[zaman, {…}], {kayıt}] tek kaydın yeni biçimidir; ilk öğesi dizi ya da kayıt olan dizi ise kayıt listesidir
    private static bool IsTime(MsgPack r) => r.Array() == 2 && r.Peek() is MsgPack.Kind.Int or MsgPack.Kind.UInt or MsgPack.Kind.Float or MsgPack.Kind.Ext;

    private static void Entry(ref MsgPack r, string tag, DateTime now, List<LogEvent> to, Room? room)
    {
        var n = r.Array();
        if (n < 2) throw new BadPayloadException("an entry must be [time, record]");
        var time = r.Time();
        var e = Record(ref r, tag, time ?? now);
        room?.Event(e);
        to.Add(e);
        for (var i = 2; i < n; i++) r.Skip();
    }

    private static LogEvent Record(ref MsgPack r, string tag, DateTime time)
    {
        var f = new Fields(new() { Timestamp = time });
        Read(ref r, ref f, "", 0);
        // Etiket, servis adının son çaresidir; kayıtta aynı adlı alan varsa o kalır
        if (tag.Length > 0 && !f.E.Attributes.Any(a => a.Key == "tag")) f.E.Attributes.Add(new("tag", tag));
        return f.Done();
    }

    private static void Read(ref MsgPack r, ref Fields f, string prefix, int depth)
    {
        if (depth >= MsgPack.MaxDepth) throw new BadPayloadException("nested too deeply");
        if (r.Next(out _, out var pairs) != MsgPack.Kind.Map) throw new BadPayloadException("a record must be a map");
        for (var i = 0; i < pairs; i++)
        {
            var key = prefix + r.Key();
            if (r.Peek() == MsgPack.Kind.Map) Read(ref r, ref f, Fields.Prefix(key), depth + 1);
            else f.Put(key, r.Value());
        }
    }

    internal static byte[] Inflate(ReadOnlySpan<byte> gz, long max, Room? room = null)
    {
        try
        {
            using var z = new GZipStream(new MemoryStream(gz.ToArray()), CompressionMode.Decompress);
            using var to = new MemoryStream();
            var buf = new byte[65536];
            for (int n; (n = z.Read(buf)) > 0;) { if (to.Length + n > max) throw new BadPayloadException("too large when unpacked"); room?.Bytes(n); to.Write(buf, 0, n); }
            return to.ToArray();
        }
        catch (InvalidDataException) { throw new BadPayloadException("invalid gzip data"); }
    }
}
