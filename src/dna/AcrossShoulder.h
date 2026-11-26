#pragma once

#include "BodyParameters.h"

#include <functional>
#include <queue>

namespace shoulderfit {
using headfit::Progress;
using headfit::Triangle;
using headfit::Vec;
using Edge = std::array<std::uint32_t, 2>;
using Segment = std::array<Vec, 2>;

inline constexpr std::array<std::uint32_t, 8> CollarCounts{92, 92, 46, 46, 22, 22, 16, 16};

struct NeckFrame {
    Vec center, normal;
    float upperFadeStartY, upperY;
};

static_assert(sizeof(NeckFrame) == 8 * sizeof(float));

class Rejected : public std::runtime_error {
public:
    using std::runtime_error::runtime_error;
};

struct SkinLod {
    std::uint16_t mesh;
    std::vector<Vec> positions;
    std::vector<Triangle> triangles;
    std::vector<bool> pinned;
    std::vector<Vec> tangentNormals;
    std::vector<Vec> neutralOffsets;
};

struct NeckJawSample {
    std::vector<Vec> neutral;
    std::vector<Vec> turned;
};

inline std::vector<Edge> Boundary(const std::vector<Triangle>& triangles) {
    std::map<Edge, std::uint32_t> edges;
    for (const auto& face : triangles)
        for (int i = 0; i < 3; ++i) {
            auto [a, b] = std::minmax(face[i], face[(i + 1) % 3]);
            if (a != b)
                ++edges[{a, b}];
        }
    std::vector<Edge> result;
    for (const auto& [edge, count] : edges)
        if (count == 1)
            result.push_back(edge);
    return result;
}

inline std::vector<float> DistancesFromVertices(const SkinLod& lod, const std::vector<bool>& seeds, Progress progress,
    float maximumDistance = INFINITY) {
    std::vector<std::vector<std::uint32_t>> adjacent(lod.positions.size());
    for (const auto& face : lod.triangles)
        for (int i = 0; i < 3; ++i) {
            const auto a = face[i], b = face[(i + 1) % 3];
            adjacent[a].push_back(b);
            adjacent[b].push_back(a);
        }
    using Step = std::pair<float, std::uint32_t>;
    std::priority_queue<Step, std::vector<Step>, std::greater<Step>> queue;
    std::vector<float> distances(lod.positions.size(), INFINITY);
    for (std::uint32_t i = 0; i < seeds.size(); ++i)
        if (seeds[i]) {
            distances[i] = 0;
            queue.emplace(0.0f, i);
        }
    std::uint32_t steps = 0;
    while (!queue.empty()) {
        if ((++steps & 2047) == 0)
            headfit::Check(progress);
        const auto [distance, vertex] = queue.top();
        queue.pop();
        if (distance != distances[vertex])
            continue;
        for (auto next : adjacent[vertex]) {
            const float nextDistance = distance + headfit::Length(lod.positions[next] - lod.positions[vertex]);
            if (nextDistance < distances[next] && nextDistance < maximumDistance) {
                distances[next] = nextDistance;
                queue.emplace(nextDistance, next);
            }
        }
    }
    return distances;
}

inline std::vector<float> DistancesFromCollar(const SkinLod& lod, Progress progress) {
    return DistancesFromVertices(lod, lod.pinned, progress);
}

class Field {
public:
    explicit Field(std::vector<SkinLod> lods, Progress progress, const NeckFrame* neck = nullptr,
        const std::vector<NeckJawSample>& jawLods = {})
        : lods_(std::move(lods)), surface_(lods_.front().positions, lods_.front().triangles, progress) {
        using namespace headfit;
        headfit::Bounds collar;
        for (std::size_t index = 0; index < lods_.size(); ++index) {
            auto& lod = lods_[index];
            auto boundary = Boundary(lod.triangles);
            if (boundary.size() != CollarCounts[index])
                throw std::runtime_error("Across Shoulder requires the authored neck boundary at each skin LOD");
            lod.pinned.resize(lod.positions.size());
            for (const auto& edge : boundary) {
                const auto a = lod.positions[edge[0]], b = lod.positions[edge[1]];
                lod.pinned[edge[0]] = lod.pinned[edge[1]] = true;
                collars_.push_back({a, b});
                if (index == 0) {
                    collar.Add(a);
                    collar.Add(b);
                }
            }
            lod.tangentNormals.resize(lod.positions.size());
            // Keep the first ring's movement in the local collar tangent plane.
            for (const auto& face : lod.triangles) {
                if (!lod.pinned[face[0]] && !lod.pinned[face[1]] && !lod.pinned[face[2]])
                    continue;
                const auto start = lod.positions[face[0]];
                const auto normal = Cross(lod.positions[face[1]] - start, lod.positions[face[2]] - start);
                for (auto vertex : face)
                    if (!lod.pinned[vertex])
                        lod.tangentNormals[vertex] += normal;
            }
            for (auto& normal : lod.tangentNormals)
                normal = Unit(normal);
        }
        const auto width = collar.max.x - collar.min.x;
        if (!(width > 15.0f))
            throw std::runtime_error("Across Shoulder requires a complete neutral collar");
        cutoff_ = collar.max.y + 4.5f;
        const float onset = collar.max.y + 1.4f;
        const auto center = collar.Center().x;
        const auto& primary = lods_.front();
        auto distance = DistancesFromCollar(primary, progress);
        displacement_.resize(primary.positions.size());
        for (std::size_t vertex = 0; vertex < displacement_.size(); ++vertex) {
            const Vec point = primary.positions[vertex];
            const float heightFade = 1 - bodyparams::Smooth(bodyparams::Position(point.y, onset, cutoff_));
            displacement_[vertex] = (point.x - center) / width * bodyparams::Smooth(distance[vertex] / 1.4f) * heightFade;
        }
        if (neck) {
            const auto normalSquared = Dot(neck->normal, neck->normal);
            if (!(normalSquared > .99f && normalSquared < 1.01f && neck->normal.y > 0 &&
                neck->center.x > collar.min.x && neck->center.x < collar.max.x &&
                neck->center.z > collar.min.z && neck->center.z < collar.max.z &&
                collar.max.y < neck->center.y && neck->center.y <= neck->upperFadeStartY &&
                neck->upperFadeStartY < neck->upperY && std::isfinite(neck->upperY)))
                throw Rejected("Neck circumference requires a valid contour frame between the collar and jaw");
            neckFrame_ = *neck;
            neckFrame_->normal = Unit(neck->normal);
            neckLods_.resize(lods_.size());
        }
        for (std::size_t index = 0; index < lods_.size(); ++index) {
            auto& lod = lods_[index];
            lod.neutralOffsets.resize(lod.positions.size());
            for (std::uint32_t vertex = 0; vertex < lod.positions.size(); ++vertex) {
                if ((vertex & 1023) == 0)
                    Check(progress);
                lod.neutralOffsets[vertex] = Offset(lod, vertex, lod.positions[vertex]);
            }
            if (neckFrame_) {
                auto& neckLod = neckLods_[index];
                neckLod.collarDistances = index == 0 ? std::move(distance) : DistancesFromCollar(lod, progress);
                neckLod.neutralOffsets.resize(lod.positions.size());
                for (std::uint32_t vertex = 0; vertex < lod.positions.size(); ++vertex) {
                    if ((vertex & 1023) == 0)
                        Check(progress);
                    neckLod.neutralOffsets[vertex] = NeckOffset(lod, neckLod, vertex, lod.positions[vertex]);
                }
                neckLod.jawWeights = JawWeights(lod, neckLod, jawLods.at(index), progress);
            }
        }
    }

