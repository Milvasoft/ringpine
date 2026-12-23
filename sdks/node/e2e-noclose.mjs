// A program that never calls close(): it must still end, with or without a server.
import { createLogger } from './index.js'
const log = createLogger({ url: process.argv[2], key: process.argv[3], service: 'e2e-noclose' })
for (let i = 0; i < 20; i++) log.info('Order {OrderId} created', { OrderId: i })
