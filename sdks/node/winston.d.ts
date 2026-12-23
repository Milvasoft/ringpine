import Transport, { TransportStreamOptions } from 'winston-transport'
import { Options } from './index.js'
export class RingpineTransport extends Transport { constructor(options: Omit<Options, 'level'> & TransportStreamOptions) }
