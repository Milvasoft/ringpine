# Shared scenario, see sdks/e2e/run.mjs
require_relative "lib/ringpine_client"
url, key, service, run, n = ARGV
def failing_payment = raise(ArgumentError, "card was refused")
log = RingpineClient::Logger.new(url, key, service: service, env: "e2e", version: "1.0.0")
n.to_i.times { |i| log.info("Order {OrderId} created", OrderId: i, Run: run) }
log.warn("Stock is low for {Sku}", Sku: "SKU-1", Run: run)
begin
  failing_payment
rescue ArgumentError => e
  log.error("Payment failed for {OrderId}", OrderId: 7, exception: e, Run: run)
end
# no close: at_exit sends the last lines
