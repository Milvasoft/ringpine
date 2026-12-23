package main

import (
	"strings"
	"testing"
	"time"
)

func join(lines ...string) (out []*record) {
	j := joiner{emit: func(r *record) bool { out = append(out, r); return true }}
	for i, l := range lines {
		j.add(l, "", &record{Time: int64(i) * 1000})
	}
	j.flush()
	return
}

func attr(r *record, key string) string {
	for _, a := range r.Attrs {
		if a.Key == key {
			s, _ := a.Val.(string)
			return s
		}
	}
	return ""
}

func TestJoinsStackTraces(t *testing.T) {
	for name, c := range map[string]struct {
		lines []string
		want  []string // kayıtların gövdeleri
		stack string   // ilk kaydın izinde geçmesi gereken son satır
		sev   int
	}{
		"java": {[]string{"2026-01-02 10:00:00 ERROR order failed", "java.lang.IllegalStateException: no stock", "\tat a.B.c(B.java:3)", "Caused by: java.io.IOException: x", "\t... 3 more", "INFO next"},
			[]string{"2026-01-02 10:00:00 ERROR order failed", "INFO next"}, "... 3 more", sevError},
		"dotnet": {[]string{"System.InvalidOperationException: broken", "   at Shop.Pay() in /src/Pay.cs:line 9", "   --- End of inner exception stack trace ---", "   at Shop.Run()", "ok"},
			[]string{"System.InvalidOperationException: broken", "ok"}, "Shop.Run()", sevError},
		"python": {[]string{"ERROR:root:job failed", "Traceback (most recent call last):", `  File "a.py", line 1, in <module>`, "    x()", "ValueError: bad", "INFO:root:next"},
			[]string{"ERROR:root:job failed", "INFO:root:next"}, "ValueError: bad", sevError},
		"python alone": {[]string{"Traceback (most recent call last):", `  File "a.py", line 1, in <module>`, "ValueError: bad", "", "done"},
			[]string{"ValueError: bad", "done"}, "ValueError: bad", sevError},
		"go": {[]string{"panic: boom", "", "goroutine 1 [running]:", "main.main()", "\t/src/main.go:5 +0x1d", "exit status 2"},
			[]string{"panic: boom"}, "main.go:5", sevFatal},
		"node": {[]string{"TypeError: x is not a function", "    at run (/app/a.js:1:2)", "server ready"},
			[]string{"TypeError: x is not a function", "server ready"}, "a.js:1:2", sevError},
		"net console": {[]string{"fail: Shop.Orders[12]", "      Payment refused", "      System.Exception: no", "         at Shop.Pay()", "info: Shop[0]", "      Ready"},
			[]string{"Payment refused", "Ready"}, "at Shop.Pay()", sevError},
		"plain lines stay apart": {[]string{"one", "two", "Error: not joined to a normal line"}, []string{"one", "two", "Error: not joined to a normal line"}, "", sevInfo},
	} {
		got := join(c.lines...)
		var bodies []string
		for _, r := range got {
			bodies = append(bodies, r.Body)
		}
		if strings.Join(bodies, "|") != strings.Join(c.want, "|") {
			t.Errorf("%s: %q", name, bodies)
			continue
		}
		if s := attr(got[0], "exception.stacktrace"); !strings.Contains(s, c.stack) || c.stack == "" && s != "" {
			t.Errorf("%s: stack %q", name, s)
		}
		if got[0].Severity != c.sev {
			t.Errorf("%s: severity %d", name, got[0].Severity)
		}
	}
	if r := join("fail: Shop.Orders[12]", "      Payment refused")[0]; attr(r, "logger") != "Shop.Orders" || r.Severity != sevError {
		t.Errorf("%+v", r)
	}
}

func TestJoinLimits(t *testing.T) {
	var out []*record
	j := joiner{emit: func(r *record) bool { out = append(out, r); return true }}
	j.add("Error: a", "", &record{})
	j.add("  at late", "", &record{Time: int64(3 * time.Second)})
	if len(out) != 1 {
		t.Error("lines far apart in time were joined")
	}
	j.flush()
	out = nil
	j.add("first", "", &record{})
	for range 5000 {
		j.add(" "+strings.Repeat("x", 200), "", &record{})
	}
	j.flush()
	for _, r := range out {
		if len(r.Body) > maxLine+100 {
			t.Errorf("a record of %d bytes", len(r.Body))
		}
	}
	if len(out) < 4 {
		t.Errorf("%d records", len(out))
	}
	out = nil
	j.add("a", "unit1", &record{})
	j.add("  b", "unit2", &record{})
	if j.flush(); len(out) != 2 {
		t.Error("lines of two sources were joined")
	}
}

func TestReadsJSON(t *testing.T) {
	r := &record{}
	if !parseJSON(`{"time":"x","level":40,"msg":"slow","host":"shop.example","traceId":"0af7651916cd43dd8448eb211c80319c","req":{"ms":12.5,"ok":true,"n":9007199254740993},"tags":["a"]}`, r) {
		t.Fatal("not read")
	}
	m := map[string]any{}
	for _, a := range r.Attrs {
		m[a.Key] = a.Val
	}
	if r.Body != "slow" || r.Severity != sevWarn || len(r.Trace) != 16 || m["req.ms"] != 12.5 || m["req.ok"] != true || m["req.n"] != int64(9007199254740993) || m["tags"] != `["a"]` || m["log.host"] != "shop.example" || m["host"] != nil || m["time"] != nil {
		t.Errorf("%+v %v", r, m)
	}
	r = &record{}
	parseJSON(`{"@t":"x","@mt":"User {Id}","@l":"Error","@x":"System.Exception: a\n   at B","Id":5}`, r)
	if r.Body != "User {Id}" || r.Severity != sevError || attr(r, "message_template.text") != "User {Id}" || !strings.Contains(attr(r, "exception.stacktrace"), "at B") {
		t.Errorf("%+v", r)
	}
	for _, x := range []string{"{not json}", "{}", "[1]", `{"a":1} {"b":2}`} {
		if parseJSON(x, &record{}) {
			t.Errorf("accepted %s", x)
		}
	}
	if got := join("{", `  "level": "warn",`, `  "message": "pretty"`, "}", "after"); len(got) != 2 || got[0].Body != "pretty" || got[0].Severity != sevWarn {
		t.Errorf("%+v", got)
	}
}

func TestSeverityOfPlainText(t *testing.T) {
	for line, want := range map[string]int{
		"2026-01-02 10:00:00,123 WARN  [main] x": sevWarn, "[error] 12#12: *3 open() failed": sevError, `time=1 level=debug msg="x"`: sevDebug,
		"E0102 nothing": 0, "there was no error here": 0, "ERROR: relation does not exist": sevError, "2026/01/02 [crit] x": sevFatal, "fail: A[0]": sevError, "Information about errors": 0,
	} {
		if got := guessSeverity(line); got != want {
			t.Errorf("%q: %d", line, got)
		}
	}
	if s := cleanLine([]byte("\x1b[31mred\x1b[0m\xff\r\n")); s != "red\uFFFD" {
		t.Errorf("%q", s)
	}
}

func BenchmarkPlainLine(b *testing.B) {
	j := joiner{emit: func(*record) bool { return true }}
	line := []byte("2026-01-02 10:11:12.123 INFO  [http-nio-8080-exec-1] com.example.shop.OrderController : order 8812 accepted for customer 17 in 42 ms\n")
	b.ReportAllocs()
	for i := range b.N {
		j.add(cleanLine(line), "", &record{Time: int64(i)})
	}
}
