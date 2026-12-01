// Translate a DXBC shader to Unity-style Metal Shading Language with HLSLcc,
// emitting the MSL source and the resource bindings HLSLcc assigned.
#include "hlslcc.h"
#include <cstdio>
#include <cstdlib>
#include <fstream>
#include <iostream>
#include <sstream>
#include <string>
#include <vector>

static std::string esc(const std::string& s) {
    std::string o;
    for (char c : s) { if (c == '"' || c == '\\') o += '\\'; o += c; }
    return o;
}

struct Reflect : HLSLccReflection {
    std::ostringstream j;
    bool first = true;
    void item(const std::string& s) { j << (first ? "" : ",\n") << "  " << s; first = false; }
    void OnDiagnostics(const std::string& e, int line, bool isError) override {
        fprintf(stderr, "%s: %s (line %d)\n", isError ? "error" : "warn", e.c_str(), line);
    }
    void OnInputBinding(const std::string& n, int i) override {
        item("{\"kind\":\"input\",\"name\":\"" + esc(n) + "\",\"index\":" + std::to_string(i) + "}");
    }
    bool OnConstantBuffer(const std::string& n, size_t size, size_t count) override {
        item("{\"kind\":\"cbdecl\",\"name\":\"" + esc(n) + "\",\"size\":" + std::to_string(size) + ",\"count\":" + std::to_string(count) + "}");
        return true;
    }
    bool OnConstant(const std::string& n, int bindIndex, SHADER_VARIABLE_TYPE t, int rows, int cols, bool isMatrix, int arraySize, bool isUsed) override {
        item("{\"kind\":\"const\",\"name\":\"" + esc(n) + "\",\"offset\":" + std::to_string(bindIndex) + ",\"type\":" + std::to_string((int)t) +
             ",\"rows\":" + std::to_string(rows) + ",\"cols\":" + std::to_string(cols) + ",\"isMatrix\":" + (isMatrix ? "true" : "false") +
             ",\"arraySize\":" + std::to_string(arraySize) + ",\"used\":" + (isUsed ? "true" : "false") + "}");
        return true;
    }
    void OnConstantBufferBinding(const std::string& n, int i) override {
        item("{\"kind\":\"cbuffer\",\"name\":\"" + esc(n) + "\",\"index\":" + std::to_string(i) + "}");
    }
    void OnTextureBinding(const std::string& n, int i, int s, bool ms, HLSLCC_TEX_DIMENSION d, bool uav) override {
        item("{\"kind\":\"texture\",\"name\":\"" + esc(n) + "\",\"index\":" + std::to_string(i) +
             ",\"sampler\":" + std::to_string(s) + ",\"ms\":" + (ms ? "true" : "false") +
             ",\"dim\":" + std::to_string((int)d) + ",\"uav\":" + (uav ? "true" : "false") + "}");
    }
    void OnBufferBinding(const std::string& n, int i, bool uav) override {
        item("{\"kind\":\"buffer\",\"name\":\"" + esc(n) + "\",\"index\":" + std::to_string(i) + ",\"uav\":" + (uav ? "true" : "false") + "}");
    }
    void OnFragmentOutputDeclaration(int comps, int idx) override {
        item("{\"kind\":\"fragout\",\"index\":" + std::to_string(idx) + ",\"components\":" + std::to_string(comps) + "}");
    }
    void OnVertexProgramOutput(const std::string& n, const std::string& sem, int si) override {
        item("{\"kind\":\"vsout\",\"name\":\"" + esc(n) + "\",\"semantic\":\"" + esc(sem) + "\",\"index\":" + std::to_string(si) + "}");
    }
    void OnTessellationInfo(uint32_t mode, uint32_t winding, uint32_t maxFactor, uint32_t patches) override {
        item("{\"kind\":\"tess\",\"partition\":" + std::to_string(mode) + ",\"winding\":" + std::to_string(winding) +
             ",\"maxFactor\":" + std::to_string(maxFactor) + ",\"patches\":" + std::to_string(patches) + "}");
    }
    void OnTessellationKernelInfo(uint32_t bufferCount) override {
        item("{\"kind\":\"tesskernel\",\"buffers\":" + std::to_string(bufferCount) + "}");
    }
    void OnBuiltinOutput(SPECIAL_NAME n) override {
        item("{\"kind\":\"builtin\",\"id\":" + std::to_string((int)n) + "}");
    }
};

static const unsigned int kFlags = HLSLCC_FLAG_TRANSLATE_MATRICES | HLSLCC_FLAG_UNIFORM_BUFFER_OBJECT;

