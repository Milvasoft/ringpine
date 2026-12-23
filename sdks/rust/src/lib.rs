//! Sends `tracing` events in the background. Rules: sdks/SPEC.md
use flate2::{write::GzEncoder, Compression};
use serde_json::{json, Map, Value};
use std::{
    collections::VecDeque,
    fmt,
    io::Write,
    sync::{Arc, Condvar, Mutex},
    thread::JoinHandle,
    time::{Duration, Instant},
};
use tracing_core::{field::Field, field::Visit, span, Event, Level, Subscriber};
use tracing_subscriber::{layer::Context, registry::LookupSpan, Layer};

const PREFIX: &str = "RINGPINE";
const MAX_BYTES: usize = 1_000_000;

/// Where logs go and what this application is.
#[derive(Clone, Debug)]
pub struct Options {
    pub url: String,
    pub key: String,
    pub service: String,
    pub env: Option<String>,
    pub version: Option<String>,
    pub commit: Option<String>,
    pub level: Level,
    pub queue_limit: usize,
    pub batch_size: usize,
    pub period: Duration,
    pub close_timeout: Duration,
}

impl Options {
    pub fn new(url: impl Into<String>, key: impl Into<String>, service: impl Into<String>) -> Self {
        let get = |n: &str| std::env::var(format!("{PREFIX}_{n}")).ok().filter(|v| !v.is_empty());
        Options { url: url.into(), key: key.into(), service: service.into(), env: get("ENV"), version: get("VERSION"), commit: get("COMMIT"), level: Level::INFO, queue_limit: 10_000, batch_size: 500, period: Duration::from_secs(2), close_timeout: Duration::from_secs(5) }
    }

    /// Starts the background sender.
    pub fn build(self) -> (ServerLayer, Guard) {
        let mut common = Map::new();
        common.insert("service".into(), json!(self.service));
        let host = std::env::var("HOSTNAME").or_else(|_| std::env::var("COMPUTERNAME")).ok().or_else(|| std::fs::read_to_string("/etc/hostname").ok().map(|s| s.trim().to_string()));
        for (k, v) in [("env", &self.env), ("version", &self.version), ("commit", &self.commit), ("host", &host)] {
            if let Some(v) = v { common.insert(k.into(), json!(v)); }
        }
        let shared = Arc::new(Shared { state: Mutex::new(State::default()), changed: Condvar::new(), common, o: self });
        let worker = Arc::clone(&shared);
        let thread = std::thread::Builder::new().name("log-sender".into()).spawn(move || worker.run()).expect("cannot start the log sender thread");
        (ServerLayer { shared: Arc::clone(&shared) }, Guard { shared, thread: Some(thread) })
    }
}

/// The short form of [`Options`].
pub fn layer(url: &str, key: &str, service: &str) -> (ServerLayer, Guard) { Options::new(url, key, service).build() }

#[derive(Default)]
struct State { queue: VecDeque<Vec<u8>>, pending: usize, busy: bool, hurry: bool, closed: bool, abort: bool, dropped: u64, reported: u64, complained: bool }

struct Shared { state: Mutex<State>, changed: Condvar, common: Map<String, Value>, o: Options }

/// Sends what is left when dropped, for at most `close_timeout`.
pub struct Guard { shared: Arc<Shared>, thread: Option<JoinHandle<()>> }

impl Guard {
    /// Waits until everything queued so far is handled. Returns false when the time ran out first.
    pub fn flush(&self, timeout: Duration) -> bool {
        let mut s = self.shared.lock();
        s.hurry = true;
        self.shared.changed.notify_all();
        let (mut s, r) = self.shared.changed.wait_timeout_while(s, timeout, |s| !s.queue.is_empty() || s.busy).unwrap_or_else(|e| e.into_inner());
        s.hurry = false;
        !r.timed_out()
    }

    /// Lines that were given up.
    pub fn dropped(&self) -> u64 { self.shared.lock().dropped }
}

impl Drop for Guard {
    fn drop(&mut self) {
        self.shared.lock().closed = true;
        self.shared.changed.notify_all();
        let until = Instant::now() + self.shared.o.close_timeout;
        let Some(t) = self.thread.take() else { return };
        while !t.is_finished() && Instant::now() < until { std::thread::sleep(Duration::from_millis(10)); }
        // The request in flight may still take a while; the process should not wait for it.
        if t.is_finished() { let _ = t.join(); }
        let mut s = self.shared.lock();
        s.abort = true;
        s.dropped += s.queue.len() as u64;
        s.queue.clear();
        let lost = s.dropped - s.reported + s.pending as u64;
        drop(s);
        self.shared.changed.notify_all();
        // Lines that nobody will see in the UI, not even as a number.
        if lost > 0 { say(&format!("{lost} log lines were not delivered before the application closed")); }
    }
}

