#pragma once

#include "AcrossShoulder.h"

#include <string>

namespace sculpt {
using headfit::Progress;
using headfit::Triangle;
using headfit::Vec;
using shoulderfit::SkinLod;

// Pairs of neutral collar positions and their displacements, in canonical centimeters.
struct SeamSegment { Vec a, b, moveA, moveB; };

inline Vec SampleSeam(Vec point, const std::vector<SeamSegment>& seam) {
    using namespace headfit;
    Vec result{};
    float best = std::numeric_limits<float>::infinity();
    for (const auto& edge : seam) {
        const Vec direction = edge.b - edge.a;
        const float t = std::clamp(Dot(point - edge.a, direction) / Dot(direction, direction), 0.f, 1.f);
        const Vec difference = (edge.a + direction * t) - point;
        const float distance = Dot(difference, difference);
        if (distance < best) {
            best = distance;
            result = edge.moveA * (1 - t) + edge.moveB * t;
        }
    }
    return result;
}

inline std::vector<std::uint32_t> BoundaryVertices(const SkinLod& mesh) {
    const auto edges = shoulderfit::Boundary(mesh.triangles);
    std::vector<std::uint32_t> vertices;
    vertices.reserve(edges.size() * 2);
    for (auto edge : edges) {
        vertices.push_back(edge[0]);
        vertices.push_back(edge[1]);
    }
    std::sort(vertices.begin(), vertices.end());
    vertices.erase(std::unique(vertices.begin(), vertices.end()), vertices.end());
    return vertices;
}

inline bool InvalidTriangle(Vec original, Vec edited) {
    using namespace headfit;
    const float originalArea = Length(original), editedArea = Length(edited);
    return !std::isfinite(editedArea) || (originalArea > 1e-5f &&
        (!(Dot(original, edited) > 0) || editedArea < originalArea * .1f));
}

enum class CheckPose : std::uint32_t { None, Neutral, Blink, Jaw, Smile, DentitionNeutral, DentitionJaw, SalivaNeutral,
    HalfBlink, LookUp, LookDown };

inline const char* PoseName(CheckPose pose) {
    switch (pose) {
        case CheckPose::Neutral: return "neutral pose";
        case CheckPose::Blink: return "blink";
        case CheckPose::Jaw: return "jaw opening";
        case CheckPose::Smile: return "smile";
        case CheckPose::DentitionNeutral: return "neutral dentition";
        case CheckPose::DentitionJaw: return "jaw opening (dentition)";
        case CheckPose::SalivaNeutral: return "neutral saliva";
        case CheckPose::HalfBlink: return "half blink";
        case CheckPose::LookUp: return "upward gaze";
        case CheckPose::LookDown: return "downward gaze";
        default: return "unknown pose";
    }
}

struct TriangleIssue {
    CheckPose pose{};
    std::uint32_t lod{}, triangle{}, flipped{};
    float areaRatio{};
    Vec anchorMetres{};
};
static_assert(sizeof(TriangleIssue) == 32);

struct InvalidTriangleError : std::runtime_error {
    InvalidTriangleError(std::string message, TriangleIssue detail) : std::runtime_error(message), issue(detail) {}
    TriangleIssue issue;
};

inline void ValidateTriangles(const std::vector<Vec>& before, const std::vector<Vec>& after,
    const std::vector<Triangle>& triangles, Progress progress, std::uint16_t lod, CheckPose pose,
    const std::vector<Vec>* neutral = nullptr) {
    using namespace headfit;
    for (std::size_t index = 0; index < triangles.size(); ++index) {
        if ((index & 2047) == 0)
            Check(progress);
        const auto& [a, b, c] = triangles[index];
        const auto original = Cross(before[b] - before[a], before[c] - before[a]);
        const auto edited = Cross(after[b] - after[a], after[c] - after[a]);
        if (InvalidTriangle(original, edited)) {
            const auto& landmarks = neutral ? *neutral : after;
            const float originalArea = Length(original);
            const float ratio = originalArea > 0 ? Length(edited) / originalArea : 0;
            std::string message = "Sculpt stroke would reverse or collapse a skin triangle in ";
            message += PoseName(pose);
            message += " at LOD " + std::to_string(lod) + ", triangle " + std::to_string(index) +
                " (vertices " + std::to_string(a) + ", " + std::to_string(b) + ", " + std::to_string(c) + ")";
            if (originalArea > 0)
                message += ", area ratio " + std::to_string(ratio);
            throw InvalidTriangleError(std::move(message), {pose, lod, static_cast<std::uint32_t>(index),
                Dot(original, edited) < 0 ? 1u : 0u, ratio, (landmarks[a] + landmarks[b] + landmarks[c]) * (.01f / 3)});
        }
    }
}

inline void ValidateOffsets(const SkinLod& mesh, const std::vector<Vec>& movement,
    Progress progress, std::uint16_t lod) {
    auto positions = mesh.positions;
    for (std::size_t vertex = 0; vertex < positions.size(); ++vertex)
        positions[vertex] += movement[vertex];
    ValidateTriangles(mesh.positions, positions, mesh.triangles, progress, lod, CheckPose::Neutral);
}

inline std::vector<bool> UpdatedNormals(const SkinLod& mesh, const std::vector<Vec>& movement) {
    std::vector<bool> normals(mesh.positions.size());
    for (const auto& triangle : mesh.triangles) {
        if (std::none_of(triangle.begin(), triangle.end(), [&](auto index) {
                return headfit::Dot(movement[index], movement[index]) > 0;
            }))
            continue;
        for (auto index : triangle)
            normals[index] = true;
    }
    return normals;
}

using SkinAxes = std::array<Vec, 3>;

struct PosedSurface {
    std::vector<Vec> positions;
    std::vector<SkinAxes> axes;
    std::vector<Vec> bindOffsets;
};

struct DeformedFrame {
    Vec dualA{}, dualB{}, normal{}, edgeA{}, edgeB{}, deformedNormal{};
    float area = 0;

