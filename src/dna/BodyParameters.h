#pragma once

#include "SurfaceFit.h"

#include <iterator>
#include <map>
#include <optional>

namespace bodyparams {
using headfit::Dot;
using headfit::Length;
using headfit::Progress;
using headfit::Triangle;
using headfit::Unit;
using headfit::Vec;

struct Measurements {
    float height, shoulderWidth, waist, highHip, hip, upperArm, lowerArm, inseam;
};

static_assert(sizeof(Measurements) == 8 * sizeof(float));

// The frame is expressed in canonical centimeters. The edit amount is a radial scale delta.
struct ChestFrame {
    float centerX, centerZ, waistY, chestY, shoulderY, waistHalfWidth, chestHalfWidth;
};

static_assert(sizeof(ChestFrame) == 7 * sizeof(float));

struct UnderbustFrame {
    float centerX, centerZ, planeY, innerX, outerX, innerZ, outerZ, chestY, waistY;
    Vec protectedPoint;
};
static_assert(sizeof(UnderbustFrame) == 12 * sizeof(float));

struct BustSpanFrame { Vec negativeX, positiveX; };
static_assert(sizeof(BustSpanFrame) == 6 * sizeof(float));

struct FrontInterscyeFrame { Vec negativeX, positiveX; };
static_assert(sizeof(FrontInterscyeFrame) == 6 * sizeof(float));

struct ShoulderApexFrame { Vec first, second; };
static_assert(sizeof(ShoulderApexFrame) == 6 * sizeof(float));

struct LegFrame {
    struct Section { float leftX, leftZ, rightX, rightZ; };
    float lowerY, middleY, upperY, midX;
    Section lower, middle, upper;
};

static_assert(sizeof(LegFrame) == 16 * sizeof(float));
using ThighFrame = LegFrame;

struct ArmSurfaceBand {
    Vec normal, proximal, tape, distal;
    float fullRadius;
    Vec protectedProximal, protectedTape, protectedDistal;
};

struct ArmSurfaceFrame { ArmSurfaceBand left, right; };
static_assert(sizeof(ArmSurfaceFrame) == 44 * sizeof(float));
using ForearmFrame = ArmSurfaceFrame;
using BicepFrame = ArmSurfaceFrame;
using WristFrame = ArmSurfaceFrame;

struct ElbowSurfaceBand {
    static constexpr int MaximumLengthAnchors = 64;
    Vec normal, proximal, tape, distal, front;
    Vec bicepNormal, bicepEnd, forearmNormal, forearmStart, wristStart;
    float fullRadius;
    std::int32_t lengthAnchorCount;
    std::array<Vec, MaximumLengthAnchors> lengthAnchors;
};

struct ElbowFrame { ElbowSurfaceBand left, right; };
static_assert(sizeof(ElbowFrame) == 2 * (223 * sizeof(float) + sizeof(std::int32_t)));

struct KneeBand { Vec lower, tape, upper; };
struct KneeFrame {
    KneeBand left, right;
    float midX, calfUpperY, thighLowerY;
};
static_assert(sizeof(KneeFrame) == 21 * sizeof(float));

struct HandSurfaceBand {
    Vec center, axis, across, thickness;
    float minAcross, maxAcross, minThickness, maxThickness;
    Vec thumbBase, thumbJoint, thumbEnd, thumbTip;
    float volarSign;
};

struct HandFrame { HandSurfaceBand left, right; };
static_assert(sizeof(HandFrame) == 58 * sizeof(float));

struct Arm {
    Vec shoulder, elbow, wrist;
};

struct Section {
    float y, perimeter, halfWidth;
};

inline float Mix(float a, float b, float t) { return a + (b - a) * t; }

inline float Smooth(float t) {
    t = std::clamp(t, 0.0f, 1.0f);
    return t * t * (3.0f - 2.0f * t);
}

inline float Position(float value, float from, float to) {
    return std::clamp((value - from) / (to - from), 0.0f, 1.0f);
}

// Horizontal cuts of the triangulated neutral surface are actual circumferences.
// Weld segment endpoints across UV seams, then pick the largest closed torso loop.
inline Section MeasureSection(const std::vector<Vec>& positions, const std::vector<Triangle>& triangles,
    float y, float centerX, Progress progress) {
    struct Node { Vec p; std::vector<std::uint32_t> neighbors; };
    std::vector<Node> nodes;
    std::unordered_map<std::uint64_t, std::uint32_t> byPosition;
    auto index = [&](Vec p) {
        const auto x = static_cast<std::uint32_t>(std::lround(p.x * 1000));
        const auto z = static_cast<std::uint32_t>(std::lround(p.z * 1000));
        const auto key = (static_cast<std::uint64_t>(x) << 32) | z;
        auto [it, inserted] = byPosition.emplace(key, static_cast<std::uint32_t>(nodes.size()));
        if (inserted)
            nodes.push_back({p, {}});
        return it->second;
    };
    auto add = [&](std::uint32_t a, std::uint32_t b) {
        auto& edges = nodes[a].neighbors;
        if (std::find(edges.begin(), edges.end(), b) == edges.end())
            edges.push_back(b);
    };
    for (std::size_t i = 0; i < triangles.size(); ++i) {
        if ((i & 2047) == 0)
            headfit::Check(progress);
        const auto& t = triangles[i];
        std::array<Vec, 2> intersections;
        std::size_t count = 0;
        for (std::size_t edge = 0; edge < 3; ++edge) {
            Vec a = positions[t[edge]], b = positions[t[(edge + 1) % 3]];
            if (a.y > b.y)
                std::swap(a, b);
            if (a.y <= y && b.y > y)
                intersections[count++] = a + (b - a) * ((y - a.y) / (b.y - a.y));
        }
        if (count != 2)
            continue;
        const auto a = index(intersections[0]), b = index(intersections[1]);
        if (a != b) {
            add(a, b);
            add(b, a);
        }
    }

    Section section{y, 0, 0};
    std::vector<bool> visited(nodes.size());
    for (std::uint32_t first = 0; first < nodes.size(); ++first) {
        if (visited[first])
            continue;
        std::uint32_t current = first, previous = UINT32_MAX;
        float perimeter = 0, minX = INFINITY, maxX = -INFINITY;
        while (!visited[current] && nodes[current].neighbors.size() == 2) {
            visited[current] = true;
            const auto& node = nodes[current];
            const auto next = node.neighbors[0] == previous ? node.neighbors[1] : node.neighbors[0];
            perimeter += Length(nodes[next].p - node.p);
            minX = std::min(minX, node.p.x);
            maxX = std::max(maxX, node.p.x);
            previous = current;
            current = next;
        }
        if (current == first && perimeter > section.perimeter && minX < centerX && centerX < maxX)
            section = {y, perimeter, std::max(centerX - minX, maxX - centerX)};
    }
    if (!std::isfinite(section.perimeter) || section.perimeter <= 0)
        throw std::runtime_error("Unable to measure a closed torso contour in the body DNA");
    return section;
}

inline float MeasureCrotch(const std::vector<Vec>& positions, const std::vector<Triangle>& triangles,
    Vec center, float kneeY, Progress progress) {
    float crotch = INFINITY;
    for (std::size_t i = 0; i < triangles.size(); ++i) {
        if ((i & 2047) == 0)
            headfit::Check(progress);
        const auto& t = triangles[i];
        for (std::size_t edge = 0; edge < 3; ++edge) {
            Vec a = positions[t[edge]], b = positions[t[(edge + 1) % 3]];
            if (a.x > b.x)
                std::swap(a, b);
            if (a.x <= center.x && b.x > center.x) {
                Vec p = a + (b - a) * ((center.x - a.x) / (b.x - a.x));
                if (p.y > kneeY + 4 && p.y < center.y + 5)
                    crotch = std::min(crotch, p.y);
            }
        }
    }
    if (!std::isfinite(crotch))
        throw std::runtime_error("Unable to locate the crotch of the body DNA");
    return crotch;
}

class Collar {
public:
    Collar(const std::vector<Vec>& positions, const std::vector<Triangle>& triangles, Progress progress) {
        std::map<std::array<float, 3>, std::uint32_t> byPosition;
        std::vector<std::uint32_t> remap;
        remap.reserve(positions.size());
        for (std::uint32_t i = 0; i < positions.size(); ++i) {
            const auto p = positions[i];
            remap.push_back(byPosition.emplace(std::array<float, 3>{p.x, p.y, p.z}, i).first->second);
        }

        std::unordered_map<std::uint64_t, std::uint32_t> counts;
        for (std::size_t i = 0; i < triangles.size(); ++i) {
            if ((i & 2047) == 0)
                headfit::Check(progress);
            const auto& t = triangles[i];
            const auto a = remap[t[0]], b = remap[t[1]], c = remap[t[2]];
            if (a == b || b == c || a == c)
                continue;
            for (auto [first, second] : {std::pair{a, b}, std::pair{b, c}, std::pair{c, a}}) {
                const auto key = (static_cast<std::uint64_t>(std::min(first, second)) << 32) | std::max(first, second);
                ++counts[key];
            }
        }

        for (auto [key, count] : counts) {
            if (count != 1)
                continue;
            const auto a = positions[key >> 32], b = positions[static_cast<std::uint32_t>(key)];
            segments_.push_back({a, b});
            bottom = std::min({bottom, a.y, b.y});
            top = std::max({top, a.y, b.y});
        }
        if (segments_.size() < 8 || segments_.size() > 512)
            throw std::runtime_error("Body DNA requires a complete neckline boundary");
    }

