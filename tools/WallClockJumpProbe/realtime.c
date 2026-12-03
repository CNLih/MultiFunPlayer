/* Linux test shim. It never changes the host clock and only modifies
 * CLOCK_REALTIME reads in the explicitly preloaded test process. */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <stdlib.h>
#include <sys/syscall.h>
#include <time.h>
#include <unistd.h>

int clock_gettime(clockid_t id, struct timespec *result)
{
    int status = (int)syscall(SYS_clock_gettime, id, result);
    if (status != 0 || id != CLOCK_REALTIME) return status;
    int saved_errno = errno;
    const char *file = getenv("MFP_TEST_WALL_OFFSET_FILE");
    if (file && *file) {
        int fd = open(file, O_RDONLY | O_CLOEXEC);
        if (fd >= 0) {
            char buffer[32];
            ssize_t length = read(fd, buffer, sizeof(buffer) - 1);
            close(fd);
            if (length > 0) {
                buffer[length] = '\0';
                char *end;
                long offset = strtol(buffer, &end, 10);
                if (end != buffer && (*end == '\n' || *end == '\0') && offset >= -14400 && offset <= 14400)
                    result->tv_sec += offset;
            }
        }
    }
    errno = saved_errno;
    return 0;
}