impl Shared {
    fn lock(&self) -> std::sync::MutexGuard<'_, State> { self.state.lock().unwrap_or_else(|e| e.into_inner()) }

    /// `front`: our own note about lost lines; it must fit even when the queue is full.
    fn put(&self, event: Map<String, Value>, front: bool) {
        let mut line = serde_json::to_vec(&Value::Object(event)).unwrap_or_default();
        line.push(b'\n');
        let mut s = self.lock();
        if s.closed { return; }
        if !front && s.queue.len() >= self.o.queue_limit { s.dropped += 1; return; }
        if front { s.queue.push_front(line) } else { s.queue.push_back(line) }
        if s.queue.len() == 1 || s.queue.len() >= self.o.batch_size { self.changed.notify_all(); }
    }

    fn run(&self) {
        loop {
            let mut s = self.changed.wait_while(self.lock(), |s| s.queue.is_empty() && !s.closed).unwrap_or_else(|e| e.into_inner());
            if s.queue.is_empty() { return; }
            s = self.changed.wait_timeout_while(s, self.o.period, |s| !s.closed && !s.hurry && s.queue.len() < self.o.batch_size).unwrap_or_else(|e| e.into_inner()).0;
            let (mut lines, mut size) = (Vec::new(), 0);
            while lines.len() < self.o.batch_size && size < MAX_BYTES {
                let Some(l) = s.queue.pop_front() else { break };
                size += l.len();
                lines.push(l);
            }
            s.busy = true;
            s.pending = lines.len();
            drop(s);
            self.deliver(&lines);
            let mut s = self.lock();
            s.busy = false;
            self.changed.notify_all();
            if s.abort { return; }
            let lost = s.dropped - s.reported;
            if lost > 0 && !s.closed && !s.complained {
                s.reported = s.dropped;
                drop(s);
                let mut e = self.common.clone();
                e.insert("@t".into(), json!(now()));
                e.insert("@l".into(), json!("warn"));
                e.insert("@m".into(), json!(format!("{lost} log lines were dropped before they could be sent")));
                e.insert("Dropped".into(), json!(lost));
                e.insert("logger".into(), json!(PREFIX.to_lowercase()));
                self.put(e, true);
            }
        }
    }

    fn deliver(&self, lines: &[Vec<u8>]) {
        let mut z = GzEncoder::new(Vec::new(), Compression::fast());
        for l in lines { let _ = z.write_all(l); }
        let body = z.finish().unwrap_or_default();
        let url = format!("{}/ingest", self.o.url.trim_end_matches('/'));
        let id = format!("{:016x}{:016x}", random(), random()); // the server drops a second copy of the same batch
        let mut wait = Duration::from_millis(500);
        loop {
            if self.lock().abort { self.settle(lines.len(), true); return; }
            let mut pause = wait;
            match ureq::post(&url).timeout(Duration::from_secs(30)).set("Content-Type", "application/vnd.serilog.clef").set("Content-Encoding", "gzip").set("X-Api-Key", &self.o.key).set("X-Batch-Id", &id).send_bytes(&body) {
                Ok(_) => { self.settle(lines.len(), false); self.lock().complained = false; return; }
                Err(ureq::Error::Status(413, _)) if lines.len() > 1 => { let (a, b) = lines.split_at(lines.len() / 2); self.deliver(a); self.deliver(b); return; }
                Err(ureq::Error::Status(c, r)) if (400..500).contains(&c) && c != 408 && c != 429 => {
                    self.settle(lines.len(), true);
                    self.complain(&format!("the server refused {} log lines: {c} {}", lines.len(), r.into_string().unwrap_or_default()));
                    return;
                }
                Err(ureq::Error::Status(c, r)) => {
                    if let Some(s) = r.header("Retry-After").and_then(|v| v.parse().ok()) { pause = Duration::from_secs(s); }
                    self.complain(&format!("server answered {c}; will keep trying"));
                }
                Err(e) => self.complain(&format!("cannot reach {url}: {e}; will keep trying")),
            }
            let s = self.lock();
            let before = s.closed;
            if before { pause = pause.min(Duration::from_millis(500)); }
            let _ = self.changed.wait_timeout_while(s, pause, |s| !s.abort && s.closed == before);
            wait = (wait * 2).min(Duration::from_secs(30));
        }
    }

