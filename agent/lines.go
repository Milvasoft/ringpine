package main

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"regexp"
	"strconv"
	"strings"
	"time"
	"unicode/utf8"
)

const (
	sevTrace, sevDebug, sevInfo, sevWarn, sevError, sevFatal = 1, 5, 9, 13, 17, 21

	maxLine     = 256 << 10 // birleşik kaydın da sınırı
	maxJoined   = 1000
	joinWait    = 300 * time.Millisecond
	joinGap     = 2 * time.Second // damgaları bu kadar ayrık satırlar aynı yığın izi değildir
	maxFields   = 64
	truncatedBy = " … [cut by ringpine-agent]"
)

var ansi = regexp.MustCompile("\x1b\\[[0-9;?]*[A-Za-z]")

func cleanLine(b []byte) string {
	b = bytes.TrimRight(b, "\r\n")
	if bytes.IndexByte(b, 0x1b) >= 0 {
		b = ansi.ReplaceAll(b, nil)
	}
	if !utf8.Valid(b) {
		b = bytes.ToValidUTF8(b, []byte("\uFFFD"))
	}
	if bytes.IndexByte(b, 0) >= 0 {
		b = bytes.ReplaceAll(b, []byte{0}, nil)
	}
	return string(b)
}

func severity(s string) int {
	s = strings.ToLower(strings.TrimSpace(s))
	switch s {
	case "trace", "trce", "verbose", "vrb", "finest", "finer", "10":
		return sevTrace
	case "debug", "dbug", "dbg", "fine", "20":
		return sevDebug
	case "info", "information", "informational", "inf", "notice", "log", "default", "30":
		return sevInfo
	case "warn", "warning", "wrn", "40":
		return sevWarn
	case "error", "err", "fail", "severe", "50":
		return sevError
	case "fatal", "critical", "crit", "ftl", "crt", "panic", "emerg", "emergency", "alert", "60":
		return sevFatal
	}
	return 0
}

// Düz metinde seviye satırın başında aranır: "2026-01-02 10:11:12 ERROR ...", "[warn]", "level=error", "fail: Kategori[0]".
var levelWords = map[string]bool{}

func init() {
	for _, w := range strings.Fields("TRACE DEBUG INFO INFORMATION NOTICE WARN WARNING ERROR ERR FATAL CRITICAL CRIT PANIC SEVERE EMERG ALERT trace debug info notice warn warning error fatal critical crit emerg alert") {
		levelWords[w] = true
	}
}

var levelKey = regexp.MustCompile(`(?i)\b(?:level|lvl|severity)=["']?([a-z]+)`)
var levelStart = regexp.MustCompile(`^(trce|dbug|info|warn|fail|crit): `)

func guessSeverity(line string) int {
	if len(line) > 4096 {
		line = line[:4096]
	}
	if len(line) > 6 && line[4] == ':' && levelStart.MatchString(line) {
		return severity(line[:4])
	}
	// Düzenli ifade satır başına mikrosaniyeler tutar; ancak adı geçiyorsa çalıştırılır
	if strings.IndexByte(line, '=') >= 0 && (strings.Contains(line, "evel=") || strings.Contains(line, "lvl=") || strings.Contains(line, "everity=") || strings.Contains(line, "LEVEL=")) {
		if m := levelKey.FindStringSubmatch(line); m != nil {
			if s := severity(m[1]); s > 0 {
				return s
			}
		}
	}
	head := line
	if len(head) > 80 {
		head = head[:80]
	}
	letter := func(c byte) bool { return c|0x20 >= 'a' && c|0x20 <= 'z' }
	for i := 0; i < len(head); i++ {
		if !letter(head[i]) {
			continue
		}
		from := i
		for i < len(head) && letter(head[i]) {
			i++
		}
		if i-from > 11 || !levelWords[head[from:i]] || i == len(head) && len(line) > i {
			continue
		}
		before, after := byte(0), byte(0)
		if from > 0 {
			before = head[from-1]
		}
		if i < len(head) {
			after = head[i]
		}
		if before != 0 && strings.IndexByte(" \t[|(<\"=:,", before) < 0 || after != 0 && strings.IndexByte(" \t])|>\":,", after) < 0 {
			continue
		}
		// Küçük harfli sözcük cümle içinde de geçer; ancak ayraçla çevriliyse seviyedir
		if head[from] < 'a' || before != ' ' && after != ' ' {
			return severity(head[from:i])
		}
	}
	return 0
}

