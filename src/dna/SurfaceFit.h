#pragma once

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <limits>
#include <numeric>
#include <optional>
#include <stdexcept>
#include <unordered_map>
#include <utility>
#include <vector>

namespace headfit {

using Progress = int (__cdecl *)(int);

inline void Check(Progress progress, int stage = -1) {
    if (progress && progress(stage))
        throw std::runtime_error("Head fitting cancelled");
}

struct Vec {
    float x = 0, y = 0, z = 0;

    Vec operator+(Vec b) const { return {x + b.x, y + b.y, z + b.z}; }
    Vec operator-(Vec b) const { return {x - b.x, y - b.y, z - b.z}; }
    Vec operator*(float scale) const { return {x * scale, y * scale, z * scale}; }
    Vec operator/(float scale) const { return *this * (1 / scale); }
    Vec& operator+=(Vec b) { return *this = *this + b; }
    float Axis(int i) const { return i == 0 ? x : i == 1 ? y : z; }
};

inline float Dot(Vec a, Vec b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
inline Vec Cross(Vec a, Vec b) {
    return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x};
}
inline float Length(Vec v) { return std::sqrt(Dot(v, v)); }
inline Vec Unit(Vec v) {
    float length = Length(v);
    return length > 1e-12f ? v / length : Vec{};
}
inline Vec Limit(Vec v, float maximum) {
    float length = Length(v);
    return length > maximum ? v * (maximum / length) : v;
}
inline Vec Yaw(Vec v, int quarter) {
    switch (quarter & 3) {
    case 1: return {v.z, v.y, -v.x};
    case 2: return {-v.x, v.y, -v.z};
    case 3: return {-v.z, v.y, v.x};
    default: return v;
    }
}

using Triangle = std::array<std::uint32_t, 3>;

struct Bounds {
    Vec min{INFINITY, INFINITY, INFINITY}, max{-INFINITY, -INFINITY, -INFINITY};

    void Add(Vec p) {
        min = {std::min(min.x, p.x), std::min(min.y, p.y), std::min(min.z, p.z)};
        max = {std::max(max.x, p.x), std::max(max.y, p.y), std::max(max.z, p.z)};
    }
    void Add(const Bounds& b) { Add(b.min); Add(b.max); }
    Vec Center() const { return (min + max) * 0.5f; }
    float DistanceSquared(Vec p) const {
        Vec d{std::max({min.x - p.x, p.x - max.x, 0.0f}),
              std::max({min.y - p.y, p.y - max.y, 0.0f}),
              std::max({min.z - p.z, p.z - max.z, 0.0f})};
        return Dot(d, d);
    }
};

struct Hit {
    Triangle ids{};
    Vec point, weights;
    float distanceSquared;
    bool found = false;
};

inline Vec ClosestWeights(Vec p, Vec a, Vec b, Vec c) {
    Vec ab = b - a, ac = c - a, ap = p - a;
    float ab2 = Dot(ab, ab), ac2 = Dot(ac, ac), between = Dot(ab, ac);
    float denominator = Dot(Cross(ab, ac), Cross(ab, ac));
    float v = (ac2 * Dot(ap, ab) - between * Dot(ap, ac)) / denominator;
    float w = (ab2 * Dot(ap, ac) - between * Dot(ap, ab)) / denominator;
    if (v >= 0 && w >= 0 && v + w <= 1)
        return {1 - v - w, v, w};
    Vec best;
    float distance = INFINITY;
    auto edge = [&](Vec start, Vec vector, Vec first, Vec last) {
        float t = std::clamp(Dot(p - start, vector) / Dot(vector, vector), 0.0f, 1.0f);
        Vec delta = p - (start + vector * t);
        float d = Dot(delta, delta);
        if (d < distance) {
            best = first * (1 - t) + last * t;
            distance = d;
        }
    };
    edge(a, ab, {1,0,0}, {0,1,0});
    edge(a, ac, {1,0,0}, {0,0,1});
    edge(b, c - b, {0,1,0}, {0,0,1});
    return best;
}

class Surface {
public:
    Surface(const std::vector<Vec>& points, const std::vector<Triangle>& triangles, Progress progress)
        : points_(points), progress_(progress) {
        faces_.reserve(triangles.size());
        for (std::size_t i = 0; i < triangles.size(); ++i) {
            if ((i & 4095) == 0)
                Check(progress);
            const auto ids = triangles[i];
            Vec a = points[ids[0]], b = points[ids[1]], c = points[ids[2]];
            Vec normal = Unit(Cross(b - a, c - a));
            if (Dot(normal, normal) == 0)
                continue;
            Face face{ids, {}, (a + b + c) / 3, normal};
            face.bounds.Add(a); face.bounds.Add(b); face.bounds.Add(c);
            faces_.push_back(face);
        }
        if (faces_.empty())
            throw std::runtime_error("Head surface has no usable triangles");
        nodes_.reserve(faces_.size() / 4 + 1);
        Build(0, static_cast<std::uint32_t>(faces_.size()));
    }

