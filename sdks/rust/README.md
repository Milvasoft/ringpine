# Ringpine for Rust

[Ringpine](https://github.com/Milvasoft/ringpine) is an open-source log server that shows what broke, not only the lines that mention it. Install with `cargo add ringpine-client tracing tracing-subscriber`.

```rust
use tracing_subscriber::prelude::*;

let (layer, guard) = ringpine_client::layer("http://localhost:8080", "YOUR_KEY", "checkout");
tracing_subscriber::registry().with(layer).init();

tracing::info!(order_id = 4412, "order created");
drop(guard); // sends what is left
```

A layer for `tracing`. Fields of the surrounding spans are added to every event. Keep `guard` until the program ends. `Options` sets the environment, version, commit and lowest level.
