#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <d3dcompiler.h>
#include <DirectXMath.h>
#include <dxgi1_6.h>
#include <wrl/client.h>

#ifdef HUMANDUCK_EMBED_VIEWPORT_SHADERS
#include <bcrypt.h>
#include <fstream>
#endif

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <memory>
#include <limits>
#include <stdexcept>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace {
#ifdef HUMANDUCK_EMBED_VIEWPORT_SHADERS
struct CompiledViewportShader {
    const char* entry;
    const char* target;
    const BYTE* data;
    size_t size;
};

#include "ViewportShaders.generated.h"

bool ShaderSourceMatches(const wchar_t* path) {
    std::ifstream source(path, std::ios::binary | std::ios::ate);
    if (!source || source.tellg() != static_cast<std::streamoff>(CompiledViewportSourceBytes))
        return false;
    std::vector<BYTE> bytes(CompiledViewportSourceBytes);
    source.seekg(0);
    if (!source.read(reinterpret_cast<char*>(bytes.data()), static_cast<std::streamsize>(bytes.size())))
        return false;
    std::array<BYTE, 32> hash{};
    return BCRYPT_SUCCESS(BCryptHash(BCRYPT_SHA256_ALG_HANDLE, nullptr, 0, bytes.data(),
        static_cast<ULONG>(bytes.size()), hash.data(), static_cast<ULONG>(hash.size()))) &&
        hash == CompiledViewportSourceHash;
}
#else
bool ShaderSourceMatches(const wchar_t*) { return false; }
#endif

constexpr DXGI_FORMAT ColorFormat = DXGI_FORMAT_R8G8B8A8_UNORM;
constexpr DXGI_FORMAT DepthFormat = DXGI_FORMAT_D32_FLOAT;
constexpr UINT BufferCount = 2;
constexpr UINT VertexStride = 36;
constexpr UINT SurfaceVertexStride = 5 * sizeof(float);
constexpr UINT SurfaceConstantCount = 112;
constexpr UINT SurfaceConstantStride = 2 * D3D12_CONSTANT_BUFFER_DATA_PLACEMENT_ALIGNMENT;
constexpr UINT GuideSegmentLimit = 4096;
constexpr UINT BoneSegmentLimit = 65536;
constexpr UINT64 MiB = 1024 * 1024;
constexpr UINT FirstExpressionMask = 12;
constexpr UINT ExpressionMaskCount = 10;
constexpr UINT FirstCavityMap = FirstExpressionMask + ExpressionMaskCount;
constexpr UINT SkinMicroNormalMap = FirstCavityMap + 2;
constexpr UINT SkinMicroCavityMap = SkinMicroNormalMap + 3;
constexpr UINT MaterialMapCount = SkinMicroCavityMap + 1;
constexpr UINT CreatorRectSourceEdge = 256;
constexpr UINT CreatorRectSourceMips = 8;
constexpr UINT CreatorRectSourceSlices = 3;
constexpr UINT CreatorRectSourcePixelBytes = 8;
constexpr UINT CreatorRectSourceBytes = CreatorRectSourceSlices * CreatorRectSourcePixelBytes *
    (4 * CreatorRectSourceEdge * CreatorRectSourceEdge - 4) / 3;
constexpr UINT CreatorRectLtcEdge = 64;
constexpr UINT CreatorRectLtcCount = 2;
constexpr UINT CreatorShadowDescriptor = MaterialMapCount + 1 + CreatorRectLtcCount;
constexpr UINT CreatorLashCoverageDescriptor = CreatorShadowDescriptor + 1;
constexpr UINT ImportGuideDescriptor = CreatorLashCoverageDescriptor + 1;
constexpr UINT PreviewDescriptorCount = ImportGuideDescriptor + 2;
constexpr UINT NativeOutfitDescriptor = PreviewDescriptorCount;
constexpr UINT NativeOutfitMapCount = MaterialMapCount;
constexpr float NativeOutfitSurface = 5;
constexpr float BrowCardSurface = 6;
constexpr UINT CreatorLashCoverageEdge = 2048;
constexpr UINT CreatorLashCoverageMips = 12;
constexpr UINT CreatorLashCoverageStyles = 6;
constexpr UINT CreatorLashCoverageBytesPerStyle = (4 * CreatorLashCoverageEdge * CreatorLashCoverageEdge - 1) / 3;
constexpr UINT CreatorShadowMaxSlices = 12;
constexpr UINT CreatorShadowDsvStart = 3;
constexpr UINT CreatorShadowMaxLights = 8;
constexpr UINT CreatorShadowCubeFlag = 0x80000000u;
constexpr float CreatorShadowMinDepth = .001f; // Installed Creator light proxy uses 0.1 cm.
static_assert(CreatorShadowDescriptor == 31);
static_assert(CreatorLashCoverageDescriptor == 32);
static_assert(NativeOutfitDescriptor == 35);

enum class ShadowKind { None, Spot, Cube };
struct ShadowLight {
    DirectX::XMFLOAT3 position, direction, up;
    float radius, outerHalfAngle;
    ShadowKind kind;
};
struct ShadowRange { UINT first, end; };
#include "CreatorShadowLights.inl"

struct CreatorShadowConstants {
    std::array<DirectX::XMFLOAT4X4, CreatorShadowMaxSlices> matrices{};
    std::array<UINT, CreatorShadowMaxLights> slots{};
    UINT edge = 0, padding[3]{};
};
constexpr UINT CreatorShadowConstantBytes = UINT((sizeof(CreatorShadowConstants) +
    D3D12_CONSTANT_BUFFER_DATA_PLACEMENT_ALIGNMENT - 1) & ~(D3D12_CONSTANT_BUFFER_DATA_PLACEMENT_ALIGNMENT - 1));
static_assert(sizeof(CreatorShadowConstants) == 816);
constexpr std::array<DXGI_FORMAT, CreatorRectLtcCount> CreatorRectLtcFormats{
    DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16_FLOAT};
constexpr std::array<UINT, CreatorRectLtcCount> CreatorRectLtcRowBytes{CreatorRectLtcEdge * 8, CreatorRectLtcEdge * 4};
constexpr UINT CreatorRectLtcBytes = CreatorRectLtcEdge * (CreatorRectLtcRowBytes[0] + CreatorRectLtcRowBytes[1]);
static_assert(CreatorRectLtcRowBytes[0] % D3D12_TEXTURE_DATA_PITCH_ALIGNMENT == 0 &&
    CreatorRectLtcRowBytes[1] % D3D12_TEXTURE_DATA_PITCH_ALIGNMENT == 0 &&
    CreatorRectLtcEdge * CreatorRectLtcRowBytes[0] % D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT == 0);
constexpr UINT LocalSkinPreviewEdge = 1024;
constexpr UINT ExpressionWeightCount = (ExpressionMaskCount + 1) * 4;
constexpr UINT ExpressionConstantBytes = D3D12_CONSTANT_BUFFER_DATA_PLACEMENT_ALIGNMENT;
static_assert(ExpressionWeightCount * sizeof(float) <= ExpressionConstantBytes);
constexpr UINT MaterialMapMaxEdge = 8192;
constexpr UINT MaterialMapMaxLevels = 14;
constexpr UINT64 MaterialMapLimit = 384 * MiB;
constexpr UINT64 NativeOutfitMapLimit = 64 * MiB;
constexpr UINT64 ExpressionMaskBytes = 2048ull * 2048 * 4;
constexpr float Background[] = {0.10f, 0.12f, 0.15f, 1.0f};
enum class Appearance : UINT { Skin, Clay, Topology, Unlit, Normals, Wireframe, UnlitClay, UnlitTopology, NormalsGeometry };
enum class Lighting : UINT {
    Studio, Soft, Rim, CreatorStudio, CreatorSplit, CreatorFireside, CreatorMoonlight,
    CreatorTungsten, CreatorPortrait, CreatorRedLantern, CreatorTextureBooth
};

struct ViewStyle { Appearance appearance; Lighting lighting; float yawDegrees; };

ViewStyle DecodeViewStyle(UINT style) {
    const UINT appearance = style & 0xff, lighting = (style >> 8) & 0xff, encodedYaw = style >> 16;
    const bool fixedPoint = (encodedYaw & 0x8000) != 0;
    const UINT yawUnits = encodedYaw & 0x7fff;
    if (appearance > static_cast<UINT>(Appearance::NormalsGeometry) || lighting > static_cast<UINT>(Lighting::CreatorTextureBooth) ||
        (fixedPoint ? yawUnits > 540 * 32 : yawUnits >= 360))
        throw std::runtime_error("Unknown viewport appearance or lighting");
    const float yaw = fixedPoint ? static_cast<float>(yawUnits) / 32.0f - 270.0f : static_cast<float>(yawUnits);
    return {static_cast<Appearance>(appearance), static_cast<Lighting>(lighting), yaw};
}

void Require(HRESULT result, const char* step) {
    if (FAILED(result)) {
        char code[12]{};
        sprintf_s(code, "0x%08lX", static_cast<unsigned long>(result));
        throw std::runtime_error(std::string(step) + " (" + code + ")");
    }
}

// Same transition and fence ownership model as V051's HWND viewport.
D3D12_RESOURCE_BARRIER Transition(ID3D12Resource* resource,
    D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after) {
    D3D12_RESOURCE_BARRIER barrier{};
    barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    barrier.Transition = {resource, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, before, after};
    return barrier;
}

struct EventCloser {
    void operator()(void* handle) const { CloseHandle(handle); }
};

struct DrawRange { UINT firstIndex, indexCount; };

struct SurfaceDraw {
    DrawRange range;
    std::array<float, SurfaceConstantCount> constants;
};
static_assert(sizeof(SurfaceDraw) == 2 * sizeof(UINT) + SurfaceConstantCount * sizeof(float));

struct MaterialMapUpload {
    const std::uint8_t* pixels;
    UINT64 bytes;
    UINT width, height, slot;
    UINT srgb; // Used only for the separate Outfit texture bank.
};
static_assert(sizeof(MaterialMapUpload) == 32);

struct MaterialMap {
    ComPtr<ID3D12Resource> texture;
    UINT64 bytes = 0;
};

DXGI_FORMAT MaterialMapFormat(UINT slot) {
    return slot == 0 || slot == 3 ? DXGI_FORMAT_R8G8B8A8_UNORM_SRGB : DXGI_FORMAT_R8G8B8A8_UNORM;
}

bool IsExpressionMask(UINT slot) {
    return slot >= FirstExpressionMask && slot < FirstCavityMap;
}

struct SrgbMipTable {
    std::array<UINT, 256> decode;
    std::array<std::uint8_t, 4096> encode;

    SrgbMipTable() {
        for (UINT i = 0; i < decode.size(); ++i) {
            const float v = i / 255.0f;
            const float linear = v <= .04045f ? v / 12.92f : std::pow((v + .055f) / 1.055f, 2.4f);
            decode[i] = UINT(std::lround(linear * 4095));
        }
        for (UINT i = 0; i < encode.size(); ++i) {
            const float v = i / 4095.0f;
            const float encoded = v <= .0031308f ? v * 12.92f : 1.055f * std::pow(v, 1 / 2.4f) - .055f;
            encode[i] = std::uint8_t(std::lround(encoded * 255));
        }
    }
};

void DownsampleMaterial(const std::uint8_t* source, UINT width, UINT height,
    std::uint8_t* target, UINT nextWidth, UINT nextHeight, bool srgb) {
    static const SrgbMipTable table;
    for (UINT y = 0; y < nextHeight; ++y) {
        const UINT top = y * height / nextHeight;
        const UINT bottom = (y + 1) * height / nextHeight;
        for (UINT x = 0; x < nextWidth; ++x, target += 4) {
            const UINT left = x * width / nextWidth;
            const UINT right = (x + 1) * width / nextWidth;
            const UINT n = (right - left) * (bottom - top);
            UINT sum[4]{};
            for (UINT iy = top; iy < bottom; ++iy) {
                const auto* pixel = source + (UINT64(iy) * width + left) * 4;
                for (UINT ix = left; ix < right; ++ix, pixel += 4) {
                    for (UINT channel = 0; channel < 3; ++channel)
                        sum[channel] += srgb ? table.decode[pixel[channel]] : pixel[channel];
                    sum[3] += pixel[3];
                }
            }
            for (UINT channel = 0; channel < 4; ++channel) {
                const UINT average = (sum[channel] + n / 2) / n;
                target[channel] = srgb && channel < 3 ? table.encode[average] : std::uint8_t(average);
            }
        }
    }
}

struct Mesh {
    struct SurfaceRange { DrawRange draw; UINT outfitMap; bool browCard; };
    bool hasBrowCards = false;
    ComPtr<ID3D12Resource> vertices;
    ComPtr<ID3D12Resource> indices;
    ComPtr<ID3D12Resource> surfaceVertices;
    ComPtr<ID3D12Resource> surfaceConstants;
    std::vector<SurfaceRange> surfaces;
    UINT vertexBytes = 0;
    UINT indexBytes = 0;
    UINT surfaceBytes = 0;
    UINT lashFirstIndex = 0;
    float lashRoughness = -1;
    int lashCardSlice = -1;
    DirectX::XMFLOAT3 minimum{}, maximum{};
    bool hasBounds = false;

    void MeasureBounds(const void* source, UINT count) {
        auto* data = static_cast<const std::byte*>(source);
        std::array<float, 3> lower{}, upper{};
        lower.fill(std::numeric_limits<float>::infinity());
        upper.fill(-std::numeric_limits<float>::infinity());
        for (UINT index = 0; index < count; ++index) {
            std::array<float, 3> position;
            std::memcpy(position.data(), data + size_t(index) * VertexStride, sizeof(position));
            if (!std::all_of(position.begin(), position.end(), [](float axis) { return std::isfinite(axis); }))
                continue;
            for (size_t axis = 0; axis < position.size(); ++axis) {
                lower[axis] = std::min(lower[axis], position[axis]);
                upper[axis] = std::max(upper[axis], position[axis]);
            }
        }
        hasBounds = std::isfinite(lower[0]);
        if (hasBounds) {
            minimum = {lower[0], lower[1], lower[2]};
            maximum = {upper[0], upper[1], upper[2]};
        }
    }
};

struct ImportLayer {
    UINT mode; // Hidden, existing material, or matcap.
    float opacity;
    float tint[3];
};

struct ImportComparison {
    ImportLayer source, fitted;
    float eye[3];
    UINT overlay; // Depth order, source foremost, or fitted foremost.
};

