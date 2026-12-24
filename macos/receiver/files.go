package main

import (
	"bytes"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"unicode"
	"unicode/utf16"
)

type item struct {
	Ext  string `json:"ext"`
	Size int64  `json:"size"`
	Hash string `json:"hash"`
	Name string `json:"name"`
}

type offer struct {
	Beacon   string `json:"beacon"`
	Manual   bool   `json:"manual"`
	Files    []item `json:"files"`
	Platform string `json:"platform"`
}

func (o offer) sender() string {
	switch o.Platform {
	case "android":
		return "Android"
	case "ios":
		return "iPhone"
	default:
		return "телефона"
	}
}

func hexOfLength(value string, length int) bool {
	if len(value) != length {
		return false
	}
	_, err := hex.DecodeString(value)
	return err == nil
}

func (o offer) validate() (int64, bool) {
	beacon := o.Beacon
	if len(beacon) != 36 || beacon[8] != '-' || beacon[13] != '-' ||
		beacon[18] != '-' || beacon[23] != '-' {
		return 0, false
	}
	digits := strings.ReplaceAll(beacon, "-", "")
	if !hexOfLength(digits, 32) || digits == strings.Repeat("0", 32) ||
		len(o.Files) == 0 || len(o.Files) > 500 {
		return 0, false
	}
	var total int64
	for _, file := range o.Files {
		if !supported(file.Ext) || file.Size <= 0 || file.Size > 64<<30 ||
			!hexOfLength(file.Hash, 64) || len(utf16.Encode([]rune(file.Name))) > 255 {
			return 0, false
		}
		total += file.Size
	}
	return total, true
}

func supported(ext string) bool {
	if len(ext) > 32 {
		return false
	}
	for _, c := range ext {
		if !(c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '-' || c == '_') {
			return false
		}
	}
	return true
}

func safeName(f item, fallback string) string {
	name := f.Name
	expected, ext := "", ""
	if f.Ext != "" {
		expected = "." + f.Ext
	}
	if dot := strings.LastIndexByte(name, '.'); dot > 0 {
		ext = name[dot:]
	}
	if !strings.EqualFold(ext, expected) || strings.ContainsAny(name, "/\\:") ||
		strings.ContainsFunc(name, func(r rune) bool {
			return unicode.IsControl(r) || unicode.Is(unicode.Cf, r)
		}) {
		return fallback + expected
	}
	stem := strings.TrimRight(strings.TrimSpace(strings.TrimSuffix(name, ext)), ".")
	if stem == "" || len(stem) > 160 {
		return fallback + expected
	}
	return stem + ext
}

// The temporary file and destination are on the same volume. Linking commits
// the verified file atomically and fails if a file or symlink already exists.
func commitFile(temporary, folder, name string) (string, error) {
	destination := filepath.Join(folder, name)
	err := os.Link(temporary, destination)
	if !errors.Is(err, os.ErrExist) {
		return destination, err
	}
	ext := filepath.Ext(name)
	unique := fmt.Sprintf("%s_%s%s", strings.TrimSuffix(name, ext), secret()[:12], ext)
	destination = filepath.Join(folder, unique)
	return destination, os.Link(temporary, destination)
}

// Check the same headers as the Windows receiver. The file is never executed,
// mounted or unpacked.
func validHeader(h []byte, f item) bool {
	starts := func(s string) bool { return bytes.HasPrefix(h, []byte(s)) }
	switch f.Ext {
	case "jpg", "jpeg":
		return len(h) >= 4 && starts("\xff\xd8\xff")
	case "png":
		return len(h) >= 24 && starts("\x89PNG\r\n\x1a\n") && string(h[12:16]) == "IHDR"
	case "iso":
		for i := 32769; i+5 <= len(h); i += 2048 {
			switch string(h[i : i+5]) {
			case "CD001", "BEA01", "NSR02", "NSR03":
				return true
			}
		}
		return false
	case "zip":
		return len(h) >= 22 && (starts("PK\x03\x04") || starts("PK\x05\x06"))
	case "xip":
		return len(h) >= 28 && starts("xar!")
	case "7z":
		return len(h) >= 32 && starts("7z\xbc\xaf\x27\x1c")
	case "tar":
		return validTar(h)
	case "rar":
		return starts("Rar!\x1a\x07\x00") || starts("Rar!\x1a\x07\x01\x00")
	case "gz", "tgz":
		return len(h) >= 18 && starts("\x1f\x8b\x08")
	case "xz":
		return starts("\xfd7zXZ\x00")
	case "bz2":
		return len(h) >= 4 && starts("BZh") && h[3] >= '1' && h[3] <= '9'
	case "pdf":
		return starts("%PDF-")
	case "gif":
		return starts("GIF87a") || starts("GIF89a")
	case "webp", "avi", "wav":
		brand := map[string]string{"webp": "WEBP", "avi": "AVI ", "wav": "WAVE"}[f.Ext]
		return len(h) >= 12 && starts("RIFF") && string(h[8:12]) == brand
	case "mkv", "webm":
		brand := map[string]string{"mkv": "matroska", "webm": "webm"}[f.Ext]
		return starts("\x1a\x45\xdf\xa3") && bytes.Contains(h, []byte(brand))
	case "flac":
		return starts("fLaC")
	case "heic", "mov", "mp4":
		return validMediaBrand(h, f)
	default:
		// Generic documents remain opaque; size and SHA-256 are checked on all files.
		return true
	}
}

func validMediaBrand(h []byte, f item) bool {
	if len(h) < 16 || string(h[4:8]) != "ftyp" {
		return false
	}
	length := int64(binary.BigEndian.Uint32(h[:4]))
	if length < 16 || length > f.Size {
		return false
	}
	for i := 8; i+4 <= min(int(length), len(h)); i += 4 {
		if i == 12 {
			continue
		}
		switch string(h[i : i+4]) {
		case "heic", "heix", "hevc", "hevx":
			if f.Ext == "heic" {
				return true
			}
		case "qt  ":
			if f.Ext == "mov" {
				return true
			}
		case "isom", "iso2", "iso4", "iso5", "iso6", "mp41", "mp42", "avc1", "M4V ":
			if f.Ext == "mp4" {
				return true
			}
		}
	}
	return false
}

func validTar(h []byte) bool {
	if len(h) < 512 {
		return false
	}
	var expected, sum int
	for i, b := range h[:512] {
		if i < 148 || i >= 156 {
			sum += int(b)
			continue
		}
		sum += ' '
		switch {
		case b == 0 || b == ' ':
		case b >= '0' && b <= '7':
			expected = expected*8 + int(b-'0')
		default:
			return false
		}
	}
	return expected == sum
}
