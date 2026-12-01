// MetalFX spatial upscaling for the game's render scale (resolution_scale below 1).
//
// RoR2's CameraResolutionScaler renders the scene camera into a smaller texture and stretches it to
// the screen. src/RoR2Mac/MacUpscale.cs replaces that stretch: it issues a plugin event on Unity's
// render thread, and this library encodes an MTLFXSpatialScaler pass from the small texture into a
// full-size one on Unity's own command buffer (IUnityGraphicsMetal), so it is ordered with the rest of
// the frame. If anything is missing (macOS < 13, unsupported GPU, interface mismatch) it reports failure
// and the C# side falls back to Unity's bilinear Graphics.Blit.
#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#import <MetalFX/MetalFX.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

// Unity native plugin interface (IUnityInterface.h / IUnityGraphicsMetal.h), the parts used here.
typedef void IUnityInterface;
typedef struct IUnityInterfaces {
    IUnityInterface *(*GetInterface)(unsigned long long guidHigh, unsigned long long guidLow);
    void (*RegisterInterface)(unsigned long long guidHigh, unsigned long long guidLow, IUnityInterface *ptr);
    IUnityInterface *(*GetInterfaceSplit)(unsigned long long guidHigh, unsigned long long guidLow);
    void (*RegisterInterfaceSplit)(unsigned long long guidHigh, unsigned long long guidLow, IUnityInterface *ptr);
} IUnityInterfaces;
// IUnityGraphicsMetalV1 (the first entries are the same in the older IUnityGraphicsMetal)
typedef struct IUnityGraphicsMetal {
    void *(*MetalBundle)(void);
    void *(*MetalDevice)(void);
    void *(*CurrentCommandBuffer)(void);
    void *(*CurrentCommandEncoder)(void);
    void (*EndCurrentCommandEncoder)(void);
} IUnityGraphicsMetal;
#define GUID_METAL_V1_HIGH 0x29F8F3D03833465EULL
#define GUID_METAL_V1_LOW 0x92138551C15D823DULL
#define GUID_METAL_V0_HIGH 0x992C8EAEA95811E5ULL
#define GUID_METAL_V0_LOW 0x9A62C4B5B9876117ULL

static IUnityGraphicsMetal *gMetal;
static id gScaler;            // id<MTLFXSpatialScaler>
static id gTemporal;          // id<MTLFXTemporalScaler> (temporal upscaling, below)
static MTLPixelFormat gInFmt, gOutFmt;
static NSUInteger gInW, gInH, gOutW, gOutH;
static int gStatus;           // 0 unused, 1 ok, <0 failed (see ror2mac_upscale_status)
static char gMessage[256];

static void fail(int code, NSString *msg) {
    gStatus = code;
    snprintf(gMessage, sizeof gMessage, "%s", msg.UTF8String);
}

__attribute__((visibility("default"))) void UnityPluginLoad(IUnityInterfaces *interfaces) {
    if (!interfaces) return;
    gMetal = interfaces->GetInterfaceSplit(GUID_METAL_V1_HIGH, GUID_METAL_V1_LOW);
    if (!gMetal) gMetal = interfaces->GetInterfaceSplit(GUID_METAL_V0_HIGH, GUID_METAL_V0_LOW);
}

__attribute__((visibility("default"))) void UnityPluginUnload(void) {
    gScaler = nil;
    gTemporal = nil;
    gMetal = NULL;
}

typedef struct UpscaleArgs {
    void *src;      // id<MTLTexture> of the small frame (RenderTexture.GetNativeTexturePtr)
    void *dst;      // id<MTLTexture> of the full-size output (enableRandomWrite)
    int32_t mode;   // MTLFXSpatialScalerColorProcessingMode
    int32_t pad;
} UpscaleArgs;

