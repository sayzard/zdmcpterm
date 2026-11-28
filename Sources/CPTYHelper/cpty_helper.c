#include "cpty_helper.h"

#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/wait.h>
#include <termios.h>
#include <unistd.h>
#include <util.h>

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
) {
    if (!executable || !argv || !envp || !out_master_fd || !out_child_pid) {
        return EINVAL;
    }

    struct winsize ws;
    memset(&ws, 0, sizeof(ws));
    ws.ws_col = cols > 0 ? cols : 80;
    ws.ws_row = rows > 0 ? rows : 24;
    ws.ws_xpixel = width_pixels;
    ws.ws_ypixel = height_pixels;

    struct termios term;
    memset(&term, 0, sizeof(term));
    term.c_iflag = ICRNL | IXON | IXANY | IMAXBEL | BRKINT | IUTF8;
    term.c_oflag = OPOST | ONLCR;
    term.c_cflag = CREAD | CS8 | HUPCL;
    term.c_lflag = ICANON | ISIG | IEXTEN | ECHO | ECHOE | ECHOK | ECHOKE | ECHOCTL;
    cfsetispeed(&term, B38400);
    cfsetospeed(&term, B38400);
    term.c_cc[VEOF] = 4;      // Ctrl-D
    term.c_cc[VEOL] = 0xff;
    term.c_cc[VEOL2] = 0xff;
    term.c_cc[VERASE] = 0x7f; // DEL
    term.c_cc[VWERASE] = 23;  // Ctrl-W
    term.c_cc[VKILL] = 21;    // Ctrl-U
    term.c_cc[VREPRINT] = 18; // Ctrl-R
    term.c_cc[VINTR] = 3;     // Ctrl-C
    term.c_cc[VQUIT] = 28;    // Ctrl-\
    term.c_cc[VSUSP] = 26;    // Ctrl-Z
    term.c_cc[VDSUSP] = 25;   // Ctrl-Y
    term.c_cc[VSTART] = 17;   // Ctrl-Q
    term.c_cc[VSTOP] = 19;    // Ctrl-S
    term.c_cc[VLNEXT] = 22;   // Ctrl-V
    term.c_cc[VDISCARD] = 15; // Ctrl-O
    term.c_cc[VMIN] = 1;
    term.c_cc[VTIME] = 0;
    term.c_cc[VSTATUS] = 20;  // Ctrl-T

    int master_fd = -1;
    pid_t pid = forkpty(&master_fd, NULL, &term, &ws);
    if (pid < 0) {
        return errno;
    }

    if (pid == 0) {
        // Child process: reset signals to defaults
        signal(SIGINT, SIG_DFL);
        signal(SIGQUIT, SIG_DFL);
        signal(SIGTSTP, SIG_DFL);
        signal(SIGTTIN, SIG_DFL);
        signal(SIGTTOU, SIG_DFL);
        signal(SIGCHLD, SIG_DFL);
        signal(SIGPIPE, SIG_DFL);

        // Close inherited file descriptors > 2
        int max_fd = (int)sysconf(_SC_OPEN_MAX);
        if (max_fd < 0 || max_fd > 4096) {
            max_fd = 4096;
        }
        for (int fd = 3; fd < max_fd; fd++) {
            close(fd);
        }

        if (working_directory && working_directory[0] != '\0') {
            (void)chdir(working_directory);
        }

        execve(executable, argv, envp);
        _exit(127);
    }

    // Parent process: set FD_CLOEXEC and O_NONBLOCK on master_fd
    int flags = fcntl(master_fd, F_GETFD);
    if (flags >= 0) {
        (void)fcntl(master_fd, F_SETFD, flags | FD_CLOEXEC);
    }
    int status_flags = fcntl(master_fd, F_GETFL);
    if (status_flags >= 0) {
        (void)fcntl(master_fd, F_SETFL, status_flags | O_NONBLOCK);
    }

    *out_master_fd = master_fd;
    *out_child_pid = pid;
    return 0;
}

int zdmcpterm_resize_pty(
    int master_fd,
    uint16_t cols,
    uint16_t rows,
    uint16_t width_pixels,
    uint16_t height_pixels
) {
    if (master_fd < 0) {
        return EBADF;
    }
    struct winsize ws;
    memset(&ws, 0, sizeof(ws));
    ws.ws_col = cols > 0 ? cols : 80;
    ws.ws_row = rows > 0 ? rows : 24;
    ws.ws_xpixel = width_pixels;
    ws.ws_ypixel = height_pixels;

    if (ioctl(master_fd, TIOCSWINSZ, &ws) < 0) {
        return errno;
    }
    return 0;
}

int zdmcpterm_signal_pty(pid_t child_pid, int sig) {
    if (child_pid <= 0) {
        return ESRCH;
    }
    // Signal the entire process group first; fallback to direct PID
    if (kill(-child_pid, sig) < 0) {
        if (kill(child_pid, sig) < 0) {
            return errno;
        }
    }
    return 0;
}

int zdmcpterm_waitpid_nonblocking(pid_t child_pid, int *out_exit_code) {
    int status = 0;
    pid_t result = waitpid(child_pid, &status, WNOHANG);
    if (result == 0) {
        return 0;
    }
    if (result < 0) {
        return -1;
    }
    if (out_exit_code) {
        if (WIFEXITED(status)) {
            *out_exit_code = WEXITSTATUS(status);
        } else if (WIFSIGNALED(status)) {
            *out_exit_code = 128 + WTERMSIG(status);
        } else {
            *out_exit_code = 0;
        }
    }
    return 1;
}

int zdmcpterm_waitpid_blocking(pid_t child_pid, int *out_exit_code) {
    int status = 0;
    pid_t result;
    do {
        result = waitpid(child_pid, &status, 0);
    } while (result < 0 && errno == EINTR);

    if (result < 0) {
        return errno;
    }
    if (out_exit_code) {
        if (WIFEXITED(status)) {
            *out_exit_code = WEXITSTATUS(status);
        } else if (WIFSIGNALED(status)) {
            *out_exit_code = 128 + WTERMSIG(status);
        } else {
            *out_exit_code = 0;
        }
    }
    return 0;
}
