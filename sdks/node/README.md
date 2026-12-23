# Ringpine for Node.js

[Ringpine](https://github.com/Milvasoft/ringpine) is an open-source log server that shows what broke, not only the lines that mention it. Install with `npm install @milvasoft/ringpine-node`.

```js
import { createLogger } from '@milvasoft/ringpine-node'
const log = createLogger({ url: 'http://localhost:8080', key: 'YOUR_KEY', service: 'checkout' })
log.info('Order {OrderId} created', { OrderId: 4412 })
log.error('Payment failed', { OrderId: 4412 }, err)
await log.close()
```

pino: `pino({ transport: { target: '@milvasoft/ringpine-node/pino', options: { url, key, service } } })` (also install `pino-abstract-transport`)

winston: `new RingpineTransport({ url, key, service })` from `@milvasoft/ringpine-node/winston` (also install `winston-transport`)

Log calls never wait for the network. When the process ends by itself, waiting lines are sent first. Before `process.exit()` call `await log.close()`. Closing waits at most 5 seconds; if lines are left after that, their number is written to standard error.
