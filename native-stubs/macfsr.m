// FSR 1 upscaling for the game's render scale (-upscaler fsr): AMD FidelityFX Super Resolution 1.0,
// EASU (edge-adaptive spatial upsampling) followed by RCAS (robust contrast-adaptive sharpening),
// ported to Metal fragment shaders. Encoded on Unity's own command buffer like the MetalFX upscalers
// (macupscale.m): EASU renders the small frame into a full-size RGBA16F texture, RCAS sharpens that into
// the output texture. Much cheaper than MetalFX's spatial scaler on base Apple GPUs.
//
// FidelityFX Super Resolution 1.0 is Copyright (c) 2021 Advanced Micro Devices, Inc., MIT License:
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and
// associated documentation files (the "Software"), to deal in the Software without restriction,
// including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so,
// subject to the following conditions: The above copyright notice and this permission notice shall be
// included in all copies or substantial portions of the Software. THE SOFTWARE IS PROVIDED "AS IS",
// WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
// MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
// COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF
// CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR
// OTHER DEALINGS IN THE SOFTWARE.
#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#include <stdint.h>
#include <stdio.h>

typedef struct IUnityGraphicsMetal {
    void *(*MetalBundle)(void);
    void *(*MetalDevice)(void);
    void *(*CurrentCommandBuffer)(void);
    void *(*CurrentCommandEncoder)(void);
    void (*EndCurrentCommandEncoder)(void);
} IUnityGraphicsMetal;
IUnityGraphicsMetal *ror2mac_unity_metal(void);