static void UpscaleEvent(int eventId, void *data) {
    (void)eventId;
    @autoreleasepool {
        if (!gMetal) { fail(-1, @"Unity Metal interface not available (UnityPluginLoad not called)"); return; }
        UpscaleArgs *a = data;
        id<MTLTexture> src = (__bridge id<MTLTexture>)a->src, dst = (__bridge id<MTLTexture>)a->dst;
        if (![(id)src conformsToProtocol:@protocol(MTLTexture)] || ![(id)dst conformsToProtocol:@protocol(MTLTexture)]) {
            fail(-2, @"texture pointers are not Metal textures"); return;
        }
        id<MTLDevice> device = (__bridge id<MTLDevice>)gMetal->MetalDevice();
        if (device != src.device) { fail(-3, @"Unity Metal interface layout mismatch (device)"); return; }
        if (@available(macOS 13.0, *)) {
            if (!gScaler || src.pixelFormat != gInFmt || dst.pixelFormat != gOutFmt || src.width != gInW || src.height != gInH ||
                dst.width != gOutW || dst.height != gOutH) {
                if (![MTLFXSpatialScalerDescriptor supportsDevice:device]) { fail(-4, @"MetalFX not supported on this GPU"); return; }
                MTLFXSpatialScalerDescriptor *d = [MTLFXSpatialScalerDescriptor new];
                d.colorTextureFormat = src.pixelFormat;
                d.outputTextureFormat = dst.pixelFormat;
                d.inputWidth = src.width; d.inputHeight = src.height;
                d.outputWidth = dst.width; d.outputHeight = dst.height;
                d.colorProcessingMode = (MTLFXSpatialScalerColorProcessingMode)a->mode;
                gScaler = [d newSpatialScalerWithDevice:device];
                if (!gScaler) { fail(-5, [NSString stringWithFormat:@"could not create a MetalFX scaler for %lu->%lu formats",
                                          (unsigned long)src.pixelFormat, (unsigned long)dst.pixelFormat]); return; }
                gInFmt = src.pixelFormat; gOutFmt = dst.pixelFormat;
                gInW = src.width; gInH = src.height; gOutW = dst.width; gOutH = dst.height;
            }
            id<MTLFXSpatialScaler> scaler = gScaler;
            if ((src.usage & scaler.colorTextureUsage) != scaler.colorTextureUsage || (dst.usage & scaler.outputTextureUsage) != scaler.outputTextureUsage) {
                fail(-6, [NSString stringWithFormat:@"texture usage: input %lu needs %lu, output %lu needs %lu",
                          (unsigned long)src.usage, (unsigned long)scaler.colorTextureUsage,
                          (unsigned long)dst.usage, (unsigned long)scaler.outputTextureUsage]);
                return;
            }
            id<MTLCommandBuffer> cb = (__bridge id<MTLCommandBuffer>)gMetal->CurrentCommandBuffer();
            if (![(id)cb conformsToProtocol:@protocol(MTLCommandBuffer)]) { fail(-7, @"no current command buffer"); return; }
            gMetal->EndCurrentCommandEncoder();
            scaler.colorTexture = src;
            scaler.outputTexture = dst;
            scaler.inputContentWidth = src.width;
            scaler.inputContentHeight = src.height;
            [scaler encodeToCommandBuffer:cb];
            if (gStatus == 0) { gStatus = 1; snprintf(gMessage, sizeof gMessage, "MetalFX spatial %lux%lu -> %lux%lu",
                                                      (unsigned long)gInW, (unsigned long)gInH, (unsigned long)gOutW, (unsigned long)gOutH); }
        } else {
            fail(-4, @"MetalFX needs macOS 13");
        }
    }
}

// ---- Temporal upscaling (RoR2_MAC_UPSCALER=temporal) -----------------------------------------------
// MacUpscale jitters the scene camera's projection by a sub-pixel offset each frame and copies Unity's
// motion vectors and depth into small textures; MTLFXTemporalScaler combines the jittered frames into a
// full-size image (it also anti-aliases, like TAA).
typedef struct TemporalArgs {
    void *color, *depth, *motion, *output;   // id<MTLTexture>
    float jitterX, jitterY;                   // pixels, in the input texture
    float motionScaleX, motionScaleY;         // multiplies the motion texture into input pixels
    int32_t reset, depthReversed;
} TemporalArgs;

static MTLPixelFormat gTColor, gTDepth, gTMotion, gTOut;
static NSUInteger gTInW, gTInH, gTOutW, gTOutH;
static int gTStatus;
static char gTMessage[256];

static void tfail(int code, NSString *msg) { gTStatus = code; snprintf(gTMessage, sizeof gTMessage, "%s", msg.UTF8String); }

