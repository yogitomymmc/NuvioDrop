package main

import (
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/hex"
	"encoding/pem"
	"fmt"
	"math/big"
	"net"
	"os"
	"path/filepath"
	"strings"
	"time"
)

func hashHex(value []byte) string {
	h := sha256.Sum256(value)
	return strings.ToUpper(hex.EncodeToString(h[:]))
}

func secret() string {
	var key [32]byte
	// crypto/rand.Read fills the buffer from the operating system.
	rand.Read(key[:])
	return strings.ToUpper(hex.EncodeToString(key[:]))
}

func pairCode(pin, verifier string) string {
	digest := hashHex([]byte("NuvioDrop/1|" + pin + "|" + verifier))
	return digest[:4] + " " + digest[4:8] + " " + digest[8:12]
}

func writePrivate(path string, data []byte) error {
	staged, err := os.CreateTemp(filepath.Dir(path), ".nuviodrop-state-*")
	if err != nil {
		return err
	}
	defer os.Remove(staged.Name())
	if _, err := staged.Write(data); err != nil {
		staged.Close()
		return err
	}
	if err := staged.Close(); err != nil {
		return err
	}
	return os.Rename(staged.Name(), path)
}

func identity(folder string, addr net.IP) (tls.Certificate, string, error) {
	path := filepath.Join(folder, "identity.pem")
	pemData, err := os.ReadFile(path)
	if err == nil {
		if pair, err := tls.X509KeyPair(pemData, pemData); err == nil {
			if leaf, err := x509.ParseCertificate(pair.Certificate[0]); err == nil &&
				leaf.VerifyHostname(addr.String()) == nil &&
				time.Now().After(leaf.NotBefore) && time.Until(leaf.NotAfter) > 24*time.Hour {
				return pair, hashHex(pair.Certificate[0]), nil
			}
		}
	} else if !os.IsNotExist(err) {
		return tls.Certificate{}, "", err
	}
	pair, encoded, err := newIdentity(addr)
	if err != nil {
		return tls.Certificate{}, "", err
	}
	if err := writePrivate(path, encoded); err != nil {
		return tls.Certificate{}, "", err
	}
	return pair, hashHex(pair.Certificate[0]), nil
}

func newIdentity(addr net.IP) (tls.Certificate, []byte, error) {
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		return tls.Certificate{}, nil, err
	}
	serial, err := rand.Int(rand.Reader, new(big.Int).Lsh(big.NewInt(1), 128))
	if err != nil {
		return tls.Certificate{}, nil, err
	}
	now := time.Now()
	cert := x509.Certificate{
		SerialNumber:          serial.Add(serial, big.NewInt(1)),
		Subject:               pkix.Name{CommonName: "NuvioDrop"},
		NotBefore:             now.Add(-15 * time.Minute),
		NotAfter:              now.Add(180 * 24 * time.Hour),
		IPAddresses:           []net.IP{addr},
		BasicConstraintsValid: true,
		KeyUsage:              x509.KeyUsageDigitalSignature,
		ExtKeyUsage:           []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth},
	}
	der, err := x509.CreateCertificate(rand.Reader, &cert, &cert, &key.PublicKey, key)
	if err != nil {
		return tls.Certificate{}, nil, err
	}
	private, err := x509.MarshalPKCS8PrivateKey(key)
	if err != nil {
		return tls.Certificate{}, nil, fmt.Errorf("encode TLS key: %w", err)
	}
	certPEM := pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der})
	keyPEM := pem.EncodeToMemory(&pem.Block{Type: "PRIVATE KEY", Bytes: private})
	encoded := append(certPEM, keyPEM...)
	pair, err := tls.X509KeyPair(encoded, encoded)
	return pair, encoded, err
}