    const SkinLod& Primary() const { return lods_.front(); }

    Vec At(std::uint16_t mesh, std::uint32_t vertex, Vec point) const {
        const auto* lod = FindLod(mesh);
        return lod ? Offset(*lod, vertex, point) : Vec{};
    }

    Vec AtNeutral(std::uint16_t mesh, std::uint32_t vertex) const {
        const auto* lod = FindLod(mesh);
        return lod ? lod->neutralOffsets[vertex] : Vec{};
    }

    bool PreserveNormal(std::uint16_t mesh, std::uint32_t vertex) const {
        const auto* lod = FindLod(mesh);
        return !lod || lod->pinned[vertex] || lod->positions[vertex].y >= cutoff_;
    }

    Vec CombinedAt(std::uint16_t mesh, std::uint32_t vertex, Vec point, bool neutral, float amount, float neckScale) const {
        const auto* lod = FindLod(mesh);
        if (!lod)
            return {};
        if (neckScale == 0)
            return (neutral ? lod->neutralOffsets[vertex] : Offset(*lod, vertex, point)) * amount;
        if (lod->pinned[vertex] || lod->positions[vertex].y >= std::max(cutoff_, neckFrame_->upperY))
            return {};
        const auto& neckLod = neckLods_[static_cast<std::size_t>(lod - lods_.data())];
        const auto neck = (neutral ? neckLod.neutralOffsets[vertex] : NeckOffset(*lod, neckLod, vertex, point)) *
            neckLod.ScaleAt(vertex, neckScale);
        if (amount == 0)
            return neck;
        return (neutral ? lod->neutralOffsets[vertex] : Offset(*lod, vertex, point)) * amount + neck;
    }