    float Distance(Vec p) const {
        float minSquared = INFINITY;
        for (auto [a, b] : segments_) {
            const auto edge = b - a;
            const float t = Position(Dot(p - a, edge), 0, Dot(edge, edge));
            const auto offset = p - a - edge * t;
            minSquared = std::min(minSquared, Dot(offset, offset));
        }
        return std::sqrt(minSquared);
    }

    float bottom = INFINITY, top = -INFINITY;

private:
    std::vector<std::array<Vec, 2>> segments_;
};

struct Profile {
    Arm left, right;
    Vec center;
    float floor, crotch, kneeY, leftKneeY, rightKneeY, shoulderY, headTop;
    Section hip, highHip, waist;
    Collar collar;

    Profile(Arm leftArm, Arm rightArm, Vec pelvis, float leftKneeCm, float rightKneeCm, float headTopCm, float collarCm,
        const std::vector<Vec>& positions, const std::vector<Triangle>& triangles, Progress progress)
        : left(leftArm), right(rightArm), center(pelvis), kneeY((leftKneeCm + rightKneeCm) * .5f),
          leftKneeY(leftKneeCm), rightKneeY(rightKneeCm), headTop(headTopCm), collar(positions, triangles, progress) {
        if (left.shoulder.x > right.shoulder.x)
            std::swap(left, right);
        floor = INFINITY;
        for (Vec p : positions)
            floor = std::min(floor, p.y);
        crotch = MeasureCrotch(positions, triangles, center, kneeY, progress);
        shoulderY = (left.shoulder.y + right.shoulder.y) * .5f;
        if (!(floor < crotch && crotch < shoulderY &&
            std::abs(collar.bottom - collarCm) < 1 && collar.top < headTop && std::isfinite(headTop) &&
            collar.top > std::max(left.shoulder.y, right.shoulder.y) + 0.5f &&
            right.shoulder.x > left.shoulder.x))
            throw std::runtime_error("Body height, collar and shoulder landmarks are inconsistent");
        hip = MeasureSection(positions, triangles, Mix(crotch, shoulderY, .19f), center.x, progress);
        highHip = MeasureSection(positions, triangles, Mix(crotch, shoulderY, .31f), center.x, progress);
        waist = MeasureSection(positions, triangles, Mix(crotch, shoulderY, .44f), center.x, progress);
        for (const auto& arm : {left, right}) {
            if (!(Length(arm.elbow - arm.shoulder) > 0 && Length(arm.wrist - arm.elbow) > 0))
                throw std::runtime_error("Body DNA requires valid upper arm and forearm landmarks");
            if (Dot(Unit(arm.elbow - arm.shoulder), Unit(arm.wrist - arm.elbow)) < .25f)
                throw std::runtime_error("Body parameters require an extended neutral arm pose");
        }
    }

    Measurements Values() const {
        return {headTop - floor, right.shoulder.x - left.shoulder.x,
            waist.perimeter, highHip.perimeter, hip.perimeter,
            (Length(left.elbow - left.shoulder) + Length(right.elbow - right.shoulder)) * .5f,
            (Length(left.wrist - left.elbow) + Length(right.wrist - right.elbow)) * .5f, crotch - floor};
    }
};

class ChestWarp {
public:
    ChestWarp(const Profile& profile, const ChestFrame& frame, float scale)
        : frame_(frame), scale_(scale) {
        for (float value : {frame.centerX, frame.centerZ, frame.waistY, frame.chestY, frame.shoulderY,
            frame.waistHalfWidth, frame.chestHalfWidth, scale}) {
            if (!std::isfinite(value))
                throw std::runtime_error("Chest adjustment requires a finite contour frame and amount");
        }
        if (scale <= -1)
            throw std::runtime_error("Chest adjustment would collapse its radial section");
        lowerY_ = Mix(frame.waistY, frame.chestY, .14f);
        upperY_ = std::min(Mix(frame.chestY, frame.shoulderY, .78f), profile.collar.bottom - .75f);
        const float maximumHalfWidth = (profile.headTop - profile.floor) * .5f;
        if (!(profile.crotch < frame.waistY && frame.waistY < lowerY_ && lowerY_ < frame.chestY &&
            frame.chestY < upperY_ && upperY_ < frame.shoulderY && frame.shoulderY < profile.headTop &&
            frame.waistHalfWidth > 0 && frame.waistHalfWidth < maximumHalfWidth &&
            frame.chestHalfWidth > 0 && frame.chestHalfWidth < maximumHalfWidth &&
            std::abs(frame.centerX - profile.center.x) < frame.chestHalfWidth &&
            std::abs(frame.centerZ - profile.center.z) < frame.chestHalfWidth))
            throw std::runtime_error("The chest contour frame is outside the supported torso");
    }

    Vec At(Vec point) const {
        if (point.y <= lowerY_ || point.y >= upperY_)
            return {};
        const float vertical = Smooth(Position(point.y, lowerY_, frame_.chestY)) *
            (1 - Smooth(Position(point.y, frame_.chestY, upperY_)));
        const Vec radial{point.x - frame_.centerX, 0, point.z - frame_.centerZ};
        const float inner = Mix(frame_.waistHalfWidth, frame_.chestHalfWidth,
            Smooth(Position(point.y, frame_.waistY, frame_.chestY))) + .30f;
        const float trunk = 1 - Smooth(Position(std::abs(radial.x), inner, inner + 2.2f));
        return (radial * (vertical * trunk)) * scale_;
    }

private:
    ChestFrame frame_;
    float scale_, lowerY_, upperY_;
};

class UnderbustWarp {
public:
    UnderbustWarp(const Profile& profile, const UnderbustFrame& frame, float scale)
        : frame_(frame), scale_(scale), lowerY_(frame.planeY - 2.7f), upperY_(frame.planeY + 2.6f) {
        if (!std::isfinite(scale) || scale <= -1)
            throw std::runtime_error("Underbust adjustment would collapse its radial section");
        const float widthLimit = (profile.headTop - profile.floor) * .25f;
        if (!(profile.crotch < frame.waistY && lowerY_ - frame.waistY > 1.99f &&
            frame.chestY - upperY_ > 1.99f && frame.chestY < profile.collar.bottom &&
            frame.innerX > 2 && frame.outerX < widthLimit && frame.outerX - frame.innerX >= .649f &&
            frame.outerX - frame.innerX <= 1.501f && frame.innerZ > 2 && frame.outerZ < widthLimit &&
            std::abs(frame.outerZ - frame.innerZ - 1.5f) < .01f &&
            std::abs(frame.centerX - profile.center.x) < frame.innerX &&
            std::abs(frame.centerZ - profile.center.z) < frame.innerZ &&
            std::abs(frame.protectedPoint.x - frame.centerX) <= frame.innerX &&
            std::abs(frame.protectedPoint.z - frame.centerZ) <= frame.innerZ &&
            std::abs(frame.protectedPoint.y - frame.planeY) <= .35f))
            throw std::runtime_error("The underbust contour frame requires a local torso band and the shared neck-to-waist anchor");
    }

    Vec At(Vec point) const {
        if (point.y <= lowerY_ || point.y >= upperY_)
            return {};
        const Vec radial{point.x - frame_.centerX, 0, point.z - frame_.centerZ};
        const float lateral = 1 - Smooth(Position(std::abs(radial.x), frame_.innerX, frame_.outerX));
        const float depth = 1 - Smooth(Position(std::abs(radial.z), frame_.innerZ, frame_.outerZ));
        if (lateral == 0 || depth == 0)
            return {};
        const float axial = Smooth(Position(point.y, lowerY_, frame_.planeY - .35f)) *
            (1 - Smooth(Position(point.y, frame_.planeY + .35f, upperY_)));
        // The first underbust anchor also determines the neck-to-waist measurement.
        const float lengthGuard = Smooth(Position(Length(point - frame_.protectedPoint), .35f, 1.75f));
        return (radial * (lateral * depth * axial * lengthGuard)) * scale_;
    }

private:
    UnderbustFrame frame_;
    float scale_, lowerY_, upperY_;
};

class BustSpanWarp {
public:
    BustSpanWarp(const Profile& profile, const BustSpanFrame& frame, float offset)
        : frame_(frame), offset_(offset) {
        if (!std::isfinite(offset))
            throw std::runtime_error("Bust span adjustment requires a finite displacement");
        const Vec difference = frame.positiveX - frame.negativeX;
        const auto inTorso = [&](Vec point) {
            return profile.crotch < point.y - radius && point.y + radius < profile.collar.bottom &&
                std::abs(point.z - profile.center.z) < (profile.headTop - profile.floor) * .25f;
        };
        if (!(frame.negativeX.x + radius < profile.center.x && profile.center.x < frame.positiveX.x - radius &&
            difference.x > .9f * Length(difference) && inTorso(frame.negativeX) && inTorso(frame.positiveX)))
            throw std::runtime_error("Bust span requires two lateral chest landmarks clear of the collar");
        const float clearance = std::min({profile.center.x - frame.negativeX.x, frame.positiveX.x - profile.center.x,
            profile.collar.Distance(frame.negativeX) - 1, profile.collar.Distance(frame.positiveX) - 1,
            frame.negativeX.y - profile.crotch, frame.positiveX.y - profile.crotch});
        support_ = std::min(radius + 1.35f * std::max(0.0f, std::abs(offset) - .56f), clearance);
        if (std::abs(offset) >= support_ - .65f)
            throw std::runtime_error("Bust span displacement exceeds the space between its chest anchors");
    }