static bool translate(const char* in, const char* outMetal, const char* outJson) {
    std::ifstream f(in, std::ios::binary);
    std::string dxbc((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
    GlExtensions ext = {};
    GLSLCrossDependencyData deps;
    HLSLccSamplerPrecisionInfo prec;
    Reflect r;
    GLSLShader out;
    if (!TranslateHLSLFromMem(dxbc.data(), kFlags, LANG_METAL, &ext, &deps, prec, r, &out))
        return false;
    std::ofstream(outMetal) << out.sourceCode;
    std::ofstream(outJson) << "[\n" << r.j.str() << "\n]\n";
    return true;
}

// Tessellation (Unity's Metal layout): vertex, hull and domain programs translated together with
// shared state into one library: the vertex shader as a static vertexFunction, the hull shader as
// kernel patchKernel, the domain shader as the [[patch]] vertex entry xlatMtlMain, with Unity's
// SHADER_STAGE_* markers between them. Each later stage's own preamble (includes, defines) is dropped.
static std::string read(const char* path) {
    std::ifstream f(path, std::ios::binary);
    return std::string((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
}

static std::string body(const std::string& src) {
    size_t p = src.find("using namespace metal;\n");
    if (p == std::string::npos) return src;
    p += 24;
    // HLSLcc repeats the fma fallback and the output remap table in every stage
    for (const char* skip : {"#if !(__HAVE_FMA__)", "#ifndef XLT_REMAP_O", "constexpr constant uint xlt_remap_o[]"}) {
        size_t q = src.find(skip, p);
        if (q == std::string::npos || src.find_first_not_of(" \t\r\n", p) != q) continue;
        size_t e = std::string(skip).rfind("constexpr", 0) == 0 ? src.find(";\n", q) + 2 : src.find("#endif", q) + 7;
        p = e;
    }
    return src.substr(p);
}

static bool translate_tess(const char* vs, const char* hs, const char* ds, int patches, const char* outMetal, const char* outJson) {
    const unsigned int flags = kFlags | HLSLCC_FLAG_METAL_TESSELLATION;
    GlExtensions ext = {};
    GLSLCrossDependencyData deps;
    deps.numPatchesInThreadGroup = patches;
    HLSLccSamplerPrecisionInfo prec;
    Reflect r;
    std::string parts[3];
    const char* ins[3] = {vs, hs, ds};
    const char* stageNames[3] = {"vertex", "hull", "domain"};
    for (int i = 0; i < 3; ++i) {
        r.item(std::string("{\"kind\":\"stage\",\"name\":\"") + stageNames[i] + "\"}");  // reflection below is this stage's
        std::string dxbc = read(ins[i]);
        GLSLShader out;
        if (!TranslateHLSLFromMem(dxbc.data(), flags, LANG_METAL, &ext, &deps, prec, r, &out))
            return false;
        parts[i] = out.sourceCode;
    }
    std::ofstream(outMetal) << parts[0] << "// SHADER_STAGE_HULL_begin\n" << body(parts[1]) << "\n// SHADER_STAGE_HULL_end\n"
                            << "// SHADER_STAGE_DOMAIN_begin\n" << body(parts[2]) << "\n// SHADER_STAGE_DOMAIN_end\n";
    std::ofstream(outJson) << "[\n" << r.j.str() << "\n]\n";
    return true;
}

// --batch: read "in<TAB>out.metal<TAB>out.json" lines from stdin, print "ok N" / "fail N" per line.
// A tessellation job is "tess<TAB>vs<TAB>hs<TAB>ds<TAB>patches<TAB>out.metal<TAB>out.json".
int main(int argc, char** argv) {
    if (argc == 2 && std::string(argv[1]) == "--batch") {
        std::string line;
        for (int n = 0; std::getline(std::cin, line); ++n) {
            if (line.rfind("tess\t", 0) == 0) {
                std::vector<std::string> f;
                for (size_t p = 0, q; p != std::string::npos; p = q == std::string::npos ? q : q + 1)
                    f.push_back(line.substr(p, (q = line.find('\t', p)) == std::string::npos ? std::string::npos : q - p));
                bool ok = f.size() == 7 && translate_tess(f[1].c_str(), f[2].c_str(), f[3].c_str(), atoi(f[4].c_str()), f[5].c_str(), f[6].c_str());
                printf("%s %d\n", ok ? "ok" : "fail", n);
                fflush(stdout);
                continue;
            }
            size_t a = line.find('\t'), b = line.find('\t', a + 1);
            if (a == std::string::npos || b == std::string::npos) continue;
            bool ok = translate(line.substr(0, a).c_str(), line.substr(a + 1, b - a - 1).c_str(), line.substr(b + 1).c_str());
            printf("%s %d\n", ok ? "ok" : "fail", n);
            fflush(stdout);
        }
        return 0;
    }
    if (argc < 4) {
        fprintf(stderr, "usage: %s <in.dxbc> <out.metal> <out.json> | --batch\n", argv[0]);
        return 2;
    }
    return translate(argv[1], argv[2], argv[3]) ? 0 : 1;
}
