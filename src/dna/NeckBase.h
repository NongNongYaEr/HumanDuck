#pragma once

#include "AcrossShoulder.h"

namespace neckbasefit {
using headfit::Progress;
using headfit::Vec;
using shoulderfit::Rejected;

inline constexpr std::uint32_t MaxProtectedPoints = 128;

struct Frame {
    Vec reference, center, normal, lengthLower;
    float upperY;

    // Matches BodyNeckBaseField.Warp in canonical centimetres.
    Vec Offset(Vec point, const std::vector<Vec>& protectedPoints, float scale) const {
        using namespace headfit;
        if (scale == 0 || point.y >= upperY)
            return {};
        auto smooth = [](float first, float last, float value) {
            return bodyparams::Smooth(bodyparams::Position(value, first, last));
        };
        const float band = 1 - smooth(.40f, 2.65f, std::abs(Dot(point - reference, normal)));
        if (band == 0)
            return {};
        float distance = INFINITY;
        for (const auto& protect : protectedPoints)
            distance = std::min(distance, Length(point - protect));
        const float front = smooth(.60f, 2.25f, Length(point - reference));
        const float length = smooth(.50f, 1.65f, Length(point - lengthLower));
        const float landmarks = smooth(.65f, 1.55f, distance);
        auto radius = point - center;
        radius = radius - normal * Dot(radius, normal);
        const float width = 1 - smooth(6.5f, 8.2f, Length(radius));
        const float face = 1 - smooth(upperY - .9f, upperY, point.y);
        return radius * (scale * band * front * length * landmarks * width * face);
    }
};

static_assert(sizeof(Frame) == 13 * sizeof(float));

class Field {
public:
    Field(Frame frame, const Vec* points, std::uint32_t count, std::vector<shoulderfit::SkinLod> lods,
        float scale, Progress progress)
        : frame_(frame), lods_(std::move(lods)), scale_(scale) {
        using namespace headfit;
        auto finite = [](Vec value) { return std::isfinite(Dot(value, value)); };
        if (!points || count < 4 || count > MaxProtectedPoints || !std::isfinite(scale) || scale <= -1 ||
            !finite(frame.reference) || !finite(frame.center) || !finite(frame.normal) || !finite(frame.lengthLower) ||
            std::abs(Dot(frame.normal, frame.normal) - 1) > .001f || !std::isfinite(frame.upperY) ||
            frame.upperY <= frame.reference.y || lods_.size() != shoulderfit::CollarCounts.size())
            throw Rejected("Neck Base requires a valid neck frame and eight compatible face LODs");
        protected_.assign(points, points + count);
        if (!std::all_of(protected_.begin(), protected_.end(), finite))
            throw Rejected("Neck Base has non-finite protected points");
        for (std::size_t level = 0; level < lods_.size(); ++level) {
            Check(progress);
            auto& lod = lods_[level];
            const auto boundary = shoulderfit::Boundary(lod.triangles);
            if (boundary.size() != shoulderfit::CollarCounts[level])
                throw Rejected("Neck Base requires the authored collar in every face LOD");
            lod.pinned.assign(lod.positions.size(), false);
            for (const auto& edge : boundary)
                lod.pinned[edge[0]] = lod.pinned[edge[1]] = true;
            lod.neutralOffsets.resize(lod.positions.size());
            for (std::uint32_t vertex = 0; vertex < lod.positions.size(); ++vertex) {
                if ((vertex & 1023) == 0)
                    Check(progress);
                const auto offset = frame_.Offset(lod.positions[vertex], protected_, scale_);
                if (lod.pinned[vertex] && Dot(offset, offset) > 1e-12f)
                    throw Rejected("Neck Base would displace an authored collar vertex");
                if (!lod.pinned[vertex])
                    lod.neutralOffsets[vertex] = offset;
            }
            ValidateLod(lod, progress);
        }
    }

    Vec At(std::uint16_t mesh, std::uint32_t vertex, Vec position, bool neutral) const {
        const auto* lod = FindLod(mesh);
        if (!lod || lod->pinned[vertex] || lod->positions[vertex].y >= frame_.upperY)
            return {};
        return neutral ? lod->neutralOffsets[vertex] : frame_.Offset(position, protected_, scale_);
    }

    bool PreserveNormal(std::uint16_t mesh, std::uint32_t vertex) const {
        const auto* lod = FindLod(mesh);
        if (!lod)
            return true;
        const auto offset = lod->neutralOffsets[vertex];
        return headfit::Dot(offset, offset) == 0;
    }

private:
    const shoulderfit::SkinLod* FindLod(std::uint16_t mesh) const {
        const auto lod = std::find_if(lods_.begin(), lods_.end(), [mesh](const auto& value) { return value.mesh == mesh; });
        return lod == lods_.end() ? nullptr : &*lod;
    }

    static void ValidateLod(const shoulderfit::SkinLod& lod, Progress progress) {
        using namespace headfit;
        constexpr float MaxGradient = .55f;
        for (std::size_t face = 0; face < lod.triangles.size(); ++face) {
            if ((face & 2047) == 0)
                Check(progress);
            const auto [a, b, c] = lod.triangles[face];
            const auto d1 = lod.neutralOffsets[b] - lod.neutralOffsets[a];
            const auto d2 = lod.neutralOffsets[c] - lod.neutralOffsets[a];
            if (Dot(d1, d1) + Dot(d2, d2) == 0)
                continue;
            const auto e1 = lod.positions[b] - lod.positions[a];
            const auto e2 = lod.positions[c] - lod.positions[a];
            const auto normal = Cross(e1, e2);
            const float area2 = Dot(normal, normal);
            if (area2 <= 1e-10f)
                continue;
            const auto moved = Cross(e1 + d1, e2 + d2);
            const float movedArea2 = Dot(moved, moved);
            const float gradient2 = (Dot(e2, e2) * Dot(d1, d1) + Dot(e1, e1) * Dot(d2, d2) -
                2 * Dot(e1, e2) * Dot(d1, d2)) / area2;
            if (!(Dot(normal, moved) > 0 && movedArea2 >= area2 * .60f * .60f &&
                movedArea2 <= area2 * 1.50f * 1.50f && gradient2 <= MaxGradient * MaxGradient))
                throw Rejected("Neck Base would distort the head mesh; reduce the change");
        }
    }

    Frame frame_;
    std::vector<Vec> protected_;
    std::vector<shoulderfit::SkinLod> lods_;
    float scale_;
};
}
