/**
 * @file ini_file.h
 * @brief Checked persistence for the private client configuration.
 */
#pragma once
#include <cstddef>

/** @brief Capacity of one parsed INI line including its terminator. */
inline constexpr std::size_t ini_line_capacity = 512;

/** @brief Replace one INI setting, returning zero only after a durable write and atomic rename. */
int write_ini_setting(const char* path, const char* section, const char* key, const char* value);
