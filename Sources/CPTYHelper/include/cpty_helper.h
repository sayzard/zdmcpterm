#ifndef CPTY_HELPER_H
#define CPTY_HELPER_H

#include <stdint.h>
#include <sys/types.h>

#ifdef __cplusplus
extern "C" {
#endif

/// Spawns a child process attached to a newly created macOS PTY (via forkpty).
/// Returns 0 on success, or errno on failure.
int zdmcpterm_spawn_pty(
    const char *executable,
    char *const argv[],
    char *const envp[],
    const char *working_directory,
    uint16_t cols,
    uint16_t rows,
    uint16_t width_pixels,
    uint16_t height_pixels,
    int *out_master_fd,
    pid_t *out_child_pid
);

/// Updates PTY window size (TIOCSWINSZ). Returns 0 on success, or errno on failure.
int zdmcpterm_resize_pty(
    int master_fd,
    uint16_t cols,
    uint16_t rows,
    uint16_t width_pixels,
    uint16_t height_pixels
);

/// Sends a signal to the process group (and process) of child_pid.
int zdmcpterm_signal_pty(pid_t child_pid, int sig);

/// Non-blocking waitpid check. Returns:
///   1 if child exited (out_exit_code set),
///   0 if still running,
///  -1 on error.
int zdmcpterm_waitpid_nonblocking(pid_t child_pid, int *out_exit_code);

/// Blocking waitpid. Returns 0 on success (out_exit_code set), or errno on error.
int zdmcpterm_waitpid_blocking(pid_t child_pid, int *out_exit_code);

#ifdef __cplusplus
}
#endif

#endif // CPTY_HELPER_H
