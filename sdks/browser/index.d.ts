export interface Options { url: string; key: string; service: string; env?: string; version?: string; commit?: string; level?: Level; captureErrors?: boolean; periodMs?: number; queueLimit?: number; batchSize?: number }
export type Level = 'trace' | 'debug' | 'info' | 'warn' | 'error' | 'fatal'
type Props = Record<string, unknown>
export interface Log { (message: string | Error, props?: Props, error?: unknown): void; (message: string, error: Error): void }
export interface Logger extends Record<Level, Log> { flush(): Promise<void>; close(): Promise<void> }
export function init(options: Options): Logger
