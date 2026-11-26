#pragma once

#include "AcrossShoulder.h"

namespace neckfit {
using headfit::Progress;
using headfit::Vec;
using shoulderfit::SkinLod;

struct Result {
    float beforeMm = 0, afterMm = 0, peakMoveMm = 0;
    std::uint32_t changedLods = 0;
};
static_assert(sizeof(Result) == 16, "Neck alignment result ABI changed");

inline constexpr float ToleranceMm = .01f;
inline constexpr float MaximumGapMm = 3.f;
inline constexpr float FalloffCm = 3.5f;

struct AlignmentLod {
    std::uint16_t mesh;
    std::vector<std::uint32_t> ring;
    std::vector<Vec> targets;
    std::vector<Vec> movement;
};

inline std::vector<std::uint32_t> ClosedRing(const SkinLod& lod, std::size_t expected) {
    const auto edges = shoulderfit::Boundary(lod.triangles);
    if (edges.size() != expected)
        throw std::runtime_error("Neck alignment requires a compatible closed collar at every LOD");
    constexpr auto unset = UINT32_MAX;
    std::vector<std::array<std::uint32_t, 2>> neighbors(lod.positions.size(), {unset, unset});
    auto add = [&](std::uint32_t from, std::uint32_t to) {
        auto& pair = neighbors[from];
        if (pair[0] == unset)
            pair[0] = to;
        else if (pair[1] == unset)
            pair[1] = to;
        else
            throw std::runtime_error("Neck alignment found a branched collar boundary");
    };
    for (const auto& edge : edges) {
        add(edge[0], edge[1]);
        add(edge[1], edge[0]);
    }
    std::vector<std::uint32_t> ring;
    ring.reserve(expected);
    const auto start = edges.front()[0];
    auto previous = unset, current = start;
    do {
        ring.push_back(current);
        const auto& pair = neighbors[current];
        if (pair[1] == unset)
            throw std::runtime_error("Neck alignment found an open collar boundary");
        const auto next = pair[0] == previous ? pair[1] : pair[0];
        if (!(headfit::Length(lod.positions[next] - lod.positions[current]) > .01f))
            throw std::runtime_error("Neck alignment found a collapsed collar edge");
        previous = current;
        current = next;
    } while (current != start && ring.size() < expected);
    if (current != start || ring.size() != expected)
        throw std::runtime_error("Neck alignment found more than one collar boundary");
    return ring;
}

inline float MatchRing(const SkinLod& face, const std::vector<Vec>& body, AlignmentLod& alignment) {
    using namespace headfit;
    const auto count = alignment.ring.size();
    auto index = [count](std::size_t vertex, std::size_t shift, bool reverse) {
        return (shift + (reverse ? count - vertex : vertex)) % count;
    };
    double best = INFINITY, runner = INFINITY;
    std::size_t bestShift = 0;
    bool bestReverse = false;
    for (bool reverse : {false, true})
        for (std::size_t shift = 0; shift < count; ++shift) {
            double score = 0;
            for (std::size_t i = 0; i < count; ++i) {
                const auto delta = body[index(i, shift, reverse)] - face.positions[alignment.ring[i]];
                score += Dot(delta, delta);
            }
            if (score < best) {
                runner = best;
                best = score;
                bestShift = shift;
                bestReverse = reverse;
            } else
                runner = std::min(runner, score);
        }
    if (!(std::sqrt(runner / count) - std::sqrt(best / count) >= .05))
        throw std::runtime_error("Neck alignment found ambiguous collar correspondence");
    float peakMm = 0;
    alignment.targets.reserve(count);
    for (std::size_t i = 0; i < count; ++i) {
        const auto target = body[index(i, bestShift, bestReverse)];
        alignment.targets.push_back(target);
        peakMm = std::max(peakMm, Length(target - face.positions[alignment.ring[i]]) * 10);
    }
    if (peakMm > MaximumGapMm)
        throw std::runtime_error("Neck alignment requires a compatible body collar within 3 mm at every LOD");
    return peakMm;
}

inline void BuildMovement(SkinLod& face, AlignmentLod& alignment, Progress progress) {
    using namespace headfit;
    face.pinned.resize(face.positions.size());
    alignment.movement.resize(face.positions.size());
    float top = -INFINITY;
    for (std::size_t i = 0; i < alignment.ring.size(); ++i) {
        const auto vertex = alignment.ring[i];
        face.pinned[vertex] = true;
        alignment.movement[vertex] = alignment.targets[i] - face.positions[vertex];
        top = std::max(top, face.positions[vertex].y);
    }
    const auto distances = shoulderfit::DistancesFromCollar(face, progress);
    for (std::uint32_t vertex = 0; vertex < face.positions.size(); ++vertex) {
        if ((vertex & 1023) == 0)
            Check(progress);
        const auto point = face.positions[vertex];
        const auto distance = std::max(distances[vertex], point.y - top);
        if (face.pinned[vertex] || distance >= FalloffCm)
            continue;
        float nearest = INFINITY;
        Vec movement;
        for (std::size_t i = 0; i < alignment.ring.size(); ++i) {
            const auto a = alignment.ring[i], b = alignment.ring[(i + 1) % alignment.ring.size()];
            const auto start = face.positions[a], edge = face.positions[b] - start;
            const float t = std::clamp(Dot(point - start, edge) / Dot(edge, edge), 0.f, 1.f);
            const auto gap = point - (start + edge * t);
            const auto distance2 = Dot(gap, gap);
            if (distance2 < nearest) {
                nearest = distance2;
                movement = alignment.movement[a] * (1 - t) + alignment.movement[b] * t;
            }
        }
        alignment.movement[vertex] = movement * bodyparams::Smooth(1 - distance / FalloffCm);
    }

    std::vector<Vec> fitted(face.positions.size());
    for (std::size_t i = 0; i < fitted.size(); ++i)
        fitted[i] = face.positions[i] + alignment.movement[i];
    std::size_t triangleIndex = 0;
    for (const auto& triangle : face.triangles) {
        if ((++triangleIndex & 2047) == 0)
            Check(progress);
        if (!PreservesTriangle(face.positions, fitted, triangle))
            throw std::runtime_error("Neck alignment would flip or collapse a collar triangle");
        for (int i = 0; i < 3; ++i) {
            const auto a = triangle[i], b = triangle[(i + 1) % 3];
            const auto edge = face.positions[b] - face.positions[a];
            const auto differential = alignment.movement[b] - alignment.movement[a];
            if (Dot(differential, differential) > .45f * .45f * Dot(edge, edge) + 1e-10f)
                throw std::runtime_error("Neck alignment would overstrain a collar triangle");
        }
    }
}

class Field {
public:
    Field(std::vector<SkinLod> face, const std::vector<SkinLod>& body, Progress progress) {
        std::array<std::vector<Vec>, 4> bodyRings;
        for (std::size_t lod = 0; lod < bodyRings.size(); ++lod) {
            headfit::Check(progress, 50 + static_cast<int>(lod) * 2);
            const auto ring = ClosedRing(body[lod], shoulderfit::CollarCounts[lod * 2]);
            for (auto vertex : ring)
                bodyRings[lod].push_back(body[lod].positions[vertex]);
        }
        for (std::size_t lod = 0; lod < face.size(); ++lod) {
            headfit::Check(progress, 58 + static_cast<int>(lod));
            auto& skin = face[lod];
            AlignmentLod alignment{skin.mesh, ClosedRing(skin, shoulderfit::CollarCounts[lod]), {}, {}};
            const float peakMm = MatchRing(skin, bodyRings[lod / 2], alignment);
            result.beforeMm = std::max(result.beforeMm, peakMm);
            if (peakMm > ToleranceMm) {
                BuildMovement(skin, alignment, progress);
                result.peakMoveMm = std::max(result.peakMoveMm, peakMm);
                ++result.changedLods;
            }
            lods.push_back(std::move(alignment));
        }
    }

    Vec Movement(std::uint16_t mesh, std::uint32_t vertex) const {
        const auto found = std::find_if(lods.begin(), lods.end(), [mesh](const auto& lod) { return lod.mesh == mesh; });
        return found == lods.end() || found->movement.empty() ? Vec{} : found->movement[vertex];
    }

    Result result;
    std::vector<AlignmentLod> lods;
};
}
