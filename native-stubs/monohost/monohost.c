// Run a .NET program on Unity's own Mono runtime (the one inside the Mac player), so the build needs no
// separate Mono install: tools/build-mac.sh runs the Mono C# compiler (mcs.exe) and the IL patcher with it.
//
//   monohost <libmonobdwgc-2.0.dylib> <class library dir> <mono etc dir> <program.exe> [args...]
//
// The class library dir is Unity's unityjit-macos profile; Mono looks for its native helper
// (libmono-native.dylib, from the player's Frameworks) in <class library dir>/../lib. Exits with the
// program's exit code.
#include <dlfcn.h>
#include <stdio.h>

int main(int argc, char **argv)
{
    if (argc < 5) {
        fprintf(stderr, "usage: monohost <libmonobdwgc-2.0.dylib> <class libraries> <etc> <program.exe> [args...]\n");
        return 2;
    }
    void *h = dlopen(argv[1], RTLD_NOW | RTLD_GLOBAL);
    if (!h) { fprintf(stderr, "monohost: %s\n", dlerror()); return 2; }
    void (*set_assemblies_path)(const char *) = dlsym(h, "mono_set_assemblies_path");
    void (*set_dirs)(const char *, const char *) = dlsym(h, "mono_set_dirs");
    void (*config_parse)(const char *) = dlsym(h, "mono_config_parse");
    void *(*jit_init)(const char *, const char *) = dlsym(h, "mono_jit_init_version");
    void *(*open_assembly)(void *, const char *) = dlsym(h, "mono_domain_assembly_open");
    int (*jit_exec)(void *, void *, int, char **) = dlsym(h, "mono_jit_exec");
    int (*exit_code)(void) = dlsym(h, "mono_environment_exitcode_get");
    if (!set_assemblies_path || !jit_init || !open_assembly || !jit_exec) {
        fprintf(stderr, "monohost: %s is missing Mono's embedding functions\n", argv[1]);
        return 2;
    }
    set_assemblies_path(argv[2]);
    if (set_dirs) set_dirs(argv[2], argv[3]);
    if (config_parse) config_parse(NULL);
    void *domain = jit_init(argv[4], "v4.0.30319");
    void *assembly = open_assembly(domain, argv[4]);
    if (!assembly) { fprintf(stderr, "monohost: cannot open %s\n", argv[4]); return 2; }
    int r = jit_exec(domain, assembly, argc - 4, argv + 4);
    return exit_code ? exit_code() : r;
}
