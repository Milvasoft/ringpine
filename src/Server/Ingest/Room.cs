namespace LogServer.Ingest;

/// <summary>
/// İstek okunurken gerçekte tutulan bellek. Baştan ayrılan yer gövdenin boyuna göre bir tahmindir; sıkıştırılmış ya da çok küçük kayıtlardan oluşan gövde onu
/// kat kat aşabilir. Aştığı kadarı ortak sınırdan ayrıca ayrılır, yer yoksa istek "meşgul" olur.
/// </summary>
internal sealed class Room(Func<long, bool> reserve, Action<long> release, long given) : IDisposable
{
    /// <summary>Tek istekteki en çok kayıt.</summary>
    internal const int MaxEvents = 1_000_000;
    private const int Step = 256 << 10, PerEvent = 200, FreeAttributes = 128, PerAttribute = 500;
    private long _have = given, _held, _bytes, _cost;
    private int _events;

    /// <summary>Okunan ya da açılan bayt; metne dönünce iki katı yer tutar.</summary>
    public void Bytes(long n) { _bytes += n; Check(); }

    public void Event(LogEvent? e = null)
    {
        if (++_events > MaxEvents) throw new BadPayloadException($"more than {MaxEvents} entries in one request");
        _cost += PerEvent + (e is null ? 0 : Math.Max(0, e.Attributes.Count - FreeAttributes) * (long)PerAttribute);
        Check();
    }

    private void Check()
    {
        var need = Math.Max(_bytes * 2, _cost);
        if (need <= _have) return;
        var more = Math.Max(need - _have, Step);
        if (!reserve(more)) throw new QueueFullException("server is busy, retry later");
        _have += more; _held += more;
    }

    public void Dispose() { release(_held); _held = 0; }
}