    Vec At(Vec point) const {
        const auto weight = [&](Vec apex) { return 1 - Smooth(Position(Length(point - apex), .65f, support_)); };
        return {(weight(frame_.positiveX) - weight(frame_.negativeX)) * offset_, 0, 0};
    }

private:
    static constexpr float radius = 3.5f;
    BustSpanFrame frame_;
    float offset_, support_;
};

class FrontInterscyeWarp {
public:
    FrontInterscyeWarp(const Profile& profile, const FrontInterscyeFrame& frame, float offset)
        : collar_(profile.collar), frame_(frame), offset_(offset) {
        if (!std::isfinite(offset))
            throw std::runtime_error("Front interscye adjustment requires a finite displacement");
        const Vec difference = frame.positiveX - frame.negativeX;
        const auto inUpperTorso = [&](Vec point) {
            return profile.waist.y < point.y - radius * verticalAspect && point.y < collar_.top &&
                std::abs(point.z - profile.center.z) < (profile.headTop - profile.floor) * .25f &&
                collar_.Distance(point) >= 1.10f;
        };
        if (!(frame.negativeX.x + radius < profile.center.x && profile.center.x < frame.positiveX.x - radius &&
            difference.x > .9f * Length(difference) && inUpperTorso(frame.negativeX) && inUpperTorso(frame.positiveX)))
            throw std::runtime_error("Front interscye requires two anterior armhole landmarks clear of the collar");
        const float clearance = std::min({profile.center.x - frame.negativeX.x, frame.positiveX.x - profile.center.x,
            (frame.negativeX.y - profile.waist.y) / verticalAspect, (frame.positiveX.y - profile.waist.y) / verticalAspect});
        support_ = std::min(radius + 1.35f * std::max(0.0f, std::abs(offset) - .42f), clearance);
        if (std::abs(offset) >= support_ - .65f)
            throw std::runtime_error("Front interscye displacement exceeds the space between the armholes");
    }

    Vec At(Vec point) const {
        const auto weight = [&](Vec apex) {
            auto delta = point - apex;
            delta.y /= verticalAspect;
            return 1 - Smooth(Position(Length(delta), .65f, support_));
        };
        const float lateral = weight(frame_.positiveX) - weight(frame_.negativeX);
        if (lateral == 0)
            return {};
        // Lower LOD boundary vertices can sit between the primary collar segments.
        // The writer also checks the original boundary vertices of each LOD.
        const float clearance = Smooth(Position(collar_.Distance(point), .45f, 1.10f));
        return {offset_ * lateral * clearance, 0, 0};
    }

private:
    static constexpr float radius = 4;
    static constexpr float verticalAspect = .72f;
    const Collar& collar_;
    FrontInterscyeFrame frame_;
    float offset_, support_;
};

class ShoulderApexWarp {
public:
    ShoulderApexWarp(const Profile& profile, const ShoulderApexFrame& frame, float up, float forward)
        : frame_(frame), offset_{0, up, forward} {
        const float distance = Length(offset_);
        const auto inUpperTorso = [&](Vec point) {
            return profile.waist.y < point.y - radius && point.y < profile.collar.top &&
                std::abs(point.z - profile.center.z) < (profile.headTop - profile.floor) * .25f &&
                profile.collar.Distance(point) > radius + .5f;
        };
        const float left = std::min(frame.first.x, frame.second.x);
        const float right = std::max(frame.first.x, frame.second.x);
        if (!(left + radius < profile.center.x && profile.center.x < right - radius &&
            inUpperTorso(frame.first) && inUpperTorso(frame.second)))
            throw std::runtime_error("Shoulder-to-apex requires two chest landmarks clear of the collar");
        if (!std::isfinite(distance))
            throw std::runtime_error("Shoulder-to-apex displacement is not finite");
        // Keep the original support for small edits. Spread larger displacements over more skin
        // so a short taper does not pinch or invert triangles around the breast landmarks.
        const float clearance = std::min({frame.first.y - profile.waist.y, frame.second.y - profile.waist.y,
            profile.collar.Distance(frame.first) - 1, profile.collar.Distance(frame.second) - 1,
            Length(frame.first - profile.left.shoulder), Length(frame.first - profile.right.shoulder),
            Length(frame.second - profile.left.shoulder), Length(frame.second - profile.right.shoulder)});
        const float wider = radius + 1.65f * std::max(0.0f, distance - localOffset);
        support_ = std::min(wider, clearance);
        if (distance >= support_ - .65f)
            throw std::runtime_error("Shoulder-to-apex displacement exceeds the torso support");
    }

    Vec At(Vec point) const {
        const auto weight = [&](Vec apex) { return 1 - Smooth(Position(Length(point - apex), .65f, support_)); };
        const float first = weight(frame_.first), second = weight(frame_.second);
        return offset_ * (first + second - first * second);
    }

private:
    static constexpr float radius = 4.5f;
    static constexpr float localOffset = .99f;
    ShoulderApexFrame frame_;
    Vec offset_;
    float support_;
};

class LegClearanceRejected : public std::runtime_error {
public:
    using std::runtime_error::runtime_error;
};

enum class LegRegion { Thigh, Calf };

inline void ValidateLegBandClearance(float lowerY, float upperY, float midX, const std::vector<Vec>& source,
    const std::vector<Triangle>& triangles, const std::vector<Vec>& fitted, Progress progress,
    const char* invalidSource, const char* overlap) {
    float negativeMaximum = -INFINITY, positiveMinimum = INFINITY;
    for (std::size_t i = 0; i < triangles.size(); ++i) {
        if ((i & 2047) == 0)
            headfit::Check(progress);
        const auto& triangle = triangles[i];
        const float a = source[triangle[0]].y, b = source[triangle[1]].y, c = source[triangle[2]].y;
        if (std::max({a, b, c}) < lowerY || std::min({a, b, c}) > upperY)
            continue;
        float beforeMin = INFINITY, beforeMax = -INFINITY;
        float afterMin = INFINITY, afterMax = -INFINITY;
        const auto include = [&](float before, float after) {
            beforeMin = std::min(beforeMin, before);
            beforeMax = std::max(beforeMax, before);
            afterMin = std::min(afterMin, after);
            afterMax = std::max(afterMax, after);
        };
        // Clip in the source height band and compare those same points after all size changes.
        for (std::size_t side = 0; side < 3; ++side) {
            const auto i0 = triangle[side], i1 = triangle[(side + 1) % 3];
            const auto p0 = source[i0], p1 = source[i1];
            if (p0.y >= lowerY && p0.y <= upperY)
                include(p0.x, fitted[i0].x);
            for (float y : {lowerY, upperY}) {
                if ((p0.y < y && p1.y > y) || (p1.y < y && p0.y > y)) {
                    const float fraction = (y - p0.y) / (p1.y - p0.y);
                    include(Mix(p0.x, p1.x, fraction), Mix(fitted[i0].x, fitted[i1].x, fraction));
                }
            }
        }
        if (beforeMax < midX)
            negativeMaximum = std::max(negativeMaximum, afterMax);
        else if (beforeMin > midX)
            positiveMinimum = std::min(positiveMinimum, afterMin);
        else
            throw LegClearanceRejected(invalidSource);
    }
    if (!(std::isfinite(negativeMaximum) && std::isfinite(positiveMinimum) && negativeMaximum < positiveMinimum))
        throw LegClearanceRejected(overlap);
}

class LegRadialWarp {
public:
    LegRadialWarp(const Profile& profile, const LegFrame& frame, float scale, LegRegion region)
        : lowerY_(frame.lowerY), middleY_(frame.middleY), upperY_(frame.upperY), midX_(frame.midX),
          scale_(scale), region_(region) {
        const bool thigh = region_ == LegRegion::Thigh;
        if (!std::isfinite(scale) || scale <= -1)
            throw std::runtime_error("Leg circumference requires positive radial scale");
        const float minimumY = thigh ? profile.kneeY : profile.floor;
        const float maximumY = thigh ? profile.crotch : profile.kneeY;
        if (!(std::isfinite(midX_) && std::abs(midX_ - profile.center.x) < profile.hip.halfWidth &&
            minimumY < lowerY_ && lowerY_ < middleY_ && middleY_ < upperY_ && upperY_ < maximumY))
            throw std::runtime_error(thigh ? "The thigh contour frame must lie between the knees and the crotch" :
                "The calf contour frame must lie between the floor and the knees");
        const float limit = (profile.headTop - profile.floor) * .5f;
        lower_ = MakeCenters(frame.lower, profile.center, limit);
        middle_ = MakeCenters(frame.middle, profile.center, limit);
        upper_ = MakeCenters(frame.upper, profile.center, limit);
    }

    Vec At(Vec point) const {
        if (point.y <= lowerY_ || point.y >= upperY_)
            return {};
        const float vertical = Smooth(Position(point.y, lowerY_, middleY_)) * (1 - Smooth(Position(point.y, middleY_, upperY_)));
        const bool lower = point.y < middleY_;
        const auto& first = lower ? lower_ : middle_;
        const auto& second = lower ? middle_ : upper_;
        const float fraction = lower ? Position(point.y, lowerY_, middleY_) : Position(point.y, middleY_, upperY_);
        const auto negative = first.negative + (second.negative - first.negative) * fraction;
        const auto positive = first.positive + (second.positive - first.positive) * fraction;
        const Vec lateral{point.x, 0, point.z};
        const auto toNegative = lateral - negative;
        const auto toPositive = lateral - positive;
        const auto radial = Dot(toNegative, toNegative) < Dot(toPositive, toPositive) ? toNegative : toPositive;
        return (radial * vertical) * scale_;
    }

