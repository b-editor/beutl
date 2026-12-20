// Beutl.CefWorker.Host.dll: the client DLL that CEF's bootstrapc.exe loads on Windows.
//
// Chromium's sandbox on Windows is set up by the executable that hosts CEF. Since M138 CEF ships that executable as
// bootstrapc.exe, which loads a client DLL and calls its RunConsoleMain with the sandbox info. Beutl's worker is a .NET program,
// so this DLL
//   - in the browser process (the one that was started with --beutl-worker=<Beutl.CefWorker.dll>): starts .NET in that process,
//     where the sandbox's broker has to live, and runs the worker's Main as the application host would, handing it the sandbox
//     info through the environment variable BEUTL_SANDBOX_INFO;
//   - in every process CEF starts again (--type=renderer, gpu-process, ...): runs CEF's child entry point itself, so that no
//     .NET runtime starts inside a sandboxed process.
//
// The DLL has to stay unsigned, or be signed by the signer of bootstrapc.exe and chrome_elf.dll: the bootstrap refuses a
// mixture (docs/development/native-dependencies.md). Build it with native/cef-host/build.py (README.md).

#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#define NETHOST_USE_AS_STATIC
#include <nethost.h>
#include <hostfxr.h>

#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>
#include <string>
#include <vector>

// The CEF API version this DLL selects in the processes it runs itself: CefPin.ApiVersion (src/Beutl.Html/CefPin.cs).
#define BEUTL_CEF_API_VERSION 15600

namespace
{
    // The exit codes of the browser process that are this DLL's. The worker's own are 0 to 5 (src/Beutl.CefWorker/Program.cs).
    constexpr int kExitNoWorker = 10;
    constexpr int kExitNoHostfxr = 11;
    constexpr int kExitHostfxrNotLoaded = 12;
    constexpr int kExitHostfxrEntryMissing = 13;

    // The exit codes of the processes CEF starts: the same meaning as the worker's when it runs them.
    constexpr int kChildNoCefDirectory = 1;
    constexpr int kChildCefMissing = 2;
    constexpr int kChildEntryMissing = 3;
    constexpr int kChildNotAChild = 4;

    struct cef_main_args_t
    {
        HINSTANCE instance;
    };

    typedef const char*(__cdecl* cef_api_hash_fn)(int version, int entry);
    typedef int(__cdecl* cef_execute_process_fn)(const cef_main_args_t* args, void* application, void* windows_sandbox_info);

    // A line on standard error, which the editor reads for the message of a worker that did not start.
    void Say(const wchar_t* format, ...)
    {
        wchar_t text[1024];
        va_list arguments;
        va_start(arguments, format);
        _vsnwprintf_s(text, _TRUNCATE, format, arguments);
        va_end(arguments);

        std::wstring line = L"Beutl.CefWorker.Host: ";
        line += text;
        line += L"\r\n";
        OutputDebugStringW(line.c_str());

        int bytes = WideCharToMultiByte(CP_UTF8, 0, line.c_str(), static_cast<int>(line.size()), nullptr, 0, nullptr, nullptr);
        if (bytes <= 0)
        {
            return;
        }

        std::string utf8(static_cast<size_t>(bytes), '\0');
        WideCharToMultiByte(CP_UTF8, 0, line.c_str(), static_cast<int>(line.size()), utf8.data(), bytes, nullptr, nullptr);
        HANDLE error = GetStdHandle(STD_ERROR_HANDLE);
        if (error != nullptr && error != INVALID_HANDLE_VALUE)
        {
            DWORD written = 0;
            WriteFile(error, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr);
        }
    }

    bool IsBlank(wchar_t c)
    {
        return c == L' ' || c == L'\t';
    }

