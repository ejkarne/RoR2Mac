// libAkSoundEngineCompat.dylib for packaged build kits (tools/package-kit.sh), which can't compile the
// per-build stub list of tools/wwise-compat.py: the IL patcher (RoR2_MAC_AK_COMPAT_ENTRY) points every
// Wwise entry point without a macOS counterpart at this one function. It returns 0 in both the integer
// and the floating-point return register, a safe default for any signature (void, bool, int, pointer, float).
.text
.globl _ror2mac_ak_zero
.p2align 2
_ror2mac_ak_zero:
  mov x0, #0
  fmov d0, xzr
  ret