    Hit Closest(Vec query, Vec normal, float maximum, float minNormalDot) const {
        Hit hit{{}, {}, {}, maximum * maximum};
        Visit(0, query, normal, minNormalDot, hit);
        return hit;
    }

private:
    struct Face { Triangle ids; Bounds bounds; Vec center, normal; };
    struct Node { Bounds bounds; std::uint32_t first = 0, count = 0, left = 0, right = 0; };
    const std::vector<Vec>& points_;
    Progress progress_;
    std::vector<Face> faces_;
    std::vector<Node> nodes_;

    std::uint32_t Build(std::uint32_t first, std::uint32_t last) {
        if ((nodes_.size() & 255) == 0)
            Check(progress_);
        auto index = static_cast<std::uint32_t>(nodes_.size());
        Node node;
        Bounds centers;
        for (auto i = first; i < last; ++i) {
            node.bounds.Add(faces_[i].bounds);
            centers.Add(faces_[i].center);
        }
        nodes_.push_back(node);
        if (last - first <= 8) {
            node.first = first;
            node.count = last - first;
        } else {
            Vec span = centers.max - centers.min;
            int axis = span.x > span.y ? 0 : 1;
            if (span.z > span.Axis(axis))
                axis = 2;
            auto middle = first + (last - first) / 2;
            std::nth_element(faces_.begin() + first, faces_.begin() + middle, faces_.begin() + last,
                [axis](const Face& a, const Face& b) { return a.center.Axis(axis) < b.center.Axis(axis); });
            node.left = Build(first, middle);
            node.right = Build(middle, last);
        }
        nodes_[index] = node;
        return index;
    }

