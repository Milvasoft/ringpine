package com.milvasoft.ringpine;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.net.InetAddress;
import java.net.URI;
import java.net.http.HttpClient;
import java.net.http.HttpRequest;
import java.net.http.HttpResponse;
import java.nio.charset.StandardCharsets;
import java.time.Duration;
import java.time.Instant;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicLong;
import java.util.zip.Deflater;
import java.util.zip.GZIPOutputStream;

/** Queues events and sends them in the background. Rules: sdks/SPEC.md. Never blocks the application. */
public final class LogSender implements AutoCloseable {
    private static final String PREFIX = "RINGPINE";
    private static final int BATCH = 500, MAX_BYTES = 1_000_000;
    private static final long PERIOD_MS = 2000, CLOSE_MS = 5000;

    private final URI uri;
    private final String key;
    private final Map<String, Object> common = new LinkedHashMap<>();
    private final ArrayBlockingQueue<byte[]> queue;
    private final HttpClient http = HttpClient.newBuilder().connectTimeout(Duration.ofSeconds(10)).version(HttpClient.Version.HTTP_1_1).build();
    private final AtomicLong dropped = new AtomicLong();
    private final Thread worker;
    private final Thread hook;
    private final AtomicLong pending = new AtomicLong(); // taken from the queue, no answer yet
    private volatile long reported;
    private boolean complained;
    private volatile boolean closed, abort;

    public LogSender(String url, String key, String service, String env, String version, String commit, int queueLimit) {
        if (url == null || url.isBlank()) throw new IllegalArgumentException("url is required");
        this.uri = URI.create(url.replaceAll("/+$", "") + "/ingest");
        this.key = key == null ? "" : key;
        this.queue = new ArrayBlockingQueue<>(queueLimit > 0 ? queueLimit : 10_000);
        put("service", service, System.getProperty("spring.application.name"), "java");
        put("env", env, System.getenv(PREFIX + "_ENV"));
        put("version", version, System.getenv(PREFIX + "_VERSION"));
        put("commit", commit, System.getenv(PREFIX + "_COMMIT"));
        String host = null;
        try { host = InetAddress.getLocalHost().getHostName(); } catch (IOException ignored) { }
        put("host", host);
        worker = new Thread(this::loop, "log-sender");
        worker.setDaemon(true);
        worker.start();
        hook = new Thread(this::close, "log-sender-close");
        Runtime.getRuntime().addShutdownHook(hook);
    }

    private void put(String name, String... values) { for (String v : values) if (v != null && !v.isBlank()) { common.put(name, v); return; } }

    public long dropped() { return dropped.get(); }

    /** The worker's own HTTP client may log; those lines must not come back here. */
    boolean own() { return Thread.currentThread() == worker; }

    public void send(Instant time, String level, String message, String template, String exception, String logger, Map<String, ?> attributes) {
        if (closed || own()) return;
        if (!queue.offer(line(time, level, message, template, exception, logger, attributes))) dropped.incrementAndGet();
    }

    private byte[] line(Instant time, String level, String message, String template, String exception, String logger, Map<String, ?> attributes) {
        Map<String, Object> e = new LinkedHashMap<>();
        e.put("@t", time.toString());
        e.put("@l", level);
        e.put("@m", message);
        if (template != null && !template.equals(message)) e.put("@mt", template);
        if (exception != null) e.put("@x", exception);
        if (logger != null) e.put("logger", logger);
        e.putAll(common);
        if (attributes != null) attributes.forEach((k, v) -> {
            if (k.equals("trace_id") || k.equals("traceId")) e.put("@tr", v);
            else if (k.equals("span_id") || k.equals("spanId")) e.put("@sp", v);
            else if (!k.equals("trace_flags")) e.put(k, v);
        });
        StringBuilder sb = new StringBuilder(256);
        json(sb, e);
        return sb.append('\n').toString().getBytes(StandardCharsets.UTF_8);
    }

    private void loop() {
        List<byte[]> batch = new ArrayList<>();
        byte[] note = null; // about lost lines; kept outside the queue, which may still be full
        while (!abort) {
            try {
                byte[] first = note != null ? note : queue.poll(200, TimeUnit.MILLISECONDS);
                note = null;
                if (first == null) { if (closed) return; continue; }
                batch.add(first);
                int size = first.length;
                long until = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(PERIOD_MS);
                while (batch.size() < BATCH && size < MAX_BYTES) {
                    long left = closed ? 0 : Math.min(until - System.nanoTime(), TimeUnit.MILLISECONDS.toNanos(100));
                    byte[] next = left > 0 ? queue.poll(left, TimeUnit.NANOSECONDS) : queue.poll();
                    if (next != null) { batch.add(next); size += next.length; }
                    else if (closed || System.nanoTime() >= until) break;
                }
            } catch (InterruptedException e) { if (batch.isEmpty()) continue; }
            pending.set(batch.size());
            deliver(batch);
            batch.clear();
            long lost = dropped.get() - reported;
            if (lost > 0 && !closed && !complained) { reported += lost; note = line(Instant.now(), "warn", lost + " log lines were dropped before they could be sent", null, null, PREFIX.toLowerCase(), Map.of("Dropped", lost)); }
        }
    }

