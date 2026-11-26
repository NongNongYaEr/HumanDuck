#pragma once

#include "AcrossShoulder.h"

namespace necklength {
using headfit::Vec;

struct Frame {
    Vec lower, direction;
    float radius;

    bool Contains(Vec point) const {
        const auto relative = point - lower;
        return headfit::Dot(relative, relative) < radius * radius;
    }

    Vec Displacement(Vec point, float offset) const {
        constexpr float coreRadius = .40f;
        if (!Contains(point))
            return {};
        const float t = std::clamp((headfit::Length(point - lower) - coreRadius) / (radius - coreRadius), 0.0f, 1.0f);
        return direction * (offset * (1 - t * t * (3 - 2 * t)));
    }
};

static_assert(sizeof(Frame) == 7 * sizeof(float));

class Field {
public:
    Field(std::vector<shoulderfit::SkinLod> lods, Frame frame, float offset, headfit::Progress progress)
        : lods_(std::move(lods)) {
        using namespace headfit;
        if (!std::isfinite(offset) || !(frame.radius >= 1.45f && frame.radius <= 1.72f))
            throw shoulderfit::Rejected("Neck Length exceeds the supported local deformation range");
        if (lods_.size() != shoulderfit::CollarCounts.size() || lods_[0].positions.size() != 24049)
            throw std::runtime_error("Neck Length requires the authored eight MetaHuman head LODs");
        const auto& primary = lods_[0].positions;
        const auto anchorAxis = primary[6021] - primary[2982];
        const float length = Length(anchorAxis);
        if (!(length > 3.0f && length + offset > 0 && -anchorAxis.y > .65f * length &&
            Length(primary[6021] - frame.lower) <= .008f &&
            Length(anchorAxis * (1 / length) - frame.direction) <= .002f &&
            Length(primary[2990] - frame.lower) >= frame.radius + .02f))
            throw shoulderfit::Rejected("Neck Length anchors differ from the prepared measurement frame");

        for (std::size_t i = 0; i < lods_.size(); ++i) {
            Check(progress, 52 + static_cast<int>(i) * 2);
            auto& lod = lods_[i];
            const auto ring = shoulderfit::Boundary(lod.triangles);
            if (ring.size() != shoulderfit::CollarCounts[i])
                throw std::runtime_error("Neck Length requires the authored collar boundary at every LOD");
            for (const auto& edge : ring)
                for (auto vertex : edge)
                    if (frame.Contains(lod.positions[vertex]))
                        throw shoulderfit::Rejected("Neck Length would move the head and body seam");
            PrepareLod(lod, frame, offset, progress);
        }
    }

    Vec At(std::uint16_t mesh, std::uint32_t vertex) const {
        const auto* lod = Find(mesh);
        return lod ? lod->neutralOffsets[vertex] : Vec{};
    }

    bool PreserveNormal(std::uint16_t mesh, std::uint32_t vertex) const {
        const auto* lod = Find(mesh);
        return !lod || lod->pinned[vertex];
    }

private:
    const shoulderfit::SkinLod* Find(std::uint16_t mesh) const {
        const auto found = std::find_if(lods_.begin(), lods_.end(), [&](const auto& lod) { return lod.mesh == mesh; });
        return found == lods_.end() ? nullptr : &*found;
    }

    static void PrepareLod(shoulderfit::SkinLod& lod, Frame frame, float offset, headfit::Progress progress) {
        using namespace headfit;
        lod.neutralOffsets.reserve(lod.positions.size());
        for (auto point : lod.positions)
            lod.neutralOffsets.push_back(frame.Displacement(point, offset));
        lod.pinned.resize(lod.positions.size(), true);
        std::size_t index = 0;
        for (const auto& [a, b, c] : lod.triangles) {
            if ((++index & 2047) == 0)
                Check(progress);
            const auto d0 = lod.neutralOffsets[a], d1 = lod.neutralOffsets[b], d2 = lod.neutralOffsets[c];
            if (Dot(d0, d0) + Dot(d1, d1) + Dot(d2, d2) == 0)
                continue;
            lod.pinned[a] = lod.pinned[b] = lod.pinned[c] = false;
            const auto e1 = lod.positions[b] - lod.positions[a], e2 = lod.positions[c] - lod.positions[a];
            const auto before = Cross(e1, e2);
            const float area2 = Dot(before, before);
            if (area2 <= 1e-10f)
                continue;
            const auto after = Cross(e1 + d1 - d0, e2 + d2 - d0);
            const float movedArea2 = Dot(after, after);
            if (!(Dot(before, after) > 0 && movedArea2 >= area2 * .45f * .45f && movedArea2 <= area2 * 1.70f * 1.70f))
                throw shoulderfit::Rejected("Neck Length would distort the neck skin; reduce the change");
        }
    }

    std::vector<shoulderfit::SkinLod> lods_;
};
}