    void ValidateClearance(const std::vector<Vec>& source, const std::vector<Triangle>& triangles,
        const std::vector<Vec>& fitted, Progress progress) const {
        const bool thigh = region_ == LegRegion::Thigh;
        ValidateLegBandClearance(lowerY_, upperY_, midX_, source, triangles, fitted, progress,
            thigh ? "The original thigh surfaces are not separated within the adjustment band" :
                "The original calf surfaces are not separated within the adjustment band",
            thigh ? "The requested thigh adjustment would overlap the legs" : "The requested calf adjustment would overlap the legs");
    }

private:
    struct Centers { Vec negative, positive; };
    float lowerY_, middleY_, upperY_, midX_, scale_;
    LegRegion region_;
    Centers lower_, middle_, upper_;

    Centers MakeCenters(const LegFrame::Section& section, Vec pelvis, float limit) const {
        Vec negative{section.leftX, 0, section.leftZ};
        Vec positive{section.rightX, 0, section.rightZ};
        if (negative.x > positive.x)
            std::swap(negative, positive);
        if (!(negative.x < midX_ && midX_ < positive.x &&
            std::abs(negative.x - pelvis.x) < limit && std::abs(positive.x - pelvis.x) < limit &&
            std::abs(negative.z - pelvis.z) < limit && std::abs(positive.z - pelvis.z) < limit))
            throw std::runtime_error(region_ == LegRegion::Thigh ?
                "The thigh section requires a valid center on each side of the body" :
                "The calf section requires a valid center on each side of the body");
        return {negative, positive};
    }
};

class KneeSurfaceWarp {
public:
    KneeSurfaceWarp(const Profile& profile, const KneeFrame& frame, float scale, const LegFrame* calf, const ThighFrame* thigh)
        : frame_(frame), scale_(scale) {
        if (!std::isfinite(scale) || scale <= -1)
            throw std::runtime_error("Knee circumference requires positive radial scale");
        const float low = std::min(frame.left.lower.y, frame.right.lower.y);
        const float high = std::max(frame.left.upper.y, frame.right.upper.y);
        const float offset = frame.left.tape.y - profile.leftKneeY;
        if (!(std::abs(frame.midX - profile.center.x) < profile.hip.halfWidth &&
            std::abs(offset) <= 1.501f && std::abs(frame.right.tape.y - profile.rightKneeY - offset) < .01f &&
            profile.floor < frame.calfUpperY && frame.thighLowerY < profile.crotch &&
            low - frame.calfUpperY >= .099f && frame.thighLowerY - high >= .099f &&
            (!calf || low - calf->upperY >= .099f) && (!thigh || thigh->lowerY - high >= .099f)))
            throw std::runtime_error("The knee contour frame must follow its hinges and stay clear of the thigh and calf supports");
        ValidateBand(profile, frame.left, true);
        ValidateBand(profile, frame.right, false);
    }

    Vec At(Vec point) const {
        const auto& band = point.x < frame_.midX ? frame_.left : frame_.right;
        if (point.y <= band.lower.y || point.y >= band.upper.y)
            return {};
        const bool below = point.y < band.tape.y;
        const auto first = below ? band.lower : band.tape;
        const auto last = below ? band.tape : band.upper;
        const float t = Position(point.y, first.y, last.y);
        auto radial = point - (first + (last - first) * t);
        radial.y = 0;
        const float radius = Length(radial);
        if (radius < .0001f)
            return {};
        // Keep the back of the knee stationary in the folding region.
        const float crease = 1 - Smooth(Position(-radial.z / radius, -.06f, .52f));
        const float envelope = below ? Smooth(t) : 1 - Smooth(t);
        return (radial * (envelope * crease)) * scale_;
    }

    void ValidateClearance(const std::vector<Vec>& source, const std::vector<Triangle>& triangles,
        const std::vector<Vec>& fitted, Progress progress) const {
        ValidateLegBandClearance(std::min(frame_.left.lower.y, frame_.right.lower.y),
            std::max(frame_.left.upper.y, frame_.right.upper.y), frame_.midX, source, triangles, fitted, progress,
            "The original knee surfaces are not separated within the adjustment band", "The requested knee adjustment would overlap the legs");
    }

private:
    KneeFrame frame_;
    float scale_;

    void ValidateBand(const Profile& profile, const KneeBand& band, bool left) const {
        const float limit = (profile.headTop - profile.floor) * .5f;
        if (!(std::abs(band.tape.y - band.lower.y - 2.8f) < .01f && std::abs(band.upper.y - band.tape.y - 2.2f) < .01f))
            throw std::runtime_error("The knee contour support differs from the verified band heights");
        for (auto center : {band.lower, band.tape, band.upper})
            if (!((left ? center.x < frame_.midX : center.x > frame_.midX) &&
                std::abs(center.x - profile.center.x) < limit && std::abs(center.z - profile.center.z) < limit))
                throw std::runtime_error("The knee sections require a finite center on each side of the body");
    }
};

enum class ArmSurfaceRegion { Forearm, Bicep, Wrist };
enum class BicepEditProfile { Standard, Legacy, EarlyBroad };

class ArmSurfaceWarp {
public:
    ArmSurfaceWarp(const Profile& profile, const ArmSurfaceFrame& frame, float scale, ArmSurfaceRegion region,
        BicepEditProfile editProfile = BicepEditProfile::Standard)
        : frame_(frame), scale_(scale), radialFade_(region == ArmSurfaceRegion::Forearm ? 1.5f : .65f),
          bicepProfile_(region == ArmSurfaceRegion::Bicep ? editProfile : BicepEditProfile::Legacy) {
        if (!std::isfinite(scale) || scale <= -1)
            throw std::runtime_error("Arm circumference requires positive radial scale");
        Validate(frame_.left, profile.left, region);
        Validate(frame_.right, profile.right, region);
    }

    Vec At(Vec point) const { return (SideAt(frame_.left, point) + SideAt(frame_.right, point)) * scale_; }
    bool UsesBroadField() const { return BroadWeight() > 0; }

    template<class Intersects>
    void ValidateUpperArmClearance(const std::vector<Vec>& source, const std::vector<Triangle>& triangles,
        const std::vector<Vec>& fitted, Progress progress, const Intersects& intersects,
        const std::vector<Vec>* baseline = nullptr) const {
        if (scale_ <= .17f)
            return;
        if (UsesBroadField()) {
            ValidateBroadClearance(source, triangles, fitted, baseline ? *baseline : source, baseline != nullptr, progress, intersects);
            return;
        }
        // Only disconnected portions of the section are compared. The shoulder and axilla join naturally.
        // Select the triangles on the original mesh and test those same pairs in the final shape.
        const auto validateSide = [&](const ArmSurfaceBand& band) {
            const float lower = Dot(band.proximal - band.tape, band.normal);
            const float upper = Dot(band.distal - band.tape, band.normal);
            const float radialSupport = band.fullRadius + radialFade_;
            const float side = band.tape.x < 0 ? -1.0f : 1.0f;
            std::vector<Triangle> arm, nearby;
            for (std::size_t index = 0; index < triangles.size(); ++index) {
                if ((index & 1023) == 0)
                    headfit::Check(progress);
                const auto& t = triangles[index];
                const Vec point = (source[t[0]] + source[t[1]] + source[t[2]]) * (1.0f / 3);
                const float depth = Dot(point - band.tape, band.normal);
                if (depth <= lower - .8f || depth >= upper + .8f || point.x * side <= 0)
                    continue;
                const bool proximal = depth < 0;
                const float amount = proximal ? Position(depth, lower, 0) : Position(depth, 0, upper);
                const auto center = proximal ? band.proximal + (band.tape - band.proximal) * amount :
                    band.tape + (band.distal - band.tape) * amount;
                const auto offset = point - center;
                const float radius = Length(offset - band.normal * Dot(offset, band.normal));
                if (radius < radialSupport && depth > lower && depth < upper)
                    arm.push_back(t);
                else if (radius > radialSupport && (point.x - center.x) * side < 0)
                    nearby.push_back(t);
            }
            for (const auto& outer : arm) {
                headfit::Check(progress);
                for (const auto& inner : nearby) {
                    if (std::any_of(outer.begin(), outer.end(), [&](auto index) {
                        return std::find(inner.begin(), inner.end(), index) != inner.end();
                    }))
                        continue;
                    if (intersects(fitted, outer, inner) && !intersects(baseline ? *baseline : source, outer, inner))
                        throw std::runtime_error("Upper-arm circumference would intersect adjacent skin near the axilla");
                }
            }
        };
        validateSide(frame_.left);
        validateSide(frame_.right);
    }

private:
    ArmSurfaceFrame frame_;
    float scale_;
    float radialFade_;
    BicepEditProfile bicepProfile_;

