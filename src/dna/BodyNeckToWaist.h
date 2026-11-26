#pragma once

#include "AcrossShoulder.h"

#include <string>

namespace neckwaist {
using headfit::Length;
using headfit::Vec;

inline float Smooth(float low, float high, float value) {
    const float t = std::clamp((value - low) / (high - low), 0.0f, 1.0f);
    return t * t * (3.0f - 2.0f * t);
}

struct Frame {
    float bodyLow, bodyHigh, headLow, headHigh, centerX, armStart;
    Vec neckStart, lowerNeck, upperNeck, shoulder;
    float startRadius, lowerRadius, shoulderRadius;

    static float Axial(Vec point) { return point.y + 0.60f * point.z; }

    float Trunk(Vec point) const { return Smooth(bodyLow, bodyHigh, point.y); }
    float Upper(Vec point) const { return Smooth(headLow, headHigh, Axial(point)); }
    float Arm(Vec point, float skinWeight) const {
        return Smooth(0.25f, 0.85f, skinWeight) * Smooth(armStart, armStart + 4.5f, std::abs(point.x - centerX));
    }

    Vec ControlWeights(Vec point) const {
        const float x = std::abs(point.x - centerX);
        const Vec side{centerX + (shoulder.x >= centerX ? x : -x), point.y, point.z};
        const float support = 1.0f - Smooth(headHigh - 1.0f, headHigh, Axial(point));
        return Vec{Weight(neckStart, startRadius, point), Weight(lowerNeck, lowerRadius, point),
            Weight(shoulder, shoulderRadius, side)} * support;
    }

private:
    static float Weight(Vec center, float radius, Vec point) {
        return 1.0f - Smooth(0, radius, Length(point - center));
    }
};

struct Warp {
    Frame frame;
    float collarCm, armCm, headCm, headBackCm;
    Vec controls;

    bool IsTorsoStretch() const {
        return collarCm != 0 && collarCm == armCm && collarCm == headCm && headBackCm == 0 &&
            controls.x == 0 && controls.y == 0 && controls.z == 0;
    }

    Vec Head(Vec point) const {
        const float carrier = collarCm * frame.Trunk(point);
        if (IsTorsoStretch())
            return {0, carrier, 0};
        const float upper = frame.Upper(point);
        return {0, carrier + upper * (headCm - carrier) + headfit::Dot(controls, frame.ControlWeights(point)),
            upper * headBackCm};
    }
    Vec Body(Vec point, float skinWeight) const {
        const float carrier = collarCm * frame.Trunk(point);
        const float arm = frame.Arm(point, skinWeight);
        return {0, carrier + arm * (armCm - carrier), 0};
    }

    bool Valid() const {
        auto finitePoint = [](Vec p) { return std::isfinite(p.x) && std::isfinite(p.y) && std::isfinite(p.z); };
        auto within = [](float p, float cap) { return std::isfinite(p) && std::abs(p) <= cap; };
        auto radius = [](float p) { return p >= 2.0f && p <= 4.7f; };
        const float torsoSlope = IsTorsoStretch() ? 1 + 1.5f * collarCm / (frame.bodyHigh - frame.bodyLow) : 1;
        return torsoSlope >= 0.15f && torsoSlope <= 4.0f &&
            std::isfinite(collarCm) && std::isfinite(armCm) && std::isfinite(headCm) &&
            std::isfinite(headBackCm) && finitePoint(controls) &&
            within(frame.bodyLow, 250.0f) && within(frame.bodyHigh, 250.0f) &&
            within(frame.headLow, 250.0f) && within(frame.headHigh, 250.0f) && within(frame.centerX, 50.0f) &&
            frame.armStart > 0 && frame.armStart < 40.0f && frame.bodyHigh - frame.bodyLow >= 4.0f &&
            frame.headHigh - frame.headLow >= 2.0f && radius(frame.startRadius) &&
            radius(frame.lowerRadius) && radius(frame.shoulderRadius) && finitePoint(frame.neckStart) &&
            finitePoint(frame.lowerNeck) && finitePoint(frame.upperNeck) && finitePoint(frame.shoulder);
    }
};

static_assert(sizeof(Frame) == 84);
static_assert(sizeof(Warp) == 112);

inline bool IsArm(const std::string& name) {
    return name.rfind("upperarm_", 0) == 0 || name.rfind("clavicle_", 0) == 0 || name.rfind("scapula_", 0) == 0;
}
} // namespace neckwaist
