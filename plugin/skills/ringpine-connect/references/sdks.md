# SDKs

Log calls never wait for the network. Lines wait in memory (10,000 at most) and are sent in the background. Read address and key from the environment or the project's settings; the examples use `URL` and `KEY` for them.

`env`, `version` and `commit` come from `RINGPINE_ENV`, `RINGPINE_VERSION` and `RINGPINE_COMMIT` unless set in code.

## .NET

```csharp
// Serilog: dotnet add package Ringpine.Serilog
Log.Logger = new LoggerConfiguration().WriteTo.Ringpine(URL, KEY, service: "checkout").CreateLogger();
// at the end of the program
Log.CloseAndFlush();

// ILogger: dotnet add package Ringpine.Extensions.Logging. Disposing the host sends the last lines.
builder.Logging.AddRingpine(URL, KEY, service: "checkout");
```

```xml
<!-- NLog: dotnet add package Ringpine.NLog. End with LogManager.Shutdown() -->
<extensions><add assembly="Ringpine.NLog" /></extensions>
<targets><target name="ringpine" type="Ringpine" url="URL" key="KEY" service="checkout" /></targets>
<rules><logger name="*" minlevel="Info" writeTo="ringpine" /></rules>
```

If Serilog already handles `ILogger`, add only the Serilog sink.

## Node.js

`npm install @milvasoft/ringpine-node`

```js
import { createLogger } from '@milvasoft/ringpine-node'
const log = createLogger({ url: URL, key: KEY, service: 'checkout' })
log.info('Order {OrderId} created', { OrderId: 4412 })
log.error('Payment failed', { OrderId: 4412 }, err)
await log.close()   // before process.exit()
```

- pino: `pino({ transport: { target: '@milvasoft/ringpine-node/pino', options: { url, key, service } } })`, also install `pino-abstract-transport`.
- winston: `new RingpineTransport({ url, key, service })` from `@milvasoft/ringpine-node/winston`, also install `winston-transport`.

## Browser

`npm install @milvasoft/ringpine-browser`

```js
import { init } from '@milvasoft/ringpine-browser'
const log = init({ url: URL, key: BROWSER_KEY, service: 'shop-web' })
```

Uncaught errors and unhandled rejections are recorded by themselves, at most 50 per page view (`captureErrors: false` turns this off). Use a sending key made only for the browser.

## Python

`pip install ringpine-client`

```python
import logging
from ringpine_client import RingpineHandler
logging.basicConfig(level=logging.INFO, handlers=[RingpineHandler(URL, KEY, service="checkout")])
logging.info("Order %s created", 4412)
logging.info("Order created", extra={"OrderId": 4412})
```

Works with Django, Flask, FastAPI and Celery, also after a fork. Where the framework sets up logging itself, add the handler there, not with `basicConfig`.

## Java 11 or newer

`com.milvasoft:ringpine-client:0.1.2`

```xml
<!-- logback.xml (Spring Boot) -->
<appender name="REMOTE" class="com.milvasoft.ringpine.LogServerAppender">
  <url>URL</url><key>KEY</key><service>checkout</service>
</appender>
<root level="INFO"><appender-ref ref="REMOTE" /></root>
```

```xml
<!-- log4j2.xml -->
<Configuration packages="com.milvasoft.ringpine">
  <Appenders><LogServer name="REMOTE" url="URL" key="KEY" service="checkout" /></Appenders>
  <Loggers><Root level="info"><AppenderRef ref="REMOTE" /></Root></Loggers>
</Configuration>
```

Both files can read the environment, for example `${RINGPINE_KEY}` in Logback and `${env:RINGPINE_KEY}` in Log4j2. MDC values become attributes.

## Go

`go get github.com/Milvasoft/ringpine/sdks/go`

```go
import ringpine "github.com/Milvasoft/ringpine/sdks/go"

h := ringpine.NewHandler(ringpine.Options{URL: url, Key: key, Service: "checkout"})
defer h.Close()
slog.SetDefault(slog.New(h))
slog.Error("payment failed", "err", err)
```

`os.Exit` and `log.Fatal` skip `defer`: call `h.Close()` before them.

## PHP

`composer require milvasoft/ringpine`

```php
$log->pushHandler(new Ringpine\Handler($url, $key, 'checkout'));   // a Monolog\Logger
$log->error('Payment failed', ['exception' => $e]);
```

Lines are sent after the response has gone to the visitor.

## Ruby

`gem install ringpine-client`

```ruby
require "ringpine_client"
log = RingpineClient::Logger.new(url, key, service: "checkout")
log.error("Payment failed", exception: e)
# Rails: config.logger = ActiveSupport::TaggedLogging.new(log)
```

## Rust

`cargo add ringpine-client tracing tracing-subscriber`

```rust
use tracing_subscriber::prelude::*;
let (layer, guard) = ringpine_client::layer(url, key, "checkout");
tracing_subscriber::registry().with(layer).init();
// keep `guard` until the program ends; dropping it sends what is left
```

## Any other language

`POST /ingest` with `X-Api-Key`: one JSON object per line, gzip allowed. Fields: `@t` time, `@l` level, `@m` message, `@mt` template, `@x` exception, `@tr` and `@sp` trace and span id, `service`, `env`, `version`, `commit`, `host`. Everything else becomes an attribute. Send a random `X-Batch-Id` and keep it when you retry the same batch, so that nothing is stored twice.