class Viewport {
public:
    Viewport(HWND window, const wchar_t* shaderPath, bool forceWarp) {
        Require(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory_)), "Create DXGI factory");
        if (!forceWarp) {
            for (UINT index = 0; SUCCEEDED(factory_->EnumAdapterByGpuPreference(
                index, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&adapter_))); ++index) {
                DXGI_ADAPTER_DESC1 description{};
                if (SUCCEEDED(adapter_->GetDesc1(&description)) &&
                    !(description.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) &&
                    SUCCEEDED(D3D12CreateDevice(adapter_.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device_))))
                    break;
                adapter_.Reset();
            }
        }
        if (!device_) {
            Require(factory_->EnumWarpAdapter(IID_PPV_ARGS(&adapter_)), "Find DX12 software adapter");
            Require(D3D12CreateDevice(adapter_.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device_)),
                "Create DX12 device");
            warp_ = true;
        }
        D3D12_COMMAND_QUEUE_DESC queueDesc{};
        queueDesc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        Require(device_->CreateCommandQueue(&queueDesc, IID_PPV_ARGS(&queue_)), "Create GPU queue");
        Require(device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator_)),
            "Create command allocator");
        Require(device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator_.Get(),
            nullptr, IID_PPV_ARGS(&commands_)), "Create command list");
        Require(commands_->Close(), "Close initial command list");
        Require(device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence_)), "Create GPU fence");
        event_.reset(CreateEventW(nullptr, FALSE, FALSE, nullptr));
        if (!event_)
            throw std::runtime_error("Create GPU fence event");

        CreateHeap(D3D12_DESCRIPTOR_HEAP_TYPE_RTV, BufferCount + 2, rtv_);
        CreateHeap(D3D12_DESCRIPTOR_HEAP_TYPE_DSV, CreatorShadowDsvStart + CreatorShadowMaxSlices, dsv_);
        CreateHeap(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, PreviewDescriptorCount + NativeOutfitMapCount + 1, textureHeap_,
            D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE);
        rtvStep_ = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_RTV);
        dsvStep_ = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_DSV);
        UpdateMaterialDescriptors();
        UpdateCreatorRectSourceDescriptor();
        UpdateCreatorRectLtcDescriptors();
        UpdateCreatorShadowDescriptor();
        UpdateCreatorLashCoverageDescriptor();
        UpdateImportGuideDescriptors();
        UpdateNativeOutfitDescriptors();
        CreatePipeline(shaderPath);
        expressionConstants_ = Buffer(ExpressionConstantBytes + 2 * CreatorShadowConstantBytes,
            D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* constants = nullptr;
        D3D12_RANGE noRead{};
        Require(expressionConstants_->Map(0, &noRead, &constants), "Map inactive shadow constants");
        std::memset(static_cast<std::byte*>(constants) + ExpressionConstantBytes, 0, CreatorShadowConstantBytes);
        const D3D12_RANGE written{ExpressionConstantBytes, ExpressionConstantBytes + CreatorShadowConstantBytes};
        expressionConstants_->Unmap(0, &written);

        DXGI_SWAP_CHAIN_DESC1 swapDesc{};
        swapDesc.Width = swapDesc.Height = 1;
        swapDesc.Format = ColorFormat;
        swapDesc.SampleDesc.Count = 1;
        swapDesc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        swapDesc.BufferCount = BufferCount;
        swapDesc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        ComPtr<IDXGISwapChain1> swap;
        Require(factory_->CreateSwapChainForHwnd(queue_.Get(), window, &swapDesc, nullptr, nullptr, &swap),
            "Create HWND swap chain");
        Require(swap.As(&swap_), "Get DX12 swap chain");
        factory_->MakeWindowAssociation(window, DXGI_MWA_NO_ALT_ENTER);
    }

    bool IsWarp() const { return warp_; }
    std::uint64_t LastFrameHash() const { return lastFrameHash_; }

    bool CopyLastFrame(std::uint32_t* rgba, UINT count) const {
        if (!rgba || lastPixels_.empty() || lastPixels_.size() != count)
            return false;
        std::memcpy(rgba, lastPixels_.data(), count * sizeof(std::uint32_t));
        return true;
    }

    void Upload(const void* vertices, UINT vertexCount, const void* indices, UINT indexCount,
        UINT lashFirstIndex = 0, float lashRoughness = -1, const void* surfaceVertices = nullptr,
        const SurfaceDraw* surfaces = nullptr, UINT surfaceCount = 0, int lashCardSlice = -1, Mesh* secondary = nullptr,
        const std::array<MaterialMap, MaterialMapCount>* outfitMaps = nullptr) {
        EnsureQueueIdle();
        if (!vertexCount && !indexCount) {
            if (secondary) {
                *secondary = {};
            } else {
                mesh_ = {};
                shadowMapsCurrent_ = false;
                ReleaseLashTargets();
            }
            return;
        }
        if (!vertices || !indices || !vertexCount || vertexCount > 2'000'000 ||
            !indexCount || indexCount > 6'000'000 || indexCount % 3 != 0)
            throw std::runtime_error("Scene exceeds the viewport geometry limits");
        Mesh next;
        if (lashRoughness >= 0) {
            if (lashFirstIndex >= indexCount || lashFirstIndex % 3 != 0 || !std::isfinite(lashRoughness))
                throw std::runtime_error("Invalid eyelash draw range");
            next.lashFirstIndex = lashFirstIndex;
            next.lashRoughness = std::clamp(lashRoughness, 0.0f, 1.0f);
        }
        if (lashCardSlice >= 0) {
            if (!surfaceVertices || lashRoughness < 0 || UINT(lashCardSlice) >= creatorLashCoverageSlices_)
                throw std::runtime_error("Invalid creator eyelash card coverage or UV data");
            next.lashCardSlice = lashCardSlice;
            next.surfaceBytes = vertexCount * SurfaceVertexStride;
        }
        next.vertexBytes = vertexCount * VertexStride;
        next.indexBytes = indexCount * sizeof(std::uint32_t);
        next.MeasureBounds(vertices, vertexCount);
        if (surfaceCount) {
            if (!surfaceVertices || !surfaces || surfaceCount > 1024)
                throw std::runtime_error("Invalid surface material data");
            const UINT solidCount = next.lashRoughness >= 0 ? lashFirstIndex : indexCount;
            UINT end = 0;
            next.surfaces.reserve(surfaceCount);
            for (UINT i = 0; i < surfaceCount; ++i) {
                const auto& draw = surfaces[i];
                if (draw.range.firstIndex != end || !draw.range.indexCount || draw.range.indexCount % 3 != 0 ||
                    draw.range.indexCount > solidCount - end ||
                    !std::all_of(draw.constants.begin(), draw.constants.end(), [](float x) { return std::isfinite(x); }))
                    throw std::runtime_error("Invalid surface material draw range or parameters");
                UINT outfitMap = NativeOutfitMapCount;
                const bool browCard = draw.constants[0] == BrowCardSurface;
                if (draw.constants[0] == NativeOutfitSurface || browCard) {
                    const float slot = draw.constants[1];
                    const auto& bank = outfitMaps ? *outfitMaps : nativeOutfitMaps_;
                    if (slot < 0 || slot >= NativeOutfitMapCount || std::floor(slot) != slot || !bank[UINT(slot)].texture)
                        throw std::runtime_error("The textured surface draw has no assigned texture");
                    outfitMap = UINT(slot);
                }
                next.surfaces.push_back({draw.range, outfitMap, browCard});
                next.hasBrowCards |= browCard;
                end += draw.range.indexCount;
            }
            if (end != solidCount)
                throw std::runtime_error("Surface material ranges do not cover the solid mesh");
            next.surfaceBytes = vertexCount * SurfaceVertexStride;
        }
        const UINT64 surfaceOffset = UINT64(next.vertexBytes) + next.indexBytes;
        const UINT64 bytes = surfaceOffset + next.surfaceBytes;
        const UINT allocationCount = 2u + (next.surfaceBytes ? 1u : 0u) + (surfaceCount ? 1u : 0u);
        CheckBudget(bytes + UINT64(surfaceCount) * SurfaceConstantStride +
            allocationCount * D3D12_DEFAULT_RESOURCE_PLACEMENT_ALIGNMENT);
        auto upload = Buffer(bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        next.vertices = Buffer(next.vertexBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
        next.indices = Buffer(next.indexBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
        if (next.surfaceBytes)
            next.surfaceVertices = Buffer(next.surfaceBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
        if (surfaceCount)
            next.surfaceConstants = Buffer(UINT64(surfaceCount) * SurfaceConstantStride, D3D12_HEAP_TYPE_UPLOAD,
                D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mapped = nullptr;
        D3D12_RANGE noRead{};
        Require(upload->Map(0, &noRead, &mapped), "Map upload buffer");
        std::memcpy(mapped, vertices, next.vertexBytes);
        std::memcpy(static_cast<std::byte*>(mapped) + next.vertexBytes, indices, next.indexBytes);
        if (next.surfaceBytes)
            std::memcpy(static_cast<std::byte*>(mapped) + surfaceOffset, surfaceVertices, next.surfaceBytes);
        upload->Unmap(0, nullptr);
        if (next.surfaceConstants) {
            Require(next.surfaceConstants->Map(0, &noRead, &mapped), "Map surface material constants");
            for (UINT i = 0; i < surfaceCount; ++i)
                std::memcpy(static_cast<std::byte*>(mapped) + UINT64(i) * SurfaceConstantStride,
                    surfaces[i].constants.data(), SurfaceConstantCount * sizeof(float));
            next.surfaceConstants->Unmap(0, nullptr);
        }

        Begin();
        commands_->CopyBufferRegion(next.vertices.Get(), 0, upload.Get(), 0, next.vertexBytes);
        commands_->CopyBufferRegion(next.indices.Get(), 0, upload.Get(), next.vertexBytes, next.indexBytes);
        D3D12_RESOURCE_BARRIER barriers[] = {
            Transition(next.vertices.Get(), D3D12_RESOURCE_STATE_COPY_DEST,
                D3D12_RESOURCE_STATE_VERTEX_AND_CONSTANT_BUFFER),
            Transition(next.indices.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_INDEX_BUFFER)
        };
        commands_->ResourceBarrier(2, barriers);
        if (next.surfaceVertices) {
            commands_->CopyBufferRegion(next.surfaceVertices.Get(), 0, upload.Get(), surfaceOffset, next.surfaceBytes);
            auto barrier = Transition(next.surfaceVertices.Get(), D3D12_RESOURCE_STATE_COPY_DEST,
                D3D12_RESOURCE_STATE_VERTEX_AND_CONSTANT_BUFFER);
            commands_->ResourceBarrier(1, &barrier);
        }
        // Keep all submitted resources alive even if the driver reports a timeout.
        pendingUpload_ = upload;
        pendingMesh_ = next;
        Submit();
        (secondary ? *secondary : mesh_) = std::move(next);
        pendingMesh_ = {};
        pendingUpload_.Reset();
        if (!secondary) {
            shadowMapsCurrent_ = false;
            if (mesh_.lashRoughness < 0)
                ReleaseLashTargets();
        }
    }

    void UploadImportSource(const void* vertices, UINT vertexCount, const void* indices, UINT indexCount) {
        if (vertexCount && !importMatcapPipeline_)
            throw std::runtime_error("This shader does not support the import comparison");
        Upload(vertices, vertexCount, indices, indexCount, 0, -1, nullptr, nullptr, 0, -1, &importSource_);
    }

    void SetImportGuideTextures(const MaterialMapUpload* maps, UINT count) {
        if (!importGuidePipeline_ || !maps || !count || count > 2)
            throw std::runtime_error("Fitted guide textures are unavailable");
        for (UINT i = 0; i < count; ++i) {
            const auto& map = maps[i];
            const UINT edge = map.slot == 0 ? 2048u : map.slot == 3 ? 4096u : 0u;
            if (!edge || map.width != edge || map.height != edge)
                throw std::runtime_error("Invalid fitted guide texture layout");
        }
        EnsureQueueIdle();
        importGuideMaps_ = StageMaterialMaps(maps, count, &importGuideMaps_);
        UpdateImportGuideDescriptors();
    }

    void SetImportGuideUvs(const void* vertices, UINT count, bool enabled) {
        if (count) {
            if (!vertices || count != mesh_.vertexBytes / VertexStride)
                throw std::runtime_error("Fitted guide UVs do not match the uploaded mesh");
            EnsureQueueIdle();
            const UINT bytes = count * 3 * sizeof(float);
            auto next = Buffer(bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
            void* data = nullptr;
            D3D12_RANGE noRead{};
            Require(next->Map(0, &noRead, &data), "Map fitted guide UVs");
            std::memcpy(data, vertices, bytes);
            next->Unmap(0, nullptr);
            importGuideUvs_ = std::move(next);
        }
        importGuideEnabled_ = enabled && importGuideUvs_;
    }

    void UploadMaterialScene(const void* vertices, UINT vertexCount, const void* indices, UINT indexCount,
        const void* surfaceVertices, const SurfaceDraw* surfaces, UINT surfaceCount,
        UINT lashFirstIndex, float lashRoughness, const MaterialMapUpload* maps, UINT mapCount, int lashCardSlice = -1) {
        EnsureQueueIdle();
        auto next = StageMaterialMaps(maps, mapCount);
        Upload(vertices, vertexCount, indices, indexCount, lashFirstIndex, lashRoughness,
            surfaceVertices, surfaces, surfaceCount, lashCardSlice);
        materialMaps_ = std::move(next);
        UpdateMaterialDescriptors();
    }

    void UploadNativeOutfitScene(const void* vertices, UINT vertexCount, const void* indices, UINT indexCount,
        const void* surfaceVertices, const SurfaceDraw* surfaces, UINT surfaceCount,
        UINT lashFirstIndex, float lashRoughness, int lashCardSlice, const MaterialMapUpload* maps, UINT mapCount,
        const MaterialMapUpload* outfitMaps, UINT outfitMapCount) {
        EnsureQueueIdle();
        auto nextSkin = mapCount ? StageMaterialMaps(maps, mapCount) : materialMaps_;
        auto nextOutfit = outfitMapCount ? StageMaterialMaps(outfitMaps, outfitMapCount, &nativeOutfitMaps_, true) : nativeOutfitMaps_;
        Upload(vertices, vertexCount, indices, indexCount, lashFirstIndex, lashRoughness,
            surfaceVertices, surfaces, surfaceCount, lashCardSlice, nullptr, &nextOutfit);
        if (mapCount) {
            materialMaps_ = std::move(nextSkin);
            UpdateMaterialDescriptors();
        }
        if (outfitMapCount) {
            nativeOutfitMaps_ = std::move(nextOutfit);
            UpdateNativeOutfitDescriptors();
        }
    }

    struct Marker { int x, y, style; };
    struct GuideSegment { std::array<float, 3> first, last; };
    static_assert(sizeof(GuideSegment) == 6 * sizeof(float));
    struct BoneVertex { std::array<float, 3> position; UINT color; };
    struct BoneSegment { BoneVertex first, last; };
    static_assert(sizeof(BoneVertex) == 16 && sizeof(BoneSegment) == 32);

    void SetBackground(UINT rgb) {
        customBackground_ = rgb <= 0xffffff;
        backgroundColor_ = { float((rgb >> 16) & 0xff) / 255, float((rgb >> 8) & 0xff) / 255,
            float(rgb & 0xff) / 255, 1.0f };
    }

    void SetCreatorRectSources(const std::uint8_t* pixels, UINT bytes) {
        EnsureQueueIdle();
        if (!pixels && !bytes) {
            creatorRectSources_.Reset();
            UpdateCreatorRectSourceDescriptor();
            return;
        }
        if (!pixels || bytes != CreatorRectSourceBytes)
            throw std::runtime_error("Invalid creator rectangle source texture data");

        D3D12_RESOURCE_DESC desc{};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        desc.Width = desc.Height = CreatorRectSourceEdge;
        desc.DepthOrArraySize = CreatorRectSourceSlices;
        desc.MipLevels = CreatorRectSourceMips;
        desc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
        desc.SampleDesc.Count = 1;
        std::array<D3D12_PLACED_SUBRESOURCE_FOOTPRINT, CreatorRectSourceSlices * CreatorRectSourceMips> footprints{};
        UINT64 stagingBytes = 0;
        device_->GetCopyableFootprints(&desc, 0, UINT(footprints.size()), 0, footprints.data(), nullptr, nullptr, &stagingBytes);
        const auto allocated = device_->GetResourceAllocationInfo(0, 1, &desc).SizeInBytes;
        if (allocated == UINT64_MAX || stagingBytes == UINT64_MAX)
            throw std::runtime_error("DX12 rejected the creator rectangle source texture layout");
        CheckBudget(allocated + stagingBytes);

        D3D12_HEAP_PROPERTIES heap{};
        heap.Type = D3D12_HEAP_TYPE_DEFAULT;
        ComPtr<ID3D12Resource> next;
        Require(device_->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc,
            D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&next)), "Allocate creator rectangle source textures");
        auto staging = Buffer(stagingBytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        D3D12_RANGE noRead{};
        void* mapped = nullptr;
        Require(staging->Map(0, &noRead, &mapped), "Map creator rectangle source textures");
        auto* targetBytes = static_cast<std::uint8_t*>(mapped);
        for (const auto& placed : footprints) {
            const auto& mip = placed.Footprint;
            const UINT rowBytes = mip.Width * CreatorRectSourcePixelBytes;
            for (UINT row = 0; row < mip.Height; ++row, pixels += rowBytes)
                std::memcpy(targetBytes + placed.Offset + UINT64(row) * mip.RowPitch, pixels, rowBytes);
        }
        staging->Unmap(0, nullptr);

        Begin();
        D3D12_TEXTURE_COPY_LOCATION source{}, target{};
        source.pResource = staging.Get();
        source.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
        target.pResource = next.Get();
        target.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
        for (UINT index = 0; index < footprints.size(); ++index) {
            source.PlacedFootprint = footprints[index];
            target.SubresourceIndex = index;
            commands_->CopyTextureRegion(&target, 0, 0, 0, &source, nullptr);
        }
        auto barrier = Transition(next.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE);
        commands_->ResourceBarrier(1, &barrier);
        pendingRectSourceUpload_ = std::move(staging);
        pendingRectSources_ = std::move(next);
        Submit();
        pendingRectSourceUpload_.Reset();
        creatorRectSources_ = std::move(pendingRectSources_);
        UpdateCreatorRectSourceDescriptor();
    }

    void SetCreatorRectLtc(const std::uint8_t* pixels, UINT bytes) {
        EnsureQueueIdle();
        if (!pixels && bytes == 0) {
            creatorRectLtc_ = {};
            UpdateCreatorRectLtcDescriptors();
            return;
        }
        if (!pixels || bytes != CreatorRectLtcBytes)
            throw std::runtime_error("Invalid creator rectangle LTC data size");
        for (UINT highByte = 1; highByte < bytes; highByte += 2)
            if ((pixels[highByte] & 0x7c) == 0x7c)
                throw std::runtime_error("Non-finite creator rectangle LTC coefficient");

        std::array<D3D12_RESOURCE_DESC, CreatorRectLtcCount> textures{};
        for (UINT index = 0; index < textures.size(); ++index) {
            auto& desc = textures[index];
            desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
            desc.Width = desc.Height = CreatorRectLtcEdge;
            desc.DepthOrArraySize = desc.MipLevels = 1;
            desc.Format = CreatorRectLtcFormats[index];
            desc.SampleDesc.Count = 1;
        }
        const auto allocation = device_->GetResourceAllocationInfo(0, UINT(textures.size()), textures.data()).SizeInBytes;
        if (allocation == UINT64_MAX)
            throw std::runtime_error("DX12 rejected the creator rectangle LTC layout");
        constexpr UINT64 alignment = D3D12_DEFAULT_RESOURCE_PLACEMENT_ALIGNMENT;
        const UINT64 stagingAllocation = ((bytes + alignment - 1) / alignment) * alignment;
        CheckBudget(allocation + stagingAllocation);
        D3D12_HEAP_PROPERTIES heap{};
        heap.Type = D3D12_HEAP_TYPE_DEFAULT;
        std::array<ComPtr<ID3D12Resource>, CreatorRectLtcCount> next;
        for (UINT index = 0; index < next.size(); ++index)
            Require(device_->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &textures[index],
                D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&next[index])), "Allocate creator rectangle LTC texture");
        auto staging = Buffer(bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        D3D12_RANGE noRead{};
        void* mapped = nullptr;
        Require(staging->Map(0, &noRead, &mapped), "Map creator rectangle LTC textures");
        std::memcpy(mapped, pixels, bytes);
        staging->Unmap(0, nullptr);

        Begin();
        UINT64 offset = 0;
        for (UINT index = 0; index < next.size(); ++index) {
            D3D12_TEXTURE_COPY_LOCATION source{}, target{};
            source.pResource = staging.Get();
            source.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
            source.PlacedFootprint = {offset, {CreatorRectLtcFormats[index], CreatorRectLtcEdge, CreatorRectLtcEdge, 1,
                CreatorRectLtcRowBytes[index]}};
            target.pResource = next[index].Get();
            target.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
            commands_->CopyTextureRegion(&target, 0, 0, 0, &source, nullptr);
            auto barrier = Transition(next[index].Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE);
            commands_->ResourceBarrier(1, &barrier);
            offset += UINT64(CreatorRectLtcEdge) * CreatorRectLtcRowBytes[index];
        }
        pendingRectLtcUpload_ = std::move(staging);
        pendingRectLtc_ = std::move(next);
        Submit();
        pendingRectLtcUpload_.Reset();
        creatorRectLtc_ = std::move(pendingRectLtc_);
        UpdateCreatorRectLtcDescriptors();
    }

    void SetCreatorLashCoverage(const std::uint8_t* pixels, UINT bytes, UINT slices) {
        EnsureQueueIdle();
        if (!pixels || !slices || slices > CreatorLashCoverageStyles || bytes != slices * CreatorLashCoverageBytesPerStyle ||
            creatorLashCoverage_)
            throw std::runtime_error("Invalid creator eyelash coverage data");

        D3D12_RESOURCE_DESC desc{};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        desc.Width = desc.Height = CreatorLashCoverageEdge;
        desc.DepthOrArraySize = static_cast<UINT16>(slices);
        desc.MipLevels = CreatorLashCoverageMips;
        desc.Format = DXGI_FORMAT_R8_UNORM;
        desc.SampleDesc.Count = 1;
        const UINT count = slices * CreatorLashCoverageMips;
        std::array<D3D12_PLACED_SUBRESOURCE_FOOTPRINT, CreatorLashCoverageStyles * CreatorLashCoverageMips> footprints{};
        UINT64 stagingBytes = 0;
        device_->GetCopyableFootprints(&desc, 0, count, 0, footprints.data(), nullptr, nullptr, &stagingBytes);
        const auto allocated = device_->GetResourceAllocationInfo(0, 1, &desc).SizeInBytes;
        if (allocated == UINT64_MAX || stagingBytes == UINT64_MAX)
            throw std::runtime_error("DX12 rejected the creator eyelash coverage layout");
        constexpr UINT64 alignment = D3D12_DEFAULT_RESOURCE_PLACEMENT_ALIGNMENT;
        CheckBudget(allocated + ((stagingBytes + alignment - 1) & ~(alignment - 1)));

        D3D12_HEAP_PROPERTIES heap{};
        heap.Type = D3D12_HEAP_TYPE_DEFAULT;
        ComPtr<ID3D12Resource> next;
        Require(device_->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COPY_DEST,
            nullptr, IID_PPV_ARGS(&next)), "Allocate creator eyelash coverage");
        auto staging = Buffer(stagingBytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        D3D12_RANGE noRead{};
        void* mapped = nullptr;
        Require(staging->Map(0, &noRead, &mapped), "Map creator eyelash coverage");
        auto* targetBytes = static_cast<std::uint8_t*>(mapped);
        for (UINT index = 0; index < count; ++index) {
            const auto& placed = footprints[index];
            const auto& mip = placed.Footprint;
            for (UINT row = 0; row < mip.Height; ++row, pixels += mip.Width)
                std::memcpy(targetBytes + placed.Offset + UINT64(row) * mip.RowPitch, pixels, mip.Width);
        }
        staging->Unmap(0, nullptr);

        Begin();
        D3D12_TEXTURE_COPY_LOCATION source{}, target{};
        source.pResource = staging.Get();
        source.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
        target.pResource = next.Get();
        target.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
        for (UINT index = 0; index < count; ++index) {
            source.PlacedFootprint = footprints[index];
            target.SubresourceIndex = index;
            commands_->CopyTextureRegion(&target, 0, 0, 0, &source, nullptr);
        }
        auto barrier = Transition(next.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE);
        commands_->ResourceBarrier(1, &barrier);
        pendingLashCoverageUpload_ = std::move(staging);
        pendingLashCoverage_ = std::move(next);
        Submit();
        pendingLashCoverageUpload_.Reset();
        creatorLashCoverage_ = std::move(pendingLashCoverage_);
        creatorLashCoverageSlices_ = slices;
        UpdateCreatorLashCoverageDescriptor();
    }

    void SetBoneOverlay(const BoneSegment* segments, UINT count) {
        EnsureQueueIdle();
        if (count == 0) {
            boneSegmentCount_ = 0;
            return;
        }
        auto finite = [](const auto& point) {
            return std::all_of(point.begin(), point.end(), [](float value) { return std::isfinite(value); });
        };
        if (!segments || count > BoneSegmentLimit ||
            !std::all_of(segments, segments + count, [&](const auto& segment) {
                return finite(segment.first.position) && finite(segment.last.position);
            }))
            throw std::runtime_error("Invalid viewport bone segments");
        if (!boneBuffer_) {
            constexpr UINT bytes = BoneSegmentLimit * sizeof(BoneSegment);
            CheckBudget(bytes);
            boneBuffer_ = Buffer(bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        }
        D3D12_RANGE noRead{};
        void* mapped = nullptr;
        Require(boneBuffer_->Map(0, &noRead, &mapped), "Map viewport bone segments");
        const D3D12_RANGE written{0, count * sizeof(BoneSegment)};
        std::memcpy(mapped, segments, written.End);
        boneBuffer_->Unmap(0, &written);
        boneSegmentCount_ = count;
    }

    void SetSceneScale(UINT percent) {
        if (percent != 50 && percent != 70 && percent != 100)
            throw std::runtime_error("Invalid scene scale");
        sceneScalePercent_ = percent;
    }

    void GetLastSceneExtent(UINT& width, UINT& height) const {
        width = lastSceneWidth_;
        height = lastSceneHeight_;
    }

    void SetDynamicShadows(int enabled) {
        if (enabled != 0 && enabled != 1)
            throw std::runtime_error("Invalid dynamic shadow mode");
        dynamicShadows_ = enabled != 0;
    }

    UINT GetLastShadowCasterCount() const { return lastShadowCasterCount_; }

    UINT Draw(UINT width, UINT height, const float* matrix, int readback,
        const Marker* markers = nullptr, UINT markerCount = 0, Appearance appearance = Appearance::Skin,
        const float* expressionWeights = nullptr, const GuideSegment* guides = nullptr, UINT guideCount = 0,
        Lighting lighting = Lighting::Studio, float yawDegrees = 0.0f, const ImportComparison* comparison = nullptr,
        const DrawRange* fittedSkin = nullptr, UINT skinCount = 0) {
        EnsureQueueIdle();
        if (!matrix || !width || !height || width > 8192 || height > 8192)
            throw std::runtime_error("Viewport dimensions outside 1–8192 pixels");
        if (comparison) {
            const auto validLayer = [](const ImportLayer& layer) {
                return layer.mode <= 2 && std::isfinite(layer.opacity) && layer.opacity >= 0 && layer.opacity <= 1 &&
                    std::all_of(std::begin(layer.tint), std::end(layer.tint), [](float v) { return std::isfinite(v) && v >= 0 && v <= 1; });
            };
            if (comparison->overlay > 2 || !validLayer(comparison->source) || !validLayer(comparison->fitted) ||
                !std::all_of(std::begin(comparison->eye), std::end(comparison->eye), [](float v) { return std::isfinite(v); }))
                throw std::runtime_error("Invalid import comparison options");
            if (comparison->fitted.mode == 2) {
                const UINT count = mesh_.indexBytes / sizeof(std::uint32_t);
                if (!fittedSkin || !skinCount || skinCount > 32)
                    throw std::runtime_error("The fitted mesh has no skin draw ranges");
                for (UINT i = 0; i < skinCount; ++i) {
                    const auto& range = fittedSkin[i];
                    if (range.firstIndex >= count || !range.indexCount || range.firstIndex % 3 || range.indexCount % 3 ||
                        range.indexCount > count - range.firstIndex)
                        throw std::runtime_error("Invalid fitted skin draw range");
                }
            }
        }
        const bool drawFittedExisting = !comparison || comparison->fitted.mode == 1;
        Resize(width, height);
        UINT sceneWidth = std::max(1u, (width * sceneScalePercent_ + 50) / 100);
        UINT sceneHeight = std::max(1u, (height * sceneScalePercent_ + 50) / 100);
        const bool scaled = (sceneWidth != width || sceneHeight != height) && TrySceneScaleTargets(sceneWidth, sceneHeight);
        if (!scaled) {
            sceneWidth = width;
            sceneHeight = height;
        }
        if (guideCount)
            UploadGuides(guides, guideCount);
        UINT index = swap_->GetCurrentBackBufferIndex();
        auto* color = colors_[index].Get();
        const bool hasSurfaces = drawFittedExisting && (appearance == Appearance::Skin || appearance == Appearance::Unlit || appearance == Appearance::Normals) &&
            mesh_.surfaceVertices != nullptr;
        if (hasSurfaces) {
            D3D12_RANGE noRead{};
            void* mapped = nullptr;
            Require(expressionConstants_->Map(0, &noRead, &mapped), "Map expression material constants");
            if (expressionWeights)
                std::memcpy(mapped, expressionWeights, ExpressionWeightCount * sizeof(float));
            else
                std::memset(mapped, 0, ExpressionWeightCount * sizeof(float));
            expressionConstants_->Unmap(0, nullptr);
        }
        const bool topology = appearance == Appearance::Topology || appearance == Appearance::UnlitTopology;
        const bool wireframe = appearance == Appearance::Wireframe;
        const bool wantsShadows = drawFittedExisting && dynamicShadows_ && mesh_.indices && lighting >= Lighting::CreatorStudio &&
            (appearance == Appearance::Skin || appearance == Appearance::Clay || appearance == Appearance::Topology);
        const bool shadowRefresh = wantsShadows &&
            (!shadowMapsCurrent_ || shadowLighting_ != lighting || shadowYaw_ != yawDegrees);
        const bool shadows = wantsShadows && (!shadowRefresh || PrepareCreatorShadows(lighting, yawDegrees));
        const bool antialias = drawFittedExisting && !topology && !wireframe && mesh_.lashRoughness >= 0 &&
            (!comparison || comparison->source.mode != 2 || importMatcapMsaaPipeline_) &&
            (!hasSurfaces || surfaceLashPipeline_) && (mesh_.lashCardSlice < 0 || lashCardMsaaPipeline_) &&
            (!mesh_.hasBrowCards || browCardMsaaPipeline_) &&
            EnsureLashTargets(scaled ? scaledSceneDepth_.Get() : depth_.Get());
        auto rtv = Rtv(index);
        auto drawRtv = antialias ? Rtv(BufferCount) : scaled ? Rtv(BufferCount + 1) : rtv;
        auto dsv = Dsv(antialias ? 1 : scaled ? 2 : 0);
        auto* sceneColor = scaled ? scaledSceneColor_.Get() : color;
        const auto sceneRestingState = scaled ? D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE : D3D12_RESOURCE_STATE_PRESENT;
        D3D12_VIEWPORT viewport{0, 0, float(width_), float(height_), 0, 1};
        D3D12_RECT rect{0, 0, LONG(width_), LONG(height_)};

        Begin();
        if (shadows && shadowRefresh)
            DrawCreatorShadows();
        auto barrier = antialias
            ? Transition(lashColor_.Get(), D3D12_RESOURCE_STATE_RESOLVE_SOURCE, D3D12_RESOURCE_STATE_RENDER_TARGET)
            : Transition(sceneColor, sceneRestingState, D3D12_RESOURCE_STATE_RENDER_TARGET);
        commands_->ResourceBarrier(1, &barrier);
        D3D12_VIEWPORT sceneViewport{0, 0, float(sceneWidth), float(sceneHeight), 0, 1};
        D3D12_RECT sceneRect{0, 0, LONG(sceneWidth), LONG(sceneHeight)};
        commands_->RSSetViewports(1, &sceneViewport);
        commands_->RSSetScissorRects(1, &sceneRect);
        commands_->OMSetRenderTargets(1, &drawRtv, FALSE, &dsv);
        constexpr float softBackground[] = {0.23f, 0.25f, 0.28f, 1.0f};
        constexpr float rimBackground[] = {0.052f, 0.057f, 0.075f, 1.0f};
        constexpr float creatorBackground[] = {0.29f, 0.29f, 0.29f, 1.0f};
        const float* background = customBackground_ ? backgroundColor_.data() : lighting == Lighting::Soft ? softBackground :
            lighting == Lighting::Rim ? rimBackground : lighting >= Lighting::CreatorStudio ? creatorBackground : Background;
        commands_->ClearRenderTargetView(drawRtv, background, 0, nullptr);
        commands_->ClearDepthStencilView(dsv, D3D12_CLEAR_FLAG_DEPTH, 1, 0, 0, nullptr);
        if (drawFittedExisting && mesh_.indices) {
            D3D12_VERTEX_BUFFER_VIEW vertexView{mesh_.vertices->GetGPUVirtualAddress(),
                mesh_.vertexBytes, VertexStride};
            D3D12_INDEX_BUFFER_VIEW indexView{mesh_.indices->GetGPUVirtualAddress(),
                mesh_.indexBytes, DXGI_FORMAT_R32_UINT};
            commands_->SetGraphicsRootSignature(root_.Get());
            commands_->SetGraphicsRoot32BitConstants(0, 16, matrix, 0);
            commands_->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            commands_->IASetVertexBuffers(0, 1, &vertexView);
            commands_->IASetIndexBuffer(&indexView);
            const UINT indexCount = mesh_.indexBytes / sizeof(std::uint32_t);
            const bool hasLashes = mesh_.lashRoughness >= 0;
            const UINT solidCount = hasLashes ? mesh_.lashFirstIndex : indexCount;
            const float material[] = {-matrix[3], -matrix[7], -matrix[11], -1};
            commands_->SetGraphicsRoot32BitConstants(1, UINT(std::size(material)), material, 0);
            commands_->SetGraphicsRoot32BitConstant(1, static_cast<UINT>(appearance), 4);
            commands_->SetGraphicsRoot32BitConstant(1, static_cast<UINT>(lighting), 5);
            const auto radians = yawDegrees * (3.14159265f / 180.0f);
            const float lightRotation[] = {std::sin(radians), std::cos(radians)};
            commands_->SetGraphicsRoot32BitConstants(1, 2, lightRotation, 6);
            commands_->SetGraphicsRoot32BitConstant(1, creatorRectSources_ ? 1 : 0, 8);
            commands_->SetGraphicsRoot32BitConstant(1, creatorRectLtc_[0] ? 1 : 0, 9);
            commands_->SetGraphicsRootConstantBufferView(5, expressionConstants_->GetGPUVirtualAddress() +
                ExpressionConstantBytes + (shadows ? CreatorShadowConstantBytes : 0));
            ID3D12DescriptorHeap* heaps[] = {textureHeap_.Get()};
            commands_->SetDescriptorHeaps(UINT(std::size(heaps)), heaps);
            commands_->SetGraphicsRootDescriptorTable(3, textureHeap_->GetGPUDescriptorHandleForHeapStart());
            auto* legacy = antialias ? lashPipeline_.Get() : pipeline_.Get();
            if (hasSurfaces) {
                commands_->SetGraphicsRootConstantBufferView(4, expressionConstants_->GetGPUVirtualAddress());
                commands_->SetPipelineState(antialias ? surfaceLashPipeline_.Get() : surfacePipeline_.Get());
                D3D12_VERTEX_BUFFER_VIEW surfaceView{mesh_.surfaceVertices->GetGPUVirtualAddress(),
                    mesh_.surfaceBytes, SurfaceVertexStride};
                commands_->IASetVertexBuffers(1, 1, &surfaceView);
                const auto base = mesh_.surfaceConstants->GetGPUVirtualAddress();
                const UINT step = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
                const auto outfitStart = textureHeap_->GetGPUDescriptorHandleForHeapStart().ptr + UINT64(NativeOutfitDescriptor) * step;
                commands_->SetGraphicsRootDescriptorTable(7, {outfitStart + UINT64(NativeOutfitMapCount) * step});
                auto drawSurface = [&](std::size_t i) {
                    const auto& part = mesh_.surfaces[i];
                    if (part.outfitMap != NativeOutfitMapCount)
                        commands_->SetGraphicsRootDescriptorTable(7, {outfitStart + UINT64(part.outfitMap) * step});
                    commands_->SetGraphicsRootConstantBufferView(2, base + i * SurfaceConstantStride);
                    commands_->DrawIndexedInstanced(part.draw.indexCount, 1, part.draw.firstIndex, 0, 0);
                };
                for (std::size_t i = 0; i < mesh_.surfaces.size(); ++i)
                    if (!mesh_.surfaces[i].browCard)
                        drawSurface(i);
                if (mesh_.hasBrowCards) {
                    commands_->SetPipelineState(antialias ? browCardMsaaPipeline_.Get() : browCardPipeline_.Get());
                    for (std::size_t i = 0; i < mesh_.surfaces.size(); ++i)
                        if (mesh_.surfaces[i].browCard)
                            drawSurface(i);
                }
            } else if (solidCount && !wireframe) {
                commands_->SetPipelineState(legacy);
                commands_->DrawIndexedInstanced(solidCount, 1, 0, 0, 0);
            }
            if (hasLashes && !wireframe) {
                commands_->SetGraphicsRoot32BitConstants(1, 1, &mesh_.lashRoughness, 3);
                if (mesh_.lashCardSlice >= 0) {
                    const D3D12_VERTEX_BUFFER_VIEW uv{mesh_.surfaceVertices->GetGPUVirtualAddress(), mesh_.surfaceBytes, SurfaceVertexStride};
                    commands_->IASetVertexBuffers(1, 1, &uv);
                    commands_->SetGraphicsRoot32BitConstant(1, UINT(mesh_.lashCardSlice), 10);
                    commands_->SetPipelineState(antialias ? lashCardMsaaPipeline_.Get() : lashCardPipeline_.Get());
                } else
                    commands_->SetPipelineState(legacy);
                commands_->DrawIndexedInstanced(indexCount - solidCount, 1, solidCount, 0, 0);
            }
            if (topology || wireframe) {
                if (hasLashes)
                    commands_->SetGraphicsRoot32BitConstants(1, 1, material + 3, 3);
                commands_->SetPipelineState(wirePipeline_.Get());
                commands_->DrawIndexedInstanced(indexCount, 1, 0, 0, 0);
            }
        }
        if (comparison && !wireframe && !topology) {
            const bool bothMatcaps = comparison->source.mode == 2 && comparison->fitted.mode == 2;
            const float sourceDepth = !bothMatcaps ? 0.f : comparison->overlay == 1 ? -1.f : comparison->overlay == 2 ? 1.f : 0.f;
            if (comparison->fitted.mode == 2)
                DrawImportLayer(mesh_, comparison->fitted, comparison->eye, 0, matrix, appearance, lighting, yawDegrees, antialias,
                    fittedSkin, skinCount);
            if (comparison->source.mode)
                DrawImportLayer(importSource_, comparison->source, comparison->eye, sourceDepth, matrix, appearance, lighting, yawDegrees, antialias);
        }
        if (antialias) {
            const D3D12_RESOURCE_BARRIER resolve[] = {
                Transition(lashColor_.Get(), D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_RESOLVE_SOURCE),
                Transition(sceneColor, sceneRestingState, D3D12_RESOURCE_STATE_RESOLVE_DEST)
            };
            commands_->ResourceBarrier(UINT(std::size(resolve)), resolve);
            commands_->ResolveSubresource(sceneColor, 0, lashColor_.Get(), 0, ColorFormat);
            barrier = Transition(sceneColor, D3D12_RESOURCE_STATE_RESOLVE_DEST,
                scaled ? sceneRestingState : D3D12_RESOURCE_STATE_RENDER_TARGET);
            commands_->ResourceBarrier(1, &barrier);
        } else if (scaled) {
            barrier = Transition(sceneColor, D3D12_RESOURCE_STATE_RENDER_TARGET, sceneRestingState);
            commands_->ResourceBarrier(1, &barrier);
        }
        if (scaled)
            DrawScaledScene(color, rtv, viewport, rect);
        if (boneSegmentCount_) {
            const D3D12_VERTEX_BUFFER_VIEW boneView{boneBuffer_->GetGPUVirtualAddress(),
                UINT(boneSegmentCount_ * sizeof(BoneSegment)), sizeof(BoneVertex)};
            DrawOverlayLines(boneView, bonePipeline_.Get(), boneSegmentCount_, matrix, rtv);
        }
        if (guideCount) {
            const D3D12_VERTEX_BUFFER_VIEW guideView{guideBuffer_->GetGPUVirtualAddress(),
                UINT(guideCount * sizeof(GuideSegment)), 3 * sizeof(float)};
            DrawOverlayLines(guideView, guidePipeline_.Get(), guideCount, matrix, rtv);
        }
        if (markers && markerCount <= 128) {
            constexpr float colors[][4] = {{1, 0.78f, 0.15f, 1}, {0.24f, 0.86f, 1, 1},
                {0.35f, 1, 0.46f, 1}, {1, 1, 1, 1}};
            constexpr float axes[][4] = {{0.95f, 0.30f, 0.26f, 1}, {0.42f, 0.81f, 0.36f, 1},
                {0.37f, 0.61f, 1, 1}};
            constexpr float outline[] = {0.05f, 0.06f, 0.08f, 1};
            constexpr float neutral[] = {0.59f, 0.59f, 0.59f, 1};
            constexpr float highlight[] = {0.88f, 0.88f, 0.88f, 1};
            constexpr float empty[] = {0.43f, 0.43f, 0.43f, 1};
            constexpr float sculptHover[] = {0.69f, 0.46f, 0.93f, 1};
            std::vector<D3D12_RECT> markerRows;
            auto paint = [&](const float* ink) {
                const UINT count = UINT(markerRows.size());
                for (UINT i = 0; i < count; i += 8)
                    commands_->ClearRenderTargetView(rtv, ink, std::min(8u, count - i), markerRows.data() + i);
            };
            auto circle = [&](const Marker& point, int radius, int thickness, const float* ink) {
                markerRows.clear();
                auto segment = [&](int left, int right, int row) {
                    left = std::max(0, point.x + left);
                    right = std::min(int(width), point.x + right);
                    if (left < right)
                        markerRows.push_back({left, row, right, row + 1});
                };
                const int inner = radius - thickness;
                for (int y = -radius; y <= radius; ++y) {
                    const int row = point.y + y;
                    if (row < 0 || row >= int(height))
                        continue;
                    const int outside = int(std::sqrt(float(radius * radius - y * y)));
                    if (inner < std::abs(y)) {
                        segment(-outside, outside + 1, row);
                    } else {
                        const int inside = int(std::sqrt(float(inner * inner - y * y)));
                        segment(-outside, -inside, row);
                        segment(inside + 1, outside + 1, row);
                    }
                }
                paint(ink);
            };
            auto line = [&](const Marker& from, const Marker& to, const float* ink) {
                const bool horizontal = std::abs(double(to.x) - from.x) >= std::abs(double(to.y) - from.y);
                const int fromMajor = horizontal ? from.x : from.y;
                const int toMajor = horizontal ? to.x : to.y;
                const int fromMinor = horizontal ? from.y : from.x;
                const int toMinor = horizontal ? to.y : to.x;
                const int majorLimit = int(horizontal ? width : height);
                const int minorLimit = int(horizontal ? height : width);
                const int first = std::max(0, std::min(fromMajor, toMajor));
                const int last = std::min(majorLimit - 1, std::max(fromMajor, toMajor));
                if (first > last)
                    return;
                const double slope = fromMajor == toMajor ? 0 :
                    (double(toMinor) - fromMinor) / (double(toMajor) - fromMajor);

                // Rasterize two pixels across the major axis, merging neighboring spans.
                markerRows.clear();
                int start = first, low = 0, high = 0;
                auto span = [&](int end) {
                    if (low < high)
                        markerRows.push_back(horizontal ? D3D12_RECT{start, low, end, high} :
                            D3D12_RECT{low, start, high, end});
                };
                for (int major = first; major <= last; ++major) {
                    const double minor = fromMinor + (double(major) - fromMajor) * slope;
                    int nextLow = 0, nextHigh = 0;
                    if (minor > -2 && minor < minorLimit) {
                        const int pixel = int(std::round(minor));
                        nextLow = std::max(0, pixel);
                        nextHigh = std::min(minorLimit, pixel + 2);
                    }
                    if (nextLow != low || nextHigh != high) {
                        span(major);
                        start = major;
                        low = nextLow;
                        high = nextHigh;
                    }
                }
                span(last + 1);
                paint(ink);
            };
            std::array<const Marker*, 3> axisPoints{};
            const Marker* sculptNormal = nullptr;
            for (UINT i = 0; i < markerCount; ++i) {
                const auto& point = markers[i];
                if (point.style == 3300) {
                    sculptNormal = &point;
                    continue;
                }
                if (point.style == 3310) {
                    if (sculptNormal)
                        line(*sculptNormal, point, axes[0]);
                    sculptNormal = nullptr;
                    continue;
                }
                if (point.style >= 3100 && point.style <= 3102) {
                    axisPoints[point.style - 3100] = &point;
                    continue;
                }
                if (point.style >= 3110 && point.style <= 3112) {
                    const int axis = point.style - 3110;
                    if (axisPoints[axis]) {
                        line(*axisPoints[axis], point, axes[axis]);
                        axisPoints[axis] = &point;
                    }
                    continue;
                }
                if (point.x < 0 || point.y < 0 || point.x >= int(width) || point.y >= int(height))
                    continue;
                if ((point.style >= 3403 && point.style <= 3424) || (point.style >= 3503 && point.style <= 3524)) {
                    const int extent = point.style % 100;
                    const D3D12_RECT box{std::max(0, point.x - extent), std::max(0, point.y - extent),
                        std::min(int(width), point.x + extent + 1), std::min(int(height), point.y + extent + 1)};
                    commands_->ClearRenderTargetView(rtv, point.style >= 3500 ? colors[3] : highlight, 1, &box);
                    continue;
                }
                if (point.style >= 3200 && point.style <= 3202) {
                    circle(point, 5, 6, axes[point.style - 3200]);
                    continue;
                }
                if (point.style > 1000 && point.style <= 1512) {
                    circle(point, point.style - 1000, 1, highlight);
                    continue;
                }
                if (point.style >= 306 && point.style <= 349) {
                    const int radius = (point.style - 300) / 2;
                    const float* ink = point.style % 2 ? highlight : neutral;
                    const int dot = std::max(1, radius / 6);
                    circle(point, radius, std::max(1, radius / 4), ink);
                    circle(point, dot, dot + 1, ink);
                    continue;
                }
                if (point.style >= 2003 && point.style <= 2324) {
                    const int radius = point.style % 100;
                    if (radius >= 3 && radius <= 24) {
                        const int type = point.style / 100;
                        const int thickness = type == 20 || type == 23 ? radius + 1 : std::max(1, radius / 6);
                        const float* ink = type == 20 ? highlight : type == 22 ? empty : neutral;
                        circle(point, radius, thickness, ink);
                    }
                    continue;
                }
                if (point.style >= 2403 && point.style <= 2624) {
                    const int radius = point.style % 100;
                    const int type = point.style / 100;
                    if (radius >= 3 && radius <= 24)
                        circle(point, radius, type == 26 ? radius + 1 : 1,
                            type == 24 ? axes[0] : type == 25 ? highlight : sculptHover);
                    continue;
                }
                if (point.style < 0 || point.style > 3)
                    continue;
                auto box = [&](int x, int y) -> D3D12_RECT {
                    return {std::max(0, point.x - x), std::max(0, point.y - y),
                        std::min(int(width), point.x + x + 1), std::min(int(height), point.y + y + 1)};
                };
                const D3D12_RECT shadow[]{box(7, 2), box(2, 7)};
                const D3D12_RECT cross[]{box(6, 1), box(1, 6)};
                commands_->ClearRenderTargetView(rtv, outline, 2, shadow);
                commands_->ClearRenderTargetView(rtv, colors[point.style], 2, cross);
            }
        }
        D3D12_PLACED_SUBRESOURCE_FOOTPRINT footprint{};
        if (readback)
            RecordReadback(color, footprint);
        barrier = Transition(color,
            readback ? D3D12_RESOURCE_STATE_COPY_SOURCE : D3D12_RESOURCE_STATE_RENDER_TARGET,
            D3D12_RESOURCE_STATE_PRESENT);
        commands_->ResourceBarrier(1, &barrier);
        Submit();
        UINT pixels = readback ? CountForeground(footprint, readback == 2) : 0;
        Require(swap_->Present(0, 0), "Present DX12 viewport");
        WaitForQueue();
        if (shadows && shadowRefresh) {
            shadowMapsCurrent_ = true;
            shadowLighting_ = lighting;
            shadowYaw_ = yawDegrees;
        }
        lastShadowCasterCount_ = shadows ? shadowCasterCount_ : 0;
        lastSceneWidth_ = sceneWidth;
        lastSceneHeight_ = sceneHeight;
        return pixels;
    }

private:
    ComPtr<IDXGIFactory6> factory_;
    ComPtr<IDXGIAdapter1> adapter_;
    ComPtr<ID3D12Device> device_;
    ComPtr<ID3D12CommandQueue> queue_;
    ComPtr<ID3D12CommandAllocator> allocator_;
    ComPtr<ID3D12GraphicsCommandList> commands_;
    ComPtr<ID3D12Fence> fence_;
    std::unique_ptr<void, EventCloser> event_;
    ComPtr<IDXGISwapChain3> swap_;
    ComPtr<ID3D12DescriptorHeap> rtv_, dsv_, textureHeap_, sceneScaleHeap_;
    ComPtr<ID3D12RootSignature> sceneScaleRoot_;
    ComPtr<ID3D12PipelineState> sceneScalePipeline_;
    ComPtr<ID3D12Resource> scaledSceneColor_, scaledSceneDepth_;
    UINT sceneScalePercent_ = 100, lastSceneWidth_ = 0, lastSceneHeight_ = 0;
    ComPtr<ID3D12RootSignature> root_;
    ComPtr<ID3D12PipelineState> pipeline_, wirePipeline_, lashPipeline_, surfacePipeline_, surfaceLashPipeline_;
    ComPtr<ID3D12PipelineState> importMatcapPipeline_, importMatcapMsaaPipeline_;
    ComPtr<ID3D12PipelineState> importGuidePipeline_, importGuideMsaaPipeline_;
    ComPtr<ID3D12Resource> importGuideUvs_;
    std::array<MaterialMap, MaterialMapCount> importGuideMaps_;
    bool importGuideEnabled_ = false;
    ComPtr<ID3D12PipelineState> lashCardPipeline_, lashCardMsaaPipeline_;
    ComPtr<ID3D12PipelineState> browCardPipeline_, browCardMsaaPipeline_;
    ComPtr<ID3D12PipelineState> guidePipeline_, bonePipeline_;
    ComPtr<ID3D12PipelineState> creatorShadowPipeline_;
    ComPtr<ID3D12Resource> creatorShadowDepth_;
    CreatorShadowConstants shadowConstants_{};
    Lighting shadowLighting_ = Lighting::Studio;
    float shadowYaw_ = 0;
    UINT shadowLayerCount_ = 0, shadowCasterCount_ = 0, lastShadowCasterCount_ = 0;
    bool dynamicShadows_ = false, shadowMapsCurrent_ = false;
    ComPtr<ID3D12Resource> guideBuffer_, boneBuffer_;
    ComPtr<ID3D12Resource> creatorRectSources_, pendingRectSources_, pendingRectSourceUpload_;
    ComPtr<ID3D12Resource> creatorLashCoverage_, pendingLashCoverage_, pendingLashCoverageUpload_;
    UINT creatorLashCoverageSlices_ = 0;
    std::array<ComPtr<ID3D12Resource>, CreatorRectLtcCount> creatorRectLtc_, pendingRectLtc_;
    ComPtr<ID3D12Resource> pendingRectLtcUpload_;
    std::array<ComPtr<ID3D12Resource>, BufferCount> colors_;
    ComPtr<ID3D12Resource> depth_, pendingUpload_, readback_, lashColor_, lashDepth_, expressionConstants_;
    Mesh mesh_, pendingMesh_, importSource_;
    std::array<MaterialMap, MaterialMapCount> materialMaps_, pendingMaterialMaps_;
    std::array<MaterialMap, MaterialMapCount> nativeOutfitMaps_;
    std::array<ComPtr<ID3D12Resource>, MaterialMapCount> pendingTextureUploads_;
    UINT width_ = 0, height_ = 0, rtvStep_ = 0, dsvStep_ = 0, boneSegmentCount_ = 0;
    UINT64 fenceValue_ = 0;
    std::uint64_t lastFrameHash_ = 0;
    bool customBackground_ = false;
    std::array<float, 4> backgroundColor_{};
    std::vector<std::uint32_t> lastPixels_;
    bool warp_ = false;
    bool submitted_ = false;

    static bool ImportOffsetClips(const Mesh& mesh, float depthOffset, const float* matrix) {
        if (!depthOffset || !mesh.hasBounds)
            return false;
        DirectX::XMFLOAT4X4 transform;
        std::memcpy(&transform, matrix, sizeof(transform));
        const auto projection = DirectX::XMLoadFloat4x4(&transform);
        // The axial displacement conservatively bounds any view-ray displacement in a perspective camera.
        const auto forward = DirectX::XMVector3Normalize(DirectX::XMVectorSet(matrix[3], matrix[7], matrix[11], 0));
        for (UINT corner = 0; corner < 8; ++corner) {
            const auto position = DirectX::XMVectorSet(corner & 1 ? mesh.maximum.x : mesh.minimum.x,
                corner & 2 ? mesh.maximum.y : mesh.minimum.y, corner & 4 ? mesh.maximum.z : mesh.minimum.z, 1);
            const auto shifted = DirectX::XMVectorMultiplyAdd(forward, DirectX::XMVectorReplicate(depthOffset), position);
            DirectX::XMFLOAT4 clip;
            DirectX::XMStoreFloat4(&clip, DirectX::XMVector4Transform(shifted, projection));
            if (depthOffset < 0 ? clip.w <= 0 || clip.z < 0 : clip.z > clip.w)
                return true;
        }
        return false;
    }

    void DrawImportLayer(const Mesh& mesh, const ImportLayer& layer, const float* eye, float depthOffset,
        const float* matrix, Appearance appearance, Lighting lighting, float yawDegrees, bool msaa,
        const DrawRange* ranges = nullptr, UINT rangeCount = 0) {
        if (!mesh.indices || (layer.mode == 2 && layer.opacity == 0))
            return;
        const D3D12_VERTEX_BUFFER_VIEW vertices{mesh.vertices->GetGPUVirtualAddress(), mesh.vertexBytes, VertexStride};
        const D3D12_INDEX_BUFFER_VIEW indices{mesh.indices->GetGPUVirtualAddress(), mesh.indexBytes, DXGI_FORMAT_R32_UINT};
        commands_->SetGraphicsRootSignature(root_.Get());
        commands_->SetGraphicsRoot32BitConstants(0, 16, matrix, 0);
        commands_->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        commands_->IASetVertexBuffers(0, 1, &vertices);
        commands_->IASetIndexBuffer(&indices);
        if (layer.mode == 2) {
            auto* guidePipeline = msaa ? importGuideMsaaPipeline_.Get() : importGuidePipeline_.Get();
            const bool useGuide = ranges && importGuideEnabled_ && guidePipeline;
            const UINT guideMask = (importGuideMaps_[0].texture ? 1u : 0u) | (importGuideMaps_[3].texture ? 2u : 0u);
            const float style[] = {eye[0], eye[1], eye[2], depthOffset, layer.tint[0], layer.tint[1], layer.tint[2],
                layer.opacity, ImportOffsetClips(mesh, depthOffset, matrix) ? 1.f : 0.f, float(guideMask)};
            commands_->SetGraphicsRoot32BitConstants(6, UINT(std::size(style)), style, 0);
            if (useGuide) {
                const D3D12_VERTEX_BUFFER_VIEW guide{importGuideUvs_->GetGPUVirtualAddress(),
                    UINT(importGuideUvs_->GetDesc().Width), 3 * sizeof(float)};
                commands_->IASetVertexBuffers(1, 1, &guide);
                ID3D12DescriptorHeap* heaps[] = {textureHeap_.Get()};
                commands_->SetDescriptorHeaps(UINT(std::size(heaps)), heaps);
                commands_->SetGraphicsRootDescriptorTable(3, textureHeap_->GetGPUDescriptorHandleForHeapStart());
            }
            commands_->SetPipelineState(useGuide ? guidePipeline : msaa ? importMatcapMsaaPipeline_.Get() : importMatcapPipeline_.Get());
        } else {
            const float look[] = {-matrix[3], -matrix[7], -matrix[11], -1};
            const float radians = yawDegrees * (3.14159265f / 180.0f);
            const float rotation[] = {std::sin(radians), std::cos(radians)};
            commands_->SetGraphicsRoot32BitConstants(1, UINT(std::size(look)), look, 0);
            commands_->SetGraphicsRoot32BitConstant(1, static_cast<UINT>(appearance), 4);
            commands_->SetGraphicsRoot32BitConstant(1, static_cast<UINT>(lighting), 5);
            commands_->SetGraphicsRoot32BitConstants(1, 2, rotation, 6);
            commands_->SetGraphicsRoot32BitConstant(1, creatorRectSources_ ? 1 : 0, 8);
            commands_->SetGraphicsRoot32BitConstant(1, creatorRectLtc_[0] ? 1 : 0, 9);
            commands_->SetGraphicsRootConstantBufferView(5, expressionConstants_->GetGPUVirtualAddress() + ExpressionConstantBytes);
            ID3D12DescriptorHeap* heaps[] = {textureHeap_.Get()};
            commands_->SetDescriptorHeaps(UINT(std::size(heaps)), heaps);
            commands_->SetGraphicsRootDescriptorTable(3, textureHeap_->GetGPUDescriptorHandleForHeapStart());
            commands_->SetPipelineState(msaa ? lashPipeline_.Get() : pipeline_.Get());
        }
        if (ranges) {
            for (UINT i = 0; i < rangeCount; ++i)
                commands_->DrawIndexedInstanced(ranges[i].indexCount, 1, ranges[i].firstIndex, 0, 0);
        } else {
            commands_->DrawIndexedInstanced(mesh.indexBytes / sizeof(std::uint32_t), 1, 0, 0, 0);
        }
    }

    void DrawOverlayLines(const D3D12_VERTEX_BUFFER_VIEW& view, ID3D12PipelineState* pipeline, UINT count,
        const float* matrix, D3D12_CPU_DESCRIPTOR_HANDLE rtv) {
        commands_->OMSetRenderTargets(1, &rtv, FALSE, nullptr);
        commands_->SetGraphicsRootSignature(root_.Get());
        commands_->SetGraphicsRoot32BitConstants(0, 16, matrix, 0);
        commands_->SetPipelineState(pipeline);
        commands_->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_LINELIST);
        commands_->IASetVertexBuffers(0, 1, &view);
        commands_->DrawInstanced(count * 2, 1, 0, 0);
    }

    void UploadGuides(const GuideSegment* guides, UINT count) {
        auto finite = [](const auto& point) {
            return std::all_of(point.begin(), point.end(), [](float value) { return std::isfinite(value); });
        };
        if (!guides || count > GuideSegmentLimit ||
            !std::all_of(guides, guides + count, [&](const auto& segment) {
                return finite(segment.first) && finite(segment.last);
            }))
            throw std::runtime_error("Invalid viewport measurement guide segments");
        if (!guideBuffer_) {
            constexpr UINT bytes = GuideSegmentLimit * sizeof(GuideSegment);
            CheckBudget(bytes);
            guideBuffer_ = Buffer(bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        }
        D3D12_RANGE noRead{};
        void* mapped = nullptr;
        Require(guideBuffer_->Map(0, &noRead, &mapped), "Map viewport measurement guides");
        const D3D12_RANGE written{0, count * sizeof(GuideSegment)};
        std::memcpy(mapped, guides, written.End);
        guideBuffer_->Unmap(0, &written);
    }

    void EnsureQueueIdle() const {
        if (submitted_)
            throw std::runtime_error("DX12 queue did not finish its previous submission");
    }

    UINT64 AvailableBudget() {
        ComPtr<IDXGIAdapter3> adapter;
        DXGI_QUERY_VIDEO_MEMORY_INFO memory{};
        if (FAILED(adapter_.As(&adapter)) ||
            FAILED(adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &memory)) ||
            !memory.Budget)
            return UINT64_MAX;
        return memory.Budget > memory.CurrentUsage ? memory.Budget - memory.CurrentUsage : 0;
    }

    void CheckBudget(UINT64 bytes) {
        UINT64 available = AvailableBudget();
        if (bytes > available)
            throw std::runtime_error("DX12 memory budget exceeded. Need " + std::to_string((bytes + MiB - 1) / MiB)
                + " MiB; available " + std::to_string(available / MiB) + " MiB.");
    }

    ComPtr<ID3D12Resource> Buffer(UINT64 bytes, D3D12_HEAP_TYPE type, D3D12_RESOURCE_STATES state) {
        D3D12_HEAP_PROPERTIES heap{};
        heap.Type = type;
        D3D12_RESOURCE_DESC desc{};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        desc.Width = bytes;
        desc.Height = desc.DepthOrArraySize = desc.MipLevels = 1;
        desc.SampleDesc.Count = 1;
        desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        ComPtr<ID3D12Resource> resource;
        Require(device_->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, state, nullptr,
            IID_PPV_ARGS(&resource)), "Allocate GPU buffer");
        return resource;
    }

    void CreateHeap(D3D12_DESCRIPTOR_HEAP_TYPE type, UINT count, ComPtr<ID3D12DescriptorHeap>& heap,
        D3D12_DESCRIPTOR_HEAP_FLAGS flags = D3D12_DESCRIPTOR_HEAP_FLAG_NONE) {
        D3D12_DESCRIPTOR_HEAP_DESC desc{};
        desc.Type = type;
        desc.NumDescriptors = count;
        desc.Flags = flags;
        Require(device_->CreateDescriptorHeap(&desc, IID_PPV_ARGS(&heap)), "Create descriptor heap");
    }

    void UpdateMaterialDescriptors() {
        auto handle = textureHeap_->GetCPUDescriptorHandleForHeapStart();
        const UINT step = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        for (UINT slot = 0; slot < MaterialMapCount; ++slot) {
            auto* resource = materialMaps_[slot].texture.Get();
            D3D12_SHADER_RESOURCE_VIEW_DESC view{};
            view.Format = MaterialMapFormat(slot);
            view.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
            view.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
            view.Texture2D.MipLevels = resource ? resource->GetDesc().MipLevels : 1;
            device_->CreateShaderResourceView(resource, &view, handle);
            handle.ptr += step;
        }
    }

    void UpdateNativeOutfitDescriptors() {
        auto handle = textureHeap_->GetCPUDescriptorHandleForHeapStart();
        const UINT step = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        handle.ptr += SIZE_T(NativeOutfitDescriptor) * step;
        for (UINT slot = 0; slot <= NativeOutfitMapCount; ++slot) {
            auto* texture = slot < NativeOutfitMapCount ? nativeOutfitMaps_[slot].texture.Get() : nullptr;
            D3D12_SHADER_RESOURCE_VIEW_DESC view{};
            view.Format = texture ? texture->GetDesc().Format : DXGI_FORMAT_R8G8B8A8_UNORM;
            view.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
            view.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
            view.Texture2D.MipLevels = texture ? texture->GetDesc().MipLevels : 1;
            device_->CreateShaderResourceView(texture, &view, handle);
            handle.ptr += step;
        }
    }

    void UpdateCreatorRectSourceDescriptor() {
        auto handle = textureHeap_->GetCPUDescriptorHandleForHeapStart();
        handle.ptr += SIZE_T(MaterialMapCount) *
            device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        D3D12_SHADER_RESOURCE_VIEW_DESC view{};
        view.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
        view.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2DARRAY;
        view.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        view.Texture2DArray.ArraySize = CreatorRectSourceSlices;
        view.Texture2DArray.MipLevels = CreatorRectSourceMips;
        device_->CreateShaderResourceView(creatorRectSources_.Get(), &view, handle);
    }

    void UpdateCreatorShadowDescriptor() {
        auto handle = textureHeap_->GetCPUDescriptorHandleForHeapStart();
        handle.ptr += SIZE_T(CreatorShadowDescriptor) *
            device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        D3D12_SHADER_RESOURCE_VIEW_DESC view{};
        view.Format = DXGI_FORMAT_R32_FLOAT;
        view.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2DARRAY;
        view.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        view.Texture2DArray.ArraySize = creatorShadowDepth_ ? creatorShadowDepth_->GetDesc().DepthOrArraySize : 1;
        view.Texture2DArray.MipLevels = 1;
        device_->CreateShaderResourceView(creatorShadowDepth_.Get(), &view, handle);
    }

    void UpdateCreatorLashCoverageDescriptor() {
        auto handle = textureHeap_->GetCPUDescriptorHandleForHeapStart();
        handle.ptr += SIZE_T(CreatorLashCoverageDescriptor) *
            device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        D3D12_SHADER_RESOURCE_VIEW_DESC view{};
        view.Format = DXGI_FORMAT_R8_UNORM;
        view.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2DARRAY;
        view.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        view.Texture2DArray.ArraySize = std::max(1u, creatorLashCoverageSlices_);
        view.Texture2DArray.MipLevels = CreatorLashCoverageMips;
        device_->CreateShaderResourceView(creatorLashCoverage_.Get(), &view, handle);
    }

    void UpdateImportGuideDescriptors() {
        auto handle = textureHeap_->GetCPUDescriptorHandleForHeapStart();
        const UINT step = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        handle.ptr += SIZE_T(ImportGuideDescriptor) * step;
        for (UINT slot : {0u, 3u}) {
            auto* texture = importGuideMaps_[slot].texture.Get();
            D3D12_SHADER_RESOURCE_VIEW_DESC view{};
            view.Format = MaterialMapFormat(slot);
            view.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
            view.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
            view.Texture2D.MipLevels = texture ? texture->GetDesc().MipLevels : 1;
            device_->CreateShaderResourceView(texture, &view, handle);
            handle.ptr += step;
        }
    }

    bool TryCreatorShadowTarget(UINT edge, UINT slices) {
        if (creatorShadowDepth_) {
            const auto existing = creatorShadowDepth_->GetDesc();
            if (existing.Width == edge && existing.DepthOrArraySize == slices)
                return true;
        }
        D3D12_RESOURCE_DESC desc{};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        desc.Width = desc.Height = edge;
        desc.DepthOrArraySize = static_cast<UINT16>(slices);
        desc.MipLevels = 1;
        desc.Format = DXGI_FORMAT_R32_TYPELESS;
        desc.SampleDesc.Count = 1;
        desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL;
        if (device_->GetResourceAllocationInfo(0, 1, &desc).SizeInBytes > AvailableBudget())
            return false;
        D3D12_HEAP_PROPERTIES heap{};
        heap.Type = D3D12_HEAP_TYPE_DEFAULT;
        D3D12_CLEAR_VALUE clear{};
        clear.Format = DepthFormat;
        clear.DepthStencil.Depth = 1;
        ComPtr<ID3D12Resource> next;
        const HRESULT created = device_->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc,
            D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE, &clear, IID_PPV_ARGS(&next));
        if (FAILED(created)) {
            Require(device_->GetDeviceRemovedReason(), "Allocate creator shadow depth");
            return false;
        }
        for (UINT slice = 0; slice < slices; ++slice) {
            D3D12_DEPTH_STENCIL_VIEW_DESC dsv{};
            dsv.Format = DepthFormat;
            dsv.ViewDimension = D3D12_DSV_DIMENSION_TEXTURE2DARRAY;
            dsv.Texture2DArray.FirstArraySlice = slice;
            dsv.Texture2DArray.ArraySize = 1;
            device_->CreateDepthStencilView(next.Get(), &dsv, Dsv(CreatorShadowDsvStart + slice));
        }
        creatorShadowDepth_ = std::move(next);
        UpdateCreatorShadowDescriptor();
        return true;
    }

    bool PrepareCreatorShadows(Lighting lighting, float yawDegrees) {
        using namespace DirectX;
        shadowMapsCurrent_ = false;
        const auto range = CreatorShadowRanges[static_cast<UINT>(lighting) - static_cast<UINT>(Lighting::CreatorStudio)];
        const float radians = yawDegrees * (3.14159265f / 180.0f);
        const float sine = std::sin(radians), cosine = std::cos(radians);
        const auto rotate = [=](const XMFLOAT3& vector) {
            return XMVectorSet(vector.x * cosine + vector.z * sine, vector.y, vector.z * cosine - vector.x * sine, 0);
        };
        const auto minimum = XMLoadFloat3(&mesh_.minimum), maximum = XMLoadFloat3(&mesh_.maximum);
        const auto center = (minimum + maximum) * .5f, half = (maximum - minimum) * .5f;
        constexpr XMFLOAT3 faceDirection[]{{1,0,0},{-1,0,0},{0,1,0},{0,-1,0},{0,0,1},{0,0,-1}};
        constexpr XMFLOAT3 faceUp[]{{0,1,0},{0,1,0},{0,0,-1},{0,0,1},{0,1,0},{0,1,0}};
        CreatorShadowConstants next{};
        UINT slices = 0, casters = 0;
        for (UINT index = range.first; index < range.end; ++index) {
            const auto& light = CreatorShadowLights[index];
            if (light.kind == ShadowKind::None)
                continue;
            const bool cube = light.kind == ShadowKind::Cube;
            if (slices + (cube ? 6u : 1u) > CreatorShadowMaxSlices || index - range.first >= next.slots.size())
                return false;
            next.slots[index - range.first] = (slices + 1) | (cube ? CreatorShadowCubeFlag : 0);
            const auto position = rotate(light.position);
            float nearDepth = CreatorShadowMinDepth, farDepth = light.radius;
            if (cube) {
                if (mesh_.hasBounds) {
                    const auto outside = XMVectorMax(XMVectorAbs(center - position) - half, XMVectorZero());
                    const float closest = std::max({XMVectorGetX(outside), XMVectorGetY(outside), XMVectorGetZ(outside)});
                    nearDepth = std::clamp(closest - .05f, nearDepth, farDepth * .95f);
                }
                for (UINT face = 0; face < 6; ++face)
                    XMStoreFloat4x4(&next.matrices[slices++],
                        XMMatrixLookToRH(position, XMLoadFloat3(&faceDirection[face]), XMLoadFloat3(&faceUp[face])) *
                        XMMatrixPerspectiveFovRH(XM_PIDIV2, 1, nearDepth, farDepth));
            } else {
                const auto direction = XMVector3Normalize(rotate(light.direction));
                if (mesh_.hasBounds) {
                    const float middle = XMVectorGetX(XMVector3Dot(center - position, direction));
                    const float extent = XMVectorGetX(XMVector3Dot(half, XMVectorAbs(direction)));
                    // Fit depth around submitted geometry while keeping the authored cone and attenuation limit.
                    const float first = std::max(nearDepth, middle - extent - .05f);
                    const float last = std::min(farDepth, middle + extent + .05f);
                    if (last > first + .001f) {
                        nearDepth = first;
                        farDepth = last;
                    }
                }
                XMStoreFloat4x4(&next.matrices[slices++],
                    XMMatrixLookToRH(position, direction, rotate(light.up)) *
                    XMMatrixPerspectiveFovRH(2 * light.outerHalfAngle, 1, nearDepth, farDepth));
            }
            ++casters;
        }
        next.edge = slices > 4 ? 512 : 1024;
        if (!slices || !TryCreatorShadowTarget(next.edge, slices))
            return false;
        void* mapped = nullptr;
        D3D12_RANGE noRead{};
        Require(expressionConstants_->Map(0, &noRead, &mapped), "Map creator shadow constants");
        constexpr UINT offset = ExpressionConstantBytes + CreatorShadowConstantBytes;
        std::memcpy(static_cast<std::byte*>(mapped) + offset, &next, sizeof(next));
        const D3D12_RANGE written{offset, offset + sizeof(next)};
        expressionConstants_->Unmap(0, &written);
        shadowConstants_ = next;
        shadowLayerCount_ = slices;
        shadowCasterCount_ = casters;
        return true;
    }

    void DrawCreatorShadows() {
        auto barrier = Transition(creatorShadowDepth_.Get(), D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE,
            D3D12_RESOURCE_STATE_DEPTH_WRITE);
        commands_->ResourceBarrier(1, &barrier);
        const D3D12_VIEWPORT viewport{0, 0, float(shadowConstants_.edge), float(shadowConstants_.edge), 0, 1};
        const D3D12_RECT rect{0, 0, LONG(shadowConstants_.edge), LONG(shadowConstants_.edge)};
        commands_->RSSetViewports(1, &viewport);
        commands_->RSSetScissorRects(1, &rect);
        const D3D12_VERTEX_BUFFER_VIEW vertex{mesh_.vertices->GetGPUVirtualAddress(), mesh_.vertexBytes, VertexStride};
        const D3D12_INDEX_BUFFER_VIEW index{mesh_.indices->GetGPUVirtualAddress(), mesh_.indexBytes, DXGI_FORMAT_R32_UINT};
        const UINT indices = mesh_.lashRoughness >= 0 ? mesh_.lashFirstIndex : mesh_.indexBytes / sizeof(std::uint32_t);
        commands_->SetGraphicsRootSignature(root_.Get());
        commands_->SetPipelineState(creatorShadowPipeline_.Get());
        commands_->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        commands_->IASetVertexBuffers(0, 1, &vertex);
        commands_->IASetIndexBuffer(&index);
        for (UINT slice = 0; slice < shadowLayerCount_; ++slice) {
            auto dsv = Dsv(CreatorShadowDsvStart + slice);
            commands_->OMSetRenderTargets(0, nullptr, FALSE, &dsv);
            commands_->ClearDepthStencilView(dsv, D3D12_CLEAR_FLAG_DEPTH, 1, 0, 0, nullptr);
            commands_->SetGraphicsRoot32BitConstants(0, 16, &shadowConstants_.matrices[slice], 0);
            if (!mesh_.hasBrowCards)
                commands_->DrawIndexedInstanced(indices, 1, 0, 0, 0);
            else
                for (const auto& part : mesh_.surfaces)
                    if (!part.browCard)
                        commands_->DrawIndexedInstanced(part.draw.indexCount, 1, part.draw.firstIndex, 0, 0);
        }
        std::swap(barrier.Transition.StateBefore, barrier.Transition.StateAfter);
        commands_->ResourceBarrier(1, &barrier);
    }

    void UpdateCreatorRectLtcDescriptors() {
        auto handle = textureHeap_->GetCPUDescriptorHandleForHeapStart();
        const UINT step = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        handle.ptr += SIZE_T(MaterialMapCount + 1) * step;
        for (UINT index = 0; index < creatorRectLtc_.size(); ++index) {
            D3D12_SHADER_RESOURCE_VIEW_DESC view{};
            view.Format = CreatorRectLtcFormats[index];
            view.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
            view.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
            view.Texture2D.MipLevels = 1;
            device_->CreateShaderResourceView(creatorRectLtc_[index].Get(), &view, handle);
            handle.ptr += step;
        }
    }

    std::array<MaterialMap, MaterialMapCount> StageMaterialMaps(const MaterialMapUpload* maps, UINT count,
        const std::array<MaterialMap, MaterialMapCount>* bank = nullptr, bool nativeOutfit = false) {
        if (!maps || !count || count > MaterialMapCount)
            throw std::runtime_error("Invalid number of changed material textures");
        struct PendingCopy {
            D3D12_RESOURCE_DESC desc{};
            std::array<D3D12_PLACED_SUBRESOURCE_FOOTPRINT, MaterialMapMaxLevels> footprints{};
            UINT64 stagingBytes = 0;
        };
        auto next = bank ? *bank : materialMaps_;
        std::array<PendingCopy, MaterialMapCount> copies{};
        std::array<bool, MaterialMapCount> seen{};
        UINT64 budget = 0;
        for (UINT i = 0; i < count; ++i) {
            const auto& input = maps[i];
            if (input.slot >= MaterialMapCount || seen[input.slot])
                throw std::runtime_error("Invalid or repeated material texture slot");
            seen[input.slot] = true;
            next[input.slot] = {};
            if (!input.pixels && !input.width && !input.height && !input.bytes)
                continue;
            if (!input.pixels || !input.width || !input.height || input.width > MaterialMapMaxEdge ||
                input.height > MaterialMapMaxEdge || input.bytes != UINT64(input.width) * input.height * 4)
                throw std::runtime_error("Material map requires tightly packed RGBA pixels up to 8192 × 8192");
            if (nativeOutfit && input.srgb > 1)
                throw std::runtime_error("Invalid native Outfit texture color space");
            if (!nativeOutfit && IsExpressionMask(input.slot) && (input.width != 2048 || input.height != 2048 ||
                input.bytes != ExpressionMaskBytes))
                throw std::runtime_error("Expression mask requires 2048 × 2048 linear RGBA pixels");
            if (!nativeOutfit && input.slot >= SkinMicroNormalMap &&
                (input.width != LocalSkinPreviewEdge || input.height != LocalSkinPreviewEdge))
                throw std::runtime_error("Local skin preview maps require 1024 × 1024 linear RGBA pixels");
            auto& copy = copies[i];
            copy.desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
            copy.desc.Width = input.width;
            copy.desc.Height = input.height;
            copy.desc.DepthOrArraySize = copy.desc.MipLevels = 1;
            for (UINT edge = std::max(input.width, input.height); edge > 1; edge /= 2)
                ++copy.desc.MipLevels;
            copy.desc.Format = nativeOutfit ? (input.srgb ? DXGI_FORMAT_R8G8B8A8_UNORM_SRGB : DXGI_FORMAT_R8G8B8A8_UNORM)
                : MaterialMapFormat(input.slot);
            copy.desc.SampleDesc.Count = 1;
            const auto allocated = device_->GetResourceAllocationInfo(0, 1, &copy.desc).SizeInBytes;
            if (allocated == UINT64_MAX)
                throw std::runtime_error("DX12 rejected the material texture layout");
            device_->GetCopyableFootprints(&copy.desc, 0, copy.desc.MipLevels, 0,
                copy.footprints.data(), nullptr, nullptr, &copy.stagingBytes);
            if (copy.stagingBytes == UINT64_MAX)
                throw std::runtime_error("DX12 rejected the material upload layout");
            budget += allocated + copy.stagingBytes;
            next[input.slot].bytes = input.bytes;
        }
        UINT64 total = 0;
        for (UINT slot = 0; slot < MaterialMapCount; ++slot)
            if (nativeOutfit || (!IsExpressionMask(slot) && slot < SkinMicroNormalMap))
                total += next[slot].bytes;
        if (total > (nativeOutfit ? NativeOutfitMapLimit : MaterialMapLimit))
            throw std::runtime_error(nativeOutfit ? "Native Outfit maps exceed 64 MiB of decoded RGBA pixels" :
                "Face and body material maps exceed 384 MiB of decoded RGBA pixels");
        if (!budget)
            return next;
        CheckBudget(budget);

        D3D12_HEAP_PROPERTIES heap{};
        heap.Type = D3D12_HEAP_TYPE_DEFAULT;
        std::array<ComPtr<ID3D12Resource>, MaterialMapCount> staging;
        for (UINT i = 0; i < count; ++i) {
            const auto& copy = copies[i];
            if (!copy.stagingBytes)
                continue;
            const auto& input = maps[i];
            Require(device_->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &copy.desc,
                D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&next[input.slot].texture)),
                "Allocate DX12 material map");
            staging[i] = Buffer(copy.stagingBytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
            // Reserve cached CPU memory before mapping the write-combined upload heap.
            std::array<std::vector<std::uint8_t>, 2> levels;
            for (UINT level = 1; level < std::min<UINT>(3, copy.desc.MipLevels); ++level) {
                const auto& mip = copy.footprints[level].Footprint;
                levels[level - 1].resize(UINT64(mip.Width) * mip.Height * 4);
            }
            D3D12_RANGE noRead{};
            void* data = nullptr;
            Require(staging[i]->Map(0, &noRead, &data), "Map material texture upload");
            auto* pixels = static_cast<std::uint8_t*>(data);
            const auto* source = input.pixels;
            for (UINT level = 0; level < copy.desc.MipLevels; ++level) {
                const auto& placed = copy.footprints[level];
                const auto& mip = placed.Footprint;
                if (level) {
                    const auto& previous = copy.footprints[level - 1].Footprint;
                    auto* target = levels[(level - 1) % 2].data();
                    DownsampleMaterial(source, previous.Width, previous.Height, target, mip.Width, mip.Height,
                        copy.desc.Format == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB);
                    source = target;
                }
                const UINT rowBytes = mip.Width * 4;
                for (UINT row = 0; row < mip.Height; ++row)
                    std::memcpy(pixels + placed.Offset + UINT64(row) * mip.RowPitch,
                        source + UINT64(row) * rowBytes, rowBytes);
            }
            staging[i]->Unmap(0, nullptr);
        }

        Begin();
        for (UINT i = 0; i < count; ++i) {
            if (!staging[i])
                continue;
            const auto& copy = copies[i];
            auto* texture = next[maps[i].slot].texture.Get();
            D3D12_TEXTURE_COPY_LOCATION source{}, target{};
            source.pResource = staging[i].Get();
            source.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
            target.pResource = texture;
            target.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
            for (UINT level = 0; level < copy.desc.MipLevels; ++level) {
                source.PlacedFootprint = copy.footprints[level];
                target.SubresourceIndex = level;
                commands_->CopyTextureRegion(&target, 0, 0, 0, &source, nullptr);
            }
            auto barrier = Transition(texture, D3D12_RESOURCE_STATE_COPY_DEST,
                D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE);
            commands_->ResourceBarrier(1, &barrier);
        }
        pendingTextureUploads_ = std::move(staging);
        pendingMaterialMaps_ = next;
        Submit();
        pendingMaterialMaps_ = {};
        pendingTextureUploads_ = {};
        return next;
    }

    D3D12_CPU_DESCRIPTOR_HANDLE Rtv(UINT index) const {
        auto result = rtv_->GetCPUDescriptorHandleForHeapStart();
        result.ptr += SIZE_T(index) * rtvStep_;
        return result;
    }

    D3D12_CPU_DESCRIPTOR_HANDLE Dsv(UINT index) const {
        auto result = dsv_->GetCPUDescriptorHandleForHeapStart();
        result.ptr += SIZE_T(index) * dsvStep_;
        return result;
    }

    void ReleaseLashTargets() {
        lashColor_.Reset();
        lashDepth_.Reset();
    }

    bool EnsureLashTargets(ID3D12Resource* renderDepth) {
        const auto dimensions = renderDepth->GetDesc();
        if (lashColor_) {
            const auto existing = lashColor_->GetDesc();
            if (existing.Width == dimensions.Width && existing.Height == dimensions.Height)
                return true;
            ReleaseLashTargets();
        }
        if (!lashPipeline_)
            return false;
        auto depthDesc = dimensions;
        depthDesc.SampleDesc.Count = 4;
        auto colorDesc = depthDesc;
        colorDesc.Format = ColorFormat;
        colorDesc.Flags = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET;
        UINT64 depthBytes = device_->GetResourceAllocationInfo(0, 1, &depthDesc).SizeInBytes;
        UINT64 colorBytes = device_->GetResourceAllocationInfo(0, 1, &colorDesc).SizeInBytes;
        constexpr UINT64 cap = 128 * MiB;
        if (depthBytes > cap || colorBytes > cap - depthBytes ||
            depthBytes + colorBytes > AvailableBudget())
            return false;

        D3D12_HEAP_PROPERTIES heap{};
        heap.Type = D3D12_HEAP_TYPE_DEFAULT;
        D3D12_CLEAR_VALUE depthClear{};
        depthClear.Format = DepthFormat;
        depthClear.DepthStencil.Depth = 1;
        D3D12_CLEAR_VALUE colorClear{};
        colorClear.Format = ColorFormat;
        std::copy(std::begin(Background), std::end(Background), colorClear.Color);
        ComPtr<ID3D12Resource> nextColor, nextDepth;
        if (FAILED(device_->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &colorDesc,
            D3D12_RESOURCE_STATE_RESOLVE_SOURCE, &colorClear, IID_PPV_ARGS(&nextColor))) ||
            FAILED(device_->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &depthDesc,
                D3D12_RESOURCE_STATE_DEPTH_WRITE, &depthClear, IID_PPV_ARGS(&nextDepth))))
            return false;
        device_->CreateRenderTargetView(nextColor.Get(), nullptr, Rtv(BufferCount));
        device_->CreateDepthStencilView(nextDepth.Get(), nullptr, Dsv(1));
        lashColor_ = std::move(nextColor);
        lashDepth_ = std::move(nextDepth);
        return true;
    }

    bool TrySceneScaleTargets(UINT width, UINT height) {
        if (scaledSceneColor_) {
            const auto existing = scaledSceneColor_->GetDesc();
            if (existing.Width == width && existing.Height == height)
                return true;
        }
        try {
            if (!sceneScalePipeline_) {
                CreateHeap(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, 1, sceneScaleHeap_,
                    D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE);
                CreateSceneUpscalePipeline();
            }
            CreateSceneScaleTargets(width, height);
            return true;
        } catch (const std::runtime_error&) {
            if (FAILED(device_->GetDeviceRemovedReason()))
                throw;
            return false;
        }
    }

    void CreateSceneScaleTargets(UINT width, UINT height) {
        D3D12_RESOURCE_DESC depth{};
        depth.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        depth.Width = width;
        depth.Height = height;
        depth.DepthOrArraySize = depth.MipLevels = 1;
        depth.Format = DepthFormat;
        depth.SampleDesc.Count = 1;
        depth.Flags = D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL;
        auto color = depth;
        color.Format = ColorFormat;
        color.Flags = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET;
        CheckBudget(device_->GetResourceAllocationInfo(0, 1, &depth).SizeInBytes +
            device_->GetResourceAllocationInfo(0, 1, &color).SizeInBytes);
        D3D12_HEAP_PROPERTIES heap{};
        heap.Type = D3D12_HEAP_TYPE_DEFAULT;
        D3D12_CLEAR_VALUE clear{};
        clear.Format = DepthFormat;
        clear.DepthStencil.Depth = 1;
        ComPtr<ID3D12Resource> nextDepth, nextColor;
        Require(device_->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &depth,
            D3D12_RESOURCE_STATE_DEPTH_WRITE, &clear, IID_PPV_ARGS(&nextDepth)), "Allocate scaled depth");
        Require(device_->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &color,
            D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE, nullptr, IID_PPV_ARGS(&nextColor)), "Allocate scaled color");
        device_->CreateRenderTargetView(nextColor.Get(), nullptr, Rtv(BufferCount + 1));
        device_->CreateDepthStencilView(nextDepth.Get(), nullptr, Dsv(2));
        D3D12_SHADER_RESOURCE_VIEW_DESC texture{};
        texture.Format = ColorFormat;
        texture.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
        texture.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        texture.Texture2D.MipLevels = 1;
        device_->CreateShaderResourceView(nextColor.Get(), &texture, sceneScaleHeap_->GetCPUDescriptorHandleForHeapStart());
        scaledSceneColor_ = std::move(nextColor);
        scaledSceneDepth_ = std::move(nextDepth);
    }

    void DrawScaledScene(ID3D12Resource* color, D3D12_CPU_DESCRIPTOR_HANDLE rtv,
        const D3D12_VIEWPORT& viewport, const D3D12_RECT& rect) {
        auto barrier = Transition(color, D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_RENDER_TARGET);
        commands_->ResourceBarrier(1, &barrier);
        commands_->RSSetViewports(1, &viewport);
        commands_->RSSetScissorRects(1, &rect);
        commands_->OMSetRenderTargets(1, &rtv, FALSE, nullptr);
        commands_->SetGraphicsRootSignature(sceneScaleRoot_.Get());
        commands_->SetPipelineState(sceneScalePipeline_.Get());
        ID3D12DescriptorHeap* heap[] = {sceneScaleHeap_.Get()};
        commands_->SetDescriptorHeaps(1, heap);
        commands_->SetGraphicsRootDescriptorTable(0, sceneScaleHeap_->GetGPUDescriptorHandleForHeapStart());
        commands_->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        commands_->DrawInstanced(3, 1, 0, 0);
    }

    void CreateSceneUpscalePipeline() {
        constexpr char code[] = R"(
            Texture2D<float4> sceneColor : register(t0);
            SamplerState sceneSampler : register(s0);
            struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD; };
            Vertex UpscaleVertex(uint vertex : SV_VertexID) {
                Vertex output;
                output.uv = float2((vertex << 1) & 2, vertex & 2);
                output.position = float4(output.uv * float2(2, -2) + float2(-1, 1), 0, 1);
                return output;
            }
            float4 UpscalePixel(Vertex input) : SV_Target {
                return sceneColor.SampleLevel(sceneSampler, input.uv, 0);
            })";
        ComPtr<ID3DBlob> vertex, pixel, errors, signature;
        Require(D3DCompile(code, sizeof(code) - 1, nullptr, nullptr, nullptr, "UpscaleVertex", "vs_5_0",
            D3DCOMPILE_ENABLE_STRICTNESS, 0, &vertex, &errors), "Compile scene upscale vertex shader");
        Require(D3DCompile(code, sizeof(code) - 1, nullptr, nullptr, nullptr, "UpscalePixel", "ps_5_0",
            D3DCOMPILE_ENABLE_STRICTNESS, 0, &pixel, &errors), "Compile scene upscale pixel shader");
        D3D12_DESCRIPTOR_RANGE range{};
        range.RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        range.NumDescriptors = 1;
        D3D12_ROOT_PARAMETER parameter{};
        parameter.ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        parameter.DescriptorTable = {1, &range};
        parameter.ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        D3D12_STATIC_SAMPLER_DESC sampler{};
        sampler.Filter = D3D12_FILTER_MIN_MAG_LINEAR_MIP_POINT;
        sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D12_TEXTURE_ADDRESS_MODE_CLAMP;
        sampler.MaxAnisotropy = 1;
        sampler.ComparisonFunc = D3D12_COMPARISON_FUNC_ALWAYS;
        sampler.MaxLOD = D3D12_FLOAT32_MAX;
        sampler.ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        D3D12_ROOT_SIGNATURE_DESC root{};
        root.NumParameters = root.NumStaticSamplers = 1;
        root.pParameters = &parameter;
        root.pStaticSamplers = &sampler;
        Require(D3D12SerializeRootSignature(&root, D3D_ROOT_SIGNATURE_VERSION_1, &signature, &errors),
            "Serialize scene upscale root signature");
        Require(device_->CreateRootSignature(0, signature->GetBufferPointer(), signature->GetBufferSize(),
            IID_PPV_ARGS(&sceneScaleRoot_)), "Create scene upscale root signature");
        D3D12_GRAPHICS_PIPELINE_STATE_DESC state{};
        state.pRootSignature = sceneScaleRoot_.Get();
        state.VS = {vertex->GetBufferPointer(), vertex->GetBufferSize()};
        state.PS = {pixel->GetBufferPointer(), pixel->GetBufferSize()};
        state.PrimitiveTopologyType = D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE;
        auto& blend = state.BlendState.RenderTarget[0];
        blend.SrcBlend = blend.SrcBlendAlpha = D3D12_BLEND_ONE;
        blend.DestBlend = blend.DestBlendAlpha = D3D12_BLEND_ZERO;
        blend.BlendOp = blend.BlendOpAlpha = D3D12_BLEND_OP_ADD;
        blend.LogicOp = D3D12_LOGIC_OP_NOOP;
        blend.RenderTargetWriteMask = D3D12_COLOR_WRITE_ENABLE_ALL;
        state.SampleMask = UINT_MAX;
        state.RasterizerState.FillMode = D3D12_FILL_MODE_SOLID;
        state.RasterizerState.CullMode = D3D12_CULL_MODE_NONE;
        state.RasterizerState.DepthClipEnable = TRUE;
        state.DepthStencilState.DepthFunc = D3D12_COMPARISON_FUNC_ALWAYS;
        const D3D12_DEPTH_STENCILOP_DESC stencil{D3D12_STENCIL_OP_KEEP, D3D12_STENCIL_OP_KEEP,
            D3D12_STENCIL_OP_KEEP, D3D12_COMPARISON_FUNC_ALWAYS};
        state.DepthStencilState.FrontFace = state.DepthStencilState.BackFace = stencil;
        state.NumRenderTargets = 1;
        state.RTVFormats[0] = ColorFormat;
        state.SampleDesc.Count = 1;
        Require(device_->CreateGraphicsPipelineState(&state, IID_PPV_ARGS(&sceneScalePipeline_)),
            "Create scene upscale pipeline");
    }

    void Resize(UINT width, UINT height) {
        if (width == width_ && height == height_)
            return;
        ReleaseLashTargets();
        scaledSceneColor_.Reset();
        scaledSceneDepth_.Reset();
        D3D12_RESOURCE_DESC desc{};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        desc.Width = width;
        desc.Height = height;
        desc.DepthOrArraySize = desc.MipLevels = 1;
        desc.Format = DepthFormat;
        desc.SampleDesc.Count = 1;
        desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL;
        UINT64 depthBytes = device_->GetResourceAllocationInfo(0, 1, &desc).SizeInBytes;
        auto colorDesc = desc;
        colorDesc.Format = ColorFormat;
        colorDesc.Flags = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET;
        UINT64 colorBytes = device_->GetResourceAllocationInfo(0, 1, &colorDesc).SizeInBytes;
        CheckBudget(depthBytes + BufferCount * colorBytes);
        D3D12_HEAP_PROPERTIES heap{};
        heap.Type = D3D12_HEAP_TYPE_DEFAULT;
        D3D12_CLEAR_VALUE clear{};
        clear.Format = DepthFormat;
        clear.DepthStencil.Depth = 1;
        ComPtr<ID3D12Resource> nextDepth;
        Require(device_->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc,
            D3D12_RESOURCE_STATE_DEPTH_WRITE, &clear, IID_PPV_ARGS(&nextDepth)), "Allocate depth buffer");
        for (auto& color : colors_)
            color.Reset();
        width_ = height_ = 0;
        Require(swap_->ResizeBuffers(BufferCount, width, height, ColorFormat, 0), "Resize swap chain");
        for (UINT i = 0; i < BufferCount; ++i) {
            Require(swap_->GetBuffer(i, IID_PPV_ARGS(&colors_[i])), "Get swap chain buffer");
            device_->CreateRenderTargetView(colors_[i].Get(), nullptr, Rtv(i));
        }
        depth_ = std::move(nextDepth);
        device_->CreateDepthStencilView(depth_.Get(), nullptr, Dsv(0));
        width_ = width;
        height_ = height;
    }

    static ComPtr<ID3DBlob> Shader(const wchar_t* path, const char* entry, const char* target, bool usePrecompiled) {
        ComPtr<ID3DBlob> code, error;
#ifdef HUMANDUCK_EMBED_VIEWPORT_SHADERS
        if (usePrecompiled) {
            for (const auto& shader : CompiledViewportShaders) {
                if (std::strcmp(shader.entry, entry) == 0 && std::strcmp(shader.target, target) == 0 &&
                    SUCCEEDED(D3DCreateBlob(shader.size, &code))) {
                    std::memcpy(code->GetBufferPointer(), shader.data, shader.size);
                    return code;
                }
            }
        }
#else
        (void)usePrecompiled;
#endif
        HRESULT result = D3DCompileFromFile(path, nullptr, nullptr, entry, target,
            D3DCOMPILE_ENABLE_STRICTNESS | D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &error);
        if (FAILED(result) && error)
            throw std::runtime_error(static_cast<const char*>(error->GetBufferPointer()));
        Require(result, "Compile Viewport.hlsl");
        return code;
    }

    void CreatePipeline(const wchar_t* path) {
        const bool usePrecompiled = ShaderSourceMatches(path);
        auto shader = [&](const char* entry, const char* target) {
            return Shader(path, entry, target, usePrecompiled);
        };
        D3D12_ROOT_PARAMETER parameters[8]{};
        parameters[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        parameters[0].Constants.Num32BitValues = 16;
        parameters[0].ShaderVisibility = D3D12_SHADER_VISIBILITY_VERTEX;
        parameters[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        parameters[1].Constants.ShaderRegister = 1;
        parameters[1].Constants.Num32BitValues = 11;
        parameters[1].ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        parameters[2].ParameterType = D3D12_ROOT_PARAMETER_TYPE_CBV;
        parameters[2].Descriptor.ShaderRegister = 2;
        parameters[2].ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        D3D12_DESCRIPTOR_RANGE textures{};
        textures.RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        textures.NumDescriptors = PreviewDescriptorCount;
        parameters[3].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        parameters[3].DescriptorTable = {1, &textures};
        parameters[3].ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        parameters[4].ParameterType = D3D12_ROOT_PARAMETER_TYPE_CBV;
        parameters[4].Descriptor.ShaderRegister = 3;
        parameters[4].ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        parameters[5].ParameterType = D3D12_ROOT_PARAMETER_TYPE_CBV;
        parameters[5].Descriptor.ShaderRegister = 4;
        parameters[5].ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        parameters[6].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        parameters[6].Constants.ShaderRegister = 5;
        parameters[6].Constants.Num32BitValues = 10;
        parameters[6].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        D3D12_DESCRIPTOR_RANGE outfitTexture{};
        outfitTexture.RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        outfitTexture.NumDescriptors = 1;
        outfitTexture.BaseShaderRegister = NativeOutfitDescriptor;
        parameters[7].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        parameters[7].DescriptorTable = {1, &outfitTexture};
        parameters[7].ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        D3D12_STATIC_SAMPLER_DESC sampler{};
        sampler.Filter = D3D12_FILTER_ANISOTROPIC;
        sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D12_TEXTURE_ADDRESS_MODE_CLAMP;
        sampler.MaxAnisotropy = 8;
        sampler.ComparisonFunc = D3D12_COMPARISON_FUNC_ALWAYS;
        sampler.MaxLOD = D3D12_FLOAT32_MAX;
        sampler.ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        D3D12_STATIC_SAMPLER_DESC samplers[] = {sampler, sampler, sampler, sampler};
        samplers[1].ShaderRegister = 1;
        samplers[1].AddressU = samplers[1].AddressV = samplers[1].AddressW = D3D12_TEXTURE_ADDRESS_MODE_WRAP;
        samplers[2].ShaderRegister = 2;
        samplers[2].Filter = D3D12_FILTER_MIN_MAG_MIP_LINEAR;
        samplers[2].MaxAnisotropy = 1;
        samplers[3].ShaderRegister = 3;
        samplers[3].Filter = D3D12_FILTER_COMPARISON_MIN_MAG_MIP_POINT;
        samplers[3].ComparisonFunc = D3D12_COMPARISON_FUNC_LESS_EQUAL;
        samplers[3].MaxAnisotropy = 1;
        D3D12_ROOT_SIGNATURE_DESC signature{};
        signature.NumParameters = UINT(std::size(parameters));
        signature.pParameters = parameters;
        signature.NumStaticSamplers = UINT(std::size(samplers));
        signature.pStaticSamplers = samplers;
        signature.Flags = D3D12_ROOT_SIGNATURE_FLAG_ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT;
        ComPtr<ID3DBlob> serialized;
        Require(D3D12SerializeRootSignature(&signature, D3D_ROOT_SIGNATURE_VERSION_1, &serialized, nullptr),
            "Serialize viewport root signature");
        Require(device_->CreateRootSignature(0, serialized->GetBufferPointer(), serialized->GetBufferSize(),
            IID_PPV_ARGS(&root_)), "Create viewport root signature");
        auto vertex = shader("VertexMain", "vs_5_0");
        auto pixel = shader("PixelMain", "ps_5_0");
        const D3D12_INPUT_ELEMENT_DESC inputs[] = {
            {"POSITION", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 0, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0},
            {"NORMAL", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 12, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0},
            {"COLOR", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 24, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0},
            {"TEXCOORD", 0, DXGI_FORMAT_R32G32_FLOAT, 1, 0, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0},
            {"TEXCOORD", 1, DXGI_FORMAT_R32G32B32_FLOAT, 1, 8, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0}
        };
        D3D12_GRAPHICS_PIPELINE_STATE_DESC state{};
        state.pRootSignature = root_.Get();
        state.VS = {vertex->GetBufferPointer(), vertex->GetBufferSize()};
        state.PS = {pixel->GetBufferPointer(), pixel->GetBufferSize()};
        state.InputLayout = {inputs, 3};
        state.PrimitiveTopologyType = D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE;
        auto& blend = state.BlendState.RenderTarget[0];
        blend.SrcBlend = blend.SrcBlendAlpha = D3D12_BLEND_ONE;
        blend.DestBlend = blend.DestBlendAlpha = D3D12_BLEND_ZERO;
        blend.BlendOp = blend.BlendOpAlpha = D3D12_BLEND_OP_ADD;
        blend.LogicOp = D3D12_LOGIC_OP_NOOP;
        blend.RenderTargetWriteMask = D3D12_COLOR_WRITE_ENABLE_ALL;
        state.SampleMask = UINT_MAX;
        state.RasterizerState.FillMode = D3D12_FILL_MODE_SOLID;
        state.RasterizerState.CullMode = D3D12_CULL_MODE_NONE;
        state.RasterizerState.DepthClipEnable = TRUE;
        state.DepthStencilState.DepthEnable = TRUE;
        state.DepthStencilState.DepthWriteMask = D3D12_DEPTH_WRITE_MASK_ALL;
        state.DepthStencilState.DepthFunc = D3D12_COMPARISON_FUNC_LESS;
        const D3D12_DEPTH_STENCILOP_DESC stencil{D3D12_STENCIL_OP_KEEP, D3D12_STENCIL_OP_KEEP,
            D3D12_STENCIL_OP_KEEP, D3D12_COMPARISON_FUNC_ALWAYS};
        state.DepthStencilState.FrontFace = state.DepthStencilState.BackFace = stencil;
        state.NumRenderTargets = 1;
        state.RTVFormats[0] = ColorFormat;
        state.DSVFormat = DepthFormat;
        state.SampleDesc.Count = 1;
        Require(device_->CreateGraphicsPipelineState(&state, IID_PPV_ARGS(&pipeline_)), "Create preview pipeline");
        try {
            auto importVertex = shader("VertexImportMatcap", "vs_5_0");
            auto importPixel = shader("PixelImportMatcap", "ps_5_0");
            auto importState = state;
            importState.VS = {importVertex->GetBufferPointer(), importVertex->GetBufferSize()};
            importState.PS = {importPixel->GetBufferPointer(), importPixel->GetBufferSize()};
            Require(device_->CreateGraphicsPipelineState(&importState, IID_PPV_ARGS(&importMatcapPipeline_)), "Create import matcap pipeline");
            D3D12_FEATURE_DATA_MULTISAMPLE_QUALITY_LEVELS colorQuality{ColorFormat, 4}, depthQuality{DepthFormat, 4};
            if (SUCCEEDED(device_->CheckFeatureSupport(D3D12_FEATURE_MULTISAMPLE_QUALITY_LEVELS, &colorQuality, sizeof(colorQuality))) &&
                SUCCEEDED(device_->CheckFeatureSupport(D3D12_FEATURE_MULTISAMPLE_QUALITY_LEVELS, &depthQuality, sizeof(depthQuality))) &&
                colorQuality.NumQualityLevels && depthQuality.NumQualityLevels) {
                importState.RasterizerState.MultisampleEnable = TRUE;
                importState.SampleDesc.Count = 4;
                if (FAILED(device_->CreateGraphicsPipelineState(&importState, IID_PPV_ARGS(&importMatcapMsaaPipeline_))))
                    importMatcapMsaaPipeline_.Reset();
            }
        } catch (const std::exception&) {
            importMatcapPipeline_.Reset();
        }
        try {
            auto vertexGuide = shader("VertexImportGuide", "vs_5_0");
            auto pixelGuide = shader("PixelImportGuide", "ps_5_0");
            const D3D12_INPUT_ELEMENT_DESC guideInputs[] = {inputs[0], inputs[1], inputs[2],
                {"TEXCOORD", 0, DXGI_FORMAT_R32G32B32_FLOAT, 1, 0, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0}};
            auto guideState = state;
            guideState.VS = {vertexGuide->GetBufferPointer(), vertexGuide->GetBufferSize()};
            guideState.PS = {pixelGuide->GetBufferPointer(), pixelGuide->GetBufferSize()};
            guideState.InputLayout = {guideInputs, UINT(std::size(guideInputs))};
            Require(device_->CreateGraphicsPipelineState(&guideState, IID_PPV_ARGS(&importGuidePipeline_)), "Create fitted guide pipeline");
            if (importMatcapMsaaPipeline_) {
                guideState.RasterizerState.MultisampleEnable = TRUE;
                guideState.SampleDesc.Count = 4;
                if (FAILED(device_->CreateGraphicsPipelineState(&guideState, IID_PPV_ARGS(&importGuideMsaaPipeline_))))
                    importGuideMsaaPipeline_.Reset();
            }
        } catch (const std::exception&) {
            importGuidePipeline_.Reset();
        }
        auto shadowState = state;
        shadowState.PS = {};
        shadowState.NumRenderTargets = 0;
        shadowState.RTVFormats[0] = DXGI_FORMAT_UNKNOWN;
        shadowState.RasterizerState.SlopeScaledDepthBias = 1.25f;
        Require(device_->CreateGraphicsPipelineState(&shadowState, IID_PPV_ARGS(&creatorShadowPipeline_)),
            "Create creator shadow depth pipeline");
        auto wirePixel = shader("PixelWireMain", "ps_5_0");
        auto wireState = state;
        wireState.PS = {wirePixel->GetBufferPointer(), wirePixel->GetBufferSize()};
        wireState.RasterizerState.FillMode = D3D12_FILL_MODE_WIREFRAME;
        wireState.RasterizerState.DepthBias = -2;
        wireState.RasterizerState.SlopeScaledDepthBias = -0.5f;
        wireState.RasterizerState.DepthBiasClamp = -0.0001f;
        wireState.DepthStencilState.DepthWriteMask = D3D12_DEPTH_WRITE_MASK_ZERO;
        wireState.DepthStencilState.DepthFunc = D3D12_COMPARISON_FUNC_LESS_EQUAL;
        Require(device_->CreateGraphicsPipelineState(&wireState, IID_PPV_ARGS(&wirePipeline_)),
            "Create viewport topology pipeline");
        auto guideVertex = shader("VertexGuideMain", "vs_5_0");
        auto guidePixel = shader("PixelGuideMain", "ps_5_0");
        auto guideState = state;
        guideState.VS = {guideVertex->GetBufferPointer(), guideVertex->GetBufferSize()};
        guideState.PS = {guidePixel->GetBufferPointer(), guidePixel->GetBufferSize()};
        guideState.InputLayout = {inputs, 1};
        guideState.PrimitiveTopologyType = D3D12_PRIMITIVE_TOPOLOGY_TYPE_LINE;
        guideState.DepthStencilState.DepthEnable = FALSE;
        guideState.DepthStencilState.DepthWriteMask = D3D12_DEPTH_WRITE_MASK_ZERO;
        guideState.DSVFormat = DXGI_FORMAT_UNKNOWN;
        Require(device_->CreateGraphicsPipelineState(&guideState, IID_PPV_ARGS(&guidePipeline_)),
            "Create viewport measurement guide pipeline");
        auto boneVertex = shader("VertexBoneMain", "vs_5_0");
        auto bonePixel = shader("PixelBoneMain", "ps_5_0");
        const D3D12_INPUT_ELEMENT_DESC boneInputs[] = {
            inputs[0],
            {"COLOR", 0, DXGI_FORMAT_R8G8B8A8_UNORM, 0, 12, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0}
        };
        auto boneState = guideState;
        boneState.VS = {boneVertex->GetBufferPointer(), boneVertex->GetBufferSize()};
        boneState.PS = {bonePixel->GetBufferPointer(), bonePixel->GetBufferSize()};
        boneState.InputLayout = {boneInputs, UINT(std::size(boneInputs))};
        Require(device_->CreateGraphicsPipelineState(&boneState, IID_PPV_ARGS(&bonePipeline_)),
            "Create viewport bone overlay pipeline");
        auto supportsMsaa = [this](DXGI_FORMAT format) {
            D3D12_FEATURE_DATA_MULTISAMPLE_QUALITY_LEVELS quality{format, 4};
            return SUCCEEDED(device_->CheckFeatureSupport(D3D12_FEATURE_MULTISAMPLE_QUALITY_LEVELS,
                &quality, sizeof(quality))) && quality.NumQualityLevels > 0;
        };
        const bool supportsLashMsaa = supportsMsaa(ColorFormat) && supportsMsaa(DepthFormat);
        if (supportsLashMsaa) {
            state.RasterizerState.MultisampleEnable = TRUE;
            state.SampleDesc.Count = 4;
            if (FAILED(device_->CreateGraphicsPipelineState(&state, IID_PPV_ARGS(&lashPipeline_))))
                lashPipeline_.Reset();
        }
        auto surfaceVertex = shader("VertexSurfaceMain", "vs_5_0");
        auto surfacePixel = shader("PixelSurfaceMain", "ps_5_0");
        state.VS = {surfaceVertex->GetBufferPointer(), surfaceVertex->GetBufferSize()};
        state.PS = {surfacePixel->GetBufferPointer(), surfacePixel->GetBufferSize()};
        state.InputLayout = {inputs, UINT(std::size(inputs))};
        state.RasterizerState.MultisampleEnable = FALSE;
        state.SampleDesc.Count = 1;
        Require(device_->CreateGraphicsPipelineState(&state, IID_PPV_ARGS(&surfacePipeline_)),
            "Create surface material pipeline");
        auto cardPixel = shader("PixelLashCardMain", "ps_5_0");
        auto cardState = state;
        cardState.PS = {cardPixel->GetBufferPointer(), cardPixel->GetBufferSize()};
        cardState.RasterizerState.CullMode = D3D12_CULL_MODE_NONE;
        cardState.DepthStencilState.DepthWriteMask = D3D12_DEPTH_WRITE_MASK_ZERO;
        auto& cardBlend = cardState.BlendState.RenderTarget[0];
        cardBlend.BlendEnable = TRUE;
        cardBlend.SrcBlend = D3D12_BLEND_SRC_ALPHA;
        cardBlend.DestBlend = D3D12_BLEND_INV_SRC_ALPHA;
        cardBlend.SrcBlendAlpha = D3D12_BLEND_ONE;
        cardBlend.DestBlendAlpha = D3D12_BLEND_INV_SRC_ALPHA;
        Require(device_->CreateGraphicsPipelineState(&cardState, IID_PPV_ARGS(&lashCardPipeline_)),
            "Create creator eyelash card pipeline");
        auto browCardState = cardState;
        browCardState.PS = state.PS;
        Require(device_->CreateGraphicsPipelineState(&browCardState, IID_PPV_ARGS(&browCardPipeline_)),
            "Create blended eyebrow card pipeline");
        if (supportsLashMsaa && lashPipeline_) {
            state.RasterizerState.MultisampleEnable = TRUE;
            state.SampleDesc.Count = 4;
            if (FAILED(device_->CreateGraphicsPipelineState(&state, IID_PPV_ARGS(&surfaceLashPipeline_))))
                surfaceLashPipeline_.Reset();
            cardState.SampleDesc.Count = 4;
            cardState.RasterizerState.MultisampleEnable = TRUE;
            if (FAILED(device_->CreateGraphicsPipelineState(&cardState, IID_PPV_ARGS(&lashCardMsaaPipeline_))))
                lashCardMsaaPipeline_.Reset();
            browCardState.SampleDesc.Count = 4;
            browCardState.RasterizerState.MultisampleEnable = TRUE;
            if (FAILED(device_->CreateGraphicsPipelineState(&browCardState, IID_PPV_ARGS(&browCardMsaaPipeline_))))
                browCardMsaaPipeline_.Reset();
        }
    }

    void Begin() {
        Require(allocator_->Reset(), "Reset GPU command allocator");
        Require(commands_->Reset(allocator_.Get(), nullptr), "Reset GPU command list");
    }

    void Submit() {
        Require(commands_->Close(), "Close GPU command list");
        ID3D12CommandList* lists[] = {commands_.Get()};
        submitted_ = true;
        queue_->ExecuteCommandLists(1, lists);
        WaitForQueue();
        submitted_ = false;
    }

    void WaitForQueue() {
        Require(queue_->Signal(fence_.Get(), ++fenceValue_), "Signal GPU fence");
        if (fence_->GetCompletedValue() < fenceValue_) {
            Require(fence_->SetEventOnCompletion(fenceValue_, event_.get()), "Wait for GPU fence");
            if (WaitForSingleObject(event_.get(), 15000) != WAIT_OBJECT_0)
                throw std::runtime_error("DX12 GPU timeout");
        }
        Require(device_->GetDeviceRemovedReason(), "DX12 device lost");
    }

    void RecordReadback(ID3D12Resource* color, D3D12_PLACED_SUBRESOURCE_FOOTPRINT& footprint) {
        auto desc = color->GetDesc();
        UINT64 bytes = 0;
        device_->GetCopyableFootprints(&desc, 0, 1, 0, &footprint, nullptr, nullptr, &bytes);
        readback_ = Buffer(bytes, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST);
        auto barrier = Transition(color, D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_COPY_SOURCE);
        commands_->ResourceBarrier(1, &barrier);
        D3D12_TEXTURE_COPY_LOCATION source{}, destination{};
        source.pResource = color;
        source.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
        destination.pResource = readback_.Get();
        destination.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
        destination.PlacedFootprint = footprint;
        commands_->CopyTextureRegion(&destination, 0, 0, 0, &source, nullptr);
    }

    UINT CountForeground(const D3D12_PLACED_SUBRESOURCE_FOOTPRINT& footprint, bool copy) {
        lastPixels_.resize(copy ? SIZE_T(width_) * height_ : 0);
        void* mapped = nullptr;
        Require(readback_->Map(0, nullptr, &mapped), "Map test image");
        auto* first = static_cast<const std::byte*>(mapped) + footprint.Offset;
        std::uint32_t background;
        std::memcpy(&background, first, sizeof(background));
        UINT count = 0;
        std::uint64_t hash = 14695981039346656037ULL;
        for (UINT y = 0; y < height_; ++y) {
            auto* row = first + SIZE_T(y) * footprint.Footprint.RowPitch;
            if (copy)
                std::memcpy(lastPixels_.data() + SIZE_T(y) * width_, row, SIZE_T(width_) * sizeof(std::uint32_t));
            for (UINT x = 0; x < width_; ++x) {
                std::uint32_t pixel;
                std::memcpy(&pixel, row + x * sizeof(pixel), sizeof(pixel));
                hash = (hash ^ pixel) * 1099511628211ULL;
                if (pixel != background)
                    ++count;
            }
        }
        D3D12_RANGE noWrite{};
        readback_->Unmap(0, &noWrite);
        readback_.Reset();
        lastFrameHash_ = hash;
        return count;
    }
};

void Error(char* buffer, UINT capacity, const std::exception& error) {
    if (buffer && capacity)
        strncpy_s(buffer, capacity, error.what(), _TRUNCATE);
}
}

