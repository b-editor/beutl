// Beutl.CefWorker.Helper: the program CEF starts for its zygote and its other child processes on Linux, so that Chromium's
// sandbox can run under the HTML worker, which is a .NET program.
//
// Chromium builds its sandbox in a zygote: a process that forks the processes which draw pages. A .NET process cannot be
// forked (the copy holds one thread of the runtime), so the worker's own program cannot be the zygote. CEF starts the program
// that CefSettings.browser_subprocess_path names for the zygote and for every other child; this one only loads libcef.so and
// hands the process to cef_execute_process, so no .NET runtime ever starts in a page's process.
//
//   Beutl.CefWorker.Helper --type=zygote --beutl-cef-dir=<CEF folder> ...   (as CEF starts it)
//   Beutl.CefWorker.Helper --probe-userns                                    (exit 0 when the sandbox can be built here)
//
// Exit codes: the process's own for a child; 1 for a failed probe; 2 no CEF folder; 3 libcef.so did not load.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <sched.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <unistd.h>

// The CEF_API_VERSION the worker's bindings were generated for: CefPin.ApiVersion (a test compares the two).
#define BEUTL_CEF_API_VERSION 15600

typedef struct
{
    int argc;
    char** argv;
} cef_main_args_t;

typedef const char* (*cef_api_hash_fn)(int version, int entry);
typedef int (*cef_execute_process_fn)(const cef_main_args_t* args, void* application, void* windows_sandbox_info);

// The CEF folder: the switch the worker adds to every process CEF starts, or, for a try by hand, the environment.
static const char* find_cef_dir(int argc, char** argv)
{
    static const char prefix[] = "--beutl-cef-dir=";
    for (int i = 1; i < argc; i++)
    {
        if (strncmp(argv[i], prefix, sizeof(prefix) - 1) == 0 && argv[i][sizeof(prefix) - 1] != 0)
        {
            return argv[i] + sizeof(prefix) - 1;
        }
    }

    const char* environment = getenv("BEUTL_CEF_DIR");
    return environment != NULL && *environment != 0 ? environment : NULL;
}

enum probe_step
{
    STEP_NONE = 0,
    STEP_NEW_USER_NAMESPACE,
    STEP_SETGROUPS,
    STEP_UID_MAP,
    STEP_GID_MAP,
    STEP_NEW_NAMESPACES,
};

static const char* describe_step(int step)
{
    switch (step)
    {
        case STEP_NEW_USER_NAMESPACE: return "creating a user namespace";
        case STEP_SETGROUPS: return "denying setgroups in the user namespace";
        case STEP_UID_MAP: return "mapping the user id in the user namespace";
        case STEP_GID_MAP: return "mapping the group id in the user namespace";
        case STEP_NEW_NAMESPACES: return "creating mount, pid and network namespaces inside it";
        default: return "probing";
    }
}

static int write_file(const char* path, const char* text)
{
    int fd = open(path, O_WRONLY);
    if (fd < 0)
    {
        return -1;
    }

    ssize_t written = write(fd, text, strlen(text));
    int saved = errno;
    close(fd);
    errno = saved;
    return written < 0 ? -1 : 0;
}

// What the zygote needs: a new user namespace, and inside it new mount, pid and network namespaces. A system can allow the
// first and refuse the rest (AppArmor's restriction of unprivileged user namespaces does), so all of it is tried, in a child
// that exits at once. On failure the step and errno come back through a pipe.
static int probe_user_namespaces(void)
{
    int pipefd[2];
    if (pipe(pipefd) != 0)
    {
        fprintf(stderr, "pipe: %s\n", strerror(errno));
        return 1;
    }

    pid_t child = fork();
    if (child < 0)
    {
        fprintf(stderr, "fork: %s\n", strerror(errno));
        return 1;
    }

    if (child == 0)
    {
        close(pipefd[0]);
        int report[2] = { STEP_NONE, 0 };
        uid_t uid = getuid();
        gid_t gid = getgid();
        char map[64];
        do
        {
            if (unshare(CLONE_NEWUSER) != 0) { report[0] = STEP_NEW_USER_NAMESPACE; break; }
            // The kernel wants setgroups denied before a group map can be written by a process without privileges.
            if (write_file("/proc/self/setgroups", "deny") != 0 && errno != ENOENT) { report[0] = STEP_SETGROUPS; break; }
            snprintf(map, sizeof(map), "0 %d 1", (int)uid);
            if (write_file("/proc/self/uid_map", map) != 0) { report[0] = STEP_UID_MAP; break; }
            snprintf(map, sizeof(map), "0 %d 1", (int)gid);
            if (write_file("/proc/self/gid_map", map) != 0) { report[0] = STEP_GID_MAP; break; }
            if (unshare(CLONE_NEWNS | CLONE_NEWPID | CLONE_NEWNET) != 0) { report[0] = STEP_NEW_NAMESPACES; break; }
        }
        while (0);

        report[1] = errno;
        if (report[0] != STEP_NONE)
        {
            (void)!write(pipefd[1], report, sizeof(report));
        }

        _exit(report[0] == STEP_NONE ? 0 : 1);
    }

    close(pipefd[1]);
    int report[2] = { STEP_NONE, 0 };
    ssize_t read_count = read(pipefd[0], report, sizeof(report));
    close(pipefd[0]);

    int status = 0;
    if (waitpid(child, &status, 0) < 0 || !WIFEXITED(status) || WEXITSTATUS(status) != 0)
    {
        if (read_count == (ssize_t)sizeof(report) && report[0] != STEP_NONE)
        {
            fprintf(stderr, "%s: %s\n", describe_step(report[0]), strerror(report[1]));
        }
        else
        {
            fprintf(stderr, "the probe process did not finish\n");
        }

        return 1;
    }

    return 0;
}

int main(int argc, char** argv)
{
    if (argc == 2 && strcmp(argv[1], "--probe-userns") == 0)
    {
        return probe_user_namespaces();
    }

    const char* directory = find_cef_dir(argc, argv);
    if (directory == NULL)
    {
        fprintf(stderr, "Beutl.CefWorker.Helper: the CEF folder is not given (--beutl-cef-dir=).\n");
        return 2;
    }

    char library[4096];
    if (snprintf(library, sizeof(library), "%s/Release/libcef.so", directory) >= (int)sizeof(library))
    {
        fprintf(stderr, "Beutl.CefWorker.Helper: the CEF folder's name is too long.\n");
        return 2;
    }

    void* handle = dlopen(library, RTLD_NOW | RTLD_GLOBAL);
    if (handle == NULL)
    {
        fprintf(stderr, "Beutl.CefWorker.Helper: %s\n", dlerror());
        return 3;
    }

    cef_api_hash_fn api_hash = (cef_api_hash_fn)dlsym(handle, "cef_api_hash");
    cef_execute_process_fn execute_process = (cef_execute_process_fn)dlsym(handle, "cef_execute_process");
    if (api_hash == NULL || execute_process == NULL)
    {
        fprintf(stderr, "Beutl.CefWorker.Helper: libcef.so lacks the entry points of CEF's C API.\n");
        return 3;
    }

    // The first call selects the API version the library serves, and has to come before any other.
    (void)api_hash(BEUTL_CEF_API_VERSION, 0);

    cef_main_args_t args = { argc, argv };
    int code = execute_process(&args, NULL, NULL);
    return code >= 0 ? code : 1;
}
