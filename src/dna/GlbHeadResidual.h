#pragma once

#include "SurfaceFit.h"

#if !defined(_M_X64)
#error The GLB head residual field uses the native Windows x64 little-endian representation
#endif
#include <cstring>
#include <utility>

namespace headfit::glbresidual {

constexpr std::uint32_t Magic = 0x52464448;
constexpr std::uint16_t Version = 2;
constexpr std::size_t SizeLimit = 16 * 1024 * 1024;
constexpr std::uint32_t WitnessCount = 32;
static_assert(sizeof(float) == 4 && std::numeric_limits<float>::is_iec559);

struct Witness {
    std::uint32_t index;
    Vec donor;
};

inline bool InRange(Vec value, float maximum) {
    return std::isfinite(value.x) && std::isfinite(value.y) && std::isfinite(value.z) &&
        std::abs(value.x) <= maximum && std::abs(value.y) <= maximum && std::abs(value.z) <= maximum;
}

inline void ValidatePlacement(float scale, Vec offset) {
    if (!std::isfinite(scale) || scale < 0.6f || scale > 1.6f || !InRange(offset, 1000) ||
        Length(offset) > 1000)
        throw std::runtime_error("GLB head residual placement is outside the supported range");
}

struct Payload {
    std::uint16_t joints;
    std::vector<std::uint32_t> meshSizes;
    Warp coarse, full;
    std::vector<std::uint16_t> fixedJoints;
    std::vector<Witness> witnesses;
    float collar;
    float scale = 1;
    Vec offset;

    Vec FullPoint(Vec donor) const { return (donor + full.At(donor)) * scale + offset; }

    Vec DonorPoint(Vec placedFull) const {
        const auto fullPoint = (placedFull - offset) / scale;
        auto donor = fullPoint;
        // The codec validates a global contraction bound. Inversion converges to
        // the same donor point for geometry, joints, and corrected positions.
        for (int iteration = 0; iteration < 96; ++iteration) {
            const auto next = fullPoint - full.At(donor);
            if (Dot(next - donor, next - donor) <= 4e-9f)
                return next;
            donor = next;
        }
        throw std::runtime_error("GLB head residual inverse did not converge");
    }

    Vec Difference(Vec placedFull, float value) const {
        const auto donor = DonorPoint(placedFull);
        return (coarse.At(donor) - full.At(donor)) * ((1 - value) * scale);
    }

    void Place(float nextScale, Vec offsetMeters) {
        const auto nextOffset = offsetMeters * 100;
        ValidatePlacement(nextScale, nextOffset);
        const auto combinedScale = scale * nextScale;
        const auto combinedOffset = offset * nextScale + nextOffset;
        ValidatePlacement(combinedScale, combinedOffset);
        scale = combinedScale;
        offset = combinedOffset;
    }
};

class Reader {
public:
    Reader(const std::uint8_t* bytes, std::size_t size) : bytes_(bytes), size_(size) {
        if (!bytes || size > SizeLimit)
            throw std::runtime_error("Invalid GLB head residual payload");
    }

    template<class T>
    T Read() {
        if (size_ < sizeof(T))
            throw std::runtime_error("Truncated GLB head residual payload");
        T result;
        std::memcpy(&result, bytes_, sizeof(T));
        bytes_ += sizeof(T);
        size_ -= sizeof(T);
        return result;
    }

