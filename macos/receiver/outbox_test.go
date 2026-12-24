package main

import (
	"bytes"
	"encoding/json"
	"net/http"
	"os"
	"path/filepath"
	"testing"
)

func TestOutboundOffersOnlyToChosenPhone(t *testing.T) {
	f := testReceiver(t)
	f.pair(true)
	other := secret()
	f.r.mu.Lock()
	f.r.pairs = append(f.r.pairs, hashHex([]byte(other)))
	f.r.mu.Unlock()
	profile := []byte("{\"name\":\"Android phone\",\"platform\":\"android\"}")
	f.call("POST", "/pull/open", secret(), "application/json", profile).require(t, http.StatusUnauthorized)
	f.call("POST", "/pull/open", f.phoneKey, "application/json", profile).require(t, http.StatusOK)
	f.r.control(command{Type: "outgoingPhones"})
	phones := f.await("outgoingPhones").Phones
	if len(phones) != 1 {
		t.Fatal("only the unexpired, paired phone should be listed")
	}

	folder := t.TempDir()
	path := filepath.Join(folder, "Договор.docx")
	payload := bytes.Repeat([]byte{1, 2, 255, 0}, 65537)
	if err := os.WriteFile(path, payload, 0600); err != nil {
		t.Fatal(err)
	}
	empty := filepath.Join(folder, "empty")
	if err := os.WriteFile(empty, nil, 0600); err != nil {
		t.Fatal(err)
	}
	f.r.control(command{Type: "outgoingSend", ID: phones[0].ID, Paths: []string{path, empty}})
	f.await("outgoingWaiting")
	announced := f.call("POST", "/pull/open", f.phoneKey, "application/json", profile)
	announced.require(t, http.StatusOK)
	var announcement struct {
		Offer struct {
			ID    string
			Files []item
		}
	}
	if err := json.Unmarshal(announced.body, &announcement); err != nil {
		t.Fatal(err)
	}
	batch := announcement.Offer
	if len(batch.Files) != 2 || batch.Files[0].Name != filepath.Base(path) || batch.Files[0].Hash != hashHex(payload) {
		t.Fatalf("unexpected file list: %+v", batch.Files)
	}
	resource := "/pull/" + batch.ID
	f.call("GET", resource+"/0", f.phoneKey, "", nil).require(t, http.StatusConflict)
	f.call("POST", resource+"/accept", other, "", nil).require(t, http.StatusNotFound)
	f.call("POST", resource+"/accept", f.phoneKey, "", nil).require(t, http.StatusOK)
	f.await("outgoingStarted")
	f.call("POST", resource+"/0/saved", f.phoneKey, "", nil).require(t, http.StatusConflict)
	download := f.call("GET", resource+"/0", f.phoneKey, "", nil)
	download.require(t, http.StatusOK)
	if !bytes.Equal(download.body, payload) {
		t.Fatal("streamed file differs from the original")
	}
	f.call("POST", resource+"/0/saved", f.phoneKey, "", nil).require(t, http.StatusOK)
	f.call("POST", resource+"/0/saved", f.phoneKey, "", nil).require(t, http.StatusOK)
	emptyDownload := f.call("GET", resource+"/1", f.phoneKey, "", nil)
	emptyDownload.require(t, http.StatusOK)
	if len(emptyDownload.body) != 0 {
		t.Fatal("empty file was not preserved")
	}
	f.call("POST", resource+"/1/saved", f.phoneKey, "", nil).require(t, http.StatusOK)
	if result := f.await("outgoingFinished"); result.Result != "complete" || result.Saved != 2 {
		t.Fatalf("incorrect receipt: %+v", result)
	}
	f.r.control(command{Type: "outgoingSend", ID: phones[0].ID, Paths: []string{path}})
	f.await("outgoingWaiting")
	f.call("DELETE", "/pull/open", f.phoneKey, "", nil).require(t, http.StatusOK)
	if f.await("outgoingFinished").Result != "cancelled" {
		t.Fatal("leaving receive mode did not cancel the pending offer")
	}
}
