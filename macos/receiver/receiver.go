package main

import (
	"context"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"mime"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"
)

const (
	sessionLimit = 6 * time.Hour
	idleLimit    = 2 * time.Minute
)

// Messages are written only to the parent app's private pipe.
type event struct {
	Type     string       `json:"type"`
	ID       string       `json:"id,omitempty"`
	Code     string       `json:"code,omitempty"`
	IP       string       `json:"ip,omitempty"`
	Port     int          `json:"port,omitempty"`
	Pin      string       `json:"pin,omitempty"`
	Key      string       `json:"key,omitempty"`
	Count    int          `json:"count,omitempty"`
	Total    int64        `json:"total,omitempty"`
	Saved    int          `json:"saved,omitempty"`
	Received int64        `json:"received,omitempty"`
	Speed    float64      `json:"speed,omitempty"`
	Sender   string       `json:"sender,omitempty"`
	Result   string       `json:"result,omitempty"`
	Message  string       `json:"message,omitempty"`
	Phones   []readyPhone `json:"phones,omitempty"`
	Path     string       `json:"path,omitempty"`
}

type command struct {
	Type   string   `json:"type"`
	ID     string   `json:"id"`
	Accept bool     `json:"accept"`
	Paths  []string `json:"paths"`
}

type permission struct {
	id       string
	decision chan bool
}

type transfer struct {
	token      string
	ctx        context.Context
	cancel     context.CancelFunc
	files      []item
	sender     string
	total      int64
	saved      int
	received   int64
	uploading  bool
	finished   bool
	expiry     time.Time
	lastIO     time.Time
	firstIO    time.Time
	lastReport time.Time
	timer      *time.Timer
}

type receiver struct {
	mu        sync.Mutex
	folder    string
	stateDir  string
	pin       string
	emit      func(event)
	closed    bool
	pending   *permission
	current   *transfer
	pairs     []string
	nextPair  time.Time
	qr        string
	qrExpiry  time.Time
	phones    map[string]readyPhone
	outbound  *outbound
	preparing *outgoingPrep
}

func newReceiver(folder, stateDir, pin string, emit func(event)) (*receiver, error) {
	record, err := os.ReadFile(filepath.Join(stateDir, "phone.txt"))
	if err != nil && !errors.Is(err, os.ErrNotExist) {
		return nil, err
	}
	r := &receiver{folder: folder, stateDir: stateDir, pin: pin, emit: emit, phones: make(map[string]readyPhone)}
	parts := strings.Split(string(record), "\n")
	if len(parts) >= 2 && parts[0] == pin {
		for _, verifier := range parts[1:] {
			if hexOfLength(verifier, 64) && len(r.pairs) < 16 {
				r.pairs = append(r.pairs, strings.ToUpper(verifier))
			}
		}
	}
	return r, nil
}

func (r *receiver) handler() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("POST /pair", r.handlePair)
	mux.HandleFunc("POST /offer", r.handleOffer)
	mux.HandleFunc("PUT /files/{index}", r.handleUpload)
	mux.HandleFunc("GET /status", r.handleStatus)
	mux.HandleFunc("DELETE /session", r.handleCancel)
	r.outgoingRoutes(mux)
	return mux
}

func equalSecret(left, right string) bool {
	return subtle.ConstantTimeCompare([]byte(left), []byte(right)) == 1
}

func bearer(req *http.Request) string {
	key, ok := strings.CutPrefix(req.Header.Get("Authorization"), "Bearer ")
	if !ok || !hexOfLength(key, 64) {
		return ""
	}
	return key
}

func readJSON(w http.ResponseWriter, req *http.Request, max int64, target any) bool {
	mediaType, _, err := mime.ParseMediaType(req.Header.Get("Content-Type"))
	if err != nil || mediaType != "application/json" {
		return false
	}
	response := http.NewResponseController(w)
	_ = response.SetReadDeadline(time.Now().Add(15 * time.Second))
	defer response.SetReadDeadline(time.Time{})
	body, err := io.ReadAll(io.LimitReader(req.Body, max+1))
	return err == nil && int64(len(body)) <= max && json.Unmarshal(body, target) == nil
}

func replyJSON(w http.ResponseWriter, value any) {
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	_ = json.NewEncoder(w).Encode(value)
}

// All state transitions and their UI messages are serialized by mu. File data
// and the wait for the user stay outside it.
func (r *receiver) busyLocked() bool {
	return r.pending != nil || (r.current != nil && (!r.current.finished || r.current.uploading)) ||
		r.preparing != nil || (r.outbound != nil && (!r.outbound.done || r.outbound.reading))
}

