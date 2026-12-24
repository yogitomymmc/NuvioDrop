package main

import (
	"bytes"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

type fixture struct {
	t        *testing.T
	r        *receiver
	server   *httptest.Server
	events   chan event
	client   *http.Client
	phoneKey string
}

func testReceiver(t *testing.T) *fixture {
	t.Helper()
	root := t.TempDir()
	state := filepath.Join(root, "state")
	if err := os.Mkdir(state, 0700); err != nil {
		t.Fatal(err)
	}
	addr := net.IPv4(127, 0, 0, 1)
	key, pin, err := identity(state, addr)
	if err != nil {
		t.Fatal(err)
	}
	_, persisted, err := identity(state, addr)
	if err != nil || persisted != pin {
		t.Fatal("certificate was not reused", err)
	}
	events := make(chan event, 100)
	r, err := newReceiver(filepath.Join(root, "Received"), state, pin, func(e event) { events <- e })
	if err != nil {
		t.Fatal(err)
	}
	server := httptest.NewUnstartedServer(r.handler())
	server.TLS = &tls.Config{MinVersion: tls.VersionTLS12, Certificates: []tls.Certificate{key}}
	server.StartTLS()
	t.Cleanup(server.Close)
	t.Cleanup(r.stop)
	leaf, err := x509.ParseCertificate(key.Certificate[0])
	if err != nil {
		t.Fatal(err)
	}
	roots := x509.NewCertPool()
	roots.AddCert(leaf)
	f := &fixture{
		t: t, r: r, server: server, events: events, phoneKey: secret(),
		client: &http.Client{Timeout: 4 * time.Second, Transport: &http.Transport{
			TLSClientConfig: &tls.Config{RootCAs: roots, MinVersion: tls.VersionTLS12},
		}},
	}
	t.Cleanup(f.client.CloseIdleConnections)
	return f
}

type answer struct {
	code int
	body []byte
	err  error
}

func (f *fixture) call(method, path, key, content string, data []byte) answer {
	req, err := http.NewRequest(method, f.server.URL+path, bytes.NewReader(data))
	if err != nil {
		return answer{err: err}
	}
	if content != "" {
		req.Header.Set("Content-Type", content)
	}
	if key != "" {
		req.Header.Set("Authorization", "Bearer "+key)
	}
	res, err := f.client.Do(req)
	if err != nil {
		return answer{err: err}
	}
	defer res.Body.Close()
	body, err := io.ReadAll(res.Body)
	return answer{res.StatusCode, body, err}
}

func (a answer) require(t *testing.T, status int) {
	t.Helper()
	if a.err != nil || a.code != status {
		t.Fatalf("want HTTP %d, got %d: %s (%v)", status, a.code, a.body, a.err)
	}
}

func (f *fixture) await(kind string) event {
	f.t.Helper()
	timer := time.NewTimer(4 * time.Second)
	defer timer.Stop()
	for {
		select {
		case e := <-f.events:
			if e.Type == kind {
				return e
			}
		case <-timer.C:
			f.t.Fatalf("no %s event", kind)
		}
	}
}

func (f *fixture) pair(approve bool) {
	f.t.Helper()
	proof := hashHex([]byte(f.phoneKey))
	request, _ := json.Marshal(map[string]string{"verifier": proof})
	wait := make(chan answer, 1)
	go func() { wait <- f.call("POST", "/pair", "", "application/json", request) }()
	p := f.await("pair")
	digest := hashHex([]byte("NuvioDrop/1|" + f.r.pin + "|" + proof))
	if strings.ReplaceAll(p.Code, " ", "") != digest[:12] {
		f.t.Fatalf("pairing code %q does not match the iPhone's code", p.Code)
	}
	f.r.control(command{Type: "decision", ID: p.ID, Accept: approve})
	a := <-wait
	if !approve {
		a.require(f.t, http.StatusForbidden)
		return
	}
	a.require(f.t, http.StatusOK)
	loaded, err := newReceiver(f.r.folder, f.r.stateDir, f.r.pin, f.r.emit)
	if err != nil || !loaded.authorizedOfferLocked(f.phoneKey) {
		f.t.Fatal("pairing was not persisted", err)
	}
}

func manifest(manual bool, files ...item) []byte {
	data, _ := json.Marshal(offer{
		Beacon: "12345678-9ABC-DEF0-1234-56789ABCDEF0", Manual: manual, Files: files,
	})
	return data
}

func file(ext, name string, body []byte) item {
	return item{Ext: ext, Size: int64(len(body)), Hash: hashHex(body), Name: name}
}

func (f *fixture) offer(key string, approve bool, files ...item) string {
	f.t.Helper()
	request := manifest(true, files...)
	wait := make(chan answer, 1)
	go func() { wait <- f.call("POST", "/offer", key, "application/json", request) }()
	p := f.await("offer")
	if p.Count != len(files) || p.Total <= 0 {
		f.t.Fatalf("invalid offer prompt: %+v", p)
	}
	f.r.control(command{Type: "decision", ID: p.ID, Accept: approve})
	a := <-wait
	if !approve {
		a.require(f.t, http.StatusForbidden)
		return ""
	}
	a.require(f.t, http.StatusOK)
	var ticket struct{ Token string }
	if json.Unmarshal(a.body, &ticket) != nil || !hexOfLength(ticket.Token, 64) {
		f.t.Fatalf("invalid ticket %s", a.body)
	}
	f.await("started")
	return ticket.Token
}

func (f *fixture) put(key string, index int, body []byte) answer {
	return f.call("PUT", fmt.Sprintf("/files/%d", index), key, "application/octet-stream", body)
}

func TestPhoneProtocolAndNoOverwrite(t *testing.T) {
	f := testReceiver(t)
	jpg := []byte{0xff, 0xd8, 0xff, 0xe0, 0x11}
	zip := append([]byte("PK\x05\x06"), make([]byte, 18)...)
	first, second := file("jpg", "../outside.jpg", jpg), file("zip", "Documents.zip", zip)
	f.call("POST", "/offer", f.phoneKey, "application/json", manifest(true, first)).require(t, http.StatusUnauthorized)
	f.pair(true)
	f.call("POST", "/offer", f.phoneKey, "application/json", manifest(false, first)).require(t, http.StatusForbidden)
	f.offer(f.phoneKey, false, first)
	token := f.offer(f.phoneKey, true, first, second)
	existing := filepath.Join(f.r.folder, second.Name)
	if err := os.WriteFile(existing, []byte("existing"), 0600); err != nil {
		t.Fatal(err)
	}
	f.put(f.phoneKey, 0, jpg).require(t, http.StatusUnauthorized)
	f.put(token, 1, zip).require(t, http.StatusConflict)
	f.put(token, 0, jpg).require(t, http.StatusOK)
	f.put(token, 1, zip).require(t, http.StatusOK)
	done := f.await("finished")
	if done.Result != "complete" || done.Saved != 2 {
		t.Fatalf("unexpected completion: %+v", done)
	}
	status := f.call("GET", "/status", token, "", nil)
	status.require(t, http.StatusOK)
	var receipt struct {
		Saved    int
		Progress float64
	}
	if json.Unmarshal(status.body, &receipt) != nil || receipt.Saved != 2 || receipt.Progress != 1 {
		t.Fatalf("unexpected receipt: %s", status.body)
	}
	files, err := os.ReadDir(f.r.folder)
	if err != nil || len(files) != 3 {
		t.Fatalf("expected three files and no partials: %v, %v", files, err)
	}
	for _, entry := range files {
		body, err := os.ReadFile(filepath.Join(f.r.folder, entry.Name()))
		var expected []byte
		switch {
		case entry.Name() == second.Name:
			expected = []byte("existing")
		case strings.HasPrefix(entry.Name(), "Documents_") && strings.HasSuffix(entry.Name(), ".zip"):
			expected = zip
		case strings.HasPrefix(entry.Name(), "NuvioDrop_") && strings.HasSuffix(entry.Name(), ".jpg"):
			expected = jpg
		default:
			t.Fatalf("unsafe or unexpected filename: %s", entry.Name())
		}
		if err != nil || !bytes.Equal(body, expected) {
			t.Fatalf("unexpected content for %s: %v", entry.Name(), err)
		}
	}
}

func TestCancelledOrCorruptContentDoesNotCommit(t *testing.T) {
	f := testReceiver(t)
	f.pair(true)
	valid := []byte("%PDF-1.6\n")
	changed := []byte("%PDF-1.7\n")
	first := file("pdf", "kept.pdf", valid)
	second := file("pdf", "pending.pdf", valid)
	token := f.offer(f.phoneKey, true, first, second)
	f.put(token, 0, valid).require(t, http.StatusOK)
	f.put(token, 1, changed).require(t, http.StatusUnprocessableEntity)
	f.await("finished")
	token = f.offer(f.phoneKey, true, second)
	f.call("DELETE", "/session", token, "", nil).require(t, http.StatusOK)
	f.put(token, 0, valid).require(t, http.StatusUnauthorized)
	f.await("finished")
	files, err := os.ReadDir(f.r.folder)
	if err != nil || len(files) != 1 || files[0].Name() != first.Name {
		t.Fatalf("only the completed file should remain: %v, %v", files, err)
	}
}

func TestBackupQRRequiresAcceptance(t *testing.T) {
	f := testReceiver(t)
	f.r.control(command{Type: "qr"})
	key := f.await("qr").Key
	pdf := []byte("%PDF-1.6\n")
	item := file("pdf", "QR.pdf", pdf)
	f.offer(key, false, item)
	token := f.offer(key, true, item)
	f.put(token, 0, pdf).require(t, http.StatusOK)
	f.await("finished")
	f.call("POST", "/offer", key, "application/json", manifest(true, item)).require(t, http.StatusUnauthorized)
}

func TestGenericDocumentsAndTwoPhones(t *testing.T) {
	f := testReceiver(t)
	first := secret()
	old := hashHex([]byte(first))
	// A previous version wrote exactly one verifier after the certificate pin.
	if err := writePrivate(filepath.Join(f.r.stateDir, "phone.txt"), []byte(f.r.pin+"\n"+old)); err != nil {
		t.Fatal(err)
	}
	restored, err := newReceiver(f.r.folder, f.r.stateDir, f.r.pin, f.r.emit)
	if err != nil || !restored.authorizedOfferLocked(first) {
		t.Fatal("could not restore the old pairing", err)
	}
	f.r.pairs = restored.pairs
	f.pair(true)
	if !f.r.authorizedOfferLocked(first) {
		t.Fatal("new pairing invalidated the old sender")
	}
	body := []byte("generic document fixture")
	token := f.offer(first, true, file("docx", "Report.DOCX", body), file("", "README", body))
	f.put(token, 0, body).require(t, http.StatusOK)
	f.put(token, 1, body).require(t, http.StatusOK)
	f.await("finished")
	for _, name := range []string{"Report.DOCX", "README"} {
		got, err := os.ReadFile(filepath.Join(f.r.folder, name))
		if err != nil || !bytes.Equal(got, body) {
			t.Fatalf("document content changed for %s: %v", name, err)
		}
	}
}

func TestCancelWhileFileIsStreaming(t *testing.T) {
	f := testReceiver(t)
	f.pair(true)
	content := append([]byte("%PDF-1.6\n"), make([]byte, 384*1024)...)
	token := f.offer(f.phoneKey, true, file("pdf", "partial.pdf", content))

	stream, writer := io.Pipe()
	defer writer.Close()
	request, err := http.NewRequest("PUT", f.server.URL+"/files/0", stream)
	if err != nil {
		t.Fatal(err)
	}
	request.ContentLength = int64(len(content))
	request.Header.Set("Authorization", "Bearer "+token)
	request.Header.Set("Content-Type", "application/octet-stream")
	upload := make(chan struct{})
	go func() {
		defer close(upload)
		if response, err := f.client.Do(request); err == nil {
			response.Body.Close()
		}
	}()
	go func() { _, _ = writer.Write(content[:128*1024]) }()
	if e := f.await("progress"); e.Received != 128*1024 || e.Saved != 0 {
		t.Fatalf("unexpected progress: %+v", e)
	}
	f.call("DELETE", "/session", token, "", nil).require(t, http.StatusOK)
	if e := f.await("finished"); e.Result != "cancelled" || e.Saved != 0 {
		t.Fatalf("unexpected result: %+v", e)
	}
	_ = writer.Close()
	<-upload
	until := time.Now().Add(time.Second)
	for {
		files, err := os.ReadDir(f.r.folder)
		if err == nil && len(files) == 0 {
			break
		}
		if time.Now().After(until) {
			t.Fatalf("partial upload was not removed: %v, %v", files, err)
		}
		time.Sleep(10 * time.Millisecond)
	}
}
