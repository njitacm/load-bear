package main

import (
	"crypto/hmac"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"os"
	"regexp"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"time"
	"unicode/utf8"
)

type apiError struct {
	status int
	msg    string
}

func (e apiError) Error() string        { return e.msg }
func fail(status int, msg string) error { return apiError{status, msg} }
func must(e error) {
	if e != nil {
		panic(e)
	}
}

var idRE = regexp.MustCompile(`^[1-9][0-9]*$`)
var expRE = regexp.MustCompile(`^[0-9]+$`)
var sigRE = regexp.MustCompile(`^[0-9a-f]{64}$`)
var cityRE = regexp.MustCompile(`^[a-z]+(-[a-z]+)*$`)
var startsRE = regexp.MustCompile(`^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}Z$`)

func parseID(s, msg string) (int64, error) {
	if !idRE.MatchString(s) {
		return 0, fail(400, msg)
	}
	v, e := strconv.ParseInt(s, 10, 64)
	if e != nil {
		return 0, fail(400, msg)
	}
	return v, nil
}
func auth(r *http.Request, secret []byte) (int64, error) {
	a := r.Header.Get("Authorization")
	if !strings.HasPrefix(a, "Bearer ") {
		return 0, fail(401, "missing token")
	}
	p := strings.Split(a[7:], ".")
	bad := fail(401, "invalid token")
	if len(p) != 3 || !idRE.MatchString(p[0]) || !expRE.MatchString(p[1]) || !sigRE.MatchString(p[2]) {
		return 0, bad
	}
	uid, e := strconv.ParseInt(p[0], 10, 64)
	if e != nil {
		return 0, bad
	}
	m := hmac.New(sha256.New, secret)
	m.Write([]byte(p[0] + "." + p[1]))
	sig, _ := hex.DecodeString(p[2])
	if !hmac.Equal(m.Sum(nil), sig) {
		return 0, bad
	}
	exp, e := strconv.ParseInt(p[1], 10, 64)
	if e != nil || exp <= time.Now().Unix() {
		return 0, bad
	}
	return uid, nil
}

type event struct {
	ID        int64  `json:"id"`
	Title     string `json:"title"`
	City      string `json:"city"`
	Starts    string `json:"starts_at"`
	Capacity  int64  `json:"capacity"`
	Attending int64  `json:"attending"`
	Seats     int64  `json:"seats_left"`
	Host      string `json:"host"`
}
type cachedEvent struct {
	event
	encoded []byte
	detail  []byte
}
type pageKey struct {
	city         string
	after, limit int64
}
type service struct {
	mu     sync.Mutex
	db     *database
	secret []byte
	counts map[int64]int64
	events map[int64]*cachedEvent
	pages  map[pageKey][]int64
}

const eventLimit = 65536
const pageLimit = 2048
const cols = "e.id,e.title,e.city,e.starts_at,e.capacity,u.handle"
const from = " FROM events e JOIN users u ON u.id=e.host_id"

