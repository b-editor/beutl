#pragma once
#include <rtc/rtc.hpp>
#include <string>

#ifdef _WIN32
#define API extern "C" __declspec(dllexport)
#else
#define API extern "C" __attribute__((visibility("default")))
#endif

struct IceServer { const char *url; const char *username; const char *password; };
// Why the last call on this thread has failed (beutl_rtc_error).
extern thread_local std::string lastError;
rtc::Configuration configure(const IceServer *servers, int count);
