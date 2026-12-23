using LogServer.Ingest;
using LogServer.Storage;
using LogServer.Trackers;

namespace LogServer.Alerts;

/// <summary>Nöbet, özet ve iş takip işlerini yürütür. Her birini aynı anda yalnızca kirasını alan sunucu yapar.</summary>
public sealed class NotifyWorker(MetaStore meta, Bootstrap boot, Duty duty, Reports reports, TrackerDesk trackers, Settings settings, ILogger<NotifyWorker> log) : BackgroundService
{
    private readonly MetaStore _meta = meta;
    private readonly Bootstrap _boot = boot;
    private readonly Duty _duty = duty;
    private readonly Reports _reports = reports;
    private readonly TrackerDesk _trackers = trackers;
    private readonly Settings _s = settings;
    private readonly ILogger<NotifyWorker> _log = log;
    private DateTime _swept;

    protected override Task ExecuteAsync(CancellationToken stop)
    {
        // Yavaş yanıt veren bir iş takip sunucusu nöbeti bekletmesin diye ayrı yürürler
        var tick = TimeSpan.FromSeconds(Math.Min(_s.AlertSeconds, 60));
        return Task.WhenAll(
            Loop("duty", tick, TimeSpan.FromMinutes(2), async keep =>
            {
                await _duty.Due(stop);
                await _duty.AfterSilence(stop);
                if (_swept < DateTime.UtcNow.AddHours(-6)) { _swept = DateTime.UtcNow; await _duty.Sweep(stop); }
            }, stop),
            Loop("reports", tick, TimeSpan.FromMinutes(4), async keep => await _reports.Run(keep, stop), stop),
            Loop("trackers", _trackers.Every, TimeSpan.FromMinutes(6), async keep => await _trackers.Poll(keep, stop), stop));
    }

    private async Task Loop(string name, TimeSpan every, TimeSpan hold, Func<Func<Task<bool>>, Task> work, CancellationToken stop)
    {
        try
        {
            while (!_meta.Ready) await Task.Delay(1000, stop);
            // Kira süresi aralıktan uzun olmalı ki iş sunucudan sunucuya atlamasın
            if (hold < every * 2) hold = every * 2;
            while (true)
            {
                await Task.Delay(every, stop);
                try
                {
                    if (name == "duty") await _duty.Local();
                    if (_boot.Works && _s.Queries && !_meta.Paused && await _meta.Lease(name, hold, stop)) await work(() => _meta.Lease(name, hold, stop));
                }
                // Beklenmeyen hata da burada kalır: dışarı çıkarsa sunucunun tamamı durur
                catch (Exception e) when (!stop.IsCancellationRequested) { _log.LogWarning("The {Job} job failed, will retry: {Error}", name, e.Message.Split('\n')[0]); }
            }
        }
        catch (OperationCanceledException) { }
    }
}