    void Validate(const ArmSurfaceBand& band, const Arm& arm, ArmSurfaceRegion region) const {
        const bool upper = region == ArmSurfaceRegion::Bicep;
        const bool wrist = region == ArmSurfaceRegion::Wrist;
        const Vec from = upper ? arm.shoulder : arm.elbow;
        const Vec to = upper ? arm.elbow : arm.wrist;
        const Vec bone = to - from;
        const float length = Length(bone);
        const auto proximal = Dot(band.proximal - from, band.normal);
        const auto distal = Dot(to - band.distal, band.normal);
        const float proximalSupport = Dot(band.tape - band.proximal, band.normal);
        const float distalSupport = Dot(band.distal - band.tape, band.normal);
        if (!(std::abs(Length(band.normal) - 1) < .001f && length > 0 && Dot(bone, band.normal) >= .90f * length &&
            proximal > .5f && distal > .5f && proximalSupport > (wrist ? 1.39f : 1.8f) &&
            distalSupport > (wrist ? .54f : 2.7f) && band.fullRadius >= 1 && band.fullRadius + radialFade_ < .48f * length))
            throw std::runtime_error("The arm circumference frame must lie between its bound joints");
        if (upper && (proximalSupport > 2.2f || band.fullRadius + radialFade_ >= .26f * length))
            throw std::runtime_error("The upper arm circumference frame exceeds its axilla protection");
        if (wrist && (proximalSupport > 2.41f || distalSupport > 1.36f || band.fullRadius + radialFade_ >= 5.f))
            throw std::runtime_error("The wrist circumference frame exceeds its local hand protection");
        // The upper-arm source support must stay clear of the axilla. The displaced surface is
        // checked against the actual arm and torso, including after simultaneous length changes.
        const float radialRoom = wrist ? 5.f : .48f * length;
        if (!upper && band.fullRadius * (1 + std::max(scale_, 0.0f)) + radialFade_ >= radialRoom)
            throw std::runtime_error("The deformed arm extends outside the supported section");
        for (const Vec guard : {band.protectedProximal, band.protectedTape, band.protectedDistal})
            if (!(std::abs(Length(guard) - 1) < .001f && std::abs(Dot(guard, band.normal)) < .001f))
                throw std::runtime_error("The arm length protection is not aligned to the surface section");
        if (!(Dot(band.protectedProximal, band.protectedTape) > 0 && Dot(band.protectedTape, band.protectedDistal) > 0))
            throw std::runtime_error("The arm length protection crosses opposite sides of its surface");
    }

    float BroadWeight() const {
        switch (bicepProfile_) {
        case BicepEditProfile::Legacy: return 0;
        case BicepEditProfile::EarlyBroad: return Smooth(Position(scale_, .27f, .30f));
        default: return Smooth(Position(scale_, .42f, .57f));
        }
    }

    static bool SharesVertex(const Triangle& a, const Triangle& b) {
        return std::any_of(a.begin(), a.end(), [&](auto vertex) {
            return std::find(b.begin(), b.end(), vertex) != b.end();
        });
    }

    template<class Intersects>
    void ValidateBroadClearance(const std::vector<Vec>& source, const std::vector<Triangle>& triangles,
        const std::vector<Vec>& fitted, const std::vector<Vec>& before, bool posed, Progress progress, const Intersects& intersects) const {
        struct Face {
            headfit::Bounds bounds;
            std::size_t index;
            bool moved;
        };
        std::vector<std::vector<std::size_t>> neighbors;
        if (posed) {
            neighbors.resize(source.size());
            for (std::size_t i = 0; i < triangles.size(); ++i) {
                for (const auto vertex : triangles[i])
                    neighbors[vertex].push_back(i);
            }
        }
        const auto knownFlexionContact = [&](const Triangle& a, const Triangle& b) {
            // A lower LOD may already make contact at the inner elbow. A nearby face pair
            // can exchange contact across an edge as the surface changes.
            constexpr float contactDistanceCm = .10f;
            const auto nearFace = [&](const Triangle& first, const Triangle& second) {
                return std::any_of(first.begin(), first.end(), [&](const auto id) {
                    const auto weight = headfit::ClosestWeights(before[id], before[second[0]], before[second[1]], before[second[2]]);
                    const auto q = before[second[0]] * weight.x + before[second[1]] * weight.y + before[second[2]] * weight.z;
                    const auto delta = before[id] - q;
                    return Dot(delta, delta) <= contactDistanceCm * contactDistanceCm;
                });
            };
            if (!(nearFace(a, b) || nearFace(b, a)))
                return false;
            for (const auto first : a) {
                for (const auto i : neighbors[first]) {
                    for (const auto second : b) {
                        for (const auto j : neighbors[second]) {
                            if (!SharesVertex(triangles[i], triangles[j]) && intersects(before, triangles[i], triangles[j]))
                                return true;
                        }
                    }
                }
            }
            return false;
        };
        const auto overlap = [](const auto& a, const auto& b) {
            return a.min.x <= b.max.x && b.min.x <= a.max.x && a.min.y <= b.max.y &&
                b.min.y <= a.max.y && a.min.z <= b.max.z && b.min.z <= a.max.z;
        };
        std::vector<bool> moving(source.size());
        for (std::size_t i = 0; i < source.size(); ++i) {
            const auto movement = At(source[i]);
            moving[i] = Dot(movement, movement) > 1e-10f;
        }
        const auto moves = [&](const auto& t) { return moving[t[0]] || moving[t[1]] || moving[t[2]]; };
        headfit::Bounds region;
        for (const auto& triangle : triangles) {
            if (moves(triangle)) {
                for (const auto vertex : triangle)
                    region.Add(fitted[vertex]);
            }
        }
        std::vector<Face> faces;
        for (std::size_t i = 0; i < triangles.size(); ++i) {
            if ((i & 1023) == 0)
                headfit::Check(progress);
            const auto& triangle = triangles[i];
            headfit::Bounds bounds;
            for (const auto vertex : triangle)
                bounds.Add(fitted[vertex]);
            if (overlap(bounds, region))
                faces.push_back({bounds, i, moves(triangle)});
        }
        std::sort(faces.begin(), faces.end(), [](const Face& a, const Face& b) { return a.bounds.min.x < b.bounds.min.x; });
        for (std::size_t i = 0; i < faces.size(); ++i) {
            if ((i & 255) == 0)
                headfit::Check(progress);
            const auto& a = faces[i];
            const auto& first = triangles[a.index];
            for (std::size_t j = i + 1; j < faces.size() && faces[j].bounds.min.x <= a.bounds.max.x; ++j) {
                const auto& b = faces[j];
                if (!(a.moved || b.moved) || !overlap(a.bounds, b.bounds))
                    continue;
                const auto& second = triangles[b.index];
                if (SharesVertex(first, second))
                    continue;
                if (intersects(fitted, first, second) && !intersects(before, first, second) &&
                    !(posed && knownFlexionContact(first, second)))
                    throw std::runtime_error(posed ? "Upper-arm circumference would introduce skin contact during joint flexion" :
                        "Upper-arm circumference would intersect the surrounding neutral skin");
            }
        }
    }

    Vec BroadSideAt(const ArmSurfaceBand& band, Vec point, float amount) const {
        constexpr float shoulderExtensionCm = 5.f;
        constexpr float elbowClearanceCm = 2.8f;
        constexpr float fullRadialPaddingCm = .7f;
        constexpr float radialFadeEndCm = 3.6f;
        constexpr float lateralExpansion = 1.18f;
        constexpr float sagittalExpansion = 1.24f;
        constexpr float medialAnchor = .78f;
        const float depth = Dot(point - band.tape, band.normal);
        const float start = Dot(band.proximal - band.tape, band.normal);
        const float end = Dot(band.distal - band.tape, band.normal);
        const float lower = start - shoulderExtensionCm;
        const float upper = end - elbowClearanceCm;
        if (depth <= lower || depth >= upper)
            return {};
        const bool proximal = depth < 0;
        const float t = proximal ? depth / start : depth / end;
        const auto center = proximal ? band.tape + (band.proximal - band.tape) * t :
            band.tape + (band.distal - band.tape) * t;
        const auto vector = point - center;
        const auto radial = vector - band.normal * Dot(vector, band.normal);
        const float side = band.tape.x < 0 ? -1.f : 1.f;
        const auto outward = Unit(Vec{side, 0, 0} - band.normal * (band.normal.x * side));
        const auto sagittal = headfit::Cross(band.normal, outward);
        const float u = Dot(radial, outward), v = Dot(radial, sagittal);
        const float radius = Length(radial);
        const float inward = Smooth(Position(u, -band.fullRadius - 1.5f, -.75f * band.fullRadius));
        const float radialFade = 1 - Smooth(Position(radius, band.fullRadius + fullRadialPaddingCm,
            band.fullRadius + radialFadeEndCm));
        // The medial surface stays nearly fixed while the outward side gains room.
        // End the broad field before the distal flexion region.
        const float longitudinal = proximal ? Smooth(Position(depth, lower, -.6f)) : 1 - Smooth(Position(depth, .6f, upper));
        const auto spread = outward * (u * lateralExpansion + medialAnchor * band.fullRadius) +
            sagittal * (v * sagittalExpansion);
        return spread * (inward * radialFade * longitudinal * amount);
    }
    Vec SideAt(const ArmSurfaceBand& band, Vec point) const {
        const float broad = BroadWeight();
        if (broad == 0)
            return LocalSideAt(band, point);
        return LocalSideAt(band, point) * (1 - broad) + BroadSideAt(band, point, broad);
    }