func (r *receiver) promptLocked(request event) *permission {
	p := &permission{id: secret(), decision: make(chan bool, 1)}
	r.pending = p
	request.ID = p.id
	r.emit(request)
	return p
}

func awaitDecision(ctx context.Context, prompt *permission) bool {
	select {
	case yes := <-prompt.decision:
		return yes && ctx.Err() == nil
	case <-ctx.Done():
		return false
	}
}

func (r *receiver) clearPromptLocked(p *permission) {
	if r.pending == p {
		r.pending = nil
		r.emit(event{Type: "promptEnded", ID: p.id})
	}
}

func (r *receiver) handlePair(w http.ResponseWriter, req *http.Request) {
	var body struct{ Verifier string }
	if !readJSON(w, req, 1024, &body) || !hexOfLength(body.Verifier, 64) {
		w.WriteHeader(http.StatusBadRequest)
		return
	}
	ctx, cancel := context.WithTimeout(req.Context(), 60*time.Second)
	defer cancel()
	r.mu.Lock()
	if r.closed || r.busyLocked() {
		r.mu.Unlock()
		w.WriteHeader(http.StatusConflict)
		return
	}
	if time.Now().Before(r.nextPair) {
		r.mu.Unlock()
		w.WriteHeader(http.StatusTooManyRequests)
		return
	}
	r.nextPair = time.Now().Add(4 * time.Second)
	p := r.promptLocked(event{Type: "pair", Code: pairCode(r.pin, body.Verifier)})
	r.mu.Unlock()
	yes := awaitDecision(ctx, p)
	r.mu.Lock()
	defer r.mu.Unlock()
	defer r.clearPromptLocked(p)
	if !yes || ctx.Err() != nil || r.closed || r.pending != p {
		w.WriteHeader(http.StatusForbidden)
		return
	}
	verifier := strings.ToUpper(body.Verifier)
	next := make([]string, 0, len(r.pairs)+1)
	for _, current := range r.pairs {
		if current != verifier {
			next = append(next, current)
		}
	}
	next = append(next, verifier)
	if len(next) > 16 {
		next = next[len(next)-16:]
	}
	if err := writePrivate(filepath.Join(r.stateDir, "phone.txt"), []byte(r.pin+"\n"+strings.Join(next, "\n"))); err != nil {
		r.emit(event{Type: "notice", Message: "Не удалось сохранить сопряжение. Проверьте права на папку приложения."})
		w.WriteHeader(http.StatusInsufficientStorage)
		return
	}
	r.pairs = next
	w.WriteHeader(http.StatusOK)
}

func (r *receiver) authorizedOfferLocked(key string) bool {
	return key != "" && (r.pairedLocked(key) || (time.Now().Before(r.qrExpiry) && equalSecret(r.qr, key)))
}

func (r *receiver) pairedLocked(key string) bool {
	if key == "" {
		return false
	}
	hash := hashHex([]byte(key))
	matched := 0
	for _, verifier := range r.pairs {
		matched |= subtle.ConstantTimeCompare([]byte(verifier), []byte(hash))
	}
	return matched == 1
}

func (r *receiver) handleOffer(w http.ResponseWriter, req *http.Request) {
	key := bearer(req)
	r.mu.Lock()
	authorized := r.authorizedOfferLocked(key)
	r.mu.Unlock()
	if !authorized {
		w.WriteHeader(http.StatusUnauthorized)
		return
	}
	var body offer
	if !readJSON(w, req, 1<<20, &body) {
		w.WriteHeader(http.StatusBadRequest)
		return
	}
	total, valid := body.validate()
	if !valid {
		w.WriteHeader(http.StatusBadRequest)
		return
	}
	if !body.Manual {
		w.WriteHeader(http.StatusForbidden)
		return
	}
	ctx, cancel := context.WithTimeout(req.Context(), 80*time.Second)
	defer cancel()
	r.mu.Lock()
	if r.closed || r.busyLocked() {
		r.mu.Unlock()
		w.WriteHeader(http.StatusConflict)
		return
	}
	if !r.authorizedOfferLocked(key) {
		r.mu.Unlock()
		w.WriteHeader(http.StatusUnauthorized)
		return
	}
	p := r.promptLocked(event{Type: "offer", Count: len(body.Files), Total: total, Sender: body.sender()})
	r.mu.Unlock()
	yes := awaitDecision(ctx, p)

	r.mu.Lock()
	defer r.mu.Unlock()
	defer r.clearPromptLocked(p)
	if !yes || ctx.Err() != nil || r.closed || r.pending != p {
		w.WriteHeader(http.StatusForbidden)
		return
	}
	if !r.authorizedOfferLocked(key) {
		w.WriteHeader(http.StatusUnauthorized)
		return
	}
	if err := os.MkdirAll(r.folder, 0700); err != nil {
		r.emit(event{Type: "notice", Message: "Не удалось открыть папку сохранения. Выберите другую папку в меню."})
		w.WriteHeader(http.StatusInsufficientStorage)
		return
	}
	if equalSecret(key, r.qr) {
		r.qr = ""
	}
	now := time.Now()
	sctx, stop := context.WithCancel(context.Background())
	s := &transfer{
		token: secret(), ctx: sctx, cancel: stop, files: body.Files, total: total, sender: body.sender(),
		expiry: now.Add(sessionLimit), lastIO: now,
	}
	r.current = s
	s.timer = time.AfterFunc(idleLimit, func() { r.expire(s) })
	r.emit(event{Type: "started", Count: len(s.files), Total: s.total})
	replyJSON(w, map[string]string{"token": s.token})
}

