using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace LogServer.Ingest;

/// <summary>
/// Kayıtları ClickHouse RowBinary biçimine yazar. Disk kuyruğu da bu biçimi saklar: iş bir kez yapılır,
/// kuyruktan veritabanına bayt taşınır ve maskelenmemiş veri diske hiç inmez.
/// </summary>
public static class RowWriter
{
    /// <summary>Kuyruk dosyasının adındaki biçim numarası. Eski sürümün kuyrukta bıraktığı dosyalar kendi sütunlarıyla yazılır.</summary>
    public const string Format = "2";
    private const string First = "id,ts,level,service,env,host,version,commit,pattern_id,template,message,trace_id,span_id,exception_type,exception,source_file,source_line,source_function,duration_ms,attrs";
    public static string Columns(string format) => format == Format ? First + ",project" : First;

    public static void Write(IBufferWriter<byte> w, LogEvent e, string template)
    {
        U64(w, e.Id);
        I64(w, (e.Timestamp - DateTime.UnixEpoch).Ticks * 100 + e.Nanos);
        Str(w, e.Level); Str(w, e.Service); Str(w, e.Env); Str(w, e.Host); Str(w, e.Version); Str(w, e.Commit);
        U64(w, e.PatternId);
        Str(w, template); Str(w, e.Message); Str(w, e.TraceId); Str(w, e.SpanId); Str(w, e.ExceptionType); Str(w, e.Exception); Str(w, e.SourceFile);
        var s = w.GetSpan(4); BinaryPrimitives.WriteUInt32LittleEndian(s, e.SourceLine); w.Advance(4);
        Str(w, e.SourceFunction);
        s = w.GetSpan(8); BinaryPrimitives.WriteDoubleLittleEndian(s, e.DurationMs); w.Advance(8);
        Len(w, e.Attributes.Count);
        foreach (var a in e.Attributes) { Str(w, a.Key); Str(w, a.Value); }
        Str(w, e.Project);
    }

    /// <summary>Sütun sırası SpanQueue.Columns ile aynıdır.</summary>
    public static void Write(IBufferWriter<byte> w, Span x, DateTime received)
    {
        var e = x.E;
        I64(w, (e.Timestamp - DateTime.UnixEpoch).Ticks * 100 + e.Nanos);
        Str(w, e.TraceId); Str(w, e.SpanId); Str(w, x.ParentId); Str(w, e.Message); Str(w, x.Kind); Str(w, e.Service); Str(w, e.Env); Str(w, e.Host); Str(w, e.Version);
        var s = w.GetSpan(8); BinaryPrimitives.WriteDoubleLittleEndian(s, x.DurationMs); w.Advance(8);
        Str(w, x.Status); Str(w, e.Exception);
        Len(w, e.Attributes.Count);
        foreach (var a in e.Attributes) { Str(w, a.Key); Str(w, a.Value); }
        Str(w, x.Events); Str(w, e.Project);
        I64(w, (received - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMillisecond);
    }

    private static void U64(IBufferWriter<byte> w, ulong v) { BinaryPrimitives.WriteUInt64LittleEndian(w.GetSpan(8), v); w.Advance(8); }
    private static void I64(IBufferWriter<byte> w, long v) { BinaryPrimitives.WriteInt64LittleEndian(w.GetSpan(8), v); w.Advance(8); }

    private static void Len(IBufferWriter<byte> w, int n)
    {
        var s = w.GetSpan(5);
        var i = 0;
        var v = (uint)n;
        while (v >= 0x80) { s[i++] = (byte)(v | 0x80); v >>= 7; }
        s[i++] = (byte)v;
        w.Advance(i);
    }

    private static void Str(IBufferWriter<byte> w, string v)
    {
        var n = Encoding.UTF8.GetByteCount(v);
        Len(w, n);
        if (n == 0) return;
        Encoding.UTF8.GetBytes(v, w.GetSpan(n));
        w.Advance(n);
    }
}