static void TemporalEvent(int eventId, void *data) {
    (void)eventId;
    @autoreleasepool {
        if (!gMetal) { tfail(-1, @"Unity Metal interface not available"); return; }
        TemporalArgs *a = data;
        id<MTLTexture> color = (__bridge id<MTLTexture>)a->color, depth = (__bridge id<MTLTexture>)a->depth,
                       motion = (__bridge id<MTLTexture>)a->motion, out = (__bridge id<MTLTexture>)a->output;
        for (id t in @[ (id)color ?: NSNull.null, (id)depth ?: NSNull.null, (id)motion ?: NSNull.null, (id)out ?: NSNull.null ])
            if (![t conformsToProtocol:@protocol(MTLTexture)]) { tfail(-2, @"texture pointers are not Metal textures"); return; }
        id<MTLDevice> device = (__bridge id<MTLDevice>)gMetal->MetalDevice();
        if (@available(macOS 13.0, *)) {
            if (!gTemporal || color.pixelFormat != gTColor || depth.pixelFormat != gTDepth || motion.pixelFormat != gTMotion ||
                out.pixelFormat != gTOut || color.width != gTInW || color.height != gTInH || out.width != gTOutW || out.height != gTOutH) {
                if (![MTLFXTemporalScalerDescriptor supportsDevice:device]) { tfail(-4, @"MetalFX temporal scaling not supported on this GPU"); return; }
                MTLFXTemporalScalerDescriptor *d = [MTLFXTemporalScalerDescriptor new];
                d.colorTextureFormat = color.pixelFormat;
                d.depthTextureFormat = depth.pixelFormat;
                d.motionTextureFormat = motion.pixelFormat;
                d.outputTextureFormat = out.pixelFormat;
                d.inputWidth = color.width; d.inputHeight = color.height;
                d.outputWidth = out.width; d.outputHeight = out.height;
                d.autoExposureEnabled = NO;
                gTemporal = [d newTemporalScalerWithDevice:device];
                if (!gTemporal) { tfail(-5, [NSString stringWithFormat:@"could not create a MetalFX temporal scaler (color %lu depth %lu motion %lu out %lu)",
                                             (unsigned long)color.pixelFormat, (unsigned long)depth.pixelFormat, (unsigned long)motion.pixelFormat, (unsigned long)out.pixelFormat]); return; }
                gTColor = color.pixelFormat; gTDepth = depth.pixelFormat; gTMotion = motion.pixelFormat; gTOut = out.pixelFormat;
                gTInW = color.width; gTInH = color.height; gTOutW = out.width; gTOutH = out.height;
                a->reset = 1;
            }
            id<MTLFXTemporalScaler> s = gTemporal;
            if ((color.usage & s.colorTextureUsage) != s.colorTextureUsage || (depth.usage & s.depthTextureUsage) != s.depthTextureUsage ||
                (motion.usage & s.motionTextureUsage) != s.motionTextureUsage || (out.usage & s.outputTextureUsage) != s.outputTextureUsage) {
                tfail(-6, @"texture usage does not match what MetalFX needs"); return;
            }
            id<MTLCommandBuffer> cb = (__bridge id<MTLCommandBuffer>)gMetal->CurrentCommandBuffer();
            if (![(id)cb conformsToProtocol:@protocol(MTLCommandBuffer)]) { tfail(-7, @"no current command buffer"); return; }
            gMetal->EndCurrentCommandEncoder();
            s.colorTexture = color; s.depthTexture = depth; s.motionTexture = motion; s.outputTexture = out;
            s.inputContentWidth = color.width; s.inputContentHeight = color.height;
            s.jitterOffsetX = a->jitterX; s.jitterOffsetY = a->jitterY;
            s.motionVectorScaleX = a->motionScaleX; s.motionVectorScaleY = a->motionScaleY;
            s.reset = a->reset != 0;
            s.depthReversed = a->depthReversed != 0;
            [s encodeToCommandBuffer:cb];
            if (gTStatus == 0) { gTStatus = 1; snprintf(gTMessage, sizeof gTMessage, "MetalFX temporal %lux%lu -> %lux%lu",
                                                        (unsigned long)gTInW, (unsigned long)gTInH, (unsigned long)gTOutW, (unsigned long)gTOutH); }
        } else {
            tfail(-4, @"MetalFX needs macOS 13");
        }
    }
}

__attribute__((visibility("default"))) void *ror2mac_temporal_event(void) { return (void *)TemporalEvent; }
__attribute__((visibility("default"))) int ror2mac_temporal_status(void) { return gTStatus; }
__attribute__((visibility("default"))) const char *ror2mac_temporal_message(void) { return gTMessage; }