    void Visit(std::uint32_t index, Vec query, Vec normal, float minDot, Hit& hit) const {
        const auto& node = nodes_[index];
        if (node.bounds.DistanceSquared(query) >= hit.distanceSquared)
            return;
        if (node.count == 0) {
            auto first = node.left, second = node.right;
            if (nodes_[first].bounds.DistanceSquared(query) > nodes_[second].bounds.DistanceSquared(query))
                std::swap(first, second);
            Visit(first, query, normal, minDot, hit);
            Visit(second, query, normal, minDot, hit);
            return;
        }
        for (auto i = node.first; i < node.first + node.count; ++i) {
            const auto& f = faces_[i];
            if (Dot(normal, f.normal) < minDot || f.bounds.DistanceSquared(query) >= hit.distanceSquared)
                continue;
            Vec a = points_[f.ids[0]], b = points_[f.ids[1]], c = points_[f.ids[2]];
            Vec w = ClosestWeights(query, a, b, c);
            Vec p = a * w.x + b * w.y + c * w.z;
            float d = Dot(query - p, query - p);
            if (d < hit.distanceSquared)
                hit = {f.ids, p, w, d, true};
        }
    }
};

inline std::vector<Vec> VertexNormals(const std::vector<Vec>& points, const std::vector<Triangle>& triangles) {
    std::vector<Vec> normals(points.size());
    for (const auto& t : triangles) {
        Vec n = Cross(points[t[1]] - points[t[0]], points[t[2]] - points[t[0]]);
        for (auto v : t)
            normals[v] += n;
    }
    for (auto& n : normals)
        n = Unit(n);
    return normals;
}

struct Cell {
    int x, y, z;
    bool operator==(const Cell& other) const { return x == other.x && y == other.y && z == other.z; }
};

struct CellHash {
    std::size_t operator()(Cell c) const {
        return static_cast<std::uint32_t>(c.x) * 73856093ULL ^
            static_cast<std::uint32_t>(c.y) * 19349663ULL ^
            static_cast<std::uint32_t>(c.z) * 83492791ULL;
    }
};

inline std::vector<Triangle> MainSurface(const std::vector<Vec>& points, const std::uint32_t* indices,
    std::uint32_t count, Progress progress) {
    Bounds bounds;
    for (auto p : points)
        bounds.Add(p);
    float span = Length(bounds.max - bounds.min);
    if (!std::isfinite(span) || span < 1e-6f)
        throw std::runtime_error("GLB head has invalid dimensions");
    std::vector<std::uint32_t> parent(points.size()), rank(points.size());
    std::iota(parent.begin(), parent.end(), 0);
    auto root = [&](std::uint32_t i) {
        while (parent[i] != i) {
            parent[i] = parent[parent[i]];
            i = parent[i];
        }
        return i;
    };
    auto join = [&](std::uint32_t a, std::uint32_t b) {
        a = root(a); b = root(b);
        if (a == b)
            return;
        if (rank[a] < rank[b])
            std::swap(a, b);
        parent[b] = a;
        if (rank[a] == rank[b])
            ++rank[a];
    };
    std::unordered_map<Cell, std::uint32_t, CellHash> welded;
    welded.reserve(points.size());
    for (std::uint32_t i = 0; i < points.size(); ++i) {
        if ((i & 4095) == 0)
            Check(progress);
        Vec p = (points[i] - bounds.min) * (1e6f / span);
        Cell key{int(std::round(p.x)), int(std::round(p.y)), int(std::round(p.z))};
        auto [it, added] = welded.emplace(key, i);
        if (!added)
            join(i, it->second);
    }
    std::vector<Triangle> valid;
    valid.reserve(count / 3);
    for (std::uint32_t i = 0; i < count; i += 3) {
        if ((i & 4095) == 0)
            Check(progress);
        Triangle t{indices[i], indices[i + 1], indices[i + 2]};
        if (t[0] >= points.size() || t[1] >= points.size() || t[2] >= points.size())
            throw std::runtime_error("GLB triangle index is out of range");
        Vec n = Cross(points[t[1]] - points[t[0]], points[t[2]] - points[t[0]]);
        if (Length(n) <= span * span * 1e-12f)
            continue;
        join(t[0], t[1]); join(t[0], t[2]);
        valid.push_back(t);
    }
    std::vector<double> area(points.size());
    for (const auto& t : valid)
        area[root(t[0])] += Length(Cross(points[t[1]] - points[t[0]], points[t[2]] - points[t[0]]));
    auto main = static_cast<std::uint32_t>(std::max_element(area.begin(), area.end()) - area.begin());
    valid.erase(std::remove_if(valid.begin(), valid.end(), [&](const Triangle& t) {
        return root(t[0]) != main;
    }), valid.end());
    if (valid.size() < 300)
        throw std::runtime_error("GLB needs a connected head surface with at least 300 triangles");
    return valid;
}

struct Stats {
    std::uint32_t sourceTriangles;
    std::uint32_t yawDegrees;
    float coverage;
    float beforeRmsMm;
    float afterRmsMm;
    float deformationFactor;
};

struct RegionStats {
    std::uint32_t samples = 0;
    std::uint32_t matched = 0;
    float rmsMm = 0;
};

struct Review {
    Vec inputCenter, alignedCenter;
    float inputToCm;
    std::array<RegionStats, 3> regions;
};

struct AnchorPair { Vec before, target; };

class AnchorWarp {
public:
    static constexpr std::uint32_t MaxCount = 8;