static NSString *const kFsrSource = @
"#include <metal_stdlib>\n"
"using namespace metal;\n"
"struct V { float4 pos [[position]]; };\n"
"vertex V fsrVertex(uint id [[vertex_id]]) {\n"
"    float2 p = float2((id << 1) & 2, id & 2);\n"
"    V o; o.pos = float4(p * 2.0 - 1.0, 0.0, 1.0); return o;\n"
"}\n"
"struct EasuCon { float2 inSize; float2 scale; int srgb; };\n"
"static half3 load(texture2d<half> t, int2 p, int2 maxp, int srgb) {\n"
"    half3 c = t.read(uint2(clamp(p, int2(0), maxp))).rgb;\n"
"    return srgb ? sqrt(max(c, half3(0.0))) : c;   // EASU works on perceptual values (the frame is tone-mapped)\n"
"}\n"
"static float luma(half3 c) { return float(c.b * 0.5h + (c.r * 0.5h + c.g)); }\n"
"static void easuSet(thread float2 &dir, thread float &len, float w, float lA, float lB, float lC, float lD, float lE) {\n"
"    float dc = lD - lC, cb = lC - lB;\n"
"    float lenX = max(abs(dc), abs(cb)); lenX = 1.0 / max(lenX, 1e-5);\n"
"    float dirX = lD - lB; dir.x += dirX * w;\n"
"    lenX = saturate(abs(dirX) * lenX); lenX *= lenX; len += lenX * w;\n"
"    float ec = lE - lC, ca = lC - lA;\n"
"    float lenY = max(abs(ec), abs(ca)); lenY = 1.0 / max(lenY, 1e-5);\n"
"    float dirY = lE - lA; dir.y += dirY * w;\n"
"    lenY = saturate(abs(dirY) * lenY); lenY *= lenY; len += lenY * w;\n"
"}\n"
"static void easuTap(thread float3 &aC, thread float &aW, float2 off, float2 dir, float2 len, float lob, float clp, half3 c) {\n"
"    float2 v = float2(off.x * dir.x + off.y * dir.y, off.x * -dir.y + off.y * dir.x) * len;\n"
"    float d2 = min(v.x * v.x + v.y * v.y, clp);\n"
"    float wB = 2.0 / 5.0 * d2 - 1.0, wA = lob * d2 - 1.0;\n"
"    wB *= wB; wA *= wA;\n"
"    wB = 25.0 / 16.0 * wB - (25.0 / 16.0 - 1.0);\n"
"    float w = wB * wA; aC += float3(c) * w; aW += w;\n"
"}\n"
"fragment float4 fsrEasu(V in [[stage_in]], texture2d<half> src [[texture(0)]], constant EasuCon &k [[buffer(0)]]) {\n"
"    float2 ip = in.pos.xy * k.scale - 0.5;   // output pixel centre in input pixels\n"
"    float2 fp = floor(ip); float2 pp = ip - fp; int2 f0 = int2(fp); int2 mx = int2(k.inSize) - 1; int s = k.srgb;\n"
"    half3 bC = load(src, f0 + int2(0,-1), mx, s), cC = load(src, f0 + int2(1,-1), mx, s);\n"
"    half3 eC = load(src, f0 + int2(-1,0), mx, s), fC = load(src, f0, mx, s), gC = load(src, f0 + int2(1,0), mx, s), hC = load(src, f0 + int2(2,0), mx, s);\n"
"    half3 iC = load(src, f0 + int2(-1,1), mx, s), jC = load(src, f0 + int2(0,1), mx, s), kC = load(src, f0 + int2(1,1), mx, s), lC = load(src, f0 + int2(2,1), mx, s);\n"
"    half3 nC = load(src, f0 + int2(0,2), mx, s), oC = load(src, f0 + int2(1,2), mx, s);\n"
"    float bL = luma(bC), cL = luma(cC), eL = luma(eC), fL = luma(fC), gL = luma(gC), hL = luma(hC);\n"
"    float iL = luma(iC), jL = luma(jC), kL = luma(kC), lL = luma(lC), nL = luma(nC), oL = luma(oC);\n"
"    float2 dir = float2(0.0); float len = 0.0;\n"
"    easuSet(dir, len, (1.0 - pp.x) * (1.0 - pp.y), bL, eL, fL, gL, jL);\n"
"    easuSet(dir, len, pp.x * (1.0 - pp.y), cL, fL, gL, hL, kL);\n"
"    easuSet(dir, len, (1.0 - pp.x) * pp.y, fL, iL, jL, kL, nL);\n"
"    easuSet(dir, len, pp.x * pp.y, gL, jL, kL, lL, oL);\n"
"    float2 dir2 = dir * dir; float dirR = dir2.x + dir2.y; bool zro = dirR < 1.0 / 32768.0;\n"
"    dirR = zro ? 1.0 : rsqrt(dirR); dir.x = zro ? 1.0 : dir.x; dir *= dirR;\n"
"    len = len * 0.5; len *= len;\n"
"    float stretch = (dir.x * dir.x + dir.y * dir.y) / max(abs(dir.x), abs(dir.y));\n"
"    float2 len2 = float2(1.0 + (stretch - 1.0) * len, 1.0 - 0.5 * len);\n"
"    float lob = 0.5 + ((1.0 / 4.0 - 0.04) - 0.5) * len; float clp = 1.0 / lob;\n"
"    float3 mn = float3(min(min(fC, gC), min(jC, kC))), mxc = float3(max(max(fC, gC), max(jC, kC)));\n"
"    float3 aC = float3(0.0); float aW = 0.0;\n"
"    easuTap(aC, aW, float2( 0,-1) - pp, dir, len2, lob, clp, bC);\n"
"    easuTap(aC, aW, float2( 1,-1) - pp, dir, len2, lob, clp, cC);\n"
"    easuTap(aC, aW, float2(-1, 1) - pp, dir, len2, lob, clp, iC);\n"
"    easuTap(aC, aW, float2( 0, 1) - pp, dir, len2, lob, clp, jC);\n"
"    easuTap(aC, aW, float2( 0, 0) - pp, dir, len2, lob, clp, fC);\n"
"    easuTap(aC, aW, float2(-1, 0) - pp, dir, len2, lob, clp, eC);\n"
"    easuTap(aC, aW, float2( 1, 1) - pp, dir, len2, lob, clp, kC);\n"
"    easuTap(aC, aW, float2( 2, 1) - pp, dir, len2, lob, clp, lC);\n"
"    easuTap(aC, aW, float2( 2, 0) - pp, dir, len2, lob, clp, hC);\n"
"    easuTap(aC, aW, float2( 1, 0) - pp, dir, len2, lob, clp, gC);\n"
"    easuTap(aC, aW, float2( 1, 2) - pp, dir, len2, lob, clp, oC);\n"
"    easuTap(aC, aW, float2( 0, 2) - pp, dir, len2, lob, clp, nC);\n"
"    return float4(min(mxc, max(mn, aC / aW)), 1.0);\n"
"}\n"
"struct RcasCon { float sharp; int srgb; };\n"
"fragment float4 fsrRcas(V in [[stage_in]], texture2d<float> t [[texture(0)]], constant RcasCon &k [[buffer(0)]]) {\n"
"    int2 p = int2(in.pos.xy); int2 mx = int2(t.get_width(), t.get_height()) - 1;\n"
"    float3 b = t.read(uint2(clamp(p + int2(0,-1), int2(0), mx))).rgb, d = t.read(uint2(clamp(p + int2(-1,0), int2(0), mx))).rgb;\n"
"    float3 e = t.read(uint2(p)).rgb;\n"
"    float3 f = t.read(uint2(clamp(p + int2(1,0), int2(0), mx))).rgb, h = t.read(uint2(clamp(p + int2(0,1), int2(0), mx))).rgb;\n"
"    float3 mn4 = min(min(b, d), min(f, h)), mx4 = max(max(b, d), max(f, h));\n"
"    float3 hitMin = min(mn4, e) / (4.0 * mx4 + 1e-5);\n"
"    float3 hitMax = (1.0 - max(mx4, e)) / (4.0 * min(mn4, e) - 4.0);\n"
"    float3 lobeRGB = max(-hitMin, hitMax);\n"
"    float lobe = max(-(0.25 - 1.0 / 16.0), min(max(lobeRGB.r, max(lobeRGB.g, lobeRGB.b)), 0.0)) * k.sharp;\n"
"    float3 c = (lobe * (b + d + f + h) + e) / (4.0 * lobe + 1.0);\n"
"    c = saturate(c);\n"
"    return float4(k.srgb ? c * c : c, 1.0);   // back from perceptual; an sRGB target encodes it again\n"
"}\n";

