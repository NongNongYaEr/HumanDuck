#pragma once

#include "NeckAlignment.h"

namespace bodyonly {
using namespace headfit;
using shoulderfit::SkinLod;

struct Result {
    Vec headPlacementMetres;
    float beforeMm, sourceGapMm;
};
static_assert(sizeof(Result) == 20);

inline constexpr float MaximumResidualCm = 7.f;
inline constexpr float SourceToleranceMm = 4.f;
inline constexpr std::size_t SourcePointLimit = 512;

inline std::vector<Vec> Positions(const SkinLod& lod, const std::vector<std::uint32_t>& indices) {
    std::vector<Vec> result;
    result.reserve(indices.size());
    for (auto index : indices) result.push_back(lod.positions[index]);
    return result;
}

inline Vec Center(const std::vector<Vec>& points) {
    Bounds bounds;
    for (auto point : points) bounds.Add(point);
    return bounds.Center();
}

inline std::vector<std::size_t> MatchOrder(const std::vector<Vec>& source, const std::vector<Vec>& target, Progress progress) {
    const auto count = source.size();
    if (count != target.size()) throw std::runtime_error("Head and body DNA collars have different topology");
    const auto offset = Center(source) - Center(target);
    double best = INFINITY, runner = INFINITY;
    std::vector<std::size_t> ordered(count), trial(count);
    for (bool reverse : {false, true})
        for (std::size_t shift = 0; shift < count; ++shift) {
            Check(progress);
            double score = 0;
            for (std::size_t i = 0; i < count; ++i) {
                trial[i] = (shift + (reverse ? count - i : i)) % count;
                const auto delta = source[i] - target[trial[i]] - offset;
                score += Dot(delta, delta);
            }
            if (score < best) {
                runner = best;
                best = score;
                ordered = trial;
            } else
                runner = std::min(runner, score);
        }
    if (std::sqrt(runner / count) - std::sqrt(best / count) < .035)
        throw std::runtime_error("Source or template collar has ambiguous ordering");
    return ordered;
}

struct Arc {
    const std::vector<Vec>& points;
    std::vector<float> distances{0.f};

    explicit Arc(const std::vector<Vec>& ring) : points(ring) {
        for (std::size_t i = 0; i < points.size(); ++i) {
            const float length = Length(points[(i + 1) % points.size()] - points[i]);
            if (!std::isfinite(length) || length < .0005f)
                throw std::runtime_error("Body source collar contains an invalid or repeated point");
            distances.push_back(distances.back() + length);
        }
    }

    float Phase(std::size_t index) const { return distances[index] / distances.back(); }

