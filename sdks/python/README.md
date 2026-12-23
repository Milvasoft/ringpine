# Ringpine for Python

[Ringpine](https://github.com/Milvasoft/ringpine) is an open-source log server that shows what broke, not only the lines that mention it. Install with `pip install ringpine-client`.

```python
import logging
from ringpine_client import RingpineHandler

logging.basicConfig(level=logging.INFO, handlers=[RingpineHandler("http://localhost:8080", "YOUR_KEY", service="checkout")])
logging.info("Order %s created", 4412)
logging.info("Order created", extra={"OrderId": 4412})
```

Works with everything that uses `logging` (Django, Flask, FastAPI, Celery). No dependencies. The last lines are sent when the interpreter exits. After a fork (gunicorn, Celery) each process sends its own lines.
