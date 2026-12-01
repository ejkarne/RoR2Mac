// Writes into code memory on Apple Silicon for mod loaders (MonoMod detours).
// Mono's compiled code lives in MAP_JIT memory, which a thread can only write after
// pthread_jit_write_protect_np(0) and can't execute meanwhile: the copy, the switch back and the
// instruction cache flush must all happen here, in one native call.
#include <pthread.h>
#include <string.h>
#include <stdint.h>
#include <libkern/OSCacheControl.h>
#include <mach/mach.h>
#include <mach/mach_vm.h>
#include <sys/mman.h>
#include <unistd.h>

// 0: written, -1: the destination's memory couldn't be found or made writable
int ror2mac_code_write(void *dst, const void *src, size_t n)
{
    mach_vm_address_t addr = (mach_vm_address_t)dst;
    mach_vm_size_t size = 0;
    vm_region_basic_info_data_64_t info;
    mach_msg_type_number_t count = VM_REGION_BASIC_INFO_COUNT_64;
    mach_port_t object = MACH_PORT_NULL;
    if (mach_vm_region(mach_task_self(), &addr, &size, VM_REGION_BASIC_INFO_64, (vm_region_info_t)&info, &count, &object) != KERN_SUCCESS
        || addr > (mach_vm_address_t)dst)
        return -1;
    if (info.protection & VM_PROT_WRITE) {
        if (info.protection & VM_PROT_EXECUTE) {
            // RWX region: MAP_JIT (Mono's code): switch this thread to writing
            pthread_jit_write_protect_np(0);
            memcpy(dst, src, n);
            pthread_jit_write_protect_np(1);
        } else {
            memcpy(dst, src, n);   // plain data
        }
    } else {
        // read-only (+exec) pages that aren't MAP_JIT: make them writable for the copy
        uintptr_t page = (uintptr_t)getpagesize();
        uintptr_t start = (uintptr_t)dst & ~(page - 1), end = ((uintptr_t)dst + n + page - 1) & ~(page - 1);
        int prot = (info.protection & VM_PROT_READ ? PROT_READ : 0) | (info.protection & VM_PROT_EXECUTE ? PROT_EXEC : 0);
        if (mprotect((void *)start, end - start, PROT_READ | PROT_WRITE) != 0) return -1;
        memcpy(dst, src, n);
        mprotect((void *)start, end - start, prot);
    }
    sys_icache_invalidate(dst, n);
    return 0;
}

void ror2mac_icache_flush(void *p, size_t n) { sys_icache_invalidate(p, n); }

// ---- Hooks into Unity's player (mods/loader/MacPluginTypes.cs) ----------------------------------
#include <mach-o/dyld.h>
#include <mach-o/loader.h>
#include <stdio.h>
#include <stdlib.h>

// The loaded image whose file name is `name`: its Mach-O header (offsets count from it), with its
// LC_UUID as 32 hex digits in uuid_hex (33 bytes). NULL when it isn't loaded.
const void *ror2mac_image(const char *name, char *uuid_hex)
{
    size_t nl = strlen(name);
    for (uint32_t i = 0; i < _dyld_image_count(); i++) {
        const char *path = _dyld_get_image_name(i);
        size_t pl = path ? strlen(path) : 0;
        if (pl < nl || strcmp(path + pl - nl, name) != 0 || (pl > nl && path[pl - nl - 1] != '/')) continue;
        const struct mach_header_64 *h = (const struct mach_header_64 *)_dyld_get_image_header(i);
        uuid_hex[0] = 0;
        const uint8_t *p = (const uint8_t *)(h + 1);
        for (uint32_t c = 0; c < h->ncmds; c++) {
            const struct load_command *lc = (const struct load_command *)p;
            if (lc->cmd == LC_UUID) {
                const uint8_t *u = ((const struct uuid_command *)lc)->uuid;
                for (int k = 0; k < 16; k++) snprintf(uuid_hex + 2 * k, 3, "%02x", u[k]);
            }
            p += lc->cmdsize;
        }
        return h;
    }
    return NULL;
}

