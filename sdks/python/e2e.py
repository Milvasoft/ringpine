# Shared scenario, see sdks/e2e/run.mjs
import logging
import sys

from ringpine_client import RingpineHandler

_, url, key, service, run, n = sys.argv
h = RingpineHandler(url, key, service=service, env="e2e", version="1.0.0")
h.addFilter(lambda r: setattr(r, "Run", run) or True)
logging.basicConfig(level=logging.INFO, handlers=[h])
log = logging.getLogger("shop.orders")


def failing_payment():
    raise ValueError("card was refused")


for i in range(int(n)):
    log.info("Order %s created", i, extra={"OrderId": i})
log.warning("Stock is low for %s", "SKU-1")
try:
    failing_payment()
except ValueError:
    log.exception("Payment failed for %s", 7, extra={"OrderId": 7})
# no close(): logging does it when the interpreter exits
