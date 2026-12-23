// Shared scenario, see sdks/e2e/run.mjs
use tracing_subscriber::prelude::*;

#[derive(Debug)]
struct PaymentError;
impl std::fmt::Display for PaymentError { fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result { f.write_str("card was refused") } }
impl std::error::Error for PaymentError {}

fn main() {
    let a: Vec<String> = std::env::args().collect();
    let mut o = ringpine_client::Options::new(&a[1], &a[2], &a[3]);
    o.env = Some("e2e".into());
    o.version = Some("1.0.0".into());
    let (layer, guard) = o.build();
    tracing_subscriber::registry().with(layer).init();
    let span = tracing::info_span!("orders", Run = a[4].as_str());
    span.in_scope(|| {
        for i in 0..a[5].parse::<u32>().unwrap() { tracing::info!(OrderId = i, "Order {i} created"); }
        tracing::warn!(Sku = "SKU-1", "Stock is low for SKU-1");
        let e = PaymentError;
        tracing::error!(OrderId = 7, error = &e as &dyn std::error::Error, "Payment failed for 7");
    });
    drop(guard);
}
