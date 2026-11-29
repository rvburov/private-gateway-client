package xray

import (
	"context"
	"errors"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func TestPrivateGatewayWarmProbeReusesConnectionAndExcludesWarmup(t *testing.T) {
	var requests, connections atomic.Int32
	server := httptest.NewUnstartedServer(http.HandlerFunc(func(response http.ResponseWriter, request *http.Request) {
		if request.Method != http.MethodHead {
			t.Errorf("method = %s, want HEAD", request.Method)
		}
		if requests.Add(1) == 1 {
			time.Sleep(350 * time.Millisecond)
		} else {
			time.Sleep(10 * time.Millisecond)
		}
		response.WriteHeader(http.StatusNoContent)
	}))
	server.Config.ConnState = func(_ net.Conn, state http.ConnState) {
		if state == http.StateNew {
			connections.Add(1)
		}
	}
	server.Start()
	defer server.Close()

	client := server.Client()
	delay, err := privateGatewayWarmProbe(client, server.URL, 2*time.Second)
	if err != nil {
		t.Fatal(err)
	}
	if requests.Load() != 2 || connections.Load() != 1 {
		t.Fatalf("requests = %d, connections = %d; want two HEADs over one connection", requests.Load(), connections.Load())
	}
	if delay >= 200 {
		t.Fatalf("delay = %d ms includes the 350 ms warm-up", delay)
	}
}

func TestPrivateGatewayWarmProbeDoesNotHideEitherHttpFailure(t *testing.T) {
	for _, failAt := range []int32{1, 2} {
		t.Run(string(rune('0'+failAt)), func(t *testing.T) {
			var requests atomic.Int32
			server := httptest.NewServer(http.HandlerFunc(func(response http.ResponseWriter, _ *http.Request) {
				if requests.Add(1) == failAt {
					response.WriteHeader(http.StatusServiceUnavailable)
					return
				}
				response.WriteHeader(http.StatusNoContent)
			}))
			defer server.Close()
			if _, err := privateGatewayWarmProbe(server.Client(), server.URL, time.Second); err == nil || !strings.Contains(err.Error(), "503") {
				t.Fatalf("error = %v, want HTTP failure", err)
			}
			if requests.Load() != failAt {
				t.Fatalf("requests = %d, want %d", requests.Load(), failAt)
			}
		})
	}
}

func TestPrivateGatewayWarmProbeHasOneDeadlineForBothPhases(t *testing.T) {
	var requests atomic.Int32
	server := httptest.NewServer(http.HandlerFunc(func(response http.ResponseWriter, _ *http.Request) {
		requests.Add(1)
		time.Sleep(170 * time.Millisecond)
		response.WriteHeader(http.StatusNoContent)
	}))
	defer server.Close()
	_, err := privateGatewayWarmProbe(server.Client(), server.URL, 280*time.Millisecond)
	if !errors.Is(err, context.DeadlineExceeded) {
		t.Fatalf("error = %v, want shared deadline", err)
	}
	if requests.Load() != 2 {
		t.Fatalf("requests = %d, want both phases started", requests.Load())
	}
}

func TestPrivateGatewayWarmProbeRejectsAColdSecondConnection(t *testing.T) {
	server := httptest.NewServer(http.HandlerFunc(func(response http.ResponseWriter, _ *http.Request) {
		response.Header().Set("Connection", "close")
		response.WriteHeader(http.StatusNoContent)
	}))
	defer server.Close()
	if _, err := privateGatewayWarmProbe(server.Client(), server.URL, time.Second); err == nil || !strings.Contains(err.Error(), "reuse") {
		t.Fatalf("error = %v, want cold-connection refusal", err)
	}
}

func TestPrivateGatewayWarmProbeDoesNotFollowRedirects(t *testing.T) {
	var reached atomic.Bool
	other := httptest.NewServer(http.HandlerFunc(func(response http.ResponseWriter, _ *http.Request) {
		reached.Store(true)
		response.WriteHeader(http.StatusNoContent)
	}))
	defer other.Close()
	server := httptest.NewServer(http.HandlerFunc(func(response http.ResponseWriter, request *http.Request) {
		http.Redirect(response, request, other.URL, http.StatusFound)
	}))
	defer server.Close()
	if _, err := privateGatewayWarmProbe(server.Client(), server.URL, time.Second); err == nil || !strings.Contains(err.Error(), "302") {
		t.Fatalf("error = %v, want redirect refusal", err)
	}
	if reached.Load() {
		t.Fatal("redirect was followed")
	}
}
