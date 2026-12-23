package main

import (
	"encoding/json"
	"os"
	"path/filepath"
	"sync"
	"time"
)

// position bir kaynağın teslim edilmiş son satırıdır. Konteynerde damga ve o damgadaki satır sayısı,
// dosyada konum ve dosyanın ilk baytlarının özeti, journal'da imleç kullanılır.
type position struct {
	Key    string `json:"-"`
	Time   int64  `json:"t,omitempty"`
	Same   int    `json:"n,omitempty"`
	Offset int64  `json:"o,omitempty"`
	Head   string `json:"h,omitempty"`
	HeadN  int    `json:"l,omitempty"`
	Cursor string `json:"c,omitempty"`
	Seen   int64  `json:"s"`
}

type state struct {
	mu    sync.Mutex
	path  string
	dirty bool
	start int64 // tanınmayan konteynerin logları bu andan başlar: önceki çalışmanın sonu, ilk çalışmada şimdi
	data  struct {
		Alive     int64               `json:"alive"` // ajanın en son çalıştığı an
		Positions map[string]position `json:"positions"`
	}
}

const forgetAfter = 30 * 24 * time.Hour

func openState(dir string) *state {
	s := &state{}
	if dir != "" {
		s.path = filepath.Join(dir, "state.json")
		if b, err := os.ReadFile(s.path); err == nil {
			if err := json.Unmarshal(b, &s.data); err != nil {
				logf("the saved positions are damaged, logs continue from now: %v", err)
			}
		}
	}
	if s.start = s.data.Alive; s.start == 0 {
		s.start = time.Now().UnixNano()
	}
	if s.data.Positions == nil {
		s.data.Positions = map[string]position{}
	}
	return s
}

func (s *state) get(key string) (position, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	p, ok := s.data.Positions[key]
	p.Key = key
	return p, ok
}

func (s *state) set(p position) {
	s.mu.Lock()
	p.Seen = time.Now().Unix()
	s.data.Positions[p.Key], s.dirty = p, true
	s.mu.Unlock()
}

// touch duran ama hâlâ var olan kaynağın konumunu unutulmaktan korur.
func (s *state) touch(key string) {
	s.mu.Lock()
	if p, ok := s.data.Positions[key]; ok && time.Now().Unix()-p.Seen > 86400 {
		p.Seen = time.Now().Unix()
		s.data.Positions[key], s.dirty = p, true
	}
	s.mu.Unlock()
}

func (s *state) save() {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.path == "" || !s.dirty && time.Now().UnixNano()-s.data.Alive < int64(time.Minute) {
		return
	}
	s.data.Alive = time.Now().UnixNano()
	for k, p := range s.data.Positions {
		if time.Now().Unix()-p.Seen > int64(forgetAfter/time.Second) {
			delete(s.data.Positions, k)
		}
	}
	b, _ := json.Marshal(s.data)
	if err := writeFile(s.path, b); err != nil {
		logf("cannot save the positions: %v", err)
		return
	}
	s.dirty = false
}

// writeFile önce yan dosyaya yazar: elektrik kesilse bile yerinde ya eskisi ya yenisi durur.
func writeFile(path string, b []byte) error {
	tmp := path + ".tmp"
	f, err := os.OpenFile(tmp, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o600)
	if err != nil {
		return err
	}
	_, err = f.Write(b)
	if err == nil {
		err = f.Sync()
	}
	if e := f.Close(); err == nil {
		err = e
	}
	if err == nil {
		err = os.Rename(tmp, path)
	}
	if err != nil {
		os.Remove(tmp)
	}
	return err
}
