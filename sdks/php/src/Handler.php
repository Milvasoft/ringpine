<?php

declare(strict_types=1);

namespace Ringpine;

use Monolog\Handler\AbstractProcessingHandler;
use Monolog\Level;
use Monolog\LogRecord;

/** Collects lines and sends them after the response. Rules and the differences for PHP: README.md */
final class Handler extends AbstractProcessingHandler
{
    private const PREFIX = 'RINGPINE';
    private const BATCH = 500;
    private const MAX_BYTES = 1_000_000;
    private const SPOOL_LIMIT = 20_000_000;

    /** @var string[] */
    private array $lines = [];
    private int $bytes = 0;
    private float $since = 0;
    private bool $complained = false;
    private bool $closing = false;
    private int $said = 0;
    /** @var array<string, string> */
    private array $common;
    private string $spool;
    public int $dropped = 0;

    public function __construct(private readonly string $url, private readonly string $key, ?string $service = null, ?string $env = null, ?string $version = null, ?string $commit = null, int|string|Level $level = Level::Debug, bool $bubble = true, private readonly float $maxWait = 3.0, ?string $spoolDir = null)
    {
        parent::__construct($level, $bubble);
        $get = static fn (string $n): ?string => getenv(self::PREFIX . '_' . $n) ?: null;
        $this->common = array_filter(['service' => $service ?? 'php', 'env' => $env ?? $get('ENV') ?? (getenv('APP_ENV') ?: null), 'version' => $version ?? $get('VERSION'), 'commit' => $commit ?? $get('COMMIT'), 'host' => gethostname() ?: null], static fn ($v) => $v !== null && $v !== '');
        $this->spool = ($spoolDir ?? sys_get_temp_dir()) . '/' . strtolower(self::PREFIX) . '-' . substr(hash('sha256', $url . $key), 0, 16) . '.ndjson';
        register_shutdown_function(function (): void {
            // Registered again at shutdown, so lines logged by other shutdown functions are included.
            register_shutdown_function(function (): void {
                $this->closing = true;
                if ($this->lines !== []) {
                    if (function_exists('fastcgi_finish_request')) { fastcgi_finish_request(); }
                    $this->flush();
                }
                // Neither sent nor kept in the spool file, and not mentioned yet.
                $lost = $this->dropped - $this->said;
                if ($lost > 0) { $this->say("$lost log lines were not delivered before the application closed"); }
            });
        });
    }

    protected function write(LogRecord $record): void
    {
        $context = $record->context;
        $e = [
            '@t' => $record->datetime->setTimezone(new \DateTimeZone('UTC'))->format('Y-m-d\TH:i:s.u\Z'),
            '@l' => match (true) { $record->level->value >= 550 => 'fatal', $record->level->value >= 500 => 'fatal', $record->level->value >= 400 => 'error', $record->level->value >= 300 => 'warn', $record->level->value >= 200 => 'info', default => 'debug' },
            '@m' => $this->render($record->message, $context),
            'logger' => $record->channel,
        ] + $this->common;
        if (str_contains($record->message, '{')) { $e['@mt'] = $record->message; }
        if (($context['exception'] ?? null) instanceof \Throwable) { $e['@x'] = self::trace($context['exception']); unset($context['exception']); }
        foreach ([...$record->extra, ...$context] as $k => $v) { $e[(string) $k] = self::plain($v); }
        $line = json_encode($e, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES | JSON_INVALID_UTF8_SUBSTITUTE | JSON_PARTIAL_OUTPUT_ON_ERROR);
        if ($line === false) { $this->dropped++; return; }
        if ($this->lines === []) { $this->since = microtime(true); }
        $this->lines[] = $line;
        $this->bytes += strlen($line);
        // Under a web server everything waits for the end of the request; only a very full buffer is sent earlier.
        $full = count($this->lines) >= self::BATCH || $this->bytes >= self::MAX_BYTES;
        if ($full || $this->closing || (PHP_SAPI === 'cli' && microtime(true) - $this->since > 2)) { $this->flush(); }
    }

    /** Sends what is collected; what cannot be sent goes to the spool file. */
    public function flush(): bool
    {
        [$lines, $this->lines, $this->bytes] = [$this->lines, [], 0];
        if ($lines === []) { return true; }
        if (!$this->deliver($lines, $this->maxWait)) { $this->store($lines); return false; }
        $this->resend();
        return true;
    }

    public function close(): void { $this->flush(); parent::close(); }

