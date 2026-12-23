package com.milvasoft.ringpine;

import java.io.PrintWriter;
import java.io.StringWriter;
import java.time.Instant;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.concurrent.TimeUnit;
import org.apache.logging.log4j.core.Appender;
import org.apache.logging.log4j.core.Filter;
import org.apache.logging.log4j.core.LogEvent;
import org.apache.logging.log4j.core.appender.AbstractAppender;
import org.apache.logging.log4j.core.config.Property;
import org.apache.logging.log4j.core.config.plugins.Plugin;
import org.apache.logging.log4j.core.config.plugins.PluginAttribute;
import org.apache.logging.log4j.core.config.plugins.PluginElement;
import org.apache.logging.log4j.core.config.plugins.PluginFactory;

/** Log4j2 appender: {@code <LogServer name="REMOTE" url="…" key="…" service="…"/>}. */
@Plugin(name = "LogServer", category = "Core", elementType = Appender.ELEMENT_TYPE)
public final class Log4jAppender extends AbstractAppender {
    private final LogSender sender;

    private Log4jAppender(String name, Filter filter, LogSender sender) { super(name, filter, null, true, Property.EMPTY_ARRAY); this.sender = sender; }

    @PluginFactory
    public static Log4jAppender create(@PluginAttribute("name") String name, @PluginAttribute("url") String url, @PluginAttribute("key") String key, @PluginAttribute("service") String service, @PluginAttribute("env") String env, @PluginAttribute("version") String version, @PluginAttribute("commit") String commit, @PluginAttribute(value = "queueLimit", defaultInt = 10_000) int queueLimit, @PluginElement("Filter") Filter filter) {
        return new Log4jAppender(name, filter, new LogSender(url, key, service, env, version, commit, queueLimit));
    }

    @Override public void append(LogEvent e) {
        Map<String, Object> a = new LinkedHashMap<>(e.getContextData().toMap());
        String x = null;
        if (e.getThrown() != null) { StringWriter w = new StringWriter(); e.getThrown().printStackTrace(new PrintWriter(w)); x = w.toString(); }
        Object[] p = e.getMessage().getParameters();
        sender.send(Instant.ofEpochMilli(e.getTimeMillis()), e.getLevel().name().toLowerCase(), e.getMessage().getFormattedMessage(), p == null || p.length == 0 ? null : e.getMessage().getFormat(), x, e.getLoggerName(), a);
    }

    @Override public boolean stop(long timeout, TimeUnit unit) { setStopping(); sender.close(); setStopped(); return true; }
}
