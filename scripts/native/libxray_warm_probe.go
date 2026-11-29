package xray

import (
	"context"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptrace"
	"net/url"
	"time"
)

// privateGatewayWarmProbe измеряет второй HEAD на уже открытом соединении.
// Один срок ограничивает обе фазы; новый сокет во второй фазе не считается прогретым.
func privateGatewayWarmProbe(client *http.Client, target string, timeout time.Duration) (int64, error) {
	ctx, cancel := context.WithTimeout(context.Background(), timeout)
	defer cancel()
	probe := *client
	probe.CheckRedirect = func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }
	if err := privateGatewayProbeHead(ctx, &probe, target); err != nil {
		return 0, fmt.Errorf("warm-up request: %w", err)
	}

	reused := false
	ctx = httptrace.WithClientTrace(ctx, &httptrace.ClientTrace{
		GotConn: func(info httptrace.GotConnInfo) { reused = info.Reused },
	})
	start := time.Now()
	err := privateGatewayProbeHead(ctx, &probe, target)
	delay := time.Since(start).Milliseconds()
	if err != nil {
		return delay, fmt.Errorf("measured request: %w", err)
	}
	if !reused {
		return 0, errors.New("measured request did not reuse the warmed connection")
	}
	return delay, nil
}

func privateGatewayProbeHead(ctx context.Context, client *http.Client, target string) error {
	request, err := http.NewRequestWithContext(ctx, http.MethodHead, target, nil)
	if err != nil {
		return err
	}
	response, err := client.Do(request)
	if err != nil {
		// Ошибка клиента может содержать полный URL. В отчет передается только причина.
		var addressError *url.Error
		if errors.As(err, &addressError) {
			return addressError.Err
		}
		return err
	}
	defer response.Body.Close()
	if response.StatusCode < http.StatusOK || response.StatusCode >= http.StatusMultipleChoices {
		return fmt.Errorf("HTTP status %d", response.StatusCode)
	}
	return nil
}