    bool PreserveCombinedNormal(std::uint16_t mesh, std::uint32_t vertex, float amount) const {
        const auto* lod = FindLod(mesh);
        return !lod || lod->pinned[vertex] ||
            (lod->positions[vertex].y >= neckFrame_->upperY && (amount == 0 || lod->positions[vertex].y >= cutoff_));
    }

    void Validate(float amount, Progress progress, float neckScale = 0) const {
        using namespace headfit;
        if (!std::isfinite(amount) || !std::isfinite(neckScale) || neckScale <= -1)
            throw Rejected("The head size change must be finite and retain a positive neck radius");
        if (neckScale != 0 && !neckFrame_)
            throw Rejected("Neck circumference requires a prepared contour frame");
        if (amount == 0 && neckScale == 0)
            return;
        constexpr float MaxGradient = .55f;
        for (std::size_t lodIndex = 0; lodIndex < lods_.size(); ++lodIndex) {
            const auto& lod = lods_[lodIndex];
            std::size_t index = 0;
            for (const auto& face : lod.triangles) {
                if ((++index & 2047) == 0)
                    Check(progress);
                const auto displacement = [&](std::uint32_t i) {
                    const auto shoulder = lod.neutralOffsets[i] * amount;
                    if (neckScale == 0)
                        return shoulder;
                    const auto& neckLod = neckLods_[lodIndex];
                    const auto neck = neckLod.neutralOffsets[i] * neckLod.ScaleAt(i, neckScale);
                    return amount == 0 ? neck : shoulder + neck;
                };
                const auto d0 = displacement(face[0]);
                const auto d1 = displacement(face[1]) - d0;
                const auto d2 = displacement(face[2]) - d0;
                if (Dot(d1, d1) + Dot(d2, d2) == 0)
                    continue;
                const auto start = lod.positions[face[0]];
                const auto e1 = lod.positions[face[1]] - start, e2 = lod.positions[face[2]] - start;
                const auto normal = Cross(e1, e2);
                const auto area2 = Dot(normal, normal);
                if (area2 <= 1e-10f)
                    continue;
                const auto moved = Cross(e1 + d1, e2 + d2);
                const auto movedArea2 = Dot(moved, moved);
                const auto gradient2 = (Dot(e2, e2) * Dot(d1, d1) + Dot(e1, e1) * Dot(d2, d2) -
                    2 * Dot(e1, e2) * Dot(d1, d2)) / area2;
                if (!(Dot(normal, moved) > 0 && movedArea2 >= area2 * .60f * .60f &&
                    movedArea2 <= area2 * 1.50f * 1.50f && gradient2 <= MaxGradient * MaxGradient))
                    throw Rejected(neckScale == 0 ? "Across Shoulder would distort the collar mesh; reduce the change" :
                        "The combined head size changes would distort the neck mesh; reduce the change");
            }
        }
    }

private:
    struct NeckLod {
        std::vector<float> collarDistances;
        std::vector<Vec> neutralOffsets;
        std::vector<float> jawWeights;

        float ScaleAt(std::uint32_t vertex, float scale) const {
            return jawWeights.empty() ? scale : scale * jawWeights[vertex];
        }
    };

    static std::vector<float> JawWeights(const SkinLod& lod, const NeckLod& neckLod,
        const NeckJawSample& poses, Progress progress) {
        using namespace headfit;
        if (poses.neutral.size() != lod.positions.size() || poses.turned.size() != lod.positions.size())
            throw std::runtime_error("Neck circumference requires the authored jaw pose at every skin LOD");
        constexpr float CollapsedEdgeRatio = .20f;
        constexpr float SliverHeightRatio = .05f;
        constexpr float PosedAreaRatio = .30f;
        constexpr float FadeDistanceCm = 1.8f;
        std::vector<bool> seeds(lod.positions.size());
        std::size_t index = 0;
        for (const auto& [a, b, c] : lod.triangles) {
            if ((++index & 2047) == 0)
                Check(progress);
            const auto active = [&](std::uint32_t vertex) {
                return Dot(neckLod.neutralOffsets[vertex], neckLod.neutralOffsets[vertex]) > 1e-12f;
            };
            if (!active(a) && !active(b) && !active(c))
                continue;
            const auto neutralAB = lod.positions[b] - lod.positions[a], neutralAC = lod.positions[c] - lod.positions[a];
            const float neutralArea = Length(Cross(neutralAB, neutralAC));
            const auto fragile = [&](const std::vector<Vec>& jaw) {
                const auto ab = jaw[b] - jaw[a], ac = jaw[c] - jaw[a], bc = jaw[c] - jaw[b];
                const float ab2 = Dot(ab, ab), ac2 = Dot(ac, ac), bc2 = Dot(bc, bc);
                const float longest2 = std::max({ab2, ac2, bc2});
                if (longest2 <= 1e-10f)
                    return false;
                const float area = Length(Cross(ab, ac));
                if (area < neutralArea * PosedAreaRatio)
                    return true;
                if (area >= longest2 * SliverHeightRatio)
                    return false;
                const auto collapsed = [&](Vec edge, float posedLength2) {
                    return posedLength2 < Dot(edge, edge) * CollapsedEdgeRatio * CollapsedEdgeRatio;
                };
                return collapsed(neutralAB, ab2) || collapsed(neutralAC, ac2) || collapsed(neutralAC - neutralAB, bc2);
            };
            if (fragile(poses.neutral) || fragile(poses.turned))
                seeds[a] = seeds[b] = seeds[c] = true;
        }
        if (std::none_of(seeds.begin(), seeds.end(), [](bool seed) { return seed; }))
            return {};
        // Blend away radial motion around source triangles that become thin under the jaw rig.
        // Measuring distance along the authored surface keeps separate parts of the neck independent.
        auto weights = DistancesFromVertices(lod, seeds, progress, FadeDistanceCm);
        for (auto& distance : weights)
            distance = bodyparams::Smooth(distance / FadeDistanceCm);
        return weights;
    }

