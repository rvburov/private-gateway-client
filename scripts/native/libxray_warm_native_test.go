package xray

import (
	"net"
	"net/http"
	"net/http/httptest"
	"sync/atomic"
	"testing"
	"time"
)

// Проверяется настоящий вызов PingBatch с Xray freedom, а не только helper.
func TestPrivateGatewayNativePingUsesWarmProbe(t *testing.T) {
	var requests, connections atomic.Int32
	server := httptest.NewUnstartedServer(http.HandlerFunc(func(response http.ResponseWriter, _ *http.Request) {
		if requests.Add(1) == 1 {
			time.Sleep(350 * time.Millisecond)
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
	results, err := PingBatch([]PingBatchItem{{XrayJSON: `{"outbounds":[{"protocol":"freedom","tag":"proxy"}]}`}}, 2, server.URL)
	if err != nil {
		t.Fatal(err)
	}
	if len(results) != 1 || !results[0].Success {
		t.Fatalf("results = %+v, want one successful warm probe", results)
	}
	if requests.Load() != 2 || connections.Load() != 1 {
		t.Fatalf("requests = %d, connections = %d; want two over one connection", requests.Load(), connections.Load())
	}
	if results[0].Delay >= 200 {
		t.Fatalf("delay = %d ms includes warm-up", results[0].Delay)
	}
}
