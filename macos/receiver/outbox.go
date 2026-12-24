package main

import (
	"context"
	"crypto/sha256"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"time"
	"unicode"
)

type readyPhone struct {
	ID   string    `json:"id"`
	Name string    `json:"name"`
	Ends time.Time `json:"-"`
}

type outboundFile struct {
	path  string
	info  os.FileInfo
	entry item
}

type outbound struct {
	id, phone, name string
	files           []outboundFile
	total, bytes    int64
	savedBytes      int64
	next, read      int
	reading, done   bool
	start, last     time.Time
	expiry          time.Time
	timer           *time.Timer
}

type outgoingPrep struct{ stop context.CancelFunc }

func (r *receiver) outgoingRoutes(mux *http.ServeMux) {
	mux.HandleFunc("POST /pull/open", r.registerPhone)
	mux.HandleFunc("DELETE /pull/open", r.leavePhone)
	mux.HandleFunc("POST /pull/{id}/accept", r.acceptOutgoing)
	mux.HandleFunc("GET /pull/{id}/{index}", r.download)
	mux.HandleFunc("POST /pull/{id}/{index}/saved", r.confirmSaved)
	mux.HandleFunc("DELETE /pull/{id}", r.cancelOutgoing)
}

func (r *receiver) pullPhoneLocked(w http.ResponseWriter, req *http.Request) string {
	w.Header().Set("Cache-Control", "no-store")
	key := bearer(req)
	if !r.pairedLocked(key) {
		w.WriteHeader(http.StatusUnauthorized)
		return ""
	}
	if r.closed {
		w.WriteHeader(http.StatusServiceUnavailable)
		return ""
	}
	return hashHex([]byte(key))
}

func (r *receiver) onlinePhonesLocked() []readyPhone {
	now := time.Now()
	available := make([]readyPhone, 0, len(r.phones))
	for id, phone := range r.phones {
		if !now.Before(phone.Ends) {
			delete(r.phones, id)
			continue
		}
		available = append(available, phone)
	}
	return available
}

func (r *receiver) registerPhone(w http.ResponseWriter, req *http.Request) {
	var body struct{ Name, Platform string }
	if !readJSON(w, req, 1024, &body) || strings.TrimSpace(body.Name) == "" || len([]rune(body.Name)) > 64 ||
		strings.IndexFunc(body.Name, unicode.IsControl) >= 0 || (body.Platform != "ios" && body.Platform != "android") {
		w.WriteHeader(http.StatusBadRequest)
		return
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	who := r.pullPhoneLocked(w, req)
	if who == "" {
		return
	}
	r.onlinePhonesLocked()
	if _, known := r.phones[who]; !known && len(r.phones) >= 16 {
		w.WriteHeader(http.StatusConflict)
		return
	}
	r.phones[who] = readyPhone{ID: who, Name: body.Name, Ends: time.Now().Add(12 * time.Second)}
	var offer any
	if batch := r.outbound; batch != nil && batch.phone == who && !batch.done && batch.start.IsZero() {
		items := make([]item, len(batch.files))
		for i, file := range batch.files {
			items[i] = file.entry
		}
		offer = map[string]any{"id": batch.id, "files": items}
	}
	replyJSON(w, map[string]any{"offer": offer})
}

func (r *receiver) leavePhone(w http.ResponseWriter, req *http.Request) {
	r.mu.Lock()
	defer r.mu.Unlock()
	who := r.pullPhoneLocked(w, req)
	if who == "" {
		return
	}
	delete(r.phones, who)
	if batch := r.outbound; batch != nil && batch.phone == who {
		r.finishOutboundLocked(batch, "cancelled")
	}
	w.WriteHeader(http.StatusOK)
}

func (r *receiver) pullBatchLocked(w http.ResponseWriter, req *http.Request) *outbound {
	who := r.pullPhoneLocked(w, req)
	if who == "" {
		return nil
	}
	batch := r.outbound
	if batch == nil || batch.phone != who || req.PathValue("id") != batch.id {
		w.WriteHeader(http.StatusNotFound)
		return nil
	}
	return batch
}

func (r *receiver) acceptOutgoing(w http.ResponseWriter, req *http.Request) {
	r.mu.Lock()
	defer r.mu.Unlock()
	batch := r.pullBatchLocked(w, req)
	if batch == nil {
		return
	}
	if batch.done {
		w.WriteHeader(http.StatusConflict)
		return
	}
	if batch.start.IsZero() {
		batch.start, batch.last = time.Now(), time.Now()
		r.emit(event{Type: "outgoingStarted", Count: len(batch.files), Total: batch.total, Sender: batch.name})
	}
	w.WriteHeader(http.StatusOK)
}

func (r *receiver) cancelOutgoing(w http.ResponseWriter, req *http.Request) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if batch := r.pullBatchLocked(w, req); batch != nil {
		r.finishOutboundLocked(batch, "cancelled")
		w.WriteHeader(http.StatusOK)
	}
}