var fieldRole = map[string]string{
	"level": "level", "severity": "level", "lvl": "level", "loglevel": "level", "log.level": "level", "@l": "level", "levelname": "level", "severitytext": "level",
	"message": "body", "msg": "body", "@m": "body", "body": "body", "@mt": "template", "messagetemplate": "template",
	"exception": "exception", "stack": "exception", "stacktrace": "exception", "stack_trace": "exception", "exc_info": "exception", "traceback": "exception", "@x": "exception", "exception.stacktrace": "exception", "error.stack": "exception", "err.stack": "exception",
	"err.message": "exmessage", "error.message": "exmessage", "exception.message": "exmessage", "err.type": "extype", "error.type": "extype", "exception.type": "extype",
	"trace_id": "trace", "traceid": "trace", "trace.id": "trace", "@tr": "trace", "span_id": "span", "spanid": "span", "span.id": "span", "@sp": "span",
	"time": "time", "timestamp": "time", "@timestamp": "time", "@t": "time", "ts": "time",
}

// Sunucu bu adları makine adı sayar; uygulamanın alanı makinenin adını ezmesin.
var hostKeys = map[string]bool{"host": true, "Host": true, "hostname": true, "MachineName": true, "host.name": true}

// parseJSON JSON satırını alanlarına ayırır. Zaman kaynağın damgasından alınır, satırdaki zaman alanı atılır.
func parseJSON(line string, r *record) bool {
	t := strings.TrimSpace(line)
	if len(t) < 2 || t[0] != '{' || t[len(t)-1] != '}' {
		return false
	}
	d := json.NewDecoder(strings.NewReader(t))
	d.UseNumber()
	var m map[string]any
	if d.Decode(&m) != nil || d.More() || len(m) == 0 {
		return false
	}
	var body, template string
	var walk func(prefix string, m map[string]any, depth int)
	walk = func(prefix string, m map[string]any, depth int) {
		for k, v := range m {
			key := prefix + k
			if sub, ok := v.(map[string]any); ok && depth < 5 {
				walk(key+".", sub, depth+1)
				continue
			}
			s, whole := scalar(v)
			if s == "" {
				continue
			}
			role := fieldRole[strings.ToLower(key)]
			switch role {
			case "level":
				if n := severity(s); n > 0 {
					r.Severity = n
					continue
				}
			case "body":
				if body == "" {
					body = s
					continue
				}
			case "template":
				template = s
				continue
			case "exception":
				if s != "true" && s != "false" {
					r.Attrs = append(r.Attrs, str("exception.stacktrace", clip(s)))
				}
				continue
			case "exmessage":
				key = "exception.message"
			case "extype":
				key = "exception.type"
			case "trace":
				if b, err := hex.DecodeString(s); err == nil && len(b) == 16 {
					r.Trace = b
					continue
				}
			case "span":
				if b, err := hex.DecodeString(s); err == nil && len(b) == 8 {
					r.Span = b
					continue
				}
			case "time":
				continue
			}
			if hostKeys[key] {
				key = "log." + key
			}
			if len(r.Attrs) < maxFields {
				r.Attrs = append(r.Attrs, kv{key, whole})
			}
		}
	}
	walk("", m, 0)
	if template != "" {
		if body == "" {
			body = template
		}
		r.Attrs = append(r.Attrs, str("message_template.text", template))
	}
	if body == "" {
		body = t
	}
	r.Body = clip(body)
	return true
}

func scalar(v any) (string, any) {
	switch x := v.(type) {
	case string:
		x = clip(x)
		return x, x
	case bool:
		return strconv.FormatBool(x), x
	case json.Number:
		if n, err := x.Int64(); err == nil {
			return x.String(), n
		}
		if f, err := x.Float64(); err == nil {
			return x.String(), f
		}
		return x.String(), x.String()
	case nil:
		return "", nil
	}
	b, _ := json.Marshal(v)
	return clip(string(b)), clip(string(b))
}

func clip(s string) string {
	if len(s) <= maxLine {
		return s
	}
	return strings.ToValidUTF8(s[:maxLine], "") + truncatedBy
}

// joiner bir akıştaki satırları kayıtlara çevirir; yığın izlerini ilk satırlarına ekler.
// Aynı anda tek kayıt bekler, böylece sıra ve konum hep ileri gider.
type joiner struct {
	emit func(*record) bool

	cur     *record
	key     string // yalnızca aynı anahtarın satırları birleşir (journal'da birim ve süreç)
	text    strings.Builder
	lines   int
	last    int64
	touched time.Time
	mode    byte // 'p' Python izi, 'g' Go paniği, '{' çok satırlı JSON
}

var exceptionHead = regexp.MustCompile(`^(?:Unhandled exception\. |Exception in thread .*|(?:[\w$]+\.)*[\w$]*(?:Exception|Error|Throwable)(?:: |$))`)
var stackLine = regexp.MustCompile(`(?m)^\s+(?:at |File "|/?\S+\.go:\d+)|^goroutine \d+ \[|^Traceback \(most recent`)