    Vec LocalSideAt(const ArmSurfaceBand& band, Vec point) const {
        const float depth = Dot(point - band.tape, band.normal);
        const float lower = Dot(band.proximal - band.tape, band.normal);
        const float upper = Dot(band.distal - band.tape, band.normal);
        if (depth <= lower || depth >= upper)
            return {};
        const bool proximal = depth < 0;
        const float t = proximal ? Position(depth, lower, 0) : Position(depth, 0, upper);
        const auto center = proximal ? band.proximal + (band.tape - band.proximal) * t : band.tape + (band.distal - band.tape) * t;
        const auto radial = point - center - band.normal * Dot(point - center, band.normal);
        const float radius = Length(radial);
        if (radius < 1e-4f || radius >= band.fullRadius + radialFade_)
            return {};
        const auto guard = Unit(proximal ? band.protectedProximal + (band.protectedTape - band.protectedProximal) * t
            : band.protectedTape + (band.protectedDistal - band.protectedTape) * t);
        // Keep the atlas's arm length path stationary while shaping the rest of the circumference.
        const float lengthGuard = 1 - Smooth(Position(Dot(radial, guard) / radius, .10f, .65f));
        const float radialTaper = 1 - Smooth(Position(radius, band.fullRadius, band.fullRadius + radialFade_));
        return radial * (lengthGuard * radialTaper * (proximal ? Smooth(t) : 1 - Smooth(t)));
    }
};

class ElbowSurfaceWarp {
public:
    ElbowSurfaceWarp(const Profile& profile, const ElbowFrame& frame, float scale) : frame_(frame), scale_(scale) {
        if (!std::isfinite(scale) || scale <= -1)
            throw std::runtime_error("Elbow circumference requires positive radial scale");
        Validate(frame_.left, profile.left);
        Validate(frame_.right, profile.right);
    }

    Vec At(Vec point) const { return (SideAt(frame_.left, point) + SideAt(frame_.right, point)) * scale_; }

private:
    ElbowFrame frame_;
    float scale_;

    static void Validate(const ElbowSurfaceBand& band, const Arm& arm) {
        const auto upper = Unit(arm.elbow - arm.shoulder);
        const auto lower = Unit(arm.wrist - arm.elbow);
        const auto front = Unit(Vec{0, 0, 1} - band.normal * band.normal.z);
        const auto unit = [](Vec vector) { return std::abs(Length(vector) - 1) < .001f; };
        const auto finite = [](Vec vector) { return std::isfinite(vector.x) && std::isfinite(vector.y) && std::isfinite(vector.z); };
        if (!(unit(band.normal) && unit(band.front) && Dot(band.front, front) >= .999f &&
            Dot(upper, band.normal) >= .70f && Dot(lower, band.normal) >= .70f &&
            std::abs(Dot(band.tape - arm.elbow, band.normal)) <= 1.01f && Length(band.tape - arm.elbow) < 7.5f &&
            std::abs(Dot(band.tape - band.proximal, band.normal) - 2.8f) < .01f &&
            std::abs(Dot(band.distal - band.tape, band.normal) - 2.6f) < .01f &&
            Length(band.proximal - band.tape) < 7.5f && Length(band.distal - band.tape) < 7.5f &&
            band.fullRadius >= 1 && band.fullRadius < 7.8f && unit(band.bicepNormal) && unit(band.forearmNormal) &&
            finite(band.bicepEnd) && finite(band.forearmStart) && finite(band.wristStart) &&
            band.lengthAnchorCount > 0 && band.lengthAnchorCount <= ElbowSurfaceBand::MaximumLengthAnchors))
            throw std::runtime_error("The elbow circumference frame is incompatible with its bound hinge");
        for (int i = 0; i < band.lengthAnchorCount; ++i)
            if (!finite(band.lengthAnchors[i]))
                throw std::runtime_error("The elbow circumference frame has an invalid arm length anchor");
    }

    static Vec SideAt(const ElbowSurfaceBand& band, Vec point) {
        const float depth = Dot(point - band.tape, band.normal);
        const float lower = Dot(band.proximal - band.tape, band.normal);
        const float upper = Dot(band.distal - band.tape, band.normal);
        if (depth <= lower || depth >= upper)
            return {};
        const float bicep = Dot(point - band.bicepEnd, band.bicepNormal);
        const float forearm = Dot(band.forearmStart - point, band.forearmNormal);
        const float wrist = Dot(band.wristStart - point, band.forearmNormal);
        if (bicep <= .10f || forearm <= .10f || wrist <= .10f)
            return {};

        const bool proximal = depth < 0;
        const float t = proximal ? Position(depth, lower, 0) : Position(depth, 0, upper);
        const auto center = proximal ? band.proximal + (band.tape - band.proximal) * t : band.tape + (band.distal - band.tape) * t;
        const auto radial = point - center - band.normal * Dot(point - center, band.normal);
        const float radius = Length(radial);
        if (radius < 1e-4f || radius >= band.fullRadius + .65f)
            return {};

        // Keep the anterior fold stationary through deep flexion and protect the atlas's sampled arm lengths.
        const float crease = 1 - Smooth(Position(Dot(radial, band.front) / radius, -.06f, .52f));
        if (crease == 0)
            return {};
        float closestLength = std::numeric_limits<float>::infinity();
        for (int i = 0; i < band.lengthAnchorCount; ++i) {
            const auto offset = point - band.lengthAnchors[i];
            closestLength = std::min(closestLength, Dot(offset, offset));
        }
        const float lengthGuard = Smooth(Position(std::sqrt(closestLength), .35f, 1.55f));
        const float side = 1 - Smooth(Position(radius, band.fullRadius, band.fullRadius + .65f));
        const float adjacent = Smooth(Position(bicep, .10f, .75f)) * Smooth(Position(forearm, .10f, .75f));
        const float axial = proximal ? Smooth(t) : 1 - Smooth(t);
        return radial * (lengthGuard * crease * axial * side * adjacent);
    }
};

class HandSurfaceWarp {
public:
    HandSurfaceWarp(const Profile& profile, const HandFrame& frame, float scale, const WristFrame* wrist)
        : frame_(frame), scale_(scale) {
        if (!std::isfinite(scale) || scale <= -1)
            throw std::runtime_error("Hand circumference must retain a positive palm radius");
        Validate(frame.left, profile.left, wrist ? &wrist->left : nullptr);
        Validate(frame.right, profile.right, wrist ? &wrist->right : nullptr);
    }

    Vec At(Vec point) const { return (SideAt(frame_.left, point) + SideAt(frame_.right, point)) * scale_; }

private:
    static constexpr float Proximal = 2.4f, Distal = 1.2f, MarginFade = .85f;
    HandFrame frame_;
    float scale_;

    static float SupportClearance(const HandSurfaceBand& band, Vec origin, Vec direction) {
        const auto minimum = [direction](Vec axis, float low, float high) {
            const float projection = Dot(axis, direction);
            return std::min(low * projection, high * projection);
        };
        return Dot(band.center - origin, direction) + minimum(band.axis, -Proximal, Distal) +
            minimum(band.across, band.minAcross - MarginFade, band.maxAcross + MarginFade) +
            minimum(band.thickness, band.minThickness - MarginFade, band.maxThickness + MarginFade);
    }

    static void Validate(const HandSurfaceBand& band, const Arm& arm, const ArmSurfaceBand* wrist) {
        const auto unit = [](Vec axis) { return std::abs(Length(axis) - 1) < .001f; };
        const auto forearm = Unit(arm.wrist - arm.elbow);
        if (!(unit(band.axis) && unit(band.across) && unit(band.thickness) &&
            std::abs(Dot(band.axis, band.across)) < .001f && std::abs(Dot(band.axis, band.thickness)) < .001f &&
            std::abs(Dot(band.across, band.thickness)) < .001f && Dot(band.axis, forearm) >= .90f &&
            Length(band.center - arm.wrist) < 15 && SupportClearance(band, arm.wrist, forearm) > .10f &&
            (!wrist || SupportClearance(band, wrist->distal, wrist->normal) > .10f) &&
            -8 < band.minAcross && band.minAcross < 0 && 0 < band.maxAcross && band.maxAcross < 8 &&
            -5 < band.minThickness && band.minThickness < 0 && 0 < band.maxThickness && band.maxThickness < 5 &&
            std::abs(band.volarSign) == 1))
            throw std::runtime_error("The hand circumference frame must fit the bound palm and stay clear of the wrist");

        const auto proximalThumb = band.thumbJoint - band.thumbBase;
        const auto distalThumb = band.thumbEnd - band.thumbJoint;
        if (!(Length(proximalThumb) > .1f && Length(proximalThumb) < 10 && Length(distalThumb) > .1f &&
            Length(distalThumb) < 10 && Length(band.thumbBase - band.center) < 15 &&
            Length(band.thumbTip - (band.thumbEnd + Unit(distalThumb) * 1.5f)) < .01f))
            throw std::runtime_error("The hand circumference frame requires its bound thumb protection");
    }

    static float Margin(float value, float low, float high) {
        return Smooth(Position(value, low - MarginFade, low - .25f)) * (1 - Smooth(Position(value, high + .25f, high + MarginFade)));
    }

    static float SegmentDistanceSquared(Vec point, Vec a, Vec b) {
        const auto direction = b - a;
        const auto offset = point - (a + direction * Position(Dot(point - a, direction), 0, Dot(direction, direction)));
        return Dot(offset, offset);
    }