    AnchorWarp(const AnchorPair* pairs, std::uint32_t count) : count_(count) {
        if (!pairs || !count || count > MaxCount)
            throw std::runtime_error("Select one to eight complete anchor pairs");
        std::array<std::array<float, MaxCount + 3>, MaxCount> system{};
        float largestMove = 0;
        for (std::uint32_t i = 0; i < count; ++i) {
            const auto& pair = pairs[i];
            if (!std::isfinite(Dot(pair.before, pair.before)) || !std::isfinite(Dot(pair.target, pair.target)))
                throw std::runtime_error("Anchor contains an invalid position");
            centers_[i] = pair.before;
            Vec move = pair.target - pair.before;
            largestMove = std::max(largestMove, Length(move));
            for (std::uint32_t j = 0; j < count; ++j) {
                float distance = Length(pair.before - pairs[j].before);
                if (i != j && distance < 0.15f)
                    throw std::runtime_error("Two anchors are too close; mark separate corners");
                system[i][j] = Kernel(distance);
            }
            for (int axis = 0; axis < 3; ++axis)
                system[i][count + axis] = move.Axis(axis);
        }
        if (largestMove > 1.5f || largestMove < 0.01f)
            throw std::runtime_error("Anchor offsets must include a move of at least 0.1 mm and stay within 15 mm");

        for (std::uint32_t i = 0; i < count; ++i) {
            auto pivot = i;
            for (std::uint32_t row = i + 1; row < count; ++row)
                if (std::abs(system[row][i]) > std::abs(system[pivot][i]))
                    pivot = row;
            std::swap(system[i], system[pivot]);
            float diagonal = system[i][i];
            if (std::abs(diagonal) < 0.001f)
                throw std::runtime_error("Anchor constraints are too close to resolve stably");
            for (auto& element : system[i])
                element /= diagonal;
            for (std::uint32_t row = 0; row < count; ++row) {
                if (row == i)
                    continue;
                float ratio = system[row][i];
                for (std::uint32_t col = i; col < count + 3; ++col)
                    system[row][col] -= ratio * system[i][col];
            }
        }
        for (std::uint32_t i = 0; i < count; ++i)
            weights_[i] = {system[i][count], system[i][count + 1], system[i][count + 2]};

        // The compact kernel has a maximum slope of 2.11/radius. Bound
        // its sum only for overlapping supports to keep the warp injective.
        float bound = 0;
        for (std::uint32_t i = 0; i < count; ++i) {
            float overlap = 0;
            for (std::uint32_t j = 0; j < count; ++j)
                if (Length(centers_[i] - centers_[j]) < 2 * Radius)
                    overlap += Length(weights_[j]);
            bound = std::max(bound, overlap * 2.11f / Radius);
        }
        if (bound > 0.7f)
            Scale(0.7f / bound);
    }

    Vec At(Vec point) const {
        Vec result;
        for (std::uint32_t i = 0; i < count_; ++i) {
            Vec offset = point - centers_[i];
            float squared = Dot(offset, offset);
            if (squared < Radius * Radius)
                result += weights_[i] * Kernel(std::sqrt(squared));
        }
        return result;
    }

    void Scale(float value) {
        factor *= value;
        for (auto& weight : weights_)
            weight = weight * value;
    }

    float factor = 1;

private:
    static constexpr float Radius = 3.0f;
    static float Kernel(float distance) {
        float t = std::min(distance / Radius, 1.0f);
        float u = 1 - t;
        return u * u * u * u * (1 + 4 * t);
    }
    std::array<Vec, MaxCount> centers_, weights_;
    std::uint32_t count_;
};

inline bool PreservesTriangle(const std::vector<Vec>& source, const std::vector<Vec>& fitted, const Triangle& t) {
    Vec original = Cross(source[t[1]] - source[t[0]], source[t[2]] - source[t[0]]);
    Vec moved = Cross(fitted[t[1]] - fitted[t[0]], fitted[t[2]] - fitted[t[0]]);
    float area = Length(original), newArea = Length(moved);
    return area <= 1e-5f || (Dot(original, moved) > 0 && newArea >= area * 0.15f && newArea <= area * 4);
}

inline bool PreservesTriangles(const std::vector<Vec>& source, const std::vector<Triangle>& triangles,
    const std::vector<Vec>& fitted) {
    return std::all_of(triangles.begin(), triangles.end(), [&](const Triangle& t) {
        return PreservesTriangle(source, fitted, t);
    });
}

template<class Movement>
bool PreservesTriangles(const std::vector<Vec>& source, const std::vector<Triangle>& triangles,
    const Movement& movement, std::vector<Vec>& fitted, Progress progress) {
    for (std::size_t i = 0; i < source.size(); ++i) {
        if ((i & 1023) == 0)
            Check(progress);
        fitted[i] = source[i] + movement.At(source[i]);
    }
    return PreservesTriangles(source, triangles, fitted);
}

class Warp {
public:
    explicit Warp(const Bounds& bounds) {
        auto extent = bounds.max - bounds.min;
        spacing_ = std::max({extent.y / 16, extent.x / 24, extent.z / 24});
        float pad = 3 * spacing_;
        origin_ = bounds.min - Vec{pad, pad, pad};
        for (int axis = 0; axis < 3; ++axis)
            size_[axis] = static_cast<int>(std::ceil(extent.Axis(axis) / spacing_)) + 7;
        nodes_.resize(static_cast<std::size_t>(size_[0]) * size_[1] * size_[2]);
    }