func (j *joiner) continues(line string, at int64) bool {
	if j.cur == nil || j.lines >= maxJoined || j.text.Len()+len(line) > maxLine || at-j.last > int64(joinGap) {
		return false
	}
	if line == "" {
		return j.mode == 'g' || j.mode == 'p'
	}
	first := j.text.String()
	switch {
	case j.mode == 'g':
		return true
	case line[0] == ' ' || line[0] == '\t':
		return true
	case j.mode == '{':
		return line[0] == '}' || line[0] == ']'
	case j.mode == 'p':
		// İzden sonraki girintisiz ilk satır hatanın kendisidir ve izi bitirir
		if strings.HasPrefix(line, "Traceback ") || strings.HasPrefix(line, "During handling of") || strings.HasPrefix(line, "The above exception") {
			return true
		}
		if last := first[strings.LastIndexByte(strings.TrimRight(first, "\n"), '\n')+1:]; strings.HasPrefix(last, " ") {
			return true
		}
		return false
	}
	for _, p := range []string{"Caused by: ", "Suppressed: ", "Traceback (most recent", "--- End of ", "   --- ", "at ", "goroutine "} {
		if strings.HasPrefix(line, p) {
			return true
		}
	}
	// "ERROR işlem başarısız" satırının hemen ardından gelen hata adı
	return j.lines == 1 && (strings.Contains(line, "Exception") || strings.Contains(line, "Error") || strings.Contains(line, "Throwable")) &&
		exceptionHead.MatchString(line) && guessSeverity(first) >= sevWarn
}

func (j *joiner) add(line, key string, r *record) bool {
	if key == j.key && j.continues(line, r.Time) {
		j.text.WriteByte('\n')
		j.text.WriteString(line)
		j.lines++
		j.last, j.touched, j.cur.Pos = r.Time, time.Now(), r.Pos
		if strings.HasPrefix(line, "Traceback ") {
			j.mode = 'p'
		} else if strings.HasPrefix(line, "goroutine ") {
			j.mode = 'g'
		}
		return true
	}
	if !j.flush() {
		return false
	}
	if strings.TrimSpace(line) == "" {
		// Boş satır kayıt olmaz; konumu sonraki kayıt taşır
		return true
	}
	if parseJSON(line, r) {
		if r.Severity == 0 {
			r.Severity = sevInfo
		}
		return j.emit(r)
	}
	j.cur, j.key, j.lines, j.last, j.touched, j.mode = r, key, 1, r.Time, time.Now(), 0
	j.text.Reset()
	j.text.WriteString(clip(line))
	switch {
	case strings.HasPrefix(line, "Traceback "):
		j.mode = 'p'
	case strings.HasPrefix(line, "panic: ") || strings.HasPrefix(line, "fatal error: ") || strings.HasPrefix(line, "goroutine "):
		j.mode = 'g'
	case line == "{" || line == "[":
		j.mode = '{'
	}
	return true
}

func (j *joiner) idle() bool {
	return j.cur == nil || time.Since(j.touched) < joinWait || j.flush()
}

func (j *joiner) flush() bool {
	r := j.cur
	if r == nil {
		return true
	}
	j.cur = nil
	text := strings.TrimRight(j.text.String(), "\n ")
	if j.mode == '{' && parseJSON(text, r) {
		if r.Severity == 0 {
			r.Severity = sevInfo
		}
		return j.emit(r)
	}
	guessed := guessSeverity(text)
	// .NET konsolu: ilk satır "fail: Kategori[0]", ileti altı boşluk içeride
	if head, rest, ok := strings.Cut(text, "\n"); ok && levelStart.MatchString(head) && strings.HasPrefix(rest, "      ") {
		name := head[6:]
		if i := strings.LastIndexByte(name, '['); i > 0 {
			name = name[:i]
		}
		r.Attrs = append(r.Attrs, str("logger", name))
		text = strings.ReplaceAll(rest[6:], "\n      ", "\n")
	}
	r.Body = text
	if j.lines > 1 && stackLine.MatchString(text) || j.mode == 'g' || j.mode == 'p' {
		head, rest, _ := strings.Cut(text, "\n")
		stack := rest
		if exceptionHead.MatchString(head) || strings.HasPrefix(strings.TrimSpace(rest), "at ") || j.mode != 0 && !strings.HasPrefix(rest, "Traceback") {
			stack = text
		}
		// Python'da hatanın adı son satırdadır
		if lines := strings.Split(text, "\n"); strings.HasPrefix(head, "Traceback ") {
			head = lines[len(lines)-1]
		}
		r.Body = head
		r.Attrs = append(r.Attrs, str("exception.stacktrace", stack))
		if guessed == 0 {
			guessed = sevError
		}
		if j.mode == 'g' {
			guessed = sevFatal
		}
	}
	if guessed > 0 {
		r.Severity = guessed
	} else if r.Severity == 0 {
		r.Severity = sevInfo
	}
	return j.emit(r)
}
