package main

import (
	"encoding/json"
	"errors"
	"io"
	"os"
	"path/filepath"
	"time"
)

type receivedEntry struct {
	Path       string `json:"path"`
	Sender     string `json:"sender"`
	Size       int64  `json:"size"`
	ReceivedAt int64  `json:"receivedAt"`
}

func receivedHistory(state string) ([]receivedEntry, error) {
	f, err := os.Open(filepath.Join(state, "recent.json"))
	if errors.Is(err, os.ErrNotExist) {
		return nil, nil
	}
	if err != nil {
		return nil, err
	}
	defer f.Close()
	var records []receivedEntry
	err = json.NewDecoder(io.LimitReader(f, 2<<20)).Decode(&records)
	return records, err
}

// Called only after verification and atomic commit, under the receiver lock.
// History belongs to the app state and never enumerates the receive folder.
func recordReceived(state, path, sender string, size int64) error {
	old, err := receivedHistory(state)
	if err != nil {
		return err
	}
	entries := []receivedEntry{{Path: path, Sender: sender, Size: size, ReceivedAt: time.Now().UnixMilli()}}
	for _, entry := range old {
		if entry.Path != path && filepath.IsAbs(entry.Path) && len(entries) < 500 {
			entries = append(entries, entry)
		}
	}
	f, err := os.CreateTemp(state, ".recent-*.tmp")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	defer f.Close()
	if err = json.NewEncoder(f).Encode(entries); err != nil {
		return err
	}
	if err = f.Sync(); err != nil {
		return err
	}
	if err = f.Close(); err != nil {
		return err
	}
	return os.Rename(f.Name(), filepath.Join(state, "recent.json"))
}
