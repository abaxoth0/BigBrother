include ../../../lib/common/version.mk
include ../../../lib/common/build.mk

all: $(BUILD_MODE)

debug release: app_windows_amd64.syso
	mkdir -p build
	CGO_ENABLED=0 GOOS=windows GOARCH=amd64 go build -trimpath -o "build/BigBrother Web Proxy.exe" .

app_windows_amd64.syso: app.rc $(BB_VERSION_DEPS)
	x86_64-w64-mingw32-windres $(BB_RESOURCE_VERSION_FLAGS) -i $< -o $@

.PHONY: all debug release
