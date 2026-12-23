//go:build !windows

package main

import (
	"context"
	"strconv"

	"github.com/shirou/gopsutil/v4/sensors"
)

func temperatures(ctx context.Context) (out []heat) {
	all, _ := sensors.TemperaturesWithContext(ctx) // okunamayan tek bir algılayıcı da hata döndürür, kalanı geçerlidir
	seen := map[string]int{}
	for _, t := range all {
		if t.Temperature <= 0 || t.Temperature > 150 || len(out) >= 64 {
			continue
		}
		name := t.SensorKey
		if seen[name]++; seen[name] > 1 {
			name += "_" + strconv.Itoa(seen[name])
		}
		out = append(out, heat{name, t.Temperature})
	}
	return
}