    const SkinLod* FindLod(std::uint16_t mesh) const {
        const auto found = std::find_if(lods_.begin(), lods_.end(),
            [mesh](const SkinLod& lod) { return lod.mesh == mesh; });
        return found == lods_.end() ? nullptr : &*found;
    }

    Vec Offset(const SkinLod& lod, std::uint32_t vertex, Vec point) const {
        using namespace headfit;
        if (lod.pinned[vertex] || point.y >= cutoff_)
            return {};
        const auto hit = surface_.Closest(point, {}, 1.5f, -1);
        if (!hit.found)
            return {};
        const float lateral = displacement_[hit.ids[0]] * hit.weights.x +
            displacement_[hit.ids[1]] * hit.weights.y + displacement_[hit.ids[2]] * hit.weights.z;
        if (lateral == 0)
            return {};
        float collarDistance2 = INFINITY;
        for (const auto& collar : collars_) {
            const auto edge = collar[1] - collar[0];
            const auto edge2 = Dot(edge, edge);
            if (edge2 <= 1e-12f)
                continue;
            const float along = std::clamp(Dot(point - collar[0], edge) / edge2, 0.0f, 1.0f);
            const auto gap = point - (collar[0] + edge * along);
            collarDistance2 = std::min(collarDistance2, Dot(gap, gap));
        }
        const float collarFade = bodyparams::Smooth(std::sqrt(collarDistance2) / .35f);
        const float shellFade = 1 - bodyparams::Smooth(bodyparams::Position(std::sqrt(hit.distanceSquared), .45f, 1.5f));
        const Vec move{lateral * collarFade * shellFade, 0, 0};
        const auto tangentNormal = lod.tangentNormals[vertex];
        return move - tangentNormal * Dot(move, tangentNormal);
    }

    Vec NeckOffset(const SkinLod& lod, const NeckLod& neckLod, std::uint32_t vertex, Vec point) const {
        using namespace headfit;
        const auto& frame = *neckFrame_;
        const float collarDistance = neckLod.collarDistances[vertex];
        if (lod.pinned[vertex] || lod.positions[vertex].y >= frame.upperY || point.y >= frame.upperY ||
            !std::isfinite(collarDistance))
            return {};
        const float upperFade = 1 - bodyparams::Smooth(bodyparams::Position(point.y, frame.upperFadeStartY, frame.upperY));
        const auto relative = point - frame.center;
        const float planeDistance = Dot(relative, frame.normal);
        const float planeFade = 1 - bodyparams::Smooth(bodyparams::Position(std::abs(planeDistance), .9f,
            planeDistance < 0 ? 2.7f : 3.0f));
        const float collarFade = bodyparams::Smooth(bodyparams::Position(collarDistance, .15f, 1.1f));
        const auto radial = relative - frame.normal * planeDistance;
        const auto move = radial * (upperFade * planeFade * collarFade);
        const auto tangentNormal = lod.tangentNormals[vertex];
        return move - tangentNormal * Dot(move, tangentNormal);
    }

    std::vector<SkinLod> lods_;
    headfit::Surface surface_;
    std::vector<Segment> collars_;
    std::vector<float> displacement_;
    std::optional<NeckFrame> neckFrame_;
    std::vector<NeckLod> neckLods_;
    float cutoff_ = 0;
};
}
