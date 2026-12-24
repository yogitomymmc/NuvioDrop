package main

import (
	"bytes"
	"net/http"
	"os"
	"path/filepath"
	"testing"
)

func TestHistoryContainsOnlyCommittedTransfers(t *testing.T) {
	f := testReceiver(t)
	f.pair(true)
	if err := os.MkdirAll(f.r.folder, 0700); err != nil {
		t.Fatal(err)
	}
	unrelated := filepath.Join(f.r.folder, "existing.txt")
	if err := os.WriteFile(unrelated, []byte("not transferred"), 0600); err != nil {
		t.Fatal(err)
	}
	body := []byte{0xff, 0xd8, 0xff, 0xe0, 0x11}
	media := file("jpg", "photo.jpg", body)
	token := f.offer(f.phoneKey, true, media, media)
	f.put(token, 0, body).require(t, http.StatusOK)
	f.put(token, 1, body).require(t, http.StatusOK)
	f.await("finished")
	records, err := receivedHistory(f.r.stateDir)
	if err != nil || len(records) != 2 || records[0].Path == records[1].Path {
		t.Fatalf("bad history: %+v, %v", records, err)
	}
	for _, record := range records {
		data, err := os.ReadFile(record.Path)
		if err != nil || !bytes.Equal(data, body) || record.Size != int64(len(body)) || record.ReceivedAt <= 0 || record.Path == unrelated {
			t.Fatalf("invalid entry: %+v, %v", record, err)
		}
	}
	token = f.offer(f.phoneKey, true, media)
	bad := append([]byte(nil), body...)
	bad[len(bad)-1] ^= 1
	f.put(token, 0, bad).require(t, http.StatusUnprocessableEntity)
	records, err = receivedHistory(f.r.stateDir)
	if err != nil || len(records) != 2 {
		t.Fatalf("a failed upload entered history: %+v, %v", records, err)
	}
}
