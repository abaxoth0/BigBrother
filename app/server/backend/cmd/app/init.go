package app

import "bigbrother_server_backend/packages/common/log"

func InitDefaults() {
	if err := log.DefaultLogger.Start(log.Directory()); err != nil {
		appLogger.Fatal("Failed to initialize default logger", err.Error(), nil)
	}
	appLogger.Info("Initializing default logger: OK", nil)
}