    Warp(float spacing, Vec origin, std::array<int, 3> dimensions, std::vector<Vec> values) :
        spacing_(spacing), origin_(origin), size_(dimensions), nodes_(std::move(values)) {}

    float Spacing() const { return spacing_; }
    Vec Origin() const { return origin_; }
    const std::array<int, 3>& Dimensions() const { return size_; }
    const std::vector<Vec>& Nodes() const { return nodes_; }

    Vec At(Vec position) const {
        Vec result;
        ForCell(position, [&](std::size_t i, float weight) { result += nodes_[i] * weight; });
        return result;
    }

    struct Evidence {
        std::vector<Vec> sums;
        std::vector<float> weights;
    };

    Evidence BeginStep() const {
        return {std::vector<Vec>(nodes_.size()), std::vector<float>(nodes_.size())};
    }

    void Add(Evidence& data, Vec position, Vec correction, float confidence) const {
        ForCell(position, [&](std::size_t i, float weight) {
            float weighted = weight * confidence;
            data.sums[i] += correction * weighted;
            data.weights[i] += weighted;
        });
    }

    float Apply(const Evidence& data, Progress progress) {
        std::vector<Vec> current(nodes_.size()), next(nodes_.size());
        constexpr float diffusion = 0.85f;
        for (int pass = 0; pass < 12; ++pass) {
            Check(progress);
            for (int z = 1; z + 1 < size_[2]; ++z)
                for (int y = 1; y + 1 < size_[1]; ++y)
                    for (int x = 1; x + 1 < size_[0]; ++x) {
                        auto i = Index(x, y, z);
                        auto adjacent = current[Index(x - 1, y, z)] + current[Index(x + 1, y, z)] +
                            current[Index(x, y - 1, z)] + current[Index(x, y + 1, z)] +
                            current[Index(x, y, z - 1)] + current[Index(x, y, z + 1)];
                        next[i] = (data.sums[i] + adjacent * diffusion) / (data.weights[i] + 6 * diffusion);
                    }
            current.swap(next);
        }
        for (std::size_t i = 0; i < nodes_.size(); ++i)
            nodes_[i] += current[i] * 0.9f;
        // A trilinear derivative is a convex blend of lattice edge differences.
        // Keep the norm of the displacement derivative below one, including
        // between separate surfaces such as the upper/lower lip and eyeball.
        const float bound = DerivativeBound();
        const float scale = bound > 0.58f ? 0.58f / bound : 1;
        Scale(scale);
        return scale;
    }

    float DerivativeBound() const {
        Vec largest;
        for (int z = 0; z < size_[2]; ++z)
            for (int y = 0; y < size_[1]; ++y)
                for (int x = 0; x < size_[0]; ++x) {
                    auto value = nodes_[Index(x, y, z)];
                    if (x + 1 < size_[0]) largest.x = std::max(largest.x, Length(nodes_[Index(x + 1, y, z)] - value));
                    if (y + 1 < size_[1]) largest.y = std::max(largest.y, Length(nodes_[Index(x, y + 1, z)] - value));
                    if (z + 1 < size_[2]) largest.z = std::max(largest.z, Length(nodes_[Index(x, y, z + 1)] - value));
                }
        return Length(largest) / spacing_;
    }

    // Keep the authored neck boundary and a lattice cell around it on the full
    // solution, then fade into the earlier solution over the next 3.5 cm.
    Warp WithCoarseFitAboveCollar(const Warp& coarse, float collar) const {
        Warp result = *this;
        for (int z = 0; z < size_[2]; ++z)
            for (int y = 0; y < size_[1]; ++y)
                for (int x = 0; x < size_[0]; ++x) {
                    const auto index = Index(x, y, z);
                    const float t = std::clamp((origin_.y + y * spacing_ - collar - spacing_) / 3.5f, 0.0f, 1.0f);
                    result.nodes_[index] += (coarse.nodes_[index] - nodes_[index]) * (t * t * (3 - 2 * t));
                }
        return result;
    }

    void Scale(float scale) {
        for (auto& value : nodes_)
            value = value * scale;
    }

private:
    float spacing_;
    Vec origin_;
    std::array<int, 3> size_{};
    std::vector<Vec> nodes_;

    std::size_t Index(int x, int y, int z) const {
        return (static_cast<std::size_t>(z) * size_[1] + y) * size_[0] + x;
    }