    static Vec SideAt(const HandSurfaceBand& band, Vec point) {
        const auto relative = point - band.center;
        const float depth = Dot(relative, band.axis);
        if (depth <= -Proximal || depth >= Distal)
            return {};
        const float u = Dot(relative, band.across), v = Dot(relative, band.thickness);
        const float lateral = Margin(u, band.minAcross, band.maxAcross);
        const float thickness = Margin(v, band.minThickness, band.maxThickness);
        if (lateral == 0 || thickness == 0)
            return {};

        // The tape crosses the proximal knuckles. Protect the thumb and both palmar folds.
        const float thumbDistance = std::sqrt(std::min({SegmentDistanceSquared(point, band.thumbBase, band.thumbJoint),
            SegmentDistanceSquared(point, band.thumbJoint, band.thumbEnd), SegmentDistanceSquared(point, band.thumbEnd, band.thumbTip)}));
        const float thumb = Smooth(Position(thumbDistance, .85f, 1.65f));
        const float palmEdge = band.volarSign > 0 ? band.maxThickness : -band.minThickness;
        const float volar = band.volarSign * v;
        const float palm = 1 - Smooth(Position(volar, palmEdge + .02f, palmEdge + .42f));
        const float fold = 1 - Smooth(Position(depth, .28f, .46f)) * Smooth(Position(volar, .30f, .65f));
        const float axial = depth < 0 ? Smooth(Position(depth, -Proximal, -.28f)) : 1 - Smooth(Position(depth, .28f, Distal));
        return (relative - band.axis * depth) * (lateral * thickness * thumb * palm * fold * axial);
    }
};

class Warp {
public:
    Warp(const Profile& profile, const Measurements& target, const ChestFrame* chest = nullptr, float chestScale = 0,
        const ThighFrame* thigh = nullptr, float thighScale = 0, const LegFrame* calf = nullptr, float calfScale = 0,
        const ForearmFrame* forearm = nullptr, float forearmScale = 0,
        const BicepFrame* bicep = nullptr, float bicepScale = 0,
        const WristFrame* wrist = nullptr, float wristScale = 0,
        const ElbowFrame* elbow = nullptr, float elbowScale = 0,
        const KneeFrame* knee = nullptr, float kneeScale = 0,
        const HandFrame* hand = nullptr, float handScale = 0,
        const UnderbustFrame* underbust = nullptr, float underbustScale = 0,
        const BustSpanFrame* bustSpan = nullptr, float bustSpanOffset = 0,
        const FrontInterscyeFrame* frontInterscye = nullptr, float frontInterscyeOffset = 0,
        const ShoulderApexFrame* shoulderApex = nullptr, float shoulderApexUp = 0, float shoulderApexForward = 0,
        BicepEditProfile bicepProfile = BicepEditProfile::Standard)
        : profile_(profile) {
        const auto source = profile.Values();
        auto ratio = [](float value, float before) {
            float scale = value / before;
            if (!std::isfinite(scale) || scale <= 0)
                throw std::runtime_error("Body parameter targets must retain positive dimensions");
            return scale;
        };
        ratio(target.height, source.height);
        ratio(target.inseam, source.inseam);
        heightOffset_ = target.height - source.height;
        inseamOffset_ = target.inseam - source.inseam;
        const float torso = profile.shoulderY - profile.crotch;
        if (!(torso + heightOffset_ - inseamOffset_ > 0))
            throw std::runtime_error("The height and inseam targets would reverse the pelvis and shoulder order");
        shoulder_ = ratio(target.shoulderWidth, source.shoulderWidth) - 1;
        upper_ = ratio(target.upperArm, source.upperArm) - 1;
        lower_ = ratio(target.lowerArm, source.lowerArm) - 1;
        hip_ = ratio(target.hip, source.hip) - 1;
        highHip_ = ratio(target.highHip, source.highHip) - 1;
        waist_ = ratio(target.waist, source.waist) - 1;
        collarTaper_ = std::min({5.0f, profile.collar.Distance(profile.left.shoulder),
            profile.collar.Distance(profile.right.shoulder)});
        if (collarTaper_ < 1)
            throw std::runtime_error("Body shoulders lie inside the neck seam");
        if (heightOffset_ != 0 || inseamOffset_ != 0 || shoulder_ != 0 || upper_ != 0 || lower_ != 0 ||
            waist_ != 0 || highHip_ != 0 || hip_ != 0)
            ValidateCoreJoints();
        if ((!chest && chestScale != 0) || (!thigh && thighScale != 0) || (!calf && calfScale != 0) ||
            (!forearm && forearmScale != 0) || (!bicep && bicepScale != 0) || (!wrist && wristScale != 0) ||
            (!elbow && elbowScale != 0) || (!knee && kneeScale != 0) || (!hand && handScale != 0) ||
            (!underbust && underbustScale != 0))
            throw std::runtime_error("An active body surface edit requires its contour frame");
        if (chest) {
            ChestWarp chestWarp(profile, *chest, chestScale);
            if (chestScale != 0)
                chest_ = chestWarp;
        }
        if (thigh) {
            LegRadialWarp thighWarp(profile, *thigh, thighScale, LegRegion::Thigh);
            if (thighScale != 0)
                thigh_ = thighWarp;
        }
        if (calf) {
            LegRadialWarp calfWarp(profile, *calf, calfScale, LegRegion::Calf);
            if (calfScale != 0)
                calf_ = calfWarp;
        }
        if (forearm) {
            ArmSurfaceWarp forearmWarp(profile, *forearm, forearmScale, ArmSurfaceRegion::Forearm);
            if (forearmScale != 0)
                forearm_ = forearmWarp;
        }
        if (bicep) {
            ArmSurfaceWarp bicepWarp(profile, *bicep, bicepScale, ArmSurfaceRegion::Bicep, bicepProfile);
            if (bicepScale != 0)
                bicep_ = bicepWarp;
        }
        if (wrist) {
            ArmSurfaceWarp wristWarp(profile, *wrist, wristScale, ArmSurfaceRegion::Wrist);
            if (forearm && (!(Dot(wrist->left.proximal - forearm->left.distal, wrist->left.normal) > 0) ||
                !(Dot(wrist->right.proximal - forearm->right.distal, wrist->right.normal) > 0)))
                throw std::runtime_error("The wrist and forearm circumference supports overlap");
            if (wristScale != 0)
                wrist_ = wristWarp;
        }
        if (elbow) {
            ElbowSurfaceWarp elbowWarp(profile, *elbow, elbowScale);
            if (elbowScale != 0)
                elbow_ = elbowWarp;
        }
        if (knee) {
            KneeSurfaceWarp kneeWarp(profile, *knee, kneeScale, calf, thigh);
            if (kneeScale != 0)
                knee_ = kneeWarp;
        }
        if (hand) {
            HandSurfaceWarp handWarp(profile, *hand, handScale, wrist);
            if (handScale != 0)
                hand_ = handWarp;
        }
        if (underbust) {
            UnderbustWarp underbustWarp(profile, *underbust, underbustScale);
            if (underbustScale != 0)
                underbust_ = underbustWarp;
        }
        if (bustSpan) {
            BustSpanWarp bustSpanWarp(profile, *bustSpan, bustSpanOffset);
            if (bustSpanOffset != 0)
                bustSpan_ = bustSpanWarp;
        }
        if (frontInterscye) {
            frontInterscye_.emplace(profile, *frontInterscye, frontInterscyeOffset);
            if (frontInterscyeOffset == 0)
                frontInterscye_.reset();
        }
        if (shoulderApex)
            shoulderApex_.emplace(profile, *shoulderApex, shoulderApexUp, shoulderApexForward);
    }

    Vec At(Vec p) const {
        const Vec movement = AtJoint(p);
        return HasSurfaceEdits() ? movement + SurfaceAt(p) : movement;
    }

    bool HasSurfaceEdits() const {
        return chest_.has_value() || thigh_.has_value() || calf_.has_value() || forearm_.has_value() ||
            bicep_.has_value() || wrist_.has_value() || elbow_.has_value() || knee_.has_value() || hand_.has_value() ||
            underbust_.has_value() || bustSpan_.has_value() || frontInterscye_.has_value() || shoulderApex_.has_value();
    }

    bool RequiresCorePoseCheck() const {
        const auto source = profile_.Values();
        const float torso = profile_.shoulderY - profile_.crotch;
        // Legacy small edits retain their existing apply cost. Larger candidates need
        // to prove their skinned geometry before the edited DNA is accepted.
        return std::abs(heightOffset_) > source.height * .25f || std::abs(inseamOffset_) > source.inseam * .25f ||
            std::abs(heightOffset_ - inseamOffset_) > torso * .35f ||
            std::max({std::abs(shoulder_), std::abs(upper_), std::abs(lower_), std::abs(hip_),
                std::abs(highHip_), std::abs(waist_)}) > .25f;
    }

    Vec SurfaceAt(Vec p) const {
        const Vec chest = chest_ ? chest_->At(p) : Vec{};
        const Vec torsoAndThigh = thigh_ ? chest + thigh_->At(p) : chest;
        const Vec torsoAndLegs = calf_ ? torsoAndThigh + calf_->At(p) : torsoAndThigh;
        const Vec throughForearm = forearm_ ? torsoAndLegs + forearm_->At(p) : torsoAndLegs;
        const Vec throughUpperArm = bicep_ ? throughForearm + bicep_->At(p) : throughForearm;
        const Vec throughWrist = wrist_ ? throughUpperArm + wrist_->At(p) : throughUpperArm;
        const Vec throughElbow = elbow_ ? throughWrist + elbow_->At(p) : throughWrist;
        const Vec throughKnee = knee_ ? throughElbow + knee_->At(p) : throughElbow;
        const Vec throughHand = hand_ ? throughKnee + hand_->At(p) : throughKnee;
        const Vec throughUnderbust = underbust_ ? throughHand + underbust_->At(p) : throughHand;
        const Vec throughBustSpan = bustSpan_ ? throughUnderbust + bustSpan_->At(p) : throughUnderbust;
        const Vec throughFrontInterscye = frontInterscye_ ? throughBustSpan + frontInterscye_->At(p) : throughBustSpan;
        return shoulderApex_ ? throughFrontInterscye + shoulderApex_->At(p) : throughFrontInterscye;
    }

