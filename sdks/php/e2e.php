<?php
// Shared scenario, see sdks/e2e/run.mjs
require __DIR__ . '/vendor/autoload.php';
[, $url, $key, $service, $run, $n] = $argv;
function failingPayment(): void { throw new DomainException('card was refused'); }
$log = new Monolog\Logger('shop.orders');
$log->pushProcessor(function ($r) use ($run) { $r->extra['Run'] = $run; return $r; });
$log->pushHandler(new Ringpine\Handler($url, $key, $service, 'e2e', '1.0.0'));
for ($i = 0; $i < (int) $n; $i++) { $log->info('Order {OrderId} created', ['OrderId' => $i]); }
$log->warning('Stock is low for {Sku}', ['Sku' => 'SKU-1']);
try { failingPayment(); } catch (DomainException $e) { $log->error('Payment failed for {OrderId}', ['OrderId' => 7, 'exception' => $e]); }
