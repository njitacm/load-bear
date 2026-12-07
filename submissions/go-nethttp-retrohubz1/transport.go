package main

import (
	"bufio"
	"bytes"
	"errors"
	"io"
	"log"
	"net"
	"net/http"
	"strconv"
	"strings"
	"time"
)

// net/http's MIME parser strips trailing whitespace from field values. The API
// intentionally distinguishes a bare Bearer scheme from an empty token after
// the required separating space. Inspect the original Authorization field
// before handing the entire request to the standard HTTP/1 parser.
// Peek never consumes bytes, so read-ahead and pipelining remain intact.
func rawAuthorization(br *bufio.Reader) (string, bool, error) {
	if _, err := br.Peek(1); err != nil {
		return "", false, err
	}
	for {
		b, err := br.Peek(br.Buffered())
		if err != nil {
			return "", false, err
		}
		end := bytes.Index(b, []byte("\r\n\r\n"))
		if end < 0 {
			end = bytes.Index(b, []byte("\n\n"))
		}
		if end >= 0 {
			header := b[:end]
			first := bytes.IndexByte(header, '\n')
			if first < 0 {
				return "", false, nil
			}
			header = header[first+1:]
			for len(header) > 0 {
				line, rest, found := bytes.Cut(header, []byte("\n"))
				line = bytes.TrimSuffix(line, []byte("\r"))
				name, value, ok := bytes.Cut(line, []byte(":"))
				if ok && bytes.EqualFold(name, []byte("Authorization")) {
					return string(bytes.TrimLeft(value, " \t")), true, nil
				}
				if !found {
					break
				}
				header = rest
			}
			return "", false, nil
		}
		if _, err = br.Peek(br.Buffered() + 1); err != nil {
			return "", false, err
		}
	}
}

func sendResponse(c net.Conn, status int, body []byte, closeConn bool) error {
	var storage [256]byte
	h := append(storage[:0], "HTTP/1.1 "...)
	h = strconv.AppendInt(h, int64(status), 10)
	h = append(h, ' ')
	h = append(h, http.StatusText(status)...)
	h = append(h, "\r\nContent-Type: application/json\r\nContent-Length: "...)
	h = strconv.AppendInt(h, int64(len(body)), 10)
	h = append(h, "\r\nDate: "...)
	h = time.Now().UTC().AppendFormat(h, http.TimeFormat)
	h = append(h, "\r\n"...)
	if closeConn {
		h = append(h, "Connection: close\r\n"...)
	}
	h = append(h, "\r\n"...)
	parts := net.Buffers{h, body}
	_, err := parts.WriteTo(c)
	return err
}

func (s *service) serveConnection(c net.Conn) {
	defer c.Close()
	defer func() {
		if v := recover(); v != nil {
			log.Printf("connection panic: %v", v)
		}
	}()
	br := bufio.NewReaderSize(c, 4096)
	for {
		_ = c.SetReadDeadline(time.Now().Add(90 * time.Second))
		if _, err := br.Peek(1); err != nil {
			return
		}
		_ = c.SetReadDeadline(time.Now().Add(10 * time.Second))
		raw, found, err := rawAuthorization(br)
		if err != nil {
			if errors.Is(err, bufio.ErrBufferFull) {
				_ = c.SetWriteDeadline(time.Now().Add(5 * time.Second))
				_ = sendResponse(c, 431, []byte(`{"error":"headers too large"}`), true)
			}
			return
		}
		req, err := http.ReadRequest(br)
		if err != nil {
			_ = c.SetWriteDeadline(time.Now().Add(5 * time.Second))
			_ = sendResponse(c, 400, []byte(`{"error":"bad request"}`), true)
			return
		}
		if found {
			req.Header.Set("Authorization", raw)
		}
		_ = c.SetReadDeadline(time.Now().Add(15 * time.Second))
		if strings.EqualFold(req.Header.Get("Expect"), "100-continue") {
			_ = c.SetWriteDeadline(time.Now().Add(5 * time.Second))
			if _, err = c.Write([]byte("HTTP/1.1 100 Continue\r\n\r\n")); err != nil {
				return
			}
		}
		status, body := s.handle(req)
		closeConn := req.Close
		// Consume unread bodies so a persistent connection cannot get out of sync.
		// For oversized bodies, close rather than buffer or drain unbounded input.
		if req.Body != nil && req.Body != http.NoBody {
			_, err = io.CopyN(io.Discard, req.Body, 16385)
			if err != io.EOF {
				closeConn = true
			} else {
				_ = req.Body.Close()
			}
		}
		_ = c.SetWriteDeadline(time.Now().Add(15 * time.Second))
		if err = sendResponse(c, status, body, closeConn); err != nil || closeConn {
			return
		}
	}
}

func (s *service) serve(addr string) error {
	l, err := net.Listen("tcp", addr)
	if err != nil {
		return err
	}
	defer l.Close()
	for {
		c, err := l.Accept()
		if err != nil {
			if ne, ok := err.(net.Error); ok && ne.Temporary() {
				time.Sleep(10 * time.Millisecond)
				continue
			}
			return err
		}
		go s.serveConnection(c)
	}
}