    void ValidateLegClearance(const std::vector<Vec>& source, const std::vector<Triangle>& triangles,
        const std::vector<Vec>& fitted, Progress progress) const {
        if (thigh_)
            thigh_->ValidateClearance(source, triangles, fitted, progress);
        if (calf_)
            calf_->ValidateClearance(source, triangles, fitted, progress);
        if (knee_)
            knee_->ValidateClearance(source, triangles, fitted, progress);
    }

    template<class Intersects>
    void ValidateUpperArmClearance(const std::vector<Vec>& source, const std::vector<Triangle>& triangles,
        const std::vector<Vec>& fitted, Progress progress, const Intersects& intersects,
        const std::vector<Vec>* baseline = nullptr) const {
        if (bicep_)
            bicep_->ValidateUpperArmClearance(source, triangles, fitted, progress, intersects, baseline);
    }

    bool UsesBroadUpperArmField() const { return bicep_ && bicep_->UsesBroadField(); }

    Vec AtJoint(Vec p) const {
        const auto& f = profile_;
        if (p.y >= f.collar.top)
            return {0, heightOffset_, 0};
        Vec movement = BodyAt(p);
        if (p.y < f.collar.bottom - collarTaper_)
            return movement;

        // The front collar can dip below the shoulder joints. Lock the actual
        // neckline rather than pinning everything above its lowest height.
        const auto rigid = Vec{0, heightOffset_, 0};
        const float weight = Smooth(Position(f.collar.Distance(p), .05f, collarTaper_));
        return rigid + (movement - rigid) * weight;
    }

private:
    const Profile& profile_;
    std::optional<ChestWarp> chest_;
    std::optional<LegRadialWarp> thigh_;
    std::optional<LegRadialWarp> calf_;
    std::optional<ArmSurfaceWarp> forearm_;
    std::optional<ArmSurfaceWarp> bicep_;
    std::optional<ArmSurfaceWarp> wrist_;
    std::optional<ElbowSurfaceWarp> elbow_;
    std::optional<KneeSurfaceWarp> knee_;
    std::optional<HandSurfaceWarp> hand_;
    std::optional<UnderbustWarp> underbust_;
    std::optional<BustSpanWarp> bustSpan_;
    std::optional<FrontInterscyeWarp> frontInterscye_;
    std::optional<ShoulderApexWarp> shoulderApex_;
    float heightOffset_, inseamOffset_, shoulder_, upper_, lower_, hip_, highHip_, waist_, collarTaper_;

    void ValidateCoreJoints() const {
        const auto& f = profile_;
        const auto moved = [&](Vec point) { return point + AtJoint(point); };
        for (const auto& arm : {f.left, f.right}) {
            const auto upper = moved(arm.elbow) - moved(arm.shoulder);
            const auto lower = moved(arm.wrist) - moved(arm.elbow);
            if (!(Dot(upper, arm.elbow - arm.shoulder) > 0 && Dot(lower, arm.wrist - arm.elbow) > 0 &&
                Dot(Unit(upper), Unit(lower)) >= .25f))
                throw std::runtime_error("Body parameter targets would reverse or fold a neutral arm segment");
        }
        const auto left = moved(f.left.shoulder), right = moved(f.right.shoulder);
        if (!(right.x > left.x && std::max(left.y, right.y) + .5f < f.collar.top + heightOffset_))
            throw std::runtime_error("Body parameter targets would cross the shoulders or raise them into the neckline");
        const float movedKnee = f.kneeY + AtJoint({f.center.x, f.kneeY, f.center.z}).y;
        if (!(f.floor < movedKnee && movedKnee < f.crotch + inseamOffset_))
            throw std::runtime_error("Body parameter targets would cross the knee and crotch landmarks");
    }

    Vec BodyAt(Vec p) const {
        const auto& f = profile_;
        const float y = p.y;
        const float x = p.x - f.center.x;
        const float torso = Position(y, f.crotch, f.shoulderY);
        float legs = Position(y, f.floor, f.crotch);
        if (inseamOffset_ != 0 && y < f.crotch && f.floor < f.kneeY && f.kneeY < f.crotch) {
            const float support = std::min(f.kneeY - f.floor, f.crotch - f.kneeY) * .2f;
            const float kneeFraction = Position(f.kneeY, f.floor, f.crotch);
            // Translate the skin at the fold with its knee joint and distribute length above
            // and below it. A linear stretch through the crease causes deep-flexion pinching.
            legs = y < f.kneeY
                ? kneeFraction * Position(y, f.floor, f.kneeY - support)
                : Mix(kneeFraction, 1, Position(y, f.kneeY + support, f.crotch));
        }
        const float dy = Mix(inseamOffset_ * legs, heightOffset_, torso);
        const float highestShoulder = std::max(f.left.shoulder.y, f.right.shoulder.y);
        const float collarWeight = 1 - Smooth(Position(y, highestShoulder, f.collar.top));

        const float pelvisStart = Mix(f.floor, f.crotch, .89f);
        float girth;
        if (y < f.hip.y)
            girth = hip_ * Smooth(Position(y, pelvisStart, f.hip.y));
        else if (y < f.highHip.y)
            girth = Mix(hip_, highHip_, Smooth(Position(y, f.hip.y, f.highHip.y)));
        else if (y < f.waist.y)
            girth = Mix(highHip_, waist_, Smooth(Position(y, f.highHip.y, f.waist.y)));
        else
            girth = waist_ * (1 - Smooth(Position(y, f.waist.y, f.shoulderY)));

        const float shoulder = shoulder_ * Smooth(Position(y, f.waist.y, f.shoulderY)) * collarWeight;
        const Vec trunk{x * (girth + shoulder), dy, (p.z - f.center.z) * girth};
        const auto& arm = x < 0 ? f.left : f.right;
        if (y < arm.wrist.y - 28)
            return trunk;
        const float armHalfWidth = std::abs(arm.shoulder.x - f.center.x);
        const float inner = TorsoWidth(y, armHalfWidth);
        if (std::abs(x) <= inner)
            return trunk;

        const auto alongUpper = arm.elbow - arm.shoulder;
        const auto alongLower = arm.wrist - arm.elbow;
        const auto upperAxis = Unit(alongUpper), lowerAxis = Unit(alongLower);
        const auto elbowPlane = Unit(upperAxis + lowerAxis);
        const float atElbow = Dot(p - arm.elbow, elbowPlane);
        const float upperDepth = Dot(alongUpper, elbowPlane), lowerDepth = Dot(alongLower, elbowPlane);
        const float elbowSupport = std::min(upperDepth, lowerDepth) * .18f;
        const float upperAmount = Position(atElbow, -upperDepth, -elbowSupport);
        const float lowerAmount = Position(atElbow, elbowSupport, lowerDepth);
        const Vec shoulderOffset{(arm.shoulder.x - f.center.x) * shoulder_, heightOffset_, 0};
        const Vec armOffset = shoulderOffset + alongUpper * (upper_ * upperAmount) + alongLower * (lower_ * lowerAmount);

        // In a neutral A pose the distal arm stays outside the torso. Blend the
        // clavicle area and axilla without including the arm in the waist tape.
        const float elbowY = std::min(arm.elbow.y, arm.shoulder.y - .1f);
        const float wristY = std::min(arm.wrist.y, elbowY - .1f);
        const float centerX = y >= elbowY
            ? Mix(arm.elbow.x, arm.shoulder.x, Position(y, elbowY, arm.shoulder.y))
            : Mix(arm.wrist.x, arm.elbow.x, Position(y, wristY, elbowY));
        const float outer = std::max(inner + 1, std::abs(centerX - f.center.x) - 1);
        const float handWeight = Smooth(Position(y, arm.wrist.y - 28, arm.wrist.y - 22));
        const float armLength = Length(alongUpper);
        const Vec protectedStart = arm.elbow - alongUpper * .35f;
        const Vec protectedEnd = arm.wrist + lowerAxis * (Length(alongLower) * .75f);
        auto sectionDistance = [&](Vec first, Vec last) {
            const Vec edge = last - first;
            const float at = Position(Dot(p - first, edge), 0, Dot(edge, edge));
            return Length(p - first - edge * at);
        };
        // Keep the elbow and wrist skin with their joints when torso proportions change.
        // The protection feathers out before the axilla, where trunk and arm must blend.
        const float distance = std::min(sectionDistance(protectedStart, arm.elbow), sectionDistance(arm.elbow, protectedEnd));
        const float armProtection = (1 - Smooth(Position(distance, armLength * .23f, armLength * .36f))) *
            Smooth(Position(Dot(p - protectedStart, upperAxis), 0, armLength * .2f));
        const float weight = std::max(Smooth(Position(std::abs(x), inner, outer)), armProtection) * collarWeight * handWeight;
        return trunk + (armOffset - trunk) * weight;
    }

    float TorsoWidth(float y, float armHalfWidth) const {
        const auto& f = profile_;
        float width;
        if (y < f.hip.y)
            width = f.hip.halfWidth;
        else if (y < f.highHip.y)
            width = Mix(f.hip.halfWidth, f.highHip.halfWidth, Position(y, f.hip.y, f.highHip.y));
        else if (y < f.waist.y)
            width = Mix(f.highHip.halfWidth, f.waist.halfWidth, Position(y, f.highHip.y, f.waist.y));
        else
            width = Mix(f.waist.halfWidth, armHalfWidth * .72f, Position(y, f.waist.y, f.shoulderY));
        return width + .30f;
    }
};
} // namespace bodyparams