// Diagnostics: capture the GPU work of the next frames into a .gputrace document (MacDiag !gpucapture).
// Metal only allows this when the game was started with MTL_CAPTURE_ENABLED=1.
__attribute__((visibility("default"))) int ror2mac_capture_begin(const char *path) {
    @autoreleasepool {
        if (!gMetal) return -1;
        id<MTLDevice> device = (__bridge id<MTLDevice>)gMetal->MetalDevice();
        MTLCaptureManager *m = [MTLCaptureManager sharedCaptureManager];
        if (![m supportsDestination:MTLCaptureDestinationGPUTraceDocument]) return -2;
        MTLCaptureDescriptor *d = [MTLCaptureDescriptor new];
        d.captureObject = device;
        d.destination = MTLCaptureDestinationGPUTraceDocument;
        d.outputURL = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]];
        NSError *err = nil;
        if (![m startCaptureWithDescriptor:d error:&err]) { snprintf(gMessage, sizeof gMessage, "%s", err.localizedDescription.UTF8String); return -3; }
        return 0;
    }
}
__attribute__((visibility("default"))) void ror2mac_capture_end(void) { [[MTLCaptureManager sharedCaptureManager] stopCapture]; }

__attribute__((visibility("default"))) void *ror2mac_upscale_event(void) { return (void *)UpscaleEvent; }
__attribute__((visibility("default"))) int ror2mac_upscale_status(void) { return gStatus; }
__attribute__((visibility("default"))) const char *ror2mac_upscale_message(void) { return gMessage; }
__attribute__((visibility("default"))) int ror2mac_upscale_loaded(void) { return gMetal != NULL; }


