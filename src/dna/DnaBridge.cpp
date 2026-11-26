#include <DirectXMath.h>
#include <DirectXCollision.h>
#include <Windows.h>
#include <bcrypt.h>
#include <nlohmann/json.hpp>
#include <riglogic/RigLogic.h>

#include "AcrossShoulder.h"
#include "BodyOnlyNeck.h"
#include "BodyNeckToWaist.h"
#include "BodyParameters.h"
#include "GlbHeadResidual.h"
#include "NeckAlignment.h"
#include "NeckBase.h"
#include "NeckLength.h"
#include "SculptSurface.h"
#include "StatisticalHeadEdit.h"
#include "SurfaceFit.h"
#include "TeethParameters.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <memory>
#include <stdexcept>
#include <string>
#include <string_view>
#include <type_traits>
#include <unordered_map>
#include <vector>

#pragma comment(lib, "bcrypt.lib")

namespace {
using namespace DirectX;
using Json = nlohmann::json;
using Path = std::filesystem::path;
constexpr std::size_t FileLimit = 256 * 1024 * 1024;
constexpr std::size_t VertexLimit = 2'000'000;
constexpr std::size_t IndexLimit = 6'000'000;

// The atlas stores Masculine/Feminine, Muscularity, then Fat for vertices and joints.
enum class BodySemanticAxis : std::size_t { BodyTypeTendency = 0, Muscularity = 1, Fat = 2 };

template<class T>
T ReadResidualValue(const std::uint8_t* payload, std::size_t offset) {
    T value;
    std::memcpy(&value, payload + offset, sizeof(value));
    return value;
}

void WriteGlbHeadResidual(const Path& path, const std::vector<std::uint8_t>& bytes) {
    std::ofstream output(path, std::ios::binary);
    output.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
    output.close();
    if (!output)
        throw std::runtime_error("Cannot write the GLB head residual field");
}

struct Vertex { XMFLOAT3 position, normal, color; };
struct LiveVertexIndex { std::uint32_t mesh, position; };
struct SculptBasisInfo {
    std::uint64_t topologySignature;
    std::uint32_t positionCount, indexCount, collarCount;
};
static_assert(sizeof(Vertex) == 36);
static_assert(sizeof(LiveVertexIndex) == 8);
static_assert(sizeof(SculptBasisInfo) == 24);
static_assert(sizeof(XMFLOAT2) == 8);
static_assert(sizeof(XMFLOAT3) == 12);
static_assert(sizeof(XMFLOAT4X4) == 64);

enum class DentalArch : std::uint8_t { None, Upper, Lower };

struct SculptEyes {
    XMFLOAT3 left{}, right{};
    std::uint32_t followLids{};

    bool MovesGlobes() const {
        return left.x != 0 || left.y != 0 || left.z != 0 || right.x != 0 || right.y != 0 || right.z != 0;
    }
    headfit::Vec Move(int side) const {
        const auto p = side == 0 ? left : right;
        return headfit::Vec{p.x, p.y, p.z} * 100;
    }
    bool FitsOrbit(int side) const {
        return side >= 0 && (followLids & (2u << side));
    }
    bool Valid() const {
        const auto a = Move(0), b = Move(1);
        return headfit::Dot(a, a) <= 3.501f * 3.501f && headfit::Dot(b, b) <= 3.501f * 3.501f &&
            followLids <= 7 && (followLids <= 1 || (followLids & 1));
    }
};

struct SculptLidLink {
    std::array<std::int32_t, 3> ids{-1, -1, -1};
    XMFLOAT3 weights{};
    std::int32_t side = -1;

    headfit::Vec Offset(const std::vector<headfit::Vec>& movement, SculptEyes eyes) const {
        if (eyes.FitsOrbit(side))
            return eyes.Move(side);
        return ids[0] < 0 ? headfit::Vec{} : movement[ids[0]] * weights.x + movement[ids[1]] * weights.y + movement[ids[2]] * weights.z;
    }
};
struct SculptEyeDetail {
    LiveVertexIndex index;
    XMFLOAT3 rest;
    SculptLidLink skin;
    std::int32_t side;
};
struct SculptSalivaDetail {
    LiveVertexIndex index;
    XMFLOAT3 rest;
    XMFLOAT2 dental;
};
static_assert(sizeof(SculptEyes) == 28);
static_assert(sizeof(SculptLidLink) == 28);
static_assert(sizeof(SculptEyeDetail) == 52);
static_assert(sizeof(SculptSalivaDetail) == 28);

headfit::Vec DentalMove(DentalArch arch, XMFLOAT2 shift) {
    return {0, 0, 100 * (arch == DentalArch::Upper ? shift.x : arch == DentalArch::Lower ? shift.y : 0.f)};
}

struct WardrobeSkinVertex {
    static constexpr std::size_t MaxInfluences = 8;
    std::array<std::uint16_t, MaxInfluences> jointIndices{};
    std::array<float, MaxInfluences> weights{};
};
static_assert(sizeof(WardrobeSkinVertex) == 48);

struct DccSkinInfluence {
    std::uint16_t joint;
    std::uint16_t reserved;
    float weight;
};
static_assert(sizeof(DccSkinInfluence) == 8);

struct Mesh {
    std::uint16_t id;
    std::uint32_t firstVertex;
    std::uint32_t firstIndex;
    std::string name;
    XMFLOAT3 color;
    std::vector<std::uint32_t> indices;
    std::vector<XMFLOAT3> positionColors;
};

struct PreviewGeometry {
    std::vector<Mesh> meshes;
    std::uint32_t vertexCount = 0, indexCount = 0;
};

void CheckStatus(const char* operation) {
    if (!rl4::Status::isOk()) {
        const auto status = rl4::Status::get();
        throw std::runtime_error(std::string(operation) + ": " + status.message);
    }
}

std::string Text(dna::StringView value) {
    return {value.data(), value.size()};
}

bool BeginsWithIgnoreCase(std::string_view value, std::string_view prefix) {
    return value.size() >= prefix.size() && std::equal(prefix.begin(), prefix.end(), value.begin(),
        [](char expected, unsigned char actual) { return expected == std::tolower(actual); });
}

std::string InputPath(const Path& path) {
    auto size = std::filesystem::file_size(path);
    if (size < 7 || size > FileLimit)
        throw std::runtime_error("DNA size outside the 256 MiB import budget");
    std::ifstream input(path, std::ios::binary);
    char magic[3]{};
    if (!input.read(magic, 3) || std::memcmp(magic, "DNA", 3) != 0)
        throw std::runtime_error("Invalid MetaHuman DNA file signature");
    return path.u8string();
}

XMMATRIX JointMatrix(const float* neutral, const float* delta) {
    XMVECTOR translation = XMVectorSet(neutral[0], neutral[1], neutral[2], 0);
    XMVECTOR rotation = XMLoadFloat4(reinterpret_cast<const XMFLOAT4*>(neutral + 3));
    XMVECTOR scale = XMVectorSet(neutral[7], neutral[8], neutral[9], 0);
    if (delta) {
        translation += XMVectorSet(delta[0], delta[1], delta[2], 0);
        // DirectXMath multiplies its second argument by its first.
        rotation = XMQuaternionMultiply(XMLoadFloat4(reinterpret_cast<const XMFLOAT4*>(delta + 3)), rotation);
        scale += XMVectorSet(delta[7], delta[8], delta[9], 0);
    }
    return XMMatrixScalingFromVector(scale) * XMMatrixRotationQuaternion(rotation) *
        XMMatrixTranslationFromVector(translation);
}

struct JointTree {
    std::vector<std::uint16_t> parents, order;
};

JointTree ReadJointTree(const dna::Reader& reader) {
    auto count = reader.getJointCount();
    if (!count || count > 4096)
        throw std::runtime_error("DNA joint count is outside the supported range");
    JointTree tree;
    tree.parents.resize(count);
    std::vector<std::uint8_t> marks(count);
    for (std::uint16_t i = 0; i < count; ++i) {
        tree.parents[i] = reader.getJointParentIndex(i);
        if (tree.parents[i] >= count)
            throw std::runtime_error("DNA joint parent index is out of range");
    }
    auto visit = [&](auto&& self, std::uint16_t joint) -> void {
        if (marks[joint] == 2)
            return;
        if (marks[joint] == 1)
            throw std::runtime_error("DNA joint hierarchy has a cycle");
        marks[joint] = 1;
        if (tree.parents[joint] != joint)
            self(self, tree.parents[joint]);
        marks[joint] = 2;
        tree.order.push_back(joint);
    };
    for (std::uint16_t i = 0; i < count; ++i)
        visit(visit, i);
    return tree;
}

std::vector<XMMATRIX> NeutralWorld(const JointTree& tree, rl4::ConstArrayView<float> neutral) {
    if (neutral.size() != tree.parents.size() * 10)
        throw std::runtime_error("DNA neutral joint layout is inconsistent");
    std::vector<XMMATRIX> world(tree.parents.size());
    for (auto joint : tree.order) {
        auto local = JointMatrix(neutral.data() + joint * 10, nullptr);
        auto parent = tree.parents[joint];
        world[joint] = parent == joint ? local : local * world[parent];
    }
    return world;
}

// The semantic atlas contains small, authored raw-DNA differences. Validate the
// complete data contract before using any of its indices or displacements.
std::string SemanticSha256(const void* data, std::size_t size) {
    if (size > 8 * 1024 * 1024)
        throw std::runtime_error("Semantic hash input exceeds the buffer budget");
    BCRYPT_ALG_HANDLE algorithm{};
    if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0)
        throw std::runtime_error("Cannot open the Windows SHA256 provider");
    std::array<unsigned char, 32> digest{};
    const auto status = BCryptHash(algorithm, nullptr, 0,
        const_cast<PUCHAR>(static_cast<const unsigned char*>(data)), static_cast<ULONG>(size),
        digest.data(), static_cast<ULONG>(digest.size()));
    BCryptCloseAlgorithmProvider(algorithm, 0);
    if (status < 0)
        throw std::runtime_error("Cannot verify the semantic data SHA256");
    constexpr char hex[] = "0123456789ABCDEF";
    std::string result;
    result.reserve(64);
    for (const auto value : digest) {
        result.push_back(hex[value >> 4]);
        result.push_back(hex[value & 15]);
    }
    return result;
}

std::vector<unsigned char> ReadSemanticBytes(const Path& file, std::size_t expected) {
    if (expected == 0 || expected > 8 * 1024 * 1024 || std::filesystem::file_size(file) != expected)
        throw std::runtime_error("Semantic data has an invalid buffer size");
    std::vector<unsigned char> bytes(expected);
    std::ifstream input(file, std::ios::binary);
    if (!input.read(reinterpret_cast<char*>(bytes.data()), static_cast<std::streamsize>(expected)))
        throw std::runtime_error("Cannot read the complete semantic data buffer");
    return bytes;
}

template<class Element>
std::vector<Element> ReadSemanticBuffer(const Path& directory, const Json& info, const char* encoding,
    const Json& shape, std::size_t count) {
    const auto name = info.at("file").get<std::string>();
    const auto file = std::filesystem::u8path(name);
    if (name.empty() || file != file.filename() || name.find_first_of("/\\:") != std::string::npos ||
        info.at("encoding") != encoding || info.at("shape") != shape ||
        info.at("element_count").get<std::size_t>() != count ||
        info.at("bytes").get<std::size_t>() != count * sizeof(Element))
        throw std::runtime_error("Semantic data filename, encoding or dimensions do not match");
    const auto bytes = ReadSemanticBytes(directory / file, count * sizeof(Element));
    if (SemanticSha256(bytes.data(), bytes.size()) != info.at("sha256").get<std::string>())
        throw std::runtime_error("Semantic data checksum mismatch: " + name);
    std::vector<Element> result(count);
    std::memcpy(result.data(), bytes.data(), bytes.size());
    if constexpr (std::is_same_v<Element, float>) {
        for (const auto value : result)
            if (!std::isfinite(value) || std::abs(value) > 64)
                throw std::runtime_error("Semantic data contains an invalid displacement");
    }
    return result;
}

std::uint64_t SemanticTopology(const dna::Reader& reader, std::uint16_t mesh) {
    const auto count = reader.getVertexPositionCount(mesh);
    const auto layouts = reader.getVertexLayoutPositionIndices(mesh);
    std::uint64_t hash = 14695981039346656037ull;
    std::size_t corners = 0;
    for (std::uint32_t face = 0; face < reader.getFaceCount(mesh); ++face) {
        const auto polygon = reader.getFaceVertexLayoutIndices(mesh, face);
        if (polygon.size() < 3 || polygon.size() > IndexLimit - corners)
            throw std::runtime_error("Semantic body has an invalid polygon");
        corners += polygon.size();
        hash = (hash ^ polygon.size()) * 1099511628211ull;
        for (const auto layout : polygon) {
            if (layout >= layouts.size() || layouts[layout] >= count)
                throw std::runtime_error("Semantic body has an invalid raw position index");
            hash = (hash ^ layouts[layout]) * 1099511628211ull;
        }
    }
    return hash;
}

class SemanticShapeRejected : public std::runtime_error {
public:
    using std::runtime_error::runtime_error;
};

void ValidateSemanticTriangles(const dna::Reader& reader, std::uint16_t mesh,
    const std::vector<dna::Position>& after, headfit::Progress progress) {
    using namespace headfit;
    const auto layouts = reader.getVertexLayoutPositionIndices(mesh);
    auto point = [](dna::Position p) { return Vec{p.x, p.y, p.z}; };
    for (std::uint32_t face = 0; face < reader.getFaceCount(mesh); ++face) {
        if ((face & 1023) == 0)
            Check(progress);
        const auto polygon = reader.getFaceVertexLayoutIndices(mesh, face);
        const auto a = layouts[polygon[0]];
        for (std::size_t i = 1; i + 1 < polygon.size(); ++i) {
            const auto b = layouts[polygon[i]], c = layouts[polygon[i + 1]];
            const auto beforeNormal = Cross(point(reader.getVertexPosition(mesh, b)) - point(reader.getVertexPosition(mesh, a)),
                point(reader.getVertexPosition(mesh, c)) - point(reader.getVertexPosition(mesh, a)));
            const float beforeArea = Dot(beforeNormal, beforeNormal);
            if (beforeArea < 1e-12f)
                continue; // Existing degenerate triangles do not become new failures.
            const auto nextNormal = Cross(point(after[b]) - point(after[a]), point(after[c]) - point(after[a]));
            const float nextArea = Dot(nextNormal, nextNormal);
            if (!std::isfinite(nextArea) || !(Dot(beforeNormal, nextNormal) > 0) || nextArea < .01f * beforeArea)
                throw SemanticShapeRejected("Body shape adjustment would flip or collapse a triangle; reduce the change");
        }
    }
}

struct HeadInput {
    const dna::Position* positions;
    std::uint32_t vertexCount;
    const std::uint32_t* corners;
    std::uint32_t cornerCount;
    const std::uint32_t* faceEnds;
    std::uint32_t faceCount;
};

class BodySeamWarp {
public:
    explicit BodySeamWarp(std::vector<headfit::AnchorPair> pairs) : pairs_(std::move(pairs)) {}

    headfit::Vec At(headfit::Vec point) const {
        using namespace headfit;
        constexpr float radius = 8.0f;
        Vec movement;
        float total = 0, nearest = radius;
        for (const auto& pair : pairs_) {
            const auto offset = pair.target - pair.before;
            float distance = Length(point - pair.before);
            if (distance < 0.002f)
                return offset;
            if (distance >= radius)
                continue;
            nearest = std::min(nearest, distance);
            float taper = 1 - distance / radius;
            float weight = taper * taper / (distance * distance);
            movement += offset * weight;
            total += weight;
        }
        if (total == 0)
            return {};
        float u = 1 - nearest / radius;
        return movement * (u * u * (3 - 2 * u) / total);
    }

private:
    std::vector<headfit::AnchorPair> pairs_;
};

struct BodyFrame {
    float centerX, centerZ, floor, crotch, shoulder, neck, shoulderWidth, hipWidth;
    XMFLOAT2 leftHand, rightHand;
};

struct BodyPose {
    float leftArm, rightArm, leftElbow, rightElbow, leftKnee, rightKnee, headTurn;
};

struct HandAction {
    float wrist = 0, first = 0, second = 0, third = 0, oppose = 0, thumbFlex = 0, spread = 0;
};

bool RequiresExpandedHandPoseCheck(float scale) {
    return scale < -.065f || scale > .12f;
}

struct LiveHeadTilt { float pitch, roll; };

class BodyProportionWarp {
public:
    BodyProportionWarp(const BodyFrame& reference, const BodyFrame& target) : reference_(reference), target_(target) {
        for (const auto& frame : {reference_, target_}) {
            for (float value : {frame.centerX, frame.centerZ, frame.floor, frame.crotch, frame.shoulder,
                frame.neck, frame.shoulderWidth, frame.hipWidth, frame.leftHand.x, frame.leftHand.y,
                frame.rightHand.x, frame.rightHand.y})
                if (!std::isfinite(value))
                    throw std::runtime_error("Body dimensions must be finite");
            if (!(frame.floor < frame.crotch && frame.crotch < frame.shoulder && frame.shoulder < frame.neck &&
                frame.shoulderWidth > .1f && frame.hipWidth > .1f))
                throw std::runtime_error("Body dimension landmarks are out of order");
        }
        for (float ratio : {(target.crotch - target.floor) / (reference.crotch - reference.floor),
            (target.shoulder - target.crotch) / (reference.shoulder - reference.crotch),
            (target.neck - target.shoulder) / (reference.neck - reference.shoulder),
            target.shoulderWidth / reference.shoulderWidth, target.hipWidth / reference.hipWidth})
            if (ratio < .60f || ratio > 1.60f)
                throw std::runtime_error("Body proportion change exceeds the supported range");
        left_ = MakeArm(-1, reference.leftHand, target.leftHand);
        right_ = MakeArm(1, reference.rightHand, target.rightHand);
    }

    headfit::Vec At(headfit::Vec cm) const {
        using namespace headfit;
        const Vec p = cm * .01f;
        const auto& a = reference_;
        const auto& b = target_;
        const float torso = std::clamp((p.y - a.crotch) / (a.shoulder - a.crotch), 0.0f, 1.0f);
        const float collar = std::clamp((p.y - a.shoulder) / (a.neck - a.shoulder), 0.0f, 1.0f);
        float width = Lerp(b.hipWidth / a.hipWidth, b.shoulderWidth / a.shoulderWidth, torso);
        width = Lerp(width, 1.0f, collar);
        float y = p.y <= a.crotch ? Map(p.y, a.floor, a.crotch, b.floor, b.crotch)
            : p.y <= a.shoulder ? Map(p.y, a.crotch, a.shoulder, b.crotch, b.shoulder)
            : Map(p.y, a.shoulder, a.neck, b.shoulder, b.neck);
        Vec next{b.centerX + (p.x - a.centerX) * width, y, p.z + b.centerZ - a.centerZ};
        if (p.y > a.crotch - .08f && p.y < a.neck) {
            const auto& arm = p.x < a.centerX ? left_ : right_;
            float halfWidth = a.shoulderWidth * .5f;
            float core = halfWidth * (.60f + .26f * (2 * torso - 1) * (2 * torso - 1));
            float influence = Smooth((std::abs(p.x - a.centerX) - core) / (halfWidth * .17f)) *
                Smooth((p.y - (a.crotch - .08f)) / .095f) *
                (1 - Smooth((p.y - a.shoulder) / (a.neck - a.shoulder)));
            float x = p.x - arm.from.x, yy = p.y - arm.from.y;
            float along = (x * arm.direction.x + yy * arm.direction.y) * arm.scale;
            float across = -x * arm.direction.y + yy * arm.direction.x;
            next.x = Lerp(next.x, arm.to.x + along * arm.target.x - across * arm.target.y, influence);
            next.y = Lerp(next.y, arm.to.y + along * arm.target.y + across * arm.target.x, influence);
        }
        return (next - p) * 100;
    }

private:
    struct Arm { XMFLOAT2 from, to, direction, target; float scale; };
    BodyFrame reference_, target_;
    Arm left_{}, right_{};

    Arm MakeArm(float side, XMFLOAT2 sourceHand, XMFLOAT2 targetHand) const {
        Arm arm{};
        arm.from = {reference_.centerX + side * reference_.shoulderWidth * .5f, reference_.shoulder};
        arm.to = {target_.centerX + side * target_.shoulderWidth * .5f, target_.shoulder};
        float sx = sourceHand.x - arm.from.x, sy = sourceHand.y - arm.from.y;
        float tx = targetHand.x - arm.to.x, ty = targetHand.y - arm.to.y;
        float a = std::hypot(sx, sy), b = std::hypot(tx, ty);
        if (a < .15f || b < .15f || b / a < .65f || b / a > 1.50f || (sx * tx + sy * ty) / (a * b) < .90f)
            throw std::runtime_error("Arm positions or lengths differ too much from the template A pose");
        arm.direction = {sx / a, sy / a};
        arm.target = {tx / b, ty / b};
        arm.scale = b / a;
        return arm;
    }

    static float Map(float value, float a, float b, float c, float d) {
        return Lerp(c, d, (value - a) / (b - a));
    }
    static float Lerp(float a, float b, float t) { return a + (b - a) * t; }
    static float Smooth(float t) {
        t = std::clamp(t, 0.0f, 1.0f);
        return t * t * (3 - 2 * t);
    }
};

struct HeadPlacement {
    float scale;
    headfit::Vec offsetCm;
    headfit::Vec At(headfit::Vec point) const { return point * (scale - 1) + offsetCm; }
};

struct HeadEdit {
    headfit::Vec center, radius, translation;
    float rotationX, rotationY, rotationZ, rotationW, scale, mirrorX;
    std::uint32_t symmetric;
};
static_assert(sizeof(HeadEdit) == 64, "Head edit ABI changed");

class HeadEditWarp {
public:
    HeadEditWarp(const HeadEdit* edits, std::uint32_t count, float lockBelow) : lockBelow_(lockBelow) {
        using namespace headfit;
        if (!edits || count == 0 || count > 64)
            throw std::runtime_error("Head editing requires one to 64 operations");
        if (!InRange(lockBelow, -10, 10))
            throw std::runtime_error("Head editing neck lock is out of range");
        edits_.reserve(count);
        for (std::uint32_t i = 0; i < count; ++i) {
            auto edit = edits[i];
            for (int axis = 0; axis < 3; ++axis)
                if (!InRange(edit.center.Axis(axis), -10, 10) || !InRange(edit.radius.Axis(axis), .002f, 1))
                    throw std::runtime_error("Head editing ellipsoid is out of range");
            if (!InRange(Dot(edit.translation, edit.translation), 0, .25f * .25f) ||
                !InRange(edit.scale, .5f, 2) || !InRange(edit.mirrorX, -10, 10) || edit.symmetric > 1)
                throw std::runtime_error("Head editing transform is out of range");

            const Vec axis{edit.rotationX, edit.rotationY, edit.rotationZ};
            const float lengthSquared = Dot(axis, axis) + edit.rotationW * edit.rotationW;
            if (!InRange(lengthSquared, .98f, 1.02f))
                throw std::runtime_error("Head editing rotation must be a unit quaternion");
            const float inverseLength = 1 / std::sqrt(lengthSquared);
            edit.rotationX *= inverseLength;
            edit.rotationY *= inverseLength;
            edit.rotationZ *= inverseLength;
            edit.rotationW *= inverseLength;
            edits_.push_back(edit);
        }
    }

    headfit::Vec At(headfit::Vec cm) const {
        using namespace headfit;
        const Vec original = cm * .01f;
        Vec point = original;
        for (const auto& edit : edits_) {
            const float t = std::clamp((point.y - lockBelow_) / .035f, 0.0f, 1.0f);
            if (t == 0)
                break;
            float weight;
            Vec offset = WeightedOffset(edit, point, weight);
            if (edit.symmetric) {
                Vec reflected = point;
                reflected.x = 2 * edit.mirrorX - reflected.x;
                float mirrorWeight;
                Vec mirrorOffset = WeightedOffset(edit, reflected, mirrorWeight);
                mirrorOffset.x = -mirrorOffset.x;
                offset = (offset + mirrorOffset) / std::max(1.0f, weight + mirrorWeight);
            }
            point += offset * (t * t * (3 - 2 * t));
        }
        return (point - original) * 100;
    }

private:
    std::vector<HeadEdit> edits_;
    float lockBelow_;

    static bool InRange(float value, float low, float high) { return value >= low && value <= high; }

    static headfit::Vec WeightedOffset(const HeadEdit& edit, headfit::Vec point, float& weight) {
        using namespace headfit;
        const Vec local = point - edit.center;
        const Vec relative{local.x / edit.radius.x, local.y / edit.radius.y, local.z / edit.radius.z};
        const float falloff = std::max(0.0f, 1 - Dot(relative, relative));
        weight = falloff * falloff;
        if (weight == 0)
            return {};
        const Vec axis{edit.rotationX, edit.rotationY, edit.rotationZ};
        const Vec scaled = local * edit.scale;
        const Vec cross = Cross(axis, scaled) * 2;
        const Vec rotated = scaled + cross * edit.rotationW + Cross(axis, cross);
        return (rotated - local + edit.translation) * weight;
    }
};

struct HeadProportionFrame {
    headfit::Vec pivot;
    float lockBelow, fullAbove;
};
static_assert(sizeof(HeadProportionFrame) == 20, "Head proportion frame ABI changed");

struct HeadProportionWarp {
    const HeadEditWarp* local;
    HeadProportionFrame frame;
    float scale;

    headfit::Vec At(headfit::Vec cm) const {
        const auto localMovement = local ? local->At(cm) : headfit::Vec{};
        const auto point = cm + localMovement;
        const float fade = bodyparams::Smooth(bodyparams::Position(point.y * .01f, frame.lockBelow, frame.fullAbove));
        return localMovement + (point - frame.pivot * 100) * ((scale - 1) * fade);
    }
};

bool IsHeadProportionAttachment(std::string_view name) {
    return BeginsWithIgnoreCase(name, "eye") || BeginsWithIgnoreCase(name, "teeth") ||
        BeginsWithIgnoreCase(name, "saliva");
}

using Face = std::vector<std::uint32_t>;

void Canonicalize(Face& face) {
    auto first = std::min_element(face.begin(), face.end());
    std::rotate(face.begin(), first, face.end());
    if (face[1] > face.back())
        std::reverse(face.begin() + 1, face.end());
}

void ValidateHeadTopology(const dna::Reader& donor, std::uint16_t mesh, const HeadInput& input) {
    if (!input.positions || !input.corners || !input.faceEnds || !input.vertexCount ||
        input.vertexCount != donor.getVertexPositionCount(mesh) ||
        input.faceCount != donor.getFaceCount(mesh))
        throw std::runtime_error("OBJ does not match the template head vertex or polygon count");
    auto layoutPositions = donor.getVertexLayoutPositionIndices(mesh);
    std::vector<Face> target, reference;
    target.reserve(input.faceCount);
    reference.reserve(input.faceCount);
    std::uint32_t start = 0;
    for (std::uint32_t i = 0; i < input.faceCount; ++i) {
        auto end = input.faceEnds[i];
        if (end > input.cornerCount || end < start || end - start < 3 || end - start > 16)
            throw std::runtime_error("OBJ polygon layout is invalid");
        Face face(input.corners + start, input.corners + end);
        for (auto v : face)
            if (v >= input.vertexCount)
                throw std::runtime_error("OBJ polygon index is outside the vertex array");
        Canonicalize(face);
        target.push_back(std::move(face));
        start = end;

        auto original = donor.getFaceVertexLayoutIndices(mesh, i);
        if (original.size() < 3)
            throw std::runtime_error("Template contains an invalid polygon");
        Face indices;
        for (auto layout : original) {
            if (layout >= layoutPositions.size() || layoutPositions[layout] >= input.vertexCount)
                throw std::runtime_error("Template polygon index is invalid");
            indices.push_back(layoutPositions[layout]);
        }
        Canonicalize(indices);
        reference.push_back(std::move(indices));
    }
    std::sort(target.begin(), target.end());
    std::sort(reference.begin(), reference.end());
    if (start != input.cornerCount || target != reference)
        throw std::runtime_error("OBJ must preserve the MetaHuman head polygon connectivity and vertex IDs");
}

std::vector<dna::Normal> RebuildNormals(const dna::Reader& donor, std::uint16_t mesh,
    const std::vector<dna::Position>& positions) {
    std::vector<XMFLOAT3> sums(donor.getVertexNormalCount(mesh));
    auto positionIds = donor.getVertexLayoutPositionIndices(mesh);
    auto normalIds = donor.getVertexLayoutNormalIndices(mesh);
    float sign = donor.getFaceWindingOrder() == dna::FaceWindingOrder::cw ? -1.0f : 1.0f;
    if (positionIds.size() != normalIds.size() || sums.size() > VertexLimit)
        throw std::runtime_error("Template vertex layout is invalid");
    auto position = [&](std::uint32_t layout) {
        if (layout >= positionIds.size() || positionIds[layout] >= positions.size() ||
            normalIds[layout] >= sums.size())
            throw std::runtime_error("Template vertex layout index is out of range");
        auto p = positions[positionIds[layout]];
        return XMVectorSet(p.x, p.y, p.z, 0);
    };
    for (std::uint32_t f = 0; f < donor.getFaceCount(mesh); ++f) {
        auto polygon = donor.getFaceVertexLayoutIndices(mesh, f);
        if (polygon.size() < 3)
            continue;
        auto a = position(polygon[0]);
        for (std::size_t i = 1; i + 1 < polygon.size(); ++i) {
            auto b = position(polygon[i]), c = position(polygon[i + 1]);
            auto n = XMVector3Cross(b - a, c - a) * sign;
            for (auto layout : {polygon[0], polygon[i], polygon[i + 1]}) {
                auto& sum = sums[normalIds[layout]];
                XMStoreFloat3(&sum, XMLoadFloat3(&sum) + n);
            }
        }
    }
    std::vector<dna::Normal> normals;
    normals.reserve(sums.size());
    for (std::uint32_t i = 0; i < sums.size(); ++i) {
        auto n = XMLoadFloat3(&sums[i]);
        if (XMVectorGetX(XMVector3LengthSq(n)) < 1e-16f)
            normals.push_back(donor.getVertexNormal(mesh, i));
        else {
            XMFLOAT3 normalized;
            XMStoreFloat3(&normalized, XMVector3Normalize(n));
            normals.push_back({normalized.x, normalized.y, normalized.z});
        }
    }
    return normals;
}

bool SameShapeIndices(const dna::Reader& donor, std::uint16_t donorMesh,
    const dna::Reader& binding, std::uint16_t bindingMesh) {
    auto count = donor.getBlendShapeTargetCount(donorMesh);
    if (count != binding.getBlendShapeTargetCount(bindingMesh))
        return false;
    for (std::uint16_t i = 0; i < count; ++i) {
        auto a = donor.getBlendShapeChannelIndex(donorMesh, i);
        auto b = binding.getBlendShapeChannelIndex(bindingMesh, i);
        if (a >= donor.getBlendShapeChannelCount() || b >= binding.getBlendShapeChannelCount() ||
            donor.getBlendShapeChannelName(a) != binding.getBlendShapeChannelName(b))
            return false;
        // The paired rig can omit deltas present in another character. Check its own index range instead.
        auto indices = binding.getBlendShapeTargetVertexIndices(bindingMesh, i);
        if (indices.size() != binding.getBlendShapeTargetDeltaCount(bindingMesh, i) ||
            std::any_of(indices.begin(), indices.end(), [&](auto vertex) {
                return vertex >= donor.getVertexPositionCount(donorMesh);
            }))
            return false;
    }
    return true;
}

struct FusionShape {
    float shape, body, collarA, collarB;
    headfit::Vec neckDelta;
};
static_assert(sizeof(FusionShape) == 28);

struct FusionInfluence {
    headfit::Vec center, inverseRadius;
    XMFLOAT2 delta;
};
static_assert(sizeof(FusionInfluence) == 32);

struct FusionThird {
    float face, collar;
    headfit::Vec neckDelta;
};
static_assert(sizeof(FusionThird) == 20);

struct FusionTrack {
    FusionShape shape;
    FusionThird third;
    float collarThird;
    std::uint32_t usesThird;
};
static_assert(sizeof(FusionTrack) == 56);

class FusionField {
public:
    FusionField(const FusionShape& shape, const FusionThird* third, const FusionInfluence* regions,
        std::uint32_t count, float collarThird, const XMMATRIX& basis, float unit, bool characterRegions, bool body)
        : shape_(shape), third_(third), regions_(regions), basis_(basis), count_(count), collarThird_(collarThird),
        unit_(unit), characterRegions_(characterRegions), body_(body),
        offset_(RawDisplacement(shape.neckDelta)), offsetC_(third ? RawDisplacement(third->neckDelta) : XMVectorZero()) {}

    XMVECTOR RawDisplacement(const headfit::Vec& move) const {
        return XMVector3TransformNormal(XMVectorSet(move.x, move.y, move.z, 0), XMMatrixTranspose(basis_)) *
            (1 / unit_);
    }

    XMVECTOR CollarDisplacement() const { return offset_ * shape_.body + offsetC_ * collarThird_; }

    float Fade(XMVECTOR p, XMVECTOR q, XMVECTOR r) const {
        const auto y = [&](XMVECTOR point, float collar) {
            const float height = XMVectorGetY(XMVector3TransformNormal(point, basis_)) * unit_ - collar;
            return body_ ? -height : height;
        };
        float distance = std::min(y(p, shape_.collarA), y(q, shape_.collarB));
        if (third_)
            distance = std::min(distance, y(r, third_->collar));
        float t = std::clamp((distance - .004f) / .055f, 0.0f, 1.0f);
        return t * t * (3 - 2 * t);
    }

    XMVECTOR Position(XMVECTOR p, XMVECTOR q, XMVECTOR r, XMFLOAT2& ratios) const {
        auto mix = LocalMix(p, q);
        const bool uniform = !count_ && shape_.shape == shape_.body &&
            (characterRegions_ ? mix.y == collarThird_ : third_ == nullptr);
        float blend = uniform ? 1.0f : Fade(p, q, r);
        float difference = (mix.x - shape_.body) * blend;
        float differenceC = (mix.y - collarThird_) * blend;
        ratios = {shape_.body + difference, collarThird_ + differenceC};
        if (body_)
            return XMVectorLerp(p, q, ratios.x) + (r - p) * ratios.y;
        auto head = XMVectorLerp(p, q, ratios.x) - offset_ * difference + (r - p - offsetC_) * differenceC;
        return collarThird_ == 0 ? head : head + (r - p) * collarThird_;
    }

private:
    const FusionShape& shape_;
    const FusionThird* third_;
    const FusionInfluence* regions_;
    const XMMATRIX& basis_;
    std::uint32_t count_;
    float collarThird_, unit_;
    std::uint16_t characterRegions_, body_;
    XMVECTOR offset_, offsetC_;

    XMFLOAT2 LocalMix(XMVECTOR p, XMVECTOR q) const {
        XMFLOAT2 baseline{shape_.shape, third_ ? third_->face : 0};
        if (!count_)
            return baseline;
        XMFLOAT3 canonical;
        XMStoreFloat3(&canonical, XMVector3TransformNormal((p + q) * .5f, basis_) * (unit_ * 100));
        const auto mid = headfit::Vec{canonical.x, canonical.y, canonical.z} * .01f;
        XMFLOAT2 delta{};
        float total = 0;
        for (std::uint32_t i = 0; i < count_; ++i) {
            const auto& region = regions_[i];
            auto d = mid - region.center;
            float x = d.x * region.inverseRadius.x, y = d.y * region.inverseRadius.y, z = d.z * region.inverseRadius.z;
            float weight = std::max(0.0f, 1 - (x * x + y * y + z * z));
            weight *= weight;
            delta.x += weight * region.delta.x;
            delta.y += weight * region.delta.y;
            total += weight;
        }
        const float divisor = std::max(1.0f, total);
        return {baseline.x + delta.x / divisor, baseline.y + delta.y / divisor};
    }
};

#include "FusionPalette.h"

template<class T>
bool SameView(rl4::ConstArrayView<T> a, rl4::ConstArrayView<T> b) {
    return a.size() == b.size() && std::equal(a.begin(), a.end(), b.begin());
}

std::vector<char> RigSignature(const rl4::BinaryStreamReader& reader) {
    const auto behavior = dna::DataLayer::RBFBehavior | dna::DataLayer::MachineLearnedBehavior |
        dna::DataLayer::JointBehaviorMetadata | dna::DataLayer::TwistSwingBehavior;
    auto stream = rl4::makeScoped<rl4::MemoryStream>();
    auto writer = rl4::makeScoped<rl4::BinaryStreamWriter>(stream.get());
    writer->setFrom(&reader, behavior, dna::UnknownLayerPolicy::Preserve);
    std::vector<dna::Vector3> translations(reader.getJointCount(), dna::Vector3{0, 0, 0});
    writer->setNeutralJointTranslations(translations.data(), reader.getJointCount());
    writer->setName("");
    writer->setAge(0);
    writer->setGender(dna::Gender{});
    writer->setArchetype(dna::Archetype{});
    writer->clearMetaData();
    writer->write();
    CheckStatus("Read fusion rig definition");
    if (stream->size() > FileLimit)
        throw std::runtime_error("Fusion rig definition exceeds the DNA budget");
    std::vector<char> data(static_cast<std::size_t>(stream->size()));
    if (stream->read(data.data(), data.size()) != data.size())
        throw std::runtime_error("Could not read fusion rig definition");
    return data;
}

XMVECTOR RawDnaDisplacement(headfit::Vec delta, const XMMATRIX& inverseBasis, float cm) {
    return XMVector3TransformNormal(XMVectorSet(delta.x, delta.y, delta.z, 0), inverseBasis) / cm;
}

XMVECTOR MovedDnaPosition(dna::Position original, headfit::Vec delta, const XMMATRIX& inverseBasis, float cm) {
    return XMVectorSet(original.x, original.y, original.z, 0) + RawDnaDisplacement(delta, inverseBasis, cm);
}

class BodyWarpRejected : public std::runtime_error {
public:
    using std::runtime_error::runtime_error;
};

bodyparams::BicepEditProfile ReadBicepEditProfile(std::int32_t value) {
    using bodyparams::BicepEditProfile;
    if (value < static_cast<std::int32_t>(BicepEditProfile::Standard) ||
        value > static_cast<std::int32_t>(BicepEditProfile::EarlyBroad))
        throw std::runtime_error("Unknown upper-arm circumference edit profile");
    return static_cast<BicepEditProfile>(value);
}

bool ArmSkinTrianglesIntersect(const std::vector<headfit::Vec>& mesh, const headfit::Triangle& a,
    const headfit::Triangle& b) {
    for (auto axis : {&headfit::Vec::x, &headfit::Vec::y, &headfit::Vec::z}) {
        const auto bounds = [&](const auto& triangle) {
            return std::minmax({mesh[triangle[0]].*axis, mesh[triangle[1]].*axis, mesh[triangle[2]].*axis});
        };
        const auto first = bounds(a), second = bounds(b);
        if (first.second < second.first || second.second < first.first)
            return false;
    }
    const auto v = [&](auto id) { const auto p = mesh[id]; return XMVectorSet(p.x, p.y, p.z, 0); };
    return TriangleTests::Intersects(v(a[0]), v(a[1]), v(a[2]), v(b[0]), v(b[1]), v(b[2]));
}

class BodyWarpPredictor {
public:
    BodyWarpPredictor(bodyparams::Profile profile, std::vector<headfit::Vec> canonical,
        std::vector<headfit::Triangle> triangles, std::vector<dna::Position> raw, const XMMATRIX& inverseBasis, float cm)
        : profile_(std::move(profile)), canonical_(std::move(canonical)), triangles_(std::move(triangles)),
          raw_(std::move(raw)), fitted_(canonical_.size()), inverseBasis_(inverseBasis), cm_(cm) {
        // Reject malformed source profiles during construction, outside candidate rejection.
        (void)bodyparams::Warp(profile_, profile_.Values());
    }

    bodyparams::Measurements Baseline() const { return profile_.Values(); }

    void Fill(const bodyparams::Measurements& target, XMFLOAT3* positions, std::uint32_t count,
        headfit::Progress progress, const bodyparams::ChestFrame* chest = nullptr, float chestScale = 0,
        const bodyparams::ThighFrame* thigh = nullptr, float thighScale = 0,
        const bodyparams::LegFrame* calf = nullptr, float calfScale = 0,
        const bodyparams::ForearmFrame* forearm = nullptr, float forearmScale = 0,
        const bodyparams::BicepFrame* bicep = nullptr, float bicepScale = 0,
        const bodyparams::WristFrame* wrist = nullptr, float wristScale = 0,
        const bodyparams::ElbowFrame* elbow = nullptr, float elbowScale = 0,
        const bodyparams::KneeFrame* knee = nullptr, float kneeScale = 0,
        const bodyparams::HandFrame* hand = nullptr, float handScale = 0,
        const bodyparams::UnderbustFrame* underbust = nullptr, float underbustScale = 0,
        const bodyparams::BustSpanFrame* bustSpan = nullptr, float bustSpanOffset = 0,
        const bodyparams::FrontInterscyeFrame* frontInterscye = nullptr, float frontInterscyeOffset = 0,
        const bodyparams::ShoulderApexFrame* shoulderApex = nullptr, float shoulderApexUp = 0, float shoulderApexForward = 0,
        bodyparams::BicepEditProfile bicepProfile = bodyparams::BicepEditProfile::Standard) {
        using namespace headfit;
        if (!positions || count != canonical_.size())
            throw std::runtime_error("Body prediction requires a position buffer matching the source mesh");
        Check(progress, 8);
        const auto field = [&]() {
            try { return bodyparams::Warp(profile_, target, chest, chestScale, thigh, thighScale, calf, calfScale,
                forearm, forearmScale, bicep, bicepScale, wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale,
                underbust, underbustScale, bustSpan, bustSpanOffset, frontInterscye, frontInterscyeOffset,
                shoulderApex, shoulderApexUp, shoulderApexForward, bicepProfile); }
            catch (const std::runtime_error& e) { throw BodyWarpRejected(e.what()); }
        }();
        bool changed = false;
        for (std::uint32_t vertex = 0; vertex < count; ++vertex) {
            if ((vertex & 1023) == 0)
                Check(progress);
            const auto delta = field.At(canonical_[vertex]);
            fitted_[vertex] = canonical_[vertex] + delta;
            if (!std::isfinite(Dot(fitted_[vertex], fitted_[vertex])))
                throw BodyWarpRejected("Body parameter targets produced a nonfinite skin position");
            changed |= Dot(delta, delta) > 1e-12f;
            XMStoreFloat3(&positions[vertex], MovedDnaPosition(raw_[vertex], delta, inverseBasis_, cm_));
        }
        if (!PreservesTriangles(canonical_, triangles_, fitted_))
            throw BodyWarpRejected("Body parameters would flip or collapse skin triangles; reduce the requested change");
        try { field.ValidateLegClearance(canonical_, triangles_, fitted_, progress); }
        catch (const bodyparams::LegClearanceRejected& e) { throw BodyWarpRejected(e.what()); }
        if (!changed) {
            // The DNA writer preserves the original mesh exactly in this case.
            for (std::uint32_t vertex = 0; vertex < count; ++vertex)
                positions[vertex] = {raw_[vertex].x, raw_[vertex].y, raw_[vertex].z};
        }
        Check(progress, 100);
    }

private:
    bodyparams::Profile profile_;
    std::vector<headfit::Vec> canonical_;
    std::vector<headfit::Triangle> triangles_;
    std::vector<dna::Position> raw_;
    std::vector<headfit::Vec> fitted_;
    XMMATRIX inverseBasis_;
    float cm_;
};

headfit::Vec ShoulderDisplacement(headfit::Vec offset, float amount, float riseCm) {
    return offset * amount + headfit::Vec{0, riseCm, 0};
}

float ShoulderRiseCm(float riseMeters) {
    if (!std::isfinite(riseMeters) || std::abs(riseMeters) > 10)
        throw shoulderfit::Rejected("Across Shoulder head height is outside the supported range");
    return riseMeters * 100;
}

class AcrossShoulderPredictor {
public:
    AcrossShoulderPredictor(std::unique_ptr<shoulderfit::Field> field, std::vector<dna::Position> raw,
        const XMMATRIX& inverseBasis, float cm)
        : field_(std::move(field)), raw_(std::move(raw)), inverseBasis_(inverseBasis), cm_(cm) {}

    void Fill(float amount, float riseMeters, XMFLOAT3* positions, std::uint32_t count, headfit::Progress progress,
        float neckScale = 0) const {
        if (!positions || count != raw_.size())
            throw std::runtime_error("Across Shoulder prediction requires the original head position count");
        headfit::Check(progress, 8);
        const auto rise = ShoulderRiseCm(riseMeters);
        field_->Validate(amount, progress, neckScale);
        const auto& primary = field_->Primary();
        bool changed = false;
        for (std::uint32_t vertex = 0; vertex < count; ++vertex) {
            if ((vertex & 1023) == 0)
                headfit::Check(progress);
            const auto delta = neckScale == 0 ? ShoulderDisplacement(primary.neutralOffsets[vertex], amount, rise) :
                field_->CombinedAt(primary.mesh, vertex, primary.positions[vertex], true, amount, neckScale) + headfit::Vec{0, rise, 0};
            changed |= headfit::Dot(delta, delta) > 1e-12f;
            XMStoreFloat3(&positions[vertex], MovedDnaPosition(raw_[vertex], delta, inverseBasis_, cm_));
        }
        if (!changed)
            for (std::uint32_t vertex = 0; vertex < count; ++vertex)
                positions[vertex] = {raw_[vertex].x, raw_[vertex].y, raw_[vertex].z};
        headfit::Check(progress, 100);
    }

private:
    std::unique_ptr<shoulderfit::Field> field_;
    std::vector<dna::Position> raw_;
    XMMATRIX inverseBasis_;
    float cm_;
};

class Document {
public:
    explicit Document(const Path& path, bool body = false, bool withLashes = false) :
        stream_(rl4::makeScoped<rl4::FileStream>(InputPath(path).c_str(),
            rl4::FileStream::AccessMode::Read, rl4::FileStream::OpenMode::Binary)),
        reader_(rl4::makeScoped<rl4::BinaryStreamReader>(stream_.get())), body_(body), withLashes_(withLashes) {
        Initialize();
    }

    explicit Document(pma::ScopedPtr<rl4::MemoryStream> stream, bool body) :
        memoryStream_(std::move(stream)), reader_(rl4::makeScoped<rl4::BinaryStreamReader>(memoryStream_.get())),
        body_(body), withLashes_(false) {
        Initialize();
    }

private:
    void Initialize() {
        reader_->read();
        CheckStatus("Read DNA");
        const auto controls = reader_->getGUIControlCount();
        const auto joints = reader_->getJointCount();
        if (!reader_->getLODCount() || (!body_ && !controls) || !joints || joints > 4096 || controls > 4096)
            throw std::runtime_error("DNA lacks a supported face rig, control mapping, or mesh LOD");
        if (body_) {
            auto meshes = reader_->getMeshIndicesForLOD(0);
            if (std::none_of(meshes.begin(), meshes.end(), [&](auto id) {
                return Text(reader_->getMeshName(id)) == "body_lod0_mesh";
            }) || std::any_of(meshes.begin(), meshes.end(), [&](auto id) {
                return Text(reader_->getMeshName(id)) == "head_lod0_mesh";
            }))
                throw std::runtime_error("An independent MetaHuman body DNA with body_lod0_mesh is required");
        }

        const auto coordinate = reader_->getCoordinateSystem();
        if (!coordinate.valid<float>())
            throw std::runtime_error("DNA coordinate system is invalid");
        const auto basis = coordinate.basis<float>();
        // The preview uses X right, Y up and +Z toward the camera.
        basis_ = XMMatrixSet(basis[0][0], basis[0][1], basis[0][2], 0,
            basis[1][0], basis[1][1], basis[1][2], 0,
            basis[2][0], basis[2][1], basis[2][2], 0, 0, 0, 0, 1);
        flipped_ = (XMVectorGetX(XMMatrixDeterminant(basis_)) < 0) !=
            (reader_->getFaceWindingOrder() == dna::FaceWindingOrder::cw);
        unit_ = reader_->getTranslationUnit() == dna::TranslationUnit::cm ? 0.01f : 1.0f;

        rl4::Configuration configuration;
        configuration.rotationType = rl4::RotationType::Quaternions;
        rig_ = rl4::makeScoped<rl4::RigLogic>(reader_.get(), configuration);
        instance_ = rl4::makeScoped<rl4::RigInstance>(rig_.get());
        instance_->setLOD(0);
        if (instance_->getGUIControlCount() != controls || rig_->getNeutralJointValues().size() != joints * 10u)
            throw std::runtime_error("DNA rig control or joint layout is inconsistent");
        const auto animatedOutputs = instance_->getAnimatedMapOutputs().size();
        if (!body_ && animatedOutputs) {
            animatedMapCount_ = reader_->getAnimatedMapCount();
            if (animatedOutputs != animatedMapCount_)
                throw std::runtime_error("DNA animated map names and outputs differ");
        }
        PrepareJoints(joints);
        lod0_ = PrepareMeshes(0);
        metadata = Describe().dump(-1, ' ', false, Json::error_handler_t::replace);
    }

public:
    std::string PreviewMetadata(std::uint16_t lod) const {
        return DescribeGeometry(Geometry(lod)).dump(-1, ' ', false, Json::error_handler_t::replace);
    }

    void TexCoords(XMFLOAT2* values, std::uint32_t count, bool detailsOnly, std::uint16_t lod = 0) const {
        const auto& geometry = Geometry(lod);
        if (!values || count != geometry.vertexCount)
            throw std::runtime_error("UV buffer must cover the prepared DNA vertices");
        std::fill_n(values, count, XMFLOAT2{});
        for (const auto& mesh : geometry.meshes) {
            if (detailsOnly && !BeginsWithIgnoreCase(mesh.name, "eyelashes_") && !BeginsWithIgnoreCase(mesh.name, "teeth_"))
                continue;
            auto ids = reader_->getVertexLayoutTextureCoordinateIndices(mesh.id);
            const auto uvCount = reader_->getVertexTextureCoordinateCount(mesh.id);
            if (uvCount == 0)
                continue;
            if (ids.size() != reader_->getVertexLayoutCount(mesh.id))
                throw std::runtime_error("Mesh has an invalid UV layout: " + mesh.name);
            for (std::size_t i = 0; i < ids.size(); ++i) {
                if (ids[i] >= uvCount)
                    throw std::runtime_error("Mesh vertex references an invalid UV: " + mesh.name);
                auto uv = reader_->getVertexTextureCoordinate(mesh.id, ids[i]);
                values[mesh.firstVertex + i] = {uv.u, uv.v};
            }
        }
    }

    std::string WardrobeSkeleton() const {
        const auto tree = ReadJointTree(*reader_);
        const auto world = NeutralWorld(tree, rig_->getNeutralJointValues());
        const auto basis = CanonicalMatrix();
        const auto inverse = XMMatrixInverse(nullptr, basis);
        std::vector<std::uint64_t> lodMasks(world.size());
        for (std::uint16_t lod = 0; lod < std::min<std::uint16_t>(64, reader_->getLODCount()); ++lod)
            for (auto joint : reader_->getJointIndicesForLOD(lod)) {
                if (joint >= world.size())
                    throw std::runtime_error("DNA LOD references an invalid joint");
                const auto mask = std::uint64_t{1} << lod;
                while (!(lodMasks[joint] & mask)) {
                    lodMasks[joint] |= mask;
                    joint = tree.parents[joint];
                }
            }
        Json result = Json::array();
        for (std::uint16_t joint = 0; joint < world.size(); ++joint) {
            auto name = reader_->getJointName(joint);
            if (name.size() == 0 || name.size() > 1024)
                throw std::runtime_error("Wardrobe source joint name is empty or exceeds 1024 bytes");
            XMFLOAT4X4 transform;
            XMStoreFloat4x4(&transform, inverse * world[joint] * basis);
            std::array<float, 16> values;
            std::memcpy(values.data(), &transform, sizeof(transform));
            if (!std::all_of(values.begin(), values.end(), [](float value) { return std::isfinite(value); }))
                throw std::runtime_error("Wardrobe source joint has a non-finite neutral transform");
            const auto parent = tree.parents[joint];
            result.push_back({{"Name", Text(name)},
                {"Parent", parent == joint ? -1 : static_cast<int>(parent)}, {"NeutralWorld", values},
                {"LodMask", lodMasks[joint]}});
        }
        auto data = result.dump(-1, ' ', false, Json::error_handler_t::replace);
        if (data.size() > 8 * 1024 * 1024)
            throw std::runtime_error("Wardrobe skeleton exceeds the 8 MiB export budget");
        return data;
    }

    std::uint32_t ReadDccSkin(std::uint32_t* offsets, std::uint32_t offsetCount,
        DccSkinInfluence* output, std::uint32_t capacity, headfit::Progress progress) const {
        constexpr std::uint32_t influenceLimit = 8'000'000;
        const bool countOnly = !offsets && !output && offsetCount == 0 && capacity == 0;
        if (!countOnly && (!offsets || offsetCount != lod0_.vertexCount + 1 || !output ||
            capacity == 0 || capacity > influenceLimit))
            throw std::runtime_error("DCC skin output buffers do not match the mesh");

        std::uint32_t vertex = 0, written = 0;
        for (const auto& mesh : lod0_.meshes) {
            const auto positionIds = reader_->getVertexLayoutPositionIndices(mesh.id);
            const auto positions = reader_->getVertexPositionCount(mesh.id);
            const auto skinCount = reader_->getSkinWeightsCount(mesh.id);
            if (vertex != mesh.firstVertex || (skinCount && skinCount != positions))
                throw std::runtime_error("DCC skin has inconsistent source vertex counts");

            for (auto position : positionIds) {
                if ((vertex & 1023) == 0)
                    headfit::Check(progress);
                if (position >= positions || vertex >= lod0_.vertexCount)
                    throw std::runtime_error("DCC skin layout refers to an invalid vertex");
                if (!countOnly)
                    offsets[vertex] = written;
                ++vertex;
                if (!skinCount)
                    continue;
                const auto joints = reader_->getSkinWeightsJointIndices(mesh.id, position);
                const auto weights = reader_->getSkinWeightsValues(mesh.id, position);
                if (weights.size() != joints.size() || weights.size() > 64)
                    throw std::runtime_error("DCC skin requires at most 64 authored influences per vertex");
                for (std::size_t i = 0; i < weights.size(); ++i) {
                    const auto weight = weights[i];
                    if (joints[i] >= parents_.size() || !std::isfinite(weight) || weight < 0)
                        throw std::runtime_error("DCC skin has an invalid joint or weight");
                    if (weight == 0)
                        continue;
                    if (written >= influenceLimit || (!countOnly && written >= capacity))
                        throw std::runtime_error("DCC skin exceeds the supported influence budget");
                    if (!countOnly)
                        output[written] = {joints[i], 0, weight};
                    ++written;
                }
            }
        }
        if (!written || vertex != lod0_.vertexCount || (!countOnly && written != capacity))
            throw std::runtime_error("DCC skin has incomplete authored weights");
        if (!countOnly)
            offsets[vertex] = written;
        return written;
    }

    void WardrobeSkinWeights(WardrobeSkinVertex* output, std::uint32_t count) const {
        if (!output || count != lod0_.vertexCount)
            throw std::runtime_error("Wardrobe binding buffer must cover the prepared DNA vertices");
        std::vector<std::pair<std::uint16_t, double>> combined;
        combined.reserve(WardrobeSkinVertex::MaxInfluences);
        for (const auto& mesh : lod0_.meshes) {
            auto positionIds = reader_->getVertexLayoutPositionIndices(mesh.id);
            const auto positions = reader_->getVertexPositionCount(mesh.id);
            const auto skinCount = reader_->getSkinWeightsCount(mesh.id);
            if (!skinCount) {
                std::fill_n(output + mesh.firstVertex, positionIds.size(), WardrobeSkinVertex{});
                continue;
            }
            if (skinCount != positions)
                throw std::runtime_error("Wardrobe source skin count differs from mesh positions");
            std::vector<WardrobeSkinVertex> byPosition(positions);
            for (std::uint32_t position = 0; position < positions; ++position) {
                auto jointIds = reader_->getSkinWeightsJointIndices(mesh.id, position);
                auto weights = reader_->getSkinWeightsValues(mesh.id, position);
                if (weights.size() != jointIds.size() || weights.size() > parents_.size())
                    throw std::runtime_error("Invalid wardrobe source skin weight count");
                combined.clear();
                for (std::size_t i = 0; i < weights.size(); ++i) {
                    const auto joint = jointIds[i];
                    const auto weight = weights[i];
                    if (joint >= parents_.size() || !std::isfinite(weight) || weight < 0)
                        throw std::runtime_error("Invalid wardrobe source skin weight or joint");
                    if (weight == 0)
                        continue;
                    const auto found = std::find_if(combined.begin(), combined.end(),
                        [&](const auto& item) { return item.first == joint; });
                    if (found == combined.end())
                        combined.emplace_back(joint, weight);
                    else
                        found->second += weight;
                }
                const auto used = std::min(combined.size(), WardrobeSkinVertex::MaxInfluences);
                const auto end = combined.begin() + used;
                std::partial_sort(combined.begin(), end, combined.end(), [](const auto& a, const auto& b) {
                    return a.second != b.second ? a.second > b.second : a.first < b.first;
                });
                double total = 0;
                for (std::size_t i = 0; i < used; ++i)
                    total += combined[i].second;
                for (std::size_t i = 0; i < used; ++i) {
                    byPosition[position].jointIndices[i] = combined[i].first;
                    byPosition[position].weights[i] = static_cast<float>(combined[i].second / total);
                }
            }
            for (std::size_t i = 0; i < positionIds.size(); ++i) {
                if (positionIds[i] >= byPosition.size())
                    throw std::runtime_error("Wardrobe source layout references an invalid position");
                output[mesh.firstVertex + i] = byPosition[positionIds[i]];
            }
        }
    }

    void Evaluate(const float* values, std::uint32_t count, Vertex* vertices, std::uint32_t capacity,
        XMFLOAT4X4* palette = nullptr, std::uint32_t joints = 0, std::uint16_t lod = 0, bool rawAnimation = false) {
        const auto& geometry = Geometry(lod);
        CheckPalette(palette, joints);
        const auto skin = ComputeSkin(values, count, nullptr, lod, rawAnimation);
        DrawSkinned(geometry, skin, vertices, capacity);
        CopyPalette(skin, palette);
    }

    void ReadEvaluatedAnimatedMaps(float* values, std::uint32_t count) const {
        if (count != animatedMapCount_ || (count && !values))
            throw std::runtime_error("DNA animated map output buffer size mismatch");
        if (!count)
            return;
        const auto outputs = instance_->getAnimatedMapOutputs();
        if (outputs.size() != count || std::any_of(outputs.begin(), outputs.end(),
                [](float value) { return !std::isfinite(value); }))
            throw std::runtime_error("DNA rig produced invalid animated map outputs");
        std::copy(outputs.begin(), outputs.end(), values);
    }

    void ReadEvaluatedBlendShapes(float* values, std::uint32_t count) const {
        const auto outputs = instance_->getBlendShapeOutputs();
        if (!values || count != outputs.size())
            throw std::runtime_error("DNA blend shape output buffer size mismatch");
        std::copy(outputs.begin(), outputs.end(), values);
    }

    void ReadLiveVertexIndices(std::uint16_t lod, LiveVertexIndex* output, std::uint32_t count) const {
        const auto& geometry = Geometry(lod);
        if (!output || count != geometry.vertexCount)
            throw std::runtime_error("DNA live vertex index buffer size mismatch");
        for (const auto& mesh : geometry.meshes) {
            const auto positions = reader_->getVertexLayoutPositionIndices(mesh.id);
            for (std::size_t vertex = 0; vertex < positions.size(); ++vertex)
                output[mesh.firstVertex + vertex] = {mesh.id, positions[vertex]};
        }
    }

    bool ReadSculptDentalWeights(XMFLOAT2* output, std::uint32_t count) const {
        if (!output || count != lod0_.vertexCount)
            throw std::runtime_error("Dental placement requires the LOD 0 vertex layout");
        if (SculptDentalArches().empty())
            return false;
        const auto teeth = std::find_if(lod0_.meshes.begin(), lod0_.meshes.end(), [](const auto& mesh) {
            return BeginsWithIgnoreCase(mesh.name, "teeth_");
        });
        if (teeth == lod0_.meshes.end())
            return false;
        const auto weights = SculptDentalWeights(teeth->id, true);
        const auto ids = reader_->getVertexLayoutPositionIndices(teeth->id);
        std::fill(output, output + count, XMFLOAT2{});
        for (std::size_t i = 0; i < ids.size(); ++i)
            output[teeth->firstVertex + i] = weights.at(ids[i]);
        return true;
    }

    std::uint32_t ReadSculptSalivaDetails(SculptSalivaDetail* output, std::uint32_t capacity) const {
        if (SculptDentalArches().empty())
            return 0;
        const auto meshes = reader_->getMeshIndicesForLOD(0);
        const auto teeth = std::find_if(meshes.begin(), meshes.end(), [&](auto mesh) {
            return BeginsWithIgnoreCase(Text(reader_->getMeshName(mesh)), "teeth_") && reader_->getFaceCount(mesh) > 0;
        });
        if (teeth == meshes.end())
            return 0;
        auto isSaliva = [&](auto mesh) {
            return BeginsWithIgnoreCase(Text(reader_->getMeshName(mesh)), "saliva_") && reader_->getFaceCount(mesh) > 0;
        };
        std::uint32_t count = 0;
        for (auto mesh : meshes)
            if (isSaliva(mesh))
                count += reader_->getVertexPositionCount(mesh);
        if (!output || !count)
            return count;
        if (capacity != count)
            throw std::runtime_error("Saliva detail output does not match the LOD 0 geometry");
        const auto toothWeights = SculptDentalWeights(*teeth, true);
        const auto [source, triangles] = ReadHeadSurface(*teeth);
        for (auto mesh : meshes) {
            if (!isSaliva(mesh))
                continue;
            const auto points = ReadHeadSurface(mesh).first;
            const auto weights = SculptSalivaWeights(mesh, points, source, triangles, toothWeights, nullptr);
            for (std::uint32_t vertex = 0; vertex < points.size(); ++vertex) {
                const auto p = points[vertex] * .01f;
                *output++ = {{mesh, vertex}, {p.x, p.y, p.z}, weights[vertex]};
            }
        }
        return count;
    }

    void ReadSculptLidLinks(SculptLidLink* output, std::uint32_t count, headfit::Progress progress) const {
        if (body_ || !output || count != lod0_.vertexCount)
            throw std::runtime_error("Eyelid bindings require the LOD 0 face layout");
        std::fill(output, output + count, SculptLidLink{});
        const auto skin = ReadSkinLod(0, "head");
        const headfit::Surface surface(skin.positions, skin.triangles, progress);
        const auto centres = SculptEyeCentres();
        for (const auto& mesh : lod0_.meshes) {
            if (!IsSculptLidMesh(mesh.name))
                continue;
            const auto links = SculptLidLinks(mesh.id, surface, centres, progress);
            const auto ids = reader_->getVertexLayoutPositionIndices(mesh.id);
            for (std::size_t i = 0; i < ids.size(); ++i)
                output[mesh.firstVertex + i] = links.at(ids[i]);
        }
    }

    std::uint32_t ReadSculptEyeDetails(SculptEyeDetail* output, std::uint32_t capacity, headfit::Progress progress) const {
        if (body_ || !joints_.count("FACIAL_L_Eye") || !joints_.count("FACIAL_R_Eye"))
            return 0;
        using namespace headfit;
        const auto meshes = reader_->getMeshIndicesForLOD(0);
        std::uint32_t count = 0;
        for (const auto mesh : meshes) {
            const auto name = Text(reader_->getMeshName(mesh));
            if (IsSculptHiddenEyeDetail(name))
                count += reader_->getVertexPositionCount(mesh);
        }
        if (!output || !count)
            return count;
        if (capacity != count)
            throw std::runtime_error("Eye detail output does not match the LOD 0 geometry");
        const auto skin = ReadSkinLod(0, "head");
        const Surface surface(skin.positions, skin.triangles, progress);
        const auto centres = SculptEyeCentres();
        for (const auto mesh : meshes) {
            const auto name = Text(reader_->getMeshName(mesh));
            const bool shell = BeginsWithIgnoreCase(name, "eyeshell_");
            if (!IsSculptHiddenEyeDetail(name))
                continue;
            const auto links = shell ? std::vector<SculptLidLink>{} : SculptLidLinks(mesh, surface, centres, progress);
            for (std::uint32_t raw = 0; raw < reader_->getVertexPositionCount(mesh); ++raw) {
                const auto point = CanonicalCm(Vector(reader_->getVertexPosition(mesh, raw)));
                *output++ = {{mesh, raw}, {point.x * .01f, point.y * .01f, point.z * .01f},
                    shell ? SculptLidLink{} : links[raw], shell ? SculptEyeSide(point, centres) : -1};
            }
        }
        return count;
    }

    void EvaluateCharacter(Document& body, const BodyPose& pose, const float* values, std::uint32_t count,
        Vertex* headVertices, std::uint32_t headCapacity, Vertex* bodyVertices, std::uint32_t bodyCapacity,
        XMFLOAT4X4* facePalette = nullptr, std::uint32_t faceJoints = 0,
        XMFLOAT4X4* bodyPalette = nullptr, std::uint32_t bodyJoints = 0,
        std::uint16_t faceLod = 0, std::uint16_t bodyLod = 0, bool rawAnimation = false,
        const XMFLOAT4X4* bodyAnimation = nullptr, std::uint32_t animationJoints = 0, LiveHeadTilt tilt = {}) {
        if (body_ || !body.body_)
            throw std::runtime_error("Character preview needs a face DNA and an independent body DNA");
        const auto& faceGeometry = Geometry(faceLod);
        const auto& bodyGeometry = body.Geometry(bodyLod);
        CheckPalette(facePalette, faceJoints);
        body.CheckPalette(bodyPalette, bodyJoints);
        auto faceSkin = ComputeSkin(values, count, nullptr, faceLod, rawAnimation);
        auto bodySkin = bodyAnimation ? body.ReadCanonicalAnimation(bodyAnimation, animationJoints, bodyLod) :
            body.ComputeSkin(nullptr, 0, &pose, bodyLod, false, tilt);
        auto bodyToFace = body.CanonicalMatrix() * XMMatrixInverse(nullptr, CanonicalMatrix());
        auto faceToBody = XMMatrixInverse(nullptr, bodyToFace);
        std::vector<int> linked(parents_.size(), -1);
        for (auto joint : order_) {
            auto found = body.joints_.find(Text(reader_->getJointName(joint)));
            if (found != body.joints_.end())
                linked[joint] = found->second;
            else if (parents_[joint] != joint)
                linked[joint] = linked[parents_[joint]];
            if (linked[joint] >= 0)
                faceSkin[joint] = faceSkin[joint] * faceToBody * bodySkin[linked[joint]] * bodyToFace;
        }
        DrawSkinned(faceGeometry, faceSkin, headVertices, headCapacity);
        body.DrawSkinned(bodyGeometry, bodySkin, bodyVertices, bodyCapacity);
        CopyPalette(faceSkin, facePalette);
        body.CopyPalette(bodySkin, bodyPalette);
    }

    void DrawSkinned(const PreviewGeometry& geometry, const std::vector<XMMATRIX>& skin,
        Vertex* vertices, std::uint32_t capacity) const {
        if (!vertices || capacity != geometry.vertexCount)
            throw std::runtime_error("DNA preview buffer size mismatch");
        const auto blendShapes = instance_->getBlendShapeOutputs();
        for (const auto& mesh : geometry.meshes)
            PoseMesh(mesh, skin, blendShapes, vertices + mesh.firstVertex);
    }

    std::vector<XMMATRIX> ComputeSkin(const float* values, std::uint32_t count, const BodyPose* pose,
        std::uint16_t lod, bool rawAnimation = false, LiveHeadTilt tilt = {}) {
        instance_->setLOD(lod);
        if (rawAnimation) {
            auto raw = instance_->getRawControlValues();
            if (body_ || !values || count != raw.size() || count != rawAnimationDefaults_.size())
                throw std::runtime_error("DNA animation curve buffer size mismatch");
            for (std::size_t i = 0; i < raw.size(); ++i) {
                if (!std::isfinite(values[i]))
                    throw std::runtime_error("DNA animation curve value must be finite");
                raw[i] = rawAnimationDefaults_[i] < 0 ? std::clamp(values[i], 0.0f, 1.0f) : rawAnimationDefaults_[i];
            }
        } else {
            if ((!values && count) || count != reader_->getGUIControlCount())
                throw std::runtime_error("DNA preview control buffer size mismatch");
            auto gui = instance_->getGUIControlValues();
            for (std::uint16_t i = 0; i < gui.size(); ++i) {
                if (!std::isfinite(values[i]))
                    throw std::runtime_error("DNA controller value must be finite");
                gui[i] = std::clamp(values[i], ranges_[i].first, ranges_[i].second);
            }
            if (!body_)
                rig_->mapGUIToRawControls(instance_.get());
        }
        if (!body_)
            rig_->calculate(instance_.get());
        return SkinMatrices(*instance_, pose, tilt);
    }

    std::vector<XMMATRIX> SkinMatrices(const rl4::RigInstance& instance, const BodyPose* pose,
        LiveHeadTilt tilt, const std::vector<XMMATRIX>* action = nullptr) const {
        auto neutral = rig_->getNeutralJointValues();
        auto delta = instance.getJointOutputs();
        if (!body_ && delta.size() != neutral.size())
            throw std::runtime_error("DNA joint output size mismatch");

        std::vector<XMMATRIX> world(parents_.size()), skin(parents_.size());
        const auto bodyRotations = pose ? BodyRotations(*pose, tilt) : std::vector<XMMATRIX>{};
        const auto& rotations = action ? *action : bodyRotations;
        for (auto joint : order_) {
            auto local = JointMatrix(neutral.data() + joint * 10, body_ ? nullptr : delta.data() + joint * 10);
            if (!rotations.empty()) {
                auto translation = local.r[3];
                local.r[3] = XMVectorSet(0, 0, 0, 1);
                local = local * rotations[joint];
                local.r[3] = translation;
            }
            world[joint] = parents_[joint] == joint ? local : local * world[parents_[joint]];
            skin[joint] = inverseBind_[joint] * world[joint];
        }
        return skin;
    }

    void Indices(std::uint32_t* output, std::uint32_t count, std::uint16_t lod = 0) const {
        const auto& geometry = Geometry(lod);
        if (!output || count != geometry.indexCount)
            throw std::runtime_error("DNA index buffer size mismatch");
        for (const auto& mesh : geometry.meshes)
            for (std::size_t i = 0; i < mesh.indices.size(); ++i)
                output[mesh.firstIndex + i] = mesh.firstVertex + mesh.indices[i];
    }

    void Export(const Path& temporary) const {
        auto path = temporary.u8string();
        auto stream = rl4::makeScoped<rl4::FileStream>(path.c_str(),
            rl4::FileStream::AccessMode::Write, rl4::FileStream::OpenMode::Binary);
        auto writer = rl4::makeScoped<rl4::BinaryStreamWriter>(stream.get());
        writer->setFrom(reader_.get(), dna::DataLayer::All, dna::UnknownLayerPolicy::Preserve);
        CheckStatus("Copy DNA layers");
        writer->write();
        CheckStatus("Write DNA");
        const auto size = std::filesystem::file_size(temporary);
        if (size < 7 || size > FileLimit)
            throw std::runtime_error("DNA export is incomplete or exceeds the supported file budget");
    }

    void ApplySampledHeadDelta(const std::uint8_t* payload, std::uint32_t length, float scale,
        const Path& temporary, headfit::Progress progress) const {
        constexpr std::uint32_t magic = 0x52464448u;
        constexpr std::uint16_t samples = 5;
        constexpr std::size_t headerSize = 12;
        if (body_ || !payload || length < headerSize || length > 16 * 1024 * 1024 ||
            !std::isfinite(scale) || scale < 0 || scale > 1)
            throw std::runtime_error("Invalid sampled head Global Delta input");
        const auto meshes = reader_->getMeshCount(), joints = reader_->getJointCount();
        const auto dataStart = headerSize + meshes * sizeof(std::uint32_t);
        if (length < dataStart || ReadResidualValue<std::uint32_t>(payload, 0) != magic ||
            ReadResidualValue<std::uint16_t>(payload, 4) != 1 || ReadResidualValue<std::uint16_t>(payload, 6) != samples ||
            ReadResidualValue<std::uint16_t>(payload, 8) != meshes || ReadResidualValue<std::uint16_t>(payload, 10) != joints)
            throw std::runtime_error("Sampled Global Delta is incompatible with this head DNA");

        std::size_t vectorsPerSample = joints;
        for (std::uint16_t mesh = 0; mesh < meshes; ++mesh) {
            const auto count = reader_->getVertexPositionCount(mesh);
            if (ReadResidualValue<std::uint32_t>(payload, headerSize + mesh * sizeof(std::uint32_t)) != count)
                throw std::runtime_error("Sampled Global Delta mesh topology differs from this head DNA");
            vectorsPerSample += count;
        }
        const std::size_t stride = vectorsPerSample * sizeof(dna::Position);
        if (dataStart + samples * stride != length)
            throw std::runtime_error("Sampled Global Delta payload is incomplete or has trailing data");

        const float sample = scale * (samples - 1);
        const auto first = static_cast<std::uint16_t>(sample);
        const auto second = std::min<std::uint16_t>(first + 1, samples - 1);
        const float fraction = sample - first;
        std::size_t offset = 0;
        const auto next = [&](const auto& current) {
            const auto a = ReadResidualValue<dna::Position>(payload, dataStart + first * stride + offset);
            const auto b = ReadResidualValue<dna::Position>(payload, dataStart + second * stride + offset);
            offset += sizeof(dna::Position);
            const dna::Position point{a.x + (b.x - a.x) * fraction, a.y + (b.y - a.y) * fraction,
                a.z + (b.z - a.z) * fraction};
            const auto distance = headfit::Length(headfit::Vec{point.x - current.x, point.y - current.y, point.z - current.z});
            if (!std::isfinite(distance) || distance * unit_ > .10f)
                throw std::runtime_error("Sampled Global Delta contains an invalid or unrelated position");
            return point;
        };

        headfit::Check(progress, 10);
        auto path = temporary.u8string();
        auto stream = rl4::makeScoped<rl4::FileStream>(path.c_str(),
            rl4::FileStream::AccessMode::Write, rl4::FileStream::OpenMode::Binary);
        auto writer = rl4::makeScoped<rl4::BinaryStreamWriter>(stream.get());
        writer->setFrom(reader_.get(), dna::DataLayer::All, dna::UnknownLayerPolicy::Preserve);
        CheckStatus("Copy DNA layers before applying Global Delta");
        for (std::uint16_t mesh = 0; mesh < meshes; ++mesh) {
            headfit::Check(progress, 15 + 65 * mesh / meshes);
            std::vector<dna::Position> positions(reader_->getVertexPositionCount(mesh));
            for (std::uint32_t vertex = 0; vertex < positions.size(); ++vertex) {
                if ((vertex & 1023) == 0)
                    headfit::Check(progress);
                positions[vertex] = next(reader_->getVertexPosition(mesh, vertex));
            }
            if (!positions.empty())
                writer->setVertexPositions(mesh, positions.data(), static_cast<std::uint32_t>(positions.size()));
        }
        std::vector<dna::Vector3> translations(joints);
        for (std::uint16_t joint = 0; joint < joints; ++joint) {
            const auto point = next(reader_->getNeutralJointTranslation(joint));
            translations[joint] = {point.x, point.y, point.z};
        }
        writer->setNeutralJointTranslations(translations.data(), joints);
        headfit::Check(progress, 85);
        writer->write();
        CheckStatus("Write DNA with sampled Global Delta");
        if (const auto size = std::filesystem::file_size(temporary); size < 7 || size > FileLimit)
            throw std::runtime_error("Global Delta output DNA is incomplete or exceeds the supported file budget");
    }

    void FitHead(const Path& bindingPath, const HeadInput& input, const Path& temporary) const {
        auto bindingStream = rl4::makeScoped<rl4::FileStream>(InputPath(bindingPath).c_str(),
            rl4::FileStream::AccessMode::Read, rl4::FileStream::OpenMode::Binary);
        auto binding = rl4::makeScoped<rl4::BinaryStreamReader>(bindingStream.get(),
            dna::DataLayer::All, dna::UnknownLayerPolicy::Preserve, std::uint16_t{0}, std::uint16_t{0});
        binding->read();
        CheckStatus("Read paired DNA");
        if (binding->getLODCount() != 1 || binding->getTranslationUnit() != dna::TranslationUnit::cm ||
            binding->getTranslationUnit() != reader_->getTranslationUnit() ||
            binding->getCoordinateSystem() != reader_->getCoordinateSystem() ||
            binding->getFaceWindingOrder() != reader_->getFaceWindingOrder() ||
            binding->getGUIControlCount() != reader_->getGUIControlCount() ||
            binding->getRawControlCount() != reader_->getRawControlCount())
            throw std::runtime_error("Paired DNA does not match the template space or face rig definition");
        for (std::uint16_t i = 0; i < binding->getGUIControlCount(); ++i)
            if (binding->getGUIControlName(i) != reader_->getGUIControlName(i))
                throw std::runtime_error("Paired DNA GUI controls differ from the template");
        for (std::uint16_t i = 0; i < binding->getRawControlCount(); ++i)
            if (binding->getRawControlName(i) != reader_->getRawControlName(i))
                throw std::runtime_error("Paired DNA raw controls differ from the template");

        std::unordered_map<std::string, std::uint16_t> donors;
        for (auto id : reader_->getMeshIndicesForLOD(0))
            donors.emplace(Text(reader_->getMeshName(id)), id);
        auto donorHead = donors.find("head_lod0_mesh");
        if (donorHead == donors.end())
            throw std::runtime_error("The template has no head_lod0_mesh");
        ValidateHeadTopology(*reader_, donorHead->second, input);

        auto tree = ReadJointTree(*binding);
        rl4::Configuration configuration;
        configuration.rotationType = rl4::RotationType::Quaternions;
        auto bindingRig = rl4::makeScoped<rl4::RigLogic>(binding.get(), configuration);
        auto bindWorld = NeutralWorld(tree, bindingRig->getNeutralJointValues());
        std::unordered_map<std::string, std::uint16_t> targetJoints;
        for (std::uint16_t j = 0; j < binding->getJointCount(); ++j)
            if (!targetJoints.emplace(Text(binding->getJointName(j)), j).second)
                throw std::runtime_error("Paired DNA contains duplicate joint names");
        auto remap = std::vector<std::uint16_t>(reader_->getJointCount(), UINT16_MAX);
        std::vector<XMMATRIX> bindTransfer(remap.size());
        for (std::uint16_t j = 0; j < remap.size(); ++j) {
            auto found = targetJoints.find(Text(reader_->getJointName(j)));
            if (found == targetJoints.end())
                continue;
            auto target = found->second;
            if (reader_->getJointName(parents_[j]) != binding->getJointName(tree.parents[target]))
                throw std::runtime_error("Paired DNA joint hierarchy differs from the template");
            remap[j] = target;
            bindTransfer[j] = inverseBind_[j] * bindWorld[target];
        }

        auto outputPath = temporary.u8string();
        auto output = rl4::makeScoped<rl4::FileStream>(outputPath.c_str(),
            rl4::FileStream::AccessMode::Write, rl4::FileStream::OpenMode::Binary);
        auto writer = rl4::makeScoped<rl4::BinaryStreamWriter>(output.get());
        writer->setFrom(binding.get(), dna::DataLayer::All, dna::UnknownLayerPolicy::Preserve);
        CheckStatus("Copy paired DNA");
        std::vector<std::uint16_t> faceMeshes;
        std::vector<std::pair<std::uint16_t, std::uint16_t>> companionMeshes;
        std::uint16_t writtenHead = UINT16_MAX;
        std::uint16_t bodyPlaceholder = UINT16_MAX;
        for (auto target : binding->getMeshIndicesForLOD(0)) {
            auto name = Text(binding->getMeshName(target));
            auto source = donors.find(name);
            if (source == donors.end() && name == "body_lod0_mesh" &&
                binding->getVertexPositionCount(target) == 0 && binding->getBlendShapeTargetCount(target) == 0) {
                bodyPlaceholder = target;
                continue;
            }
            if (source == donors.end() || !SameShapeIndices(*reader_, source->second, *binding, target))
                throw std::runtime_error("Paired DNA mesh or blend shape layout differs: " + name);
            if (source->second == donorHead->second)
                writtenHead = target;
            else
                companionMeshes.emplace_back(source->second, target);
            faceMeshes.push_back(target);
        }
        if (writtenHead == UINT16_MAX)
            throw std::runtime_error("Paired DNA has no head_lod0_mesh");
        auto offset = FillMesh(*writer, donorHead->second, writtenHead, remap, bindTransfer, &input, XMVectorZero());
        for (auto [source, target] : companionMeshes)
            FillMesh(*writer, source, target, remap, bindTransfer, nullptr, offset);
        std::vector<dna::Vector3> translations(binding->getJointCount());
        for (std::uint16_t j = 0; j < translations.size(); ++j) {
            auto t = binding->getNeutralJointTranslation(j);
            if (tree.parents[j] == j) {
                t.x += XMVectorGetX(offset);
                t.y += XMVectorGetY(offset);
                t.z += XMVectorGetZ(offset);
            }
            translations[j] = t;
        }
        writer->setNeutralJointTranslations(translations.data(), static_cast<std::uint16_t>(translations.size()));
        if (bodyPlaceholder != UINT16_MAX) {
            if (bodyPlaceholder + 1 != binding->getMeshCount())
                throw std::runtime_error("The empty body entry must follow the face mesh definitions");
            for (std::uint16_t i = 0; i < binding->getMeshBlendShapeChannelMappingCount(); ++i)
                if (binding->getMeshBlendShapeChannelMapping(i).meshIndex == bodyPlaceholder)
                    throw std::runtime_error("The body entry has blend shape references");
            writer->deleteMesh(bodyPlaceholder);
            writer->clearMeshNames();
            for (std::uint16_t i = 0; i < bodyPlaceholder; ++i)
                writer->setMeshName(i, Text(binding->getMeshName(i)).c_str());
        }
        writer->clearMeshIndices();
        writer->clearLODMeshMappings();
        writer->setMeshIndices(0, faceMeshes.data(), static_cast<std::uint16_t>(faceMeshes.size()));
        writer->setLODMeshMapping(0, 0);
        writer->write();
        CheckStatus("Write adapted DNA");

        auto rereadStream = rl4::makeScoped<rl4::FileStream>(outputPath.c_str(),
            rl4::FileStream::AccessMode::Read, rl4::FileStream::OpenMode::Binary);
        auto reread = rl4::makeScoped<rl4::BinaryStreamReader>(rereadStream.get());
        reread->read();
        CheckStatus("Read adapted DNA back");
        if (reread->getLODCount() != 1 || reread->getVertexPositionCount(writtenHead) != input.vertexCount ||
            reread->getGUIControlCount() != binding->getGUIControlCount())
            throw std::runtime_error("Adapted DNA failed the readback geometry or control check");
        ValidateHeadTopology(*reread, writtenHead, input);
        for (std::uint32_t i = 0; i < input.vertexCount; ++i) {
            auto p = reread->getVertexPosition(writtenHead, i);
            auto q = input.positions[i];
            if (p.x != q.x || p.y != q.y || p.z != q.z)
                throw std::runtime_error("Adapted DNA did not preserve the indexed OBJ head positions");
        }
    }

    void FitGlb(const XMFLOAT3* vertices, std::uint32_t vertexCount, const std::uint32_t* indices,
        std::uint32_t indexCount, const Path& temporary, headfit::Progress progress, headfit::Stats& stats,
        headfit::Review* review = nullptr, const Document* referenceBody = nullptr,
        const Path* residualPath = nullptr, bool* residualWritten = nullptr) const {
        using namespace headfit;
        if (!vertices || !indices || vertexCount < 100 || vertexCount > 600'000 ||
            indexCount % 3 != 0 || indexCount < 900 || indexCount > 1'800'000)
            throw std::runtime_error("GLB fit requires a static head with 300 to 600,000 triangles and up to 600,000 vertices");
        Check(progress, 22);
        std::vector<Vec> target;
        target.reserve(vertexCount);
        for (std::uint32_t i = 0; i < vertexCount; ++i) {
            const auto& p = vertices[i];
            if (!std::isfinite(p.x) || !std::isfinite(p.y) || !std::isfinite(p.z))
                throw std::runtime_error("GLB contains a non-finite vertex");
            target.push_back({p.x, p.y, p.z});
        }
        auto targetTriangles = MainSurface(target, indices, indexCount, progress);

        auto head = HeadMesh();
        auto [source, triangles] = ReadHeadSurface(head);
        const auto count = reader_->getVertexPositionCount(head);

        std::vector<std::uint8_t> jointRegions(parents_.size());
        for (std::uint16_t j = 0; j < jointRegions.size(); ++j) {
            auto name = Text(reader_->getJointName(j));
            std::transform(name.begin(), name.end(), name.begin(),
                [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
            if (name.find("lid") != std::string::npos) jointRegions[j] |= 1;
            if (name.find("nose") != std::string::npos || name.find("nostril") != std::string::npos)
                jointRegions[j] |= 2;
            if (name.find("lip") != std::string::npos) jointRegions[j] |= 4;
        }
        std::vector<float> flexibility(count, 1);
        std::vector<std::uint8_t> regions(count);
        for (std::uint32_t i = 0; i < count; ++i) {
            auto joints = reader_->getSkinWeightsJointIndices(head, i);
            auto weights = reader_->getSkinWeightsValues(head, i);
            if (weights.size() != joints.size())
                throw std::runtime_error("Template skin influence counts differ");
            float protection = 0;
            std::array<float, 3> influence{};
            for (std::size_t k = 0; k < joints.size(); ++k) {
                if (joints[k] >= jointRegions.size() || !std::isfinite(weights[k]) || weights[k] < 0)
                    throw std::runtime_error("Template contains an invalid skin influence");
                auto regionMask = jointRegions[joints[k]];
                if (regionMask & (1 | 4))
                    protection += weights[k];
                for (std::size_t region = 0; region < influence.size(); ++region)
                    if (regionMask & (1u << region))
                        influence[region] += weights[k];
            }
            for (std::size_t region = 0; region < influence.size(); ++region)
                if (influence[region] >= 0.25f)
                    regions[i] |= static_cast<std::uint8_t>(1u << region);
            flexibility[i] = 1.0f - std::min(protection, 1.0f) * 0.52f;
        }
        std::optional<Warp> coarse;
        float collar = -INFINITY;
        std::vector<shoulderfit::SkinLod> lods;
        if (residualPath) {
            Check(progress);
            try {
                lods = ReadAuthoredHeadSkinLods(nullptr);
            } catch (const std::runtime_error&) {
                // Partial/older templates still support the existing fit.
            }
            Check(progress);
            for (const auto& lod : lods) {
                const auto boundary = shoulderfit::Boundary(lod.triangles);
                if (boundary.empty()) {
                    collar = -INFINITY;
                    break;
                }
                for (const auto& edge : boundary)
                    collar = std::max({collar, lod.positions[edge[0]].y, lod.positions[edge[1]].y});
            }
        }
        auto fit = Fit(source, triangles, std::move(target), targetTriangles, flexibility, regions, progress,
            std::isfinite(collar) ? &coarse : nullptr, collar);
        stats = fit.stats;
        if (review)
            *review = fit.review;
        WriteWarpedDna(fit.movement, temporary, progress);
        if (residualWritten)
            *residualWritten = false;
        if (!coarse || source.size() < glbresidual::WitnessCount || coarse->DerivativeBound() > 0.70f)
            return;
        for (const auto& lod : lods) {
            std::vector<Vec> output(lod.positions.size());
            if (!PreservesTriangles(lod.positions, lod.triangles, *coarse, output, progress) ||
                !PreservesTriangles(lod.positions, lod.triangles, fit.movement, output, progress))
                return;
        }

        glbresidual::Payload payload{reader_->getJointCount(), {}, std::move(*coarse), std::move(fit.movement), {}, {}, collar};
        const auto meshCount = reader_->getMeshCount();
        for (std::uint16_t mesh = 0; mesh < meshCount; ++mesh)
            payload.meshSizes.push_back(reader_->getVertexPositionCount(mesh));
        if (referenceBody)
            for (std::uint16_t joint = 0; joint < payload.joints; ++joint)
                if (referenceBody->joints_.find(Text(reader_->getJointName(joint))) != referenceBody->joints_.end())
                    payload.fixedJoints.push_back(joint);
        for (std::uint32_t i = 0; i < glbresidual::WitnessCount; ++i) {
            const auto vertex = static_cast<std::uint32_t>(i * (source.size() - 1) / (glbresidual::WitnessCount - 1));
            payload.witnesses.push_back({vertex, source[vertex]});
        }

        const auto bytes = glbresidual::Encode(payload);
        try {
            glbresidual::Decode(bytes.data(), bytes.size());
        } catch (const std::runtime_error&) {
            // Unsupported residual metadata leaves the full fit usable.
            return;
        }
        WriteGlbHeadResidual(*residualPath, bytes);
        *residualWritten = true;
    }

    void ApplyGlbHeadResidual(const std::uint8_t* bytes, std::uint32_t length, float value,
        const Path& temporary, headfit::Progress progress) const {
        using namespace headfit;
        if (body_ || !std::isfinite(value) || value < 0 || value > 1)
            throw std::runtime_error("GLB head residual amount must be between zero and one");
        const auto field = glbresidual::Decode(bytes, length);
        if (field.meshSizes.size() != reader_->getMeshCount() || field.joints != reader_->getJointCount())
            throw std::runtime_error("GLB head residual was captured for another full-fit DNA");
        for (std::uint16_t mesh = 0; mesh < field.meshSizes.size(); ++mesh)
            if (field.meshSizes[mesh] != reader_->getVertexPositionCount(mesh))
                throw std::runtime_error("GLB head residual mesh has another full-fit topology");
        const auto head = HeadMesh();
        for (auto witness : field.witnesses) {
            if (witness.index >= field.meshSizes[head] ||
                Length(field.FullPoint(witness.donor) -
                    CanonicalCm(Vector(reader_->getVertexPosition(head, witness.index)))) > 0.002f)
                throw std::runtime_error("GLB head residual does not match the reference full-fit geometry");
        }
        if (value == 1) {
            Check(progress);
            Export(temporary);
            return;
        }

        struct Movement {
            const glbresidual::Payload& field;
            float value;
            Vec At(Vec point) const { return field.Difference(point, value); }
        } movement{field, value};
        for (const auto& lod : ReadAuthoredHeadSkinLods(progress)) {
            std::vector<Vec> output(lod.positions.size());
            if (!PreservesTriangles(lod.positions, lod.triangles, movement, output, progress))
                throw std::runtime_error("GLB head residual would collapse an authored head LOD triangle");
        }
        // Keep both the bind positions and all corrective displacements of
        // protected collar vertices fixed in the full-fit coordinate frame.
        std::vector<std::vector<bool>> protectedVertices(field.meshSizes.size());
        for (std::uint16_t mesh = 0; mesh < field.meshSizes.size(); ++mesh)
            protectedVertices[mesh].resize(field.meshSizes[mesh]);
        auto vertexMovement = [&](std::uint16_t mesh, std::uint32_t vertex, Vec point, bool neutral) {
            if (neutral) {
                const auto donor = field.DonorPoint(point);
                protectedVertices[mesh][vertex] = donor.y <= field.collar;
                return protectedVertices[mesh][vertex] ? Vec{} :
                    (field.coarse.At(donor) - field.full.At(donor)) * ((1 - value) * field.scale);
            }
            return protectedVertices[mesh][vertex] ? Vec{} : movement.At(point);
        };
        auto jointMovement = [&](std::uint16_t joint, Vec point) {
            return std::binary_search(field.fixedJoints.begin(), field.fixedJoints.end(), joint) ? Vec{} : movement.At(point);
        };
        auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            return protectedVertices[mesh][vertex];
        };
        WriteMappedDna(vertexMovement, jointMovement, preserveNormal, temporary, progress);
    }

    float CorrectAnchors(const headfit::AnchorPair* pairs, std::uint32_t count,
        const Path& temporary, headfit::Progress progress) const {
        using namespace headfit;
        if (!pairs || !count || count > AnchorWarp::MaxCount)
            throw std::runtime_error("Select one to eight complete anchor pairs");
        Check(progress, 15);
        auto [source, triangles] = ReadHeadSurface(HeadMesh());
        Surface skin(source, triangles, progress);
        std::array<AnchorPair, AnchorWarp::MaxCount> cm;
        for (std::uint32_t i = 0; i < count; ++i) {
            cm[i] = {pairs[i].before * 100, pairs[i].target * 100};
            if (!std::isfinite(Dot(cm[i].before, cm[i].before)) ||
                !skin.Closest(cm[i].before, {}, 0.2f, -1.0f).found)
                throw std::runtime_error("An anchor is outside the fitted head skin");
        }

        Check(progress, 43);
        AnchorWarp field(cm.data(), count);
        std::vector<Vec> fitted(source.size());
        for (int attempt = 0; !PreservesTriangles(source, triangles, field, fitted, progress); ++attempt) {
            if (attempt == 7)
                throw std::runtime_error("Anchor correction would collapse a face polygon");
            field.Scale(0.85f);
        }
        if (field.factor < 0.05f)
            throw std::runtime_error("Anchor constraints conflict; check their positions");
        WriteWarpedDna(field, temporary, progress);
        return field.factor;
    }

    float FitBodyToLockedFace(const Document& face, const Path& output, headfit::Progress progress) const {
        using namespace headfit;
        Check(progress, 3);
        if (!body_ || face.body_ || reader_->getLODCount() != 4 || face.reader_->getLODCount() != 8)
            throw std::runtime_error("Locked face fitting requires an authored head and body pair");
        const auto faceLods = face.ReadAuthoredHeadSkinLods(progress);
        std::vector<std::vector<Vec>> vertexMoves(reader_->getMeshCount());
        float beforeMm = 0;
        for (std::uint16_t lod = 0; lod < 4; ++lod) {
            Check(progress, 45 + lod * 6);
            auto skin = ReadSkinLod(lod, "body");
            const auto count = shoulderfit::CollarCounts[lod * 2];
            const auto ring = neckfit::ClosedRing(skin, count);
            const auto original = bodyonly::Positions(skin, ring);
            const auto first = bodyonly::Positions(faceLods[lod * 2], neckfit::ClosedRing(faceLods[lod * 2], count));
            const auto second = bodyonly::Positions(faceLods[lod * 2 + 1], neckfit::ClosedRing(faceLods[lod * 2 + 1], count));
            const auto firstOrder = bodyonly::MatchOrder(original, first, progress);
            const auto secondOrder = bodyonly::MatchOrder(first, second, progress);
            auto& moves = vertexMoves[skin.mesh];
            moves.resize(skin.positions.size());
            skin.pinned.resize(skin.positions.size());
            std::vector<Vec> offsets;
            offsets.reserve(ring.size());
            for (std::size_t i = 0; i < ring.size(); ++i) {
                const auto index = firstOrder[i];
                const auto a = first[index], b = second[secondOrder[index]];
                if (!(Length(a - b) <= .055f))
                    throw std::runtime_error("Both locked head LODs must accept one body collar");
                const auto offset = (a + b) * .5f - original[i];
                if (!(Length(offset) <= bodyonly::MaximumResidualCm))
                    throw std::runtime_error("Locked face collar exceeds the safe body fitting range");
                beforeMm = std::max(beforeMm, Length(offset) * 10);
                offsets.push_back(offset);
                moves[ring[i]] = offset;
                skin.pinned[ring[i]] = true;
            }
            const auto distances = shoulderfit::DistancesFromCollar(skin, progress);
            bodyonly::ApplyResidual(skin, original, offsets, distances, 12.f, moves, progress);
            bodyonly::Validate(skin, moves, progress);
        }

        const auto bodyTree = ReadJointTree(*reader_), faceTree = ReadJointTree(*face.reader_);
        const auto bodyWorld = NeutralWorld(bodyTree, rig_->getNeutralJointValues());
        const auto faceWorld = NeutralWorld(faceTree, face.rig_->getNeutralJointValues());
        std::vector<Vec> jointMoves(bodyTree.parents.size());
        for (const auto name : {"neck_01", "neck_02", "head"}) {
            const auto bodyIndex = RequireJoint(name), faceIndex = face.RequireJoint(name);
            jointMoves[bodyIndex] = face.CanonicalCm(faceWorld[faceIndex].r[3]) - CanonicalCm(bodyWorld[bodyIndex].r[3]);
            if (!(Length(jointMoves[bodyIndex]) <= bodyonly::MaximumResidualCm))
                throw std::runtime_error("Locked face joint displacement exceeds the safe body fitting range");
        }
        for (auto joint : bodyTree.order) {
            const auto parent = bodyTree.parents[joint];
            if (joint == parent) continue;
            const auto name = Text(reader_->getJointName(joint));
            if (name != "neck_01" && name != "neck_02" && name != "head")
                jointMoves[joint] = jointMoves[parent];
        }
        auto vertex = [&](std::uint16_t mesh, std::uint32_t index, Vec, bool) {
            return vertexMoves[mesh].empty() ? Vec{} : vertexMoves[mesh][index];
        };
        auto joint = [&](std::uint16_t index, Vec) { return jointMoves[index]; };
        auto normal = [&](std::uint16_t mesh, std::uint32_t index) {
            const auto move = vertex(mesh, index, {}, true);
            return Dot(move, move) == 0;
        };
        WriteMappedDna<false, true>(vertex, joint, normal, output, progress);
        Check(progress, 100);
        return beforeMm;
    }

    float SolveFaceContours(const void* constraints, std::uint32_t count, float maximumScale,
        const Path& output, headfit::Progress progress) const {
        using namespace headfit;
        struct Constraint { std::int32_t vertex; Vec movement; };
        static_assert(sizeof(Constraint) == 16);
        if (!constraints || count < 9 || count > 512 || !(maximumScale > 0 && maximumScale <= 1))
            throw std::runtime_error("Face contour correction needs 9 to 512 bounded vertex constraints");
        std::vector<XMFLOAT3> raw(24049);
        std::uint32_t polygons = 0;
        std::uint64_t signature = 0;
        if (MeasurementMesh(raw.data(), static_cast<std::uint32_t>(raw.size()), &polygons, &signature) != raw.size() ||
            polygons != 24002 || signature != 11501115153506418791ull)
            throw std::runtime_error("Face contours require the authored MetaHuman 5.8 face topology");
        const auto lods = ReadAuthoredHeadSkinLods(progress);
        const auto& primary = lods.front();
        struct Field {
            std::vector<Vec> centers, weights;
            float scale, collarTop;
            static float Kernel(Vec delta) {
                constexpr float radius = 1.2f;
                const float square = Dot(delta, delta);
                if (square >= radius * radius) return 0;
                const float t = std::sqrt(square) / radius, u = 1 - t;
                return u * u * u * u * (1 + 4 * t);
            }
            Vec At(Vec point) const {
                if (point.y <= collarTop) return {};
                Vec result{};
                for (std::size_t i = 0; i < centers.size(); ++i)
                    result += weights[i] * Kernel(point - centers[i]);
                return result * scale;
            }
        } field{{}, {}, maximumScale, -INFINITY};
        std::vector<std::vector<bool>> collars(reader_->getMeshCount());
        for (std::size_t index = 0; index < lods.size(); ++index) {
            Check(progress);
            const auto& lod = lods[index];
            const auto ring = neckfit::ClosedRing(lod, shoulderfit::CollarCounts[index]);
            auto& mask = collars[lod.mesh];
            mask.resize(lod.positions.size());
            for (const auto vertex : ring) {
                field.collarTop = std::max(field.collarTop, lod.positions[vertex].y);
                mask[vertex] = true;
            }
        }

        const auto* points = static_cast<const Constraint*>(constraints);
        std::vector<Vec> goals;
        std::vector<bool> pinned, visited(primary.positions.size());
        for (std::uint32_t i = 0; i < count; ++i) {
            const auto& point = points[i];
            const auto move = point.movement * 100;
            if (point.vertex < 0 || static_cast<std::size_t>(point.vertex) >= visited.size() ||
                visited[point.vertex] || !std::isfinite(Dot(move, move)) || Length(move) > .7f)
                throw std::runtime_error("A contour constraint is invalid or requests more than 7 mm");
            const bool fixed = Dot(move, move) <= 1e-12f;
            const auto center = primary.positions[point.vertex];
            if (!fixed && center.y - field.collarTop <= 2.4f)
                throw std::runtime_error("A face contour constraint reaches the protected neck");
            visited[point.vertex] = true;
            field.centers.push_back(center);
            goals.push_back(move);
            pinned.push_back(fixed);
        }
        if (std::all_of(pinned.begin(), pinned.end(), [](bool fixed) { return fixed; }))
            throw std::runtime_error("No contour point requests a measurable displacement");

        // The compact field uses a small ridge for moving targets and a numerical nugget for pins.
        Check(progress, 48);
        std::vector<double> lower(static_cast<std::size_t>(count) * count);
        auto at = [&](std::size_t row, std::size_t column) -> double& { return lower[row * count + column]; };
        for (std::size_t row = 0; row < count; ++row) {
            if ((row & 15) == 0) Check(progress);
            for (std::size_t column = 0; column <= row; ++column) {
                double value = Field::Kernel(field.centers[row] - field.centers[column]);
                for (std::size_t i = 0; i < column; ++i) value -= at(row, i) * at(column, i);
                if (row == column) {
                    value += pinned[row] ? 1e-6 : .001;
                    if (!(value > 0)) throw std::runtime_error("Face contour constraints are not numerically distinct");
                    at(row, column) = std::sqrt(value);
                } else {
                    at(row, column) = value / at(column, column);
                }
            }
        }
        std::vector<Vec> solved(count);
        for (std::size_t row = 0; row < count; ++row) {
            auto value = goals[row];
            for (std::size_t i = 0; i < row; ++i) value = value - solved[i] * static_cast<float>(at(row, i));
            solved[row] = value / static_cast<float>(at(row, row));
        }
        field.weights.resize(count);
        for (std::size_t row = count; row-- > 0;) {
            auto value = solved[row];
            for (std::size_t i = row + 1; i < count; ++i) value = value - field.weights[i] * static_cast<float>(at(i, row));
            field.weights[row] = value / static_cast<float>(at(row, row));
            if (!std::isfinite(Dot(field.weights[row], field.weights[row])))
                throw std::runtime_error("Face contour field could not be solved");
        }

        Check(progress, 59);
        auto valid = [&] {
            for (std::size_t i = 0; i < count; ++i)
                if (pinned[i] && Length(field.At(field.centers[i])) >= .02f)
                    return false;
            for (const auto& lod : lods) {
                std::vector<Vec> changed(lod.positions.size());
                if (!PreservesTriangles(lod.positions, lod.triangles, field, changed, progress))
                    return false;
            }
            return true;
        };
        while (!valid()) {
            Check(progress);
            field.scale *= .85f;
            if (field.scale < .2f)
                throw std::runtime_error("Face contour correction would flip or collapse a skin triangle");
        }
        auto vertexMovement = [&](std::uint16_t mesh, std::uint32_t vertex, Vec point, bool) {
            return collars[mesh].empty() || collars[mesh][vertex] ? Vec{} : field.At(point);
        };
        auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            const auto point = CanonicalCm(Vector(reader_->getVertexPosition(mesh, vertex)));
            const auto move = vertexMovement(mesh, vertex, point, true);
            return Dot(move, move) == 0;
        };
        auto preserveBind = [](std::uint16_t, Vec) { return Vec{}; };
        WriteMappedDna(vertexMovement, preserveBind, preserveNormal, output, progress);
        return field.scale;
    }


    void FitBodySeam(const headfit::AnchorPair* pairs, std::uint32_t count,
        const Path& temporary, headfit::Progress progress) const {
        using namespace headfit;
        if (!body_ || !pairs || count < 8 || count > 512)
            throw std::runtime_error("Body seam fit requires a compatible body DNA and a closed seam");
        auto lod = reader_->getMeshIndicesForLOD(0);
        auto mesh = std::find_if(lod.begin(), lod.end(), [&](auto id) {
            return Text(reader_->getMeshName(id)) == "body_lod0_mesh";
        });
        auto [source, triangles] = ReadHeadSurface(*mesh);
        std::vector<AnchorPair> cm;
        cm.reserve(count);
        for (std::uint32_t i = 0; i < count; ++i) {
            const AnchorPair pair{pairs[i].before * 100, pairs[i].target * 100};
            if (!std::isfinite(Dot(pair.before, pair.before)) || !std::isfinite(Dot(pair.target, pair.target)) ||
                Length(pair.target - pair.before) > 3.0f)
                throw std::runtime_error("Head and body seam positions are incompatible");
            cm.push_back(pair);
        }
        Check(progress, 45);
        BodySeamWarp field(std::move(cm));
        std::vector<Vec> fitted(source.size());
        if (!PreservesTriangles(source, triangles, field, fitted, progress))
            throw std::runtime_error("Body seam fit would distort the collar triangles");
        WriteWarpedDna(field, temporary, progress);
    }

    void FitBodyProportions(const BodyFrame& reference, const BodyFrame& target,
        const Path& temporary, headfit::Progress progress) const {
        using namespace headfit;
        if (!body_)
            throw std::runtime_error("Body proportion fitting requires an independent body DNA");
        const BodyProportionWarp field(reference, target);
        auto lod = reader_->getMeshIndicesForLOD(0);
        auto mesh = std::find_if(lod.begin(), lod.end(), [&](auto id) {
            return Text(reader_->getMeshName(id)) == "body_lod0_mesh";
        });
        auto [source, triangles] = ReadHeadSurface(*mesh);
        std::vector<Vec> fitted(source.size());
        if (!PreservesTriangles(source, triangles, field, fitted, progress))
            throw std::runtime_error("Body proportions would flip or collapse template triangles; verify the A pose");
        WriteWarpedDna(field, temporary, progress);
    }

    bodyparams::Measurements MeasureBodyParameters(float headTopMeters, float collarBottomMeters,
        headfit::Progress progress) const {
        headfit::Check(progress, 8);
        auto [source, triangles] = ReadHeadSurface(BodyMesh());
        auto profile = BodyParameterProfile(headTopMeters, collarBottomMeters, source, triangles, progress);
        headfit::Check(progress, 100);
        return profile.Values();
    }

    std::unique_ptr<BodyWarpPredictor> CreateBodyWarpPredictor(float headTopMeters, float collarBottomMeters,
        std::uint32_t count, headfit::Progress progress, const XMFLOAT3* rebased = nullptr) const {
        const auto mesh = BodyMesh();
        const auto vertexCount = reader_->getVertexPositionCount(mesh);
        if (!vertexCount || count != vertexCount)
            throw std::runtime_error("Body prediction requires a matching source mesh vertex count");
        headfit::Check(progress, 8);
        auto [source, triangles] = ReadHeadSurface(mesh);
        std::vector<dna::Position> raw(vertexCount);
        for (std::uint32_t vertex = 0; vertex < vertexCount; ++vertex) {
            if ((vertex & 1023) == 0)
                headfit::Check(progress);
            if (rebased) {
                const auto& point = rebased[vertex];
                if (!std::isfinite(point.x) || !std::isfinite(point.y) || !std::isfinite(point.z))
                    throw std::runtime_error("Rebased body prediction requires finite vertex positions");
                raw[vertex] = {point.x, point.y, point.z};
                source[vertex] = CanonicalCm(Vector(raw[vertex]));
            } else {
                raw[vertex] = reader_->getVertexPosition(mesh, vertex);
            }
        }
        // Surface edits preserve the source joints. Rebuild the profile using their new LOD 0 surface.
        auto profile = BodyParameterProfile(headTopMeters, collarBottomMeters, source, triangles, progress);
        headfit::Check(progress, 100);
        return std::make_unique<BodyWarpPredictor>(std::move(profile), std::move(source), std::move(triangles),
            std::move(raw), XMMatrixTranspose(basis_), unit_ * 100);
    }

    std::unique_ptr<Document> EditBodyParameters(float headTopMeters, float collarBottomMeters, const bodyparams::Measurements& target,
        const Path& temporary, headfit::Progress progress, const bodyparams::ChestFrame* chest = nullptr, float chestScale = 0,
        const bodyparams::ThighFrame* thigh = nullptr, float thighScale = 0,
        const bodyparams::LegFrame* calf = nullptr, float calfScale = 0,
        const bodyparams::ForearmFrame* forearm = nullptr, float forearmScale = 0,
        const bodyparams::BicepFrame* bicep = nullptr, float bicepScale = 0,
        const bodyparams::WristFrame* wrist = nullptr, float wristScale = 0,
        const bodyparams::ElbowFrame* elbow = nullptr, float elbowScale = 0,
        const bodyparams::KneeFrame* knee = nullptr, float kneeScale = 0,
        const bodyparams::HandFrame* hand = nullptr, float handScale = 0,
        const bodyparams::UnderbustFrame* underbust = nullptr, float underbustScale = 0,
        const bodyparams::BustSpanFrame* bustSpan = nullptr, float bustSpanOffset = 0,
        const bodyparams::FrontInterscyeFrame* frontInterscye = nullptr, float frontInterscyeOffset = 0,
        const bodyparams::ShoulderApexFrame* shoulderApex = nullptr, float shoulderApexUp = 0, float shoulderApexForward = 0,
        bool inMemory = false, bodyparams::BicepEditProfile bicepProfile = bodyparams::BicepEditProfile::Standard) const {
        const bodyparams::Warp* checkedField = nullptr;
        using namespace headfit;
        if (!body_)
            throw std::runtime_error("Body parameter editing requires body DNA");
        auto stream = inMemory ? rl4::makeScoped<rl4::MemoryStream>() : pma::ScopedPtr<rl4::MemoryStream>{};
        const auto finish = [&](bool verifyPoses, bool verifyHands = false) -> std::unique_ptr<Document> {
            if (!stream) {
                if (verifyPoses)
                    ValidateWideBodyPoses(temporary, progress, false, verifyHands, checkedField);
                return nullptr;
            }
            stream->seek(0);
            auto candidate = std::make_unique<Document>(std::move(stream), true);
            if (verifyPoses)
                ValidateWideBodyPoses(*candidate, progress, false, verifyHands, checkedField);
            Check(progress, 100);
            return candidate;
        };
        Check(progress, 12);
        const auto primaryMesh = BodyMesh();
        auto [source, triangles] = ReadHeadSurface(primaryMesh);
        auto profile = BodyParameterProfile(headTopMeters, collarBottomMeters, source, triangles, progress);
        const bodyparams::Warp field(profile, target, chest, chestScale, thigh, thighScale, calf, calfScale,
            forearm, forearmScale, bicep, bicepScale, wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale,
            underbust, underbustScale, bustSpan, bustSpanOffset, frontInterscye, frontInterscyeOffset,
            shoulderApex, shoulderApexUp, shoulderApexForward, bicepProfile);
        if (field.UsesBroadUpperArmField())
            checkedField = &field;
        Check(progress, 48);
        std::vector<Vec> fitted(source.size());
        if (!PreservesTriangles(source, triangles, field, fitted, progress))
            throw std::runtime_error("Body parameters would flip or collapse skin triangles; reduce the requested change");
        field.ValidateLegClearance(source, triangles, fitted, progress);
        field.ValidateUpperArmClearance(source, triangles, fitted, progress, ArmSkinTrianglesIntersect);
        if (!field.HasSurfaceEdits()) {
            for (std::uint16_t lod = 1; lod < reader_->getLODCount(); ++lod) {
                Check(progress, 54 + 18 * lod / reader_->getLODCount());
                const auto skin = ReadSkinLod(lod, "body");
                fitted.resize(skin.positions.size());
                if (!PreservesTriangles(skin.positions, skin.triangles, field, fitted, progress))
                    throw std::runtime_error("Body parameters would flip or collapse a lower-LOD skin triangle");
            }
            if (stream)
                WriteWarpedDna(field, *stream, progress);
            else
                WriteWarpedDna(field, temporary, progress);
            return finish(field.RequiresCorePoseCheck());
        }

        if (reader_->getLODCount() != 4)
            throw std::runtime_error("Body surface adjustment requires four body skin LODs");
        std::vector<std::vector<bool>> collarVertices(reader_->getMeshCount());
        auto protectCollar = [&](std::uint16_t lod, std::uint16_t mesh, const std::vector<Vec>& positions,
            const std::vector<Triangle>& faces) {
            const auto boundary = shoulderfit::Boundary(faces);
            if (boundary.size() != shoulderfit::CollarCounts[lod * 2])
                throw std::runtime_error("Body surface adjustment requires the original collar at every body LOD");
            auto& pinned = collarVertices[mesh];
            pinned.resize(positions.size());
            for (const auto& edge : boundary) {
                for (auto vertex : edge) {
                    const auto move = field.SurfaceAt(positions[vertex]);
                    if (Dot(move, move) != 0)
                        throw std::runtime_error("Body surface adjustment would move the protected collar");
                    pinned[vertex] = true;
                }
            }
        };
        protectCollar(0, primaryMesh, source, triangles);
        for (std::uint16_t lod = 1; lod < reader_->getLODCount(); ++lod) {
            Check(progress, 57 + lod * 4);
            auto skin = ReadSkinLod(lod, "body");
            protectCollar(lod, skin.mesh, skin.positions, skin.triangles);
            fitted.resize(skin.positions.size());
            if (!PreservesTriangles(skin.positions, skin.triangles, field, fitted, progress))
                throw std::runtime_error("Body surface adjustment would flip or collapse a lower-LOD skin triangle");
            field.ValidateLegClearance(skin.positions, skin.triangles, fitted, progress);
            field.ValidateUpperArmClearance(skin.positions, skin.triangles, fitted, progress, ArmSkinTrianglesIntersect);
        }

        auto vertexMovement = [&](std::uint16_t, std::uint32_t, Vec point, bool) { return field.At(point); };
        // Circumference fields move the surface. The existing size field still drives the bones.
        auto jointMovement = [&](std::uint16_t, Vec point) { return field.AtJoint(point); };
        auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            const auto& pinned = collarVertices[mesh];
            return !pinned.empty() && pinned[vertex];
        };
        if (stream)
            WriteMappedDna(vertexMovement, jointMovement, preserveNormal, *stream, progress);
        else
            WriteMappedDna(vertexMovement, jointMovement, preserveNormal, temporary, progress);
        // Wider candidates can be valid at rest and fail under skinning. The former
        // envelopes now trigger an animation check instead of rejecting the edit.
        const bool wideSurface = std::abs(chestScale) > .04f || std::abs(thighScale) > .04f ||
            std::abs(calfScale) > .07f || std::abs(forearmScale) > .17f || std::abs(bicepScale) > .17f ||
            std::abs(wristScale) > .17f || std::abs(elbowScale) > .12f || std::abs(kneeScale) > .08f ||
            std::abs(underbustScale) > .027f || std::abs(bustSpanOffset) > .56f ||
            std::abs(frontInterscyeOffset) > .42f || std::hypot(shoulderApexUp, shoulderApexForward) > .99f;
        const bool checkHands = RequiresExpandedHandPoseCheck(handScale);
        return finish(field.RequiresCorePoseCheck() || wideSurface || checkHands, checkHands);
    }

    void ValidateWideBodyPoses(const Path& temporary, headfit::Progress progress, bool semantic = false,
        bool validateHands = false, const bodyparams::Warp* checkedField = nullptr) const {
        ValidateWideBodyPoses(Document(temporary, true), progress, semantic, validateHands, checkedField);
    }

    void ValidateWideBodyPoses(const Document& edited, headfit::Progress progress, bool semantic = false,
        bool validateHands = false, const bodyparams::Warp* checkedField = nullptr) const {
        using namespace headfit;
        constexpr BodyPose poses[]{
            {55, 35, 75, 65, 0, 0, 0}, {35, 48, 105, 105, 0, 0, 28},
            {65, 65, 0, 0, 0, 0, 0}, {20, 25, 45, 60, 100, 100, -28},
            {65, 65, 105, 105, 0, 0, 0}};
        auto originalInstance = rl4::makeScoped<rl4::RigInstance>(rig_.get());
        std::vector<shoulderfit::SkinLod> meshes;
        for (std::uint16_t lod = 0; lod < reader_->getLODCount(); ++lod)
            meshes.push_back(ReadSkinLod(lod, "body"));
        const auto validate = [&](const std::vector<XMMATRIX>& originalSkin, const std::vector<XMMATRIX>& editedSkin,
            const char* message, bool checkCollision = false) {
            for (const auto& mesh : meshes) {
                const auto before = PoseMeshPositions(mesh.mesh, originalSkin, {});
                const auto after = edited.PoseMeshPositions(mesh.mesh, editedSkin, {});
                const auto point = [](const XMFLOAT3& vertex) { return Vec{vertex.x, vertex.y, vertex.z} * 100; };
                if (checkCollision && checkedField) {
                    std::vector<Vec> beforePose, afterPose;
                    beforePose.reserve(before.size()); afterPose.reserve(after.size());
                    std::transform(before.begin(), before.end(), std::back_inserter(beforePose), point);
                    std::transform(after.begin(), after.end(), std::back_inserter(afterPose), point);
                    checkedField->ValidateUpperArmClearance(mesh.positions, mesh.triangles, afterPose,
                        progress, ArmSkinTrianglesIntersect, &beforePose);
                }
                for (std::size_t index = 0; index < mesh.triangles.size(); ++index) {
                    if ((index & 1023) == 0)
                        Check(progress);
                    const auto& triangle = mesh.triangles[index];
                    const auto normal = [&](const auto& vertices) {
                        const auto first = point(vertices[triangle[0]]);
                        return Cross(point(vertices[triangle[1]]) - first, point(vertices[triangle[2]]) - first);
                    };
                    const auto original = normal(before), changed = normal(after);
                    const float area = Length(original);
                    const float nextArea = Length(changed);
                    if (area > 1e-5f && (!std::isfinite(nextArea) || !(Dot(original, changed) > 0) || nextArea < area * .1f)) {
                        if (semantic)
                            throw SemanticShapeRejected(message);
                        throw std::runtime_error(message);
                    }
                }
            }
        };
        for (const auto& pose : poses) {
            Check(progress, 91);
            validate(SkinMatrices(*originalInstance, &pose, {}), edited.SkinMatrices(*edited.instance_, &pose, {}),
                "Wide body edit would reverse or collapse skin under joint flexion", true);
        }
        if (validateHands) {
            constexpr HandAction actions[] {
                {40}, {-40}, {0, 45, 55, 20, 18, 25}, {0, 60, 70, 35, 18, 25},
                {0, 70, 80, 45, 18, 25}, {25, 45, 55, 25, 15, 25}, {0, 0, 0, 0, 26, 30}, {0, 0, 0, 0, 0, 0, 13}
            };
            for (const auto& action : actions) {
                Check(progress, 94);
                const auto before = HandActionRotations(action);
                const auto after = edited.HandActionRotations(action);
                validate(SkinMatrices(*originalInstance, nullptr, {}, &before),
                    edited.SkinMatrices(*edited.instance_, nullptr, {}, &after),
                    "Hand circumference would reverse or collapse skin during wrist and finger motion");
            }
        }
    }

    void EditBodySemantic(const Path& directory, BodySemanticAxis axis, float amount, const Path& temporary,
        headfit::Progress progress) const {
        std::array<float, 3> amounts{};
        amounts[static_cast<std::size_t>(axis)] = amount;
        EditBodySemantics(directory, amounts, temporary, progress);
    }

    void EditBodySemantics(const Path& directory, const std::array<float, 3>& amounts, const Path& temporary,
        headfit::Progress progress) const {
        if (std::all_of(amounts.begin(), amounts.end(), [](float amount) { return amount == 0; })) {
            if (!body_)
                throw std::runtime_error("Body shape adjustment requires a body DNA");
            headfit::Check(progress);
            Export(temporary);
            return;
        }
        const auto path = temporary.u8string();
        auto stream = rl4::makeScoped<rl4::FileStream>(path.c_str(),
            rl4::FileStream::AccessMode::Write, rl4::FileStream::OpenMode::Binary);
        const bool wide = WriteBodySemantics(directory, amounts, *stream, progress);
        stream.reset();
        try {
            if (wide)
                ValidateWideBodyPoses(temporary, progress, true);
            headfit::Check(progress, 100);
        } catch (...) {
            std::error_code ignored;
            std::filesystem::remove(temporary, ignored);
            throw;
        }
    }

    std::unique_ptr<Document> CreateBodySemanticCandidate(const Path& directory,
        const std::array<float, 3>& amounts, headfit::Progress progress) const {
        auto stream = rl4::makeScoped<rl4::MemoryStream>();
        const bool wide = WriteBodySemantics(directory, amounts, *stream, progress);
        if (stream->size() < 7 || stream->size() > FileLimit)
            throw std::runtime_error("Body shape candidate exceeds the DNA file budget");
        stream->seek(0);
        auto candidate = std::make_unique<Document>(std::move(stream), true);
        if (wide)
            ValidateWideBodyPoses(*candidate, progress, true);
        headfit::Check(progress, 100);
        return candidate;
    }

private:
    bool WriteBodySemantics(const Path& directory, const std::array<float, 3>& amounts, rl4::BoundedIOStream& stream,
        headfit::Progress progress) const {
        using namespace headfit;
        if (!body_)
            throw std::runtime_error("Body shape adjustment requires a body DNA");
        std::array<std::size_t, 3> activeAxes{};
        std::size_t activeCount = 0;
        for (std::size_t axis = 0; axis < amounts.size(); ++axis) {
            if (!std::isfinite(amounts[axis]))
                throw std::runtime_error("Each body shape adjustment requires a finite relative change");
            if (amounts[axis] != 0)
                activeAxes[activeCount++] = axis;
        }
        if (activeCount == 0)
            throw std::runtime_error("A body shape candidate requires an active shape parameter");
        const auto sample = [&](const std::vector<float>& field, std::size_t count, std::size_t index, float feather) {
            const auto vectorAt = [&](std::size_t axis) {
                const auto offset = (axis * count + index) * 3;
                return Vec{field[offset], field[offset + 1], field[offset + 2]};
            };
            const auto first = activeAxes[0];
            // Match the previous multiplication order for every single-axis edit.
            if (activeCount == 1)
                return vectorAt(first) * (amounts[first] * feather);
            Vec delta = vectorAt(first) * amounts[first];
            for (std::size_t active = 1; active < activeCount; ++active) {
                const auto axis = activeAxes[active];
                delta += vectorAt(axis) * amounts[axis];
            }
            return delta * feather;
        };
        const dna::CoordinateSystem authored{dna::Direction::left, dna::Direction::up, dna::Direction::front};
        if (reader_->getLODCount() != 4 || reader_->getMeshCount() != 4 ||
            reader_->getTranslationUnit() != dna::TranslationUnit::cm || reader_->getCoordinateSystem() != authored ||
            reader_->getFaceWindingOrder() != dna::FaceWindingOrder::ccw)
            throw std::runtime_error("Body shape adjustment requires the authored four-LOD MetaHuman body topology and raw centimeter axes");
        Check(progress, 2);
        const auto manifestFile = directory / L"index.json";
        const auto manifestBytes = ReadSemanticBytes(manifestFile, std::filesystem::file_size(manifestFile));
        if (manifestBytes.size() > 64 * 1024)
            throw std::runtime_error("Semantic atlas manifest exceeds the supported size");
        const auto manifest = Json::parse(manifestBytes);
        const auto evaluatedRadius = manifest.at("evaluated_radius").at("joint_mixed_validation_max_component").get<float>();
        if (manifest.at("schema") != "HumanDuck.SemanticDifferentialCandidate" || manifest.at("version") != 1 ||
            manifest.at("axes") != Json::array({"Masculine/Feminine", "Muscularity", "Fat"}) ||
            manifest.at("coordinate_space") != "raw DNA XYZ +Y up" ||
            !std::isfinite(evaluatedRadius) || evaluatedRadius < .35f ||
            manifest.at("collar_policy").at("vertex_feather_cm") != Json::array({.2, 8.0}) ||
            !manifest.at("lods").is_array() || manifest.at("lods").size() != 4)
            throw std::runtime_error("Semantic atlas contract does not match the supported local body model");

        const auto jointCount = reader_->getJointCount();
        std::string identity;
        for (std::uint16_t j = 0; j < jointCount; ++j)
            identity += std::to_string(j) + "," + Text(reader_->getJointName(j)) + "," +
                std::to_string(reader_->getJointParentIndex(j)) + "\n";
        if (manifest.at("joint_order").at("count").get<std::size_t>() != jointCount ||
            manifest.at("joint_order").at("sha256").get<std::string>() != SemanticSha256(identity.data(), identity.size()))
            throw std::runtime_error("Semantic atlas joint names, parents or order do not match this body DNA");
        const auto jointField = ReadSemanticBuffer<float>(directory, manifest.at("untapered_neutral_world_joint_delta"),
            "f32le", Json::array({3, jointCount, 3}), std::size_t(jointCount) * 9);
        auto tree = ReadJointTree(*reader_);
        std::vector<Vec> movement(jointCount);
        std::vector<bool> protectedBranch(jointCount);
        const auto neck = RequireJoint("neck_01"), head = RequireJoint("head");
        RequireJoint("root");
        RequireJoint("neck_02");
        for (auto j : tree.order) {
            const auto name = Text(reader_->getJointName(j));
            const auto parent = tree.parents[j];
            // All descendants of the neck and facial helper joints stay at the
            // original world position so unchanged face DNA keeps its binding.
            protectedBranch[j] = j == neck || j == head || name.rfind("neck_", 0) == 0 ||
                name.rfind("FACIAL_", 0) == 0 || (parent != j && protectedBranch[parent]);
            if (name != "root" && !protectedBranch[j])
                movement[j] = sample(jointField, jointCount, j, 1.0f);
        }
        std::vector<dna::Vector3> translations(jointCount);
        for (auto j : tree.order) {
            const auto parent = tree.parents[j];
            const auto delta = movement[j] - (parent == j ? Vec{} : movement[parent]);
            auto local = XMVectorSet(delta.x, delta.y, delta.z, 0);
            if (parent != j)
                local = XMVector3TransformNormal(local, inverseBind_[parent]);
            const auto original = reader_->getNeutralJointTranslation(j);
            translations[j] = {original.x + XMVectorGetX(local), original.y + XMVectorGetY(local),
                original.z + XMVectorGetZ(local)};
            const auto& translation = translations[j];
            if (!std::isfinite(translation.x) || !std::isfinite(translation.y) || !std::isfinite(translation.z))
                throw SemanticShapeRejected("Semantic body adjustment produced a nonfinite joint translation");
        }

        struct SemanticLod {
            std::uint16_t mesh;
            std::vector<dna::Position> positions;
            std::vector<bool> frozen;
        };
        std::vector<SemanticLod> lods;
        for (std::uint16_t lod = 0; lod < 4; ++lod) {
            Check(progress, 8 + 14 * lod);
            const auto& entry = manifest.at("lods").at(lod);
            if (entry.at("body_lod") != lod)
                throw std::runtime_error("Semantic atlas has an unexpected body LOD order");
            const auto name = "body_lod" + std::to_string(lod) + "_mesh";
            const auto indices = reader_->getMeshIndicesForLOD(lod);
            if (indices.size() != 1 || indices[0] >= reader_->getMeshCount() || Text(reader_->getMeshName(indices[0])) != name)
                throw std::runtime_error("Semantic body requires exactly one matching skin mesh at every LOD");
            const auto mesh = indices[0];
            const auto count = reader_->getVertexPositionCount(mesh);
            const auto& topology = entry.at("body_topology");
            if (!count || count > 100000 || reader_->getSkinWeightsCount(mesh) != count ||
                count != topology.at("vertex_count").get<std::uint32_t>() ||
                reader_->getFaceCount(mesh) != topology.at("polygon_count").get<std::uint32_t>() ||
                std::to_string(SemanticTopology(*reader_, mesh)) != topology.at("ordered_fnv1a_u64").get<std::string>())
                throw std::runtime_error("Semantic atlas ordered skin topology does not match body LOD" + std::to_string(lod));
            const auto field = ReadSemanticBuffer<float>(directory, entry.at("untapered_body_delta"), "f32le",
                Json::array({3, count, 3}), std::size_t(count) * 9);
            const auto collarCount = entry.at("collar_indices").at("element_count").get<std::size_t>();
            if (collarCount < 3 || collarCount > 256 || collarCount >= count)
                throw std::runtime_error("Semantic atlas has an invalid collar size");
            const auto collar = ReadSemanticBuffer<std::uint32_t>(directory, entry.at("collar_indices"), "u32le",
                Json::array({collarCount}), collarCount);
            std::vector<Vec> source(count), ring;
            std::vector<bool> collarMask(count);
            for (std::uint32_t i = 0; i < count; ++i) {
                const auto p = reader_->getVertexPosition(mesh, i);
                source[i] = {p.x, p.y, p.z};
                if (!std::isfinite(p.x) || !std::isfinite(p.y) || !std::isfinite(p.z))
                    throw std::runtime_error("Semantic source body contains a non-finite position");
            }
            for (const auto index : collar) {
                if (index >= count || collarMask[index])
                    throw std::runtime_error("Semantic atlas collar indices are invalid or duplicated");
                collarMask[index] = true;
                ring.push_back(source[index]);
            }
            SemanticLod candidate{mesh, std::vector<dna::Position>(count), std::vector<bool>(count)};
            for (std::uint32_t i = 0; i < count; ++i) {
                if ((i & 1023) == 0)
                    Check(progress);
                float distance = 8;
                for (const auto p : ring)
                    distance = std::min(distance, Length(source[i] - p));
                const float t = std::clamp((distance - .2f) / 7.8f, 0.0f, 1.0f);
                const float feather = t * t * (3 - 2 * t);
                candidate.frozen[i] = distance <= .2f;
                const auto next = source[i] + sample(field, count, i, feather);
                if (!std::isfinite(next.x) || !std::isfinite(next.y) || !std::isfinite(next.z))
                    throw SemanticShapeRejected("Semantic body adjustment produced a nonfinite skin position");
                candidate.positions[i] = {next.x, next.y, next.z};
            }
            ValidateSemanticTriangles(*reader_, mesh, candidate.positions, progress);
            lods.push_back(std::move(candidate));
        }
        Check(progress, 73);
        auto writer = rl4::makeScoped<rl4::BinaryStreamWriter>(&stream);
        writer->setFrom(reader_.get(), dna::DataLayer::All, dna::UnknownLayerPolicy::Preserve);
        CheckStatus("Copy source DNA and preserve body rig binding");
        writer->setNeutralJointTranslations(translations.data(), jointCount);
        for (const auto& lod : lods) {
            Check(progress, 78);
            writer->setVertexPositions(lod.mesh, lod.positions.data(), static_cast<std::uint32_t>(lod.positions.size()));
            auto normals = RebuildNormals(*reader_, lod.mesh, lod.positions);
            const auto positionIds = reader_->getVertexLayoutPositionIndices(lod.mesh);
            const auto normalIds = reader_->getVertexLayoutNormalIndices(lod.mesh);
            if (positionIds.size() != normalIds.size())
                throw std::runtime_error("Semantic body has an inconsistent normal layout");
            for (std::size_t i = 0; i < positionIds.size(); ++i) {
                if (positionIds[i] >= lod.frozen.size() || normalIds[i] >= normals.size())
                    throw std::runtime_error("Semantic body has an invalid normal layout index");
                if (lod.frozen[positionIds[i]])
                    normals[normalIds[i]] = reader_->getVertexNormal(lod.mesh, normalIds[i]);
            }
            writer->setVertexNormals(lod.mesh, normals.data(), static_cast<std::uint32_t>(normals.size()));
            // The authored differential is an additive map by raw vertex id.
            // Keeping corrective deltas makes the same displacement apply to
            // neutral and corrective positions, preserving source rig controls.
        }
        Check(progress, 91);
        writer->write();
        CheckStatus("Write body shape DNA");
        return std::any_of(amounts.begin(), amounts.end(), [evaluatedRadius](float amount) {
            return std::abs(amount) > evaluatedRadius;
        });
    }

public:
    void PlaceHead(float scale, const headfit::Vec& offset, const Path& temporary, headfit::Progress progress) const {
        if (body_ || !std::isfinite(scale) || scale < .60f || scale > 1.60f ||
            !std::isfinite(headfit::Dot(offset, offset)) || headfit::Length(offset) > 10)
            throw std::runtime_error("Head scale or placement is outside the supported range");
        WriteWarpedDna(HeadPlacement{scale, offset * 100}, temporary, progress);
    }

    std::unique_ptr<AcrossShoulderPredictor> CreateAcrossShoulderPredictor(std::uint32_t count,
        headfit::Progress progress, const shoulderfit::NeckFrame* neck = nullptr) const {
        if (body_ || count != MeasurementMesh(nullptr, 0, nullptr, nullptr))
            throw std::runtime_error("Across Shoulder prediction requires the original head mesh");
        auto field = BuildAcrossShoulderField(progress, neck);
        const auto mesh = field->Primary().mesh;
        std::vector<dna::Position> raw(count);
        for (std::uint32_t i = 0; i < count; ++i) {
            if ((i & 1023) == 0)
                headfit::Check(progress);
            raw[i] = reader_->getVertexPosition(mesh, i);
        }
        headfit::Check(progress, 100);
        return std::make_unique<AcrossShoulderPredictor>(std::move(field), std::move(raw),
            XMMatrixTranspose(basis_), unit_ * 100);
    }

    void EditAcrossShoulder(float amount, float riseMeters, const Path& temporary, headfit::Progress progress) const {
        using headfit::Vec;
        const auto rise = ShoulderRiseCm(riseMeters);
        if (amount == 0) {
            PlaceHead(1, {0, riseMeters, 0}, temporary, progress);
            return;
        }
        auto field = BuildAcrossShoulderField(progress);
        field->Validate(amount, progress);
        auto vertexMovement = [&](std::uint16_t mesh, std::uint32_t vertex, Vec point, bool neutral) {
            const auto offset = neutral ? field->AtNeutral(mesh, vertex) : field->At(mesh, vertex, point);
            return ShoulderDisplacement(offset, amount, rise);
        };
        auto jointMovement = [&](std::uint16_t, Vec) { return Vec{0, rise, 0}; };
        auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) { return field->PreserveNormal(mesh, vertex); };
        WriteMappedDna(vertexMovement, jointMovement, preserveNormal, temporary, progress);
    }

    void EditHeadSizes(float shoulderAmount, float riseMeters, const shoulderfit::NeckFrame* neck, float neckScale,
        const Path& temporary, headfit::Progress progress) const {
        if (neckScale == 0) {
            EditAcrossShoulder(shoulderAmount, riseMeters, temporary, progress);
            return;
        }
        if (!std::isfinite(neckScale) || neckScale <= -1)
            throw shoulderfit::Rejected("Neck circumference must retain a positive radial scale");
        if (!neck)
            throw shoulderfit::Rejected("Neck circumference requires a prepared contour frame");
        using headfit::Vec;
        const Vec lift{0, ShoulderRiseCm(riseMeters), 0};
        auto field = BuildAcrossShoulderField(progress, neck);
        field->Validate(shoulderAmount, progress, neckScale);
        auto vertexMovement = [&](std::uint16_t mesh, std::uint32_t vertex, Vec point, bool neutral) {
            return field->CombinedAt(mesh, vertex, point, neutral, shoulderAmount, neckScale) + lift;
        };
        auto jointMovement = [&](std::uint16_t, Vec) { return lift; };
        auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            return field->PreserveCombinedNormal(mesh, vertex, shoulderAmount);
        };
        WriteMappedDna<false, false, true>(vertexMovement, jointMovement, preserveNormal, temporary, progress);
        if (std::abs(neckScale) > .04f)
            ValidateWideNeckPose(temporary, progress);
    }

    void ValidateWideNeckPose(const Path& temporary, headfit::Progress progress) const {
        using namespace headfit;
        const Document edited(temporary, false);
        const auto lods = ReadAuthoredHeadSkinLods(progress);
        const auto originalPoses = ReadJawPoseSkinLods(lods, progress);
        const auto editedPoses = edited.ReadJawPoseSkinLods(lods, progress);
        for (std::size_t lod = 0; lod < lods.size(); ++lod) {
            auto compare = [&](const std::vector<Vec>& source, const std::vector<Vec>& changed) {
                for (std::size_t index = 0; index < lods[lod].triangles.size(); ++index) {
                    if ((index & 2047) == 0)
                        Check(progress);
                    const auto& [a, b, c] = lods[lod].triangles[index];
                    const auto before = Cross(source[b] - source[a], source[c] - source[a]);
                    const auto after = Cross(changed[b] - changed[a], changed[c] - changed[a]);
                    const float area = Length(before);
                    if (area > 1e-5f && (!(Dot(before, after) > 0) || Length(after) < area * .1f))
                        throw shoulderfit::Rejected("Wide neck circumference would reverse or collapse neck skin during jaw motion");
                }
            };
            compare(originalPoses[lod].neutral, editedPoses[lod].neutral);
            compare(originalPoses[lod].turned, editedPoses[lod].turned);
        }
    }

    void EditNeckLength(necklength::Frame frame, float offset, const Path& output, headfit::Progress progress) const {
        const auto toCanonical = [&](headfit::Vec value) {
            return CanonicalCm(XMVectorSet(value.x, value.y, value.z, 0));
        };
        frame.lower = toCanonical(frame.lower);
        frame.direction = toCanonical(frame.direction);
        const necklength::Field field(ReadAuthoredHeadSkinLods(progress), frame, offset, progress);
        const auto move = [&](std::uint16_t mesh, std::uint32_t vertex, headfit::Vec, bool) {
            return field.At(mesh, vertex);
        };
        const auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            return field.PreserveNormal(mesh, vertex);
        };
        WriteMappedDna<true>(move, nullptr, preserveNormal, output, progress);
    }

    std::uint32_t ReadNeckToWaistBasis(float* armWeights, std::uint32_t positionCount, XMFLOAT3* collar,
        std::uint32_t collarCapacity, headfit::Progress progress) const {
        using namespace headfit;
        constexpr auto lodCount = 4;
        if (!body_ || !armWeights || !collar || reader_->getLODCount() != lodCount)
            throw std::runtime_error("Neck-to-waist editing requires the complete four-level body DNA");

        const auto tree = ReadJointTree(*reader_);
        const auto armJoints = NeckToWaistArms(tree);
        std::uint32_t used = 0;
        for (std::uint16_t lod = 0; lod < lodCount; ++lod) {
            const auto skin = ReadSkinLod(lod, "body");
            if (lod == 0) {
                if (positionCount != skin.positions.size() || positionCount != 30455)
                    throw std::runtime_error("Neck-to-waist arm weights require the authored body measurement topology");
                for (std::uint32_t i = 0; i < positionCount; ++i) {
                    if ((i & 1023) == 0) Check(progress);
                    armWeights[i] = NeckToWaistArmWeight(skin.mesh, i, armJoints);
                }
            }
            const auto ring = neckfit::ClosedRing(skin, shoulderfit::CollarCounts[lod * 2]);
            if (ring.size() > collarCapacity - used)
                throw std::runtime_error("Neck-to-waist collar buffer is too small");
            for (const auto vertex : ring) {
                const auto point = skin.positions[vertex];
                XMStoreFloat3(&collar[used++], XMVector3TransformNormal(XMVectorSet(point.x, point.y, point.z, 0), XMMatrixTranspose(basis_)));
            }
            Check(progress);
        }
        return used;
    }

    void EditNeckToWaist(const Document& peer, neckwaist::Warp warp, const Path& output,
        headfit::Progress progress) const {
        using namespace headfit;
        if (body_ == peer.body_ || !warp.Valid())
            throw std::runtime_error("Neck-to-waist editing requires paired DNA and a supported movement field");

        const auto canonical = [&](Vec p) { return CanonicalCm(XMVectorSet(p.x, p.y, p.z, 0)); };
        warp.frame.centerX = canonical({warp.frame.centerX, 0, 0}).x;
        warp.frame.neckStart = canonical(warp.frame.neckStart);
        warp.frame.lowerNeck = canonical(warp.frame.lowerNeck);
        warp.frame.upperNeck = canonical(warp.frame.upperNeck);
        warp.frame.shoulder = canonical(warp.frame.shoulder);

        const Document& body = body_ ? *this : peer;
        const Document& face = body_ ? peer : *this;
        if (body.reader_->getLODCount() != 4 || face.reader_->getLODCount() != 8 ||
            body.MeasurementMesh(nullptr, 0, nullptr, nullptr) != 30455 ||
            face.MeasurementMesh(nullptr, 0, nullptr, nullptr) != 24049)
            throw std::runtime_error("Neck-to-waist editing requires complete authored body and head topology");

        const auto bodyTree = ReadJointTree(*body.reader_);
        const auto bodyWorld = NeutralWorld(bodyTree, body.rig_->getNeutralJointValues());
        const auto arms = body.NeckToWaistArms(bodyTree);
        std::vector<std::vector<float>> armWeight(reader_->getMeshCount());
        if (body_) {
            for (std::uint16_t mesh = 0; mesh < reader_->getMeshCount(); ++mesh) {
                auto& weights = armWeight[mesh];
                weights.resize(reader_->getVertexPositionCount(mesh));
                for (std::uint32_t vertex = 0; vertex < weights.size(); ++vertex) {
                    if ((vertex & 1023) == 0) Check(progress);
                    weights[vertex] = NeckToWaistArmWeight(mesh, vertex, arms);
                }
            }
        }
        auto vertexMovement = [&](std::uint16_t mesh, std::uint32_t vertex, Vec point, bool) {
            return body_ ? warp.Body(point, armWeight[mesh][vertex]) : warp.Head(point);
        };
        auto jointMovement = [&](std::uint16_t joint, Vec point) {
            const auto name = Text(reader_->getJointName(joint));
            const auto reference = body.joints_.find(name);
            if (reference == body.joints_.end())
                return warp.Head(point);
            const auto index = reference->second;
            const auto shared = body.CanonicalCm(bodyWorld[index].r[3]);
            if (name == "head" || ((warp.headCm != 0 || warp.headBackCm != 0) &&
                (name == "neck_01" || name == "neck_02")))
                return Vec{0, warp.headCm, warp.headBackCm};
            if (name.rfind("neck_", 0) == 0)
                return warp.Head(shared);
            return warp.Body(shared, arms[index] ? 1.0f : 0.0f);
        };
        auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            const auto point = CanonicalCm(Vector(reader_->getVertexPosition(mesh, vertex)));
            if (body_)
                return warp.frame.Trunk(point) == 0 && warp.frame.Arm(point, armWeight[mesh][vertex]) == 0;
            if (warp.IsTorsoStretch())
                return warp.frame.Trunk(point) == 1.0f;
            return warp.frame.Upper(point) == 1.0f;
        };

        auto validate = [&](const shoulderfit::SkinLod& skin) {
            std::vector<Vec> movement(skin.positions.size());
            for (std::uint32_t i = 0; i < movement.size(); ++i)
                movement[i] = vertexMovement(skin.mesh, i, skin.positions[i], true);
            bodyonly::Validate(skin, movement, progress, warp.IsTorsoStretch() ? 3.0f : .85f);
        };
        if (body_) {
            for (std::uint16_t lod = 0; lod < reader_->getLODCount(); ++lod) {
                const auto skin = ReadSkinLod(lod, "body");
                const auto ring = neckfit::ClosedRing(skin, shoulderfit::CollarCounts[lod * 2]);
                for (auto vertex : ring) {
                    const auto point = skin.positions[vertex];
                    if (Length(vertexMovement(skin.mesh, vertex, point, true) - warp.Head(point)) > 0.0002f)
                        throw std::runtime_error("Neck-to-waist field would separate the shared head/body collar");
                }
                validate(skin);
            }
        } else {
            for (const auto& skin : ReadAuthoredHeadSkinLods(progress))
                validate(skin);
        }
        WriteMappedDna<false, false, true>(vertexMovement, jointMovement, preserveNormal, output, progress);
    }

    void EditNeckBase(const neckbasefit::Frame& frame, const headfit::Vec* protectedPoints, std::uint32_t count,
        float scale, const Path& temporary, headfit::Progress progress) const {
        if (body_)
            throw neckbasefit::Rejected("Neck Base requires a source head DNA");
        if (scale == 0) {
            headfit::Check(progress);
            Export(temporary);
            return;
        }
        const auto tree = ReadJointTree(*reader_);
        const auto world = NeutralWorld(tree, rig_->getNeutralJointValues());
        const float jawY = CanonicalCm(world[RequireJoint("FACIAL_C_Jaw")].r[3]).y;
        if (!std::isfinite(frame.upperY) || frame.upperY > jawY - .5f + .001f)
            throw neckbasefit::Rejected("Neck Base must stop below the jaw");
        const neckbasefit::Field field(frame, protectedPoints, count, ReadAuthoredHeadSkinLods(progress), scale, progress);
        auto vertex = [&](std::uint16_t mesh, std::uint32_t index, headfit::Vec point, bool neutral) {
            return field.At(mesh, index, point, neutral);
        };
        auto joint = [](std::uint16_t, headfit::Vec) { return headfit::Vec{}; };
        auto normal = [&](std::uint16_t mesh, std::uint32_t index) { return field.PreserveNormal(mesh, index); };
        WriteMappedDna<false, false, true>(vertex, joint, normal, temporary, progress);
    }

    bodyonly::Result ConformBodyOnlyNeck(const Document& body, const headfit::Vec* sourceRing, std::uint32_t count,
        const wchar_t* mask, const Path& headOutput, const Path& bodyOutput, headfit::Progress progress) const {
        using namespace headfit;
        if (body_ || !body.body_ || count < 8 || count > bodyonly::SourcePointLimit ||
            body.reader_->getLODCount() != 4 || headOutput == bodyOutput)
            throw std::runtime_error("Body-only neck conform requires compatible head/body DNA and a closed source collar");
        auto verifyTopology = [](const Document& document, std::uint32_t vertices, std::uint32_t faces, std::uint64_t hash) {
            std::vector<XMFLOAT3> points(vertices);
            std::uint32_t actualFaces = 0;
            std::uint64_t actualHash = 0;
            if (document.MeasurementMesh(points.data(), vertices, &actualFaces, &actualHash) != vertices ||
                actualFaces != faces || actualHash != hash)
                throw std::runtime_error("Body-only neck conform requires the authored MetaHuman 5.8 topology");
        };
        Check(progress, 4);
        verifyTopology(*this, 24049, 24002, 11501115153506418791ull);
        verifyTopology(body, 30455, 30408, 4138532313658064325ull);
        auto faces = ReadAuthoredHeadSkinLods(nullptr);
        std::vector<float> stockMask;
        if (mask && *mask) {
            const auto bytes = ReadSemanticBytes(Path(mask), 1326546);
            if (SemanticSha256(bytes.data(), bytes.size()) != "E378F4E958715F38229211B30BEAAE9F340D7699DE2A7D7AE0CAFC2BA2C2EAAE")
                throw std::runtime_error("Invalid installed Creator face blend mask");
            const auto masks = Json::parse(bytes);
            stockMask.resize(faces.front().positions.size());
            for (const auto& item : masks.at("body_blend"))
                stockMask.at(item.at(0).get<std::size_t>()) = item.at(1).get<float>();
        }
        Check(progress, 12);

        std::vector<shoulderfit::SkinLod> bodies;
        for (std::uint16_t lod = 0; lod < 4; ++lod)
            bodies.push_back(body.ReadSkinLod(lod, "body"));
        const auto donorRing = bodyonly::Positions(bodies.front(), neckfit::ClosedRing(bodies.front(), shoulderfit::CollarCounts[0]));
        std::vector<Vec> raw;
        raw.reserve(count);
        for (std::uint32_t i = 0; i < count; ++i) raw.push_back(sourceRing[i] * 100);
        const auto targetsLod0 = bodyonly::TargetRing(donorRing, raw, progress);
        const float sourceGap = bodyonly::GapMm(raw, targetsLod0, progress);
        if (!std::isfinite(sourceGap) || sourceGap > bodyonly::SourceToleranceMm)
            throw std::runtime_error("The target DNA collar cannot represent the source collar");
        std::vector<Vec> primaryResiduals(donorRing.size());
        for (std::size_t i = 0; i < donorRing.size(); ++i)
            primaryResiduals[i] = targetsLod0[i] - donorRing[i];

        // Shared names use the new body bind position. Facial descendants inherit the nearest shared ancestor.
        const auto faceTree = ReadJointTree(*reader_), bodyTree = ReadJointTree(*body.reader_);
        const auto faceWorld = NeutralWorld(faceTree, rig_->getNeutralJointValues());
        const auto bodyWorld = NeutralWorld(bodyTree, body.rig_->getNeutralJointValues());
        std::vector<Vec> jointMovement(faceTree.parents.size());
        for (auto joint : faceTree.order) {
            const auto bodyJoint = body.joints_.find(Text(reader_->getJointName(joint)));
            const auto parent = faceTree.parents[joint];
            if (bodyJoint != body.joints_.end())
                jointMovement[joint] = body.CanonicalCm(bodyWorld[bodyJoint->second].r[3]) - CanonicalCm(faceWorld[joint].r[3]);
            else if (parent != joint)
                jointMovement[joint] = jointMovement[parent];
            else
                throw std::runtime_error("Face root has no shared body joint");
        }
        for (const auto name : {"neck_01", "neck_02", "head"}) {
            RequireJoint(name);
            body.RequireJoint(name);
        }
        const Vec headMove = jointMovement[RequireJoint("head")];
        if (!std::isfinite(Dot(headMove, headMove)) || Length(headMove) > 200.f)
            throw std::runtime_error("Head bind placement is out of range");

        std::vector<std::vector<Vec>> bodyMovement(body.reader_->getMeshCount()), faceMovement(reader_->getMeshCount());
        std::array<std::vector<Vec>, 4> bodyTargets;
        for (std::size_t lod = 0; lod < bodies.size(); ++lod) {
            Check(progress, 16 + static_cast<int>(lod) * 4);
            auto& skin = bodies[lod];
            const auto ring = neckfit::ClosedRing(skin, shoulderfit::CollarCounts[lod * 2]);
            const auto original = bodyonly::Positions(skin, ring);
            std::vector<Vec> residuals;
            auto& movement = bodyMovement[skin.mesh];
            movement.resize(skin.positions.size());
            skin.pinned.resize(skin.positions.size());
            for (std::size_t i = 0; i < ring.size(); ++i) {
                const auto offset = lod == 0 ? primaryResiduals[i] : bodyonly::Transfer(original[i], donorRing, primaryResiduals);
                if (!(Length(offset) <= bodyonly::MaximumResidualCm))
                    throw std::runtime_error("Raw body collar outside supported residual distance");
                residuals.push_back(offset);
                bodyTargets[lod].push_back(original[i] + offset);
                movement[ring[i]] = offset;
                skin.pinned[ring[i]] = true;
            }
            const auto distances = shoulderfit::DistancesFromCollar(skin, progress);
            bodyonly::ApplyResidual(skin, original, residuals, distances, 12.f, movement, progress);
            bodyonly::Validate(skin, movement, progress);
        }

        const auto& primary = faces.front();
        std::unique_ptr<Surface> maskSurface;
        if (!stockMask.empty())
            maskSurface = std::make_unique<Surface>(primary.positions, primary.triangles, progress);
        float beforeMm = 0;
        for (std::size_t lod = 0; lod < faces.size(); ++lod) {
            Check(progress, 34 + static_cast<int>(lod) * 4);
            auto& skin = faces[lod];
            const auto ring = neckfit::ClosedRing(skin, shoulderfit::CollarCounts[lod]);
            const auto original = bodyonly::Positions(skin, ring);
            const auto& targets = bodyTargets[lod / 2];
            const auto order = bodyonly::MatchOrder(original, targets, progress);
            auto& movement = faceMovement[skin.mesh];
            movement.resize(skin.positions.size(), headMove);
            skin.pinned.resize(skin.positions.size());
            for (const auto vertex : ring) skin.pinned[vertex] = true;
            const auto distances = shoulderfit::DistancesFromCollar(skin, progress);
            auto blendWeight = [&](std::size_t vertex) {
                if (stockMask.empty()) return 1.f;
                if (lod == 0) return stockMask[vertex];
                const auto hit = maskSurface->Closest(skin.positions[vertex], {}, 2.5f, -1.f);
                return hit.found ? stockMask[hit.ids[0]] * hit.weights.x + stockMask[hit.ids[1]] * hit.weights.y +
                    stockMask[hit.ids[2]] * hit.weights.z : 0.f;
            };
            constexpr float supportCm = 9.f;
            for (std::uint32_t vertex = 0; vertex < movement.size(); ++vertex) {
                if ((vertex & 1023) == 0) Check(progress);
                const auto distance = distances[vertex];
                if (distance >= supportCm) continue;
                const auto ids = reader_->getSkinWeightsJointIndices(skin.mesh, vertex);
                const auto weights = reader_->getSkinWeightsValues(skin.mesh, vertex);
                Vec skinned{};
                float total = 0;
                if (ids.size() != weights.size())
                    throw std::runtime_error("Face neck skin weights are inconsistent");
                for (std::size_t i = 0; i < ids.size(); ++i) {
                    skinned += jointMovement.at(ids[i]) * weights[i];
                    total += weights[i];
                }
                if (!(total > .5f && std::abs(total - 1) < .03f))
                    throw std::runtime_error("Invalid face neck skin weights");
                const float blend = std::max(blendWeight(vertex), bodyparams::Smooth(1 - distance / 2.f)) *
                    bodyparams::Smooth(1 - distance / supportCm);
                movement[vertex] += (skinned / total - headMove) * blend;
            }
            std::vector<Vec> residuals;
            for (std::size_t i = 0; i < ring.size(); ++i) {
                const auto vertex = ring[i];
                const auto offset = targets[order[i]] - original[i] - movement[vertex];
                if (!(Length(offset) <= bodyonly::MaximumResidualCm))
                    throw std::runtime_error("Face collar outside supported residual distance");
                beforeMm = std::max(beforeMm, Length(offset) * 10);
                residuals.push_back(offset);
                movement[vertex] += offset;
            }
            bodyonly::ApplyResidual(skin, original, residuals, distances, supportCm, movement, progress);
            bodyonly::Validate(skin, movement, progress);
        }

        auto faceVertex = [&](std::uint16_t mesh, std::uint32_t vertex, Vec, bool) {
            return faceMovement[mesh].empty() ? headMove : faceMovement[mesh][vertex];
        };
        auto bodyVertex = [&](std::uint16_t mesh, std::uint32_t vertex, Vec, bool) {
            return bodyMovement[mesh].empty() ? Vec{} : bodyMovement[mesh][vertex];
        };
        auto faceNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            return Length(faceVertex(mesh, vertex, {}, true) - headMove) < .0001f;
        };
        auto bodyNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            const auto offset = bodyVertex(mesh, vertex, {}, true);
            return Dot(offset, offset) == 0;
        };
        auto joint = [&](std::uint16_t index, Vec) { return jointMovement[index]; };
        // This per-neutral-vertex offset applies equally to the corresponding corrective target.
        WriteMappedDna<false, true>(faceVertex, joint, faceNormal, headOutput, progress);
        body.WriteMappedDna<true>(bodyVertex, nullptr, bodyNormal, bodyOutput, progress);
        Check(progress, 100);
        return {headMove * .01f, beforeMm, sourceGap};
    }

    neckfit::Result AlignNeck(const Document& body, const Path& temporary, headfit::Progress progress) const {
        using namespace headfit;
        if (body_ || !body.body_ || body.reader_->getLODCount() != 4)
            throw std::runtime_error("Neck alignment requires paired face and four-LOD body DNA");
        Check(progress, 5);
        auto requireTopology = [](const Document& document, std::uint32_t count, std::uint32_t faces, std::uint64_t hash) {
            std::vector<XMFLOAT3> positions(count);
            std::uint32_t polygonCount = 0;
            std::uint64_t signature = 0;
            if (document.MeasurementMesh(positions.data(), count, &polygonCount, &signature) != count ||
                polygonCount != faces || signature != hash)
                throw std::runtime_error("Neck alignment requires the authored MetaHuman 5.8 head and body topology");
        };
        requireTopology(*this, 24049, 24002, 11501115153506418791ull);
        requireTopology(body, 30455, 30408, 4138532313658064325ull);
        auto faceLods = ReadAuthoredHeadSkinLods(progress);
        std::vector<shoulderfit::SkinLod> bodyLods;
        for (std::uint16_t lod = 0; lod < body.reader_->getLODCount(); ++lod) {
            Check(progress, 43 + lod * 2);
            bodyLods.push_back(body.ReadSkinLod(lod, "body"));
        }
        neckfit::Field field(std::move(faceLods), bodyLods, progress);
        auto result = field.result;
        if (!result.changedLods) {
            result.afterMm = result.beforeMm;
            Check(progress, 100);
            return result;
        }

        auto vertexMovement = [&](std::uint16_t mesh, std::uint32_t vertex, Vec, bool) { return field.Movement(mesh, vertex); };
        auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            const auto move = field.Movement(mesh, vertex);
            return Dot(move, move) == 0;
        };
        WriteMappedDna<true>(vertexMovement, nullptr, preserveNormal, temporary, progress);

        Check(progress, 93);
        auto stream = rl4::makeScoped<rl4::FileStream>(InputPath(temporary).c_str(),
            rl4::FileStream::AccessMode::Read, rl4::FileStream::OpenMode::Binary);
        auto saved = rl4::makeScoped<rl4::BinaryStreamReader>(stream.get());
        saved->read();
        CheckStatus("Reopen aligned face DNA");
        for (const auto& lod : field.lods) {
            Check(progress);
            for (std::size_t i = 0; i < lod.ring.size(); ++i) {
                const auto position = CanonicalCm(Vector(saved->getVertexPosition(lod.mesh, lod.ring[i])));
                const auto gapMm = Length(position - lod.targets[i]) * 10;
                if (!(gapMm <= neckfit::ToleranceMm))
                    throw std::runtime_error("Reopened face DNA does not match the body collar at every LOD");
                result.afterMm = std::max(result.afterMm, gapMm);
            }
        }
        Check(progress, 100);
        return result;
    }

    std::unique_ptr<statisticalhead::Edit> CreateStatisticalHeadEdit(const Document* body,
        const XMFLOAT3* target, std::uint32_t count, const std::int32_t* markerIndices,
        std::uint32_t markerCount, headfit::Progress progress) {
        using namespace headfit;
        if (body_ || (body && !body->body_) || !target || count != statisticalhead::PositionCount)
            throw std::runtime_error("Statistical head edit requires 24049 indexed face positions in authored centimeters");
        Check(progress, 5);
        if (!statisticalSource_)
            statisticalSource_ = ReadStatisticalHeadSource(progress);
        std::vector<Vec> positions(count);
        for (std::uint32_t i = 0; i < count; ++i) {
            if ((i & 1023) == 0)
                Check(progress);
            positions[i] = CanonicalCm(XMLoadFloat3(&target[i]));
        }
        std::vector<bool> fixedJoints(reader_->getJointCount());
        for (std::uint16_t joint = 0; joint < reader_->getJointCount(); ++joint) {
            const auto name = Text(reader_->getJointName(joint));
            fixedJoints[joint] = !BeginsWithIgnoreCase(name, "facial_") || (body && body->joints_.count(name) != 0);
        }
        auto edit = std::make_unique<statisticalhead::Edit>(this, *statisticalSource_, positions,
            std::move(fixedJoints), markerIndices, markerCount, progress);
        Check(progress, 100);
        return edit;
    }

    void PreviewStatisticalHeadEdit(const statisticalhead::Edit& edit, Vertex* vertices,
        std::uint32_t count, headfit::Progress progress) const {
        edit.RequireOwner(this);
        if (!vertices || count != lod0_.vertexCount)
            throw std::runtime_error("Statistical preview buffer must match the neutral face scene");
        const auto inverseBasis = XMMatrixTranspose(basis_);
        for (const auto& mesh : lod0_.meshes) {
            headfit::Check(progress);
            std::vector<XMFLOAT3> positions(reader_->getVertexPositionCount(mesh.id));
            for (std::uint32_t vertex = 0; vertex < positions.size(); ++vertex) {
                if ((vertex & 1023) == 0)
                    headfit::Check(progress);
                const auto raw = reader_->getVertexPosition(mesh.id, vertex);
                const auto move = edit.MeshMovement(mesh.id, CanonicalCm(Vector(raw)));
                const auto moved = MovedDnaPosition(raw, move, inverseBasis, unit_ * 100);
                XMStoreFloat3(&positions[vertex], XMVector3TransformNormal(moved, basis_) * unit_);
            }
            DrawMeshPositions(mesh, positions, vertices + mesh.firstVertex);
        }
        headfit::Check(progress, 100);
    }

    void WriteStatisticalHeadEdit(const statisticalhead::Edit& edit, const Path& temporary,
        headfit::Progress progress) const {
        edit.RequireOwner(this);
        auto point = [&](std::uint16_t mesh, std::uint32_t vertex) {
            return CanonicalCm(Vector(reader_->getVertexPosition(mesh, vertex)));
        };
        auto vertexMovement = [&](std::uint16_t mesh, std::uint32_t vertex, headfit::Vec p, bool neutral) {
            if (!neutral && edit.IsProtected(point(mesh, vertex)))
                return headfit::Vec{};
            return edit.MeshMovement(mesh, p);
        };
        auto jointMovement = [&](std::uint16_t joint, headfit::Vec p) { return edit.JointMovement(joint, p); };
        auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            return edit.PreserveNormal(mesh, point(mesh, vertex));
        };
        WriteMappedDna(vertexMovement, jointMovement, preserveNormal, temporary, progress);
        headfit::Check(progress, 100);
    }

    void HeadRawVertexIndices(std::int32_t* indices, std::uint32_t count) const {
        if (body_)
            throw std::runtime_error("Head position lookup requires a buffer matching the face scene");
        SkinRawVertexIndices(HeadMesh(), indices, count);
    }

    std::uint32_t ReadSculptPolygonEdges(std::int32_t* output, std::uint32_t capacity) const {
        const auto mesh = body_ ? BodyMesh() : HeadMesh();
        const auto layout = reader_->getVertexLayoutPositionIndices(mesh);
        std::uint32_t count = 0;
        for (std::uint32_t i = 0; i < reader_->getFaceCount(mesh); ++i) {
            const auto face = reader_->getFaceVertexLayoutIndices(mesh, i);
            if (face.size() < 3)
                continue;
            if (!output) {
                count += static_cast<std::uint32_t>(face.size());
                continue;
            }
            for (std::size_t corner = 0; corner < face.size(); ++corner) {
                const auto a = face[corner], b = face[(corner + 1) % face.size()];
                if (count >= capacity || a >= layout.size() || b >= layout.size())
                    throw std::runtime_error("The sculpt polygon edge layout is invalid");
                output[count * 2] = static_cast<std::int32_t>(layout[a]);
                output[count * 2 + 1] = static_cast<std::int32_t>(layout[b]);
                ++count;
            }
        }
        return count;
    }

    SculptBasisInfo ReadSculptBasis(XMFLOAT3* positions, std::int32_t* triangles, std::int32_t* renderToRaw,
        std::uint32_t renderCount, std::int32_t* collar, headfit::Progress progress) const {
        headfit::Check(progress, 0);
        const auto mesh = ReadSkinLod(0, body_ ? "body" : "head");
        const auto boundary = sculpt::BoundaryVertices(mesh);
        const SculptBasisInfo info{SculptTopologySignature(mesh), static_cast<std::uint32_t>(mesh.positions.size()),
            static_cast<std::uint32_t>(mesh.triangles.size() * 3), static_cast<std::uint32_t>(boundary.size())};
        if (!positions && !triangles && !renderToRaw && !collar)
            return info;
        if (!positions || !triangles || !renderToRaw || (!collar && !boundary.empty()))
            throw std::runtime_error("Sculpt basis output buffers are incomplete");
        for (std::size_t i = 0; i < mesh.positions.size(); ++i) {
            const auto point = mesh.positions[i] * .01f;
            positions[i] = {point.x, point.y, point.z};
        }
        for (const auto& triangle : mesh.triangles)
            for (const auto index : triangle)
                *triangles++ = static_cast<std::int32_t>(index);
        if (!boundary.empty())
            std::copy(boundary.begin(), boundary.end(), collar);
        SkinRawVertexIndices(mesh.mesh, renderToRaw, renderCount);
        headfit::Check(progress, 100);
        return info;
    }

    void ApplySculptOffsets(const XMFLOAT3* basis, const XMFLOAT3* offsets, std::uint32_t count,
        std::uint64_t signature, const Path& output, headfit::Progress progress,
        const std::vector<sculpt::SeamSegment>& seam = {}, bool adaptFace = false, XMFLOAT2 dental = {},
        XMFLOAT3* boundOffsets = nullptr, sculpt::TriangleIssue* fittedIssue = nullptr, float correctionCm = .025f,
        SculptEyes eyes = {}) const {
        using namespace headfit;
        Check(progress, 0);
        if (!basis || !offsets || !count)
            throw std::runtime_error("Sculpt write requires a neutral surface and its vertex offsets");
        const auto component = body_ ? "body" : "head";
        auto primary = ReadSkinLod(0, component);
        if (count != primary.positions.size() || signature != SculptTopologySignature(primary))
            throw std::runtime_error("The sculpt topology differs from this DNA");
        std::vector<Vec> movement(count);
        for (std::uint32_t vertex = 0; vertex < count; ++vertex) {
            if ((vertex & 2047) == 0)
                Check(progress);
            const auto point = primary.positions[vertex] * .01f;
            if (point.x != basis[vertex].x || point.y != basis[vertex].y || point.z != basis[vertex].z)
                throw std::runtime_error("The sculpt belongs to a different neutral DNA revision");
            const auto offset = offsets[vertex];
            movement[vertex] = Vec{offset.x, offset.y, offset.z} * 100;
            if (!std::isfinite(Dot(movement[vertex], movement[vertex])))
                throw std::runtime_error("The sculpt contains a non-finite vertex offset");
        }
        if (seam.empty())
            for (auto vertex : sculpt::BoundaryVertices(primary))
                if (Dot(movement[vertex], movement[vertex]) > 0)
                    throw std::runtime_error("The sculpt would move a protected skin boundary vertex");
        std::vector<std::vector<Vec>> movements(reader_->getMeshCount());
        std::vector<std::vector<bool>> normals(reader_->getMeshCount());
        auto setOffsets = [&](const shoulderfit::SkinLod& skin, std::vector<Vec>&& field, std::uint16_t lod) {
            sculpt::ValidateOffsets(skin, field, progress, lod);
            normals[skin.mesh] = sculpt::UpdatedNormals(skin, field);
            movements[skin.mesh] = std::move(field);
        };
        const bool placeDentition = dental.x != 0 || dental.y != 0;
        const bool placeEyes = eyes.MovesGlobes();
        const bool adaptEyes = placeEyes || eyes.followLids;
        const bool fitEyeOrbit = eyes.FitsOrbit(0) || eyes.FitsOrbit(1);
        if (!eyes.Valid() || (body_ && adaptEyes))
            throw std::runtime_error("The face DNA received invalid eye placement");
        const bool sculptSkin = (!placeDentition && !adaptEyes) || std::any_of(movement.begin(), movement.end(), [](Vec shift) {
            return Dot(shift, shift) > 0;
        });
        const auto dentalArches = placeDentition ? SculptDentalArches() : std::vector<DentalArch>{};
        if (placeDentition && (dentalArches.empty() || !std::isfinite(dental.x * dental.x + dental.y * dental.y)))
            throw std::runtime_error("The face DNA does not support independent dental placement");
        const auto eyeBranches = adaptEyes ? SculptEyeBranches(eyes) : std::vector<int>{};
        const auto lodCount = reader_->getLODCount();
        auto samplePoses = [&](std::uint16_t mesh, std::uint16_t lod) {
            std::vector<sculpt::PosedSurface> poses;
            if (!body_) {
                const auto instance = rl4::makeScoped<rl4::RigInstance>(rig_.get());
                auto samplePose = [&](const SculptPose& pose) {
                    Check(progress);
                    poses.push_back(SampleSculptEyeBinding(mesh, lod, pose, *instance, eyes, eyeBranches));
                };
                ForEachSculptFacePose(adaptEyes, samplePose);
            }
            return poses;
        };
        auto transferSkin = [&] {
            setOffsets(primary, std::vector<Vec>(movement), 0);
            if (lodCount <= 1)
                return;
            const Surface surface(primary.positions, primary.triangles, progress);
            for (std::uint16_t lod = 1; lod < lodCount; ++lod) {
                Check(progress, 25 + lod * 40 / lodCount);
                auto target = ReadSkinLod(lod, component);
                auto field = sculpt::TransferOffsets(surface, movements[primary.mesh], target, progress, seam);
                sculpt::FitTransferredOffsets(target, field, samplePoses(target.mesh, lod), progress);
                setOffsets(target, std::move(field), lod);
            }
        };

        auto vertexMovement = [&](std::uint16_t mesh, std::uint32_t vertex, Vec, bool) {
            return movements[mesh].empty() ? Vec{} : movements[mesh][vertex];
        };
        auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            return normals[mesh].empty() || !normals[mesh][vertex];
        };
        auto bind = [&] {
            if (sculptSkin)
                transferSkin();
            if (placeDentition)
                AddSculptDentalMovements(movements, dentalArches, dental, progress);
            if (adaptEyes)
                AddSculptEyeMovements(primary, movement, movements, normals, eyes, progress);
            auto moveJoint = [&](std::uint16_t joint, Vec) {
                if (placeEyes && eyeBranches[joint] >= 0)
                    return eyes.Move(eyeBranches[joint]);
                return placeDentition ? DentalMove(dentalArches[joint], dental) : Vec{};
            };
            if (placeDentition || placeEyes) {
                WriteMappedDna<false, true>(vertexMovement, moveJoint, preserveNormal, output, progress);
            } else {
                WriteMappedDna<true>(vertexMovement, nullptr, preserveNormal, output, progress);
            }
            Check(progress, 91);
            try {
                const Document edited(output, body_);
                if (body_)
                    ValidateWideBodyPoses(edited, progress);
                else
                    ValidateSculptFacePoses(edited, progress, adaptEyes);
            } catch (const std::runtime_error&) {
                if (body_ || !adaptFace || !sculptSkin || fitEyeOrbit)
                    throw;
                Check(progress);
                AdaptSculptFaceBinding(primary, movements, normals, output, progress, dentalArches, dental, eyeBranches, eyes);
                const Document adapted(output, false);
                ValidateSculptFacePoses(adapted, progress, adaptEyes);
            }
            if (placeDentition) {
                const Document edited(output, false);
                ValidateSculptDentalPoses(edited, movements, progress);
            }
        };
        try {
            bind();
        } catch (const sculpt::InvalidTriangleError& error) {
            const auto issue = error.issue;
            const bool canFit = issue.pose == sculpt::CheckPose::Neutral || (!body_ &&
                (issue.pose == sculpt::CheckPose::Blink || issue.pose == sculpt::CheckPose::Jaw || issue.pose == sculpt::CheckPose::Smile ||
                 issue.pose == sculpt::CheckPose::HalfBlink || issue.pose == sculpt::CheckPose::LookUp ||
                 issue.pose == sculpt::CheckPose::LookDown));
            if (!boundOffsets || !sculptSkin || issue.lod != 0 || !canFit)
                throw;
            primary.pinned.assign(count, false);
            for (auto vertex : sculpt::BoundaryVertices(primary))
                primary.pinned[vertex] = true;
            sculpt::FitTransferredOffsets(primary, movement, samplePoses(primary.mesh, 0), progress, {correctionCm, .14f});
            movements.assign(movements.size(), {});
            normals.assign(normals.size(), {});
            bind();
            if (fittedIssue)
                *fittedIssue = issue;
        }
        if (boundOffsets) {
            const auto& accepted = movements[primary.mesh];
            for (std::uint32_t i = 0; i < count; ++i) {
                const Vec position = accepted.empty() ? Vec{} : accepted[i] * .01f;
                boundOffsets[i] = {position.x, position.y, position.z};
            }
        }
        Check(progress, 100);
    }

    void AdaptSculptFaceBinding(const shoulderfit::SkinLod& skin, const std::vector<std::vector<headfit::Vec>>& movements,
        const std::vector<std::vector<bool>>& normals, const Path& output, headfit::Progress progress,
        const std::vector<DentalArch>& dentalArches, XMFLOAT2 dental,
        const std::vector<int>& eyeBranches, SculptEyes eyes) const {
        using namespace headfit;
        const auto& face = movements[skin.mesh];
        const auto frames = sculpt::BuildDeformedFrames(skin, face, progress);
        std::vector<Vec> jointMoves(reader_->getJointCount());
        std::vector<float> support(jointMoves.size());
        for (std::uint32_t vertex = 0; vertex < face.size(); ++vertex) {
            if ((vertex & 2047) == 0)
                Check(progress);
            const auto weights = reader_->getSkinWeightsValues(skin.mesh, vertex);
            const auto joints = reader_->getSkinWeightsJointIndices(skin.mesh, vertex);
            if (weights.size() != joints.size())
                throw std::runtime_error("Sculpt binding has incomplete face skin weights");
            for (std::size_t i = 0; i < weights.size(); ++i) {
                if (joints[i] >= jointMoves.size() || !std::isfinite(weights[i]) || weights[i] < 0)
                    throw std::runtime_error("Sculpt binding has an invalid face skin weight");
                const float weight = weights[i] * weights[i];
                support[joints[i]] += weight;
                jointMoves[joints[i]] += face[vertex] * weight;
            }
        }
        for (std::uint16_t i = 0; i < jointMoves.size(); ++i) {
            const auto name = Text(reader_->getJointName(i));
            // Keep the shared head/body bind joints in their common frame.
            jointMoves[i] = support[i] > .05f && BeginsWithIgnoreCase(name, "FACIAL_") && name != "FACIAL_C_FacialRoot"
                ? Limit(jointMoves[i] / support[i], .6f) : Vec{};
            if (!dentalArches.empty() && dentalArches[i] != DentalArch::None)
                jointMoves[i] = DentalMove(dentalArches[i], dental);
            if (!eyeBranches.empty() && eyeBranches[i] >= 0)
                jointMoves[i] = eyes.Move(eyeBranches[i]);
        }

        auto localMotion = [&](std::uint16_t mesh, std::uint32_t vertex) {
            if (!movements[mesh].empty())
                return movements[mesh][vertex];
            if (vertex >= reader_->getSkinWeightsCount(mesh))
                return Vec{};
            const auto weights = reader_->getSkinWeightsValues(mesh, vertex);
            const auto joints = reader_->getSkinWeightsJointIndices(mesh, vertex);
            if (weights.size() != joints.size())
                throw std::runtime_error("Sculpt binding has incomplete attachment skin weights");
            Vec result{};
            for (std::size_t i = 0; i < weights.size(); ++i) {
                if (joints[i] >= jointMoves.size() || !std::isfinite(weights[i]) || weights[i] < 0)
                    throw std::runtime_error("Sculpt binding has an invalid attachment skin weight");
                result += jointMoves[joints[i]] * weights[i];
            }
            return result;
        };
        auto vertexMovement = [&](std::uint16_t mesh, std::uint32_t vertex, Vec point, bool neutral) {
            Vec offset = localMotion(mesh, vertex);
            if (mesh == skin.mesh && !neutral) {
                const Vec delta = point - skin.positions[vertex];
                offset += frames[vertex].TransformDelta(delta) - delta;
            }
            return offset;
        };
        auto jointMovement = [&](std::uint16_t joint, Vec) { return jointMoves[joint]; };
        auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            if (!dentalArches.empty() && IsDentalMesh(Text(reader_->getMeshName(mesh))))
                return true;
            if (!eyeBranches.empty() && IsSculptGlobeMesh(Text(reader_->getMeshName(mesh))))
                return true;
            return normals[mesh].empty() ? Length(localMotion(mesh, vertex)) == 0 : !normals[mesh][vertex];
        };
        WriteMappedDna<false, false, true>(vertexMovement, jointMovement, preserveNormal, output, progress);
    }

    void FitSculptEyelids(const XMFLOAT3* offsets, const std::uint8_t* movable, XMFLOAT3* fitted,
        std::uint32_t count, std::uint64_t signature, SculptEyes eyes, std::uint32_t* issues, headfit::Progress progress) const {
        using namespace headfit;
        if (body_ || !offsets || !movable || !fitted || !issues || !eyes.Valid())
            throw std::runtime_error("Eyelid fitting requires a face and a local edit region");
        auto skin = ReadSkinLod(0, "head");
        if (count != skin.positions.size() || signature != SculptTopologySignature(skin))
            throw std::runtime_error("Eyelid fitting requires the matching sculpt topology");
        skin.pinned.resize(count);
        std::vector<Vec> authored(count);
        for (std::uint32_t i = 0; i < count; ++i) {
            authored[i] = Vec{offsets[i].x, offsets[i].y, offsets[i].z} * 100;
            if (!std::isfinite(Dot(authored[i], authored[i])))
                throw std::runtime_error("The sculpt contains a non-finite vertex offset");
            skin.pinned[i] = !movable[i];
        }
        for (auto vertex : sculpt::BoundaryVertices(skin))
            skin.pinned[vertex] = true;
        skin.triangles.erase(std::remove_if(skin.triangles.begin(), skin.triangles.end(), [&](const auto& t) {
            return skin.pinned[t[0]] && skin.pinned[t[1]] && skin.pinned[t[2]];
        }), skin.triangles.end());

        const auto instance = rl4::makeScoped<rl4::RigInstance>(rig_.get());
        const auto branches = eyes.MovesGlobes() ? SculptEyeBranches(eyes) : std::vector<int>{};
        std::vector<sculpt::PosedSurface> poses;
        for (const auto& pose : SculptEyePoses)
            poses.push_back(SampleSculptEyeBinding(skin.mesh, 0, pose, *instance, eyes, branches));
        auto movement = authored;
        // Follow the same signed-area constraints as binding, limited to the eyelids.
        sculpt::FitTransferredOffsets(skin, movement, poses, progress, {.1f, .14f});
        auto countIssues = [&](const std::vector<Vec>& offsets, const std::vector<Vec>& points, const sculpt::PosedSurface* pose) {
            auto point = [&](std::uint32_t i) {
                const auto move = offsets[i];
                if (!pose)
                    return points[i] + move;
                const auto& [x, y, z] = pose->axes[i];
                const auto rebase = pose->bindOffsets.empty() ? Vec{} : pose->bindOffsets[i];
                return points[i] + rebase + x * move.x + y * move.y + z * move.z;
            };
            return static_cast<std::uint32_t>(std::count_if(skin.triangles.begin(), skin.triangles.end(), [&](const auto& t) {
                const auto [a, b, c] = t;
                const auto origin = point(a);
                return sculpt::InvalidTriangle(Cross(points[b] - points[a], points[c] - points[a]),
                    Cross(point(b) - origin, point(c) - origin));
            }));
        };
        issues[0] = countIssues(authored, skin.positions, nullptr);
        issues[1] = countIssues(movement, skin.positions, nullptr);
        for (std::size_t i = 0; i < poses.size(); ++i) {
            Check(progress);
            issues[2 + i * 2] = countIssues(authored, poses[i].positions, &poses[i]);
            issues[3 + i * 2] = countIssues(movement, poses[i].positions, &poses[i]);
        }
        for (std::uint32_t i = 0; i < count; ++i) {
            const auto correction = (movement[i] - authored[i]) * .01f;
            fitted[i] = {offsets[i].x + correction.x, offsets[i].y + correction.y, offsets[i].z + correction.z};
        }
    }

    void EditHead(const HeadEdit* edits, std::uint32_t count, float lockBelow,
        const Path& temporary, headfit::Progress progress) const {
        using namespace headfit;
        if (body_)
            throw std::runtime_error("Head editing requires a face DNA");
        const HeadEditWarp field(edits, count, lockBelow);
        Check(progress, 15);
        auto [source, triangles] = ReadHeadSurface(HeadMesh());
        std::vector<Vec> fitted(source.size());
        Check(progress, 45);
        if (!PreservesTriangles(source, triangles, field, fitted, progress))
            throw std::runtime_error("Head edit would flip or distort face triangles; reduce the edit strength");
        WriteWarpedDna(field, temporary, progress);
    }

    HeadProportionFrame ReadHeadProportionFrame(headfit::Progress progress) const {
        const auto lods = ReadAuthoredHeadSkinLods(progress);
        return BuildHeadProportionFrame(lods, progress);
    }

    void EditHeadProportions(const HeadEdit* edits, std::uint32_t count, float lockBelow, float scale,
        const HeadProportionFrame& previewFrame, const Document* body, const Path& temporary,
        headfit::Progress progress) const {
        using namespace headfit;
        if (body_ || (body && !body->body_) || !std::isfinite(scale) || scale < .90f || scale > 1.10f ||
            !std::isfinite(lockBelow))
            throw std::runtime_error("Head proportion requires a face DNA and a ratio from 0.90 to 1.10");
        const auto lods = ReadAuthoredHeadSkinLods(progress);
        const auto frame = BuildHeadProportionFrame(lods, progress);
        if (Dot(frame.pivot - previewFrame.pivot, frame.pivot - previewFrame.pivot) != 0 ||
            frame.lockBelow != previewFrame.lockBelow || frame.fullAbove != previewFrame.fullAbove)
            throw std::runtime_error("The neutral head proportion frame differs from the preview frame");
        std::unique_ptr<HeadEditWarp> local;
        if (count)
            local = std::make_unique<HeadEditWarp>(edits, count, std::max(lockBelow, frame.lockBelow));
        const HeadProportionWarp field{local.get(), frame, scale};
        auto validate = [&](const std::vector<Vec>& source, const std::vector<Triangle>& triangles) {
            std::vector<Vec> fitted(source.size());
            if (!PreservesTriangles(source, triangles, field, fitted, progress))
                throw std::runtime_error("Head proportion would flip or distort a triangle in an authored LOD");
        };
        for (std::size_t lod = 0; lod < lods.size(); ++lod) {
            Check(progress, 38 + static_cast<int>(lod) * 3);
            validate(lods[lod].positions, lods[lod].triangles);
        }
        for (std::uint16_t mesh = 0; mesh < reader_->getMeshCount(); ++mesh) {
            const auto name = Text(reader_->getMeshName(mesh));
            if (BeginsWithIgnoreCase(name, "head_lod") || !reader_->getFaceCount(mesh))
                continue;
            auto [source, triangles] = ReadHeadSurface(mesh);
            if (local && IsHeadProportionAttachment(name))
                for (const auto point : source)
                    if ((point + local->At(point)).y * .01f < frame.fullAbove)
                        throw std::runtime_error("Local editing moved an eye or tooth mesh into the neck transition");
            validate(source, triangles);
        }

        std::vector<bool> fixedJoints(reader_->getJointCount());
        for (std::uint16_t joint = 0; joint < reader_->getJointCount(); ++joint) {
            const auto name = Text(reader_->getJointName(joint));
            fixedJoints[joint] = !BeginsWithIgnoreCase(name, "facial_") || (body && body->joints_.count(name) != 0);
        }
        auto vertexMovement = [&](std::uint16_t mesh, std::uint32_t vertex, Vec point, bool neutral) {
            if (!neutral && CanonicalCm(Vector(reader_->getVertexPosition(mesh, vertex))).y * .01f <= frame.lockBelow)
                return Vec{};
            return field.At(point);
        };
        auto jointMovement = [&](std::uint16_t joint, Vec point) { return fixedJoints[joint] ? Vec{} : field.At(point); };
        auto preserveNormal = [&](std::uint16_t mesh, std::uint32_t vertex) {
            return CanonicalCm(Vector(reader_->getVertexPosition(mesh, vertex))).y * .01f <= frame.lockBelow;
        };
        WriteMappedDna(vertexMovement, jointMovement, preserveNormal, temporary, progress);
    }

    void EditTeeth(const teethparams::Parameters& settings, const Path& temporary, headfit::Progress progress) const {
        using namespace headfit;
        if (body_)
            throw std::runtime_error("Teeth editing requires a face DNA");
        settings.Validate();
        Check(progress, 10);
        auto lod = reader_->getMeshIndicesForLOD(0);
        auto lod0 = std::find_if(lod.begin(), lod.end(), [&](auto id) {
            return Text(reader_->getMeshName(id)) == "teeth_lod0_mesh";
        });
        if (lod0 == lod.end())
            throw std::runtime_error("Face DNA does not contain editable teeth geometry");
        const auto source = ReadHeadSurface(*lod0).first;
        const auto lod0Binding = TeethBinding(*lod0, true);
        Bounds mouth;
        for (std::size_t i = 0; i < source.size(); ++i) {
            const auto& binding = lod0Binding[i];
            if (binding.tongue < .1f && (binding.upperV > .82f || binding.lowerV > .62f))
                mouth.Add(source[i]);
        }
        const auto span = mouth.max - mouth.min;
        if (!(span.x > 1 && span.x < 14 && span.z > 1 && span.z < 14))
            throw std::runtime_error("Face DNA lacks compatible upper and lower dental arch data");
        const teethparams::Warp field(settings, mouth);
        auto path = temporary.u8string();
        auto stream = rl4::makeScoped<rl4::FileStream>(path.c_str(),
            rl4::FileStream::AccessMode::Write, rl4::FileStream::OpenMode::Binary);
        auto writer = rl4::makeScoped<rl4::BinaryStreamWriter>(stream.get());
        writer->setFrom(reader_.get(), dna::DataLayer::All, dna::UnknownLayerPolicy::Preserve);
        CheckStatus("Copy face DNA for teeth editing");
        Check(progress, 29);
        for (std::uint16_t mesh = 0; mesh < reader_->getMeshCount(); ++mesh) {
            const auto name = Text(reader_->getMeshName(mesh));
            const bool teeth = name.rfind("teeth_lod", 0) == 0;
            if (!teeth && name.rfind("saliva_lod", 0) != 0)
                continue;
            if (reader_->getVertexPositionCount(mesh))
                WriteTeethMesh(*writer, mesh, field, teeth, progress);
            Check(progress, 30 + 53 * mesh / reader_->getMeshCount());
        }
        Check(progress, 88);
        writer->write();
        CheckStatus("Write edited teeth DNA");
    }

    void ValidateFusion(const Document& other, headfit::Progress progress) const {
        const auto& a = *reader_;
        const auto& b = *other.reader_;
        headfit::Check(progress, 5);
        if (body_ != other.body_ || a.getLODCount() != b.getLODCount() || a.getMeshCount() != b.getMeshCount() ||
            a.getJointCount() != b.getJointCount() || a.getTranslationUnit() != b.getTranslationUnit() ||
            a.getCoordinateSystem() != b.getCoordinateSystem() || a.getFaceWindingOrder() != b.getFaceWindingOrder() ||
            RigSignature(a) != RigSignature(b))
            throw std::runtime_error("The two DNAs need the same template rig, joint orientation, LODs and RigLogic controls");
        headfit::Check(progress, 35);
        for (std::uint16_t mesh = 0; mesh < a.getMeshCount(); ++mesh) {
            if (a.getVertexPositionCount(mesh) != b.getVertexPositionCount(mesh) ||
                a.getVertexNormalCount(mesh) != b.getVertexNormalCount(mesh) ||
                a.getFaceCount(mesh) != b.getFaceCount(mesh) ||
                !SameView(a.getVertexLayoutPositionIndices(mesh), b.getVertexLayoutPositionIndices(mesh)) ||
                !SameView(a.getVertexLayoutNormalIndices(mesh), b.getVertexLayoutNormalIndices(mesh)) ||
                !SameView(a.getVertexLayoutTextureCoordinateIndices(mesh), b.getVertexLayoutTextureCoordinateIndices(mesh)) ||
                !SameView(a.getVertexTextureCoordinateUs(mesh), b.getVertexTextureCoordinateUs(mesh)) ||
                !SameView(a.getVertexTextureCoordinateVs(mesh), b.getVertexTextureCoordinateVs(mesh)) ||
                !SameShapeIndices(a, mesh, b, mesh))
                throw std::runtime_error("Fusion mesh layout, UVs or corrective shapes do not match: " + Text(a.getMeshName(mesh)));
            for (std::uint32_t face = 0; face < a.getFaceCount(mesh); ++face) {
                if ((face & 4095) == 0)
                    headfit::Check(progress);
                if (!SameView(a.getFaceVertexLayoutIndices(mesh, face), b.getFaceVertexLayoutIndices(mesh, face)))
                    throw std::runtime_error("Fusion polygon order does not match: " + Text(a.getMeshName(mesh)));
            }
            if (a.getSkinWeightsCount(mesh) != b.getSkinWeightsCount(mesh))
                throw std::runtime_error("Fusion skin binding count does not match: " + Text(a.getMeshName(mesh)));
            for (std::uint32_t vertex = 0; vertex < a.getSkinWeightsCount(mesh); ++vertex) {
                if ((vertex & 4095) == 0)
                    headfit::Check(progress);
                if (!SameView(a.getSkinWeightsJointIndices(mesh, vertex), b.getSkinWeightsJointIndices(mesh, vertex)) ||
                    !SameView(a.getSkinWeightsValues(mesh, vertex), b.getSkinWeightsValues(mesh, vertex)))
                    throw std::runtime_error("Fusion requires matching skin weights: " + Text(a.getMeshName(mesh)));
            }
            for (std::uint16_t shape = 0; shape < a.getBlendShapeTargetCount(mesh); ++shape) {
                auto ids = a.getBlendShapeTargetVertexIndices(mesh, shape);
                if (ids.size() != a.getBlendShapeTargetDeltaCount(mesh, shape) ||
                    !SameView(ids, b.getBlendShapeTargetVertexIndices(mesh, shape)))
                    throw std::runtime_error("Fusion corrective shape vertices do not match: " + Text(a.getMeshName(mesh)));
            }
        }
        headfit::Check(progress, 100);
    }

    void FusionLandmarks(headfit::Vec* points, std::uint32_t count) const {
        if (!points || count != 8)
            throw std::runtime_error("Expected eight head fusion landmarks");
        const auto tree = ReadJointTree(*reader_);
        const auto world = NeutralWorld(tree, rig_->getNeutralJointValues());
        auto point = [&](const char* name) {
            auto it = joints_.find(name);
            if (it == joints_.end())
                throw std::runtime_error(std::string("Missing head fusion landmark: ") + name);
            return CanonicalCm(world[it->second].r[3]) * .01f;
        };
        points[0] = point("FACIAL_C_ForeheadSkin");
        points[1] = (point("FACIAL_L_EyeCornerInner") + point("FACIAL_L_EyeCornerOuter")) * .5f;
        points[2] = (point("FACIAL_R_EyeCornerInner") + point("FACIAL_R_EyeCornerOuter")) * .5f;
        points[3] = point("FACIAL_C_NoseTip");
        points[4] = (point("FACIAL_C_LipUpper") + point("FACIAL_C_LipLower")) * .5f;
        points[5] = point("FACIAL_L_CheekOuter");
        points[6] = point("FACIAL_R_CheekOuter");
        points[7] = point("FACIAL_C_Chin1");
    }

    std::uint32_t MeasurementMesh(XMFLOAT3* positions, std::uint32_t capacity,
        std::uint32_t* polygonCount, std::uint64_t* topologySignature) const {
        constexpr std::uint16_t mesh = 0;
        const auto lod = reader_->getMeshIndicesForLOD(0);
        if (std::find(lod.begin(), lod.end(), mesh) == lod.end() ||
            Text(reader_->getMeshName(mesh)) != (body_ ? "body_lod0_mesh" : "head_lod0_mesh"))
            throw std::runtime_error("Measurements require the original head or body skin at LOD0 mesh index 0");
        const dna::CoordinateSystem authored{dna::Direction::left, dna::Direction::up, dna::Direction::front};
        if (reader_->getTranslationUnit() != dna::TranslationUnit::cm ||
            reader_->getCoordinateSystem() != authored || reader_->getFaceWindingOrder() != dna::FaceWindingOrder::ccw)
            throw std::runtime_error("Measurements require authored DNA axes, centimeters and counterclockwise polygon winding");
        const auto count = reader_->getVertexPositionCount(mesh);
        if (!count || count > VertexLimit)
            throw std::runtime_error("Measurement mesh position count is outside the supported budget");
        if (!positions && !capacity && !polygonCount && !topologySignature)
            return count;
        if (!positions || capacity != count || !polygonCount || !topologySignature)
            throw std::runtime_error("Measurement output buffer must match the raw position count");

        const auto faces = reader_->getFaceCount(mesh);
        const auto layoutPositions = reader_->getVertexLayoutPositionIndices(mesh);
        if (!faces || faces > IndexLimit / 3 || !layoutPositions.size() || layoutPositions.size() > VertexLimit)
            throw std::runtime_error("Measurement mesh has an invalid polygon or vertex layout count");
        std::uint64_t signature = 14695981039346656037ull;
        constexpr std::uint64_t prime = 1099511628211ull;
        std::size_t corners = 0;
        for (std::uint32_t face = 0; face < faces; ++face) {
            const auto polygon = reader_->getFaceVertexLayoutIndices(mesh, face);
            if (polygon.size() < 3 || polygon.size() > IndexLimit - corners)
                throw std::runtime_error("Measurement mesh contains an invalid polygon");
            corners += polygon.size();
            // Atlas compatibility depends on the authored polygon order and winding.
            signature = (signature ^ polygon.size()) * prime;
            for (auto layout : polygon) {
                if (layout >= layoutPositions.size() || layoutPositions[layout] >= count)
                    throw std::runtime_error("Measurement polygon refers to an invalid raw position");
                signature = (signature ^ layoutPositions[layout]) * prime;
            }
        }

        const auto xs = reader_->getVertexPositionXs(mesh);
        const auto ys = reader_->getVertexPositionYs(mesh);
        const auto zs = reader_->getVertexPositionZs(mesh);
        if (xs.size() != count || ys.size() != count || zs.size() != count)
            throw std::runtime_error("Measurement mesh position arrays have inconsistent lengths");
        for (std::uint32_t i = 0; i < count; ++i) {
            if (!std::isfinite(xs[i]) || !std::isfinite(ys[i]) || !std::isfinite(zs[i]))
                throw std::runtime_error("Measurement mesh contains a non-finite raw position");
            positions[i] = {xs[i], ys[i], zs[i]};
        }
        *polygonCount = faces;
        *topologySignature = signature;
        return count;
    }

    bool FusionSurfaceVertices(const std::uint32_t* positionIds, std::uint32_t count, std::uint32_t* vertices) const {
        if (!positionIds || !vertices || !count || count > 64)
            throw std::runtime_error("Invalid fusion landmark query");
        const auto skinMesh = body_ ? BodyMesh() : HeadMesh();
        const auto part = std::find_if(lod0_.meshes.begin(), lod0_.meshes.end(),
            [skinMesh](const Mesh& mesh) { return mesh.id == skinMesh; });
        if (part == lod0_.meshes.end())
            return false;
        const auto positionCount = reader_->getVertexPositionCount(skinMesh);
        // The official body landmarks refer to the numbered 5.8 archetype topology.
        if (body_) {
            const auto faceCount = reader_->getFaceCount(skinMesh);
            if (positionCount != 30455 || faceCount != 30408)
                return false;
            const auto layoutPositions = reader_->getVertexLayoutPositionIndices(skinMesh);
            std::vector<std::vector<std::uint32_t>> faces;
            faces.reserve(faceCount);
            for (std::uint32_t index = 0; index < faceCount; ++index) {
                auto polygon = reader_->getFaceVertexLayoutIndices(skinMesh, index);
                std::vector<std::uint32_t> face;
                face.reserve(polygon.size());
                for (auto layout : polygon) {
                    if (layout >= layoutPositions.size())
                        return false;
                    face.push_back(layoutPositions[layout]);
                }
                std::sort(face.begin(), face.end());
                faces.push_back(std::move(face));
            }
            std::sort(faces.begin(), faces.end());
            std::uint64_t topology = 14695981039346656037ull;
            for (const auto& face : faces) {
                topology = (topology ^ face.size()) * 1099511628211ull;
                for (auto position : face)
                    topology = (topology ^ position) * 1099511628211ull;
            }
            if (topology != 13779575316707345297ull)
                return false;
        }
        std::vector<std::uint32_t> layouts(positionCount, UINT32_MAX);
        for (const auto layout : part->indices) {
            const auto id = reader_->getVertexLayout(skinMesh, layout).position;
            if (id < positionCount && layouts[id] == UINT32_MAX)
                layouts[id] = part->firstVertex + layout;
        }
        for (std::uint32_t i = 0; i < count; ++i) {
            const auto id = positionIds[i];
            if (id >= positionCount || layouts[id] == UINT32_MAX)
                return false;
            vertices[i] = layouts[id];
        }
        return true;
    }

    void Fuse(const Document& other, const FusionShape& shape, const Path& output, headfit::Progress progress,
        const FusionInfluence* regions = nullptr, std::uint32_t regionCount = 0,
        const Document* third = nullptr, const FusionThird* thirdShape = nullptr,
        bool characterRegions = false, float collarThird = 0) const {
        using namespace headfit;
        for (float value : {shape.shape, shape.body})
            if (!std::isfinite(value) || value < 0 || value > 1)
                throw std::runtime_error("Fusion ratios must be within 0 and 1");
        const auto& a = *reader_;
        const auto& b = *other.reader_;
        const auto& c = third ? *third->reader_ : a;
        Check(progress, 5);
        if (regionCount > 64 || (regionCount && !regions))
            throw std::runtime_error("Invalid fusion region count");
        const bool bodyRegions = characterRegions && body_;
        const float thirdBaseline = third ? thirdShape->face : 0;
        if (characterRegions) {
            ValidateRegionalFusion(other, shape, regions, regionCount, third, thirdShape, collarThird);
            if (!regionCount && shape.shape == shape.body && thirdBaseline == collarThird) {
                const Document* exact = nullptr;
                if (shape.body == 0 && collarThird == 0)
                    exact = this;
                else if (shape.body == 1 && collarThird == 0)
                    exact = &other;
                else if (shape.body == 0 && collarThird == 1)
                    exact = third;
                if (exact) {
                    exact->Export(output);
                    Check(progress, 100);
                    return;
                }
            }
        }
        if (!third && !regionCount && shape.shape == shape.body && (shape.shape == 0 || shape.shape == 1)) {
            (shape.shape == 0 ? *this : other).Export(output);
            return;
        }
        const FusionField field(shape, third ? thirdShape : nullptr, regions, regionCount,
            collarThird, basis_, unit_, characterRegions, bodyRegions);

        const auto tree = ReadJointTree(a);
        const auto worldA = NeutralWorld(tree, rig_->getNeutralJointValues());
        const auto worldB = NeutralWorld(tree, other.rig_->getNeutralJointValues());
        const auto worldC = third ? NeutralWorld(tree, third->rig_->getNeutralJointValues()) : decltype(worldA){};
        std::vector<XMVECTOR> jointWorld(tree.order.size());
        std::vector<dna::Vector3> translations(tree.order.size());
        for (auto joint : tree.order) {
            auto p = worldA[joint].r[3], q = worldB[joint].r[3];
            XMFLOAT2 ratios;
            jointWorld[joint] = field.Position(p, q, third ? worldC[joint].r[3] : p, ratios);
            auto parent = tree.parents[joint];
            translations[joint] = StorePosition(parent == joint ? jointWorld[joint] :
                XMVector3TransformNormal(jointWorld[joint] - jointWorld[parent], inverseBind_[parent]));
        }

        WriteFusion(b, c, third != nullptr, translations, output, progress,
            [&](std::uint16_t mesh, std::vector<dna::Position>& positions, std::vector<XMFLOAT2>& ratios) {
                for (std::uint32_t i = 0; i < positions.size(); ++i) {
                    if ((i & 4095) == 0)
                        Check(progress);
                    auto p = Vector(a.getVertexPosition(mesh, i)), q = Vector(b.getVertexPosition(mesh, i));
                    positions[i] = StorePosition(field.Position(p, q, third ? Vector(c.getVertexPosition(mesh, i)) : p, ratios[i]));
                }
            });
    }

    void FuseComponentTracks(const Document& other, const Document* third,
        const FusionTrack& shape, const FusionInfluence* shapeRegions, std::uint32_t shapeCount,
        const FusionTrack& skeleton, const FusionInfluence* skeletonRegions, std::uint32_t skeletonCount,
        const headfit::Vec& collarTransfer, const Path* output, Vertex* preview, std::uint32_t previewCount,
        headfit::Progress progress) const {
        using namespace headfit;
        Check(progress, 5);
        if ((!output && (!preview || previewCount != lod0_.vertexCount)) || shape.usesThird > 1 || skeleton.usesThird > 1 ||
            (!third && (shape.usesThird || skeleton.usesThird)) || !std::isfinite(collarTransfer.x) ||
            !std::isfinite(collarTransfer.y) || !std::isfinite(collarTransfer.z))
            throw std::runtime_error("Invalid split fusion tracks, donor or result buffer");
        auto* shapeThird = shape.usesThird ? third : nullptr;
        auto* skeletonThird = skeleton.usesThird ? third : nullptr;
        ValidateRegionalFusion(other, shape.shape, shapeRegions, shapeCount, shapeThird, &shape.third, shape.collarThird);
        ValidateRegionalFusion(other, skeleton.shape, skeletonRegions, skeletonCount, skeletonThird,
            &skeleton.third, skeleton.collarThird);
        const bool sameTrack = std::memcmp(&shape, &skeleton, sizeof(FusionTrack)) == 0 && shapeCount == skeletonCount &&
            (!shapeCount || std::memcmp(shapeRegions, skeletonRegions, shapeCount * sizeof(FusionInfluence)) == 0) &&
            collarTransfer.x == 0 && collarTransfer.y == 0 && collarTransfer.z == 0;
        if (sameTrack && output) {
            Fuse(other, shape.shape, *output, progress, shapeRegions, shapeCount, shapeThird, &shape.third,
                true, shape.collarThird);
            return;
        }

        const FusionField shapeField(shape.shape, shapeThird ? &shape.third : nullptr, shapeRegions, shapeCount,
            shape.collarThird, basis_, unit_, true, body_);
        const FusionField skeletonField(skeleton.shape, skeletonThird ? &skeleton.third : nullptr, skeletonRegions,
            skeletonCount, skeleton.collarThird, basis_, unit_, true, body_);
        const auto shapeCollar = shapeField.CollarDisplacement();
        const auto skeletonCollar = skeletonField.CollarDisplacement();
        const auto sharedCollar = shapeField.RawDisplacement(collarTransfer);
        const auto close = XMVectorReplicate(.000002f / unit_);
        if (!XMVector3NearEqual(skeletonCollar - shapeCollar, sharedCollar, close))
            throw std::runtime_error("Split fusion collar transfer differs from the shared body tracks");

        const auto& a = *reader_;
        const auto& b = *other.reader_;
        const auto* donorC = shapeThird || skeletonThird ? third : nullptr;
        const auto& c = donorC ? *donorC->reader_ : a;
        const auto tree = ReadJointTree(a);
        const auto worldA = NeutralWorld(tree, rig_->getNeutralJointValues());
        const auto worldB = NeutralWorld(tree, other.rig_->getNeutralJointValues());
        const auto worldC = donorC ? NeutralWorld(tree, donorC->rig_->getNeutralJointValues()) : decltype(worldA){};
        std::vector<XMVECTOR> mixedSkeleton(tree.order.size()), shapeJointDelta(tree.order.size()),
            skeletonJointDelta(tree.order.size());
        std::vector<dna::Vector3> translations(tree.order.size());
        const auto matrixTolerance = XMVectorReplicate(.00001f);
        for (auto joint : tree.order) {
            for (int row = 0; row < 3; ++row)
                if (!XMVector3NearEqual(worldA[joint].r[row], worldB[joint].r[row], matrixTolerance) ||
                    (donorC && !XMVector3NearEqual(worldA[joint].r[row], worldC[joint].r[row], matrixTolerance)))
                    throw std::runtime_error("Split fusion needs matching neutral joint axes and scales");
            auto p = worldA[joint].r[3], q = worldB[joint].r[3];
            XMFLOAT2 ignored;
            shapeJointDelta[joint] = shapeField.Position(p, q, shapeThird ? worldC[joint].r[3] : p, ignored) - p;
            mixedSkeleton[joint] = skeletonField.Position(p, q, skeletonThird ? worldC[joint].r[3] : p, ignored);
            skeletonJointDelta[joint] = mixedSkeleton[joint] - p;
            auto parent = tree.parents[joint];
            translations[joint] = StorePosition(parent == joint ? mixedSkeleton[joint] :
                XMVector3TransformNormal(mixedSkeleton[joint] - mixedSkeleton[parent], inverseBind_[parent]));
        }

        auto fill = [&](std::uint16_t mesh, std::vector<dna::Position>& positions, std::vector<XMFLOAT2>& ratios) {
            std::vector<dna::Position> shaped(sameTrack ? 0 : positions.size());
            const auto skinCount = a.getSkinWeightsCount(mesh);
            if (skinCount && skinCount != positions.size())
                throw std::runtime_error("Split fusion skin weight count differs from the raw vertex count");
            for (std::uint32_t i = 0; i < positions.size(); ++i) {
                if ((i & 4095) == 0)
                    Check(progress);
                auto p = Vector(a.getVertexPosition(mesh, i)), q = Vector(b.getVertexPosition(mesh, i));
                auto r = donorC ? Vector(c.getVertexPosition(mesh, i)) : p;
                auto next = shapeField.Position(p, q, shapeThird ? r : p, ratios[i]);
                if (!sameTrack) {
                    shaped[i] = StorePosition(next);
                    const float shapeFade = shapeField.Fade(p, q, shapeThird ? r : p);
                    const float skeletonFade = skeletonField.Fade(p, q, skeletonThird ? r : p);
                    XMVECTOR transfer = sharedCollar;
                    if (shapeFade != 0 || skeletonFade != 0) {
                        auto shapeMotion = XMVectorZero(), skeletonMotion = XMVectorZero();
                        float total = 0;
                        if (skinCount) {
                            const auto joints = a.getSkinWeightsJointIndices(mesh, i);
                            const auto weights = a.getSkinWeightsValues(mesh, i);
                            if (joints.size() != weights.size())
                                throw std::runtime_error("Split fusion skin indices and weights differ");
                            for (std::size_t k = 0; k < joints.size(); ++k) {
                                if (joints[k] >= shapeJointDelta.size() || !std::isfinite(weights[k]) || weights[k] < 0)
                                    throw std::runtime_error("Split fusion skin contains an invalid joint or weight");
                                shapeMotion += shapeJointDelta[joints[k]] * weights[k];
                                skeletonMotion += skeletonJointDelta[joints[k]] * weights[k];
                                total += weights[k];
                            }
                        }
                        if (total > 0) {
                            shapeMotion /= total;
                            skeletonMotion /= total;
                        }
                        // The donor neutral linear transforms match, so inverse-bind skin transfer is
                        // the normalized weighted difference of world joint translations.
                        transfer = shapeFade == skeletonFade ?
                            XMVectorLerp(sharedCollar, skeletonMotion - shapeMotion, shapeFade) :
                            XMVectorLerp(skeletonCollar, skeletonMotion, skeletonFade) -
                            XMVectorLerp(shapeCollar, shapeMotion, shapeFade);
                    }
                    next += transfer;
                }
                if (XMVector3IsNaN(next) || XMVector3IsInfinite(next))
                    throw std::runtime_error("Split fusion produced a non-finite vertex");
                positions[i] = StorePosition(next);
            }
            if (!sameTrack)
                CheckComponentTriangles(mesh, shaped, positions, progress);
        };

        if (output) {
            WriteFusion(b, c, shapeThird != nullptr, translations, *output, progress, fill);
            return;
        }
        Check(progress, 20);
        for (const auto& mesh : lod0_.meshes) {
            std::vector<dna::Position> raw(a.getVertexPositionCount(mesh.id));
            std::vector<XMFLOAT2> ratios(raw.size());
            fill(mesh.id, raw, ratios);
            std::vector<XMFLOAT3> canonical(raw.size());
            for (std::size_t i = 0; i < raw.size(); ++i)
                XMStoreFloat3(&canonical[i], XMVector3TransformNormal(Vector(raw[i]), basis_) * unit_);
            DrawMeshPositions(mesh, canonical, preview + mesh.firstVertex);
        }
        Check(progress, 100);
    }

    void FusePalette(const Document* const* sources, const FusionPaletteSource* collars, std::uint32_t sourceCount,
        const FusionPaletteRegion* regions, std::uint32_t regionCount, const float* shapeWeights, const float* skeletonWeights,
        const Path* output, Vertex* preview, std::uint32_t previewCount, headfit::Progress progress) const {
        using namespace headfit;
        Check(progress, 5);
        if (sourceCount < 2 || !sources || sources[0] != this || !collars || !shapeWeights ||
            regionCount > 64 || (regionCount && !regions) || (!output && (!preview || previewCount != lod0_.vertexCount)))
            throw std::runtime_error("Invalid multi-source fusion inputs");
        auto finite = [](Vec value) { return std::isfinite(value.x) && std::isfinite(value.y) && std::isfinite(value.z); };
        for (std::uint32_t index = 0; index < regionCount; ++index) {
            const auto& volume = regions[index];
            const auto radius = volume.inverseRadius;
            if (!finite(volume.center) || !finite(radius) || radius.x <= 0 || radius.y <= 0 || radius.z <= 0)
                throw std::runtime_error("Invalid multi-source fusion influence");
        }
        const auto& base = *reader_;
        const FusionPaletteField shape(collars, sourceCount, regions, regionCount, shapeWeights, basis_, unit_, body_);
        auto joints = skeletonWeights ? std::make_unique<FusionPaletteField>(collars, sourceCount, regions,
            regionCount, skeletonWeights, basis_, unit_, body_) : nullptr;
        const auto& skeleton = joints ? *joints : shape;
        const auto transferCollar = skeleton.CollarMotion() - shape.CollarMotion();
        const auto tree = ReadJointTree(base);
        std::vector<std::vector<XMMATRIX>> world(sourceCount);
        world[0] = NeutralWorld(tree, rig_->getNeutralJointValues());
        for (std::uint32_t source = 1; source < sourceCount; ++source) {
            if (!shape.Uses(source) && !skeleton.Uses(source) && source != 1)
                continue;
            const auto* donor = sources[source];
            if (!donor || !FusionLayoutMatches(*donor))
                throw std::runtime_error("An active multi-source donor has a different DNA layout");
            world[source] = NeutralWorld(tree, donor->rig_->getNeutralJointValues());
        }
        std::vector<XMVECTOR> points(sourceCount), mixed(tree.order.size()), shapeMotion(tree.order.size()), jointMotion(tree.order.size());
        std::vector<float> shares(sourceCount);
        std::vector<dna::Vector3> translations(tree.order.size());
        const auto tolerance = XMVectorReplicate(.00001f);
        for (auto joint : tree.order) {
            points[0] = world[0][joint].r[3];
            for (std::uint32_t source = 1; source < sourceCount; ++source) {
                points[source] = points[0];
                if (world[source].empty())
                    continue;
                for (int row = 0; row < 3; ++row)
                    if (!XMVector3NearEqual(world[0][joint].r[row], world[source][joint].r[row], tolerance))
                        throw std::runtime_error("Multi-source fusion requires matching neutral joint axes and scales");
                points[source] = world[source][joint].r[3];
            }
            float fade;
            mixed[joint] = skeleton.Position(points, shares.data(), fade);
            if (joints) {
                jointMotion[joint] = mixed[joint] - points[0];
                shapeMotion[joint] = shape.Position(points, shares.data(), fade) - points[0];
            }
            const auto parent = tree.parents[joint];
            translations[joint] = StorePosition(parent == joint ? mixed[joint] :
                XMVector3TransformNormal(mixed[joint] - mixed[parent], inverseBind_[parent]));
        }

        auto fill = [&](std::uint16_t mesh, std::vector<dna::Position>& positions, float* meshShares) {
            std::vector<dna::Position> untransferred(joints ? positions.size() : 0);
            const auto skinCount = base.getSkinWeightsCount(mesh);
            if (skinCount && skinCount != positions.size())
                throw std::runtime_error("Multi-source fusion skin binding count differs from its mesh");
            for (std::uint32_t vertex = 0; vertex < positions.size(); ++vertex) {
                if ((vertex & 4095) == 0)
                    Check(progress);
                points[0] = Vector(base.getVertexPosition(mesh, vertex));
                for (std::uint32_t source = 1; source < sourceCount; ++source)
                    points[source] = world[source].empty() ? points[0] : Vector(sources[source]->reader_->getVertexPosition(mesh, vertex));
                float shapeFade;
                auto effectiveShares = meshShares ? meshShares + static_cast<std::size_t>(vertex) * sourceCount : shares.data();
                auto next = shape.Position(points, effectiveShares, shapeFade);
                if (joints) {
                    untransferred[vertex] = StorePosition(next);
                    float jointFade;
                    skeleton.Position(points, shares.data(), jointFade);
                    auto transfer = transferCollar;
                    if (shapeFade != 0 || jointFade != 0) {
                        auto shaped = XMVectorZero(), bound = XMVectorZero();
                        float total = 0;
                        if (skinCount) {
                            const auto indices = base.getSkinWeightsJointIndices(mesh, vertex);
                            const auto weights = base.getSkinWeightsValues(mesh, vertex);
                            if (indices.size() != weights.size())
                                throw std::runtime_error("Multi-source fusion skin indices and weights differ");
                            for (std::size_t slot = 0; slot < indices.size(); ++slot) {
                                if (indices[slot] >= shapeMotion.size() || !std::isfinite(weights[slot]) || weights[slot] < 0)
                                    throw std::runtime_error("Multi-source fusion contains an invalid skin joint or weight");
                                shaped += shapeMotion[indices[slot]] * weights[slot];
                                bound += jointMotion[indices[slot]] * weights[slot];
                                total += weights[slot];
                            }
                        }
                        if (total > 0) {
                            shaped /= total;
                            bound /= total;
                        }
                        transfer = XMVectorLerp(skeleton.CollarMotion(), bound, jointFade) -
                            XMVectorLerp(shape.CollarMotion(), shaped, shapeFade);
                    }
                    next += transfer;
                }
                if (XMVector3IsNaN(next) || XMVector3IsInfinite(next))
                    throw std::runtime_error("Multi-source fusion produced a non-finite vertex");
                positions[vertex] = StorePosition(next);
            }
            if (joints)
                CheckComponentTriangles(mesh, untransferred, positions, progress);
        };
        if (output) {
            WriteFusionMeshes(translations, *output, progress, [&](auto& writer, std::uint16_t mesh, std::uint32_t count) {
                std::vector<dna::Position> positions(count);
                std::vector<float> ratios(static_cast<std::size_t>(count) * sourceCount);
                fill(mesh, positions, ratios.data());
                WriteFusedMesh(writer, mesh, positions, progress, [&](std::uint16_t target, std::uint32_t delta, std::uint32_t vertex) {
                    const auto* weights = ratios.data() + static_cast<std::size_t>(vertex) * sourceCount;
                    const auto original = Vector(base.getBlendShapeTargetDelta(mesh, target, delta));
                    auto result = original;
                    for (std::uint32_t source = 1; source < sourceCount; ++source)
                        if (weights[source] != 0)
                            result += (Vector(sources[source]->reader_->getBlendShapeTargetDelta(mesh, target, delta)) - original) * weights[source];
                    return StorePosition(result);
                });
            });
            return;
        }
        Check(progress, 20);
        for (const auto& mesh : lod0_.meshes) {
            std::vector<dna::Position> raw(base.getVertexPositionCount(mesh.id));
            fill(mesh.id, raw, nullptr);
            std::vector<XMFLOAT3> canonical(raw.size());
            for (std::size_t index = 0; index < raw.size(); ++index)
                XMStoreFloat3(&canonical[index], XMVector3TransformNormal(Vector(raw[index]), basis_) * unit_);
            DrawMeshPositions(mesh, canonical, preview + mesh.firstVertex);
        }
        Check(progress, 100);
    }

    std::string metadata;

private:

    static dna::Vector3 StorePosition(XMVECTOR value) {
        return {XMVectorGetX(value), XMVectorGetY(value), XMVectorGetZ(value)};
    }

    void CheckComponentTriangles(std::uint16_t mesh, const std::vector<dna::Position>& shape,
        const std::vector<dna::Position>& result, headfit::Progress progress) const {
        const auto layouts = reader_->getVertexLayoutPositionIndices(mesh);
        const auto scale = unit_ * unit_;
        const float minAreaSquared = 1e-14f / (scale * scale);
        auto area = [](XMVECTOR a, XMVECTOR b, XMVECTOR c) { return XMVector3Cross(b - a, c - a); };
        auto dot = [](XMVECTOR a, XMVECTOR b) { return XMVectorGetX(XMVector3Dot(a, b)); };
        for (std::uint32_t i = 0; i < reader_->getFaceCount(mesh); ++i) {
            if ((i & 4095) == 0)
                headfit::Check(progress);
            auto polygon = reader_->getFaceVertexLayoutIndices(mesh, i);
            if (polygon.size() < 3)
                continue;
            auto at = [&](std::size_t corner) {
                auto layout = polygon[corner];
                if (layout >= layouts.size() || layouts[layout] >= result.size())
                    throw std::runtime_error("Split fusion triangle references an invalid vertex layout");
                return layouts[layout];
            };
            const auto a = at(0);
            for (std::size_t corner = 1; corner + 1 < polygon.size(); ++corner) {
                const auto b = at(corner), c = at(corner + 1);
                auto original = area(Vector(reader_->getVertexPosition(mesh, a)), Vector(reader_->getVertexPosition(mesh, b)),
                    Vector(reader_->getVertexPosition(mesh, c)));
                auto target = area(Vector(shape[a]), Vector(shape[b]), Vector(shape[c]));
                auto next = area(Vector(result[a]), Vector(result[b]), Vector(result[c]));
                const auto reference = std::min(dot(original, original), dot(target, target));
                if (reference > minAreaSquared && dot(original, target) > 0 &&
                    (dot(next, next) < reference * .0004f || (dot(original, next) < 0 && dot(target, next) < 0)))
                    throw std::runtime_error("Split fusion would flip or collapse triangles in " +
                        Text(reader_->getMeshName(mesh)) + "; reduce the regional blend");
            }
        }
    }

    void ValidateRegionalFusion(const Document& other, const FusionShape& shape, const FusionInfluence* regions,
        std::uint32_t regionCount, const Document* third, const FusionThird* thirdShape, float collarThird) const {
        using namespace headfit;
        const auto thirdBaseline = third ? thirdShape->face : 0;
        if (regionCount > 64 || (regionCount && !regions))
            throw std::runtime_error("Invalid fusion region count");
        auto validMix = [](float second, float thirdWeight) {
            constexpr float tolerance = .000001f;
            return std::isfinite(second) && std::isfinite(thirdWeight) && second >= -tolerance &&
                thirdWeight >= -tolerance && second + thirdWeight <= 1 + tolerance;
        };
        auto finite = [](const Vec& value) {
            return std::isfinite(value.x) && std::isfinite(value.y) && std::isfinite(value.z);
        };
        if (!FusionLayoutMatches(other) || (third && !FusionLayoutMatches(*third)))
            throw std::runtime_error("Regional fusion requires matching face or body DNA layouts");
        if (!validMix(shape.shape, thirdBaseline) || !validMix(shape.body, collarThird) ||
            (!third && collarThird != 0) || !std::isfinite(shape.collarA) || !std::isfinite(shape.collarB) ||
            !finite(shape.neckDelta) ||
            (third && (!std::isfinite(thirdShape->collar) || !finite(thirdShape->neckDelta))))
            throw std::runtime_error("Invalid regional fusion or collar weights");
        if (body_ && (shape.shape != shape.body || thirdBaseline != collarThird))
            throw std::runtime_error("Body regional fusion requires a single global body mix");
        for (std::uint32_t i = 0; i < regionCount; ++i) {
            const auto& region = regions[i];
            if (!finite(region.center) || !finite(region.inverseRadius) ||
                region.inverseRadius.x <= 0 || region.inverseRadius.y <= 0 || region.inverseRadius.z <= 0 ||
                !validMix(shape.shape + region.delta.x, thirdBaseline + region.delta.y) ||
                (!third && region.delta.y != 0))
                throw std::runtime_error("Invalid regional fusion influence");
        }
    }

    bool FusionLayoutMatches(const Document& donor) const {
        const auto& a = *reader_;
        const auto& other = *donor.reader_;
        if (body_ != donor.body_ || a.getJointCount() != other.getJointCount() || a.getMeshCount() != other.getMeshCount())
            return false;
        for (std::uint16_t mesh = 0; mesh < a.getMeshCount(); ++mesh) {
            if (a.getVertexPositionCount(mesh) != other.getVertexPositionCount(mesh) ||
                a.getBlendShapeTargetCount(mesh) != other.getBlendShapeTargetCount(mesh))
                return false;
            for (std::uint16_t target = 0; target < a.getBlendShapeTargetCount(mesh); ++target)
                if (a.getBlendShapeTargetDeltaCount(mesh, target) != other.getBlendShapeTargetDeltaCount(mesh, target))
                    return false;
        }
        return true;
    }

    template<class EditMesh>
    void WriteFusionMeshes(const std::vector<dna::Vector3>& translations, const Path& output,
        headfit::Progress progress, EditMesh editMesh) const {
        using namespace headfit;
        const auto& a = *reader_;
        auto path = output.u8string();
        auto stream = rl4::makeScoped<rl4::FileStream>(path.c_str(),
            rl4::FileStream::AccessMode::Write, rl4::FileStream::OpenMode::Binary);
        auto writer = rl4::makeScoped<rl4::BinaryStreamWriter>(stream.get());
        writer->setFrom(&a, dna::DataLayer::All, dna::UnknownLayerPolicy::Preserve);
        CheckStatus("Copy fusion rig and skin binding");
        writer->setNeutralJointTranslations(translations.data(), a.getJointCount());
        for (std::uint16_t mesh = 0; mesh < a.getMeshCount(); ++mesh) {
            Check(progress, 20 + 65 * mesh / a.getMeshCount());
            auto size = a.getVertexPositionCount(mesh);
            if (size)
                editMesh(*writer, mesh, size);
        }
        Check(progress, 92);
        writer->write();
        CheckStatus("Write fused DNA");
        Check(progress, 100);
    }

    template<class Writer, class Delta>
    void WriteFusedMesh(Writer& writer, std::uint16_t mesh, const std::vector<dna::Position>& positions,
        headfit::Progress progress, Delta delta) const {
        const auto& a = *reader_;
        for (const auto& position : positions)
            if (!std::isfinite(position.x) || !std::isfinite(position.y) || !std::isfinite(position.z))
                throw std::runtime_error("Fusion produced a non-finite vertex");
        writer.setVertexPositions(mesh, positions.data(), static_cast<std::uint32_t>(positions.size()));
        auto normals = RebuildNormals(a, mesh, positions);
        writer.setVertexNormals(mesh, normals.data(), static_cast<std::uint32_t>(normals.size()));
        for (std::uint16_t target = 0; target < a.getBlendShapeTargetCount(mesh); ++target) {
            if ((target & 31) == 0)
                headfit::Check(progress);
            auto ids = a.getBlendShapeTargetVertexIndices(mesh, target);
            std::vector<dna::Delta> deltas(ids.size());
            for (std::uint32_t index = 0; index < ids.size(); ++index)
                deltas[index] = delta(target, index, ids[index]);
            if (!deltas.empty())
                writer.setBlendShapeTargetDeltas(mesh, target, deltas.data(), static_cast<std::uint32_t>(deltas.size()));
        }
    }

    template<class Fill>
    void WriteFusion(const dna::Reader& b, const dna::Reader& c, bool shapeUsesThird,
        const std::vector<dna::Vector3>& translations, const Path& output, headfit::Progress progress, Fill fill) const {
        const auto& a = *reader_;
        WriteFusionMeshes(translations, output, progress, [&](auto& writer, std::uint16_t mesh, std::uint32_t size) {
            std::vector<dna::Position> positions(size);
            std::vector<XMFLOAT2> ratios(size);
            fill(mesh, positions, ratios);
            WriteFusedMesh(writer, mesh, positions, progress, [&](std::uint16_t target, std::uint32_t index, std::uint32_t vertex) {
                const auto weights = ratios[vertex];
                auto first = Vector(a.getBlendShapeTargetDelta(mesh, target, index));
                auto second = Vector(b.getBlendShapeTargetDelta(mesh, target, index));
                auto last = shapeUsesThird ? Vector(c.getBlendShapeTargetDelta(mesh, target, index)) : first;
                return StorePosition(XMVectorLerp(first, second, weights.x) + (last - first) * weights.y);
            });
        });
    }

    pma::ScopedPtr<rl4::FileStream> stream_;
    pma::ScopedPtr<rl4::MemoryStream> memoryStream_;
    pma::ScopedPtr<rl4::BinaryStreamReader> reader_;
    pma::ScopedPtr<rl4::RigLogic> rig_;
    pma::ScopedPtr<rl4::RigInstance> instance_;
    std::vector<std::uint16_t> parents_, order_;
    std::vector<XMMATRIX> inverseBind_;
    std::unordered_map<std::string, std::uint16_t> joints_;
    std::unique_ptr<statisticalhead::Source> statisticalSource_;
    PreviewGeometry lod0_;
    // Native preview access is serialized by the document's managed gate.
    mutable std::unordered_map<std::uint16_t, PreviewGeometry> lowerLods_;
    std::vector<std::pair<float, float>> ranges_;
    std::vector<std::int8_t> rawAnimationDefaults_;
    XMMATRIX basis_{};
    float unit_ = 1;
    bool flipped_ = false;
    bool body_ = false;
    bool withLashes_ = false;
    std::uint16_t animatedMapCount_ = 0;

    static XMVECTOR Vector(dna::Vector3 p) { return XMVectorSet(p.x, p.y, p.z, 0); }

    headfit::Vec CanonicalCm(XMVECTOR value) const {
        XMFLOAT3 p;
        XMStoreFloat3(&p, XMVector3TransformNormal(value, basis_) * (unit_ * 100));
        return {p.x, p.y, p.z};
    }

    XMMATRIX CanonicalMatrix() const { return XMMatrixScaling(unit_, unit_, unit_) * basis_; }

    void SkinRawVertexIndices(std::uint16_t id, std::int32_t* indices, std::uint32_t count) const {
        if (!indices || count != lod0_.vertexCount)
            throw std::runtime_error("Skin position lookup requires a buffer matching the neutral scene");
        const auto skin = std::find_if(lod0_.meshes.begin(), lod0_.meshes.end(), [id](const Mesh& mesh) { return mesh.id == id; });
        if (skin == lod0_.meshes.end())
            throw std::runtime_error("The neutral scene has no matching LOD0 skin");
        const auto positions = reader_->getVertexLayoutPositionIndices(id);
        if (skin->firstVertex > count || positions.size() > count - skin->firstVertex)
            throw std::runtime_error("Skin position lookup has an invalid vertex layout");
        std::fill_n(indices, count, -1);
        for (std::size_t i = 0; i < positions.size(); ++i) {
            if (positions[i] >= reader_->getVertexPositionCount(id))
                throw std::runtime_error("Skin position lookup has an invalid raw vertex index");
            indices[skin->firstVertex + i] = static_cast<std::int32_t>(positions[i]);
        }
    }

    static std::uint64_t SculptTopologySignature(const shoulderfit::SkinLod& skin) {
        constexpr std::uint64_t prime = 1099511628211ull;
        std::uint64_t signature = (14695981039346656037ull ^ skin.positions.size()) * prime;
        for (const auto& triangle : skin.triangles)
            for (const auto vertex : triangle)
                signature = (signature ^ vertex) * prime;
        return signature;
    }

    struct SculptPose {
        sculpt::CheckPose kind;
        std::array<std::string_view, 2> controls;
        float amount = 1;
    };

    static constexpr SculptPose SculptJawPose{sculpt::CheckPose::Jaw, {"CTRL_C_jaw.ty", ""}};
    static constexpr SculptPose SculptPoses[]{
        {sculpt::CheckPose::Blink, {"CTRL_L_eye_blink.ty", "CTRL_R_eye_blink.ty"}},
        SculptJawPose,
        {sculpt::CheckPose::Smile, {"CTRL_L_mouth_cornerPull.ty", "CTRL_R_mouth_cornerPull.ty"}}
    };
    static constexpr SculptPose SculptEyePoses[]{
        SculptPoses[0],
        {sculpt::CheckPose::HalfBlink, {"CTRL_L_eye_blink.ty", "CTRL_R_eye_blink.ty"}, .5f},
        {sculpt::CheckPose::LookUp, {"CTRL_L_eye.ty", "CTRL_R_eye.ty"}, .72f},
        {sculpt::CheckPose::LookDown, {"CTRL_L_eye.ty", "CTRL_R_eye.ty"}, -.72f}
    };

    template<class Sample>
    static void ForEachSculptFacePose(bool eyes, Sample sample) {
        for (const auto& pose : SculptPoses)
            sample(pose);
        if (eyes)
            for (std::size_t i = 1; i < std::size(SculptEyePoses); ++i)
                sample(SculptEyePoses[i]);
    }

    std::vector<XMMATRIX> SculptPoseSkin(std::uint16_t lod, const SculptPose& pose, rl4::RigInstance& instance) const {
        auto controls = instance.getGUIControlValues();
        for (std::uint16_t i = 0; i < controls.size(); ++i) {
            const auto name = Text(reader_->getGUIControlName(i));
            const bool driven = name == pose.controls[0] || name == pose.controls[1];
            const auto [minimum, maximum] = ranges_[i];
            const float scale = pose.kind == sculpt::CheckPose::LookUp ? maximum :
                pose.kind == sculpt::CheckPose::LookDown ? -minimum : 1.f;
            controls[i] = std::clamp(driven ? pose.amount * scale : 0.f, minimum, maximum);
        }
        instance.setLOD(lod);
        rig_->mapGUIToRawControls(&instance);
        rig_->calculate(&instance);
        return SkinMatrices(instance, nullptr, {});
    }

    std::vector<headfit::Vec> SampleSculptPose(std::uint16_t mesh, std::uint16_t lod, const SculptPose& pose,
        rl4::RigInstance& instance, std::vector<sculpt::SkinAxes>* axes = nullptr, std::vector<XMMATRIX>* transforms = nullptr) const {
        auto joints = SculptPoseSkin(lod, pose, instance);
        const auto positions = PoseMeshPositions(mesh, joints, instance.getBlendShapeOutputs(), axes);
        if (transforms)
            *transforms = std::move(joints);
        std::vector<headfit::Vec> result;
        result.reserve(positions.size());
        for (const auto& point : positions)
            result.push_back(headfit::Vec{point.x, point.y, point.z} * 100);
        return result;
    }

    sculpt::PosedSurface SampleSculptEyeBinding(std::uint16_t mesh, std::uint16_t lod, const SculptPose& pose,
        rl4::RigInstance& instance, SculptEyes eyes, const std::vector<int>& branches) const {
        using namespace headfit;
        std::vector<XMMATRIX> transforms;
        sculpt::PosedSurface sample;
        sample.positions = SampleSculptPose(mesh, lod, pose, instance, &sample.axes,
            (eyes.FitsOrbit(0) || eyes.FitsOrbit(1)) && !branches.empty() ? &transforms : nullptr);
        if (transforms.empty() || reader_->getSkinWeightsCount(mesh) == 0)
            return sample;

        // Rebase translations in the posed parent frame, matching the two bind translations written to DNA.
        const auto canonical = XMMatrixTranspose(basis_);
        auto rotate = [&](std::uint16_t joint, Vec p) {
            if (joint >= transforms.size())
                return p;
            XMFLOAT3 result;
            XMStoreFloat3(&result, XMVector3TransformNormal(XMVectorSet(p.x, p.y, p.z, 0),
                canonical * transforms[joint] * basis_));
            return Vec{result.x, result.y, result.z};
        };
        auto shift = [&](std::uint16_t joint) { return branches[joint] >= 0 ? eyes.Move(branches[joint]) : Vec{}; };
        std::vector<Vec> moved(branches.size()), rebase(branches.size());
        for (const auto joint : order_) {
            const auto parent = parents_[joint];
            moved[joint] = parent == joint ? shift(joint) : moved[parent] + rotate(parent, shift(joint) - shift(parent));
            rebase[joint] = moved[joint] - rotate(joint, shift(joint));
        }
        sample.bindOffsets.resize(sample.positions.size());
        for (std::uint32_t i = 0; i < sample.positions.size(); ++i) {
            const auto weights = reader_->getSkinWeightsValues(mesh, i);
            const auto joints = reader_->getSkinWeightsJointIndices(mesh, i);
            Vec displacement{};
            float total = 0;
            for (std::size_t w = 0; w < weights.size(); ++w) {
                displacement += rebase[joints[w]] * weights[w];
                total += weights[w];
            }
            if (total > 0)
                sample.bindOffsets[i] = displacement / total;
        }
        return sample;
    }

    void ValidateSculptFacePoses(const Document& edited, headfit::Progress progress, bool eyes = false) const {
        const auto source = rl4::makeScoped<rl4::RigInstance>(rig_.get());
        const auto target = rl4::makeScoped<rl4::RigInstance>(edited.rig_.get());
        for (std::uint16_t lod = 0; lod < reader_->getLODCount(); ++lod) {
            const auto skin = ReadSkinLod(lod, "head");
            const auto neutral = edited.ReadSkinLod(lod, "head");
            auto validate = [&](const SculptPose& pose) {
                headfit::Check(progress);
                const auto before = SampleSculptPose(skin.mesh, lod, pose, *source);
                const auto after = edited.SampleSculptPose(skin.mesh, lod, pose, *target);
                sculpt::ValidateTriangles(before, after, skin.triangles, progress, lod, pose.kind, &neutral.positions);
            };
            ForEachSculptFacePose(eyes, validate);
        }
    }

    void ValidateSculptDentalPoses(const Document& edited, const std::vector<std::vector<headfit::Vec>>& moves,
        headfit::Progress progress) const {
        const auto source = rl4::makeScoped<rl4::RigInstance>(rig_.get());
        const auto target = rl4::makeScoped<rl4::RigInstance>(edited.rig_.get());
        const SculptPose jaw{sculpt::CheckPose::DentitionJaw, SculptJawPose.controls};
        for (std::uint16_t lod = 0; lod < reader_->getLODCount(); ++lod) {
            for (auto mesh : reader_->getMeshIndicesForLOD(lod)) {
                if (moves[mesh].empty() || !IsDentalMesh(Text(reader_->getMeshName(mesh))))
                    continue;
                headfit::Check(progress);
                const auto [neutral, triangles] = edited.ReadHeadSurface(mesh);
                const auto before = SampleSculptPose(mesh, lod, jaw, *source);
                const auto after = edited.SampleSculptPose(mesh, lod, jaw, *target);
                sculpt::ValidateTriangles(before, after, triangles, progress, lod, jaw.kind, &neutral);
            }
        }
    }

    void CheckPalette(const XMFLOAT4X4* palette, std::uint32_t joints) const {
        if ((palette || joints) && (!palette || joints != parents_.size()))
            throw std::runtime_error("Wardrobe skin palette must cover all DNA joints or be omitted");
    }

    void CopyPalette(const std::vector<XMMATRIX>& skin, XMFLOAT4X4* palette) const {
        if (!palette)
            return;
        const auto basis = CanonicalMatrix();
        const auto inverse = XMMatrixInverse(nullptr, basis);
        // Conjugate row-vector skin transforms so callers can pose canonical
        // accessory positions directly in meters with the same linked rig.
        for (std::size_t i = 0; i < skin.size(); ++i)
            XMStoreFloat4x4(palette + i, inverse * skin[i] * basis);
    }

    std::vector<XMMATRIX> ReadCanonicalAnimation(const XMFLOAT4X4* palette, std::uint32_t joints, std::uint16_t lod) {
        if (joints != parents_.size())
            throw std::runtime_error("Body animation must cover the current DNA skeleton");
        instance_->setLOD(lod);
        const auto basis = CanonicalMatrix();
        const auto inverse = XMMatrixInverse(nullptr, basis);
        std::vector<XMMATRIX> skin(joints);
        for (std::uint32_t i = 0; i < joints; ++i) {
            const auto& item = palette[i];
            const auto matrix = XMLoadFloat4x4(&item);
            if (XMMatrixIsNaN(matrix) || XMMatrixIsInfinite(matrix) || std::abs(item._14) > 0.00001f ||
                std::abs(item._24) > 0.00001f || std::abs(item._34) > 0.00001f || std::abs(item._44 - 1) > 0.00001f)
                throw std::runtime_error("Body animation requires finite affine joint transforms");
            skin[i] = basis * matrix * inverse;
        }
        return skin;
    }

    std::uint16_t RequireJoint(const char* name) const {
        auto it = joints_.find(name);
        if (it == joints_.end())
            throw std::runtime_error(std::string("Missing body joint: ") + name);
        return it->second;
    }

    std::vector<XMMATRIX> HandActionRotations(const HandAction& action) const {
        std::vector<XMMATRIX> result(parents_.size(), XMMatrixIdentity());
        const auto joint = [&](const std::string& name) { return RequireJoint(name.c_str()); };
        const auto position = [&](const std::string& name) {
            return XMVector3TransformNormal(XMMatrixInverse(nullptr, inverseBind_[joint(name)]).r[3], basis_);
        };
        const auto rotate = [&](const std::string& name, FXMVECTOR from, FXMVECTOR to, float angle) {
            if (angle == 0)
                return;
            const auto axis = XMVector3Cross(from, to);
            if (!(XMVectorGetX(XMVector3LengthSq(axis)) > 1e-10f))
                throw std::runtime_error("Cannot determine a hinge for the authored hand motion");
            const auto rotation = XMMatrixRotationAxis(axis, XMConvertToRadians(angle));
            const auto index = joint(name), parent = parents_[index];
            auto axes = parent == index ? basis_ : XMMatrixInverse(nullptr, inverseBind_[parent]) * basis_;
            axes.r[3] = XMVectorSet(0, 0, 0, 1);
            result[index] = axes * rotation * XMMatrixInverse(nullptr, axes);
        };
        for (const std::string suffix : {"_l", "_r"}) {
            const auto palm = position("middle_01_palm" + suffix) - position("middle_01_mcp" + suffix);
            const auto middle = position("middle_01" + suffix);
            rotate("hand" + suffix, middle - position("hand" + suffix), palm, action.wrist);
            for (const std::string finger : {"index", "middle", "ring", "pinky"}) {
                const auto one = finger + "_01" + suffix;
                const auto two = finger + "_02" + suffix;
                const auto three = finger + "_03" + suffix;
                const auto first = position(two) - position(one);
                const auto second = position(three) - position(two);
                rotate(one, first, palm, action.first);
                rotate(two, second, palm, action.second);
                rotate(three, second, palm, action.third);
                rotate(finger + "_01_half" + suffix, first, palm, -.5f * action.first);
                rotate(finger + "_02_half" + suffix, second, palm, -.5f * action.second);
                rotate(finger + "_03_half" + suffix, second, palm, -.5f * action.third);
                if (finger != "middle")
                    rotate(one, first, position(one) - middle, action.spread * (finger == "ring" ? .55f : 1));
            }
            const auto thumb1 = "thumb_01" + suffix, thumb2 = "thumb_02" + suffix, thumb3 = "thumb_03" + suffix;
            rotate(thumb1, position(thumb2) - position(thumb1), position("index_02" + suffix) - position(thumb1), action.oppose);
            const auto distal = position(thumb3) - position(thumb2);
            rotate(thumb2, distal, palm, action.thumbFlex);
            rotate(thumb3, distal, palm, .5f * action.thumbFlex);
        }
        return result;
    }

    std::vector<XMMATRIX> BodyRotations(const BodyPose& pose, LiveHeadTilt tilt) const {
        auto verify = [](float angle, float min, float max) {
            if (!std::isfinite(angle) || angle < min || angle > max)
                throw std::runtime_error("Body preview angle is out of range");
        };
        verify(pose.leftArm, 0, 65); verify(pose.rightArm, 0, 65);
        verify(pose.leftElbow, 0, 105); verify(pose.rightElbow, 0, 105);
        verify(pose.leftKnee, 0, 100); verify(pose.rightKnee, 0, 100);
        verify(pose.headTurn, -55, 55);
        verify(tilt.pitch, -45, 45); verify(tilt.roll, -45, 45);
        std::vector<XMMATRIX> result(parents_.size(), XMMatrixIdentity());
        auto jointPosition = [&](std::uint16_t joint) {
            return XMVector3TransformNormal(XMMatrixInverse(nullptr, inverseBind_[joint]).r[3], basis_);
        };
        auto applyRotation = [&](std::uint16_t joint, FXMMATRIX rotation) {
            auto parent = parents_[joint];
            auto axes = parent == joint ? basis_ : XMMatrixInverse(nullptr, inverseBind_[parent]) * basis_;
            axes.r[3] = XMVectorSet(0, 0, 0, 1);
            result[joint] = axes * rotation * XMMatrixInverse(nullptr, axes);
        };
        auto rotate = [&](std::uint16_t joint, FXMVECTOR axis, float angle) {
            applyRotation(joint, XMMatrixRotationAxis(axis, XMConvertToRadians(angle)));
        };
        auto lift = [&](const char* name, float angle) {
            if (angle == 0) return;
            auto joint = RequireJoint(name);
            auto sign = XMVectorGetX(jointPosition(joint)) < 0 ? -1.0f : 1.0f;
            rotate(joint, XMVectorSet(0, 0, 1, 0), angle * sign);
        };
        auto bend = [&](const char* name, const char* child, float angle, float forward) {
            if (angle == 0) return;
            auto joint = RequireJoint(name);
            auto axis = XMVector3Cross(jointPosition(RequireJoint(child)) - jointPosition(joint),
                XMVectorSet(0, 0, forward, 0));
            if (XMVectorGetX(XMVector3LengthSq(axis)) < 1e-10f)
                throw std::runtime_error(std::string("Cannot determine a hinge for: ") + name);
            rotate(joint, XMVector3Normalize(axis), angle);
        };
        lift("upperarm_l", pose.leftArm); lift("upperarm_r", pose.rightArm);
        bend("lowerarm_l", "hand_l", pose.leftElbow, 1); bend("lowerarm_r", "hand_r", pose.rightElbow, 1);
        bend("calf_l", "foot_l", pose.leftKnee, -1); bend("calf_r", "foot_r", pose.rightKnee, -1);
        if (tilt.pitch != 0 || tilt.roll != 0) {
            // UE FRotator is intrinsic yaw, then pitch, then roll. In our forward +Z, up +Y, right +X basis
            // this is roll(-Z) * pitch(-X) * yaw(+Y) for row vectors.
            auto rotation = XMMatrixRotationZ(XMConvertToRadians(-tilt.roll)) *
                XMMatrixRotationX(XMConvertToRadians(-tilt.pitch)) * XMMatrixRotationY(XMConvertToRadians(pose.headTurn));
            auto total = XMQuaternionNormalize(XMQuaternionRotationMatrix(rotation));
            auto rotateShare = [&](const char* joint, float share) {
                auto partial = XMQuaternionSlerp(XMQuaternionIdentity(), total, share);
                applyRotation(RequireJoint(joint), XMMatrixRotationQuaternion(partial));
            };
            rotateShare("neck_01", .30f);
            rotateShare("neck_02", .35f);
            rotateShare("head", .35f);
        } else if (pose.headTurn != 0) {
            auto up = XMVectorSet(0, 1, 0, 0);
            rotate(RequireJoint("neck_01"), up, pose.headTurn * .30f);
            rotate(RequireJoint("neck_02"), up, pose.headTurn * .35f);
            rotate(RequireJoint("head"), up, pose.headTurn * .35f);
        }
        return result;
    }

    std::uint16_t HeadMesh() const {
        std::uint16_t head = UINT16_MAX;
        for (auto id : reader_->getMeshIndicesForLOD(0))
            if (Text(reader_->getMeshName(id)) == "head_lod0_mesh")
                head = id;
        if (head == UINT16_MAX || !reader_->getVertexPositionCount(head) ||
            reader_->getSkinWeightsCount(head) != reader_->getVertexPositionCount(head))
            throw std::runtime_error("A complete MetaHuman template head with skin weights is required");
        return head;
    }

    std::uint16_t BodyMesh() const {
        if (body_) {
            for (auto id : reader_->getMeshIndicesForLOD(0))
                if (Text(reader_->getMeshName(id)) == "body_lod0_mesh" && reader_->getVertexPositionCount(id))
                    return id;
        }
        throw std::runtime_error("Body parameters require a complete MetaHuman body DNA");
    }

    std::vector<bool> NeckToWaistArms(const JointTree& tree) const {
        std::vector<bool> arms(tree.parents.size());
        for (auto joint : tree.order) {
            const auto parent = tree.parents[joint];
            arms[joint] = neckwaist::IsArm(Text(reader_->getJointName(joint))) || (joint != parent && arms[parent]);
        }
        return arms;
    }

    float NeckToWaistArmWeight(std::uint16_t mesh, std::uint32_t vertex, const std::vector<bool>& arms) const {
        if (!reader_->getSkinWeightsCount(mesh))
            return 0;
        const auto ids = reader_->getSkinWeightsJointIndices(mesh, vertex);
        const auto weights = reader_->getSkinWeightsValues(mesh, vertex);
        if (ids.size() != weights.size())
            throw std::runtime_error("Neck-to-waist arm skin data is incomplete");
        float total = 0;
        for (std::size_t i = 0; i < ids.size(); ++i) {
            if (ids[i] >= arms.size())
                throw std::runtime_error("Neck-to-waist arm skin refers to a missing joint");
            if (arms[ids[i]])
                total += weights[i];
        }
        return total;
    }

    shoulderfit::SkinLod ReadSkinLod(std::uint16_t lod, const char* component) const {
        const auto name = std::string(component) + "_lod" + std::to_string(lod) + "_mesh";
        const auto meshes = reader_->getMeshIndicesForLOD(lod);
        const auto mesh = std::find_if(meshes.begin(), meshes.end(), [&](std::uint16_t id) {
            return id < reader_->getMeshCount() && Text(reader_->getMeshName(id)) == name;
        });
        if (mesh == meshes.end())
            throw std::runtime_error("This edit requires the authored skin mesh at every LOD");
        auto [positions, triangles] = ReadHeadSurface(*mesh);
        return {*mesh, std::move(positions), std::move(triangles), {}, {}, {}};
    }

    std::vector<shoulderfit::SkinLod> ReadAuthoredHeadSkinLods(headfit::Progress progress) const {
        if (body_ || reader_->getLODCount() != shoulderfit::CollarCounts.size() ||
            MeasurementMesh(nullptr, 0, nullptr, nullptr) != 24049)
            throw std::runtime_error("This head edit requires the complete authored head mesh and eight skin LODs");
        std::vector<shoulderfit::SkinLod> lods;
        for (std::uint16_t lod = 0; lod < reader_->getLODCount(); ++lod) {
            headfit::Check(progress, 8 + lod * 5);
            lods.push_back(ReadSkinLod(lod, "head"));
        }
        return lods;
    }

    std::unique_ptr<statisticalhead::Source> ReadStatisticalHeadSource(headfit::Progress progress) const {
        using namespace headfit;
        std::vector<XMFLOAT3> raw(statisticalhead::PositionCount);
        std::uint32_t polygonCount = 0;
        std::uint64_t signature = 0;
        if (MeasurementMesh(raw.data(), static_cast<std::uint32_t>(raw.size()), &polygonCount, &signature) != raw.size() ||
            polygonCount != 24002 || signature != 11501115153506418791ull)
            throw std::runtime_error("Statistical head editing requires the authored MetaHuman 5.8 face topology");

        auto result = std::make_unique<statisticalhead::Source>();
        result->meshes = ReadAuthoredHeadSkinLods(progress);
        float collarTop = -INFINITY;
        for (std::size_t lod = 0; lod < result->meshes.size(); ++lod) {
            Check(progress);
            const auto& skin = result->meshes[lod];
            const auto boundary = shoulderfit::Boundary(skin.triangles);
            if (boundary.size() != shoulderfit::CollarCounts[lod])
                throw std::runtime_error("Statistical head editing requires the authored neck boundary in every LOD");
            for (const auto& edge : boundary)
                collarTop = std::max({collarTop, skin.positions[edge[0]].y, skin.positions[edge[1]].y});
        }
        result->lockBelow = collarTop + .2f;
        for (auto position : result->meshes.front().positions)
            result->bounds.Add(position);
        const auto tree = ReadJointTree(*reader_);
        const auto world = NeutralWorld(tree, rig_->getNeutralJointValues());
        const auto eyeLeft = RequireJoint("FACIAL_L_Eye"), eyeRight = RequireJoint("FACIAL_R_Eye");
        auto center = [&](std::uint16_t joint) { return CanonicalCm(world[joint].r[3]); };
        result->attachmentCenters = {center(eyeLeft), center(eyeRight),
            (center(RequireJoint("FACIAL_C_TeethUpper")) + center(RequireJoint("FACIAL_C_TeethLower"))) * .5f};
        result->rigidJoints.resize(reader_->getJointCount(), -1);
        result->rigidJoints[eyeLeft] = 0;
        result->rigidJoints[eyeRight] = 1;
        for (std::uint16_t joint = 0; joint < reader_->getJointCount(); ++joint) {
            const auto name = Text(reader_->getJointName(joint));
            if (name == "FACIAL_C_Jaw" || name.find("_Teeth") != std::string::npos || name.find("_Tongue") != std::string::npos)
                result->rigidJoints[joint] = 2;
            if (const auto group = result->rigidJoints[joint]; group >= 0)
                result->rigidJointPositions[group].push_back(center(joint));
        }
        result->rigidMeshes.resize(reader_->getMeshCount(), -1);
        for (std::uint16_t mesh = 0; mesh < reader_->getMeshCount(); ++mesh) {
            Check(progress);
            const auto name = Text(reader_->getMeshName(mesh));
            if (BeginsWithIgnoreCase(name, "eyeleft_lod")) result->rigidMeshes[mesh] = 0;
            if (BeginsWithIgnoreCase(name, "eyeright_lod")) result->rigidMeshes[mesh] = 1;
            if (BeginsWithIgnoreCase(name, "teeth_lod") || BeginsWithIgnoreCase(name, "saliva_lod"))
                result->rigidMeshes[mesh] = 2;
            if (!BeginsWithIgnoreCase(name, "head_lod") && reader_->getFaceCount(mesh)) {
                auto [positions, triangles] = ReadHeadSurface(mesh);
                result->meshes.push_back({mesh, std::move(positions), std::move(triangles), {}, {}, {}});
            }
        }
        return result;
    }

    HeadProportionFrame BuildHeadProportionFrame(const std::vector<shoulderfit::SkinLod>& lods,
        headfit::Progress progress) const {
        using namespace headfit;
        float collarTop = -INFINITY;
        for (std::size_t lod = 0; lod < lods.size(); ++lod) {
            Check(progress);
            const auto boundary = shoulderfit::Boundary(lods[lod].triangles);
            if (boundary.size() != shoulderfit::CollarCounts[lod])
                throw std::runtime_error("Head proportions require the authored neck boundary in every LOD");
            for (const auto& edge : boundary)
                collarTop = std::max({collarTop, lods[lod].positions[edge[0]].y, lods[lod].positions[edge[1]].y});
        }
        const auto tree = ReadJointTree(*reader_);
        const auto world = NeutralWorld(tree, rig_->getNeutralJointValues());
        const auto pivot = CanonicalCm(world[RequireJoint("head")].r[3]);
        float attachmentBottom = INFINITY;
        for (std::uint16_t mesh = 0; mesh < reader_->getMeshCount(); ++mesh) {
            if (!IsHeadProportionAttachment(Text(reader_->getMeshName(mesh))))
                continue;
            for (std::uint32_t vertex = 0; vertex < reader_->getVertexPositionCount(mesh); ++vertex) {
                if ((vertex & 1023) == 0)
                    Check(progress);
                const auto point = CanonicalCm(Vector(reader_->getVertexPosition(mesh, vertex)));
                if (!std::isfinite(Dot(point, point)))
                    throw std::runtime_error("Head proportion attachments contain a non-finite position");
                attachmentBottom = std::min(attachmentBottom, point.y);
            }
        }
        for (const auto name : {"FACIAL_L_Eye", "FACIAL_R_Eye", "FACIAL_C_TeethUpper", "FACIAL_C_TeethLower", "FACIAL_C_Jaw"})
            attachmentBottom = std::min(attachmentBottom, CanonicalCm(world[RequireJoint(name)].r[3]).y);
        const float lockBelow = collarTop + .2f;
        const float fullAbove = std::min(lockBelow + 6.f, attachmentBottom - .1f);
        const float span = fullAbove - lockBelow;
        const float pivotDistance = std::max(std::abs(pivot.y - lockBelow), std::abs(pivot.y - fullAbove));
        // Smoothstep has derivative at most 1.5 / span. Bound the change in Y slope for every allowed ratio.
        if (!std::isfinite(Dot(pivot, pivot)) || span < 3.5f || pivot.y <= lockBelow || pivotDistance >= 6 * span)
            throw std::runtime_error("There is insufficient neck space to scale the head and preserve the eyes and teeth");
        return {pivot * .01f, lockBelow * .01f, fullAbove * .01f};
    }

    std::unique_ptr<shoulderfit::Field> BuildAcrossShoulderField(headfit::Progress progress,
        const shoulderfit::NeckFrame* neck = nullptr) const {
        if (neck) {
            const auto tree = ReadJointTree(*reader_);
            const auto world = NeutralWorld(tree, rig_->getNeutralJointValues());
            const float jawY = CanonicalCm(world[RequireJoint("FACIAL_C_Jaw")].r[3]).y;
            if (!std::isfinite(neck->upperY) || neck->upperY > jawY - .5f + .001f)
                throw shoulderfit::Rejected("Neck circumference must stop below the jaw");
        }
        auto lods = ReadAuthoredHeadSkinLods(progress);
        auto jawLods = neck ? ReadJawPoseSkinLods(lods, progress) : std::vector<shoulderfit::NeckJawSample>{};
        auto result = std::make_unique<shoulderfit::Field>(std::move(lods), progress, neck, jawLods);
        headfit::Check(progress, 68);
        return result;
    }

    std::vector<shoulderfit::NeckJawSample> ReadJawPoseSkinLods(const std::vector<shoulderfit::SkinLod>& lods,
        headfit::Progress progress) const {
        auto pose = rl4::makeScoped<rl4::RigInstance>(rig_.get());
        auto gui = pose->getGUIControlValues();
        bool found = false;
        for (std::uint16_t i = 0; i < gui.size(); ++i) {
            const bool jaw = Text(reader_->getGUIControlName(i)) == "CTRL_C_jaw.ty";
            found |= jaw;
            gui[i] = std::clamp(jaw ? .8f : 0.0f, ranges_[i].first, ranges_[i].second);
        }
        if (!found)
            throw std::runtime_error("Neck circumference requires the authored jaw control");
        std::vector<shoulderfit::NeckJawSample> result;
        result.reserve(lods.size());
        const BodyPose turn{0, 0, 0, 0, 0, 0, -40};
        for (std::uint16_t i = 0; i < lods.size(); ++i) {
            headfit::Check(progress);
            pose->setLOD(i);
            rig_->mapGUIToRawControls(pose.get());
            rig_->calculate(pose.get());
            auto sample = [&](const BodyPose* bodyPose) {
                const auto skin = SkinMatrices(*pose, bodyPose, {});
                const auto positions = PoseMeshPositions(lods[i].mesh, skin, pose->getBlendShapeOutputs());
                std::vector<headfit::Vec> converted;
                converted.reserve(positions.size());
                for (const auto& point : positions)
                    converted.push_back({point.x * 100, point.y * 100, point.z * 100});
                return converted;
            };
            result.push_back({sample(nullptr), sample(&turn)});
        }
        return result;
    }

    bodyparams::Profile BodyParameterProfile(float headTopMeters, float collarBottomMeters,
        const std::vector<headfit::Vec>& positions, const std::vector<headfit::Triangle>& triangles,
        headfit::Progress progress) const {
        const auto tree = ReadJointTree(*reader_);
        const auto world = NeutralWorld(tree, rig_->getNeutralJointValues());
        auto point = [&](const char* name) { return CanonicalCm(world[RequireJoint(name)].r[3]); };
        const bodyparams::Arm left{point("upperarm_l"), point("lowerarm_l"), point("hand_l")};
        const bodyparams::Arm right{point("upperarm_r"), point("lowerarm_r"), point("hand_r")};
        const auto center = (point("thigh_l") + point("thigh_r")) * .5f;
        const float leftKneeY = point("calf_l").y, rightKneeY = point("calf_r").y;
        return {left, right, center, leftKneeY, rightKneeY, headTopMeters * 100, collarBottomMeters * 100,
            positions, triangles, progress};
    }

    std::vector<teethparams::Binding> TeethBinding(std::uint16_t mesh, bool teeth) const {
        const auto upper = joints_.find("FACIAL_C_TeethUpper"), lower = joints_.find("FACIAL_C_TeethLower");
        if (upper == joints_.end() || lower == joints_.end())
            throw std::runtime_error("Face DNA lacks independent upper and lower teeth joints");
        std::vector<teethparams::Binding> result(reader_->getVertexPositionCount(mesh));
        std::vector<bool> tongues(reader_->getJointCount());
        for (const auto& [name, joint] : joints_)
            tongues[joint] = name.find("Tongue") != std::string::npos;
        for (std::uint32_t i = 0; i < result.size(); ++i) {
            auto indices = reader_->getSkinWeightsJointIndices(mesh, i);
            auto weights = reader_->getSkinWeightsValues(mesh, i);
            if (indices.size() != weights.size())
                throw std::runtime_error("Teeth skin binding indices and weights differ");
            for (std::size_t j = 0; j < indices.size(); ++j) {
                const auto joint = indices[j];
                const auto weight = weights[j];
                if (joint >= tongues.size() || !std::isfinite(weight))
                    throw std::runtime_error("Teeth skin binding contains an invalid joint or weight");
                if (joint == upper->second)
                    result[i].upper += weight;
                else if (joint == lower->second)
                    result[i].lower += weight;
                else if (tongues[joint])
                    result[i].tongue += weight;
            }
        }
        if (!teeth)
            return result;

        // The dental atlas identifies the upper and lower crown and gum
        // regions, including the distant LOD with simplified lip skinning.
        const auto positions = reader_->getVertexLayoutPositionIndices(mesh);
        const auto texCoords = reader_->getVertexLayoutTextureCoordinateIndices(mesh);
        const auto textureCount = reader_->getVertexTextureCoordinateCount(mesh);
        if (positions.size() != texCoords.size())
            throw std::runtime_error("Teeth vertex and texture layout counts differ");
        for (std::size_t i = 0; i < positions.size(); ++i) {
            if (positions[i] >= result.size() || texCoords[i] >= textureCount)
                throw std::runtime_error("Teeth vertex layout references an invalid position or texture coordinate");
            const float v = reader_->getVertexTextureCoordinate(mesh, texCoords[i]).v;
            auto& binding = result[positions[i]];
            if (v >= .815f && v <= 1)
                binding.upperV = std::max(binding.upperV, v);
            else if (v >= .61f && v < .801f)
                binding.lowerV = std::max(binding.lowerV, v);
        }
        for (auto& binding : result) {
            if (binding.upper + binding.lower + binding.tongue > .01f)
                continue;
            if (binding.upperV > 0)
                binding.upper = 1;
            else if (binding.lowerV > 0)
                binding.lower = 1;
        }
        return result;
    }

    static bool IsDentalMesh(std::string_view name) {
        return BeginsWithIgnoreCase(name, "teeth_") || BeginsWithIgnoreCase(name, "saliva_");
    }

    static bool IsSculptLidMesh(std::string_view name) {
        return BeginsWithIgnoreCase(name, "eyelashes_") || BeginsWithIgnoreCase(name, "eyeedge_") ||
            BeginsWithIgnoreCase(name, "cartilage_");
    }

    static bool IsSculptHiddenEyeDetail(std::string_view name) {
        return BeginsWithIgnoreCase(name, "eyeshell_") || BeginsWithIgnoreCase(name, "eyeedge_") ||
            BeginsWithIgnoreCase(name, "cartilage_");
    }

    static bool IsSculptGlobeMesh(std::string_view name) {
        return BeginsWithIgnoreCase(name, "eyeleft_") || BeginsWithIgnoreCase(name, "eyeright_") ||
            BeginsWithIgnoreCase(name, "eyeshell_");
    }

    std::vector<int> SculptEyeBranches(SculptEyes eyes) const {
        const auto left = RequireJoint("FACIAL_L_Eye"), right = RequireJoint("FACIAL_R_Eye");
        std::vector<int> branches(parents_.size(), -1);
        for (auto joint : order_) {
            const auto name = Text(reader_->getJointName(joint));
            if (joint == left || (eyes.FitsOrbit(0) && (BeginsWithIgnoreCase(name, "facial_l_eyelid") ||
                    BeginsWithIgnoreCase(name, "facial_l_eyecorner"))))
                branches[joint] = 0;
            else if (joint == right || (eyes.FitsOrbit(1) && (BeginsWithIgnoreCase(name, "facial_r_eyelid") ||
                    BeginsWithIgnoreCase(name, "facial_r_eyecorner"))))
                branches[joint] = 1;
            else
                branches[joint] = branches[parents_[joint]];
        }
        return branches;
    }

    std::vector<SculptLidLink> SculptLidLinks(std::uint16_t mesh, const headfit::Surface& surface,
        const std::array<headfit::Vec, 2>& centres, headfit::Progress progress) const {
        const auto count = reader_->getVertexPositionCount(mesh);
        std::vector<SculptLidLink> links(count);
        for (std::uint32_t vertex = 0; vertex < count; ++vertex) {
            if ((vertex & 1023) == 0)
                headfit::Check(progress);
            const auto point = CanonicalCm(Vector(reader_->getVertexPosition(mesh, vertex)));
            const auto hit = surface.Closest(point, {}, INFINITY, -1);
            if (!hit.found)
                throw std::runtime_error("An eyelid attachment could not be linked to face skin");
            links[vertex] = {{static_cast<std::int32_t>(hit.ids[0]), static_cast<std::int32_t>(hit.ids[1]),
                static_cast<std::int32_t>(hit.ids[2])}, {hit.weights.x, hit.weights.y, hit.weights.z}, SculptEyeSide(point, centres)};
        }
        return links;
    }

    std::array<headfit::Vec, 2> SculptEyeCentres() const {
        const auto tree = ReadJointTree(*reader_);
        const auto world = NeutralWorld(tree, rig_->getNeutralJointValues());
        return {CanonicalCm(world[RequireJoint("FACIAL_L_Eye")].r[3]),
            CanonicalCm(world[RequireJoint("FACIAL_R_Eye")].r[3])};
    }

    static int SculptEyeSide(headfit::Vec p, const std::array<headfit::Vec, 2>& centres) {
        return headfit::Length(p - centres[0]) <= headfit::Length(p - centres[1]) ? 0 : 1;
    }

    void AddSculptEyeMovements(const shoulderfit::SkinLod& skin, const std::vector<headfit::Vec>& skinMovement,
        std::vector<std::vector<headfit::Vec>>& moves, std::vector<std::vector<bool>>& normals,
        SculptEyes eyes, headfit::Progress progress) const {
        using namespace headfit;
        std::unique_ptr<Surface> surface;
        if (eyes.followLids)
            surface = std::make_unique<Surface>(skin.positions, skin.triangles, progress);
        const auto centres = SculptEyeCentres();
        for (std::uint16_t lod = 0; lod < reader_->getLODCount(); ++lod)
            for (const auto mesh : reader_->getMeshIndicesForLOD(lod)) {
                Check(progress);
                const auto name = Text(reader_->getMeshName(mesh));
                if (IsSculptGlobeMesh(name)) {
                    const bool left = BeginsWithIgnoreCase(name, "eyeleft_");
                    const bool right = BeginsWithIgnoreCase(name, "eyeright_");
                    auto& field = moves[mesh];
                    field.resize(reader_->getVertexPositionCount(mesh), eyes.Move(right ? 1 : 0));
                    if (!left && !right)
                        for (std::uint32_t v = 0; v < field.size(); ++v) {
                            const auto p = CanonicalCm(Vector(reader_->getVertexPosition(mesh, v)));
                            field[v] = eyes.Move(SculptEyeSide(p, centres));
                        }
                } else if (surface && IsSculptLidMesh(name)) {
                    auto [positions, triangles] = ReadHeadSurface(mesh);
                    const shoulderfit::SkinLod attachment{mesh, std::move(positions), std::move(triangles), {}, {}, {}};
                    const auto links = SculptLidLinks(mesh, *surface, centres, progress);
                    auto& field = moves[mesh];
                    field.resize(links.size());
                    for (std::uint32_t v = 0; v < field.size(); ++v)
                        field[v] = links[v].Offset(skinMovement, eyes);
                    sculpt::ValidateOffsets(attachment, field, progress, lod);
                    normals[mesh] = sculpt::UpdatedNormals(attachment, field);
                }
            }
    }

    std::vector<DentalArch> SculptDentalArches() const {
        const auto upper = joints_.find("FACIAL_C_TeethUpper"), lower = joints_.find("FACIAL_C_TeethLower");
        if (body_ || upper == joints_.end() || lower == joints_.end())
            return {};
        std::vector<DentalArch> arches(parents_.size());
        for (auto joint : order_) {
            if (joint == upper->second)
                arches[joint] = DentalArch::Upper;
            else if (joint == lower->second)
                arches[joint] = DentalArch::Lower;
            else
                arches[joint] = arches[parents_[joint]];
        }
        return arches;
    }

    std::vector<XMFLOAT2> SculptDentalWeights(std::uint16_t mesh, bool teeth) const {
        const auto binding = TeethBinding(mesh, teeth);
        std::vector<XMFLOAT2> weights;
        weights.reserve(binding.size());
        for (const auto& vertex : binding) {
            // Preserve the tongue's weights and shape. It continues to articulate
            // on the translated lower branch of the dental skeleton.
            const float lower = vertex.lower + vertex.tongue;
            const float total = vertex.upper + lower;
            const float divisor = total > .999f ? total : 1.f;
            weights.emplace_back(vertex.upper / divisor, lower / divisor);
        }
        return weights;
    }

    std::vector<XMFLOAT2> SculptSalivaWeights(std::uint16_t mesh, const std::vector<headfit::Vec>& points,
        const std::vector<headfit::Vec>& teeth, const std::vector<headfit::Triangle>& triangles,
        const std::vector<XMFLOAT2>& weights, headfit::Progress progress) const {
        auto attachment = SculptDentalWeights(mesh, false);
        std::unique_ptr<headfit::Surface> surface;
        for (std::size_t vertex = 0; vertex < points.size(); ++vertex) {
            if ((vertex & 1023) == 0)
                headfit::Check(progress);
            if (attachment[vertex].x + attachment[vertex].y > .001f)
                continue;
            if (!surface)
                surface = std::make_unique<headfit::Surface>(teeth, triangles, progress);
            const auto hit = surface->Closest(points[vertex], {}, INFINITY, -1);
            if (!hit.found)
                throw std::runtime_error("The saliva mesh could not be linked to its dental surface");
            const auto a = weights[hit.ids[0]], b = weights[hit.ids[1]], c = weights[hit.ids[2]];
            attachment[vertex] = {a.x * hit.weights.x + b.x * hit.weights.y + c.x * hit.weights.z,
                a.y * hit.weights.x + b.y * hit.weights.y + c.y * hit.weights.z};
        }
        return attachment;
    }

    void AddSculptDentalMovements(std::vector<std::vector<headfit::Vec>>& moves, const std::vector<DentalArch>& arches, XMFLOAT2 shift,
        headfit::Progress progress) const {
        using namespace headfit;
        const auto jaw = rl4::makeScoped<rl4::RigInstance>(rig_.get());
        for (std::uint16_t lod = 0; lod < reader_->getLODCount(); ++lod) {
            const auto meshes = reader_->getMeshIndicesForLOD(lod);
            const auto teeth = std::find_if(meshes.begin(), meshes.end(), [&](auto id) {
                return BeginsWithIgnoreCase(Text(reader_->getMeshName(id)), "teeth_") && reader_->getFaceCount(id) > 0;
            });
            if (teeth == meshes.end()) {
                if (lod == 0)
                    throw std::runtime_error("Dental placement requires an authored LOD 0 tooth mesh");
                continue;
            }
            const auto weights = SculptDentalWeights(*teeth, true);
            const auto [source, triangles] = ReadHeadSurface(*teeth);
            const auto jawSkin = lod > 0 ? SculptPoseSkin(lod, SculptJawPose, *jaw) : std::vector<XMMATRIX>{};
            const auto rebase = DentalPoseRebase(arches, shift, jawSkin);
            auto add = [&](std::uint16_t mesh, const std::vector<Vec>& basis, const std::vector<Triangle>& topology,
                const std::vector<XMFLOAT2>& influence, sculpt::CheckPose pose) {
                auto& field = moves[mesh];
                field.resize(basis.size());
                for (std::size_t i = 0; i < basis.size(); ++i)
                    field[i].z = 100 * (shift.x * influence[i].x + shift.y * influence[i].y);
                if (!jawSkin.empty()) {
                    // The simplified dental meshes can share triangles between the
                    // arches. Fit at rest and with the shifted jaw branch in pose.
                    const shoulderfit::SkinLod surface{mesh, basis, topology, std::vector<bool>(basis.size()), {}, {}};
                    std::vector<sculpt::PosedSurface> poses;
                    auto& posed = poses.emplace_back();
                    const auto points = PoseMeshPositions(mesh, jawSkin, jaw->getBlendShapeOutputs(), &posed.axes);
                    posed.positions.reserve(points.size());
                    posed.bindOffsets.resize(points.size());
                    const bool weighted = reader_->getSkinWeightsCount(mesh) > 0;
                    for (std::uint32_t i = 0; i < points.size(); ++i) {
                        const auto& p = points[i];
                        posed.positions.push_back(Vec{p.x, p.y, p.z} * 100);
                        if (!weighted)
                            continue;
                        const auto indices = reader_->getSkinWeightsJointIndices(mesh, i);
                        const auto vertexWeights = reader_->getSkinWeightsValues(mesh, i);
                        float sum = 0;
                        for (std::size_t j = 0; j < vertexWeights.size(); ++j) {
                            posed.bindOffsets[i] += rebase[indices[j]] * vertexWeights[j];
                            sum += vertexWeights[j];
                        }
                        if (sum > 0)
                            posed.bindOffsets[i] = posed.bindOffsets[i] / sum;
                    }
                    sculpt::FitTransferredOffsets(surface, field, poses, progress);
                }
                auto fitted = basis;
                for (std::size_t i = 0; i < basis.size(); ++i)
                    fitted[i] += field[i];
                sculpt::ValidateTriangles(basis, fitted, topology, progress, lod, pose);
            };
            if (moves[*teeth].empty())
                add(*teeth, source, triangles, weights, sculpt::CheckPose::DentitionNeutral);
            for (auto mesh : meshes) {
                if (!BeginsWithIgnoreCase(Text(reader_->getMeshName(mesh)), "saliva_") ||
                    !reader_->getFaceCount(mesh) || !moves[mesh].empty())
                    continue;
                auto [points, faces] = ReadHeadSurface(mesh);
                const auto attachment = SculptSalivaWeights(mesh, points, source, triangles, weights, progress);
                add(mesh, points, faces, attachment, sculpt::CheckPose::SalivaNeutral);
            }
        }
    }

    std::vector<headfit::Vec> DentalPoseRebase(const std::vector<DentalArch>& arches, XMFLOAT2 shift,
        const std::vector<XMMATRIX>& skin) const {
        using namespace headfit;
        if (skin.empty())
            return {};
        std::vector<Vec> world(arches.size()), rebase(arches.size());
        const auto inverseBasis = XMMatrixTranspose(basis_);
        auto rotate = [&](std::uint16_t joint, Vec move) {
            const auto matrix = inverseBasis * skin[joint] * basis_;
            XMFLOAT3 result;
            XMStoreFloat3(&result, XMVector3TransformNormal(XMVectorSet(move.x, move.y, move.z, 0), matrix));
            return Vec{result.x, result.y, result.z};
        };
        for (auto joint : order_) {
            if (arches[joint] == DentalArch::None)
                continue;
            const Vec motion = DentalMove(arches[joint], shift);
            const auto parent = parents_[joint];
            world[joint] = parent == joint ? motion : (arches[parent] == arches[joint] ? world[parent] : rotate(parent, motion));
            rebase[joint] = world[joint] - rotate(joint, motion);
        }
        return rebase;
    }

    void WriteTeethMesh(rl4::BinaryStreamWriter& writer, std::uint16_t mesh, const teethparams::Warp& field,
        bool teeth, headfit::Progress progress) const {
        using namespace headfit;
        const auto [source, triangles] = ReadHeadSurface(mesh);
        const auto binding = TeethBinding(mesh, teeth);
        const auto inverseBasis = XMMatrixTranspose(basis_);
        auto raw = [&](Vec p) {
            return XMVector3TransformNormal(XMVectorSet(p.x, p.y, p.z, 0), inverseBasis) / (unit_ * 100);
        };
        auto vector = [](XMVECTOR p) { return dna::Vector3{XMVectorGetX(p), XMVectorGetY(p), XMVectorGetZ(p)}; };
        std::vector<Vec> movement(source.size()), fitted(source.size());
        std::vector<dna::Position> positions(source.size());
        bool changed = false;
        for (std::uint32_t i = 0; i < positions.size(); ++i) {
            if ((i & 1023) == 0)
                Check(progress);
            movement[i] = field.At(source[i], binding[i], teeth);
            fitted[i] = source[i] + movement[i];
            changed |= Dot(movement[i], movement[i]) > 1e-12f;
        }
        if (!changed)
            return;
        const float scale = teethparams::GuardTriangles(source, triangles, movement, fitted, progress);
        if (scale == 0)
            throw std::runtime_error("Teeth edit would distort " + Text(reader_->getMeshName(mesh)) +
                " triangles; reduce the requested changes");
        for (std::uint32_t i = 0; i < positions.size(); ++i)
            positions[i] = vector(Vector(reader_->getVertexPosition(mesh, i)) + raw(fitted[i] - source[i]));
        writer.setVertexPositions(mesh, positions.data(), static_cast<std::uint32_t>(positions.size()));
        const auto normals = RebuildNormals(*reader_, mesh, positions);
        writer.setVertexNormals(mesh, normals.data(), static_cast<std::uint32_t>(normals.size()));
        for (std::uint16_t shape = 0; shape < reader_->getBlendShapeTargetCount(mesh); ++shape) {
            Check(progress);
            const auto ids = reader_->getBlendShapeTargetVertexIndices(mesh, shape);
            if (ids.size() != reader_->getBlendShapeTargetDeltaCount(mesh, shape))
                throw std::runtime_error("Teeth corrective vertex and delta counts differ");
            std::vector<dna::Delta> deltas;
            deltas.reserve(ids.size());
            for (std::uint32_t i = 0; i < ids.size(); ++i) {
                const auto v = ids[i];
                if (v >= source.size())
                    throw std::runtime_error("Teeth corrective vertex is out of range");
                const auto delta = CanonicalCm(Vector(reader_->getBlendShapeTargetDelta(mesh, shape, i)));
                const auto correction = field.At(source[v] + delta, binding[v], teeth) - movement[v];
                deltas.push_back(vector(raw(delta + correction * scale)));
            }
            if (!deltas.empty())
                writer.setBlendShapeTargetDeltas(mesh, shape, deltas.data(), static_cast<std::uint32_t>(deltas.size()));
        }
    }

    std::pair<std::vector<headfit::Vec>, std::vector<headfit::Triangle>> ReadHeadSurface(std::uint16_t head) const {
        const auto count = reader_->getVertexPositionCount(head);
        std::vector<headfit::Vec> source(count);
        for (std::uint32_t i = 0; i < count; ++i) {
            source[i] = CanonicalCm(Vector(reader_->getVertexPosition(head, i)));
            if (!std::isfinite(Dot(source[i], source[i])))
                throw std::runtime_error("Template head contains an invalid position");
        }
        auto layout = reader_->getVertexLayoutPositionIndices(head);
        std::vector<headfit::Triangle> triangles;
        for (std::uint32_t i = 0; i < reader_->getFaceCount(head); ++i) {
            auto face = reader_->getFaceVertexLayoutIndices(head, i);
            for (auto corner : face)
                if (corner >= layout.size() || layout[corner] >= source.size())
                    throw std::runtime_error("Template head has an invalid face vertex");
            for (std::size_t j = 1; j + 1 < face.size(); ++j)
                triangles.push_back({layout[face[0]], layout[face[flipped_ ? j + 1 : j]],
                    layout[face[flipped_ ? j : j + 1]]});
        }
        if (triangles.empty())
            throw std::runtime_error("Template head has no polygons");

        return {std::move(source), std::move(triangles)};
    }

    template<class Movement, class Output>
    void WriteWarpedDna(const Movement& field, Output& output, headfit::Progress progress) const {
        auto vertexMovement = [&](std::uint16_t, std::uint32_t, headfit::Vec point, bool) { return field.At(point); };
        auto jointMovement = [&](std::uint16_t, headfit::Vec point) { return field.At(point); };
        WriteMappedDna(vertexMovement, jointMovement, nullptr, output, progress);
    }

    template<bool PreserveRig = false, bool PreserveCorrectives = false, bool PreserveUnmovedCorrectives = false,
        class VertexMovement, class JointMovement, class PreserveNormal>
    void WriteMappedDna(const VertexMovement& moveVertex, const JointMovement& moveJoint, const PreserveNormal& preserveNormal,
        const Path& temporary, headfit::Progress progress) const {
        auto path = temporary.u8string();
        auto stream = rl4::makeScoped<rl4::FileStream>(path.c_str(),
            rl4::FileStream::AccessMode::Write, rl4::FileStream::OpenMode::Binary);
        WriteMappedDna<PreserveRig, PreserveCorrectives, PreserveUnmovedCorrectives>(
            moveVertex, moveJoint, preserveNormal, *stream, progress);
    }

    template<bool PreserveRig = false, bool PreserveCorrectives = false, bool PreserveUnmovedCorrectives = false,
        class VertexMovement, class JointMovement, class PreserveNormal>
    void WriteMappedDna(const VertexMovement& moveVertex, const JointMovement& moveJoint, const PreserveNormal& preserveNormal,
        rl4::BoundedIOStream& stream, headfit::Progress progress) const {
        using namespace headfit;
        const float cm = unit_ * 100;
        const auto inverseBasis = XMMatrixTranspose(basis_);
        auto raw = [&](headfit::Vec p) {
            return RawDnaDisplacement(p, inverseBasis, cm);
        };
        Check(progress, 73);
        std::vector<dna::Vector3> translations;
        if constexpr (!PreserveRig) {
            auto tree = ReadJointTree(*reader_);
            auto world = NeutralWorld(tree, rig_->getNeutralJointValues());
            std::vector<headfit::Vec> jointMovement(world.size());
            translations.resize(world.size());
            for (auto j : tree.order) {
                jointMovement[j] = moveJoint(j, CanonicalCm(world[j].r[3]));
                auto parent = tree.parents[j];
                auto local = raw(jointMovement[j] - (parent == j ? headfit::Vec{} : jointMovement[parent]));
                if (parent != j)
                    local = XMVector3TransformNormal(local, inverseBind_[parent]);
                auto t = reader_->getNeutralJointTranslation(j);
                translations[j] = {t.x + XMVectorGetX(local), t.y + XMVectorGetY(local), t.z + XMVectorGetZ(local)};
            }
        }

        auto writer = rl4::makeScoped<rl4::BinaryStreamWriter>(&stream);
        writer->setFrom(reader_.get(), dna::DataLayer::All, dna::UnknownLayerPolicy::Preserve);
        CheckStatus("Copy local DNA template");
        if constexpr (!PreserveRig)
            writer->setNeutralJointTranslations(translations.data(), static_cast<std::uint16_t>(translations.size()));

        Check(progress, 79);
        for (std::uint16_t mesh = 0; mesh < reader_->getMeshCount(); ++mesh) {
            auto size = reader_->getVertexPositionCount(mesh);
            if (!size)
                continue;
            std::vector<headfit::Vec> original(size), movement(size);
            std::vector<dna::Position> positions(size);
            bool changed = false;
            for (std::uint32_t i = 0; i < size; ++i) {
                if ((i & 1023) == 0)
                    Check(progress);
                const auto rawPosition = reader_->getVertexPosition(mesh, i);
                original[i] = CanonicalCm(Vector(rawPosition));
                movement[i] = moveVertex(mesh, i, original[i], true);
                changed |= Dot(movement[i], movement[i]) > 1e-12f;
                const auto p = MovedDnaPosition(rawPosition, movement[i], inverseBasis, cm);
                positions[i] = {XMVectorGetX(p), XMVectorGetY(p), XMVectorGetZ(p)};
            }
            if (!changed)
                continue;
            writer->setVertexPositions(mesh, positions.data(), size);
            auto normals = RebuildNormals(*reader_, mesh, positions);
            if constexpr (!std::is_same_v<PreserveNormal, std::nullptr_t>) {
                const auto positionIds = reader_->getVertexLayoutPositionIndices(mesh);
                const auto normalIds = reader_->getVertexLayoutNormalIndices(mesh);
                for (std::size_t i = 0; i < positionIds.size(); ++i)
                    if (positionIds[i] < size && normalIds[i] < normals.size() && preserveNormal(mesh, positionIds[i]))
                        normals[normalIds[i]] = reader_->getVertexNormal(mesh, normalIds[i]);
            }
            writer->setVertexNormals(mesh, normals.data(), static_cast<std::uint32_t>(normals.size()));
            if constexpr (PreserveRig || PreserveCorrectives)
                continue;

            // Apply the same smooth map to the neutral and corrected positions
            // so the corrective shapes follow the eyelids and lips.
            for (std::uint16_t shape = 0; shape < reader_->getBlendShapeTargetCount(mesh); ++shape) {
                if ((shape & 31) == 0)
                    Check(progress);
                auto ids = reader_->getBlendShapeTargetVertexIndices(mesh, shape);
                if (ids.size() != reader_->getBlendShapeTargetDeltaCount(mesh, shape))
                    throw std::runtime_error("Template corrective vertex and delta counts differ");
                std::vector<dna::Delta> deltas;
                deltas.reserve(ids.size());
                for (std::uint32_t k = 0; k < ids.size(); ++k) {
                    auto v = ids[k];
                    if (v >= size)
                        throw std::runtime_error("Template corrective vertex is out of range");
                    const auto originalDelta = reader_->getBlendShapeTargetDelta(mesh, shape, k);
                    const auto d = CanonicalCm(Vector(originalDelta));
                    const auto correctedMovement = moveVertex(mesh, v, original[v] + d, false);
                    if constexpr (PreserveUnmovedCorrectives) {
                        const auto neutralMovement = movement[v];
                        if (correctedMovement.x == neutralMovement.x && correctedMovement.y == neutralMovement.y &&
                            correctedMovement.z == neutralMovement.z) {
                            deltas.push_back(originalDelta);
                            continue;
                        }
                    }
                    auto delta = raw(d + correctedMovement - movement[v]);
                    deltas.push_back({XMVectorGetX(delta), XMVectorGetY(delta), XMVectorGetZ(delta)});
                }
                if (!deltas.empty())
                    writer->setBlendShapeTargetDeltas(mesh, shape, deltas.data(), static_cast<std::uint32_t>(deltas.size()));
            }
        }
        Check(progress, 87);
        writer->write();
        CheckStatus("Write edited DNA");
    }

    void PrepareJoints(std::uint16_t count) {
        auto tree = ReadJointTree(*reader_);
        auto world = NeutralWorld(tree, rig_->getNeutralJointValues());
        parents_ = std::move(tree.parents);
        order_ = std::move(tree.order);
        inverseBind_.resize(count);
        for (auto joint : order_) {
            joints_.emplace(Text(reader_->getJointName(joint)), joint);
            XMVECTOR determinant;
            inverseBind_[joint] = XMMatrixInverse(&determinant, world[joint]);
            if (!std::isfinite(XMVectorGetX(determinant)) || std::abs(XMVectorGetX(determinant)) < 1e-12f)
                throw std::runtime_error("DNA bind pose is singular");
        }
    }

    XMVECTOR FillMesh(dna::Writer& writer, std::uint16_t source, std::uint16_t target,
        const std::vector<std::uint16_t>& jointRemap, const std::vector<XMMATRIX>& bindTransfer,
        const HeadInput* head, FXMVECTOR offset) const {
        const auto count = reader_->getVertexPositionCount(source);
        if (!count || count > VertexLimit || reader_->getSkinWeightsCount(source) != count)
            throw std::runtime_error("Template mesh has incomplete positions or skin weights");
        writer.clearSkinWeights(target);
        writer.setMaximumInfluencePerVertex(target, reader_->getMaximumInfluencePerVertex(source));
        std::vector<dna::Position> positions;
        positions.reserve(count);
        XMVECTOR predictedMin = XMVectorReplicate(INFINITY), predictedMax = XMVectorReplicate(-INFINITY);
        XMVECTOR headMin = predictedMin, headMax = predictedMax;
        XMVECTOR differenceSum = XMVectorZero();
        double differenceSquared = 0;
        for (std::uint32_t i = 0; i < count; ++i) {
            auto weights = reader_->getSkinWeightsValues(source, i);
            auto joints = reader_->getSkinWeightsJointIndices(source, i);
            if (weights.size() != joints.size() || weights.size() > UINT16_MAX)
                throw std::runtime_error("Template skin weight layout is invalid");
            std::vector<std::uint16_t> mapped;
            mapped.reserve(joints.size());
            auto original = reader_->getVertexPosition(source, i);
            auto p = XMVectorSet(original.x, original.y, original.z, 0);
            auto predicted = XMVectorZero();
            float sum = 0;
            for (std::size_t k = 0; k < joints.size(); ++k) {
                auto joint = joints[k];
                if (joint >= jointRemap.size() || jointRemap[joint] == UINT16_MAX ||
                    !std::isfinite(weights[k]) || weights[k] < 0)
                    throw std::runtime_error("A template skin joint cannot be mapped to the paired DNA");
                mapped.push_back(jointRemap[joint]);
                predicted += XMVector3TransformCoord(p, bindTransfer[joint]) * weights[k];
                sum += weights[k];
            }
            if (!std::isfinite(sum) || sum <= 0)
                throw std::runtime_error("Template skin weights are empty or invalid");
            auto remapped = predicted / sum;
            if (XMVector3IsNaN(remapped) || XMVector3IsInfinite(remapped))
                throw std::runtime_error("Template bind transfer produced an invalid vertex");
            if (head) {
                auto q = head->positions[i];
                auto position = XMVectorSet(q.x, q.y, q.z, 0);
                if (XMVector3IsNaN(position) || XMVector3IsInfinite(position))
                    throw std::runtime_error("OBJ has a non-finite position");
                headMin = XMVectorMin(headMin, position);
                headMax = XMVectorMax(headMax, position);
                predictedMin = XMVectorMin(predictedMin, remapped);
                predictedMax = XMVectorMax(predictedMax, remapped);
                auto difference = position - remapped;
                differenceSum += difference;
                differenceSquared += XMVectorGetX(XMVector3LengthSq(difference));
                positions.push_back(q);
            } else {
                XMFLOAT3 result;
                XMStoreFloat3(&result, remapped + offset);
                positions.push_back({result.x, result.y, result.z});
            }
            auto influences = static_cast<std::uint16_t>(mapped.size());
            writer.setSkinWeightsValues(target, i, weights.data(), influences);
            writer.setSkinWeightsJointIndices(target, i, mapped.data(), influences);
        }
        XMVECTOR alignment = offset;
        if (head) {
            auto size = XMVectorGetX(XMVector3Length(predictedMax - predictedMin));
            auto targetSize = XMVectorGetX(XMVector3Length(headMax - headMin));
            alignment = differenceSum / static_cast<float>(count);
            double residual = std::sqrt(std::max(0.0, differenceSquared / count -
                XMVectorGetX(XMVector3LengthSq(alignment))));
            if (!std::isfinite(size) || size < 1 || targetSize < size * 0.65f ||
                targetSize > size * 1.55f || residual > size * 0.15f)
                throw std::runtime_error("OBJ shape or scale does not match the paired rig. Residual " +
                    std::to_string(residual) + " cm; use its original centimeter coordinates and orientation.");
        }
        writer.setVertexPositions(target, positions.data(), count);
        auto normals = RebuildNormals(*reader_, source, positions);
        writer.setVertexNormals(target, normals.data(), static_cast<std::uint32_t>(normals.size()));

        std::vector<dna::TextureCoordinate> uvs(reader_->getVertexTextureCoordinateCount(source));
        for (std::uint32_t i = 0; i < uvs.size(); ++i)
            uvs[i] = reader_->getVertexTextureCoordinate(source, i);
        writer.setVertexTextureCoordinates(target, uvs.data(), static_cast<std::uint32_t>(uvs.size()));
        std::vector<dna::VertexLayout> layouts(reader_->getVertexLayoutCount(source));
        for (std::uint32_t i = 0; i < layouts.size(); ++i)
            layouts[i] = reader_->getVertexLayout(source, i);
        writer.setVertexLayouts(target, layouts.data(), static_cast<std::uint32_t>(layouts.size()));
        writer.clearFaceVertexLayoutIndices(target);
        for (std::uint32_t f = 0; f < reader_->getFaceCount(source); ++f) {
            auto face = reader_->getFaceVertexLayoutIndices(source, f);
            writer.setFaceVertexLayoutIndices(target, f, face.data(), static_cast<std::uint32_t>(face.size()));
        }
        return alignment;
    }

    void ColorEyes(Mesh& mesh) const {
        auto count = reader_->getVertexPositionCount(mesh.id);
        std::vector<headfit::Vec> points;
        points.reserve(count);
        headfit::Bounds bounds;
        for (std::uint32_t i = 0; i < count; ++i) {
            auto p = reader_->getVertexPosition(mesh.id, i);
            XMFLOAT3 canonical;
            XMStoreFloat3(&canonical, XMVector3TransformNormal(XMVectorSet(p.x, p.y, p.z, 0), basis_));
            points.push_back({canonical.x, canonical.y, canonical.z});
            bounds.Add(points.back());
        }
        auto size = bounds.max - bounds.min;
        float radius = std::min(size.x, size.y) * 0.5f;
        if (!std::isfinite(radius) || radius <= 0)
            return;
        auto center = bounds.Center();
        headfit::Vec front;
        unsigned samples = 0;
        for (auto p : points) {
            if (p.z > center.z + size.z * 0.40f) {
                front += p;
                ++samples;
            }
        }
        if (samples) {
            center.x = front.x / samples;
            center.y = front.y / samples;
        }
        auto mix = [](headfit::Vec a, headfit::Vec b, float t) { return a * (1 - t) + b * t; };
        const headfit::Vec sclera{0.70f, 0.66f, 0.61f};
        mesh.positionColors.reserve(count);
        for (auto p : points) {
            auto v = (p - center) / radius;
            float r = std::sqrt(v.x * v.x + v.y * v.y);
            float irisMask = std::clamp((0.54f - r) / 0.08f, 0.0f, 1.0f) *
                std::clamp((v.z - 0.31f) / 0.24f, 0.0f, 1.0f);
            float pupil = std::clamp((r - 0.17f) / 0.09f, 0.0f, 1.0f);
            auto iris = mix({0.045f, 0.024f, 0.015f}, {0.19f, 0.092f, 0.040f},
                std::clamp((0.52f - r) / 0.12f, 0.0f, 1.0f));
            auto color = mix(sclera, mix({0.012f, 0.008f, 0.007f}, iris, pupil), irisMask);
            mesh.positionColors.push_back({color.x, color.y, color.z});
        }
    }

    void ColorMouth(Mesh& mesh) const {
        auto count = reader_->getVertexPositionCount(mesh.id);
        if (reader_->getSkinWeightsCount(mesh.id) != count)
            return;
        std::vector<bool> tongue(reader_->getJointCount());
        for (std::uint16_t i = 0; i < tongue.size(); ++i) {
            auto name = Text(reader_->getJointName(i));
            std::transform(name.begin(), name.end(), name.begin(),
                [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
            tongue[i] = name.find("tongue") != std::string::npos;
        }
        if (std::none_of(tongue.begin(), tongue.end(), [](bool value) { return value; }))
            return;
        mesh.positionColors.resize(count, mesh.color);
        for (std::uint32_t i = 0; i < count; ++i) {
            auto joints = reader_->getSkinWeightsJointIndices(mesh.id, i);
            auto weights = reader_->getSkinWeightsValues(mesh.id, i);
            if (joints.size() != weights.size())
                continue;
            float pink = 0;
            for (std::size_t k = 0; k < joints.size(); ++k)
                if (joints[k] < tongue.size() && tongue[joints[k]])
                    pink += weights[k];
            if (!std::isfinite(pink))
                continue;
            pink = std::clamp(pink, 0.0f, 1.0f);
            mesh.positionColors[i] = {mesh.color.x + (0.32f - mesh.color.x) * pink,
                mesh.color.y + (0.095f - mesh.color.y) * pink,
                mesh.color.z + (0.105f - mesh.color.z) * pink};
        }
    }

    const PreviewGeometry& Geometry(std::uint16_t lod) const {
        if (lod >= reader_->getLODCount())
            throw std::runtime_error("DNA preview LOD is out of range");
        if (lod == 0)
            return lod0_;
        if (const auto found = lowerLods_.find(lod); found != lowerLods_.end())
            return found->second;
        return lowerLods_.emplace(lod, PrepareMeshes(lod)).first->second;
    }

    PreviewGeometry PrepareMeshes(std::uint16_t lod) const {
        PreviewGeometry geometry;
        const auto lodMeshes = reader_->getMeshIndicesForLOD(lod);
        std::vector<std::uint16_t> meshIds, lashes;
        for (auto id : lodMeshes) {
            if (id >= reader_->getMeshCount())
                throw std::runtime_error("DNA LOD references an invalid mesh");
            if (BeginsWithIgnoreCase(Text(reader_->getMeshName(id)), "eyelashes_"))
                lashes.push_back(id);
            else
                meshIds.push_back(id);
        }
        // Keep the original scene ranges stable for existing fitted anchors and fusion markers.
        if (withLashes_)
            meshIds.insert(meshIds.end(), lashes.begin(), lashes.end());
        for (auto id : meshIds) {
            auto name = Text(reader_->getMeshName(id));
            std::string lower = name;
            std::transform(lower.begin(), lower.end(), lower.begin(),
                [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
            // Those parts need alpha or refraction. They remain in the exported DNA.
            const bool eyelash = lower.rfind("eyelashes_", 0) == 0;
            if (lower.find("eyeshell") != std::string::npos || (!eyelash && lower.find("eyelash") != std::string::npos) ||
                lower.find("eyeedge") != std::string::npos || lower.find("saliva") != std::string::npos ||
                lower.find("cartilage") != std::string::npos)
                continue;
            XMFLOAT3 color{0.56f, 0.36f, 0.29f};
            if (lower.find("eye") != std::string::npos)
                color = {0.57f, 0.64f, 0.68f};
            if (lower.find("teeth") != std::string::npos)
                color = {0.72f, 0.66f, 0.57f};
            if (eyelash)
                color = {0.055f, 0.036f, 0.027f};
            Mesh mesh{id, geometry.vertexCount, geometry.indexCount, std::move(name), color, {}, {}};
            const auto layoutCount = reader_->getVertexLayoutCount(id);
            if (layoutCount > VertexLimit - geometry.vertexCount || reader_->getVertexPositionCount(id) > VertexLimit)
                throw std::runtime_error("DNA preview vertex budget exceeded");
            for (std::uint32_t face = 0; face < reader_->getFaceCount(id); ++face) {
                auto polygon = reader_->getFaceVertexLayoutIndices(id, face);
                if (polygon.size() < 3)
                    continue;
                for (auto index : polygon)
                    if (index >= layoutCount)
                        throw std::runtime_error("DNA face references an invalid vertex layout");
                for (std::size_t i = 1; i + 1 < polygon.size(); ++i) {
                    if (mesh.indices.size() + 3 > IndexLimit - geometry.indexCount)
                        throw std::runtime_error("DNA preview triangle budget exceeded");
                    mesh.indices.push_back(polygon[0]);
                    mesh.indices.push_back(polygon[flipped_ ? i + 1 : i]);
                    mesh.indices.push_back(polygon[flipped_ ? i : i + 1]);
                }
            }
            if (!mesh.indices.empty()) {
                if (lower.rfind("eyeleft_", 0) == 0 || lower.rfind("eyeright_", 0) == 0)
                    ColorEyes(mesh);
                else if (lower.rfind("teeth_", 0) == 0)
                    ColorMouth(mesh);
                geometry.vertexCount += layoutCount;
                geometry.indexCount += static_cast<std::uint32_t>(mesh.indices.size());
                geometry.meshes.push_back(std::move(mesh));
            }
        }
        if (geometry.meshes.empty())
            throw std::runtime_error("DNA does not contain usable LOD" + std::to_string(lod) + " geometry");
        return geometry;
    }

    static Json DescribeGeometry(const PreviewGeometry& geometry) {
        Json parts = Json::array();
        for (const auto& mesh : geometry.meshes)
            parts.push_back({{"Node", mesh.name}, {"Material", "DNA"}, {"FirstIndex", mesh.firstIndex},
                {"IndexCount", mesh.indices.size()}});
        return {{"VertexCount", geometry.vertexCount}, {"IndexCount", geometry.indexCount}, {"Parts", std::move(parts)}};
    }

    Json Describe() {
        ranges_.resize(reader_->getGUIControlCount(), {0.0f, 0.0f});
        const auto inputs = reader_->getGUIToRawInputIndices();
        const auto from = reader_->getGUIToRawFromValues();
        const auto to = reader_->getGUIToRawToValues();
        if (inputs.size() != from.size() || inputs.size() != to.size())
            throw std::runtime_error("DNA GUI control mapping sizes differ");
        for (std::size_t i = 0; i < inputs.size(); ++i) {
            if (inputs[i] >= ranges_.size() || !std::isfinite(from[i]) || !std::isfinite(to[i]))
                throw std::runtime_error("DNA GUI control range is invalid");
            auto& range = ranges_[inputs[i]];
            range.first = std::min({range.first, from[i], to[i]});
            range.second = std::max({range.second, from[i], to[i]});
        }
        Json controls = Json::array(), animatedMaps = Json::array(), blendShapes = Json::array();
        for (std::uint16_t i = 0; i < ranges_.size(); ++i)
            controls.push_back({{"Name", Text(reader_->getGUIControlName(i))},
                {"Minimum", ranges_[i].first}, {"Maximum", ranges_[i].second}});
        for (std::uint16_t i = 0; i < animatedMapCount_; ++i)
            animatedMaps.push_back(Text(reader_->getAnimatedMapName(i)));
        if (!body_ && instance_->getBlendShapeOutputs().size() == reader_->getBlendShapeChannelCount()) {
            for (std::uint16_t i = 0; i < reader_->getBlendShapeChannelCount(); ++i)
                blendShapes.push_back(Text(reader_->getBlendShapeChannelName(i)));
        }
        auto description = DescribeGeometry(lod0_);
        description.update({{"Name", Text(reader_->getName())}, {"Generation", reader_->getFileFormatGeneration()},
            {"Version", reader_->getFileFormatVersion()}, {"LodCount", reader_->getLODCount()},
            {"JointCount", reader_->getJointCount()}, {"BlendShapeCount", reader_->getBlendShapeChannelCount()},
            {"Controls", std::move(controls)}, {"AnimatedMaps", std::move(animatedMaps)},
            {"LiveLayoutVersion", 1}, {"BlendShapes", std::move(blendShapes)}});
        if (!body_)
            description["RawAnimationCurves"] = DescribeRawAnimationCurves();
        return description;
    }

    Json DescribeRawAnimationCurves() {
        Json curves = Json::array();
        const auto count = reader_->getRawControlCount();
        rawAnimationDefaults_.assign(count, 0);
        for (std::uint16_t index = 0; index < count; ++index) {
            auto name = Text(reader_->getRawControlName(index));
            const auto split = name.find('.');
            const auto last = name.rfind('.');
            if (split == std::string::npos || split == 0 || last == name.size() - 1) {
                curves.push_back(nullptr);
                continue;
            }
            const auto suffix = name.substr(last + 1);
            const bool quaternion = suffix == "x" || suffix == "y" || suffix == "z" || suffix == "w" ||
                suffix == "qx" || suffix == "qy" || suffix == "qz" || suffix == "qw";
            if (quaternion && joints_.find(name.substr(0, last)) != joints_.end()) {
                // Unreal feeds quaternion driver slots from the bone pose rather than float curves.
                rawAnimationDefaults_[index] = suffix == "w" || suffix == "qw" ? 1 : 0;
                curves.push_back(nullptr);
            } else {
                rawAnimationDefaults_[index] = -1;
                name[split] = '_';
                curves.push_back(std::move(name));
            }
        }
        return curves;
    }

    void PoseMesh(const Mesh& mesh, const std::vector<XMMATRIX>& skin,
        rl4::ConstArrayView<float> blendShapes, Vertex* vertices) const {
        DrawMeshPositions(mesh, PoseMeshPositions(mesh.id, skin, blendShapes), vertices);
    }

    std::vector<XMFLOAT3> PoseMeshPositions(std::uint16_t id, const std::vector<XMMATRIX>& skin,
        rl4::ConstArrayView<float> blendShapes, std::vector<sculpt::SkinAxes>* axes = nullptr) const {
        std::vector<XMFLOAT3> positions(reader_->getVertexPositionCount(id));
        for (std::uint32_t v = 0; v < positions.size(); ++v) {
            auto p = reader_->getVertexPosition(id, v);
            positions[v] = {p.x, p.y, p.z};
        }
        for (std::uint16_t target = 0; !body_ && target < reader_->getBlendShapeTargetCount(id); ++target) {
            const auto channel = reader_->getBlendShapeChannelIndex(id, target);
            if (channel >= blendShapes.size())
                throw std::runtime_error("DNA blend shape channel is out of range");
            const float weight = blendShapes[channel];
            if (weight == 0)
                continue;
            auto ids = reader_->getBlendShapeTargetVertexIndices(id, target);
            if (ids.size() != reader_->getBlendShapeTargetDeltaCount(id, target))
                throw std::runtime_error("DNA blend shape vertex and delta counts differ");
            for (std::uint32_t k = 0; k < ids.size(); ++k) {
                if (ids[k] >= positions.size())
                    throw std::runtime_error("DNA blend shape vertex is out of range");
                auto delta = reader_->getBlendShapeTargetDelta(id, target, k);
                auto& p = positions[ids[k]];
                p.x += delta.x * weight;
                p.y += delta.y * weight;
                p.z += delta.z * weight;
            }
        }
        const auto weightCount = reader_->getSkinWeightsCount(id);
        if (weightCount && weightCount != positions.size())
            throw std::runtime_error("DNA skin weight count differs from its vertex count");
        std::vector<XMMATRIX> canonicalSkin;
        if (axes) {
            axes->assign(positions.size(), sculpt::SkinAxes{{{1, 0, 0}, {0, 1, 0}, {0, 0, 1}}});
            canonicalSkin.reserve(skin.size());
            const auto inverseBasis = XMMatrixTranspose(basis_);
            for (const auto& joint : skin)
                canonicalSkin.push_back(inverseBasis * joint * basis_);
        }
        for (std::uint32_t v = 0; v < positions.size(); ++v) {
            auto position = XMLoadFloat3(&positions[v]);
            if (weightCount) {
                auto weights = reader_->getSkinWeightsValues(id, v);
                auto joints = reader_->getSkinWeightsJointIndices(id, v);
                if (weights.size() != joints.size())
                    throw std::runtime_error("DNA skin weight and joint counts differ");
                float sum = 0;
                auto blended = XMVectorZero();
                XMVECTOR blendedAxes[3]{XMVectorZero(), XMVectorZero(), XMVectorZero()};
                for (std::size_t k = 0; k < weights.size(); ++k) {
                    if (joints[k] >= skin.size() || !std::isfinite(weights[k]) || weights[k] < 0)
                        throw std::runtime_error("DNA skin weight or joint is invalid");
                    blended += XMVector3TransformCoord(position, skin[joints[k]]) * weights[k];
                    if (axes)
                        for (int axis = 0; axis < 3; ++axis)
                            blendedAxes[axis] += canonicalSkin[joints[k]].r[axis] * weights[k];
                    sum += weights[k];
                }
                if (sum > 0) {
                    position = blended / sum;
                    if (axes)
                        for (int axis = 0; axis < 3; ++axis) {
                            XMFLOAT3 direction;
                            XMStoreFloat3(&direction, blendedAxes[axis] / sum);
                            (*axes)[v][axis] = {direction.x, direction.y, direction.z};
                        }
                }
            }
            position = XMVector3TransformNormal(position, basis_) * unit_;
            if (XMVector3IsNaN(position) || XMVector3IsInfinite(position))
                throw std::runtime_error("DNA evaluation produced an invalid vertex");
            XMStoreFloat3(&positions[v], position);
        }

        return positions;
    }

    void DrawMeshPositions(const Mesh& mesh, const std::vector<XMFLOAT3>& positions, Vertex* vertices) const {
        const auto id = mesh.id;
        auto positionIds = reader_->getVertexLayoutPositionIndices(id);
        auto normalIds = reader_->getVertexLayoutNormalIndices(id);
        const auto normalCount = reader_->getVertexNormalCount(id);
        if (positionIds.size() != normalIds.size() || normalCount > VertexLimit)
            throw std::runtime_error("DNA vertex layout is invalid");
        std::vector<XMFLOAT3> sums(normalCount);
        for (std::size_t i = 0; i < positionIds.size(); ++i) {
            if (positionIds[i] >= positions.size() || normalIds[i] >= sums.size())
                throw std::runtime_error("DNA vertex layout index is out of range");
            auto color = mesh.positionColors.empty() ? mesh.color : mesh.positionColors[positionIds[i]];
            vertices[i] = {positions[positionIds[i]], {}, color};
        }
        for (std::size_t i = 0; i < mesh.indices.size(); i += 3) {
            const auto a = mesh.indices[i], b = mesh.indices[i + 1], c = mesh.indices[i + 2];
            auto origin = XMLoadFloat3(&vertices[a].position);
            auto normal = XMVector3Cross(XMLoadFloat3(&vertices[b].position) - origin,
                XMLoadFloat3(&vertices[c].position) - origin);
            for (auto index : {a, b, c}) {
                auto& sum = sums[normalIds[index]];
                XMStoreFloat3(&sum, XMLoadFloat3(&sum) + normal);
            }
        }
        for (std::size_t i = 0; i < normalIds.size(); ++i) {
            auto normal = XMLoadFloat3(&sums[normalIds[i]]);
            if (XMVectorGetX(XMVector3LengthSq(normal)) <= 1e-24f) {
                auto original = reader_->getVertexNormal(id, normalIds[i]);
                normal = XMVector3TransformNormal(XMVectorSet(original.x, original.y, original.z, 0), basis_);
            }
            XMStoreFloat3(&vertices[i].normal, XMVector3Normalize(normal));
        }
    }
};

void Error(char* buffer, std::uint32_t capacity, const std::exception& error) {
    if (buffer && capacity)
        strncpy_s(buffer, capacity, error.what(), _TRUNCATE);
}
}

#define HD_EXPORT extern "C" __declspec(dllexport)

HD_EXPORT Document* HdDnaOpen(const wchar_t* path, char* error, std::uint32_t capacity) {
    try { return new Document(Path(path)); }
    catch (const std::exception& e) { Error(error, capacity, e); return nullptr; }
}

HD_EXPORT Document* HdDnaOpenBody(const wchar_t* path, char* error, std::uint32_t capacity) {
    try { return new Document(Path(path), true); }
    catch (const std::exception& e) { Error(error, capacity, e); return nullptr; }
}

HD_EXPORT Document* HdDnaOpenWithLashes(const wchar_t* path, char* error, std::uint32_t capacity) {
    try { return new Document(Path(path), false, true); }
    catch (const std::exception& e) { Error(error, capacity, e); return nullptr; }
}

HD_EXPORT int HdDnaDetailTexCoords(const Document* document, XMFLOAT2* values, std::uint32_t count,
    char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Detail UVs require a prepared face DNA");
        document->TexCoords(values, count, true);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT std::uint32_t HdDnaWardrobeSkeleton(const Document* document, char* output, std::uint32_t bufferBytes,
    char* error, std::uint32_t capacity) {
    try {
        if (!document || (!output && bufferBytes))
            throw std::runtime_error("Wardrobe skeleton requires a DNA document and a valid output buffer");
        const auto skeleton = document->WardrobeSkeleton();
        const auto bytes = static_cast<std::uint32_t>(skeleton.size());
        if (output && bufferBytes >= bytes)
            std::memcpy(output, skeleton.data(), bytes);
        return bytes;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT std::uint32_t HdDnaReadDccSkin(const Document* document, std::uint32_t* offsets,
    std::uint32_t offsetCount, DccSkinInfluence* output, std::uint32_t capacity, headfit::Progress progress,
    char* error, std::uint32_t errorCapacity) {
    try {
        if (!document)
            throw std::runtime_error("DCC skin requires a prepared DNA document");
        return document->ReadDccSkin(offsets, offsetCount, output, capacity, progress);
    } catch (const std::exception& e) { Error(error, errorCapacity, e); return 0; }
}

HD_EXPORT int HdDnaWardrobeSkinWeights(const Document* document, WardrobeSkinVertex* output, std::uint32_t count,
    char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Wardrobe skin weights require a prepared face or body DNA");
        document->WardrobeSkinWeights(output, count);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaSurfaceTexCoords(const Document* document, XMFLOAT2* values, std::uint32_t count,
    char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Surface UVs require a prepared face or body DNA");
        document->TexCoords(values, count, false);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT void HdDnaClose(Document* document) { delete document; }

HD_EXPORT std::uint32_t HdDnaMetadata(const Document* document, char* buffer, std::uint32_t capacity) {
    const auto required = static_cast<std::uint32_t>(document->metadata.size());
    if (buffer && capacity >= required)
        std::memcpy(buffer, document->metadata.data(), required);
    return required;
}

HD_EXPORT int HdDnaIndices(const Document* document, std::uint32_t* indices, std::uint32_t count,
    char* error, std::uint32_t capacity) {
    try { document->Indices(indices, count); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluate(Document* document, const float* values, std::uint32_t count,
    Vertex* vertices, std::uint32_t vertexCount, char* error, std::uint32_t capacity) {
    try { document->Evaluate(values, count, vertices, vertexCount); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadEvaluatedAnimatedMaps(const Document* document, float* values, std::uint32_t count,
    char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Animated map outputs require a prepared DNA document");
        document->ReadEvaluatedAnimatedMaps(values, count);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadEvaluatedBlendShapes(const Document* document, float* values, std::uint32_t count,
    char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Blend shapes require a prepared DNA document");
        document->ReadEvaluatedBlendShapes(values, count);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadLiveVertexIndices(const Document* document, std::uint16_t lod, LiveVertexIndex* output,
    std::uint32_t count, char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Live vertex indices require a prepared DNA document");
        document->ReadLiveVertexIndices(lod, output, count);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluateWithSkin(Document* document, const float* values, std::uint32_t count,
    Vertex* vertices, std::uint32_t vertexCount, XMFLOAT4X4* skin, std::uint32_t jointCount,
    char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Wardrobe pose preview requires a prepared face or body DNA");
        document->Evaluate(values, count, vertices, vertexCount, skin, jointCount);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluateCharacter(Document* face, Document* body, const BodyPose* pose,
    const float* values, std::uint32_t count, Vertex* faceVertices, std::uint32_t faceCapacity,
    Vertex* bodyVertices, std::uint32_t bodyCapacity, char* error, std::uint32_t capacity) {
    try {
        face->EvaluateCharacter(*body, *pose, values, count, faceVertices, faceCapacity, bodyVertices, bodyCapacity);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluateCharacterWithSkin(Document* face, Document* body, const BodyPose* pose,
    const float* values, std::uint32_t count, Vertex* faceVertices, std::uint32_t faceCapacity,
    Vertex* bodyVertices, std::uint32_t bodyCapacity, XMFLOAT4X4* faceSkin, std::uint32_t faceJoints,
    XMFLOAT4X4* bodySkin, std::uint32_t bodyJoints, char* error, std::uint32_t capacity) {
    try {
        if (!face || !body || !pose)
            throw std::runtime_error("Wardrobe character preview requires face DNA, body DNA and pose data");
        face->EvaluateCharacter(*body, *pose, values, count, faceVertices, faceCapacity, bodyVertices, bodyCapacity,
            faceSkin, faceJoints, bodySkin, bodyJoints);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluateRawAnimation(Document* face, const float* values, std::uint32_t count,
    Vertex* vertices, std::uint32_t vertexCount, XMFLOAT4X4* skin, std::uint32_t jointCount,
    char* error, std::uint32_t capacity) {
    try {
        if (!face)
            throw std::runtime_error("Raw animation requires a prepared face DNA");
        face->Evaluate(values, count, vertices, vertexCount, skin, jointCount, 0, true);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluateCharacterRawAnimation(Document* face, Document* body, const BodyPose* pose,
    const float* values, std::uint32_t count, Vertex* faceVertices, std::uint32_t faceCapacity,
    Vertex* bodyVertices, std::uint32_t bodyCapacity, XMFLOAT4X4* faceSkin, std::uint32_t faceJoints,
    XMFLOAT4X4* bodySkin, std::uint32_t bodyJoints, char* error, std::uint32_t capacity) {
    try {
        if (!face || !body || !pose)
            throw std::runtime_error("Raw character animation requires face DNA, body DNA and pose data");
        face->EvaluateCharacter(*body, *pose, values, count, faceVertices, faceCapacity, bodyVertices, bodyCapacity,
            faceSkin, faceJoints, bodySkin, bodyJoints, 0, 0, true);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluateCharacterRawHeadTilt(Document* face, Document* body, const BodyPose* pose,
    const LiveHeadTilt* tilt, const float* values, std::uint32_t count, Vertex* faceVertices, std::uint32_t faceCapacity,
    Vertex* bodyVertices, std::uint32_t bodyCapacity, XMFLOAT4X4* faceSkin, std::uint32_t faceJoints,
    XMFLOAT4X4* bodySkin, std::uint32_t bodyJoints, char* error, std::uint32_t capacity) {
    try {
        if (!face || !body || !pose || !tilt)
            throw std::runtime_error("Live head tilt requires face DNA, body DNA and pose data");
        face->EvaluateCharacter(*body, *pose, values, count, faceVertices, faceCapacity, bodyVertices, bodyCapacity,
            faceSkin, faceJoints, bodySkin, bodyJoints, 0, 0, true, nullptr, 0, *tilt);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluateCharacterBodyAnimation(Document* face, Document* body,
    const XMFLOAT4X4* animation, std::uint32_t animationJoints, int rawFace,
    const float* values, std::uint32_t count, Vertex* faceVertices, std::uint32_t faceCapacity,
    Vertex* bodyVertices, std::uint32_t bodyCapacity, XMFLOAT4X4* faceSkin, std::uint32_t faceJoints,
    XMFLOAT4X4* bodySkin, std::uint32_t bodyJoints, char* error, std::uint32_t capacity) {
    try {
        if (!face || !body || !animation)
            throw std::runtime_error("Body animation requires face DNA, body DNA and sampled joints");
        face->EvaluateCharacter(*body, BodyPose{}, values, count, faceVertices, faceCapacity, bodyVertices, bodyCapacity,
            faceSkin, faceJoints, bodySkin, bodyJoints, 0, 0, rawFace != 0, animation, animationJoints);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT std::uint32_t HdDnaPreviewLodMetadata(const Document* document, std::uint16_t lod,
    char* output, std::uint32_t outputCapacity, char* error, std::uint32_t capacity) {
    try {
        if (!document || (!output && outputCapacity))
            throw std::runtime_error("LOD metadata requires a DNA document and a valid output buffer");
        const auto json = document->PreviewMetadata(lod);
        const auto required = static_cast<std::uint32_t>(json.size());
        if (output && outputCapacity >= required)
            std::memcpy(output, json.data(), required);
        return required;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaPreviewLodGeometry(const Document* document, std::uint16_t lod, std::uint32_t* indices,
    std::uint32_t indexCount, XMFLOAT2* surfaceUvs, XMFLOAT2* detailUvs, std::uint32_t vertexCount,
    char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("LOD geometry requires a DNA document");
        document->Indices(indices, indexCount, lod);
        document->TexCoords(surfaceUvs, vertexCount, false, lod);
        if (detailUvs)
            document->TexCoords(detailUvs, vertexCount, true, lod);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluatePreviewLod(Document* document, std::uint16_t lod, const float* values, std::uint32_t count,
    Vertex* vertices, std::uint32_t vertexCount, XMFLOAT4X4* palette, std::uint32_t jointCount,
    char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("LOD preview requires a DNA document");
        document->Evaluate(values, count, vertices, vertexCount, palette, jointCount, lod);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluateCharacterPreviewLod(Document* face, Document* body, std::uint16_t faceLod,
    std::uint16_t bodyLod, const BodyPose* pose, const float* values, std::uint32_t count,
    Vertex* faceVertices, std::uint32_t faceCapacity, Vertex* bodyVertices, std::uint32_t bodyCapacity,
    XMFLOAT4X4* faceSkin, std::uint32_t faceJoints, XMFLOAT4X4* bodySkin, std::uint32_t bodyJoints,
    char* error, std::uint32_t capacity) {
    try {
        if (!face || !body || !pose)
            throw std::runtime_error("Character LOD preview requires face DNA, body DNA and pose data");
        face->EvaluateCharacter(*body, *pose, values, count, faceVertices, faceCapacity, bodyVertices, bodyCapacity,
            faceSkin, faceJoints, bodySkin, bodyJoints, faceLod, bodyLod);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluateRawAnimationPreviewLod(Document* face, std::uint16_t lod,
    const float* values, std::uint32_t count, Vertex* vertices, std::uint32_t vertexCount,
    XMFLOAT4X4* palette, std::uint32_t jointCount, char* error, std::uint32_t capacity) {
    try {
        if (!face)
            throw std::runtime_error("Raw animation LOD preview requires a prepared face DNA");
        face->Evaluate(values, count, vertices, vertexCount, palette, jointCount, lod, true);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEvaluateCharacterAnimationPreviewLod(Document* face, Document* body, std::uint16_t faceLod,
    std::uint16_t bodyLod, const BodyPose* pose, const LiveHeadTilt* tilt, int rawFace,
    const XMFLOAT4X4* animation, std::uint32_t animationJoints, const float* values, std::uint32_t count,
    Vertex* faceVertices, std::uint32_t faceCapacity, Vertex* bodyVertices, std::uint32_t bodyCapacity,
    XMFLOAT4X4* faceSkin, std::uint32_t faceJoints, XMFLOAT4X4* bodySkin, std::uint32_t bodyJoints,
    char* error, std::uint32_t capacity) {
    try {
        if (!face || !body || !pose || !tilt || (!animation && animationJoints))
            throw std::runtime_error("Character animation LOD preview requires DNA, pose and matching animation data");
        face->EvaluateCharacter(*body, *pose, values, count, faceVertices, faceCapacity, bodyVertices, bodyCapacity,
            faceSkin, faceJoints, bodySkin, bodyJoints, faceLod, bodyLod, rawFace != 0, animation, animationJoints, *tilt);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaExport(const Document* document, const wchar_t* path,
    char* error, std::uint32_t capacity) {
    try { document->Export(Path(path)); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaValidateFusion(const Document* first, const Document* second, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try { first->ValidateFusion(*second, progress); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaFuse(const Document* first, const Document* second, const FusionShape* shape,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try { first->Fuse(*second, *shape, Path(path), progress); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaFusionLandmarks(const Document* document, headfit::Vec* points, std::uint32_t count,
    char* error, std::uint32_t capacity) {
    try { document->FusionLandmarks(points, count); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT std::uint32_t HdDnaMeasurementMesh(const Document* document, XMFLOAT3* positions, std::uint32_t count,
    std::uint32_t* polygonCount, std::uint64_t* topologySignature, char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Measurements require an open DNA document");
        return document->MeasurementMesh(positions, count, polygonCount, topologySignature);
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaFusionSurfaceVertices(const Document* document, const std::uint32_t* positionIds,
    std::uint32_t count, std::uint32_t* vertices, char* error, std::uint32_t capacity) {
    try { return document->FusionSurfaceVertices(positionIds, count, vertices) ? 1 : 2; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaFuseRegions(const Document* first, const Document* second, const FusionShape* shape,
    const FusionInfluence* regions, std::uint32_t count, const Document* third, const FusionThird* thirdShape,
    const wchar_t* path, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try { first->Fuse(*second, *shape, Path(path), progress, regions, count, third, thirdShape); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaFuseCharacterRegions(const Document* first, const Document* second, const FusionShape* shape,
    const FusionInfluence* regions, std::uint32_t count, const Document* third, const FusionThird* thirdShape,
    float collarThird, const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!first || !second || !shape || !path || !*path || (third && !thirdShape))
            throw std::runtime_error("Regional fusion requires source DNA, weights and an output path");
        first->Fuse(*second, *shape, Path(path), progress, regions, count, third, thirdShape, true, collarThird);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaFuseComponentTracks(const Document* first, const Document* second, const Document* third,
    const FusionTrack* shape, const FusionInfluence* shapeRegions, std::uint32_t shapeCount,
    const FusionTrack* skeleton, const FusionInfluence* skeletonRegions, std::uint32_t skeletonCount,
    const headfit::Vec* collarTransfer, const wchar_t* path, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!first || !second || !shape || !skeleton || !collarTransfer || !path || !*path)
            throw std::runtime_error("Split fusion requires source DNA, two tracks, a collar transfer and an output path");
        const Path output(path);
        first->FuseComponentTracks(*second, third, *shape, shapeRegions, shapeCount,
            *skeleton, skeletonRegions, skeletonCount, *collarTransfer, &output, nullptr, 0, progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaPreviewComponentTracks(const Document* first, const Document* second, const Document* third,
    const FusionTrack* shape, const FusionInfluence* shapeRegions, std::uint32_t shapeCount,
    const FusionTrack* skeleton, const FusionInfluence* skeletonRegions, std::uint32_t skeletonCount,
    const headfit::Vec* collarTransfer, Vertex* output, std::uint32_t vertexCount, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!first || !second || !shape || !skeleton || !collarTransfer)
            throw std::runtime_error("Split fusion preview requires source DNA, two tracks and a collar transfer");
        first->FuseComponentTracks(*second, third, *shape, shapeRegions, shapeCount,
            *skeleton, skeletonRegions, skeletonCount, *collarTransfer, nullptr, output, vertexCount, progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaFusePalette(const Document* const* sources, const FusionPaletteSource* collars, std::uint32_t sourceCount,
    const FusionPaletteRegion* regions, std::uint32_t regionCount, const float* shape, const float* skeleton,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!sources || !sourceCount || !sources[0] || !path || !*path)
            throw std::runtime_error("Multi-source fusion requires source DNA and an output path");
        const Path output(path);
        sources[0]->FusePalette(sources, collars, sourceCount, regions, regionCount, shape, skeleton,
            &output, nullptr, 0, progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaPreviewPalette(const Document* const* sources, const FusionPaletteSource* collars, std::uint32_t sourceCount,
    const FusionPaletteRegion* regions, std::uint32_t regionCount, const float* shape, const float* skeleton,
    Vertex* output, std::uint32_t vertexCount, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!sources || !sourceCount || !sources[0])
            throw std::runtime_error("Multi-source fusion preview requires source DNA");
        sources[0]->FusePalette(sources, collars, sourceCount, regions, regionCount, shape, skeleton,
            nullptr, output, vertexCount, progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaFitBodyToLockedFace(const Document* face, const Document* body, const wchar_t* path,
    float* beforeMm, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!face || !body || !path || !*path || !beforeMm)
            throw std::runtime_error("Locked face fitting requires paired head and body DNA");
        *beforeMm = body->FitBodyToLockedFace(*face, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaSolveFaceContours(const Document* head, const wchar_t* path, const void* constraints,
    std::uint32_t count, float maximumScale, float* accepted, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!head || !path || !*path || !accepted)
            throw std::runtime_error("Missing face contour DNA output or document");
        *accepted = head->SolveFaceContours(constraints, count, maximumScale, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}


HD_EXPORT int HdDnaFitBodySeam(const Document* document, const headfit::AnchorPair* pairs, std::uint32_t count,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try { document->FitBodySeam(pairs, count, Path(path), progress); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaFitBodyProportions(const Document* document, const BodyFrame* reference, const BodyFrame* target,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try { document->FitBodyProportions(*reference, *target, Path(path), progress); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaMeasureBodyParameters(const Document* document, float headTopMeters, float collarBottomMeters,
    bodyparams::Measurements* measurements, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !measurements)
            throw std::runtime_error("Body measurements require a source DNA and a result buffer");
        *measurements = document->MeasureBodyParameters(headTopMeters, collarBottomMeters, progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT BodyWarpPredictor* HdDnaCreateBodyWarpPredictor(const Document* document, float headTopMeters,
    float collarBottomMeters, std::uint32_t count, bodyparams::Measurements* baseline,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !baseline)
            throw std::runtime_error("Body prediction requires a source DNA and a baseline result");
        auto predictor = document->CreateBodyWarpPredictor(headTopMeters, collarBottomMeters, count, progress);
        *baseline = predictor->Baseline();
        return predictor.release();
    } catch (const std::exception& e) { Error(error, capacity, e); return nullptr; }
}

HD_EXPORT BodyWarpPredictor* HdDnaCreateRebasedBodyWarpPredictor(const Document* document, float headTopMeters,
    float collarBottomMeters, const XMFLOAT3* positions, std::uint32_t count, bodyparams::Measurements* baseline,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !positions || !baseline)
            throw std::runtime_error("Rebased body prediction requires a source DNA, positions, and a baseline result");
        auto predictor = document->CreateBodyWarpPredictor(headTopMeters, collarBottomMeters, count, progress, positions);
        *baseline = predictor->Baseline();
        return predictor.release();
    } catch (const std::exception& e) { Error(error, capacity, e); return nullptr; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidate(BodyWarpPredictor* predictor, const bodyparams::Measurements* targets,
    XMFLOAT3* positions, std::uint32_t count, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets)
            throw std::runtime_error("Body prediction requires a prepared source and target measurements");
        predictor->Fill(*targets, positions, count, progress);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithChest(BodyWarpPredictor* predictor, const bodyparams::Measurements* targets,
    const bodyparams::ChestFrame* chest, float scale, XMFLOAT3* positions, std::uint32_t count,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !chest)
            throw std::runtime_error("Chest prediction requires a prepared body, size targets and a chest contour frame");
        predictor->Fill(*targets, positions, count, progress, chest, scale);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithSurfaceEdits(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, XMFLOAT3* positions, std::uint32_t count,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets)
            throw std::runtime_error("Body surface prediction requires a prepared body and size targets");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale, thigh, thighScale);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithCalf(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    XMFLOAT3* positions, std::uint32_t count, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !calf)
            throw std::runtime_error("Calf prediction requires a prepared body, size targets and a calf contour frame");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale, thigh, thighScale, calf, calfScale);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithForearm(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, XMFLOAT3* positions, std::uint32_t count,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !forearm)
            throw std::runtime_error("Forearm prediction requires a prepared body, size targets and a forearm contour frame");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithBicep(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    XMFLOAT3* positions, std::uint32_t count, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !bicep)
            throw std::runtime_error("Upper arm prediction requires a prepared body, size targets and an upper arm contour frame");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale, thigh, thighScale, calf, calfScale,
            forearm, forearmScale, bicep, bicepScale);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithWrist(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, XMFLOAT3* positions, std::uint32_t count,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !wrist)
            throw std::runtime_error("Wrist prediction requires a prepared body, size targets and a wrist contour frame");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale, thigh, thighScale, calf, calfScale,
            forearm, forearmScale, bicep, bicepScale, wrist, wristScale);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT void HdDnaCloseBodyWarpPredictor(BodyWarpPredictor* predictor) { delete predictor; }

HD_EXPORT int HdDnaReadBodyWarpCandidateWithElbow(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    XMFLOAT3* positions, std::uint32_t count, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !elbow)
            throw std::runtime_error("Elbow prediction requires a prepared body, size targets and an elbow contour frame");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale, thigh, thighScale, calf, calfScale,
            forearm, forearmScale, bicep, bicepScale, wrist, wristScale, elbow, elbowScale);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithKnee(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, XMFLOAT3* positions, std::uint32_t count,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !knee)
            throw std::runtime_error("Knee prediction requires a prepared body, size targets and a knee contour frame");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale, thigh, thighScale, calf, calfScale,
            forearm, forearmScale, bicep, bicepScale, wrist, wristScale, elbow, elbowScale, knee, kneeScale);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithHand(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, const bodyparams::HandFrame* hand, float handScale,
    XMFLOAT3* positions, std::uint32_t count, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !hand)
            throw std::runtime_error("Hand prediction requires a prepared body, size targets and a hand contour frame");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale, thigh, thighScale, calf, calfScale,
            forearm, forearmScale, bicep, bicepScale, wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithUnderbust(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, const bodyparams::HandFrame* hand, float handScale,
    const bodyparams::UnderbustFrame* underbust, float underbustScale, XMFLOAT3* positions, std::uint32_t count,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !underbust)
            throw std::runtime_error("Underbust prediction requires a prepared body, size targets and an underbust contour frame");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale, thigh, thighScale, calf, calfScale,
            forearm, forearmScale, bicep, bicepScale, wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale,
            underbust, underbustScale);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithBustSpan(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, const bodyparams::HandFrame* hand, float handScale,
    const bodyparams::UnderbustFrame* underbust, float underbustScale, const bodyparams::BustSpanFrame* bustSpan,
    float bustSpanOffset, XMFLOAT3* positions, std::uint32_t count, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !bustSpan)
            throw std::runtime_error("Bust span prediction requires a prepared body, size targets and a chest landmark frame");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale, thigh, thighScale, calf, calfScale,
            forearm, forearmScale, bicep, bicepScale, wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale,
            underbust, underbustScale, bustSpan, bustSpanOffset);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithFrontInterscye(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, const bodyparams::HandFrame* hand, float handScale,
    const bodyparams::UnderbustFrame* underbust, float underbustScale, const bodyparams::BustSpanFrame* bustSpan,
    float bustSpanOffset, const bodyparams::FrontInterscyeFrame* frontInterscye, float frontInterscyeOffset,
    XMFLOAT3* positions, std::uint32_t count, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !frontInterscye)
            throw std::runtime_error("Front interscye prediction requires a prepared body, size targets and an anterior armhole frame");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale, thigh, thighScale, calf, calfScale,
            forearm, forearmScale, bicep, bicepScale, wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale,
            underbust, underbustScale, bustSpan, bustSpanOffset, frontInterscye, frontInterscyeOffset);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadBodyWarpCandidateWithShoulderApex(BodyWarpPredictor* predictor,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::UnderbustFrame* underbust, float underbustScale, const bodyparams::BustSpanFrame* bustSpan, float bustSpanOffset,
    const bodyparams::FrontInterscyeFrame* frontInterscye, float frontInterscyeOffset, const bodyparams::ShoulderApexFrame* shoulderApex,
    float shoulderApexUp, float shoulderApexForward, XMFLOAT3* positions, std::uint32_t count,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !shoulderApex)
            throw std::runtime_error("Shoulder-to-apex prediction requires a body profile and paired chest landmarks");
        predictor->Fill(*targets, positions, count, progress, chest, chestScale,
            nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0,
            underbust, underbustScale, bustSpan, bustSpanOffset, frontInterscye, frontInterscyeOffset,
            shoulderApex, shoulderApexUp, shoulderApexForward);
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadRebasedBicepCandidate(BodyWarpPredictor* predictor, const bodyparams::Measurements* targets,
    const bodyparams::BicepFrame* bicep, float scale, std::int32_t profile, XMFLOAT3* positions, std::uint32_t count,
    XMFLOAT3* headOffset, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor || !targets || !bicep || !headOffset)
            throw std::runtime_error("Upper-arm circumference prediction requires a body profile, targets and frame");
        predictor->Fill(*targets, positions, count, progress, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0,
            bicep, scale, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0,
            nullptr, 0, 0, ReadBicepEditProfile(profile));
        *headOffset = {};
        return 1;
    } catch (const BodyWarpRejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParameters(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const wchar_t* path, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !path || !*path)
            throw std::runtime_error("Body editing requires a source DNA, target measurements and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithChest(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float scale, const wchar_t* path,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !chest || !path || !*path)
            throw std::runtime_error("Chest adjustment requires a body, size targets, a chest contour frame and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress, chest, scale);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithSurfaceEdits(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const wchar_t* path,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !path || !*path)
            throw std::runtime_error("Body surface adjustment requires a body, size targets and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress, chest, chestScale, thigh, thighScale);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithCalf(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !calf || !path || !*path)
            throw std::runtime_error("Calf adjustment requires a body, size targets, a calf contour frame and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress,
            chest, chestScale, thigh, thighScale, calf, calfScale);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithForearm(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const wchar_t* path, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !forearm || !path || !*path)
            throw std::runtime_error("Forearm adjustment requires a body, size targets, a forearm contour frame and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress,
            chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithBicep(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !bicep || !path || !*path)
            throw std::runtime_error("Upper arm adjustment requires a body, size targets, an upper arm contour frame and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress,
            chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale, bicep, bicepScale);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithWrist(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const wchar_t* path, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !wrist || !path || !*path)
            throw std::runtime_error("Wrist adjustment requires a body, size targets, a wrist contour frame and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress,
            chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale, bicep, bicepScale, wrist, wristScale);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithElbow(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !elbow || !path || !*path)
            throw std::runtime_error("Elbow adjustment requires a body, size targets, an elbow contour frame and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress,
            chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale, bicep, bicepScale,
            wrist, wristScale, elbow, elbowScale);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithKnee(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, const wchar_t* path, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !knee || !path || !*path)
            throw std::runtime_error("Knee adjustment requires a body, size targets, a knee contour frame and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress,
            chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale, bicep, bicepScale,
            wrist, wristScale, elbow, elbowScale, knee, kneeScale);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithHand(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, const bodyparams::HandFrame* hand, float handScale,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !hand || !path || !*path)
            throw std::runtime_error("Hand adjustment requires a body, size targets, a hand contour frame and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress,
            chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale, bicep, bicepScale,
            wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaValidateBodyHandPose(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, const bodyparams::HandFrame* hand, float handScale,
    const bodyparams::UnderbustFrame* underbust, float underbustScale, const bodyparams::BustSpanFrame* bustSpan,
    float bustSpanOffset, const bodyparams::FrontInterscyeFrame* frontInterscye, float frontInterscyeOffset,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !hand || !std::isfinite(handScale))
            throw std::runtime_error("Hand motion validation requires a body, size targets and a finite hand warp");
        if (RequiresExpandedHandPoseCheck(handScale))
            document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, {}, progress,
                chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale, bicep, bicepScale,
                wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale,
                underbust, underbustScale, bustSpan, bustSpanOffset, frontInterscye, frontInterscyeOffset,
                nullptr, 0, 0, true);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaCreateBodyCoreCandidate(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, const bodyparams::HandFrame* hand, float handScale,
    const bodyparams::UnderbustFrame* underbust, float underbustScale, const bodyparams::BustSpanFrame* bustSpan,
    float bustSpanOffset, const bodyparams::FrontInterscyeFrame* front, float frontOffset,
    const bodyparams::ShoulderApexFrame* apex, float apexUp, float apexForward, Document** output,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !output)
            throw std::runtime_error("Body candidate creation requires a source body, size targets and output handle");
        *output = nullptr;
        *output = document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, {}, progress,
            chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale, bicep, bicepScale,
            wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale,
            underbust, underbustScale, bustSpan, bustSpanOffset, front, frontOffset,
            apex, apexUp, apexForward, true).release();
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaCreateRebasedBicepCandidate(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::BicepFrame* bicep, float scale, std::int32_t profile,
    Document** output, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !bicep || !output)
            throw std::runtime_error("Upper-arm circumference candidate requires a body, targets, frame and output handle");
        *output = nullptr;
        *output = document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, {}, progress,
            nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, bicep, scale, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0,
            nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, 0, true, ReadBicepEditProfile(profile)).release();
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithUnderbust(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, const bodyparams::HandFrame* hand, float handScale,
    const bodyparams::UnderbustFrame* underbust, float underbustScale, const wchar_t* path, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !underbust || !path || !*path)
            throw std::runtime_error("Underbust adjustment requires a body, size targets, an underbust contour frame and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress,
            chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale, bicep, bicepScale,
            wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale, underbust, underbustScale);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithBustSpan(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, const bodyparams::HandFrame* hand, float handScale,
    const bodyparams::UnderbustFrame* underbust, float underbustScale, const bodyparams::BustSpanFrame* bustSpan,
    float bustSpanOffset, const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !bustSpan || !path || !*path)
            throw std::runtime_error("Bust span adjustment requires a body, size targets, a chest landmark frame and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress,
            chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale, bicep, bicepScale,
            wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale, underbust, underbustScale, bustSpan, bustSpanOffset);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithFrontInterscye(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::ThighFrame* thigh, float thighScale, const bodyparams::LegFrame* calf, float calfScale,
    const bodyparams::ForearmFrame* forearm, float forearmScale, const bodyparams::BicepFrame* bicep, float bicepScale,
    const bodyparams::WristFrame* wrist, float wristScale, const bodyparams::ElbowFrame* elbow, float elbowScale,
    const bodyparams::KneeFrame* knee, float kneeScale, const bodyparams::HandFrame* hand, float handScale,
    const bodyparams::UnderbustFrame* underbust, float underbustScale, const bodyparams::BustSpanFrame* bustSpan,
    float bustSpanOffset, const bodyparams::FrontInterscyeFrame* frontInterscye, float frontInterscyeOffset,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !frontInterscye || !path || !*path)
            throw std::runtime_error("Front interscye adjustment requires a body, size targets, an anterior armhole frame and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress,
            chest, chestScale, thigh, thighScale, calf, calfScale, forearm, forearmScale, bicep, bicepScale,
            wrist, wristScale, elbow, elbowScale, knee, kneeScale, hand, handScale, underbust, underbustScale,
            bustSpan, bustSpanOffset, frontInterscye, frontInterscyeOffset);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyParametersWithShoulderApex(const Document* document, float headTopMeters, float collarBottomMeters,
    const bodyparams::Measurements* targets, const bodyparams::ChestFrame* chest, float chestScale,
    const bodyparams::UnderbustFrame* underbust, float underbustScale, const bodyparams::BustSpanFrame* bustSpan, float bustSpanOffset,
    const bodyparams::FrontInterscyeFrame* frontInterscye, float frontInterscyeOffset, const bodyparams::ShoulderApexFrame* shoulderApex,
    float shoulderApexUp, float shoulderApexForward, const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !targets || !shoulderApex || !path || !*path)
            throw std::runtime_error("Shoulder-to-apex editing requires a body, paired chest landmarks and an output path");
        document->EditBodyParameters(headTopMeters, collarBottomMeters, *targets, Path(path), progress, chest, chestScale,
            nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0, nullptr, 0,
            underbust, underbustScale, bustSpan, bustSpanOffset, frontInterscye, frontInterscyeOffset,
            shoulderApex, shoulderApexUp, shoulderApexForward);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT std::uint32_t HdDnaReadNeckToWaistBasis(const Document* body, float* armWeights,
    std::uint32_t positionCount, XMFLOAT3* collar, std::uint32_t collarCapacity, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!body)
            throw std::runtime_error("Neck-to-waist editing requires a body DNA");
        return body->ReadNeckToWaistBasis(armWeights, positionCount, collar, collarCapacity, progress);
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditNeckToWaist(const Document* document, const Document* peer, const neckwaist::Warp* warp,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !peer || !warp || !path || !*path)
            throw std::runtime_error("Neck-to-waist editing requires paired DNA and an output path");
        document->EditNeckToWaist(*peer, *warp, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditMuscularity(const Document* document, const wchar_t* atlasDirectory, float amount,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !atlasDirectory || !*atlasDirectory || !path || !*path)
            throw std::runtime_error("Muscularity editing requires a source body, local atlas and output path");
        document->EditBodySemantic(Path(atlasDirectory), BodySemanticAxis::Muscularity, amount, Path(path), progress);
        return 1;
    } catch (const SemanticShapeRejected& e) { Error(error, capacity, e); return -1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditFat(const Document* document, const wchar_t* atlasDirectory, float amount,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !atlasDirectory || !*atlasDirectory || !path || !*path)
            throw std::runtime_error("Fat editing requires a source body, local atlas and output path");
        document->EditBodySemantic(Path(atlasDirectory), BodySemanticAxis::Fat, amount, Path(path), progress);
        return 1;
    } catch (const SemanticShapeRejected& e) { Error(error, capacity, e); return -1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodyTypeTendency(const Document* document, const wchar_t* atlasDirectory, float amount,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !atlasDirectory || !*atlasDirectory || !path || !*path)
            throw std::runtime_error("Body type tendency editing requires a source body, local atlas and output path");
        document->EditBodySemantic(Path(atlasDirectory), BodySemanticAxis::BodyTypeTendency, amount, Path(path), progress);
        return 1;
    } catch (const SemanticShapeRejected& e) { Error(error, capacity, e); return -1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditBodySemantics(const Document* document, const wchar_t* atlasDirectory, float typeTendency,
    float muscularity, float fat, const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !atlasDirectory || !*atlasDirectory || !path || !*path)
            throw std::runtime_error("Body shape editing requires a source body, local atlas and output path");
        document->EditBodySemantics(Path(atlasDirectory), {typeTendency, muscularity, fat}, Path(path), progress);
        return 1;
    } catch (const SemanticShapeRejected& e) { Error(error, capacity, e); return -1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaCreateBodySemanticCandidate(const Document* document, const wchar_t* atlasDirectory,
    float typeTendency, float muscularity, float fat, Document** output, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!document || !atlasDirectory || !*atlasDirectory || !output)
            throw std::runtime_error("Body shape prediction requires a source body, local atlas and result pointer");
        *output = document->CreateBodySemanticCandidate(Path(atlasDirectory), {typeTendency, muscularity, fat}, progress).release();
        return 1;
    } catch (const SemanticShapeRejected& e) { Error(error, capacity, e); return -1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT AcrossShoulderPredictor* HdDnaCreateAcrossShoulderPredictor(const Document* document, std::uint32_t count,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Across Shoulder prediction requires a source head DNA");
        return document->CreateAcrossShoulderPredictor(count, progress).release();
    } catch (const std::exception& e) { Error(error, capacity, e); return nullptr; }
}

HD_EXPORT int HdDnaReadAcrossShoulderCandidate(const AcrossShoulderPredictor* predictor, float amount, float riseMeters,
    XMFLOAT3* positions, std::uint32_t count, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!predictor)
            throw std::runtime_error("Across Shoulder prediction requires a prepared source");
        predictor->Fill(amount, riseMeters, positions, count, progress);
        return 1;
    } catch (const shoulderfit::Rejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT void HdDnaCloseAcrossShoulderPredictor(AcrossShoulderPredictor* predictor) { delete predictor; }

HD_EXPORT int HdDnaEditAcrossShoulder(const Document* document, float amount, float riseMeters,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !path || !*path)
            throw std::runtime_error("Across Shoulder editing requires a source head and output path");
        document->EditAcrossShoulder(amount, riseMeters, Path(path), progress);
        return 1;
    } catch (const shoulderfit::Rejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT AcrossShoulderPredictor* HdDnaCreateHeadSizePredictor(const Document* document, std::uint32_t count,
    const shoulderfit::NeckFrame* neck, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Head size prediction requires a source head DNA");
        return document->CreateAcrossShoulderPredictor(count, progress, neck).release();
    } catch (const std::exception& e) { Error(error, capacity, e); return nullptr; }
}

HD_EXPORT int HdDnaReadHeadSizeCandidate(const AcrossShoulderPredictor* predictor, float shoulderAmount,
    float riseMeters, float neckScale, XMFLOAT3* positions, std::uint32_t count, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!predictor)
            throw std::runtime_error("Head size prediction requires a prepared source");
        predictor->Fill(shoulderAmount, riseMeters, positions, count, progress, neckScale);
        return 1;
    } catch (const shoulderfit::Rejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditHeadSizes(const Document* document, float shoulderAmount, float riseMeters,
    const shoulderfit::NeckFrame* neck, float neckScale, const wchar_t* path, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!document || !path || !*path)
            throw std::runtime_error("Head size editing requires a source head and output path");
        document->EditHeadSizes(shoulderAmount, riseMeters, neck, neckScale, Path(path), progress);
        return 1;
    } catch (const shoulderfit::Rejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditNeckLength(const Document* document, const necklength::Frame* frame, float offset,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !frame || !path || !*path)
            throw std::runtime_error("Neck Length requires a source head, measurement frame, and output path");
        document->EditNeckLength(*frame, offset, Path(path), progress);
        return 1;
    } catch (const shoulderfit::Rejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditNeckBase(const Document* document, const neckbasefit::Frame* frame, const headfit::Vec* protectedPoints,
    std::uint32_t count, float scale, const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !frame || !path || !*path)
            throw std::runtime_error("Neck Base editing requires a source head, frame and output path");
        document->EditNeckBase(*frame, protectedPoints, count, scale, Path(path), progress);
        return 1;
    } catch (const neckbasefit::Rejected& e) { Error(error, capacity, e); return -1; }
      catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaPlaceHead(const Document* document, float scale, const headfit::Vec* offset,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try { document->PlaceHead(scale, *offset, Path(path), progress); return 1; }
    catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditHead(const Document* document, const HeadEdit* edits, std::uint32_t count,
    float lockBelow, const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !path || !*path)
            throw std::runtime_error("Head editing requires a source DNA and an output path");
        document->EditHead(edits, count, lockBelow, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT statisticalhead::Edit* HdDnaCreateStatisticalHeadEdit(Document* face, const Document* body,
    const XMFLOAT3* target, std::uint32_t count, const std::int32_t* markerIndices, std::uint32_t markerCount,
    statisticalhead::Info* info, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!face || !info)
            throw std::runtime_error("Statistical head edit requires a source face and result buffer");
        auto edit = face->CreateStatisticalHeadEdit(body, target, count, markerIndices, markerCount, progress);
        *info = edit->info;
        return edit.release();
    } catch (const std::exception& e) { Error(error, capacity, e); return nullptr; }
}

HD_EXPORT int HdDnaPreviewStatisticalHeadEdit(const Document* face, const statisticalhead::Edit* edit,
    Vertex* vertices, std::uint32_t count, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!face || !edit)
            throw std::runtime_error("Statistical preview requires a prepared source and edit");
        face->PreviewStatisticalHeadEdit(*edit, vertices, count, progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaWriteStatisticalHeadEdit(const Document* face, const statisticalhead::Edit* edit,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!face || !edit || !path || !*path)
            throw std::runtime_error("Statistical DNA writing requires a prepared source, edit and output path");
        face->WriteStatisticalHeadEdit(*edit, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT void HdDnaCloseStatisticalHeadEdit(statisticalhead::Edit* edit) { delete edit; }

HD_EXPORT int HdDnaReadHeadRawVertexIndices(const Document* face, std::int32_t* indices, std::uint32_t count,
    char* error, std::uint32_t capacity) {
    try {
        if (!face)
            throw std::runtime_error("Head position lookup requires a source face DNA");
        face->HeadRawVertexIndices(indices, count);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadSculptPolygonEdges(const Document* document, std::int32_t* output, std::uint32_t capacity,
    std::uint32_t* count, char* error, std::uint32_t errorCapacity) {
    try {
        if (!document || !count)
            throw std::runtime_error("Sculpt polygon edges require a source DNA");
        *count = document->ReadSculptPolygonEdges(output, capacity);
        return 1;
    } catch (const std::exception& e) { Error(error, errorCapacity, e); return 0; }
}

HD_EXPORT int HdDnaReadSculptBasis(const Document* document, SculptBasisInfo* info, XMFLOAT3* positions,
    std::int32_t* triangles, std::int32_t* renderToRaw, std::uint32_t renderCount, std::int32_t* collar,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !info)
            throw std::runtime_error("Sculpt basis requires a source DNA and result buffer");
        *info = document->ReadSculptBasis(positions, triangles, renderToRaw, renderCount, collar, progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaApplySculptOffsets(const Document* document, const XMFLOAT3* basis, const XMFLOAT3* offsets,
    std::uint32_t count, std::uint64_t signature, const wchar_t* path, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!document || !path || !*path)
            throw std::runtime_error("Sculpt write requires a source DNA and output path");
        document->ApplySculptOffsets(basis, offsets, count, signature, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

static std::vector<sculpt::SeamSegment> ReadSculptBindSeam(const sculpt::SeamSegment* segments, std::uint32_t count) {
    using namespace headfit;
    if (count > 4096 || (count && !segments))
        throw std::runtime_error("Sculpt binding requires a valid shared seam");
    std::vector<sculpt::SeamSegment> seam;
    seam.reserve(count);
    for (std::uint32_t i = 0; i < count; ++i) {
        const auto& s = segments[i];
        if (!std::isfinite(Dot(s.a,s.a) + Dot(s.b,s.b) + Dot(s.moveA,s.moveA) + Dot(s.moveB,s.moveB)) ||
            Dot(s.b - s.a, s.b - s.a) < 1e-16f)
            throw std::runtime_error("Sculpt binding received an invalid seam edge");
        seam.push_back({s.a * 100, s.b * 100, s.moveA * 100, s.moveB * 100});
    }
    return seam;
}

HD_EXPORT int HdDnaBindSculpt(const Document* document, const XMFLOAT3* basis, const XMFLOAT3* offsets,
    std::uint32_t count, std::uint64_t signature, const sculpt::SeamSegment* segments, std::uint32_t segmentCount,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !path || !*path)
            throw std::runtime_error("Sculpt binding requires a source DNA and output path");
        const auto seam = ReadSculptBindSeam(segments, segmentCount);
        document->ApplySculptOffsets(basis, offsets, count, signature, Path(path), progress, seam, true);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadSculptDentalWeights(const Document* document, XMFLOAT2* output, std::uint32_t count,
    char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Dental placement requires a source DNA");
        return document->ReadSculptDentalWeights(output, count) ? 1 : -1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadSculptLidLinks(const Document* document, SculptLidLink* links, std::uint32_t count,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document)
            throw std::runtime_error("Eyelid attachment binding requires a source DNA");
        document->ReadSculptLidLinks(links, count, progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadSculptEyeDetails(const Document* document, SculptEyeDetail* output, std::uint32_t capacity,
    std::uint32_t* count, char* error, std::uint32_t errorCapacity) {
    try {
        if (!document || !count)
            throw std::runtime_error("Eye detail layout requires a source DNA");
        *count = document->ReadSculptEyeDetails(output, capacity, nullptr);
        return 1;
    } catch (const std::exception& e) { Error(error, errorCapacity, e); return 0; }
}

HD_EXPORT int HdDnaReadSculptSalivaDetails(const Document* document, SculptSalivaDetail* output, std::uint32_t capacity,
    std::uint32_t* count, char* error, std::uint32_t errorCapacity) {
    try {
        if (!document || !count)
            throw std::runtime_error("Saliva detail layout requires a source DNA");
        *count = document->ReadSculptSalivaDetails(output, capacity);
        return 1;
    } catch (const std::exception& e) { Error(error, errorCapacity, e); return 0; }
}

HD_EXPORT int HdDnaFitSculptEyelids(const Document* document, const XMFLOAT3* offsets, const std::uint8_t* movable,
    XMFLOAT3* fitted, std::uint32_t count, std::uint64_t signature, const SculptEyes* eyes, std::uint32_t* issues, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!document || !eyes)
            throw std::runtime_error("Eyelid fitting requires a source DNA");
        document->FitSculptEyelids(offsets, movable, fitted, count, signature, *eyes, issues, progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaBindSculptDentition(const Document* document, const XMFLOAT3* basis, const XMFLOAT3* offsets,
    std::uint32_t count, std::uint64_t signature, const sculpt::SeamSegment* segments, std::uint32_t segmentCount,
    float upperMetres, float lowerMetres, const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !path || !*path)
            throw std::runtime_error("Dental placement requires a source DNA and output path");
        const auto seam = ReadSculptBindSeam(segments, segmentCount);
        document->ApplySculptOffsets(basis, offsets, count, signature, Path(path), progress, seam, true, {upperMetres, lowerMetres});
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaBindSculptFitted(const Document* document, const XMFLOAT3* basis, const XMFLOAT3* offsets,
    XMFLOAT3* boundOffsets, std::uint32_t count, std::uint64_t signature, const sculpt::SeamSegment* segments,
    std::uint32_t segmentCount, float upperMetres, float lowerMetres, const wchar_t* path, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    try {
        if (!document || !boundOffsets || !path || !*path)
            throw std::runtime_error("Sculpt binding requires a source DNA, an output path and a fitted offset buffer");
        const auto seam = ReadSculptBindSeam(segments, segmentCount);
        document->ApplySculptOffsets(basis, offsets, count, signature, Path(path), progress, seam, true,
            {upperMetres, lowerMetres}, boundOffsets);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReviewSculptBinding(const Document* document, const XMFLOAT3* basis, const XMFLOAT3* offsets,
    XMFLOAT3* boundOffsets, std::uint32_t count, std::uint64_t signature, const sculpt::SeamSegment* segments,
    std::uint32_t segmentCount, float upperMetres, float lowerMetres, float correctionMm, sculpt::TriangleIssue* issue,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    if (issue)
        *issue = {};
    try {
        if (!document || !boundOffsets || !issue || !path || !*path || !(correctionMm >= .25f && correctionMm <= 1.f))
            throw std::runtime_error("Sculpt review requires a source DNA, an output path and a valid local fit limit");
        const auto seam = ReadSculptBindSeam(segments, segmentCount);
        document->ApplySculptOffsets(basis, offsets, count, signature, Path(path), progress, seam, true,
            {upperMetres, lowerMetres}, boundOffsets, issue, correctionMm * .1f);
        return 1;
    } catch (const sculpt::InvalidTriangleError& e) {
        *issue = e.issue;
        Error(error, capacity, e);
        return 0;
    } catch (const std::exception& e) {
        if (issue)
            *issue = {};
        Error(error, capacity, e);
        return 0;
    }
}

HD_EXPORT int HdDnaReviewSculptAttachments(const Document* document, const XMFLOAT3* basis, const XMFLOAT3* offsets,
    XMFLOAT3* boundOffsets, std::uint32_t count, std::uint64_t signature, const sculpt::SeamSegment* segments,
    std::uint32_t segmentCount, float upperMetres, float lowerMetres, const SculptEyes* eyes,
    float correctionMm, sculpt::TriangleIssue* issue, const wchar_t* path, headfit::Progress progress,
    char* error, std::uint32_t capacity) {
    if (issue)
        *issue = {};
    try {
        if (!document || !boundOffsets || !eyes || !issue || !path || !*path || !(correctionMm >= 0 && correctionMm <= 1.f))
            throw std::runtime_error("Attachment binding requires a source DNA, an output path and a valid fit limit");
        const auto seam = ReadSculptBindSeam(segments, segmentCount);
        document->ApplySculptOffsets(basis, offsets, count, signature, Path(path), progress, seam, true,
            {upperMetres, lowerMetres}, boundOffsets, issue, correctionMm * .1f, *eyes);
        return 1;
    } catch (const sculpt::InvalidTriangleError& e) {
        *issue = e.issue;
        Error(error, capacity, e);
        return 0;
    } catch (const std::exception& e) {
        *issue = {};
        Error(error, capacity, e);
        return 0;
    }
}

HD_EXPORT int HdDnaConformBodyOnlyNeck(const Document* face, const Document* body, const headfit::Vec* sourceRing,
    std::uint32_t count, const wchar_t* mask, const wchar_t* faceOutput, const wchar_t* bodyOutput,
    bodyonly::Result* result, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!face || !body || !sourceRing || !faceOutput || !*faceOutput || !bodyOutput || !*bodyOutput || !result)
            throw std::runtime_error("Body-only neck conform requires paired head/body documents and output paths");
        *result = face->ConformBodyOnlyNeck(*body, sourceRing, count, mask, Path(faceOutput), Path(bodyOutput), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaAlignNeck(const Document* face, const Document* body, const wchar_t* path,
    neckfit::Result* result, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!face || !body || !path || !*path || !result)
            throw std::runtime_error("Neck alignment requires paired head and body DNA and a result buffer");
        *result = {};
        *result = face->AlignNeck(*body, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaReadHeadProportionFrame(const Document* document, HeadProportionFrame* frame,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !frame)
            throw std::runtime_error("Head proportion requires a source face and a frame buffer");
        *frame = document->ReadHeadProportionFrame(progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditHeadProportions(const Document* document, const Document* body, const HeadEdit* edits,
    std::uint32_t count, float lockBelow, float scale, const HeadProportionFrame* frame, const wchar_t* path,
    headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !frame || !path || !*path)
            throw std::runtime_error("Head proportion requires a source face, preview frame and output path");
        document->EditHeadProportions(edits, count, lockBelow, scale, *frame, body, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaEditTeeth(const Document* document, const teethparams::Parameters* settings,
    const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !settings || !path || !*path)
            throw std::runtime_error("Teeth editing requires a face DNA, edit parameters and an output path");
        document->EditTeeth(*settings, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaFitHead(const Document* document, const wchar_t* bindingPath,
    const dna::Position* positions, std::uint32_t vertexCount, const std::uint32_t* corners,
    std::uint32_t cornerCount, const std::uint32_t* faceEnds, std::uint32_t faceCount,
    const wchar_t* path, char* error, std::uint32_t capacity) {
    try {
        document->FitHead(Path(bindingPath), {positions, vertexCount, corners, cornerCount, faceEnds, faceCount},
            Path(path));
        return 1;
    } catch (const std::exception& e) {
        Error(error, capacity, e);
        return 0;
    }
}

HD_EXPORT int HdDnaFitGlb(const Document* document, const XMFLOAT3* vertices, std::uint32_t vertexCount,
    const std::uint32_t* indices, std::uint32_t indexCount, const wchar_t* path,
    headfit::Progress progress, headfit::Stats* stats, char* error, std::uint32_t capacity) {
    try {
        document->FitGlb(vertices, vertexCount, indices, indexCount, Path(path), progress, *stats);
        return 1;
    } catch (const std::exception& e) {
        Error(error, capacity, e);
        return 0;
    }
}

HD_EXPORT int HdDnaFitGlbReview(const Document* document, const XMFLOAT3* vertices, std::uint32_t vertexCount,
    const std::uint32_t* indices, std::uint32_t indexCount, const wchar_t* path, headfit::Progress progress,
    headfit::Stats* stats, headfit::Review* review, char* error, std::uint32_t capacity) {
    static_assert(sizeof(headfit::Review) == 64, "GLB fit review ABI changed");
    try {
        document->FitGlb(vertices, vertexCount, indices, indexCount, Path(path), progress, *stats, review);
        return 1;
    } catch (const std::exception& e) {
        Error(error, capacity, e);
        return 0;
    }
}


HD_EXPORT int HdDnaFitGlbReviewWithResidual(const Document* document, const Document* referenceBody,
    const XMFLOAT3* vertices, std::uint32_t vertexCount, const std::uint32_t* indices, std::uint32_t indexCount,
    const wchar_t* path, const wchar_t* residual, headfit::Progress progress, headfit::Stats* stats,
    headfit::Review* review, std::int32_t* residualWritten, char* error, std::uint32_t capacity) {
    try {
        if (!document || !path || !*path || !residual || !*residual || !stats || !review || !residualWritten ||
            Path(path) == Path(residual))
            throw std::runtime_error("GLB head fit requires DNA and a separate residual output");
        const Path residualPath(residual);
        *residualWritten = 0;
        bool written = false;
        document->FitGlb(vertices, vertexCount, indices, indexCount, Path(path), progress, *stats, review,
            referenceBody, &residualPath, &written);
        *residualWritten = written;
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaApplyGlbHeadResidual(const Document* document, const std::uint8_t* bytes,
    std::uint32_t length, float value, const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !path || !*path)
            throw std::runtime_error("GLB head residual requires an immutable full-fit DNA and an output path");
        document->ApplyGlbHeadResidual(bytes, length, value, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaPlaceGlbHeadResidual(const std::uint8_t* bytes, std::uint32_t length, float scale,
    const XMFLOAT3* offsetMeters, const wchar_t* path, char* error, std::uint32_t capacity) {
    try {
        if (!offsetMeters || !path || !*path)
            throw std::runtime_error("GLB head residual placement requires an offset and an output path");
        auto field = headfit::glbresidual::Decode(bytes, length);
        field.Place(scale, {offsetMeters->x, offsetMeters->y, offsetMeters->z});
        WriteGlbHeadResidual(Path(path), headfit::glbresidual::Encode(field));
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}

HD_EXPORT int HdDnaCorrectAnchors(const Document* document, const headfit::AnchorPair* anchors,
    std::uint32_t count, const wchar_t* path, headfit::Progress progress, float* factor,
    char* error, std::uint32_t capacity) {
    static_assert(sizeof(headfit::AnchorPair) == 24, "Anchor pair ABI changed");
    try {
        *factor = document->CorrectAnchors(anchors, count, Path(path), progress);
        return 1;
    } catch (const std::exception& e) {
        Error(error, capacity, e);
        return 0;
    }
}

HD_EXPORT int HdDnaApplySampledHeadDelta(const Document* document, const std::uint8_t* payload,
    std::uint32_t length, float scale, const wchar_t* path, headfit::Progress progress, char* error, std::uint32_t capacity) {
    try {
        if (!document || !path || !*path)
            throw std::runtime_error("Sampled Global Delta requires a face DNA and an output path");
        document->ApplySampledHeadDelta(payload, length, scale, Path(path), progress);
        return 1;
    } catch (const std::exception& e) { Error(error, capacity, e); return 0; }
}