func (r *receiver) confirmSaved(w http.ResponseWriter, req *http.Request) {
	r.mu.Lock()
	defer r.mu.Unlock()
	batch := r.pullBatchLocked(w, req)
	if batch == nil {
		return
	}
	index, err := strconv.Atoi(req.PathValue("index"))
	if err != nil || index < 0 || index >= len(batch.files) || batch.start.IsZero() {
		w.WriteHeader(http.StatusConflict)
		return
	}
	if index < batch.next {
		replyJSON(w, map[string]int{"saved": batch.next})
		return
	}
	if batch.done || index != batch.next || batch.read != index {
		w.WriteHeader(http.StatusConflict)
		return
	}
	batch.next++
	batch.last = time.Now()
	batch.savedBytes += batch.files[index].entry.Size
	batch.bytes = batch.savedBytes
	if batch.next == len(batch.files) {
		r.finishOutboundLocked(batch, "complete")
	}
	replyJSON(w, map[string]int{"saved": batch.next})
}

func (r *receiver) download(w http.ResponseWriter, req *http.Request) {
	r.mu.Lock()
	batch := r.pullBatchLocked(w, req)
	if batch == nil {
		r.mu.Unlock()
		return
	}
	index, err := strconv.Atoi(req.PathValue("index"))
	if err != nil || batch.done || batch.reading || batch.start.IsZero() || batch.next != index {
		r.mu.Unlock()
		w.WriteHeader(http.StatusConflict)
		return
	}
	batch.reading, batch.read = true, -1
	file := batch.files[index]
	base := batch.savedBytes
	r.mu.Unlock()
	defer func() {
		r.mu.Lock()
		batch.reading = false
		r.mu.Unlock()
	}()

	source, err := os.Open(file.path)
	if err != nil {
		w.WriteHeader(http.StatusConflict)
		return
	}
	defer source.Close()
	info, err := source.Stat()
	if err != nil || !os.SameFile(info, file.info) || info.Size() != file.entry.Size || !info.ModTime().Equal(file.info.ModTime()) {
		w.WriteHeader(http.StatusConflict)
		return
	}
	w.Header().Set("Content-Type", "application/octet-stream")
	w.Header().Set("Content-Length", strconv.FormatInt(file.entry.Size, 10))
	response := http.NewResponseController(w)
	defer response.SetWriteDeadline(time.Time{})
	buffer := make([]byte, 128*1024)
	var count int64
	var lastReport time.Time
	for count < file.entry.Size {
		if req.Context().Err() != nil {
			return
		}
		n, readErr := source.Read(buffer[:min(int64(len(buffer)), file.entry.Size-count)])
		if n == 0 && readErr != nil {
			return
		}
		r.mu.Lock()
		if batch.done {
			r.mu.Unlock()
			return
		}
		if count+int64(n) == file.entry.Size {
			batch.read = index
		}
		r.mu.Unlock()
		_ = response.SetWriteDeadline(time.Now().Add(15 * time.Second))
		written, writeErr := w.Write(buffer[:n])
		if writeErr != nil || written != n {
			r.mu.Lock()
			if batch.next == index {
				batch.read = -1
			}
			r.mu.Unlock()
			return
		}
		count += int64(n)
		r.mu.Lock()
		if !batch.done && batch.next == index {
			now := time.Now()
			batch.last, batch.bytes = now, base+count
			if now.Sub(lastReport) >= 120*time.Millisecond {
				r.emit(event{Type: "outgoingProgress", Received: batch.bytes, Saved: batch.next,
					Total: batch.total, Speed: float64(batch.bytes) / max(.1, now.Sub(batch.start).Seconds()-4.8)})
				lastReport = now
			}
		}
		r.mu.Unlock()
	}
	if count == 0 {
		r.mu.Lock()
		batch.read = index
		r.mu.Unlock()
	}
}

