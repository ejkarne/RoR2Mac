// Diagnostics only: Mono JIT map from the very start (DYLD_INSERT_LIBRARIES, set by tools/bench.sh
// --trace time with RoR2_MAC_JITMAP=early). A thread waits until Mono's root domain exists, then
// installs a profiler callback writing "start size name" for every method compiled from then on to
// /tmp/perf-<pid>.map. (MacDiag's own, later start via libmacupscale is used when not preloaded.)
#include <dlfcn.h>
#include <mach-o/dyld.h>
#include <pthread.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>

static FILE *out;
static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
static void *(*code_start)(void *);
static int (*code_size)(void *);
static char *(*full_name)(void *, int);
static void (*mono_free_)(void *);

static void done(void *prof, void *method, void *jinfo)
{
    char *n = full_name(method, 1);
    pthread_mutex_lock(&lock);
    fprintf(out, "%lx %x %s\n", (unsigned long)code_start(jinfo), code_size(jinfo), n ? n : "?");
    fflush(out);
    pthread_mutex_unlock(&lock);
    if (n) mono_free_(n);
}

static void *waiter(void *arg)
{
    for (int tries = 0; tries < 120000; tries++, usleep(500)) {
        void *h = NULL;
        for (uint32_t i = 0; i < _dyld_image_count(); i++)
            if (strstr(_dyld_get_image_name(i), "libmonobdwgc")) { h = dlopen(_dyld_get_image_name(i), RTLD_NOLOAD | RTLD_LAZY); break; }
        if (!h) continue;
        void *(*root)(void) = dlsym(h, "mono_get_root_domain");
        if (!root || !root()) continue;
        code_start = dlsym(h, "mono_jit_info_get_code_start");
        code_size = dlsym(h, "mono_jit_info_get_code_size");
        full_name = dlsym(h, "mono_method_full_name");
        mono_free_ = dlsym(h, "mono_free");
        void *(*create)(void *) = dlsym(h, "mono_profiler_create");
        void (*set_done)(void *, void *) = dlsym(h, "mono_profiler_set_jit_done_callback");
        if (!code_start || !code_size || !full_name || !mono_free_ || !create || !set_done) return NULL;
        char path[64];
        snprintf(path, sizeof path, "/tmp/perf-%d.map", (int)getpid());
        if (!(out = fopen(path, "w"))) return NULL;
        set_done(create(NULL), (void *)done);
        return NULL;
    }
    return NULL;
}

__attribute__((constructor)) static void start(void)
{
    pthread_t t;
    pthread_create(&t, NULL, waiter, NULL);
    pthread_detach(t);
}