    private void deliver(List<byte[]> lines) {
        byte[] body = zip(lines);
        String id = java.util.UUID.randomUUID().toString(); // the server drops a second copy of the same batch
        long wait = 500;
        while (!abort) {
            long after = 0;
            try {
                HttpRequest r = HttpRequest.newBuilder(uri).timeout(Duration.ofSeconds(30)).header("Content-Type", "application/vnd.serilog.clef").header("Content-Encoding", "gzip").header("X-Api-Key", key).header("X-Batch-Id", id).POST(HttpRequest.BodyPublishers.ofByteArray(body)).build();
                HttpResponse<String> a = http.send(r, HttpResponse.BodyHandlers.ofString());
                int c = a.statusCode();
                if (c < 300) { settle(lines.size(), false); complained = false; return; }
                if (c == 413 && lines.size() > 1) { int h = lines.size() / 2; deliver(new ArrayList<>(lines.subList(0, h))); deliver(new ArrayList<>(lines.subList(h, lines.size()))); return; }
                if (c >= 400 && c < 500 && c != 408 && c != 429) { settle(lines.size(), true); complain("the server refused " + lines.size() + " log lines: " + c + " " + a.body()); return; }
                try { after = Long.parseLong(a.headers().firstValue("Retry-After").orElse("0")) * 1000; } catch (NumberFormatException ignored) { }
                complain("server answered " + c + "; will keep trying");
            } catch (IOException e) { complain("cannot reach " + uri + ": " + e + "; will keep trying"); } catch (InterruptedException e) { if (abort) break; }
            long pause = after > 0 ? after : wait;
            boolean before = closed;
            for (long until = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(closed ? Math.min(pause, 500) : pause); System.nanoTime() < until && !abort && closed == before; )
                try { Thread.sleep(50); } catch (InterruptedException ignored) { }
            wait = Math.min(wait * 2, 30_000);
        }
        settle(lines.size(), true);
    }

    private void settle(int lines, boolean lost) { if (lost) dropped.addAndGet(lines); pending.addAndGet(-lines); }

    private void complain(String text) { if (complained) return; complained = true; say(text); }

    private static void say(String text) { System.err.println("[" + PREFIX.toLowerCase() + "] " + text); }

    @Override public void close() {
        if (closed) return;
        closed = true;
        try { worker.join(CLOSE_MS); if (worker.isAlive()) { abort = true; worker.interrupt(); worker.join(1000); } } catch (InterruptedException e) { Thread.currentThread().interrupt(); }
        // Lines that nobody will see in the UI, not even as a number.
        long lost = dropped.addAndGet(queue.size()) - reported + pending.get();
        if (lost > 0) say(lost + " log lines were not delivered before the application closed");
        if (Thread.currentThread() != hook) try { Runtime.getRuntime().removeShutdownHook(hook); } catch (IllegalStateException ignored) { }
    }

    private static byte[] zip(List<byte[]> lines) {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        try (GZIPOutputStream z = new GZIPOutputStream(out) {{ def.setLevel(Deflater.BEST_SPEED); }}) { for (byte[] l : lines) z.write(l); } catch (IOException e) { throw new IllegalStateException(e); }
        return out.toByteArray();
    }

    private static void json(StringBuilder sb, Object v) {
        if (v == null) sb.append("null");
        else if (v instanceof Boolean || v instanceof Integer || v instanceof Long || v instanceof Short || v instanceof Byte) sb.append(v);
        else if (v instanceof Number) { double d = ((Number) v).doubleValue(); if (Double.isNaN(d) || Double.isInfinite(d)) text(sb, v.toString()); else sb.append(v); }
        else if (v instanceof Map) { sb.append('{'); boolean first = true; for (Map.Entry<?, ?> e : ((Map<?, ?>) v).entrySet()) { if (!first) sb.append(','); first = false; text(sb, String.valueOf(e.getKey())); sb.append(':'); json(sb, e.getValue()); } sb.append('}'); }
        else if (v instanceof Iterable) { sb.append('['); boolean first = true; for (Object o : (Iterable<?>) v) { if (!first) sb.append(','); first = false; json(sb, o); } sb.append(']'); }
        else text(sb, v.toString());
    }

    private static void text(StringBuilder sb, String s) {
        sb.append('"');
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            if (c == '"' || c == '\\') sb.append('\\').append(c);
            else if (c == '\n') sb.append("\\n");
            else if (c == '\t') sb.append("\\t");
            else if (c == '\r') sb.append("\\r");
            else if (c < 32 || c >= 0xD800 && c <= 0xDFFF) sb.append(String.format("\\u%04x", (int) c));
            else sb.append(c);
        }
        sb.append('"');
    }
}
