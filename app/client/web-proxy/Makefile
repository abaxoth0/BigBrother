include ../../../lib/common/version.mk
include ../../../lib/common/build.mk

all: $(BUILD_MODE)

debug release: app_windows_amd64.syso
	mkdir -p build
	CGO_ENABLED=0 GOOS=windows GOARCH=amd64 go build -trimpath -o "build/BigBrother Web Proxy Worker.exe" .
	x86_64-w64-mingw32-windres $(BB_RESOURCE_VERSION_FLAGS) -i app.rc -o build/controller.o
	x86_64-w64-mingw32-g++ $(BB_VERSION_FLAGS) $(if $(filter release,$(BUILD_MODE)),-DNDEBUG -O2,-DDEBUG -g3 -O0) -Wall -std=c++20 -static -DBB_INFRASTRUCTURE -I../../../lib/common ../controllers/controller.cpp build/controller.o -ladvapi32 -o "build/BigBrother Web Proxy.exe"

app_windows_amd64.syso: app.rc $(BB_VERSION_DEPS)
	x86_64-w64-mingw32-windres $(BB_RESOURCE_VERSION_FLAGS) -i $< -o $@

.PHONY: all debug release
