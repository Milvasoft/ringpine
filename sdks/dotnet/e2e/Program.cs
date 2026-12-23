// Shared scenario (see sdks/e2e/run.mjs): N info lines, one warning, one error with an exception, then close.
using LogClient.NLogTarget;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

string url = args[1], key = args[2], service = args[3], run = args[4];
var n = int.Parse(args[5]);
Exception boom;
try { Shop.Fail(); return 1; } catch (InvalidOperationException e) { boom = e; }

switch (args[0])
{
    case "serilog":
        Log.Logger = new LoggerConfiguration().Enrich.WithProperty("Run", run).WriteTo.Ringpine(url, key, service: service, env: "e2e", version: "1.0.0").CreateLogger();
        for (var i = 0; i < n; i++) Log.Information("Order {OrderId} created", i);
        Log.Warning("Stock is low for {Sku}", "SKU-1");
        Log.Error(boom, "Payment failed for {OrderId}", 7);
        Log.CloseAndFlush();
        break;
    case "mel":
        using (var sp = new ServiceCollection().AddLogging(b => b.AddRingpine(url, key, service: service, env: "e2e", version: "1.0.0")).BuildServiceProvider())
        {
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Shop.Orders");
            using var scope = log.BeginScope(new Dictionary<string, object?> { ["Run"] = run });
            for (var i = 0; i < n; i++) log.LogInformation("Order {OrderId} created", i);
            log.LogWarning("Stock is low for {Sku}", "SKU-1");
            log.LogError(boom, "Payment failed for {OrderId}", 7);
        }
        break;
    case "nlog":
        var config = new NLog.Config.LoggingConfiguration();
        config.AddRuleForAllLevels(new ServerTarget { Name = "remote", Url = url, Key = key, Service = service, Env = "e2e", Version = "1.0.0" });
        NLog.LogManager.Configuration = config;
        var nlog = NLog.LogManager.GetLogger("Shop.Orders").WithProperty("Run", run);
        for (var i = 0; i < n; i++) nlog.Info("Order {OrderId} created", i);
        nlog.Warn("Stock is low for {Sku}", "SKU-1");
        nlog.Error(boom, "Payment failed for {OrderId}", 7);
        NLog.LogManager.Shutdown();
        break;
}

return 0;

static class Shop { public static void Fail() => throw new InvalidOperationException("card was refused"); }
