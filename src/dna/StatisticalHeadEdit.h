#pragma once

#include "AcrossShoulder.h"

namespace statisticalhead {
using headfit::Progress;
using headfit::Vec;

inline constexpr std::uint32_t PositionCount = 24049;
inline constexpr std::uint32_t MaximumMarkers = 16;
inline constexpr float FadeCm = 3.5f;

struct Info {
    float strength = 1, targetRmsMm = 0, previewRmsMm = 0, peakMoveMm = 0;
};
static_assert(sizeof(Info) == 16, "Statistical head result ABI changed");

struct Source {
    std::vector<shoulderfit::SkinLod> meshes;
    std::array<Vec, 3> attachmentCenters;
    std::array<std::vector<Vec>, 3> rigidJointPositions;
    std::vector<int> rigidMeshes, rigidJoints;
    headfit::Bounds bounds;
    float lockBelow;

    float Fade(Vec point) const {
        return bodyparams::Smooth(bodyparams::Position(point.y, lockBelow, lockBelow + FadeCm));
    }
};

class Edit {
public:
    Edit(const void* owner, const Source& source, const std::vector<Vec>& targets,
        std::vector<bool> fixedJoints, const std::int32_t* markerIndices, std::uint32_t markerCount, Progress progress)
        : owner_(owner), source_(source), field_(source.bounds), fixedJoints_(std::move(fixedJoints)) {
        using namespace headfit;
        const auto& primary = source_.meshes.front().positions;
        if (markerCount > MaximumMarkers || (markerCount && !markerIndices))
            throw std::runtime_error("Statistical edit supports up to 16 indexed drag markers");
        std::vector<bool> marked(primary.size());
        for (std::uint32_t i = 0; i < markerCount; ++i) {
            const auto vertex = static_cast<std::uint32_t>(markerIndices[i]);
            if (vertex >= primary.size() || marked[vertex] || source_.Fade(primary[vertex]) == 0)
                throw std::runtime_error("Statistical drag marker is duplicated, protected or outside the authored head");
            marked[vertex] = true;
            markers_.push_back(primary[vertex]);
        }
        std::vector<float> weights(primary.size());
        for (std::size_t i = 0; i < targets.size(); ++i) {
            if ((i & 1023) == 0)
                Check(progress);
            const float distance2 = Dot(targets[i] - primary[i], targets[i] - primary[i]);
            if (!std::isfinite(distance2) || distance2 > 16.f)
                throw std::runtime_error("Statistical target is not registered to the source head within 4 cm");
            weights[i] = source_.Fade(primary[i]);
        }

        // Project indexed observations into the continuous field used by the GLB writer.
        Warp current(source_.bounds);
        double best = INFINITY;
        int stalled = 0;
        constexpr int maxPasses = 16;
        for (int pass = 0; pass <= maxPasses; ++pass) {
            Check(progress, 25 + pass * 2);
            auto step = current.BeginStep();
            double loss = 0;
            for (std::size_t i = 0; i < primary.size(); ++i) {
                if ((i & 1023) == 0)
                    Check(progress);
                if (weights[i] == 0)
                    continue;
                const auto residual = targets[i] - primary[i] - current.At(primary[i]);
                const float confidence = weights[i] * (marked[i] ? 32.f : 1.f);
                loss += Dot(residual, residual) * confidence;
                if (pass < maxPasses)
                    current.Add(step, primary[i], Limit(residual, 1.6f), confidence);
            }
            if (loss < best) {
                field_ = current;
                const bool improved = best - loss > std::max(1e-9, loss * .00001);
                stalled = improved ? 0 : stalled + 1;
                best = loss;
            } else
                ++stalled;
            if (pass == maxPasses || stalled == 2 || loss <= 1e-10)
                break;
            current.Apply(step, progress);
        }

        Check(progress, 62);
        if (!markers_.empty()) {
            // If a group reaches outside the supported region, hold the entire rigid group.
            for (std::size_t group = 0; group < rigidSupport_.size(); ++group) {
                rigidSupport_[group] = Support(source_.attachmentCenters[group]);
                for (const auto point : source_.rigidJointPositions[group])
                    rigidSupport_[group] = std::min(rigidSupport_[group], Support(point));
            }
            for (const auto& mesh : source_.meshes) {
                const auto group = source_.rigidMeshes[mesh.mesh];
                if (group < 0)
                    continue;
                for (const auto point : mesh.positions) {
                    rigidSupport_[group] = std::min(rigidSupport_[group], Support(point));
                    if (rigidSupport_[group] == 0)
                        break;
                }
            }
        }
        while (!Safe(progress)) {
            info.strength *= .8f;
            if (info.strength < .4f)
                throw std::runtime_error("Statistical deformation would distort an authored face or attachment mesh");
        }
        double before2 = 0, after2 = 0;
        std::size_t active = 0;
        for (std::size_t i = 0; i < primary.size(); ++i) {
            if ((i & 1023) == 0)
                Check(progress);
            if (weights[i] == 0)
                continue;
            const auto desired = targets[i] - primary[i];
            const auto residual = desired - At(primary[i]);
            before2 += Dot(desired, desired);
            after2 += Dot(residual, residual);
            ++active;
        }
        if (!active)
            throw std::runtime_error("The source has no editable head surface above the protected collar");
        info.targetRmsMm = static_cast<float>(std::sqrt(before2 / active) * 10);
        info.previewRmsMm = static_cast<float>(std::sqrt(after2 / active) * 10);
    }

