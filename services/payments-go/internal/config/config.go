// Package config читает настройки отдельного платёжного сервиса.
package config

import (
	"errors"
	"net"
	"net/url"
	"os"
)

type Config struct {
	DatabaseURL string
	AMQPURL     string
	HTTPAddr    string
	GRPCAddr    string
}

func Read() (Config, error) {
	c := Config{
		DatabaseURL: os.Getenv("PAYMENTS_DATABASE_URL"), AMQPURL: os.Getenv("PAYMENTS_AMQP_URL"),
		HTTPAddr: valueOr("PAYMENTS_HTTP_ADDR", "127.0.0.1:8081"),
		GRPCAddr: valueOr("PAYMENTS_GRPC_ADDR", "127.0.0.1:9091"),
	}
	if !endpoint(c.DatabaseURL, "postgres", "postgresql") {
		return c, errors.New("PAYMENTS_DATABASE_URL must be a PostgreSQL URL")
	}
	if !endpoint(c.AMQPURL, "amqp", "amqps") {
		return c, errors.New("PAYMENTS_AMQP_URL must be an AMQP URL")
	}
	if _, _, err := net.SplitHostPort(c.HTTPAddr); err != nil {
		return c, errors.New("PAYMENTS_HTTP_ADDR must be host:port")
	}
	if _, _, err := net.SplitHostPort(c.GRPCAddr); err != nil {
		return c, errors.New("PAYMENTS_GRPC_ADDR must be host:port")
	}
	return c, nil
}

func endpoint(raw string, schemes ...string) bool {
	u, err := url.Parse(raw)
	if err != nil || u.Hostname() == "" || u.Fragment != "" {
		return false
	}
	for _, scheme := range schemes {
		if u.Scheme == scheme {
			return true
		}
	}
	return false
}

func valueOr(key, fallback string) string {
	if value := os.Getenv(key); value != "" {
		return value
	}
	return fallback
}
