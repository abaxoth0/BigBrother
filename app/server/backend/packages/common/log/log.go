package log

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"sync"
	"time"

	"github.com/abaxoth0/Ain/logger"
	"github.com/abaxoth0/Ain/structs"
)

var DefaultLogger = &FileLogger{StdOutLogger: logger.NewStdOutLogger("")}

type record struct {
	entry   *logger.LogEntry
	flushed chan struct{}
}

// FileLogger embeds Ain's console logger to preserve source formatting and critical-level behavior.
type FileLogger struct {
	*logger.StdOutLogger
	mu      sync.RWMutex
	pending chan record
	stopped chan error
}

func (l *FileLogger) Start(directory string) error {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.pending != nil {
		return errors.New("file logger already started")
	}
	if err := os.MkdirAll(directory, 0700); err != nil {
		return err
	}
	name := "big-brother-server_[" + time.Now().Format("2006-01-02_15-04-05") + "].log"
	file, err := os.OpenFile(filepath.Join(directory, name), os.O_APPEND|os.O_CREATE|os.O_WRONLY, 0600)
	if err != nil {
		return err
	}
	l.pending = make(chan record, structs.DefaultBufferSize)
	l.stopped = make(chan error, 1)
	go writeRecords(file, l.pending, l.stopped)
	return nil
}

func writeRecords(file *os.File, pending <-chan record, stopped chan<- error) {
	encoder := json.NewEncoder(file)
	var firstError error
	for r := range pending {
		if err := encoder.Encode(r.entry); firstError == nil {
			firstError = err
		}
		if r.flushed != nil {
			if err := file.Sync(); firstError == nil {
				firstError = err
			}
			close(r.flushed)
		}
	}
	stopped <- errors.Join(firstError, file.Sync(), file.Close())
}

func (l *FileLogger) Stop() error {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.pending == nil {
		return nil
	}
	close(l.pending)
	l.pending = nil
	return <-l.stopped
}

func (l *FileLogger) Log(entry *logger.LogEntry) {
	diagnostic := entry.Level == "DEBUG" || entry.Level == "TRACE"
	if diagnostic && !DiagnosticsEnabled {
		return
	}
	critical := entry.Level == "FATAL" || entry.Level == "PANIC"
	l.mu.RLock()
	active := l.pending != nil
	if active {
		r := record{entry: entry}
		if critical {
			r.flushed = make(chan struct{})
		}
		l.pending <- r
		if critical {
			<-r.flushed
		}
	}
	l.mu.RUnlock()
	if !active && !critical {
		return
	}
	if diagnostic {
		// Ain's standalone console logger suppresses diagnostics by default.
		color := "34"
		if entry.Level == "DEBUG" {
			color = "36"
		}
		fmt.Fprintf(os.Stdout, "%s [%s: \x1b[%sm%s\x1b[0m] %s %s\n", entry.Timestamp.Format("2006/01/02 15:04:05"), entry.Source, color, entry.Level, entry.Message, entry.Meta.String())
		return
	}
	l.StdOutLogger.Log(entry)
}

func Directory() string {
	exe, err := os.Executable()
	if err != nil {
		return filepath.Join("logs", "server")
	}
	return filepath.Join(filepath.Dir(exe), "logs", "server")
}
