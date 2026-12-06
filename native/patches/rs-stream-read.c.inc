/*
 * Streaming-read patch for the rs1729 RS decoders (https://github.com/rs1729/RS).
 *
 * SPDX-License-Identifier: GPL-3.0-or-later
 *
 * This file is a modification of a GPL-3.0 work and is therefore itself licensed under
 * GPL-3.0-or-later. It is injected into demod_mod.c by native/build-decoders.ps1 to produce
 * the decoder executables. It is deliberately kept out of the StratoTrace application sources
 * so that no GPL-licensed code is compiled into, or linked with, the application itself.
 *
 * Rationale: upstream treats any short read as end-of-stream. That is correct for a finished
 * capture file, but fatal for a live feed: a read at the current end of a pipe or of a file
 * still being appended reports EOF, and the decoder exits. Clearing the EOF flag and waiting
 * makes the decoder block until more data arrives, which is the behaviour a live SDR needs.
 *
 * The wait applies ONLY to pipes. A regular file must still end at EOF, otherwise decoding a
 * finished capture would spin forever. RS_STREAM=1 forces waiting, RS_STREAM=0 disables it.
 */
#include "demod_mod.h"

#ifdef _WIN32
#include <windows.h>
#include <io.h>
#define RS_YIELD() Sleep(1)
#else
#include <unistd.h>
#include <sys/stat.h>
#define RS_YIELD() usleep(1000)
#endif

/* -1 = auto-detect from the stream type, 0 = never wait, 1 = always wait. */
static int rs_stream_mode = -2;

static int rs_should_wait(FILE *fp) {
    if (rs_stream_mode == -2) {
        const char *env = getenv("RS_STREAM");
        if (env && env[0] == '0') rs_stream_mode = 0;
        else if (env && env[0] == '1') rs_stream_mode = 1;
        else rs_stream_mode = -1;
    }

    if (rs_stream_mode >= 0) return rs_stream_mode;

#ifdef _WIN32
    {
        intptr_t h = _get_osfhandle(_fileno(fp));
        if (h == -1) return 0;
        return GetFileType((HANDLE)h) == FILE_TYPE_PIPE;
    }
#else
    {
        struct stat st;
        if (fstat(fileno(fp), &st) != 0) return 0;
        return S_ISFIFO(st.st_mode) || S_ISSOCK(st.st_mode);
    }
#endif
}

/*
 * True once the writer has really gone away. A wait-capable stream that reports EOF may just be
 * empty for now, but once its writer has closed nothing more can arrive: waiting then would
 * keep the decoder alive forever after its host closes stdin, or after the host itself dies.
 */
static int rs_writer_closed(FILE *fp) {
#ifdef _WIN32
    intptr_t h = _get_osfhandle(_fileno(fp));
    if (h == -1) return 1;
    if (GetFileType((HANDLE)h) != FILE_TYPE_PIPE) return 0;

    DWORD available = 0;
    if (!PeekNamedPipe((HANDLE)h, NULL, 0, NULL, &available, NULL)) {
        /* ERROR_BROKEN_PIPE: the write end is closed. Any other failure is also unrecoverable. */
        return 1;
    }
    return 0;
#else
    /* On POSIX a read returns 0 from a pipe or socket only once every writer has closed it. */
    struct stat st;
    if (fstat(fileno(fp), &st) != 0) return 1;
    return S_ISFIFO(st.st_mode) || S_ISSOCK(st.st_mode);
#endif
}

static size_t fread_full(void *ptr, size_t size, size_t count, FILE *fp) {
    size_t got = 0;
    unsigned char *p = (unsigned char *)ptr;

    while (got < count) {
        size_t n = fread(p + got * size, size, count - got, fp);
        if (n == 0) {
            if (ferror(fp)) break;
            if (feof(fp)) {
                if (!rs_should_wait(fp)) break;
                if (rs_stream_mode != 1 && rs_writer_closed(fp)) break;
                clearerr(fp);
            }
            RS_YIELD();
            continue;
        }
        got += n;
    }

    return got;
}
