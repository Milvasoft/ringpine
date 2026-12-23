# Ringpine for Go

[Ringpine](https://github.com/Milvasoft/ringpine) is an open-source log server that shows what broke, not only the lines that mention it. Install with `go get github.com/Milvasoft/ringpine/sdks/go`.

```go
import ringpine "github.com/Milvasoft/ringpine/sdks/go"

h := ringpine.NewHandler(ringpine.Options{URL: "http://localhost:8080", Key: "YOUR_KEY", Service: "checkout"})
defer h.Close()
slog.SetDefault(slog.New(h))

slog.Info("order created", "OrderId", 4412)
slog.Error("payment failed", "err", err)
```

A handler for the standard `log/slog` package, without dependencies. `Close` sends the last lines. Closing waits at most 5 seconds; if lines are left after that, their number is written to standard error. For errors and above the source line is recorded too.