// An instruction that addresses relative to where it is: it can't be moved into a trampoline as is.
// (b #4, a branch to the next instruction, is moved fine: Unity starts some functions with it.)
static int pc_relative(uint32_t ins)
{
    if ((ins & 0x7C000000) == 0x14000000) return ins != 0x14000001;   // b, bl
    return (ins & 0xFF000010) == 0x54000000      // b.cond
        || (ins & 0x7E000000) == 0x34000000      // cbz, cbnz
        || (ins & 0x7E000000) == 0x36000000      // tbz, tbnz
        || (ins & 0x1F000000) == 0x10000000      // adr, adrp
        || (ins & 0x3B000000) == 0x18000000;     // ldr (literal)
}

// ldr x16, #8; br x16; .quad dest: an absolute jump, 16 bytes, x16 is free at a function's start
static void jump(uint32_t *at, const void *dest)
{
    at[0] = 0x58000050; at[1] = 0xD61F0200;
    memcpy(at + 2, &dest, sizeof dest);
}

// Code memory for trampolines, within a b instruction's reach (+-128 MB) of `near` when that is set
static uint8_t *code_alloc(const void *near, size_t n)
{
    static uint8_t *pool; static size_t used, cap;
    if (pool && used + n <= cap && (!near || llabs((long long)((uint8_t *)pool - (uint8_t *)near)) < (100LL << 20))) {
        uint8_t *p = pool + used; used += n; return p;
    }
    cap = (size_t)getpagesize();
    for (long long step = 0; step < 100; step++) {
        // (without `near`, anywhere; with it, try addresses near it, above and below)
        void *hint = near ? (void *)(((uintptr_t)near & ~(uintptr_t)0xFFFFF) + (step % 2 ? -1 : 1) * ((step / 2 + 32) << 20)) : NULL;
        uint8_t *m = mmap(hint, cap, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANON | MAP_JIT, -1, 0);
        if (m == MAP_FAILED) continue;
        if (!near || llabs((long long)(m - (uint8_t *)near)) < (100LL << 20)) { pool = m; used = n; return m; }
        munmap(m, cap);
    }
    return NULL;
}

static void code_put(void *at, const void *src, size_t n)
{
    pthread_jit_write_protect_np(0);
    memcpy(at, src, n);
    pthread_jit_write_protect_np(1);
    sys_icache_invalidate(at, n);
}

// Sends calls of `target` to `replacement`. Returns the trampoline that runs the original (its first
// 16 bytes, moved, then a jump back), or NULL: *error is 1 when the first instructions can't be moved
// (a different player build), 2 when no code memory is left, 3 when the jump couldn't be written.
// A function that only returns (ConvertSeparatorsToPlatform on the Mac: "/" is already the separator)
// is too short for the 16-byte jump: its one instruction becomes a b to a jump placed near the player,
// and the trampoline is just a ret.
void *ror2mac_hook(void *target, const void *replacement, int *error)
{
    uint32_t head[4], j[4];
    memcpy(head, target, sizeof head);
    jump(j, replacement);
    if (head[0] == 0xD65F03C0) {   // ret
        uint32_t *t = (uint32_t *)code_alloc(target, 32);
        if (!t) { *error = 2; return NULL; }
        uint32_t stub[8] = { 0xD65F03C0 };   // [0]: the trampoline (ret); [4..7]: the jump
        memcpy(stub + 4, j, sizeof j);
        code_put(t, stub, sizeof stub);
        long long d = ((uint8_t *)(t + 4) - (uint8_t *)target) / 4;
        uint32_t b = 0x14000000 | ((uint32_t)d & 0x03FFFFFF);
        if (ror2mac_code_write(target, &b, 4) != 0) { *error = 3; return NULL; }
        *error = 0;
        return t;
    }
    for (int i = 0; i < 4; i++) if (pc_relative(head[i])) { *error = 1; return NULL; }
    uint32_t *t = (uint32_t *)code_alloc(NULL, 32);
    if (!t) { *error = 2; return NULL; }
    uint32_t tr[8];
    memcpy(tr, head, sizeof head);
    jump(tr + 4, (uint8_t *)target + 16);
    code_put(t, tr, sizeof tr);
    if (ror2mac_code_write(target, j, sizeof j) != 0) { *error = 3; return NULL; }
    *error = 0;
    return t;
}
