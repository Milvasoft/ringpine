# Ringpine for Ruby

[Ringpine](https://github.com/Milvasoft/ringpine) is an open-source log server that shows what broke, not only the lines that mention it. Install with `gem install ringpine-client`.

```ruby
require "ringpine_client"

log = RingpineClient::Logger.new("http://localhost:8080", "YOUR_KEY", service: "checkout")
log.info("Order {OrderId} created", OrderId: 4412)
log.error("Payment failed", exception: e)

# Rails, config/environments/production.rb
config.logger = ActiveSupport::TaggedLogging.new(log)
```

It is a subclass of Ruby's own `Logger`. The last lines are sent when the process exits. After a fork (Puma, Unicorn, Sidekiq) each process sends its own lines.