    Vec Sample(float phase) const {
        const float distance = (phase - std::floor(phase)) * distances.back();
        const auto end = std::upper_bound(distances.begin(), distances.end() - 1, distance);
        const std::size_t index = static_cast<std::size_t>(end - distances.begin() - 1);
        const float weight = (distance - distances[index]) / (distances[index + 1] - distances[index]);
        return points[index] * (1 - weight) + points[(index + 1) % points.size()] * weight;
    }
};

inline std::vector<Vec> TargetRing(const std::vector<Vec>& donor, const std::vector<Vec>& source, Progress progress) {
    const Arc sourceArc(source);
    if (donor.size() == source.size()) {
        const auto order = MatchOrder(donor, source, progress);
        std::vector<Vec> result;
        result.reserve(order.size());
        for (auto index : order) result.push_back(source[index]);
        return result;
    }

    // For differently tessellated source contours, optimize phase and winding on the actual polylines.
    const Arc donorArc(donor);
    const auto centerOffset = Center(donor) - Center(source);
    const auto phaseCount = std::max<std::size_t>(128, source.size() * 2);
    auto score = [&](float phase, float direction) {
        double sum = 0;
        for (std::size_t i = 0; i < donor.size(); ++i) {
            const auto delta = donor[i] - sourceArc.Sample(phase + direction * donorArc.Phase(i)) - centerOffset;
            sum += Dot(delta, delta);
        }
        return sum;
    };
    auto optimize = [&](float direction) {
        float bestPhase = 0;
        double best = INFINITY;
        for (std::size_t phase = 0; phase < phaseCount; ++phase) {
            if ((phase & 31) == 0) Check(progress);
            const float offset = static_cast<float>(phase) / phaseCount;
            const auto cost = score(offset, direction);
            if (cost < best) {
                best = cost;
                bestPhase = offset;
            }
        }
        const float coarsePhase = bestPhase;
        for (int step = -8; step <= 8; ++step) {
            const float offset = coarsePhase + static_cast<float>(step) / (phaseCount * 8);
            const auto cost = score(offset, direction);
            if (cost < best) {
                best = cost;
                bestPhase = offset;
            }
        }
        return std::pair{best, bestPhase};
    };
    const auto [forwardCost, forwardPhase] = optimize(1.f);
    const auto [reverseCost, reversePhase] = optimize(-1.f);
    if (std::abs(std::sqrt(reverseCost / donor.size()) - std::sqrt(forwardCost / donor.size())) < .035)
        throw std::runtime_error("Body source collar has ambiguous winding");
    const float bestDirection = forwardCost < reverseCost ? 1.f : -1.f;
    const float bestPhase = forwardCost < reverseCost ? forwardPhase : reversePhase;
    std::vector<Vec> result;
    result.reserve(donor.size());
    for (std::size_t i = 0; i < donor.size(); ++i)
        result.push_back(sourceArc.Sample(bestPhase + bestDirection * donorArc.Phase(i)));
    return result;
}

inline std::pair<std::size_t, float> ClosestSegment(Vec point, const std::vector<Vec>& ring) {
    float best = INFINITY, weight = 0;
    std::size_t index = 0;
    for (std::size_t i = 0; i < ring.size(); ++i) {
        const auto edge = ring[(i + 1) % ring.size()] - ring[i];
        const float along = std::clamp(Dot(point - ring[i], edge) / Dot(edge, edge), 0.f, 1.f);
        const auto offset = point - ring[i] - edge * along;
        const auto distance = Dot(offset, offset);
        if (distance < best) {
            best = distance;
            index = i;
            weight = along;
        }
    }
    return {index, weight};
}

inline Vec Transfer(Vec point, const std::vector<Vec>& ring, const std::vector<Vec>& values) {
    const auto [a, weight] = ClosestSegment(point, ring);
    return values[a] * (1 - weight) + values[(a + 1) % values.size()] * weight;
}

inline float GapMm(const std::vector<Vec>& a, const std::vector<Vec>& b, Progress progress) {
    float peak = 0;
    for (const auto* ring : {&a, &b}) {
        const auto& other = ring == &a ? b : a;
        for (const auto point : *ring) {
            Check(progress);
            peak = std::max(peak, Length(point - Transfer(point, other, other)));
        }
    }
    return peak * 10;
}

inline void ApplyResidual(const SkinLod& skin, const std::vector<Vec>& ring, const std::vector<Vec>& residuals,
    const std::vector<float>& distances, float supportCm, std::vector<Vec>& movement, Progress progress) {
    for (std::uint32_t vertex = 0; vertex < movement.size(); ++vertex) {
        if ((vertex & 1023) == 0) Check(progress);
        if (!skin.pinned[vertex] && distances[vertex] < supportCm)
            movement[vertex] += Transfer(skin.positions[vertex], ring, residuals) *
                bodyparams::Smooth(1 - distances[vertex] / supportCm);
    }
}

inline void Validate(const SkinLod& lod, const std::vector<Vec>& movement, Progress progress, float edgeStrain = .85f) {
    std::vector<Vec> fitted(lod.positions.size());
    for (std::size_t i = 0; i < fitted.size(); ++i) fitted[i] = lod.positions[i] + movement[i];
    std::size_t index = 0;
    for (const auto& triangle : lod.triangles) {
        if ((index++ & 2047) == 0) Check(progress);
        if (!PreservesTriangle(lod.positions, fitted, triangle))
            throw std::runtime_error("Body-only neck residual would invert or collapse an authored triangle");
        for (int e = 0; e < 3; ++e) {
            const auto a = triangle[e], b = triangle[(e + 1) % 3];
            const auto offset = movement[b] - movement[a];
            const auto edge = lod.positions[b] - lod.positions[a];
            if (Dot(offset, offset) > edgeStrain * edgeStrain * Dot(edge, edge) + 1e-10f)
                throw std::runtime_error("Body-only neck residual exceeds the collar edge strain guard");
        }
    }
}

} // namespace bodyonly
