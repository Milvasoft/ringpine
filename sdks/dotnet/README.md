# Ringpine for .NET

```csharp
// Serilog: dotnet add package Ringpine.Serilog
Log.Logger = new LoggerConfiguration()
    .WriteTo.Ringpine("http://localhost:8080", "YOUR_KEY", service: "checkout")
    .CreateLogger();

// ILogger: dotnet add package Ringpine.Extensions.Logging
builder.Logging.AddRingpine("http://localhost:8080", "YOUR_KEY", service: "checkout");
```

```xml
<!-- NLog: dotnet add package Ringpine.NLog -->
<extensions><add assembly="Ringpine.NLog" /></extensions>
<targets><target name="remote" type="Ringpine" url="http://localhost:8080" key="YOUR_KEY" service="checkout" /></targets>
```

Log calls never wait for the network. Close the logger when the application ends (`Log.CloseAndFlush()`, disposing the host, `LogManager.Shutdown()`), so the last lines are sent.