func (s *service) loadCounts() error {
	r, e := s.db.query("SELECT event_id,count(*) FROM tickets GROUP BY event_id")
	if e != nil {
		return e
	}
	defer r.close()
	for {
		ok, e := r.next()
		if e != nil {
			return e
		}
		if !ok {
			return nil
		}
		s.counts[r.i(0)] = r.i(1)
	}
}
func (s *service) getEvent(id int64) (*cachedEvent, error) {
	if v := s.events[id]; v != nil {
		return v, nil
	}
	r, e := s.db.query("SELECT "+cols+from+" WHERE e.id=?", id)
	if e != nil {
		return nil, e
	}
	defer r.close()
	ok, e := r.next()
	if e != nil {
		return nil, e
	}
	if !ok {
		return nil, fail(404, "event not found")
	}
	v := &cachedEvent{event: event{ID: r.i(0), Title: r.s(1), City: r.s(2), Starts: r.s(3), Capacity: r.i(4), Host: r.s(5)}}
	if len(s.events) >= eventLimit {
		clear(s.events)
	}
	s.events[id] = v
	return v, nil
}
func (s *service) encode(v *cachedEvent) []byte {
	if v.encoded == nil {
		v.Attending = s.counts[v.ID]
		v.Seats = v.Capacity - v.Attending
		v.encoded, _ = json.Marshal(v.event)
	}
	return v.encoded
}
func (s *service) invalidate(id int64) {
	if v := s.events[id]; v != nil {
		v.encoded = nil
		v.detail = nil
	}
}
func (s *service) detail(id int64) ([]byte, error) {
	v, e := s.getEvent(id)
	if e != nil {
		return nil, e
	}
	if v.detail != nil {
		return v.detail, nil
	}
	r, e := s.db.query("SELECT u.handle FROM tickets t JOIN users u ON u.id=t.user_id WHERE t.event_id=? ORDER BY t.id DESC LIMIT 5", id)
	if e != nil {
		return nil, e
	}
	defer r.close()
	recent := make([]string, 0, 5)
	for {
		ok, e := r.next()
		if e != nil {
			return nil, e
		}
		if !ok {
			break
		}
		recent = append(recent, r.s(0))
	}
	b := s.encode(v)
	out := append([]byte(`{"event":`), b[:len(b)-1]...)
	out = append(out, `,"recent_attendees":`...)
	j, _ := json.Marshal(recent)
	out = append(out, j...)
	out = append(out, '}', '}')
	v.detail = out
	return out, nil
}
func (s *service) page(k pageKey) ([]byte, error) {
	ids, hit := s.pages[k]
	if !hit {
		var args []any
		var where []string
		if k.after != 0 {
			v, e := s.getEvent(k.after)
			if e != nil {
				if a, ok := e.(apiError); ok && a.status == 404 {
					return nil, fail(400, "invalid cursor")
				}
				return nil, e
			}
			where = append(where, "(starts_at,id)>(?,?)")
			args = append(args, v.Starts, v.ID)
		}
		if k.city != "" {
			where = append(where, "city=?")
			args = append(args, k.city)
		}
		sql := "SELECT id FROM events"
		if len(where) > 0 {
			sql += " WHERE " + strings.Join(where, " AND ")
		}
		sql += " ORDER BY starts_at,id LIMIT ?"
		args = append(args, k.limit)
		r, e := s.db.query(sql, args...)
		if e != nil {
			return nil, e
		}
		defer r.close()
		ids = make([]int64, 0, k.limit)
		for {
			ok, e := r.next()
			if e != nil {
				return nil, e
			}
			if !ok {
				break
			}
			ids = append(ids, r.i(0))
		}
		if len(s.pages) >= pageLimit {
			clear(s.pages)
		}
		s.pages[k] = ids
	}
	out := make([]byte, 0, 128+len(ids)*220)
	out = append(out, `{"events":[`...)
	for i, id := range ids {
		v, e := s.getEvent(id)
		if e != nil {
			return nil, e
		}
		if i > 0 {
			out = append(out, ',')
		}
		out = append(out, s.encode(v)...)
	}
	out = append(out, `],"next_after":`...)
	if int64(len(ids)) == k.limit {
		out = strconv.AppendInt(out, ids[len(ids)-1], 10)
	} else {
		out = append(out, "null"...)
	}
	return append(out, '}'), nil
}
func (s *service) tickets(uid int64) ([]byte, error) {
	r, e := s.db.query("SELECT t.id,t.created_at,t.event_id FROM tickets t JOIN events e ON e.id=t.event_id WHERE t.user_id=? ORDER BY e.starts_at,e.id LIMIT 50", uid)
	if e != nil {
		return nil, e
	}
	defer r.close()
	out := make([]byte, 0, 8192)
	out = append(out, `{"tickets":[`...)
	first := true
	for {
		ok, e := r.next()
		if e != nil {
			return nil, e
		}
		if !ok {
			break
		}
		v, e := s.getEvent(r.i(2))
		if e != nil {
			return nil, e
		}
		if !first {
			out = append(out, ',')
		}
		first = false
		out = append(out, `{"ticket_id":`...)
		out = strconv.AppendInt(out, r.i(0), 10)
		out = append(out, `,"created_at":`...)
		j, _ := json.Marshal(r.s(1))
		out = append(out, j...)
		out = append(out, `,"event":`...)
		out = append(out, s.encode(v)...)
		out = append(out, '}')
	}
	return append(out, ']', '}'), nil
}
func (s *service) hasTicket(uid, id int64) (bool, error) {
	r, e := s.db.query("SELECT 1 FROM tickets WHERE user_id=? AND event_id=?", uid, id)
	if e != nil {
		return false, e
	}
	defer r.close()
	return r.next()
}
func (s *service) reserve(uid, id int64) (bool, error) {
	v, e := s.getEvent(id)
	if e != nil {
		return false, e
	}
	exists, e := s.hasTicket(uid, id)
	if e != nil || exists {
		return false, e
	}
	if s.counts[id] >= v.Capacity {
		return false, fail(409, "event is full")
	}
	if e = s.db.exec("BEGIN IMMEDIATE"); e != nil {
		return false, e
	}
	committed := false
	defer func() {
		if !committed {
			_ = s.db.exec("ROLLBACK")
		}
	}() // capacity and membership rechecked by SQLite inside the transaction
	e = s.db.exec("INSERT INTO tickets(user_id,event_id) SELECT ?,? WHERE (SELECT count(*) FROM tickets WHERE event_id=?) < (SELECT capacity FROM events WHERE id=?) ON CONFLICT(user_id,event_id) DO NOTHING", uid, id, id, id)
	if e != nil {
		return false, e
	}
	if s.db.changes() != 1 {
		exists, e = s.hasTicket(uid, id)
		if e != nil {
			return false, e
		}
		if exists {
			return false, nil
		}
		return false, fail(409, "event is full")
	}
	if e = s.db.exec("COMMIT"); e != nil {
		return false, e
	}
	committed = true
	s.counts[id]++
	s.invalidate(id)
	return true, nil
}
func (s *service) cancel(uid, id int64) (bool, error) {
	if _, e := s.getEvent(id); e != nil {
		return false, e
	}
	exists, e := s.hasTicket(uid, id)
	if e != nil || !exists {
		return false, e
	}
	if e = s.db.exec("DELETE FROM tickets WHERE user_id=? AND event_id=?", uid, id); e != nil {
		return false, e
	}
	removed := s.db.changes() == 1
	if removed {
		s.counts[id]--
		s.invalidate(id)
	}
	return removed, nil
}

