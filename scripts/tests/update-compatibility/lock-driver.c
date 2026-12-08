#include <stdio.h>
#include <windows.h>

int main(void) {
    HANDLE driver = CreateFileW(L"C:\\bridge\\WinDivert64.sys", GENERIC_READ, FILE_SHARE_READ,
                                NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (driver == INVALID_HANDLE_VALUE) return 1;
    puts("locked");
    fflush(stdout);
    getchar();
    CloseHandle(driver);
    return 0;
}
