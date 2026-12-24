using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace LogServer.Sentry;

/// <summary>Diskteki dosyayı belleğe almadan okutur: hata ayıklama dosyaları yüzlerce MB olabilir.</summary>
internal sealed unsafe class Mapped : MemoryManager<byte>
{
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _at;
    private readonly int _length;

    public Mapped(string path)
    {
        _length = checked((int)new FileInfo(path).Length);
        _file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        _view = _file.CreateViewAccessor(0, _length, MemoryMappedFileAccess.Read);
        byte* p = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        _at = p + _view.PointerOffset;
    }

    public override Memory<byte> Memory => CreateMemory(_length);
    public override Span<byte> GetSpan() => new(_at, _length);
    public override MemoryHandle Pin(int elementIndex = 0) => new(_at + elementIndex);
    public override void Unpin() { }
    protected override void Dispose(bool disposing) { _view.SafeMemoryMappedViewHandle.ReleasePointer(); _view.Dispose(); _file.Dispose(); }
}

/// <summary>Bir işlemci türü için derlenmiş dosya: kimliği, hata ayıklama bölümleri ve işlev adları.</summary>
internal sealed class ObjectFile
{
    public string Id = "", Arch = "", Kind = "";
    /// <summary>Dosyanın bellekte başladığı varsayılan adres. Çökme kaydındaki yerler bundan uzaklıktır.</summary>
    public ulong Base;
    public readonly Dictionary<string, ReadOnlyMemory<byte>> Sections = [];
    public readonly List<(ulong At, ulong Size, string Name)> Symbols = [];

    private static uint U4(ReadOnlySpan<byte> s, long at) => BinaryPrimitives.ReadUInt32LittleEndian(s[checked((int)at)..]);
    private static ushort U2(ReadOnlySpan<byte> s, long at) => BinaryPrimitives.ReadUInt16LittleEndian(s[checked((int)at)..]);
    private static ulong U8(ReadOnlySpan<byte> s, long at) => BinaryPrimitives.ReadUInt64LittleEndian(s[checked((int)at)..]);
    private static string Text(ReadOnlySpan<byte> s) => s.IndexOf((byte)0) is >= 0 and var n ? Encoding.UTF8.GetString(s[..n]) : Encoding.UTF8.GetString(s);
    private static ReadOnlyMemory<byte> Cut(ReadOnlyMemory<byte> f, ulong at, ulong size) => at <= (ulong)f.Length && size <= (ulong)f.Length - at ? f.Slice((int)at, (int)size) : throw new InvalidDataException("a section is outside of the file");

    /// <summary>Tanınmayan dosya için boş döner. Apple dosyası birden çok işlemci türünü içerebilir.</summary>
    public static List<ObjectFile> Read(ReadOnlyMemory<byte> file)
    {
        var s = file.Span;
        if (s.Length < 64) return [];
        try
        {
            var magic = BinaryPrimitives.ReadUInt32BigEndian(s);
            if (magic is 0xcafebabe or 0xcafebabf)
            {
                var wide = magic == 0xcafebabf;
                var n = BinaryPrimitives.ReadUInt32BigEndian(s[4..]);
                if (n > 20) return [];
                var all = new List<ObjectFile>();
                for (var i = 0; i < n; i++)
                {
                    var e = s[(8 + i * (wide ? 32 : 20))..];
                    var (at, size) = wide ? (BinaryPrimitives.ReadUInt64BigEndian(e[8..]), BinaryPrimitives.ReadUInt64BigEndian(e[16..])) : (BinaryPrimitives.ReadUInt32BigEndian(e[8..]), BinaryPrimitives.ReadUInt32BigEndian(e[12..]));
                    var part = Cut(file, at, size);
                    if (part.Length > 64 && U4(part.Span, 0) == 0xfeedfacf) all.Add(MachO(part));
                }

                return all;
            }

            if (magic == 0xcffaedfe) return [MachO(file)];
            if (magic == 0x7f454c46) return Elf(file) is { } x ? [x] : [];
            return [];
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or OverflowException or IndexOutOfRangeException) { throw new InvalidDataException("the file is cut short or damaged"); }
    }

    private static ObjectFile MachO(ReadOnlyMemory<byte> file)
    {
        var s = file.Span;
        var o = new ObjectFile { Kind = "macho", Arch = U4(s, 4) switch { 0x0100000c => "arm64", 0x01000007 => "x86_64", var c => $"cpu{c:x}" } };
        var code = new HashSet<int>();
        var (section, at) = (0, 32L);
        long table = 0, count = 0, names = 0;
        for (var i = U4(s, 16); i > 0; i--)
        {
            var (cmd, size) = (U4(s, at), U4(s, at + 4));
            if (size < 8) throw new InvalidDataException("invalid load command");
            if (cmd == 0x19)
            {
                if (Text(s.Slice((int)at + 8, 16)) == "__TEXT") o.Base = U8(s, at + 24);
                for (var (k, x) = (U4(s, at + 64), at + 72); k > 0; k--, x += 80)
                {
                    section++;
                    var name = Text(s.Slice((int)x, 16));
                    if (name == "__text") code.Add(section);
                    if (name.StartsWith("__debug_", StringComparison.Ordinal)) o.Sections[name[8..]] = Cut(file, U4(s, x + 48), U8(s, x + 40));
                }
            }
            else if (cmd == 2) (table, count, names) = (U4(s, at + 8), U4(s, at + 12), U4(s, at + 16));
            else if (cmd == 0x1b) o.Id = Convert.ToHexStringLower(s.Slice((int)at + 8, 16));
            at += size;
        }

        for (long i = 0, x = table; i < count; i++, x += 16)
        {
            var type = s[(int)x + 4];
            if ((type & 0xe0) != 0 || (type & 0x0e) != 0x0e || !code.Contains(s[(int)x + 5])) continue;
            var name = Text(s[(int)(names + U4(s, x))..]);
            if (name.Length > 1) o.Symbols.Add((U8(s, x + 8), 0, name[0] == '_' ? name[1..] : name));
        }

        return o;
    }