type createInput struct {
	title, city, starts string
	capacity            int64
}

func parseCreate(r *http.Request) (createInput, error) {
	var x createInput
	raw, e := io.ReadAll(io.LimitReader(r.Body, 16385))
	if e != nil || len(raw) > 16384 {
		return x, fail(400, "malformed json")
	}
	var m map[string]json.RawMessage
	if json.Unmarshal(raw, &m) != nil || m == nil {
		return x, fail(400, "malformed json")
	}
	if json.Unmarshal(m["title"], &x.title) != nil {
		return x, fail(400, "invalid title")
	}
	x.title = strings.TrimSpace(x.title)
	if n := utf8.RuneCountInString(x.title); n < 1 || n > 120 {
		return x, fail(400, "invalid title")
	}
	if json.Unmarshal(m["city"], &x.city) != nil || len(x.city) > 32 || !cityRE.MatchString(x.city) {
		return x, fail(400, "invalid city")
	}
	if json.Unmarshal(m["starts_at"], &x.starts) != nil || !startsRE.MatchString(x.starts) {
		return x, fail(400, "invalid starts_at")
	}
	if json.Unmarshal(m["capacity"], &x.capacity) != nil || x.capacity < 1 || x.capacity > 10000 {
		return x, fail(400, "invalid capacity")
	}
	return x, nil
}
func (s *service) create(uid int64, x createInput) ([]byte, error) {
	if e := s.db.exec("INSERT INTO events(host_id,title,city,starts_at,capacity) VALUES(?,?,?,?,?)", uid, x.title, x.city, x.starts, x.capacity); e != nil {
		return nil, e
	}
	id := s.db.lastID()
	clear(s.pages)
	return s.detail(id)
}
func (s *service) handle(r *http.Request) (int, []byte) {
	status, b, e := s.route(r)
	if e != nil {
		if a, ok := e.(apiError); ok {
			status = a.status
			b, _ = json.Marshal(map[string]string{"error": a.msg})
		} else {
			log.Print(e)
			status = 500
			b = []byte(`{"error":"internal error"}`)
		}
	}
	return status, b
}
func (s *service) route(r *http.Request) (int, []byte, error) {
	p := r.URL.Path
	m := r.Method
	var uid, id int64
	var e error
	var x createInput
	var k pageKey
	kind := ""
	switch {
	case p == "/healthz" && m == "GET":
		kind = "health"
	case p == "/events" && m == "GET":
		kind = "page"
		q := r.URL.Query()
		k = pageKey{city: q.Get("city"), limit: 20}
		if a := q.Get("limit"); a != "" {
			k.limit, e = parseID(a, "invalid limit")
			if e != nil || k.limit > 50 {
				return 0, nil, fail(400, "invalid limit")
			}
		}
		if a := q.Get("after"); a != "" {
			k.after, e = parseID(a, "invalid cursor")
			if e != nil {
				return 0, nil, e
			}
		}
	case p == "/events" && m == "POST":
		kind = "create"
		uid, e = auth(r, s.secret)
		if e != nil {
			return 0, nil, e
		}
		x, e = parseCreate(r)
		if e != nil {
			return 0, nil, e
		}
	case p == "/me/tickets" && m == "GET":
		kind = "tickets"
		uid, e = auth(r, s.secret)
		if e != nil {
			return 0, nil, e
		}
	default:
		parts := strings.Split(p, "/")
		if len(parts) == 3 && parts[1] == "events" && parts[2] != "" && m == "GET" {
			kind = "detail"
			id, e = parseID(parts[2], "invalid event id")
		} else if len(parts) == 4 && parts[1] == "events" && parts[2] != "" && parts[3] == "rsvp" && (m == "PUT" || m == "DELETE") {
			kind = m
			uid, e = auth(r, s.secret)
			if e != nil {
				return 0, nil, e
			}
			id, e = parseID(parts[2], "invalid event id")
		} else {
			return 0, nil, fail(404, "not found")
		}
		if e != nil {
			return 0, nil, e
		}
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	switch kind {
	case "health":
		if e = s.db.exec("SELECT 1"); e != nil {
			b, _ := json.Marshal(map[string]any{"ok": false, "error": e.Error()})
			return 503, b, nil
		}
		return 200, []byte(`{"ok":true}`), nil
	case "page":
		b, e := s.page(k)
		return 200, b, e
	case "detail":
		b, e := s.detail(id)
		return 200, b, e
	case "tickets":
		b, e := s.tickets(uid)
		return 200, b, e
	case "create":
		b, e := s.create(uid, x)
		return 201, b, e
	case "PUT":
		created, e := s.reserve(uid, id)
		if e != nil {
			return 0, nil, e
		}
		status := 200
		if created {
			status = 201
		}
		return status, []byte(fmt.Sprintf(`{"event_id":%d,"attending":true,"created":%t}`, id, created)), nil
	case "DELETE":
		removed, e := s.cancel(uid, id)
		if e != nil {
			return 0, nil, e
		}
		return 200, []byte(fmt.Sprintf(`{"event_id":%d,"attending":false,"removed":%t}`, id, removed)), nil
	}
	return 0, nil, fail(404, "not found")
}
func main() {
	runtime.GOMAXPROCS(1)
	path := os.Getenv("SQLITE_PATH")
	secret := os.Getenv("TOKEN_SECRET")
	if path == "" || secret == "" {
		log.Fatal("SQLITE_PATH and TOKEN_SECRET required")
	}
	d, e := openDB(path)
	must(e)
	for _, p := range []string{"PRAGMA journal_mode=WAL", "PRAGMA synchronous=NORMAL", "PRAGMA busy_timeout=10000", "PRAGMA foreign_keys=ON", "PRAGMA cache_size=-32768", "PRAGMA mmap_size=268435456", "PRAGMA temp_store=MEMORY"} {
		must(d.exec(p))
	}
	s := &service{db: d, secret: []byte(secret), counts: make(map[int64]int64), events: make(map[int64]*cachedEvent), pages: make(map[pageKey][]int64)}
	must(s.loadCounts())
	host := os.Getenv("HOST")
	if host == "" {
		host = "127.0.0.1"
	}
	port := os.Getenv("PORT")
	if port == "" {
		port = "3000"
	}
	addr := net.JoinHostPort(host, port)
	log.Printf("listening on %s", addr)
	log.Fatal(s.serve(addr))
}
