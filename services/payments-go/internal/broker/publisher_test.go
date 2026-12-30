package broker

import (
	"errors"
	"net"
	"testing"
	"time"
)

func TestBoundedConnectionTimesOutWhenPeerDoesNotRead(t *testing.T) {
	left, right := net.Pipe()
	defer right.Close()
	conn := &boundedConnection{Conn: left, writeTimeout: 20 * time.Millisecond, stop: func() bool { return true }}
	defer conn.Close()

	n, err := conn.Write([]byte("payment event"))
	var timeout net.Error
	if n != 0 || !errors.As(err, &timeout) || !timeout.Timeout() {
		t.Fatalf("blocked write returned %d bytes and %v", n, err)
	}
}