    // The command line as the C runtime and CommandLineToArgvW split it: blanks separate, quotes group, and a backslash
    // escapes only the quote it comes before. Done here so that the DLL needs no shell32, and so that a path with characters
    // outside the ANSI code page arrives whole, which the narrow argv of RunConsoleMain cannot promise.
    std::vector<std::wstring> ParseCommandLine(const wchar_t* text)
    {
        std::vector<std::wstring> arguments;
        const wchar_t* p = text;

        // The program name: quotes group, and nothing is escaped.
        std::wstring argument;
        bool quoted = false;
        while (*p != 0 && (quoted || !IsBlank(*p)))
        {
            if (*p == L'"')
            {
                quoted = !quoted;
            }
            else
            {
                argument += *p;
            }

            ++p;
        }

        arguments.push_back(argument);
        while (true)
        {
            while (IsBlank(*p))
            {
                ++p;
            }

            if (*p == 0)
            {
                break;
            }

            argument.clear();
            quoted = false;
            while (*p != 0 && (quoted || !IsBlank(*p)))
            {
                size_t backslashes = 0;
                while (*p == L'\\')
                {
                    ++backslashes;
                    ++p;
                }

                if (*p == L'"')
                {
                    argument.append(backslashes / 2, L'\\');
                    if (backslashes % 2 == 1)
                    {
                        argument += L'"';
                    }
                    else
                    {
                        quoted = !quoted;
                    }

                    ++p;
                }
                else
                {
                    argument.append(backslashes, L'\\');
                    if (*p != 0 && (quoted || !IsBlank(*p)))
                    {
                        argument += *p;
                        ++p;
                    }
                }
            }

            arguments.push_back(argument);
        }

        return arguments;
    }

    bool StartsWith(const std::wstring& text, const wchar_t* prefix)
    {
        return text.compare(0, wcslen(prefix), prefix) == 0;
    }

    // The value of --<name>=<value>, or empty.
    std::wstring SwitchValue(const std::vector<std::wstring>& arguments, const wchar_t* name)
    {
        std::wstring prefix = std::wstring(L"--") + name + L"=";
        for (const std::wstring& argument : arguments)
        {
            if (StartsWith(argument, prefix.c_str()))
            {
                return argument.substr(prefix.size());
            }
        }

        return std::wstring();
    }

    bool IsChild(const std::vector<std::wstring>& arguments)
    {
        for (const std::wstring& argument : arguments)
        {
            if (StartsWith(argument, L"--type="))
            {
                return true;
            }
        }

        return false;
    }

    std::wstring ParentDirectory(const std::wstring& path)
    {
        size_t slash = path.find_last_of(L"\\/");
        return slash == std::wstring::npos ? std::wstring() : path.substr(0, slash);
    }

    std::wstring LeafName(const std::wstring& path)
    {
        size_t slash = path.find_last_of(L"\\/");
        return slash == std::wstring::npos ? path : path.substr(slash + 1);
    }

    bool SameName(const std::wstring& a, const wchar_t* b)
    {
        return _wcsicmp(a.c_str(), b) == 0;
    }

    // hostfxr.dll is at <root>\host\fxr\<version> in an installation of .NET, and next to the application in a self-contained
    // one; the host needs the root of the first, and the folder of the second.
    std::wstring DotnetRoot(const std::wstring& hostfxrPath)
    {
        std::wstring version = ParentDirectory(hostfxrPath);
        std::wstring fxr = ParentDirectory(version);
        std::wstring host = ParentDirectory(fxr);
        if (SameName(LeafName(fxr), L"fxr") && SameName(LeafName(host), L"host"))
        {
            return ParentDirectory(host);
        }

        return version;
    }

    std::wstring ExecutablePath()
    {
        std::wstring path(MAX_PATH, L'\0');
        while (true)
        {
            DWORD length = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
            if (length == 0)
            {
                return std::wstring();
            }

            if (length < path.size())
            {
                path.resize(length);
                return path;
            }

            path.resize(path.size() * 2);
        }
    }

