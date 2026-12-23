// Shared scenario, see sdks/e2e/run.mjs
package main

import (
	"errors"
	"fmt"
	"log/slog"
	"os"
	"strconv"

	ringpine "github.com/Milvasoft/ringpine/sdks/go"
)

func failingPayment() error { return errors.New("card was refused") }

func main() {
	a := os.Args
	n, _ := strconv.Atoi(a[5])
	h := ringpine.NewHandler(ringpine.Options{URL: a[1], Key: a[2], Service: a[3], Env: "e2e", Version: "1.0.0"})
	defer h.Close()
	log := slog.New(h).With("Run", a[4])
	for i := 0; i < n; i++ {
		log.Info(fmt.Sprintf("Order %d created", i), "OrderId", i)
	}
	log.Warn("Stock is low for SKU-1", "Sku", "SKU-1")
	log.Error("Payment failed for 7", "OrderId", 7, "err", failingPayment())
}
