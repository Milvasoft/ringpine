using System.Buffers.Binary;
using System.Text;

namespace LogServer.Sentry;

/// <summary>
/// Derleyicinin hata ayıklama kaydı (DWARF 2-5): makine kodundaki her yerin işlevi, dosyası ve satırı. İç içe gömülmüş işlevler de ayrı ayrı çıkar.
/// Sonuç adrese göre sıralı bir listedir; her satır bir sonrakine kadar geçerlidir.
/// </summary>
internal sealed class Dwarf
{
    /// <summary>Bir yerin en içteki işlevi; Parent onu çağıran yerdir. -1: yok.</summary>
    internal readonly record struct Node(int Parent, uint Function, int File, int Line);

    // İşlev, sınıf ve ad alanı tanımları: adlar yalnızca gereken yerler için sonradan birleştirilir
    private struct Decl { public uint At, Link; public int Parent; public byte Tag, Where; public bool Dots; public uint Name; }
    private readonly record struct Row(ulong At, int File, int Line, bool End);
    private readonly record struct Scope(int Parent, uint Die, int File, int Line, int Depth);
    private readonly record struct Range(ulong Low, ulong High, int Scope, int Depth);

    private readonly ReadOnlyMemory<byte> _info, _abbrev, _line, _str, _lineStr, _strOffsets, _addr, _ranges, _rngLists;
    private readonly List<Decl> _decls = [];
    private readonly Dictionary<string, int> _fileIds = [];
    private readonly Dictionary<Node, int> _nodeIds = [];
    private readonly Dictionary<uint, Dictionary<ulong, Abbrev>> _abbrevs = [];
    public readonly List<string> Files = [];
    public readonly List<Node> Nodes = [];
    public readonly List<(ulong At, int Node)> Places = [];

    private sealed record Abbrev(uint Tag, bool Children, (uint Name, uint Form, long Const)[] Attributes);
    private enum As : byte { None, Number, Address, Index, Ref, Str, LineStr, StrIndex, Inline, List }
    private readonly record struct Value(As Kind, ulong N);
    private struct Unit { public int Version, AddressSize; public uint Start; public ulong StrBase, AddrBase, ListBase, Low; public bool Swift; public string Dir; }

    private Dwarf(ObjectFile o)
    {
        ReadOnlyMemory<byte> S(string a, string? b = null) => o.Sections.TryGetValue(a, out var v) || b is not null && o.Sections.TryGetValue(b, out v) ? v : default;
        // Apple bölüm adını 16 harfte keser
        (_info, _abbrev, _line, _str, _lineStr, _strOffsets, _addr, _ranges, _rngLists) = (S("info"), S("abbrev"), S("line"), S("str"), S("line_str"), S("str_offsets", "str_offs"), S("addr"), S("ranges"), S("rnglists"));
    }

