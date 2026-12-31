package main

import (
	"syscall"
	"unsafe"
)

var kernel32 = syscall.NewLazyDLL("kernel32.dll")
var queryCounter = kernel32.NewProc("QueryPerformanceCounter")
var queryFrequency = kernel32.NewProc("QueryPerformanceFrequency")
var counterFrequency = counterValue(queryFrequency)

func counterValue(procedure *syscall.LazyProc) int64 {
	var value int64
	success, _, err := procedure.Call(uintptr(unsafe.Pointer(&value)))
	if success == 0 {
		panic(err)
	}
	return value
}

func ticks() int64 {
	return counterValue(queryCounter)
}

func microseconds(ticks int64) float64 {
	return float64(ticks) * 1_000_000 / float64(counterFrequency)
}
