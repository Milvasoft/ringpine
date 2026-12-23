package com.milvasoft.ringpine.e2e;

import java.io.ByteArrayInputStream;

/** Shared scenario, see sdks/e2e/run.mjs */
public class Main {
    static void failingPayment() { throw new IllegalStateException("card was refused"); }

    public static void main(String[] a) throws Exception {
        String url = a[1], key = a[2], service = a[3], run = a[4];
        int n = Integer.parseInt(a[5]);
        RuntimeException boom = null;
        try { failingPayment(); } catch (IllegalStateException e) { boom = e; }
        String attrs = "url=\"" + url + "\" key=\"" + key + "\" service=\"" + service + "\" env=\"e2e\" version=\"1.0.0\"";
        if (a[0].equals("logback")) {
            String xml = "<configuration><appender name=\"R\" class=\"com.milvasoft.ringpine.LogServerAppender\"><url>" + url + "</url><key>" + key + "</key><service>" + service + "</service><env>e2e</env><version>1.0.0</version></appender><root level=\"INFO\"><appender-ref ref=\"R\"/></root></configuration>";
            var ctx = (ch.qos.logback.classic.LoggerContext) org.slf4j.LoggerFactory.getILoggerFactory();
            ctx.reset();
            var c = new ch.qos.logback.classic.joran.JoranConfigurator();
            c.setContext(ctx);
            c.doConfigure(new ByteArrayInputStream(xml.getBytes("UTF-8")));
            org.slf4j.MDC.put("Run", run);
            var log = org.slf4j.LoggerFactory.getLogger("shop.Orders");
            for (int i = 0; i < n; i++) log.atInfo().addKeyValue("OrderId", i).log("Order {} created", i);
            log.warn("Stock is low for {}", "SKU-1");
            log.error("Payment failed for {}", 7, boom);
        } else {
            String xml = "<Configuration packages=\"com.milvasoft.ringpine\"><Appenders><LogServer name=\"R\" " + attrs + "/></Appenders><Loggers><Root level=\"info\"><AppenderRef ref=\"R\"/></Root></Loggers></Configuration>";
            org.apache.logging.log4j.core.config.Configurator.initialize(null, new org.apache.logging.log4j.core.config.ConfigurationSource(new ByteArrayInputStream(xml.getBytes("UTF-8"))));
            org.apache.logging.log4j.ThreadContext.put("Run", run);
            var log = org.apache.logging.log4j.LogManager.getLogger("shop.Orders");
            for (int i = 0; i < n; i++) log.info("Order {} created", i);
            log.warn("Stock is low for {}", "SKU-1");
            log.error("Payment failed for {}", 7, boom);
        }
        // no close(): the shutdown hook sends the last lines
    }
}