    Vec ReadPoint() { return {Read<float>(), Read<float>(), Read<float>()}; }
    std::size_t Remaining() const { return size_; }

private:
    const std::uint8_t* bytes_;
    std::size_t size_;
};

template<class T>
void Append(std::vector<std::uint8_t>& data, T value) {
    const auto* bytes = reinterpret_cast<const std::uint8_t*>(&value);
    data.insert(data.end(), bytes, bytes + sizeof(value));
}

inline void AppendPoint(std::vector<std::uint8_t>& data, Vec value) {
    Append(data, value.x);
    Append(data, value.y);
    Append(data, value.z);
}

inline Payload Decode(const std::uint8_t* bytes, std::size_t length) {
    Reader input(bytes, length);
    if (input.Read<std::uint32_t>() != Magic || input.Read<std::uint16_t>() != Version ||
        input.Read<std::uint16_t>() != 0)
        throw std::runtime_error("Invalid GLB head residual header");

    const auto meshes = input.Read<std::uint16_t>();
    const auto joints = input.Read<std::uint16_t>();
    const auto fixedCount = input.Read<std::uint16_t>();
    const auto witnessCount = input.Read<std::uint16_t>();
    if (!meshes || meshes > 128 || !joints || joints > 4096 || fixedCount > joints || witnessCount != WitnessCount)
        throw std::runtime_error("Invalid GLB head residual topology counts");

    std::array<int, 3> dimensions;
    std::size_t nodes = 1;
    for (auto& axis : dimensions) {
        const auto size = input.Read<std::uint32_t>();
        if (size < 3 || size > 64)
            throw std::runtime_error("Invalid GLB head residual field dimensions");
        axis = static_cast<int>(size);
        nodes *= size;
    }
    const auto spacing = input.Read<float>();
    const auto origin = input.ReadPoint();
    const auto collar = input.Read<float>();
    const auto scale = input.Read<float>();
    const auto offset = input.ReadPoint();
    ValidatePlacement(scale, offset);
    if (!std::isfinite(spacing) || spacing < 0.05f || spacing > 10 || !InRange(origin, 10000) ||
        !std::isfinite(collar) || std::abs(collar) > 10000)
        throw std::runtime_error("Invalid GLB head residual field coordinates");

    const std::size_t required = meshes * 4 + fixedCount * 2 + witnessCount * 16 + nodes * 24;
    if (input.Remaining() != required)
        throw std::runtime_error("GLB head residual payload length does not match its field");
    std::vector<std::uint32_t> meshSizes(meshes);
    for (auto& size : meshSizes) {
        size = input.Read<std::uint32_t>();
        if (size > 2'000'000)
            throw std::runtime_error("GLB head residual mesh vertex count exceeds the budget");
    }
    std::vector<std::uint16_t> fixedJoints(fixedCount);
    for (std::size_t i = 0; i < fixedJoints.size(); ++i) {
        auto id = input.Read<std::uint16_t>();
        if (id >= joints || (i && id <= fixedJoints[i - 1]))
            throw std::runtime_error("Invalid GLB head residual fixed joint order");
        fixedJoints[i] = id;
    }
    std::vector<Witness> witnesses(witnessCount);
    for (std::size_t i = 0; i < witnesses.size(); ++i) {
        auto index = input.Read<std::uint32_t>();
        auto donor = input.ReadPoint();
        if ((i && index <= witnesses[i - 1].index) || !InRange(donor, 10000))
            throw std::runtime_error("Invalid GLB head residual reference witness");
        witnesses[i] = {index, donor};
    }

    auto readField = [&]() {
        std::vector<Vec> values;
        values.reserve(nodes);
        for (int z = 0; z < dimensions[2]; ++z)
            for (int y = 0; y < dimensions[1]; ++y)
                for (int x = 0; x < dimensions[0]; ++x) {
                    const auto value = input.ReadPoint();
                    const bool boundary = !x || !y || !z || x + 1 == dimensions[0] ||
                        y + 1 == dimensions[1] || z + 1 == dimensions[2];
                    if (!InRange(value, 20) || (boundary && Dot(value, value) != 0))
                        throw std::runtime_error("Invalid GLB head residual field displacement");
                    values.push_back(value);
                }
        Warp field(spacing, origin, dimensions, std::move(values));
        if (field.DerivativeBound() > 0.70f)
            throw std::runtime_error("GLB head residual field exceeds the contraction limit");
        return field;
    };
    auto coarse = readField();
    auto full = readField();
    // A cell touching the protected side of the collar must have all eight
    // corners on the full solution, including the row just above the collar.
    for (int z = 0; z < dimensions[2]; ++z)
        for (int y = 0; y < dimensions[1]; ++y)
            for (int x = 0; x < dimensions[0]; ++x) {
                const auto index = (static_cast<std::size_t>(z) * dimensions[1] + y) * dimensions[0] + x;
                if (origin.y + y * spacing - collar - spacing <= 0 &&
                    Dot(coarse.Nodes()[index] - full.Nodes()[index], coarse.Nodes()[index] - full.Nodes()[index]) != 0)
                    throw std::runtime_error("GLB head residual changes the protected collar field");
            }
    return {joints, std::move(meshSizes), std::move(coarse), std::move(full),
        std::move(fixedJoints), std::move(witnesses), collar, scale, offset};
}

inline std::vector<std::uint8_t> Encode(const Payload& payload) {
    std::vector<std::uint8_t> bytes;
    bytes.reserve(64 + payload.meshSizes.size() * 4 + payload.fixedJoints.size() * 2 +
        payload.witnesses.size() * 16 + payload.full.Nodes().size() * 24);
    Append(bytes, Magic);
    Append(bytes, Version);
    Append<std::uint16_t>(bytes, 0);
    Append(bytes, static_cast<std::uint16_t>(payload.meshSizes.size()));
    Append(bytes, payload.joints);
    Append(bytes, static_cast<std::uint16_t>(payload.fixedJoints.size()));
    Append(bytes, static_cast<std::uint16_t>(payload.witnesses.size()));
    for (auto dimension : payload.full.Dimensions())
        Append(bytes, static_cast<std::uint32_t>(dimension));
    Append(bytes, payload.full.Spacing());
    AppendPoint(bytes, payload.full.Origin());
    Append(bytes, payload.collar);
    Append(bytes, payload.scale);
    AppendPoint(bytes, payload.offset);
    for (auto size : payload.meshSizes)
        Append(bytes, size);
    for (auto id : payload.fixedJoints)
        Append(bytes, id);
    for (auto item : payload.witnesses) {
        Append(bytes, item.index);
        AppendPoint(bytes, item.donor);
    }
    for (auto value : payload.coarse.Nodes())
        AppendPoint(bytes, value);
    for (auto value : payload.full.Nodes())
        AppendPoint(bytes, value);
    return bytes;
}

} // namespace headfit::glbresidual

