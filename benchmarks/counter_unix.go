//go:build !windows

package main

import "time"

var processStart = time.Now()

func ticks() int64 {
	return time.Since(processStart).Nanoseconds()
}

func microseconds(ticks int64) float64 {
	return float64(ticks) / 1000
}