func (r *receiver) activeLocked(key string) *transfer {
	s := r.current
	if key == "" || s == nil || !equalSecret(s.token, key) ||
		s.ctx.Err() != nil || !time.Now().Before(s.expiry) {
		return nil
	}
	return s
}

func (r *receiver) handleStatus(w http.ResponseWriter, req *http.Request) {
	r.mu.Lock()
	defer r.mu.Unlock()
	s := r.activeLocked(bearer(req))
	if s == nil {
		w.WriteHeader(http.StatusUnauthorized)
		return
	}
	replyJSON(w, struct {
		Saved    int     `json:"saved"`
		Progress float64 `json:"progress"`
	}{s.saved, float64(s.received) / float64(s.total)})
}

func (r *receiver) handleCancel(w http.ResponseWriter, req *http.Request) {
	r.mu.Lock()
	defer r.mu.Unlock()
	s := r.activeLocked(bearer(req))
	if s == nil {
		w.WriteHeader(http.StatusUnauthorized)
		return
	}
	r.finishLocked(s, "cancelled")
	w.WriteHeader(http.StatusOK)
}

func (r *receiver) expire(s *transfer) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if s.finished {
		return
	}
	until := min(time.Until(s.expiry), time.Until(s.lastIO.Add(idleLimit)))
	if until > 0 {
		s.timer.Reset(until)
		return
	}
	r.finishLocked(s, "timeout")
}

func (r *receiver) finishLocked(s *transfer, result string) {
	if s == nil || s.finished {
		return
	}
	s.finished = true
	s.timer.Stop()
	if result != "complete" {
		s.cancel()
	}
	r.emit(event{
		Type: "finished", Count: len(s.files), Saved: s.saved,
		Total: s.total, Received: s.received, Result: result,
	})
}

func (r *receiver) control(c command) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.closed {
		return
	}
	switch c.Type {
	case "decision":
		if p := r.pending; p != nil && p.id == c.ID {
			select {
			case p.decision <- c.Accept:
			default:
			}
		}
	case "cancel":
		r.finishLocked(r.current, "cancelled")
	case "outgoingPhones":
		r.emit(event{Type: "outgoingPhones", Phones: r.onlinePhonesLocked()})
	case "outgoingSend":
		r.sendOutboundLocked(c)
	case "outgoingCancel":
		r.stopOutboundLocked()
	case "qr":
		if !r.busyLocked() {
			r.qr = secret()
			r.qrExpiry = time.Now().Add(2 * time.Minute)
			r.emit(event{Type: "qr", Key: r.qr})
		}
	case "forget":
		if r.busyLocked() {
			return
		}
		err := os.Remove(filepath.Join(r.stateDir, "phone.txt"))
		if err != nil && !errors.Is(err, os.ErrNotExist) {
			r.emit(event{Type: "notice", Message: "Не удалось удалить сопряжение."})
			return
		}
		r.pairs, r.qr = nil, ""
		clear(r.phones)
		r.emit(event{Type: "notice", Message: "Сопряжение удалено."})
	}
}

func (r *receiver) stop() {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.closed = true
	if p := r.pending; p != nil {
		select {
		case p.decision <- false:
		default:
		}
		r.clearPromptLocked(p)
	}
	r.finishLocked(r.current, "cancelled")
	r.stopOutboundLocked()
}