    void RequireOwner(const void* owner) const {
        if (owner != owner_)
            throw std::runtime_error("Statistical edit belongs to a different source DNA");
    }

    Vec MeshMovement(std::uint16_t mesh, Vec point) const {
        const int group = source_.rigidMeshes[mesh];
        return group >= 0 ? RigidMovement(group) : At(point);
    }

    Vec JointMovement(std::uint16_t joint, Vec point) const {
        if (fixedJoints_[joint])
            return {};
        const int group = source_.rigidJoints[joint];
        return group >= 0 ? RigidMovement(group) : At(point);
    }

    bool IsProtected(Vec point) const { return point.y <= source_.lockBelow || Support(point) == 0; }

    bool PreserveNormal(std::uint16_t mesh, Vec point) const {
        return source_.rigidMeshes[mesh] >= 0 || IsProtected(point);
    }

    Info info;

private:
    const void* owner_;
    const Source& source_;
    headfit::Warp field_;
    std::vector<bool> fixedJoints_;
    std::vector<Vec> markers_;
    std::array<float, 3> rigidSupport_{1, 1, 1};

    float Support(Vec point) const {
        if (markers_.empty())
            return 1;
        float closest2 = 16;
        for (const auto marker : markers_) {
            const auto delta = point - marker;
            closest2 = std::min(closest2, headfit::Dot(delta, delta));
            if (closest2 <= 9)
                return 1;
        }
        return bodyparams::Smooth(4 - std::sqrt(closest2));
    }

    Vec Displacement(Vec point, float support) const {
        if (support == 0)
            return {};
        return field_.At(point) * (source_.Fade(point) * info.strength * support);
    }

    Vec At(Vec point) const { return Displacement(point, Support(point)); }

    Vec RigidMovement(int group) const {
        return Displacement(source_.attachmentCenters[group], rigidSupport_[group]);
    }

    bool Safe(Progress progress) {
        using namespace headfit;
        float peakCm = 0;
        for (const auto& mesh : source_.meshes) {
            Check(progress);
            std::vector<Vec> moved(mesh.positions.size());
            for (std::size_t i = 0; i < mesh.positions.size(); ++i) {
                if ((i & 1023) == 0)
                    Check(progress);
                const auto p = mesh.positions[i];
                const auto movement = MeshMovement(mesh.mesh, p);
                moved[i] = p + movement;
                peakCm = std::max(peakCm, Length(movement));
            }
            if (!PreservesTriangles(mesh.positions, mesh.triangles, moved))
                return false;
        }
        info.peakMoveMm = peakCm * 10;
        return true;
    }
};
}