// Diagnostics (MacDiag !shadowmap): record the size of depth-only render passes (shadow maps) by
// hooking -renderCommandEncoderWithDescriptor: on Unity's command buffer class. Installed on request only.
#import <objc/runtime.h>
static IMP gOrigRce;
static int gDepthOnlyW, gDepthOnlyH, gDepthOnlyMaxW, gDepthOnlyMaxH, gDepthOnlyCount;
static id gLastDepthOnlyEnc;
static NSMutableDictionary *gDepthOnlyLabels;   // "label WxH" -> count
static NSMutableArray *gSeq; static int gSeqLeft;   // (MacDiag !passlist: the next n render passes in order)
static NSString *AttDesc(MTLRenderPassAttachmentDescriptor *a) {
    static const char *ld[] = {"DontCare", "Load", "Clear"}, *st[] = {"DontCare", "Store", "Resolve", "StoreResolve", "Unknown", "Custom"};
    static const char *sm[] = {"Shared", "Managed", "Private", "Memoryless"};
    long comp = -1;
    if ([(id)a.texture respondsToSelector:@selector(compressionType)]) comp = (long)a.texture.compressionType;
    return [NSString stringWithFormat:@"'%@' %lux%lu f%lu %s/%s %s c%ld%s", a.texture.label ?: @"", (unsigned long)a.texture.width, (unsigned long)a.texture.height,
            (unsigned long)a.texture.pixelFormat, a.loadAction < 3 ? ld[a.loadAction] : "?", a.storeAction < 6 ? st[a.storeAction] : "?",
            a.texture.storageMode < 4 ? sm[a.texture.storageMode] : "?", comp,
            [NSString stringWithFormat:@"%s%s%s%s", a.texture.allowGPUOptimizedContents ? "" : " noopt", a.texture.buffer ? " buffer" : "",
             a.texture.iosurface ? " iosurface" : "", a.texture.heap ? " heap" : ""].UTF8String];
}
static id HookedRce(id self, SEL cmd, MTLRenderPassDescriptor *d) {
    if (gLastDepthOnlyEnc) {   // (Unity sets the label after creating the encoder)
        NSString *k = [NSString stringWithFormat:@"%@ %@", [gLastDepthOnlyEnc label] ?: @"?", objc_getAssociatedObject(gLastDepthOnlyEnc, "ror2macsize")];
        gDepthOnlyLabels[k] = @([gDepthOnlyLabels[k] intValue] + 1);
        if (gSeqLeft > 0) {
            [gSeq addObject:[NSString stringWithFormat:@"%@ | %@", [gLastDepthOnlyEnc label] ?: @"?", objc_getAssociatedObject(gLastDepthOnlyEnc, "ror2macdesc")]];
            gSeqLeft--;
        }
        gLastDepthOnlyEnc = nil;
    }
    id enc = ((id (*)(id, SEL, MTLRenderPassDescriptor *))gOrigRce)(self, cmd, d);
    id<MTLTexture> dt = d.depthAttachment.texture, ct = d.colorAttachments[0].texture;
    if (dt && !ct) {
        gDepthOnlyW = (int)dt.width; gDepthOnlyH = (int)dt.height; gDepthOnlyCount++;
        if (dt.width * dt.height > (NSUInteger)gDepthOnlyMaxW * gDepthOnlyMaxH) { gDepthOnlyMaxW = (int)dt.width; gDepthOnlyMaxH = (int)dt.height; }
    }
    if (!gDepthOnlyLabels) gDepthOnlyLabels = [NSMutableDictionary new];
    int ncol = 0; for (int i = 0; i < 8; i++) if (d.colorAttachments[i].texture) ncol++;
    objc_setAssociatedObject(enc, "ror2macsize", [NSString stringWithFormat:@"%@ %lux%lu fmt %lu x%d load %lu store %lu depth %@",
                             ct ? @"color" : @"depth-only", (unsigned long)(ct ?: dt).width, (unsigned long)(ct ?: dt).height, (unsigned long)(ct ?: dt).pixelFormat, ncol,
                             (unsigned long)(ct ? d.colorAttachments[0].loadAction : d.depthAttachment.loadAction),
                             (unsigned long)(ct ? d.colorAttachments[0].storeAction : d.depthAttachment.storeAction), dt ? @"yes" : @"no"], OBJC_ASSOCIATION_RETAIN);
    if (gSeqLeft > 0) {
        NSMutableString *m = [NSMutableString new];
        for (int i = 0; i < 8; i++) if (d.colorAttachments[i].texture) [m appendFormat:@"C%d %@; ", i, AttDesc(d.colorAttachments[i])];
        if (dt) [m appendFormat:@"D %@; ", AttDesc(d.depthAttachment)];
        if (d.stencilAttachment.texture) [m appendFormat:@"S %@", AttDesc(d.stencilAttachment)];
        objc_setAssociatedObject(enc, "ror2macdesc", m, OBJC_ASSOCIATION_RETAIN);
    }
    gLastDepthOnlyEnc = enc;
    return enc;
}
__attribute__((visibility("default"))) const char *ror2mac_depthwatch_labels(void) {
    static char buf[4096];
    NSMutableString *m = [NSMutableString new];
    for (NSString *k in gDepthOnlyLabels) [m appendFormat:@"%@ x%@; ", k, gDepthOnlyLabels[k]];
    snprintf(buf, sizeof buf, "%s", m.UTF8String);
    [gDepthOnlyLabels removeAllObjects];
    return buf;
}
static void InstallDepthWatch(int eventId, void *data) {
    (void)eventId; (void)data;
    if (gOrigRce || !gMetal) return;
    id cb = (__bridge id)gMetal->CurrentCommandBuffer();
    if (!cb) return;
    Method m = class_getInstanceMethod(object_getClass(cb), @selector(renderCommandEncoderWithDescriptor:));
    if (m) gOrigRce = method_setImplementation(m, (IMP)HookedRce);
}
__attribute__((visibility("default"))) void ror2mac_passseq_arm(int n) { if (!gSeq) gSeq = [NSMutableArray new]; [gSeq removeAllObjects]; gSeqLeft = n; }
__attribute__((visibility("default"))) const char *ror2mac_passseq_get(void) {
    static char buf[32768];
    snprintf(buf, sizeof buf, "%s", [[gSeq ?: @[] componentsJoinedByString:@"\n"] UTF8String]);
    return buf;
}
__attribute__((visibility("default"))) void *ror2mac_depthwatch_event(void) { return (void *)InstallDepthWatch; }
__attribute__((visibility("default"))) void ror2mac_depthwatch_stats(int *out) {
    out[0] = gOrigRce != NULL; out[1] = gDepthOnlyW; out[2] = gDepthOnlyH; out[3] = gDepthOnlyMaxW; out[4] = gDepthOnlyMaxH; out[5] = gDepthOnlyCount;
    gDepthOnlyMaxW = gDepthOnlyMaxH = 0; gDepthOnlyCount = 0;
}

// Unity's Metal interface for the other upscalers in this library (macfsr.m)
IUnityGraphicsMetal *ror2mac_unity_metal(void) { return gMetal; }

