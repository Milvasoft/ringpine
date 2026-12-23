# Ringpine for Go

```go
h := ringpine.NewHandler(ringpine.Options{URL: "http://localhost:8080", Key: "YOUR_KEY", Service: "checkout"})
defer h.Close()
slog.SetDefault(slog.New(h))

slog.Info("order created", "OrderId", 4412)
slog.Error("payment failed", "err", err)
```

A handler for the standard `log/slog` package, without dependencies. `Close` sends the last lines. For errors and above the source line is recorded too.
