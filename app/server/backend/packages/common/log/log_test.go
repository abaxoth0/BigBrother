package log

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"slices"
	"sync"
	"testing"

	"github.com/abaxoth0/Ain/logger"
)

func readEntries(t *testing.T, directory string) []logger.LogEntry {
	t.Helper()
	names, err := filepath.Glob(filepath.Join(directory, "*.log"))
	if err != nil || len(names) != 1 {
		t.Fatalf("expected one log: %v %v", names, err)
	}
	file, err := os.Open(names[0])
	if err != nil {
		t.Fatal(err)
	}
	defer file.Close()
	decoder := json.NewDecoder(file)
	var entries []logger.LogEntry
	for {
		var entry logger.LogEntry
		err := decoder.Decode(&entry)
		if err == io.EOF {
			return entries
		}
		if err != nil {
			t.Fatal(err)
		}
		if entry.Timestamp.IsZero() || entry.Source == "" {
			t.Fatalf("incomplete record: %+v", entry)
		}
		entries = append(entries, entry)
	}
}

func TestBuildLoggingLevels(t *testing.T) {
	directory := t.TempDir()
	output := &FileLogger{StdOutLogger: logger.NewStdOutLogger("")}
	if err := output.Start(directory); err != nil {
		t.Fatal(err)
	}
	source := logger.NewSource("BUILD_TEST", output)
	source.Info("info-probe", nil)
	source.Debug("debug-probe", nil)
	source.Trace("trace-probe", nil)
	source.Info("finished-probe", nil)
	if err := output.Stop(); err != nil {
		t.Fatal(err)
	}
	want := []string{"INFO info-probe", "INFO finished-probe"}
	if DiagnosticsEnabled {
		want = []string{"INFO info-probe", "DEBUG debug-probe", "TRACE trace-probe", "INFO finished-probe"}
	}
	var got []string
	for _, entry := range readEntries(t, directory) {
		got = append(got, entry.Level+" "+entry.Message)
	}
	if !slices.Equal(got, want) {
		t.Fatalf("logs: %v, want %v", got, want)
	}
}

func TestConcurrentProducersDrainOnShutdown(t *testing.T) {
	directory := t.TempDir()
	output := &FileLogger{StdOutLogger: logger.NewStdOutLogger("")}
	if err := output.Start(directory); err != nil {
		t.Fatal(err)
	}
	const producers, entries = 8, 32
	var workers sync.WaitGroup
	for producer := range producers {
		workers.Go(func() {
			name := fmt.Sprintf("source-%d", producer)
			source := logger.NewSource(name, output)
			for i := range entries {
				source.Info(fmt.Sprint(i), nil)
			}
		})
	}
	workers.Wait()
	if err := output.Stop(); err != nil {
		t.Fatal(err)
	}
	next := map[string]int{}
	for _, entry := range readEntries(t, directory) {
		if entry.Message != fmt.Sprint(next[entry.Source]) {
			t.Fatalf("incorrect entry order: %+v", entry)
		}
		next[entry.Source]++
	}
	for i := range producers {
		if n := next[fmt.Sprintf("source-%d", i)]; n != entries {
			t.Fatalf("producer %d wrote %d records, want %d", i, n, entries)
		}
	}
}

func TestFatalFlush(t *testing.T) {
	const key = "BB_FATAL_FLUSH_TEST_DIR"
	if directory := os.Getenv(key); directory != "" {
		if err := DefaultLogger.Start(directory); err != nil {
			t.Fatal(err)
		}
		source := logger.NewSource("EXIT", DefaultLogger)
		source.Info("before", nil)
		source.Fatal("quitting", "cause", nil)
		t.Fatal("Fatal returned")
	}
	directory := t.TempDir()
	process := exec.Command(os.Args[0], "-test.run=^TestFatalFlush$")
	process.Env = append(os.Environ(), key+"="+directory)
	if err := process.Run(); err == nil || process.ProcessState == nil || process.ProcessState.ExitCode() != 1 {
		t.Fatalf("fatal exit status: %v", err)
	}
	entries := readEntries(t, directory)
	if len(entries) != 2 || entries[0].Message != "before" || entries[1].Level != "FATAL" || entries[1].Error != "cause" {
		t.Fatalf("fatal logs: %+v", entries)
	}
}

func TestPanicFlushesBeforeRecovery(t *testing.T) {
	directory := t.TempDir()
	output := &FileLogger{StdOutLogger: logger.NewStdOutLogger("")}
	if err := output.Start(directory); err != nil {
		t.Fatal(err)
	}
	source := logger.NewSource("PANIC_TEST", output)
	func() {
		defer func() {
			if got := recover(); got != "panic-probe\ncause" {
				t.Fatalf("panic value: %v", got)
			}
		}()
		source.Panic("panic-probe", "cause", nil)
	}()
	entries := readEntries(t, directory)
	if len(entries) != 1 || entries[0].Level != "PANIC" || entries[0].Error != "cause" {
		t.Fatalf("panic record: %+v", entries)
	}
	source.Info("recovered", nil)
	if err := output.Stop(); err != nil {
		t.Fatal(err)
	}
	if got := readEntries(t, directory); len(got) != 2 || got[1].Message != "recovered" {
		t.Fatal("logging failed after recovery")
	}
}