    private static ObjectFile? Elf(ReadOnlyMemory<byte> file)
    {
        var s = file.Span;
        var wide = s[4] == 2;
        if (s[5] != 1) return null;
        var o = new ObjectFile { Kind = "elf", Arch = U2(s, 18) switch { 183 => "arm64", 62 => "x86_64", 40 => "arm", 3 => "x86", var m => $"cpu{m}" }, Base = ulong.MaxValue };
        ulong W(ReadOnlySpan<byte> b, long x) => wide ? U8(b, x) : U4(b, x);
        for (var (i, x, step) = ((int)U2(s, wide ? 56 : 44), (long)W(s, wide ? 32 : 28), U2(s, wide ? 54 : 42)); i > 0; i--, x += step)
            if (U4(s, x) == 1) o.Base = Math.Min(o.Base, W(s, x + (wide ? 16 : 8)));
        if (o.Base == ulong.MaxValue) o.Base = 0;

        var (start, size, count) = ((long)W(s, wide ? 40 : 32), U2(s, wide ? 58 : 46), U2(s, wide ? 60 : 48));
        (uint Name, uint Type, ulong Flags, ulong At, ulong Size, int Link) Head(int i)
        {
            var b = file.Span[(int)(start + i * size)..];
            return wide ? (U4(b, 0), U4(b, 4), U8(b, 8), U8(b, 24), U8(b, 32), (int)U4(b, 40)) : (U4(b, 0), U4(b, 4), U4(b, 8), U4(b, 16), U4(b, 20), (int)U4(b, 24));
        }

        var strings = Head(U2(s, wide ? 62 : 50));
        for (var i = 0; i < count; i++)
        {
            var h = Head(i);
            if (h.Type is 0 or 8) continue; // 8: içeriği bu dosyada olmayan bölüm
            var name = Text(s[(int)(strings.At + h.Name)..]);
            var data = Cut(file, h.At, h.Size);
            if (name.StartsWith(".debug_", StringComparison.Ordinal)) { if (Open(data, h.Flags, wide) is { } d) o.Sections[name[7..]] = d; }
            else if (h.Type == 7 && o.Id.Length == 0) o.Id = BuildId(data.Span);
            else if (h.Type is 2 or 11)
            {
                var l = Head(h.Link);
                var names = Cut(file, l.At, l.Size).Span;
                var b = data.Span;
                for (var x = 0; x + (wide ? 24 : 16) <= b.Length; x += wide ? 24 : 16)
                {
                    var (info, section) = (b[x + (wide ? 4 : 12)], U2(b, x + (wide ? 6 : 14)));
                    if ((info & 15) != 2 || section == 0) continue;
                    var at = W(b, x + (wide ? 8 : 4));
                    o.Symbols.Add((o.Arch == "arm" ? at & ~1UL : at, W(b, x + (wide ? 16 : 8)), Text(names[(int)U4(b, x)..])));
                }
            }
        }

        return o;
    }

    private static ReadOnlyMemory<byte>? Open(ReadOnlyMemory<byte> data, ulong flags, bool wide)
    {
        if ((flags & 0x800) == 0) return data;
        var s = data.Span;
        if (U4(s, 0) != 1) return null; // zstd ile sıkıştırılmış bölüm okunmaz; işlev adları yine bulunur
        var size = wide ? U8(s, 8) : U4(s, 4);
        if (size > 1UL << 30) throw new InvalidDataException("a compressed section is too large");
        var to = new byte[size];
        using var z = new ZLibStream(new MemoryStream(data[(wide ? 24 : 12)..].ToArray()), CompressionMode.Decompress);
        z.ReadExactly(to);
        return to;
    }

    /// <summary>Kimliğin ilk üç alanı ters yazılır; istemciler de öyle bildirir.</summary>
    private static string BuildId(ReadOnlySpan<byte> s)
    {
        for (var at = 0; at + 12 <= s.Length;)
        {
            int name = (int)U4(s, at), size = (int)U4(s, at + 4);
            var data = at + 12 + (name + 3 & ~3);
            if (U4(s, at + 8) == 3 && name == 4 && s.Slice(at + 12, 3).SequenceEqual("GNU"u8) && size > 0)
            {
                var id = new byte[16];
                s.Slice(data, Math.Min(size, 16)).CopyTo(id);
                return new Guid(id).ToString("N");
            }

            at = data + (size + 3 & ~3);
        }

        return "";
    }
}
