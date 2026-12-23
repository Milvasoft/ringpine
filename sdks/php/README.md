# Ringpine for PHP

[Ringpine](https://github.com/Milvasoft/ringpine) is an open-source log server that shows what broke, not only the lines that mention it. Install with `composer require milvasoft/ringpine`.

```php
$log = new Monolog\Logger('app');
$log->pushHandler(new Ringpine\Handler('http://localhost:8080', 'YOUR_KEY', 'checkout'));
$log->info('Order {OrderId} created', ['OrderId' => 4412]);
$log->error('Payment failed', ['exception' => $e]);
```

PHP has no background threads, so this handler works a little differently from the other SDKs. Lines are collected during the request and sent after the response has gone to the visitor (`fastcgi_finish_request` under PHP-FPM). In long-running scripts they are sent every 500 lines or 2 seconds.

If the server cannot be reached the handler tries for at most 3 seconds, then writes the lines to a file in the temporary directory. The next request that succeeds sends that file (up to 20 MB).
