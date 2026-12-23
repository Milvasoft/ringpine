package main

import (
	"encoding/binary"
	"math"
	"time"
)

// OTLP protobuf yazıcısı. Yalnızca kullanılan alanlar vardır; numaralar opentelemetry-proto tanımındandır.

type kv struct {
	Key string
	Val any // string, bool, int64, float64
}

func str(k, v string) kv { return kv{k, v} }

type point struct {
	Attrs []kv
	Value float64
	Whole bool // tam sayı olarak gönder
}

type metric struct {
	Name, Unit string
	Counter    bool // birikimli, yalnızca artan toplam
	Points     []point
}

type resourceMetrics struct {
	Attrs   []kv
	Start   time.Time // sayaçların başladığı an
	Metrics []metric
}

type record struct {
	Time     int64 // unix ns
	Severity int
	Body     string
	Attrs    []kv
	Trace    []byte
	Span     []byte
	Res      *resource
	Pos      *position // bu kayıt teslim edilince kaynağın ulaştığı yer
}

type resource struct{ Attrs []kv }

func (r *record) size() int {
	n := len(r.Body) + 64
	for _, a := range r.Attrs {
		n += len(a.Key) + 16
		if s, ok := a.Val.(string); ok {
			n += len(s)
		}
	}
	return n
}

func putTag(b []byte, field, wire int) []byte { return binary.AppendUvarint(b, uint64(field<<3|wire)) }
func putUint(b []byte, field int, v uint64) []byte {
	return binary.AppendUvarint(putTag(b, field, 0), v)
}
func putFixed(b []byte, field int, v uint64) []byte {
	return binary.LittleEndian.AppendUint64(putTag(b, field, 1), v)
}
func putString(b []byte, field int, s string) []byte {
	return append(binary.AppendUvarint(putTag(b, field, 2), uint64(len(s))), s...)
}

// putMessage içeriği yerinde yazar, sonra uzunluğu araya sokar; ara tampon gerekmez.
func putMessage(b []byte, field int, body func([]byte) []byte) []byte {
	b = putTag(b, field, 2)
	at := len(b)
	b = body(b)
	n := len(b) - at
	var l [binary.MaxVarintLen64]byte
	w := binary.PutUvarint(l[:], uint64(n))
	b = append(b, l[:w]...)
	copy(b[at+w:], b[at:at+n])
	copy(b[at:], l[:w])
	return b
}

func putAttr(b []byte, field int, a kv) []byte {
	return putMessage(b, field, func(b []byte) []byte {
		b = putString(b, 1, a.Key)
		return putMessage(b, 2, func(b []byte) []byte {
			switch v := a.Val.(type) {
			case string:
				return putString(b, 1, v)
			case bool:
				if v {
					return putUint(b, 2, 1)
				}
				return putUint(b, 2, 0)
			case int64:
				return putUint(b, 3, uint64(v))
			case float64:
				return putFixed(b, 4, math.Float64bits(v))
			}
			return b
		})
	})
}

func putResource(b []byte, attrs []kv) []byte {
	return putMessage(b, 1, func(b []byte) []byte {
		for _, a := range attrs {
			b = putAttr(b, 1, a)
		}
		return b
	})
}

func putScope(b []byte) []byte {
	return putMessage(b, 1, func(b []byte) []byte { return putString(putString(b, 1, "ringpine-agent"), 2, version) })
}

func encodeMetrics(all []resourceMetrics, at time.Time) []byte {
	b := make([]byte, 0, 8192)
	now := uint64(at.UnixNano())
	for _, rm := range all {
		if len(rm.Metrics) == 0 {
			continue
		}
		b = putMessage(b, 1, func(b []byte) []byte {
			b = putResource(b, rm.Attrs)
			return putMessage(b, 2, func(b []byte) []byte {
				b = putScope(b)
				for i := range rm.Metrics {
					m := &rm.Metrics[i]
					points := func(b []byte) []byte {
						for _, p := range m.Points {
							b = putMessage(b, 1, func(b []byte) []byte {
								if m.Counter && !rm.Start.IsZero() {
									b = putFixed(b, 2, uint64(rm.Start.UnixNano()))
								}
								b = putFixed(b, 3, now)
								if p.Whole {
									b = putFixed(b, 6, uint64(int64(p.Value)))
								} else {
									b = putFixed(b, 4, math.Float64bits(p.Value))
								}
								for _, a := range p.Attrs {
									b = putAttr(b, 7, a)
								}
								return b
							})
						}
						if m.Counter {
							b = putUint(putUint(b, 2, 2), 3, 1)
						}
						return b
					}
					b = putMessage(b, 2, func(b []byte) []byte {
						b = putString(putString(b, 1, m.Name), 3, m.Unit)
						if m.Counter {
							return putMessage(b, 7, points)
						}
						return putMessage(b, 5, points)
					})
				}
				return b
			})
		})
	}
	return b
}

func encodeLogs(recs []*record) []byte {
	b := make([]byte, 0, 64<<10)
	observed := uint64(time.Now().UnixNano())
	var order []*resource
	groups := map[*resource][]*record{}
	for _, r := range recs {
		if _, ok := groups[r.Res]; !ok {
			order = append(order, r.Res)
		}
		groups[r.Res] = append(groups[r.Res], r)
	}
	for _, res := range order {
		b = putMessage(b, 1, func(b []byte) []byte {
			b = putResource(b, res.Attrs)
			return putMessage(b, 2, func(b []byte) []byte {
				b = putMessage(b, 1, func(b []byte) []byte { return b })
				for _, r := range groups[res] {
					b = putMessage(b, 2, func(b []byte) []byte {
						b = putFixed(b, 1, uint64(r.Time))
						b = putUint(b, 2, uint64(r.Severity))
						b = putMessage(b, 5, func(b []byte) []byte { return putString(b, 1, r.Body) })
						for _, a := range r.Attrs {
							b = putAttr(b, 6, a)
						}
						if len(r.Trace) == 16 {
							b = append(binary.AppendUvarint(putTag(b, 9, 2), 16), r.Trace...)
						}
						if len(r.Span) == 8 {
							b = append(binary.AppendUvarint(putTag(b, 10, 2), 8), r.Span...)
						}
						return putFixed(b, 11, observed)
					})
				}
				return b
			})
		})
	}
	return b
}