func (r *receiver) handleUpload(w http.ResponseWriter, req *http.Request) {
	r.mu.Lock()
	s := r.activeLocked(bearer(req))
	if s == nil {
		r.mu.Unlock()
		w.WriteHeader(http.StatusUnauthorized)
		return
	}
	// The iPhone sends files in manifest order, with decimal indices.
	if s.finished || s.uploading || req.PathValue("index") != strconv.Itoa(s.saved) {
		r.mu.Unlock()
		w.WriteHeader(http.StatusConflict)
		return
	}
	file := s.files[s.saved]
	if req.ContentLength != file.Size ||
		req.Header.Get("Content-Type") != "application/octet-stream" {
		r.mu.Unlock()
		w.WriteHeader(http.StatusBadRequest)
		return
	}
	s.uploading = true
	if s.firstIO.IsZero() {
		s.firstIO = time.Now()
	}
	r.mu.Unlock()

	status := r.save(w, req, s, file)
	r.mu.Lock()
	defer r.mu.Unlock()
	s.uploading = false
	if status != http.StatusOK {
		r.finishLocked(s, "failed")
		w.WriteHeader(status)
		return
	}
	if !s.finished {
		r.reportLocked(s, time.Now())
	}
	replyJSON(w, map[string]int{"saved": s.saved})
}

func (r *receiver) reportLocked(s *transfer, now time.Time) {
	s.lastReport = now
	r.emit(event{
		Type: "progress", Count: len(s.files), Total: s.total, Saved: s.saved,
		Received: s.received, Speed: float64(s.received) / max(0.1, now.Sub(s.firstIO).Seconds()),
	})
}

func (r *receiver) save(w http.ResponseWriter, req *http.Request, s *transfer, file item) int {
	out, err := os.CreateTemp(r.folder, ".nuvio-*.part")
	if err != nil {
		return http.StatusInsufficientStorage
	}
	defer os.Remove(out.Name())
	defer out.Close()
	digest := sha256.New()
	headLimit := 512
	if file.Ext == "iso" {
		headLimit = 65536
	}
	header := make([]byte, 0, headLimit)
	block := make([]byte, 128*1024)
	response := http.NewResponseController(w)
	stopRead := context.AfterFunc(s.ctx, func() { _ = response.SetReadDeadline(time.Now()) })
	defer func() {
		if stopRead() {
			_ = response.SetReadDeadline(time.Time{})
		}
	}()
	for remaining := file.Size; remaining > 0; {
		_ = response.SetReadDeadline(time.Now().Add(30 * time.Second))
		if s.ctx.Err() != nil || req.Context().Err() != nil {
			return http.StatusConflict
		}
		n, readErr := io.ReadFull(req.Body, block[:min(int64(len(block)), remaining)])
		if readErr != nil {
			return http.StatusConflict
		}
		header = append(header, block[:min(n, headLimit-len(header))]...)
		digest.Write(block[:n])
		if _, err := out.Write(block[:n]); err != nil {
			return http.StatusInsufficientStorage
		}
		remaining -= int64(n)
		now := time.Now()
		r.mu.Lock()
		if s.finished {
			r.mu.Unlock()
			return http.StatusConflict
		}
		s.received += int64(n)
		s.lastIO = now
		if now.Sub(s.lastReport) >= 250*time.Millisecond {
			r.reportLocked(s, now)
		}
		r.mu.Unlock()
	}
	expected, _ := hex.DecodeString(file.Hash)
	if !validHeader(header, file) || subtle.ConstantTimeCompare(digest.Sum(nil), expected) != 1 {
		return http.StatusUnprocessableEntity
	}
	if err := out.Sync(); err != nil {
		return http.StatusInsufficientStorage
	}
	if err := out.Close(); err != nil {
		return http.StatusInsufficientStorage
	}

	r.mu.Lock()
	defer r.mu.Unlock()
	if s.finished || req.Context().Err() != nil || !time.Now().Before(s.expiry) {
		return http.StatusConflict
	}
	fallback := "NuvioDrop_" + time.Now().Format("20060102_150405") + "_" + secret()[:12]
	destination, err := commitFile(out.Name(), r.folder, safeName(file, fallback))
	if err != nil {
		return http.StatusInsufficientStorage
	}
	if err := recordReceived(r.stateDir, destination, s.sender, file.Size); err != nil {
		r.emit(event{Type: "notice", Message: "Файл сохранён, но журнал недавних файлов недоступен."})
	}
	r.emit(event{Type: "fileSaved", Path: destination})
	s.saved++
	s.lastIO = time.Now()
	if s.saved == len(s.files) {
		r.finishLocked(s, "complete")
	}
	return http.StatusOK
}
