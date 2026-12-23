package main

import (
	"os"
	"strconv"
	"testing"
)

func TestJournalLines(t *testing.T) {
	l := &journalLogs{c: &config{HostName: "h", ContainerLogs: true, Units: newFilter("", "cron")}, st: openState(""), res: map[string]*resource{}}
	read := func(s string) (*record, string, string, bool) { return l.parse([]byte(s)) }
	r, key, text, ok := read(`{"__CURSOR":"s=1;i=2","__REALTIME_TIMESTAMP":"1700000000123456","PRIORITY":"3","_SYSTEMD_UNIT":"nginx.service","SYSLOG_IDENTIFIER":"nginx","_PID":"12","MESSAGE":"failed"}`)
	if !ok || text != "failed" || key != "nginx/12" || r.Severity != sevError || r.Time != 1700000000123456000 || r.Pos.Cursor != "s=1;i=2" || r.Res.Attrs[0].Val != "nginx" {
		t.Errorf("%+v %q %q", r, key, text)
	}
	if _, _, text, _ := read(`{"__CURSOR":"a","__REALTIME_TIMESTAMP":"1","SYSLOG_IDENTIFIER":"kernel","MESSAGE":[104,105,27,91,49,109]}`); text != "hi" {
		t.Errorf("%q", text)
	}
	// Seçilmeyen satır da konumu ilerletir
	for _, s := range []string{
		`{"__CURSOR":"b","__REALTIME_TIMESTAMP":"1","_SYSTEMD_UNIT":"ringpine-agent.service","MESSAGE":"own"}`,
		`{"__CURSOR":"b","__REALTIME_TIMESTAMP":"1","_PID":"` + strconv.Itoa(os.Getpid()) + `","MESSAGE":"own"}`,
		`{"__CURSOR":"b","__REALTIME_TIMESTAMP":"1","CONTAINER_ID":"abc","MESSAGE":"from docker"}`,
		`{"__CURSOR":"b","__REALTIME_TIMESTAMP":"1","_SYSTEMD_UNIT":"cron.service","MESSAGE":"left out"}`,
		`{"__CURSOR":"b","__REALTIME_TIMESTAMP":"1","MESSAGE":null}`,
	} {
		if r, _, text, ok := read(s); !ok || text != "" || r.Pos.Cursor != "b" {
			t.Errorf("%s: %q", s, text)
		}
	}
	if _, _, _, ok := read("not json"); ok {
		t.Error("read a broken line")
	}
}