    public static Dwarf Read(ObjectFile o, CancellationToken ct)
    {
        var d = new Dwarf(o);
        try { d.Units(ct); }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException) { throw new InvalidDataException("the debug information is damaged"); }
        d._abbrevs.Clear();
        return d;
    }

    // ---- Okuyucu

    private ref struct R(ReadOnlySpan<byte> s, int at)
    {
        private readonly ReadOnlySpan<byte> _s = s;
        public int At = at;
        public byte U1() => _s[At++];
        public ushort U2() { var v = BinaryPrimitives.ReadUInt16LittleEndian(_s[At..]); At += 2; return v; }
        public uint U3() { var v = (uint)(_s[At] | _s[At + 1] << 8 | _s[At + 2] << 16); At += 3; return v; }
        public uint U4() { var v = BinaryPrimitives.ReadUInt32LittleEndian(_s[At..]); At += 4; return v; }
        public ulong U8() { var v = BinaryPrimitives.ReadUInt64LittleEndian(_s[At..]); At += 8; return v; }
        public ulong Address(int size) => size == 8 ? U8() : U4();
        public ulong Leb() { ulong v = 0; for (var shift = 0; ; shift += 7) { var b = _s[At++]; if (shift < 64) v |= (ulong)(b & 0x7f) << shift; if (b < 0x80) return v; } }
        public long Signed() { long v = 0; for (var shift = 0; ;) { var b = _s[At++]; if (shift < 64) v |= (long)(b & 0x7f) << shift; shift += 7; if (b < 0x80) return shift < 64 && (b & 0x40) != 0 ? v | -1L << shift : v; } }
        public void Skip(ulong n) => At = checked((int)((ulong)At + n)) is var x && x <= _s.Length ? x : throw new InvalidDataException("the debug information is cut short");
        public void Text() => At += _s[At..].IndexOf((byte)0) is >= 0 and var n ? n + 1 : throw new InvalidDataException("the debug information is cut short");
    }

    private static string Text(ReadOnlyMemory<byte> from, ulong at)
    {
        if (at >= (ulong)from.Length) return "";
        var s = from.Span[(int)at..];
        return Encoding.UTF8.GetString(s[..(s.IndexOf((byte)0) is >= 0 and var n ? n : s.Length)]);
    }

    private Dictionary<ulong, Abbrev> Abbrevs(uint at)
    {
        if (_abbrevs.TryGetValue(at, out var d)) return d;
        if (_abbrevs.Count > 64) _abbrevs.Clear();
        _abbrevs[at] = d = [];
        var r = new R(_abbrev.Span, (int)at);
        while (r.Leb() is > 0 and var code)
        {
            var tag = (uint)r.Leb();
            var children = r.U1() != 0;
            var list = new List<(uint, uint, long)>();
            while (true)
            {
                var (name, form) = ((uint)r.Leb(), (uint)r.Leb());
                var constant = form == 0x21 ? r.Signed() : 0;
                if (name == 0 && form == 0) break;
                list.Add((name, form, constant));
            }

            d[code] = new(tag, children, [.. list]);
        }

        return d;
    }

    private static Value Form(ref R r, uint form, long constant, in Unit u)
    {
        switch (form)
        {
            case 0x01: return new(As.Address, r.Address(u.AddressSize));
            case 0x03: r.Skip(r.U2()); return default;
            case 0x04: r.Skip(r.U4()); return default;
            case 0x09 or 0x18: r.Skip(r.Leb()); return default;
            case 0x0a: r.Skip(r.U1()); return default;
            case 0x0b or 0x0c: return new(As.Number, r.U1());
            case 0x05: return new(As.Number, r.U2());
            case 0x06: return new(As.Number, r.U4());
            case 0x17: return new(As.Number, r.U4());
            case 0x07 or 0x20 or 0x24: return new(As.Number, r.U8());
            case 0x1e: r.Skip(16); return default;
            case 0x08: var at = r.At; r.Text(); return new(As.Inline, (ulong)at);
            case 0x0d: return new(As.Number, (ulong)r.Signed());
            case 0x0f or 0x22: return new(As.Number, r.Leb());
            case 0x0e: return new(As.Str, r.U4());
            case 0x1f: return new(As.LineStr, r.U4());
            case 0x10: return new(As.Ref, u.Version <= 2 ? r.Address(u.AddressSize) : r.U4());
            case 0x11: return new(As.Ref, u.Start + r.U1());
            case 0x12: return new(As.Ref, u.Start + (ulong)r.U2());
            case 0x13: return new(As.Ref, u.Start + (ulong)r.U4());
            case 0x14: return new(As.Ref, u.Start + r.U8());
            case 0x15: return new(As.Ref, u.Start + r.Leb());
            case 0x16: return Form(ref r, (uint)r.Leb(), 0, u);
            case 0x19: return new(As.Number, 1);
            case 0x21: return new(As.Number, (ulong)constant);
            case 0x1a: return new(As.StrIndex, r.Leb());
            case 0x25: return new(As.StrIndex, r.U1());
            case 0x26: return new(As.StrIndex, r.U2());
            case 0x27: return new(As.StrIndex, r.U3());
            case 0x28: return new(As.StrIndex, r.U4());
            case 0x1b: return new(As.Index, r.Leb());
            case 0x29: return new(As.Index, r.U1());
            case 0x2a: return new(As.Index, r.U2());
            case 0x2b: return new(As.Index, r.U3());
            case 0x2c: return new(As.Index, r.U4());
            case 0x23: return new(As.List, r.Leb());
            case 0x1c or 0x1d: r.U4(); return default;
            default: throw new InvalidDataException($"unknown debug form 0x{form:x}");
        }
    }

    // ---- Derleme birimleri

    private void Units(CancellationToken ct)
    {
        for (var at = 0; at + 11 < _info.Length;)
        {
            ct.ThrowIfCancellationRequested();
            var r = new R(_info.Span, at);
            var length = r.U4();
            if (length >= 0xfffffff0) throw new InvalidDataException("64-bit debug information is not supported");
            var next = checked(r.At + (int)length);
            var u = new Unit { Start = (uint)at, Version = r.U2() };
            var type = 1;
            uint abbrev;
            if (u.Version == 5) { type = r.U1(); u.AddressSize = r.U1(); abbrev = r.U4(); if (type is 4 or 5) r.Skip(8); if (type is 2 or 6) r.Skip(12); }
            else { abbrev = r.U4(); u.AddressSize = r.U1(); }
            if (u.Version is >= 2 and <= 5 && type is 1 or 3 && length > 0) One(ref r, next, Abbrevs(abbrev), u);
            at = next;
        }
    }

    private void One(ref R r, int end, Dictionary<ulong, Abbrev> abbrevs, Unit u)
    {
        var scopes = new List<Scope>();
        var ranges = new List<Range>();
        var parents = new Stack<(int Decl, int Scope)>();
        var (decl, scope) = (-1, -1);
        ulong? lines = null;
        var first = true;
        while (r.At < end)
        {
            var at = (uint)r.At;
            var code = r.Leb();
            if (code == 0) { if (parents.Count == 0) break; (decl, scope) = parents.Pop(); continue; }
            if (!abbrevs.TryGetValue(code, out var a)) throw new InvalidDataException("the debug information is damaged");
            Value name = default, linkage = default, low = default, high = default, list = default, link = default, dir = default;
            ulong callFile = 0, callLine = 0;
            foreach (var (n, form, constant) in a.Attributes)
            {
                var v = Form(ref r, form, constant, u);
                switch (n)
                {
                    case 0x03: name = v; break;
                    case 0x6e or 0x2007: linkage = v; break;
                    case 0x11: low = v; break;
                    case 0x12: high = v; break;
                    case 0x55: list = v; break;
                    case 0x31 or 0x47: link = v; break;
                    case 0x58: callFile = v.N; break;
                    case 0x59: callLine = v.N; break;
                    case 0x10 when first: lines = v.N; break;
                    case 0x13 when first: u.Swift = v.N == 0x1e; break;
                    case 0x1b when first: dir = v; break;
                    case 0x72 when first: u.StrBase = v.N; break;
                    case 0x73 when first: u.AddrBase = v.N; break;
                    case 0x74 when first: u.ListBase = v.N; break;
                }
            }

            if (first)
            {
                if (u.Version == 5) { if (u.StrBase == 0) u.StrBase = 8; if (u.AddrBase == 0) u.AddrBase = 8; if (u.ListBase == 0) u.ListBase = 12; }
                u.Low = Address(low, u) ?? 0;
                u.Dir = Plain(Locate(dir, u));
                first = false;
                if (a.Children) parents.Push((-1, -1)); else break;
                continue;
            }

            var (inDecl, inScope) = (decl, scope);
            // İşlev, ad alanı, sınıf, yapı, sıralama, arayüz
            if (a.Tag is 0x2e or 0x39 or 0x02 or 0x13 or 0x04 or 0x38)
            {
                var n = Locate(name.Kind == As.None ? linkage : name, u);
                inDecl = _decls.Count;
                _decls.Add(new() { At = at, Link = link.Kind == As.Ref ? (uint)link.N : 0, Parent = decl, Tag = (byte)a.Tag, Where = (byte)n.Kind, Name = (uint)n.N, Dots = u.Swift });
            }

            if (a.Tag is 0x2e or 0x1d)
            {
                var nested = a.Tag == 0x1d;
                var depth = nested && scope >= 0 ? scopes[scope].Depth + 1 : 0;
                var before = ranges.Count;
                if (!nested || scope >= 0) Add(ranges, low, high, list, u, scopes.Count, depth);
                if (ranges.Count > before)
                {
                    inScope = scopes.Count;
                    scopes.Add(new(nested ? scope : -1, nested && link.Kind == As.Ref ? (uint)link.N : at, (int)Math.Min(callFile, int.MaxValue), (int)Math.Min(callLine, int.MaxValue), depth));
                }
                else if (!nested) inScope = -1;
            }

            if (a.Children) { parents.Push((decl, scope)); (decl, scope) = (inDecl, inScope); }
        }

        if (ranges.Count > 0) Sweep(scopes, ranges, lines is { } l && l < (ulong)_line.Length ? Lines((int)l, u) : ([], []), u);
    }

    private Value Locate(Value v, in Unit u)
    {
        if (v.Kind != As.StrIndex) return v.Kind is As.Str or As.LineStr or As.Inline ? v : default;
        var at = u.StrBase + v.N * 4;
        return at + 4 <= (ulong)_strOffsets.Length ? new(As.Str, BinaryPrimitives.ReadUInt32LittleEndian(_strOffsets.Span[(int)at..])) : default;
    }

    private ulong? Address(Value v, in Unit u) => v.Kind switch
    {
        As.Address => v.N,
        As.Index when u.AddrBase + (v.N + 1) * (ulong)u.AddressSize <= (ulong)_addr.Length => new R(_addr.Span, (int)(u.AddrBase + v.N * (ulong)u.AddressSize)).Address(u.AddressSize),
        _ => null,
    };

    private void Add(List<Range> to, Value low, Value high, Value list, in Unit u, int scope, int depth)
    {
        var none = u.AddressSize == 8 ? ulong.MaxValue : uint.MaxValue;
        // Bağlayıcının attığı işlevlerin adresi 0 ya da en büyük sayıdır
        void Put(ulong a, ulong b) { if (a > 0 && a < none - 1 && b > a) to.Add(new(a, b, scope, depth)); }
        if (Address(low, u) is { } start && high.Kind != As.None) { Put(start, high.Kind is As.Address or As.Index ? Address(high, u) ?? 0 : start + high.N); return; }
        if (list.Kind == As.None) return;
        var from = u.Low;
        if (u.Version < 5)
        {
            var r = new R(_ranges.Span, checked((int)list.N));
            while (true)
            {
                var (a, b) = (r.Address(u.AddressSize), r.Address(u.AddressSize));
                if (a == 0 && b == 0) return;
                if (a == none) from = b; else Put(from + a, from + b);
            }
        }

        var at = list.N;
        if (list.Kind == As.List) at = u.ListBase + BinaryPrimitives.ReadUInt32LittleEndian(_rngLists.Span[checked((int)(u.ListBase + list.N * 4))..]);
        var x = new R(_rngLists.Span, checked((int)at));
        while (true)
        {
            ulong Of(ulong i, in Unit u) => Address(new(As.Index, i), u) ?? 0;
            switch (x.U1())
            {
                case 0: return;
                case 1: from = Of(x.Leb(), u); break;
                case 2: { var a = Of(x.Leb(), u); Put(a, Of(x.Leb(), u)); break; }
                case 3: { var a = Of(x.Leb(), u); Put(a, a + x.Leb()); break; }
                case 4: { var a = x.Leb(); var b = x.Leb(); if (from > 0 || u.Low > 0) Put(from + a, from + b); break; }
                case 5: from = x.Address(u.AddressSize); break;
                case 6: { var a = x.Address(u.AddressSize); Put(a, x.Address(u.AddressSize)); break; }
                case 7: { var a = x.Address(u.AddressSize); Put(a, a + x.Leb()); break; }
                default: throw new InvalidDataException("unknown range entry");
            }
        }
    }

    // ---- Satır tablosu

    private (List<Row> Rows, int[] Files) Lines(int start, in Unit u)
    {
        var s = _line.Span;
        var r = new R(s, start);
        var length = r.U4();
        if (length >= 0xfffffff0) throw new InvalidDataException("64-bit debug information is not supported");
        var end = checked(r.At + (int)length);
        var version = r.U2();
        var size = u.AddressSize;
        if (version >= 5) { size = r.U1(); r.U1(); }
        var program = (int)r.U4();
        program += r.At;
        var step = r.U1();
        if (version >= 4) r.U1();
        r.U1();
        var (lineBase, lineRange, opBase) = ((sbyte)r.U1(), r.U1(), r.U1());
        var args = new byte[Math.Max((int)opBase, 1)];
        for (var i = 1; i < opBase; i++) args[i] = r.U1();
        var dirs = new List<string>();
        var files = new List<int>();
        if (version >= 5)
        {
            foreach (var (path, _) in Entries(ref r, u)) dirs.Add(path);
            foreach (var (path, dir) in Entries(ref r, u)) files.Add(FileId(path, dir < dirs.Count ? dirs[dir] : "", dirs.Count > 0 ? dirs[0] : ""));
        }
        else
        {
            dirs.Add("");
            files.Add(-1);
            while (s[r.At] != 0) { var at = r.At; r.Text(); dirs.Add(Text(_line, (ulong)at)); }
            r.U1();
            while (s[r.At] != 0) { var at = r.At; r.Text(); var dir = (int)r.Leb(); r.Leb(); r.Leb(); files.Add(FileId(Text(_line, (ulong)at), dir < dirs.Count ? dirs[dir] : "", u.Dir)); }
        }

        r.At = program;
        var rows = new List<Row>();
        var (address, file, line, from) = (0UL, 1, 1, 0);
        void Put(bool last) => rows.Add(new(address, file, line, last));
        void Reset() => (address, file, line, from) = (0, 1, 1, rows.Count);
        while (r.At < end)
        {
            var op = r.U1();
            if (op >= opBase)
            {
                var x = op - opBase;
                address += (ulong)(x / lineRange) * step;
                line += lineBase + x % lineRange;
                Put(false);
                continue;
            }

            switch (op)
            {
                case 0:
                    var n = (int)r.Leb();
                    var next = r.At + n;
                    var sub = n > 0 ? r.U1() : (byte)0;
                    if (sub == 1)
                    {
                        Put(true);
                        if (rows[from].At == 0) rows.RemoveRange(from, rows.Count - from); // bağlayıcının attığı kod
                        Reset();
                    }
                    else if (sub == 2) address = r.Address(n - 1 == 8 ? 8 : size);
                    r.At = next;
                    break;
                case 1: Put(false); break;
                case 2: address += r.Leb() * step; break;
                case 3: line = unchecked(line + (int)r.Signed()); break;
                case 4: file = (int)Math.Min(r.Leb(), int.MaxValue); break;
                case 8: address += (ulong)((255 - opBase) / lineRange) * step; break;
                case 9: address += r.U2(); break;
                default: for (var i = 0; i < args[op]; i++) r.Leb(); break;
            }
        }

        // Diziler adrese göre sıralanır; bir dizinin içi zaten sıralıdır. Aynı yerde son yazılan satır geçerlidir
        return ([.. rows.Select((x, i) => (x, i)).OrderBy(x => x.x.At).ThenBy(x => x.x.End ? 0 : 1).ThenBy(x => x.i).Select(x => x.x)], [.. files]);
    }

    private List<(string Path, int Dir)> Entries(ref R r, in Unit u)
    {
        var format = new (ulong Kind, uint Form)[r.U1()];
        for (var i = 0; i < format.Length; i++) format[i] = (r.Leb(), (uint)r.Leb());
        var list = new List<(string, int)>();
        for (var n = r.Leb(); n > 0; n--)
        {
            var (path, dir) = ("", 0);
            foreach (var (kind, form) in format)
            {
                var v = Form(ref r, form, 0, u);
                if (kind == 1) path = Name(v, u);
                else if (kind == 2) dir = (int)v.N;
            }

            list.Add((path, dir));
        }

        return list;
    }

    private string Name(Value v, in Unit u) => Locate(v, u) is var x && x.Kind == As.Inline ? Text(_line, x.N) : Text(x.Kind == As.LineStr ? _lineStr : _str, x.N);

    private int FileId(string path, string dir, string root)
    {
        static bool Full(string p) => p.StartsWith('/') || p.Length > 2 && p[1] == ':';
        if (path.Length > 0 && !Full(path) && dir.Length > 0) path = $"{dir}/{path}";
        if (path.Length > 0 && !Full(path) && root.Length > 0 && root != dir) path = $"{root}/{path}";
        if (_fileIds.TryGetValue(path, out var id)) return id;
        _fileIds[path] = id = Files.Count;
        Files.Add(path);
        return id;
    }

    // ---- Birleştirme

    private int NodeId(Node n)
    {
        if (_nodeIds.TryGetValue(n, out var id)) return id;
        _nodeIds[n] = id = Nodes.Count;
        Nodes.Add(n);
        return id;
    }

    private void Sweep(List<Scope> scopes, List<Range> ranges, (List<Row> Rows, int[] Files) lines, in Unit u)
    {
        int File(int i) => i >= 0 && i < lines.Files.Length ? lines.Files[i] : -1;
        int Of(int scope, int file, int line) { var s = scopes[scope]; return NodeId(new(s.Parent < 0 ? -1 : Of(s.Parent, File(s.File), s.Line), s.Die, file, line)); }
        ranges.Sort((a, b) => a.Low != b.Low ? a.Low.CompareTo(b.Low) : a.Depth.CompareTo(b.Depth));
        var points = new List<ulong>(ranges.Count * 2 + lines.Rows.Count);
        foreach (var x in ranges) { points.Add(x.Low); points.Add(x.High); }
        foreach (var x in lines.Rows) points.Add(x.At);
        points.Sort();
        var open = new List<Range>();
        var (next, row, last, seen) = (0, -1, -2, ulong.MaxValue);
        foreach (var at in points)
        {
            if (at == seen) continue;
            seen = at;
            open.RemoveAll(x => x.High <= at);
            while (next < ranges.Count && ranges[next].Low <= at) open.Add(ranges[next++]);
            while (row + 1 < lines.Rows.Count && lines.Rows[row + 1].At <= at) row++;
            var node = -1;
            if (open.Count > 0)
            {
                var top = open[0];
                foreach (var x in open) if (x.Depth >= top.Depth) top = x;
                var l = row >= 0 && !lines.Rows[row].End ? lines.Rows[row] : default;
                node = Of(top.Scope, l.At > 0 ? File(l.File) : -1, l.Line);
            }

            if (node != last) Places.Add((at, last = node));
        }
    }

    /// <summary>İşlevin sınıfıyla birlikte adı. Ad çoğu zaman başka bir kayıttadır; bağlantılar izlenir.</summary>
    public string NameOf(uint die)
    {
        for (var hop = 0; hop < 8; hop++)
        {
            int lo = 0, hi = _decls.Count - 1;
            while (lo < hi) { var mid = (lo + hi + 1) / 2; if (_decls[mid].At <= die) lo = mid; else hi = mid - 1; }
            if (_decls.Count == 0 || _decls[lo].At != die) return "";
            var d = _decls[lo];
            if (d.Where == 0) { if (d.Link == 0) return ""; die = d.Link; continue; }
            var name = Plain(d);
            if (name.StartsWith("-[", StringComparison.Ordinal) || name.StartsWith("+[", StringComparison.Ordinal) || name.StartsWith("_Z", StringComparison.Ordinal) || name.StartsWith('$')) return name;
            // Tanım sınıfın içinde, gövde dışında durabilir
            var parent = d.Parent;
            for (var link = d.Link; parent < 0 && link != 0;)
            {
                var i = _decls.BinarySearch(new() { At = link }, ByPlace);
                if (i < 0) break;
                (parent, link) = (_decls[i].Parent, _decls[i].Link);
            }

            for (var depth = 0; parent >= 0 && depth < 12; depth++, parent = _decls[parent].Parent)
                if (_decls[parent].Tag != 0x2e && Plain(_decls[parent]) is { Length: > 0 } p) name = $"{p}{(d.Dots ? "." : "::")}{name}";
            return name.Length > 400 ? name[..400] + "…" : name;
        }

        return "";
    }

    private static readonly Comparer<Decl> ByPlace = Comparer<Decl>.Create((a, b) => a.At.CompareTo(b.At));
    private string Plain(in Decl d) => Plain(new Value((As)d.Where, d.Name));
    private string Plain(Value v) => v.Kind switch { As.Str => Text(_str, v.N), As.LineStr => Text(_lineStr, v.N), As.Inline => Text(_info, v.N), _ => "" };
}
