export interface Options { url: string; key: string; service?: string; env?: string; version?: string; commit?: string; level?: Level; queueLimit?: number; batchSize?: number; periodMs?: number; closeMs?: number }
export type Level = 'trace' | 'debug' | 'info' | 'warn' | 'error' | 'fatal'
type Props = Record<string, unknown>
export interface Log { (message: string | Error, props?: Props, error?: unknown): void; (message: string, error: Error): void }
export interface Logger extends Record<Level, Log> {
  /** A logger that adds these attributes to every line. */
  child(props: Props): Logger
  /** Resolves to false when the time ran out first. */
  flush(ms?: number): Promise<boolean>
  close(): Promise<void>
  readonly dropped: number
}
export function createLogger(options: Options): Logger
