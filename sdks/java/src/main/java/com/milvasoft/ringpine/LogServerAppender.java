package com.milvasoft.ringpine;

import ch.qos.logback.classic.spi.ILoggingEvent;
import ch.qos.logback.classic.spi.ThrowableProxyUtil;
import ch.qos.logback.core.UnsynchronizedAppenderBase;
import java.time.Instant;
import java.util.LinkedHashMap;
import java.util.Map;

/** Appender for SLF4J with logback-classic. */
public class LogServerAppender extends UnsynchronizedAppenderBase<ILoggingEvent> {
    private String url, key, service, env, version, commit;
    private int queueLimit = 10_000;
    private LogSender sender;

    public void setUrl(String v) { url = v; }
    public void setKey(String v) { key = v; }
    public void setService(String v) { service = v; }
    public void setEnv(String v) { env = v; }
    public void setVersion(String v) { version = v; }
    public void setCommit(String v) { commit = v; }
    public void setQueueLimit(int v) { queueLimit = v; }

    @Override public void start() {
        if (url == null || url.isBlank()) { addError("url is required"); return; }
        sender = new LogSender(url, key, service, env, version, commit, queueLimit);
        super.start();
    }

    @Override public void stop() { super.stop(); if (sender != null) sender.close(); }

    @Override protected void append(ILoggingEvent e) {
        Map<String, Object> a = new LinkedHashMap<>(e.getMDCPropertyMap());
        if (e.getKeyValuePairs() != null) e.getKeyValuePairs().forEach(p -> a.put(p.key, p.value));
        String x = e.getThrowableProxy() == null ? null : ThrowableProxyUtil.asString(e.getThrowableProxy());
        String t = e.getArgumentArray() == null || e.getArgumentArray().length == 0 ? null : e.getMessage();
        sender.send(Instant.ofEpochMilli(e.getTimeStamp()), e.getLevel().toString().toLowerCase(), e.getFormattedMessage(), t, x, e.getLoggerName(), a);
    }
}