typedef struct FsrArgs {
    void *src, *dst;     // id<MTLTexture>: small frame, full-size output (render target)
    float sharpness;     // RCAS sharpness in stops: 0 = sharpest, 2 = soft (AMD's default 0.2)
    int32_t pad;
} FsrArgs;

static id<MTLRenderPipelineState> gEasu, gRcas;
static MTLPixelFormat gEasuFmt, gRcasFmt;
static id<MTLTexture> gMid;
// Non-sRGB views of the sRGB source and target: EASU and RCAS then work on the stored (sRGB-encoded,
// perceptual) values directly, with no conversion per tap and an exact round trip
static id<MTLTexture> gSrcView, gDstView;
static BOOL gViewsFailed;
static int gFStatus;
static char gFMessage[256];

static void ffail(int code, NSString *msg) { gFStatus = code; snprintf(gFMessage, sizeof gFMessage, "%s", msg.UTF8String); }

static BOOL isSrgb(MTLPixelFormat f) {
    return f == MTLPixelFormatRGBA8Unorm_sRGB || f == MTLPixelFormatBGRA8Unorm_sRGB;
}

static MTLPixelFormat linearOf(MTLPixelFormat f) {
    return f == MTLPixelFormatRGBA8Unorm_sRGB ? MTLPixelFormatRGBA8Unorm : f == MTLPixelFormatBGRA8Unorm_sRGB ? MTLPixelFormatBGRA8Unorm : f;
}

static id<MTLTexture> linearView(id<MTLTexture> t, id<MTLTexture> __strong *cache) {
    if (*cache && (*cache).parentTexture == t) return *cache;
    *cache = [t newTextureViewWithPixelFormat:linearOf(t.pixelFormat)];
    return *cache;
}

static id<MTLRenderPipelineState> pipeline(id<MTLDevice> dev, id<MTLLibrary> lib, NSString *frag, MTLPixelFormat fmt) {
    MTLRenderPipelineDescriptor *d = [MTLRenderPipelineDescriptor new];
    d.vertexFunction = [lib newFunctionWithName:@"fsrVertex"];
    d.fragmentFunction = [lib newFunctionWithName:frag];
    d.colorAttachments[0].pixelFormat = fmt;
    NSError *err = nil;
    id<MTLRenderPipelineState> p = [dev newRenderPipelineStateWithDescriptor:d error:&err];
    if (!p) ffail(-3, [NSString stringWithFormat:@"FSR pipeline %@: %@", frag, err.localizedDescription]);
    return p;
}