    template<class Action>
    void ForCell(Vec position, Action action) const {
        auto p = (position - origin_) / spacing_;
        if (!(p.x >= 0 && p.y >= 0 && p.z >= 0 &&
            p.x < size_[0] - 1 && p.y < size_[1] - 1 && p.z < size_[2] - 1))
            return;
        int x = static_cast<int>(p.x), y = static_cast<int>(p.y), z = static_cast<int>(p.z);
        float wx[] = {1 - (p.x - x), p.x - x};
        float wy[] = {1 - (p.y - y), p.y - y};
        float wz[] = {1 - (p.z - z), p.z - z};
        for (int dz = 0; dz <= 1; ++dz)
            for (int dy = 0; dy <= 1; ++dy)
                for (int dx = 0; dx <= 1; ++dx)
                    action(Index(x + dx, y + dy, z + dz), wx[dx] * wy[dy] * wz[dz]);
    }
};

struct Result { Warp movement; Stats stats; Review review; };

inline Result Fit(const std::vector<Vec>& source, const std::vector<Triangle>& sourceTriangles,
    std::vector<Vec> target, const std::vector<Triangle>& targetTriangles,
    const std::vector<float>& flexibility, const std::vector<std::uint8_t>& regions, Progress progress,
    std::optional<Warp>* coarseFit = nullptr, float collar = 0) {
    Bounds sb, tb;
    for (auto p : source) sb.Add(p);
    for (const auto& t : targetTriangles) for (auto v : t) tb.Add(target[v]);
    Vec ss = sb.max - sb.min, ts = tb.max - tb.min;
    if (!std::isfinite(Length(ss)) || ss.y < 1 || ts.y <= 0 || ts.x < 0.26f * ts.y || ts.z < 0.26f * ts.y ||
        std::max(ts.x, ts.z) > 1.65f * ts.y)
        throw std::runtime_error("Head fit expects an upright neutral head including the crown and chin");
    auto targetCenter = tb.Center();
    float scale = ss.y / ts.y;
    for (auto& p : target)
        p = (p - targetCenter) * scale;

    Check(progress, 36);
    Surface surface(target, targetTriangles, progress);
    auto normals = VertexNormals(source, sourceTriangles);
    auto center = sb.Center();
    float search = ss.y * 0.16f;
    auto find = [&](Vec p, Vec n, int yaw, Vec offset, float distance, float minDot) {
        auto hit = surface.Closest(Yaw(p - center - offset, 4 - yaw),
            Yaw(n, 4 - yaw), distance, minDot);
        if (hit.found)
            hit.point = center + offset + Yaw(hit.point, yaw);
        return hit;
    };
    int bestYaw = 0;
    Vec offset;
    double bestScore = INFINITY;
    for (int yaw = 0; yaw < 4; ++yaw) {
        Vec candidate;
        for (int step = 0; step < 4; ++step) {
            Check(progress);
            Vec correction;
            float total = 0;
            double score = 0;
            for (std::size_t i = 0; i < source.size(); i += 17) {
                Vec p = source[i];
                Vec n = normals[i];
                auto hit = find(p, n, yaw, candidate, search, 0.18f);
                float weight = p.z > center.z && n.z > 0.15f ? 2.0f : 1.0f;
                score += hit.distanceSquared * weight;
                if (hit.found) {
                    correction += (p - hit.point) * weight;
                    total += weight;
                }
            }
            if (step == 3) {
                if (score < bestScore) {
                    bestScore = score;
                    bestYaw = yaw;
                    offset = candidate;
                }
            } else if (total > 0) {
                candidate = Limit(candidate + correction / total, ss.y * 0.10f);
            }
        }
    }
    Check(progress, 52);
    std::vector<float> areas(source.size());
    for (const auto& t : sourceTriangles) {
        float area = Length(Cross(source[t[1]] - source[t[0]], source[t[2]] - source[t[0]]));
        for (auto vertex : t)
            areas[vertex] += area;
    }
    float averageArea = std::accumulate(areas.begin(), areas.end(), 0.0f) / source.size();
    if (!std::isfinite(averageArea) || averageArea <= 0)
        throw std::runtime_error("Template head has no usable surface area");

    Warp field(sb), best(sb);
    double before = 0, bestLoss = INFINITY;
    int bestStep = 0;
    std::vector<std::pair<Warp, double>> earlyFits;
    std::uint32_t covered = 0;
    float factor = 1, bestFactor = 1;
    constexpr int steps = 7;
    for (int step = 0; step <= steps; ++step) {
        Check(progress, 54 + step * 2);
        auto evidence = field.BeginStep();
        double loss = 0;
        for (std::size_t i = 0; i < source.size(); ++i) {
            if ((i & 511) == 0)
                Check(progress);
            Vec moved = source[i] + field.At(source[i]);
            auto hit = find(moved, normals[i], bestYaw, offset, search, 0.24f);
            loss += hit.distanceSquared;
            if (step == 0)
                covered += hit.found ? 1u : 0u;
            if (hit.found && step < steps) {
                float confidence = std::clamp(areas[i] / averageArea, 0.08f, 4.0f) * flexibility[i];
                float distance = std::sqrt(hit.distanceSquared);
                confidence *= std::min(1.0f, 1.4f / std::max(distance, 0.001f));
                field.Add(evidence, source[i], Limit(hit.point - moved, 1.6f), confidence);
            }
        }
        if (step == 0) {
            before = loss;
            if (covered < source.size() * 0.82)
                throw std::runtime_error("GLB surface does not cover the template head; check head crop and orientation");
        }
        if (coarseFit && step >= 1 && step <= 3)
            earlyFits.emplace_back(field, loss);
        if (loss < bestLoss) {
            bestStep = step;
            best = field;
            bestLoss = loss;
            bestFactor = factor;
        }
        if (step < steps)
            factor = field.Apply(evidence, progress);
    }

    // The smooth volume preserves close layers; also check the triangulated
    // approximation for skinny faces before using it in the rig.
    std::vector<Vec> fitted(source.size());
    for (int attempt = 0;; ++attempt) {
        Check(progress);
        if (PreservesTriangles(source, sourceTriangles, best, fitted, progress))
            break;
        if (attempt == 7)
            throw std::runtime_error("Head fit would collapse a template polygon");
        best.Scale(0.85f);
        bestFactor *= 0.85f;
    }

    double after = 0;
    Review review{targetCenter, center + offset, scale, {}};
    std::array<double, 3> regionLoss{};
    for (std::size_t i = 0; i < source.size(); ++i) {
        if ((i & 511) == 0)
            Check(progress);
        auto hit = find(fitted[i], normals[i], bestYaw, offset, search, 0.24f);
        after += hit.distanceSquared;
        for (std::size_t region = 0; region < review.regions.size(); ++region) {
            if (!(regions[i] & (1u << region)))
                continue;
            ++review.regions[region].samples;
            if (hit.found) {
                ++review.regions[region].matched;
                regionLoss[region] += hit.distanceSquared;
            }
        }
    }
    for (std::size_t region = 0; region < review.regions.size(); ++region)
        if (auto count = review.regions[region].matched)
            review.regions[region].rmsMm = static_cast<float>(std::sqrt(regionLoss[region] / count) * 10);
    if (before / source.size() > 0.01 && after > before * 0.98)
        throw std::runtime_error("A stable fit could not improve this head surface");
    if (coarseFit) {
        const Warp* coarse = nullptr;
        double coarseLoss = INFINITY;
        for (std::size_t i = 0; i < earlyFits.size() && i + 1 < static_cast<std::size_t>(bestStep); ++i) {
            const auto& candidate = earlyFits[i];
            if (candidate.second < coarseLoss) {
                coarse = &candidate.first;
                coarseLoss = candidate.second;
            }
        }
        if (coarse) {
            auto endpoint = best.WithCoarseFitAboveCollar(*coarse, collar);
            double endpointLoss = 0;
            for (std::size_t i = 0; i < source.size(); ++i) {
                if ((i & 511) == 0)
                    Check(progress);
                const auto point = source[i] + endpoint.At(source[i]);
                endpointLoss += find(point, normals[i], bestYaw, offset, search, 0.24f).distanceSquared;
            }
            const double improvement = (std::sqrt(endpointLoss / source.size()) - std::sqrt(after / source.size())) * 10;
            if (endpointLoss < before && improvement >= 0.001)
                *coarseFit = std::move(endpoint);
        }
    }
    return {std::move(best), {static_cast<std::uint32_t>(targetTriangles.size()),
        static_cast<std::uint32_t>(bestYaw * 90), covered / static_cast<float>(source.size()),
        static_cast<float>(std::sqrt(before / source.size()) * 10),
        static_cast<float>(std::sqrt(after / source.size()) * 10), bestFactor}, review};
}

} // namespace headfit