    Vec TransformDelta(Vec delta) const {
        using namespace headfit;
        if (area == 0)
            return delta;
        const Vec mapped = edgeA * Dot(dualA, delta) + edgeB * Dot(dualB, delta) +
            deformedNormal * Dot(normal, delta);
        return delta + Limit(mapped - delta, Length(delta));
    }
};

inline std::vector<DeformedFrame> BuildDeformedFrames(const SkinLod& skin, const std::vector<Vec>& offsets, Progress progress) {
    using namespace headfit;
    std::vector<DeformedFrame> frames(skin.positions.size());
    for (std::size_t i = 0; i < skin.triangles.size(); ++i) {
        if ((i & 2047) == 0)
            Check(progress);
        const auto& [a, b, c] = skin.triangles[i];
        if (offsets[a].x == offsets[b].x && offsets[a].y == offsets[b].y && offsets[a].z == offsets[b].z &&
            offsets[a].x == offsets[c].x && offsets[a].y == offsets[c].y && offsets[a].z == offsets[c].z)
            continue;
        const Vec edgeA = skin.positions[b] - skin.positions[a], edgeB = skin.positions[c] - skin.positions[a];
        const Vec normal = Cross(edgeA, edgeB);
        const float area = Length(normal);
        const Vec movedA = edgeA + offsets[b] - offsets[a], movedB = edgeB + offsets[c] - offsets[a];
        const Vec movedNormal = Cross(movedA, movedB);
        const float movedArea = Length(movedNormal);
        if (area <= 1e-5f || movedArea <= 1e-5f)
            continue;
        const Vec unit = normal / area;
        const DeformedFrame frame{Cross(edgeB, unit) / area, Cross(unit, edgeA) / area, unit,
            movedA, movedB, movedNormal / movedArea, area};
        for (std::uint32_t vertex : skin.triangles[i])
            if (area > frames[vertex].area)
                frames[vertex] = frame;
    }
    return frames;
}

struct AreaFit {
    float correctionCm = .3f;
    float targetRatio = .2f;
};

inline void FitTransferredOffsets(const SkinLod& mesh, std::vector<Vec>& movement,
    const std::vector<PosedSurface>& poses, Progress progress, AreaFit fitOptions = {}) {
    using namespace headfit;
    std::vector<Vec> sampled;
    std::vector<float> limits;
    auto fit = [&](const std::vector<Vec>& positions, const PosedSurface* pose) {
        bool adjusted = false;
        auto position = [&](std::uint32_t vertex) {
            const Vec offset = movement[vertex];
            if (!pose)
                return positions[vertex] + offset;
            const auto& [x, y, z] = pose->axes[vertex];
            const auto bindOffset = pose->bindOffsets.empty() ? Vec{} : pose->bindOffsets[vertex];
            return positions[vertex] + bindOffset + x * offset.x + y * offset.y + z * offset.z;
        };
        for (std::size_t i = 0; i < mesh.triangles.size(); ++i) {
            if ((i & 2047) == 0)
                Check(progress);
            const auto& triangle = mesh.triangles[i];
            const auto& [a, b, c] = triangle;
            const Vec restB = positions[b] - positions[a], restC = positions[c] - positions[a];
            const Vec original = Cross(restB, restC);
            const Vec point = position(a);
            const Vec edgeB = position(b) - point, edgeC = position(c) - point;
            const Vec edited = Cross(edgeB, edgeC);
            if (!InvalidTriangle(original, edited))
                continue;
            const float area = Length(original);
            if (area <= 1e-5f || !std::isfinite(Length(edited)))
                continue;
            const Vec normal = original / area;
            // Project the signed area constraint along its gradient. This moves neighboring
            // vertices together and preserves local translation for an unpinned face.
            const Vec gradientB = Cross(edgeC, normal), gradientC = Cross(normal, edgeB);
            std::array<Vec, 3> gradient{Vec{} - gradientB - gradientC, gradientB, gradientC};
            float mobility = 0;
            for (int corner = 0; corner < 3; ++corner) {
                const auto vertex = triangle[corner];
                if (mesh.pinned[vertex])
                    gradient[corner] = {};
                else if (pose) {
                    // The file stores neutral offsets. Pull the posed gradient back through skinning.
                    const auto& [x, y, z] = pose->axes[vertex];
                    const Vec g = gradient[corner];
                    gradient[corner] = {Dot(g, x), Dot(g, y), Dot(g, z)};
                }
                mobility += Dot(gradient[corner], gradient[corner]);
            }
            if (!(mobility > 1e-10f))
                continue;
            if (sampled.empty()) {
                sampled = movement;
                limits.resize(movement.size());
                // Keep the fit close to its sampled surface. Large discrepancies still
                // reach the normal validation error instead of being reshaped silently.
                for (const auto& face : mesh.triangles)
                    for (int corner = 0; corner < 3; ++corner) {
                        const auto first = face[corner], second = face[(corner + 1) % 3];
                        const float limit = std::min(fitOptions.correctionCm, .5f * Length(mesh.positions[first] - mesh.positions[second]));
                        limits[first] = std::max(limits[first], limit);
                        limits[second] = std::max(limits[second], limit);
                    }
            }
            // Leave positive projected area after float rounding and later face corrections.
            const float step = (area * fitOptions.targetRatio - Dot(edited, normal)) / mobility;
            for (int corner = 0; corner < 3; ++corner) {
                const auto vertex = triangle[corner];
                if (mesh.pinned[vertex])
                    continue;
                const Vec previous = movement[vertex];
                movement[vertex] = sampled[vertex] +
                    Limit(previous - sampled[vertex] + gradient[corner] * step, limits[vertex]);
                adjusted |= Dot(movement[vertex] - previous, movement[vertex] - previous) > 0;
            }
        }
        return adjusted;
    };
    constexpr int maximumSweeps = 16;
    for (int sweep = 0; sweep < maximumSweeps; ++sweep) {
        bool adjusted = fit(mesh.positions, nullptr);
        for (const auto& pose : poses)
            adjusted |= fit(pose.positions, &pose);
        if (!adjusted)
            break;
    }
}

inline std::vector<Vec> TransferOffsets(const headfit::Surface& source, const std::vector<Vec>& movement,
    SkinLod& target, Progress progress, const std::vector<SeamSegment>& seam = {}) {
    using namespace headfit;
    const auto normals = VertexNormals(target.positions, target.triangles);
    const auto boundary = BoundaryVertices(target);
    target.pinned.resize(target.positions.size());
    for (const auto index : boundary)
        target.pinned[index] = true;
    constexpr float collarFadeCm = 2;
    const auto distances = shoulderfit::DistancesFromVertices(target, target.pinned, progress, collarFadeCm);
    std::vector<Vec> result(target.positions.size());
    for (std::size_t vertex = 0; vertex < result.size(); ++vertex) {
        if ((vertex & 1023) == 0)
            Check(progress);
        if (target.pinned[vertex]) {
            result[vertex] = SampleSeam(target.positions[vertex], seam);
            continue;
        }
        float blend = bodyparams::Smooth(std::min(1.f, distances[vertex] / collarFadeCm));
        if (blend < 1 && !seam.empty())
            result[vertex] = SampleSeam(target.positions[vertex], seam) * (1 - blend);
        // Compare the normal as well as distance so opposing lips or limbs do not exchange offsets.
        const auto hit = source.Closest(target.positions[vertex], normals[vertex], 5.f, .35f);
        if (!hit.found)
            continue;
        const auto& w = hit.weights;
        const auto& ids = hit.ids;
        result[vertex] += (movement[ids[0]] * w.x + movement[ids[1]] * w.y + movement[ids[2]] * w.z) * blend;
    }
    return result;
}
}