static id<MTLRenderPipelineState> gEasuDst;
static MTLPixelFormat gEasuDstFmt;

// eventId 1: RCAS only, from a full-size image (MetalFX temporal's output) into dst.
// eventId 2: EASU only, straight into dst (-sharpen off).
static void FsrEvent(int eventId, void *data) {
    @autoreleasepool {
        IUnityGraphicsMetal *m = ror2mac_unity_metal();
        if (!m) { ffail(-1, @"Unity Metal interface not available"); return; }
        FsrArgs *a = data;
        id<MTLTexture> src = (__bridge id<MTLTexture>)a->src, dst = (__bridge id<MTLTexture>)a->dst;
        if (![(id)src conformsToProtocol:@protocol(MTLTexture)] || ![(id)dst conformsToProtocol:@protocol(MTLTexture)]) {
            ffail(-2, @"texture pointers are not Metal textures"); return;
        }
        id<MTLDevice> dev = (__bridge id<MTLDevice>)m->MetalDevice();
        static id<MTLLibrary> lib;
        if (!lib) {
            NSError *err = nil;
            lib = [dev newLibraryWithSource:kFsrSource options:nil error:&err];
            if (!lib) { ffail(-3, [NSString stringWithFormat:@"FSR shaders: %@", err.localizedDescription]); return; }
        }
        // sRGB frame and target (the usual case): use non-sRGB views of both, if Metal allows them
        int srgb = isSrgb(src.pixelFormat) && isSrgb(dst.pixelFormat);
        id<MTLTexture> srcR = src, dstR = dst;
        if (srgb && !gViewsFailed) {
            id<MTLTexture> sv = linearView(src, &gSrcView), dv = linearView(dst, &gDstView);
            if (sv && dv) { srcR = sv; dstR = dv; srgb = 0; }
            else gViewsFailed = YES;
        }
        if (srgb == 0 && isSrgb(src.pixelFormat) != isSrgb(dst.pixelFormat)) srgb = isSrgb(src.pixelFormat);
        // the intermediate holds perceptual values in 0..1 (8 bits are enough) unless the frame is linear
        MTLPixelFormat midFmt = (isSrgb(src.pixelFormat) || srcR != src) ? MTLPixelFormatRGBA8Unorm : MTLPixelFormatRGBA16Float;
        int rcasOnly = eventId == 1;
        // (EASU-only writes the frame's own values; in the rare case the sRGB views are unavailable, keep RCAS)
        int easuOnly = eventId == 2 && !(isSrgb(dst.pixelFormat) && dstR == dst);
        if (easuOnly) {
            if (!gEasuDst || gEasuDstFmt != dstR.pixelFormat) { gEasuDst = pipeline(dev, lib, @"fsrEasu", dstR.pixelFormat); gEasuDstFmt = dstR.pixelFormat; }
            if (!gEasuDst) return;
            id<MTLCommandBuffer> cb = (__bridge id<MTLCommandBuffer>)m->CurrentCommandBuffer();
            if (![(id)cb conformsToProtocol:@protocol(MTLCommandBuffer)]) { ffail(-7, @"no current command buffer"); return; }
            m->EndCurrentCommandEncoder();
            struct { float inSize[2]; float scale[2]; int32_t srgb; } easu = {
                { (float)src.width, (float)src.height },
                { (float)src.width / (float)dst.width, (float)src.height / (float)dst.height }, srgb };
            MTLRenderPassDescriptor *rp = [MTLRenderPassDescriptor renderPassDescriptor];
            rp.colorAttachments[0].texture = dstR;
            rp.colorAttachments[0].loadAction = MTLLoadActionDontCare;
            rp.colorAttachments[0].storeAction = MTLStoreActionStore;
            id<MTLRenderCommandEncoder> enc = [cb renderCommandEncoderWithDescriptor:rp];
            enc.label = @"FSR EASU (no sharpening)";
            [enc setRenderPipelineState:gEasuDst];
            [enc setFragmentTexture:srcR atIndex:0];
            [enc setFragmentBytes:&easu length:sizeof easu atIndex:0];
            [enc drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:3];
            [enc endEncoding];
            if (gFStatus == 0) { gFStatus = 1; snprintf(gFMessage, sizeof gFMessage, "FSR 1 %lux%lu -> %lux%lu, EASU only (no sharpening)",
                                                        (unsigned long)src.width, (unsigned long)src.height, (unsigned long)dst.width, (unsigned long)dst.height); }
            return;
        }
        if (rcasOnly) srgb = isSrgb(src.pixelFormat) && srcR == src;
        if (!rcasOnly && (!gEasu || gEasuFmt != midFmt)) { gEasu = pipeline(dev, lib, @"fsrEasu", midFmt); gEasuFmt = midFmt; }
        if (!gRcas || gRcasFmt != dstR.pixelFormat) { gRcas = pipeline(dev, lib, @"fsrRcas", dstR.pixelFormat); gRcasFmt = dstR.pixelFormat; }
        if ((!rcasOnly && !gEasu) || !gRcas) return;
        if (!rcasOnly && (!gMid || gMid.width != dst.width || gMid.height != dst.height || gMid.pixelFormat != midFmt)) {
            MTLTextureDescriptor *td = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:midFmt
                                                                                          width:dst.width height:dst.height mipmapped:NO];
            td.usage = MTLTextureUsageRenderTarget | MTLTextureUsageShaderRead;
            td.storageMode = MTLStorageModePrivate;
            gMid = [dev newTextureWithDescriptor:td];
        }
        id<MTLCommandBuffer> cb = (__bridge id<MTLCommandBuffer>)m->CurrentCommandBuffer();
        if (![(id)cb conformsToProtocol:@protocol(MTLCommandBuffer)]) { ffail(-7, @"no current command buffer"); return; }
        m->EndCurrentCommandEncoder();
        MTLRenderPassDescriptor *rp;
        id<MTLRenderCommandEncoder> enc;
        if (!rcasOnly) {
        struct { float inSize[2]; float scale[2]; int32_t srgb; } easu = {
            { (float)src.width, (float)src.height },
            { (float)src.width / (float)dst.width, (float)src.height / (float)dst.height }, srgb };
        rp = [MTLRenderPassDescriptor renderPassDescriptor];
        rp.colorAttachments[0].texture = gMid;
        rp.colorAttachments[0].loadAction = MTLLoadActionDontCare;
        rp.colorAttachments[0].storeAction = MTLStoreActionStore;
        enc = [cb renderCommandEncoderWithDescriptor:rp];
        enc.label = @"FSR EASU";
        [enc setRenderPipelineState:gEasu];
        [enc setFragmentTexture:srcR atIndex:0];
        [enc setFragmentBytes:&easu length:sizeof easu atIndex:0];
        [enc drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:3];
        [enc endEncoding];
        }
        struct { float sharp; int32_t srgb; } rcas = { exp2f(-a->sharpness), srgb };
        rp = [MTLRenderPassDescriptor renderPassDescriptor];
        rp.colorAttachments[0].texture = dstR;
        rp.colorAttachments[0].loadAction = MTLLoadActionDontCare;
        rp.colorAttachments[0].storeAction = MTLStoreActionStore;
        enc = [cb renderCommandEncoderWithDescriptor:rp];
        enc.label = rcasOnly ? @"MetalFX temporal RCAS" : @"FSR RCAS";
        [enc setRenderPipelineState:gRcas];
        [enc setFragmentTexture:rcasOnly ? srcR : gMid atIndex:0];
        [enc setFragmentBytes:&rcas length:sizeof rcas atIndex:0];
        [enc drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:3];
        [enc endEncoding];
        if (rcasOnly) return;
        if (gFStatus == 0) { gFStatus = 1; snprintf(gFMessage, sizeof gFMessage, "FSR 1 %lux%lu -> %lux%lu (formats %lu -> %lu)%s",
                                                    (unsigned long)src.width, (unsigned long)src.height, (unsigned long)dst.width, (unsigned long)dst.height,
                                                    (unsigned long)src.pixelFormat, (unsigned long)dst.pixelFormat,
                                                    srcR != src ? " (sRGB values read and written directly)" : srgb ? " (sRGB converted per tap)" : ""); }
    }
}

__attribute__((visibility("default"))) void *ror2mac_fsr_event(void) { return (void *)FsrEvent; }
__attribute__((visibility("default"))) int ror2mac_fsr_status(void) { return gFStatus; }
__attribute__((visibility("default"))) const char *ror2mac_fsr_message(void) { return gFMessage; }