    // A process CEF started (--type=...): CEF's entry point, from the libcef.dll of the CEF folder that the browser process put
    // on the command line (--beutl-cef-dir=). The sandbox may already be closing in on this process, so it does no more than
    // that.
    int RunChild(const std::vector<std::wstring>& arguments, void* sandboxInfo)
    {
        std::wstring directory = SwitchValue(arguments, L"beutl-cef-dir");
        if (directory.empty())
        {
            Say(L"a process of CEF was started without --beutl-cef-dir=");
            return kChildNoCefDirectory;
        }

        std::wstring library = directory + L"\\Release\\libcef.dll";
        HMODULE cef = LoadLibraryExW(library.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
        if (cef == nullptr)
        {
            Say(L"%s did not load (error %lu)", library.c_str(), GetLastError());
            return kChildCefMissing;
        }

        auto apiHash = reinterpret_cast<cef_api_hash_fn>(GetProcAddress(cef, "cef_api_hash"));
        auto execute = reinterpret_cast<cef_execute_process_fn>(GetProcAddress(cef, "cef_execute_process"));
        if (apiHash == nullptr || execute == nullptr)
        {
            return kChildEntryMissing;
        }

        apiHash(BEUTL_CEF_API_VERSION, 0);
        cef_main_args_t mainArguments{ GetModuleHandleW(nullptr) };
        int code = execute(&mainArguments, nullptr, sandboxInfo);
        return code >= 0 ? code : kChildNotAChild;
    }

    // The browser process: the worker's Main, hosted as the application host does it for the worker's own executable, in this
    // process. The sandbox info reaches it through the environment, and it removes it again.
    int RunBrowser(const std::vector<std::wstring>& arguments, void* sandboxInfo)
    {
        std::wstring worker = SwitchValue(arguments, L"beutl-worker");
        if (worker.empty())
        {
            Say(L"the worker's assembly is not named (--beutl-worker=)");
            return kExitNoWorker;
        }

        // Where hostfxr is, found as for an application whose executable is next to the worker: its own folder first (a
        // self-contained worker), then DOTNET_ROOT, then where .NET is registered.
        get_hostfxr_parameters parameters{ sizeof(get_hostfxr_parameters), worker.c_str(), nullptr };
        size_t size = 0;
        get_hostfxr_path(nullptr, &size, &parameters);
        std::wstring hostfxrPath(size > 0 ? size : MAX_PATH, L'\0');
        size = hostfxrPath.size();
        int rc = get_hostfxr_path(hostfxrPath.data(), &size, &parameters);
        if (rc != 0)
        {
            Say(L"hostfxr was not found for %s (0x%08x); is .NET installed?", worker.c_str(), static_cast<unsigned>(rc));
            return kExitNoHostfxr;
        }

        hostfxrPath.resize(wcslen(hostfxrPath.c_str()));
        HMODULE fxr = LoadLibraryW(hostfxrPath.c_str());
        if (fxr == nullptr)
        {
            Say(L"%s did not load (error %lu)", hostfxrPath.c_str(), GetLastError());
            return kExitHostfxrNotLoaded;
        }

        auto run = reinterpret_cast<hostfxr_main_startupinfo_fn>(GetProcAddress(fxr, "hostfxr_main_startupinfo"));
        if (run == nullptr)
        {
            Say(L"%s has no hostfxr_main_startupinfo", hostfxrPath.c_str());
            return kExitHostfxrEntryMissing;
        }

        std::wstring executable = ExecutablePath();
        std::wstring root = DotnetRoot(hostfxrPath);

        // What the worker is given: this program, then its own arguments, without the one that named it.
        std::vector<const wchar_t*> forwarded;
        forwarded.push_back(executable.c_str());
        for (size_t i = 1; i < arguments.size(); i++)
        {
            if (!StartsWith(arguments[i], L"--beutl-worker="))
            {
                forwarded.push_back(arguments[i].c_str());
            }
        }

        wchar_t value[32];
        _snwprintf_s(value, _TRUNCATE, L"%llx", static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(sandboxInfo)));
        SetEnvironmentVariableW(L"BEUTL_SANDBOX_INFO", value);

        return run(static_cast<int>(forwarded.size()), forwarded.data(), executable.c_str(), root.c_str(), worker.c_str());
    }
}

// What bootstrapc.exe calls, with the sandbox info that every process of CEF has to pass to cef_execute_process (and the browser
// process to cef_initialize). The arguments are read from the wide command line, not from argv.
extern "C" __declspec(dllexport) int RunConsoleMain(int argc, char* argv[], void* sandbox_info, void* version_info)
{
    (void)argc;
    (void)argv;
    (void)version_info;
    std::vector<std::wstring> arguments = ParseCommandLine(GetCommandLineW());
    return IsChild(arguments) ? RunChild(arguments, sandbox_info) : RunBrowser(arguments, sandbox_info);
}