    /** @param string[] $lines */
    private function deliver(array $lines, float $seconds): bool
    {
        $until = microtime(true) + $seconds;
        $id = bin2hex(random_bytes(16)); // the server drops a second copy of the same batch
        $body = gzencode(implode("\n", $lines), 1);
        for ($wait = 0.25; ; $wait = min($wait * 2, 1.0)) {
            $left = max(0.2, $until - microtime(true));
            $c = curl_init(rtrim($this->url, '/') . '/ingest');
            curl_setopt_array($c, [CURLOPT_POST => true, CURLOPT_POSTFIELDS => $body, CURLOPT_RETURNTRANSFER => true, CURLOPT_CONNECTTIMEOUT_MS => (int) min(2000, $left * 1000), CURLOPT_TIMEOUT_MS => (int) (($left + 5) * 1000), CURLOPT_HTTPHEADER => ['Content-Type: application/vnd.serilog.clef', 'Content-Encoding: gzip', 'X-Api-Key: ' . $this->key, 'X-Batch-Id: ' . $id, 'Expect:']]);
            $answer = curl_exec($c);
            $code = (int) curl_getinfo($c, CURLINFO_RESPONSE_CODE);
            $error = curl_error($c);
            unset($c);
            if ($code >= 200 && $code < 300) { $this->complained = false; return true; }
            if ($code === 413 && count($lines) > 1) {
                foreach (array_chunk($lines, (int) ceil(count($lines) / 2)) as $half) { if (!$this->deliver($half, $seconds)) { $this->store($half); } }
                return true;
            }
            if ($code >= 400 && $code < 500 && $code !== 408 && $code !== 429) { $this->dropped += count($lines); if (!$this->complained) { $this->said += count($lines); } $this->complain('the server refused ' . count($lines) . " log lines: $code $answer"); return true; }
            $this->complain($code ? "server answered $code" : "cannot reach {$this->url}: $error");
            if (microtime(true) + $wait > $until) { return false; }
            usleep((int) ($wait * 1e6));
        }
    }

    /** @param string[] $lines */
    private function store(array $lines): void
    {
        if ((@filesize($this->spool) ?: 0) > self::SPOOL_LIMIT || @file_put_contents($this->spool, implode("\n", $lines) . "\n", FILE_APPEND | LOCK_EX) === false) { $this->dropped += count($lines); return; }
        @chmod($this->spool, 0600);
    }

    private function resend(): void
    {
        if (!is_file($this->spool)) { return; }
        // The rename makes sure that only one process sends the file.
        $mine = $this->spool . '.' . getmypid();
        if (!@rename($this->spool, $mine)) { return; }
        $lines = file($mine, FILE_IGNORE_NEW_LINES | FILE_SKIP_EMPTY_LINES) ?: [];
        @unlink($mine);
        foreach (array_chunk($lines, self::BATCH) as $chunk) { if (!$this->deliver($chunk, 1.0)) { $this->store($chunk); } }
    }

    private function complain(string $text): void { if (!$this->complained) { $this->complained = true; $this->say($text); } }

    private function say(string $text): void { error_log('[' . strtolower(self::PREFIX) . '] ' . $text); }

    /** @param array<mixed> $context */
    private function render(string $template, array $context): string
    {
        return preg_replace_callback('/\{([\w.]+)\}/', static function (array $m) use ($context): string {
            if (!array_key_exists($m[1], $context)) { return $m[0]; }
            $v = self::plain($context[$m[1]]);
            return is_scalar($v) || $v === null ? var_export($v, true) === 'NULL' ? '' : (is_bool($v) ? ($v ? 'true' : 'false') : (string) $v) : (string) json_encode($v);
        }, $template) ?? $template;
    }

    private static function plain(mixed $v): mixed
    {
        return match (true) {
            $v instanceof \DateTimeInterface => $v->format(\DATE_RFC3339_EXTENDED),
            $v instanceof \Throwable => self::trace($v),
            $v instanceof \JsonSerializable, $v === null, is_scalar($v) => $v,
            is_array($v) => array_map(self::plain(...), $v),
            $v instanceof \Stringable => (string) $v,
            is_object($v) => get_object_vars($v) ?: $v::class,
            default => get_debug_type($v),
        };
    }

    private static function trace(\Throwable $e): string
    {
        $s = '';
        for ($i = 0; $e !== null && $i < 8; $e = $e->getPrevious(), $i++) { $s .= ($i ? "\nCaused by: " : '') . $e::class . ': ' . $e->getMessage() . ' in ' . $e->getFile() . ':' . $e->getLine() . "\n" . $e->getTraceAsString(); }
        return $s;
    }
}