    fn settle(&self, lines: usize, lost: bool) {
        let mut s = self.lock();
        s.pending -= lines;
        if lost { s.dropped += lines as u64; }
    }

    fn complain(&self, text: &str) {
        let mut s = self.lock();
        if !s.complained { s.complained = true; say(text); }
    }
}

fn say(text: &str) { let _ = writeln!(std::io::stderr(), "[{}] {text}", PREFIX.to_lowercase()); }

fn random() -> u64 { std::hash::BuildHasher::hash_one(&std::collections::hash_map::RandomState::new(), 0) }

fn now() -> String { time::OffsetDateTime::now_utc().format(&time::format_description::well_known::Rfc3339).unwrap_or_default() }

/// Add it to a `tracing_subscriber` registry.
pub struct ServerLayer { shared: Arc<Shared> }

struct SpanFields(Map<String, Value>);

struct Fields<'a>(&'a mut Map<String, Value>);

impl Visit for Fields<'_> {
    fn record_debug(&mut self, f: &Field, v: &dyn fmt::Debug) { self.set(f, json!(format!("{v:?}"))) }
    fn record_str(&mut self, f: &Field, v: &str) { self.set(f, json!(v)) }
    fn record_i64(&mut self, f: &Field, v: i64) { self.set(f, json!(v)) }
    fn record_u64(&mut self, f: &Field, v: u64) { self.set(f, json!(v)) }
    fn record_bool(&mut self, f: &Field, v: bool) { self.set(f, json!(v)) }
    fn record_f64(&mut self, f: &Field, v: f64) { self.set(f, json!(v)) }
    fn record_error(&mut self, _: &Field, v: &(dyn std::error::Error + 'static)) {
        let mut text = v.to_string();
        let mut cause = v.source();
        while let Some(c) = cause { text.push_str(&format!("\nCaused by: {c}")); cause = c.source(); }
        // The Debug form starts with the type's name: PaymentError { code: 3 }
        let debug = format!("{v:?}");
        let name: String = debug.chars().take_while(|c| c.is_alphanumeric() || *c == '_').collect();
        self.0.insert("@x".into(), json!(text));
        if !name.is_empty() { self.0.insert("exception.type".into(), json!(name)); }
    }
}

impl Fields<'_> {
    fn set(&mut self, f: &Field, v: Value) { let k = if f.name() == "message" { "@m" } else { f.name() }; self.0.insert(k.to_string(), v); }
}

impl<S: Subscriber + for<'a> LookupSpan<'a>> Layer<S> for ServerLayer {
    fn enabled(&self, m: &tracing_core::Metadata<'_>, _: Context<'_, S>) -> bool { m.is_span() || *m.level() <= self.shared.o.level }

    fn on_new_span(&self, a: &span::Attributes<'_>, id: &span::Id, ctx: Context<'_, S>) {
        let mut m = Map::new();
        a.record(&mut Fields(&mut m));
        if let Some(s) = ctx.span(id) { s.extensions_mut().insert(SpanFields(m)); }
    }

    fn on_record(&self, id: &span::Id, r: &span::Record<'_>, ctx: Context<'_, S>) {
        if let Some(s) = ctx.span(id) { if let Some(f) = s.extensions_mut().get_mut::<SpanFields>() { r.record(&mut Fields(&mut f.0)); } }
    }

    fn on_event(&self, event: &Event<'_>, ctx: Context<'_, S>) {
        let meta = event.metadata();
        // The HTTP client of the sender must not log into itself.
        if std::thread::current().name() == Some("log-sender") { return; }
        let mut e = self.shared.common.clone();
        if let Some(scope) = ctx.event_scope(event) { for s in scope.from_root() { if let Some(f) = s.extensions().get::<SpanFields>() { e.extend(f.0.clone()); } } }
        e.remove("@m");
        event.record(&mut Fields(&mut e));
        let level = match *meta.level() { Level::ERROR => "error", Level::WARN => "warn", Level::INFO => "info", Level::DEBUG => "debug", Level::TRACE => "trace" };
        e.insert("@t".into(), json!(now()));
        e.insert("@l".into(), json!(level));
        e.entry("@m").or_insert_with(|| json!(meta.name()));
        e.insert("logger".into(), json!(meta.target()));
        if *meta.level() == Level::ERROR {
            if let Some(f) = meta.file() { e.insert("code.file.path".into(), json!(f)); }
            if let Some(l) = meta.line() { e.insert("code.line.number".into(), json!(l)); }
            e.insert("code.function.name".into(), json!(meta.target()));
        }
        self.shared.put(e, false);
    }
}