func prepareOutbound(ctx context.Context, paths []string) ([]outboundFile, int64, error) {
	var total int64
	files := make([]outboundFile, 0, len(paths))
	buffer := make([]byte, 128*1024)
	for _, path := range paths {
		if err := ctx.Err(); err != nil {
			return nil, 0, err
		}
		name := filepath.Base(path)
		info, err := os.Stat(path)
		if err != nil || !info.Mode().IsRegular() || info.Size() > 64<<30 || len([]rune(name)) > 255 {
			return nil, 0, fmt.Errorf("не удалось подготовить %s", name)
		}
		sum, err := hashOutbound(ctx, buffer, path, info)
		if err != nil {
			return nil, 0, fmt.Errorf("не удалось прочитать %s: %w", name, err)
		}
		total += info.Size()
		files = append(files, outboundFile{path: path, info: info,
			entry: item{Name: name, Ext: strings.ToLower(strings.TrimPrefix(filepath.Ext(name), ".")), Size: info.Size(), Hash: sum}})
	}
	return files, total, nil
}

func hashOutbound(ctx context.Context, buffer []byte, path string, info os.FileInfo) (string, error) {
	source, err := os.Open(path)
	if err != nil {
		return "", err
	}
	defer source.Close()
	hash := sha256.New()
	var size int64
	for {
		if err := ctx.Err(); err != nil {
			return "", err
		}
		n, err := source.Read(buffer[:min(int64(len(buffer)), info.Size()-size+1)])
		_, _ = hash.Write(buffer[:n])
		size += int64(n)
		if size > info.Size() {
			return "", errors.New("файл изменился во время подготовки")
		}
		if errors.Is(err, io.EOF) {
			break
		}
		if err != nil {
			return "", err
		}
	}
	after, err := source.Stat()
	if err != nil || !os.SameFile(info, after) || size != info.Size() || !after.ModTime().Equal(info.ModTime()) {
		return "", errors.New("файл изменился во время подготовки")
	}
	return fmt.Sprintf("%X", hash.Sum(nil)), nil
}

func (r *receiver) sendOutboundLocked(c command) {
	if r.busyLocked() || len(c.Paths) == 0 || len(c.Paths) > 500 {
		r.emit(event{Type: "outgoingError", Message: "NuvioDrop занят или не выбраны файлы."})
		return
	}
	if phone, ok := r.phones[c.ID]; !ok || !time.Now().Before(phone.Ends) {
		r.emit(event{Type: "outgoingError", Message: "Откройте приём на телефоне и попробуйте снова."})
		return
	}
	ctx, stop := context.WithCancel(context.Background())
	prep := &outgoingPrep{stop: stop}
	r.preparing = prep
	go func() {
		defer stop()
		files, total, err := prepareOutbound(ctx, c.Paths)
		r.mu.Lock()
		defer r.mu.Unlock()
		if r.closed || r.preparing != prep {
			return
		}
		r.preparing = nil
		if err != nil {
			r.emit(event{Type: "outgoingError", Message: err.Error()})
			return
		}
		phone, ok := r.phones[c.ID]
		if !ok || !time.Now().Before(phone.Ends) {
			r.emit(event{Type: "outgoingError", Message: "Телефон отключился во время подготовки."})
			return
		}
		now := time.Now()
		batch := &outbound{id: secret()[:32], phone: phone.ID, name: phone.Name, files: files, total: total,
			read: -1, expiry: now.Add(sessionLimit), last: now}
		r.outbound = batch
		batch.timer = time.AfterFunc(idleLimit, func() { r.expireOutbound(batch) })
		r.emit(event{Type: "outgoingWaiting", Count: len(files), Total: total, Sender: phone.Name})
	}()
}

func (r *receiver) expireOutbound(batch *outbound) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.outbound != batch || batch.done {
		return
	}
	left := min(time.Until(batch.expiry), idleLimit-time.Since(batch.last))
	if left <= 0 {
		r.finishOutboundLocked(batch, "cancelled")
	} else {
		batch.timer.Reset(left)
	}
}

func (r *receiver) finishOutboundLocked(batch *outbound, result string) {
	if batch == nil || batch.done {
		return
	}
	batch.done = true
	batch.timer.Stop()
	r.emit(event{Type: "outgoingFinished", Count: len(batch.files), Total: batch.total,
		Saved: batch.next, Received: batch.savedBytes, Result: result})
}

func (r *receiver) stopOutboundLocked() {
	if r.preparing != nil {
		r.preparing.stop()
		r.preparing = nil
		r.emit(event{Type: "outgoingError", Message: "Подготовка отменена."})
	}
	r.finishOutboundLocked(r.outbound, "cancelled")
}