// ---- Diagnostics: Mono JIT map for CPU profiles ----------------------------------------------------
// Unity's Mono parses --jitmap but has the perf map writer compiled out, so Time Profiler traces show
// game-script (JIT) frames as bare addresses. MacDiag calls this at boot when RoR2_MAC_JITMAP=1: a Mono
// profiler callback appends "start size name" (hex, perf map format) for every method compiled from
// then on; tools/bench-cpu-profile.py reads it. Methods compiled before boot are missed.
#include <dlfcn.h>
#include <mach-o/dyld.h>
#include <pthread.h>
#include <string.h>
#include <stdio.h>
static FILE *jitmap_file;
static pthread_mutex_t jitmap_lock = PTHREAD_MUTEX_INITIALIZER;
static void *(*jm_start)(void *), *(*jm_create)(void *);
static int (*jm_size)(void *);
static char *(*jm_name)(void *, int);
static void (*jm_free)(void *);
static void jitmap_done(void *prof, void *method, void *jinfo)
{
    char *n = jm_name(method, 1);
    pthread_mutex_lock(&jitmap_lock);
    fprintf(jitmap_file, "%lx %x %s\n", (unsigned long)jm_start(jinfo), jm_size(jinfo), n ? n : "?");
    fflush(jitmap_file);
    pthread_mutex_unlock(&jitmap_lock);
    if (n) jm_free(n);
}
__attribute__((visibility("default"))) int ror2mac_jitmap_start(const char *path)
{
    if (jitmap_file) return 1;
    void *h = RTLD_DEFAULT;   // (Unity may load Mono with local symbols: look it up by image name)
    for (uint32_t i = 0; i < _dyld_image_count(); i++)
        if (strstr(_dyld_get_image_name(i), "libmonobdwgc")) { void *m = dlopen(_dyld_get_image_name(i), RTLD_NOLOAD | RTLD_LAZY); if (m) h = m; break; }
    jm_start = dlsym(h, "mono_jit_info_get_code_start");
    jm_size = dlsym(h, "mono_jit_info_get_code_size");
    jm_name = dlsym(h, "mono_method_full_name");
    jm_free = dlsym(h, "mono_free");
    jm_create = dlsym(h, "mono_profiler_create");
    void (*set_done)(void *, void *) = dlsym(h, "mono_profiler_set_jit_done_callback");
    if (!jm_start || !jm_size || !jm_name || !jm_free || !jm_create || !set_done) return -1;
    jitmap_file = fopen(path, "w");
    if (!jitmap_file) return -2;
    set_done(jm_create(NULL), (void *)jitmap_done);
    return 1;
}

// ---- Frame-rate query cache ------------------------------------------------------------------------
// Unity's player asks +[PlayerAppDelegate TargetFrameRate] on every timer tick (every frame). It works
// out the display's refresh rate by creating and releasing a CVDisplayLink each time: ~1.7% of the main
// thread. The answer only changes when the frame cap, VSync setting or display changes, so this keeps
// it for 250 ms (src/RoR2Mac/MacFrameRate.cs; RoR2_MAC_FRAMERATE_CACHE=0 turns it off).
#include <objc/runtime.h>
#include <mach/mach_time.h>
static int (*tfr_orig)(id, SEL);
static int tfr_value;
static uint64_t tfr_next, tfr_period;
static int tfr_cached(id self, SEL cmd)
{
    uint64_t now = mach_absolute_time();
    if (now >= tfr_next) { tfr_value = tfr_orig(self, cmd); tfr_next = now + tfr_period; }
    return tfr_value;
}
__attribute__((visibility("default"))) int ror2mac_cache_target_frame_rate(void)
{
    if (tfr_orig) return 1;
    Class c = objc_getClass("PlayerAppDelegate");
    Method m = c ? class_getClassMethod(c, sel_registerName("TargetFrameRate")) : NULL;
    if (!m) return -1;
    const char *enc = method_getTypeEncoding(m);
    if (!enc || enc[0] != 'i') return -2;   // (expects an int result, "i16@0:8")
    mach_timebase_info_data_t tb; mach_timebase_info(&tb);
    tfr_period = 250000000ull * tb.denom / tb.numer;
    tfr_orig = (int (*)(id, SEL))method_getImplementation(m);
    method_setImplementation(m, (IMP)tfr_cached);
    return 1;
}
