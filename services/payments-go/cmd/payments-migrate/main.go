package main

import (
	"context"
	"log/slog"
	"os"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/migrations"
	"github.com/jackc/pgx/v5"
)

func main() {
	ctx, cancel := context.WithTimeout(context.Background(), time.Minute)
	defer cancel()
	url := os.Getenv("PAYMENTS_MIGRATOR_URL")
	if url == "" {
		slog.Error("PAYMENTS_MIGRATOR_URL is required")
		os.Exit(1)
	}
	conn, err := pgx.Connect(ctx, url)
	if err != nil {
		slog.Error("migration connection failed")
		os.Exit(1)
	}
	defer conn.Close(ctx)
	if err := migrations.Apply(ctx, conn); err != nil {
		slog.Error("payments migration failed", "error", err)
		os.Exit(1)
	}
	slog.Info("payments migrations applied")
}