#define HD_EXPORT extern "C" __declspec(dllexport)

HD_EXPORT Viewport* HdCreate(HWND window, const wchar_t* shaderPath, int forceWarp, char* error, UINT capacity) {
    try { return new Viewport(window, shaderPath, forceWarp != 0); }
    catch (const std::exception& e) { Error(error, capacity, e); return nullptr; }
}

HD_EXPORT void HdDestroy(Viewport* view) { delete view; }

HD_EXPORT int HdSetSceneScale(Viewport* view, UINT percent, char* error, UINT capacity) {
    try { view->SetSceneScale(percent); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdSetDynamicShadows(Viewport* view, int enabled, char* error, UINT capacity) {
    try { view->SetDynamicShadows(enabled); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT UINT HdGetLastShadowCasterCount(const Viewport* view) { return view->GetLastShadowCasterCount(); }

HD_EXPORT void HdGetLastSceneExtent(const Viewport* view, UINT* width, UINT* height) {
    if (width && height)
        view->GetLastSceneExtent(*width, *height);
}

HD_EXPORT int HdIsWarp(const Viewport* view) { return view->IsWarp() ? 1 : 0; }
HD_EXPORT std::uint64_t HdLastFrameHash(const Viewport* view) { return view->LastFrameHash(); }

HD_EXPORT void HdSetBackground(Viewport* view, UINT rgb) { view->SetBackground(rgb); }
HD_EXPORT int HdSetCreatorRectSources(Viewport* view, const std::uint8_t* data, UINT bytes,
    char* error, UINT capacity) {
    try { view->SetCreatorRectSources(data, bytes); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}
HD_EXPORT int HdSetCreatorRectLtc(Viewport* view, const std::uint8_t* data, UINT bytes, char* error, UINT capacity) {
    try { view->SetCreatorRectLtc(data, bytes); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}
HD_EXPORT int HdSetCreatorLashCoverage(Viewport* view, const std::uint8_t* data, UINT bytes, UINT slices,
    char* error, UINT capacity) {
    try { view->SetCreatorLashCoverage(data, bytes, slices); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}
HD_EXPORT int HdSetBoneOverlay(Viewport* view, const Viewport::BoneSegment* segments, UINT count,
    char* error, UINT capacity) {
    try { view->SetBoneOverlay(segments, count); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdCopyLastFrame(const Viewport* view, std::uint32_t* rgba, UINT count) {
    return view->CopyLastFrame(rgba, count) ? 1 : 0;
}

HD_EXPORT int HdUpload(Viewport* view, const void* vertices, UINT vertexCount, const void* indices,
    UINT indexCount, char* error, UINT capacity) {
    try { view->Upload(vertices, vertexCount, indices, indexCount); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdUploadImportSource(Viewport* view, const void* vertices, UINT vertexCount, const void* indices,
    UINT indexCount, char* error, UINT capacity) {
    try { view->UploadImportSource(vertices, vertexCount, indices, indexCount); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdSetImportGuideTextures(Viewport* view, const MaterialMapUpload* maps, UINT count, char* error, UINT capacity) {
    try { view->SetImportGuideTextures(maps, count); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdSetImportGuideUvs(Viewport* view, const void* vertices, UINT count, int enabled, char* error, UINT capacity) {
    try { view->SetImportGuideUvs(vertices, count, enabled != 0); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdUploadWithLashes(Viewport* view, const void* vertices, UINT vertexCount, const void* indices,
    UINT indexCount, UINT lashFirstIndex, float roughness, char* error, UINT capacity) {
    try { view->Upload(vertices, vertexCount, indices, indexCount, lashFirstIndex, roughness); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdUploadWithSurface(Viewport* view, const void* vertices, UINT vertexCount, const void* indices,
    UINT indexCount, const void* surfaceVertices, const SurfaceDraw* draws, UINT drawCount,
    UINT lashFirstIndex, float lashRoughness, char* error, UINT capacity) {
    try {
        view->Upload(vertices, vertexCount, indices, indexCount, lashFirstIndex, lashRoughness,
            surfaceVertices, draws, drawCount);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdUploadWithMaterialMaps(Viewport* view, const void* vertices, UINT vertexCount, const void* indices,
    UINT indexCount, const void* surfaceVertices, const SurfaceDraw* draws, UINT drawCount,
    UINT lashFirstIndex, float lashRoughness, const MaterialMapUpload* maps, UINT mapCount,
    char* error, UINT capacity) {
    try {
        view->UploadMaterialScene(vertices, vertexCount, indices, indexCount, surfaceVertices, draws, drawCount,
            lashFirstIndex, lashRoughness, maps, mapCount);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdUploadWithNativeOutfit(Viewport* view, const void* vertices, UINT vertexCount, const void* indices,
    UINT indexCount, const void* surfaceVertices, const SurfaceDraw* draws, UINT drawCount,
    UINT lashFirstIndex, float lashRoughness, int lashCardSlice, const MaterialMapUpload* maps, UINT mapCount,
    const MaterialMapUpload* outfitMaps, UINT outfitMapCount, char* error, UINT capacity) {
    try {
        view->UploadNativeOutfitScene(vertices, vertexCount, indices, indexCount, surfaceVertices, draws, drawCount,
            lashFirstIndex, lashRoughness, lashCardSlice, maps, mapCount, outfitMaps, outfitMapCount);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdUploadWithLashCards(Viewport* view, const void* vertices, UINT vertexCount, const void* indices,
    UINT indexCount, const void* surfaceVertices, const SurfaceDraw* draws, UINT drawCount,
    UINT lashFirstIndex, float lashRoughness, UINT cardSlice, const MaterialMapUpload* maps, UINT mapCount,
    char* error, UINT capacity) {
    try {
        if (cardSlice >= CreatorLashCoverageStyles)
            throw std::runtime_error("Invalid creator eyelash card slice");
        if (mapCount)
            view->UploadMaterialScene(vertices, vertexCount, indices, indexCount, surfaceVertices, draws, drawCount,
                lashFirstIndex, lashRoughness, maps, mapCount, static_cast<int>(cardSlice));
        else
            view->Upload(vertices, vertexCount, indices, indexCount, lashFirstIndex, lashRoughness,
                surfaceVertices, draws, drawCount, static_cast<int>(cardSlice));
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDraw(Viewport* view, UINT width, UINT height, const float* matrix, int readback,
    UINT* pixels, char* error, UINT capacity) {
    try { *pixels = view->Draw(width, height, matrix, readback); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDrawMarkers(Viewport* view, UINT width, UINT height, const float* matrix, int readback,
    const Viewport::Marker* markers, UINT count, UINT* pixels, char* error, UINT capacity) {
    try { *pixels = view->Draw(width, height, matrix, readback, markers, count); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDrawView(Viewport* view, UINT width, UINT height, const float* matrix, int readback,
    const Viewport::Marker* markers, UINT count, UINT appearance, UINT* pixels, char* error, UINT capacity) {
    try {
        const auto style = DecodeViewStyle(appearance);
        *pixels = view->Draw(width, height, matrix, readback, markers, count, style.appearance,
            nullptr, nullptr, 0, style.lighting, style.yawDegrees);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDrawImportComparison(Viewport* view, UINT width, UINT height, const float* matrix, int readback,
    UINT appearance, const ImportComparison* comparison, const DrawRange* fittedSkin, UINT skinCount,
    const Viewport::Marker* markers, UINT markerCount, const float* weights,
    const Viewport::GuideSegment* guides, UINT guideCount, UINT* pixels, char* error, UINT capacity) {
    try {
        const auto style = DecodeViewStyle(appearance);
        *pixels = view->Draw(width, height, matrix, readback, markers, markerCount, style.appearance, weights, guides, guideCount,
            style.lighting, style.yawDegrees, comparison, fittedSkin, skinCount);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDrawAnimatedView(Viewport* view, UINT width, UINT height, const float* matrix, int readback,
    const Viewport::Marker* markers, UINT count, UINT appearance, const float* weights, UINT weightCount,
    UINT* pixels, char* error, UINT capacity) {
    try {
        const auto style = DecodeViewStyle(appearance);
        if (!weights || weightCount != ExpressionWeightCount ||
            !std::all_of(weights, weights + weightCount, [](float value) { return std::isfinite(value) && value >= 0 && value <= 1; }))
            throw std::runtime_error("Invalid expression material weights");
        *pixels = view->Draw(width, height, matrix, readback, markers, count, style.appearance,
            weights, nullptr, 0, style.lighting, style.yawDegrees);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDrawGuideView(Viewport* view, UINT width, UINT height, const float* matrix, int readback,
    const Viewport::Marker* markers, UINT markerCount, UINT appearance, const float* weights, UINT weightCount,
    const Viewport::GuideSegment* guides, UINT guideCount, UINT* pixels, char* error, UINT capacity) {
    try {
        const auto style = DecodeViewStyle(appearance);
        if (weights ? weightCount != ExpressionWeightCount || !std::all_of(weights, weights + weightCount,
            [](float value) { return std::isfinite(value) && value >= 0 && value <= 1; }) : weightCount != 0)
            throw std::runtime_error("Invalid expression material weights");
        *pixels = view->Draw(width, height, matrix, readback, markers, markerCount, style.appearance,
            weights, guides, guideCount, style.lighting, style.yawDegrees);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}
