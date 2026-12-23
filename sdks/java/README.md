# Ringpine log server: Java client

This client sends to the Ringpine **log server**. It adds an appender to the logging library you already use.

SLF4J with logback-classic (Spring Boot's default), `logback.xml`:

```xml
<appender name="REMOTE" class="app.ringpine.LogServerAppender">
  <url>http://localhost:8080</url>
  <key>YOUR_KEY</key>
  <service>checkout</service>
</appender>
<root level="INFO"><appender-ref ref="REMOTE" /></root>
```

Log4j2, `log4j2.xml`:

```xml
<Configuration packages="app.ringpine">
  <Appenders><LogServer name="REMOTE" url="http://localhost:8080" key="YOUR_KEY" service="checkout" /></Appenders>
  <Loggers><Root level="info"><AppenderRef ref="REMOTE" /></Root></Loggers>
</Configuration>
```

MDC values become attributes; `trace_id` and `span_id` from the OpenTelemetry agent are recognised. The last lines are sent by a shutdown hook. Needs Java 11.
