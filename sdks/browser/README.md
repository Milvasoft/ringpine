# Ringpine for the browser

```js
import { init } from '@ringpine-app/browser'
const log = init({ url: 'https://logs.example.com', key: 'YOUR_BROWSER_KEY', service: 'shop-web' })
log.warn('Coupon {Code} was refused', { Code: 'WINTER' })
```

Uncaught errors and unhandled rejections are recorded by themselves (`captureErrors: false` turns this off), at most 50 of them per page view.

The key is visible to every visitor. Create a separate key with the scope "send" for the browser, so you can delete it alone. A sending key cannot read anything.
