/**
 * @file ini_file.cpp
 * @brief Preserve unrelated INI lines and replace configuration using a protected temporary file.
 */
#include "ini_file.h"
#include "file_security.h"
#include <atomic>
#include <cerrno>
#include <memory>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

namespace {
/** @brief Read complete binary lines, retaining their original line endings and detecting read errors. */
bool read_lines(const char* path, std::vector<std::string>& lines) {
    std::unique_ptr<FILE, decltype(&fclose)> input(fopen(path, "rb"), fclose);
    if (!input) return errno == ENOENT;

    std::string line;
    int ch;
    while ((ch = fgetc(input.get())) != EOF) {
        if (ch == 0) return false;
        line += static_cast<char>(ch);
        if (ch == '\n') {
            lines.push_back(std::move(line));
            line.clear();
        }
    }
    if (ferror(input.get())) return false;
    if (!line.empty()) lines.push_back(std::move(line));
    return fclose(input.release()) == 0;
}

/** @brief Strip INI syntax whitespace without changing stored line bytes. */
std::string_view trimmed(std::string_view text) {
    auto first = text.find_first_not_of(" \t\r\n");
    if (first == text.npos) return {};
    return text.substr(first, text.find_last_not_of(" \t\r\n") - first + 1);
}

/** @brief Compare a parsed ASCII INI section or key with its case-insensitive name. */
bool named(std::string_view parsed, const char* name) {
    return parsed.size() == strlen(name) && _strnicmp(parsed.data(), name, parsed.size()) == 0;
}

/** @brief Update the requested key and discard obsolete misplaced copies of legacy credentials. */
void edit_lines(std::vector<std::string>& lines, const char* section, const char* key, const char* value) {
    const bool credential = (named(section, "server") && named(key, "fingerprint")) ||
                            (named(section, "client") && named(key, "token"));
    const std::string setting = std::string(key) + "=" + value + "\r\n";
    size_t position = 0;
    bool inside = false, found_section = false, replaced = false;
    for (size_t i = 0; i < lines.size(); ++i) {
        auto line = trimmed(lines[i]);
        if (line.starts_with('[')) {
            auto end = line.find(']');
            if (end != line.npos) inside = named(line.substr(1, end - 1), section);
            found_section |= inside;
        } else if (!line.empty() && line.front() != ';' && line.front() != '#') {
            auto equal = line.find('=');
            if (equal != line.npos && named(trimmed(line.substr(0, equal)), key)) {
                if (inside && !replaced) {
                    lines[i] = setting;
                    replaced = true;
                } else if (inside || credential) {
                    lines[i].clear();
                }
            }
        }
        if (inside) position = i + 1;
    }
    if (replaced) return;
    if (!found_section) {
        position = lines.size();
        lines.emplace_back(std::string("[") + section + "]\r\n");
    }
    if (position && !lines[position - 1].empty() && lines[position - 1].back() != '\n')
        lines[position - 1] += "\r\n";
    if (found_section) lines.insert(lines.begin() + position, setting);
    else lines.push_back(setting);
}

/** @brief Write, flush and close a private temporary file before renaming it over the original. */
bool replace_file(const char* path, const std::vector<std::string>& lines) {
    static std::atomic<unsigned long> sequence{};
    char suffix[40];
    snprintf(suffix, sizeof(suffix), ".%lu.%lu.%lu.tmp", GetCurrentProcessId(), GetTickCount(), ++sequence);
    const auto temp = std::string(path) + suffix;
    SECURITY_ATTRIBUTES security;
    if (bb_secret_attributes(&security) != 0) return false;
    HANDLE output = CreateFileA(temp.c_str(), GENERIC_WRITE, 0, &security, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    LocalFree(security.lpSecurityDescriptor);
    if (output == INVALID_HANDLE_VALUE) return false;
    bool ok = true;
    for (const auto& line : lines) {
        DWORD written;
        if (line.size() > MAXDWORD || !WriteFile(output, line.data(), static_cast<DWORD>(line.size()), &written, nullptr)
            || written != line.size()) {
            ok = false;
            break;
        }
    }
    ok = ok && FlushFileBuffers(output);
    if (!CloseHandle(output)) ok = false;
    if (ok && MoveFileExA(temp.c_str(), path, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) return true;
    DeleteFileA(temp.c_str());
    return false;
}
}

int write_ini_setting(const char* path, const char* section, const char* key, const char* value) {
    if (!value || strpbrk(value, "\r\n") || strlen(key) + strlen(value) + 3 > ini_line_capacity) return -1;
    try {
        std::vector<std::string> lines;
        if (!read_lines(path, lines)) return -1;
        edit_lines(lines, section, key, value);
        return replace_file(path, lines) ? 0 : -1;
    } catch (const std::bad_alloc&) {
        return -1;
    } catch (const std::length_error&) {
        return -1;
    }
}
