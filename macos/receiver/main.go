package main

import (
	"bufio"
	"context"
	"crypto/tls"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"sync"
	"time"
)

func privateIPv4(value string) net.IP {
	ip := net.ParseIP(value).To4()
	if ip != nil && ip.IsPrivate() {
		return ip
	}
	return nil
}

func main() {
	address := flag.String("ip", "", "private IPv4 address to bind")
	folder := flag.String("folder", "", "absolute path to the receiving folder")
	state := flag.String("state", "", "absolute path to private app state")
	flag.Parse()
	encoder := json.NewEncoder(os.Stdout)
	var output sync.Mutex
	emit := func(e event) {
		output.Lock()
		defer output.Unlock()
		_ = encoder.Encode(e)
	}
	if err := serve(*address, *folder, *state, emit); err != nil {
		emit(event{Type: "error", Message: err.Error()})
		os.Exit(1)
	}
}

func serve(address, folder, state string, emit func(event)) error {
	ip := privateIPv4(address)
	if ip == nil || !filepath.IsAbs(folder) || !filepath.IsAbs(state) {
		return errors.New("Укажи локальный адрес IPv4 и абсолютные пути к папкам.")
	}
	if err := os.MkdirAll(state, 0700); err != nil {
		return fmt.Errorf("не удалось открыть папку настроек: %w", err)
	}
	cert, pin, err := identity(state, ip)
	if err != nil {
		return fmt.Errorf("не удалось загрузить сертификат: %w", err)
	}
	r, err := newReceiver(folder, state, pin, emit)
	if err != nil {
		return fmt.Errorf("не удалось загрузить сопряжение: %w", err)
	}
	listener, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: ip})
	if err != nil {
		return fmt.Errorf("не удалось открыть порт приёмника: %w", err)
	}
	defer listener.Close()
	host := listener.Addr().String()
	router := r.handler()
	capped := newLimitedListener(listener, 12)
	server := &http.Server{
		Handler: http.HandlerFunc(func(w http.ResponseWriter, req *http.Request) {
			remote, _, err := net.SplitHostPort(req.RemoteAddr)
			if err != nil || privateIPv4(remote) == nil || req.Host != host {
				w.WriteHeader(http.StatusForbidden)
				return
			}
			router.ServeHTTP(w, req)
		}),
		ReadHeaderTimeout: 6 * time.Second,
		IdleTimeout:       30 * time.Second,
		MaxHeaderBytes:    16 * 1024,
	}
	secure := tls.NewListener(capped, &tls.Config{
		MinVersion:   tls.VersionTLS12,
		Certificates: []tls.Certificate{cert},
		NextProtos:   []string{"http/1.1"},
	})
	serveDone := make(chan error, 1)
	go func() { serveDone <- server.Serve(secure) }()
	emit(event{Type: "ready", IP: ip.String(), Port: listener.Addr().(*net.TCPAddr).Port, Pin: pin})

	stdinDone := make(chan struct{})
	go func() {
		defer close(stdinDone)
		scanner := bufio.NewScanner(os.Stdin)
		scanner.Buffer(make([]byte, 4096), 2*1024*1024)
		for scanner.Scan() {
			var c command
			if json.Unmarshal(scanner.Bytes(), &c) == nil {
				r.control(c)
			}
		}
	}()
	select {
	case err = <-serveDone:
	case <-stdinDone: // The app also closes this pipe on an intentional stop.
	}
	r.stop()
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	if server.Shutdown(ctx) != nil {
		_ = server.Close()
	}
	if err != nil && !errors.Is(err, http.ErrServerClosed) {
		return err
	}
	return nil
}

type limitedListener struct {
	net.Listener
	open      chan struct{}
	closed    chan struct{}
	closeOnce sync.Once
}

func newLimitedListener(listener net.Listener, limit int) *limitedListener {
	return &limitedListener{Listener: listener, open: make(chan struct{}, limit), closed: make(chan struct{})}
}

func (l *limitedListener) Accept() (net.Conn, error) {
	select {
	case l.open <- struct{}{}:
	case <-l.closed:
		return nil, net.ErrClosed
	}
	conn, err := l.Listener.Accept()
	if err != nil {
		<-l.open
		return nil, err
	}
	return &limitedConn{Conn: conn, release: func() { <-l.open }}, nil
}

func (l *limitedListener) Close() error {
	l.closeOnce.Do(func() { close(l.closed) })
	return l.Listener.Close()
}

type limitedConn struct {
	net.Conn
	release func()
	once    sync.Once
}

func (c *limitedConn) Close() error {
	defer c.once.Do(c.release)
	return c.Conn.Close()
}
