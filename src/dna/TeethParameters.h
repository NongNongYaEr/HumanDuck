#pragma once

#include "SurfaceFit.h"

namespace teethparams {

struct Parameters {
    float length, spacing, upperShift, lowerShift, overbite, overjet;
    float wornDown, polycanine, recedingGums, narrowness;

    void Validate() const {
        for (float value : {length, spacing, upperShift, lowerShift, overbite, overjet})
            if (!std::isfinite(value) || value < -1 || value > 1)
                throw std::runtime_error("Signed tooth parameters must be within -1 and 1");
        for (float value : {wornDown, polycanine, recedingGums, narrowness})
            if (!std::isfinite(value) || value < 0 || value > 1)
                throw std::runtime_error("Tooth detail parameters must be within 0 and 1");
    }
};

static_assert(sizeof(Parameters) == 10 * sizeof(float));

struct Binding {
    float upper = 0, lower = 0, tongue = 0;
    float upperV = 0, lowerV = 0;
};

class Warp {
public:
    Warp(Parameters settings, const headfit::Bounds& mouth) : settings_(settings), mouth_(mouth) {}

    headfit::Vec At(headfit::Vec p, const Binding& weights, bool detail) const {
        // Preserve the moving tongue. Soft attachment to the mouth floor may
        // follow an arch slightly so their connected surface stays intact.
        const float influence = 1 - Smooth(weights.tongue, .10f, .65f);
        if (influence == 0 || weights.upper + weights.lower == 0)
            return {};
        return (Arch(p, true, detail ? weights.upperV : 0) * weights.upper +
            Arch(p, false, detail ? weights.lowerV : 0) * weights.lower) * influence;
    }

private:
    Parameters settings_;
    headfit::Bounds mouth_;

    static float Smooth(float value, float from, float to) {
        const float t = std::clamp((value - from) / (to - from), 0.0f, 1.0f);
        return t * t * (3 - 2 * t);
    }

    headfit::Vec Arch(headfit::Vec p, bool upper, float v) const {
        const auto& s = settings_;
        const float x = p.x - (mouth_.max.x + mouth_.min.x) * .5f;
        const float radius = (mouth_.max.x - mouth_.min.x) * .5f;
        const float lateral = std::abs(x) / radius;
        const float front = Smooth(p.z, mouth_.min.z + (mouth_.max.z - mouth_.min.z) * .25f, mouth_.max.z);
        const float crown = upper ? Smooth(v, .835f, .888f) * (1 - Smooth(v, .902f, .962f))
            : Smooth(v, .660f, .717f) * (1 - Smooth(v, .747f, .800f));
        const float gum = upper ? Smooth(v, .910f, .950f) * (1 - Smooth(v, .950f, .990f))
            : Smooth(v, .619f, .661f) * (1 - Smooth(v, .661f, .707f));
        const float canine = Smooth(lateral, .30f, .49f) * (1 - Smooth(lateral, .49f, .70f));
        const float edge = 1 - Smooth(lateral, .34f, .85f);
        const float towardBite = upper ? -1.0f : 1.0f;
        const float dentalLength = s.length * .17f - s.wornDown * (.105f + .085f * edge) * front +
            s.polycanine * .17f * canine * front;
        return {
            (upper ? s.upperShift : s.lowerShift) * .19f +
                x * ((.018f + .047f * crown) * s.spacing - (.10f - .04f * front) * s.narrowness),
            towardBite * (dentalLength * crown - s.recedingGums * .15f * gum) +
                (upper ? 0 : -s.overbite * .12f * front),
            front * ((upper ? .23f : -.04f) * s.overjet + (upper ? -.05f : -.16f) * s.overbite)
        };
    }
};

// The two arches connect to soft tissue in the same mesh. Relax only the
// problem triangles near transitions so individual rigid crown areas retain
// their full displacement and unaffected tongue/arch vertices stay fixed.
inline float GuardTriangles(const std::vector<headfit::Vec>& source, const std::vector<headfit::Triangle>& triangles,
    const std::vector<headfit::Vec>& original, std::vector<headfit::Vec>& fitted, headfit::Progress progress) {
    using namespace headfit;
    const auto locked = [&](std::uint32_t i) { return Dot(original[i], original[i]) <= 1e-12f; };
    for (int pass = 0; pass < 24; ++pass) {
        Check(progress);
        bool needsRelaxation = false;
        for (const auto& triangle : triangles) {
            if (PreservesTriangle(source, fitted, triangle))
                continue;
            needsRelaxation = true;
            Vec shared;
            if (std::none_of(triangle.begin(), triangle.end(), locked)) {
                for (auto v : triangle)
                    shared += fitted[v] - source[v];
                shared = shared / 3;
            }
            for (auto v : triangle)
                if (!locked(v))
                    fitted[v] = (fitted[v] + source[v] + shared) * .5f;
        }
        if (!needsRelaxation)
            return 1;
    }
    const auto relaxed = fitted;
    for (float scale : {.85f, .70f, .55f, .40f, .25f}) {
        Check(progress);
        for (std::size_t i = 0; i < source.size(); ++i)
            fitted[i] = source[i] + (relaxed[i] - source[i]) * scale;
        if (PreservesTriangles(source, triangles, fitted))
            return scale;
    }
    return 0;
}
} // namespace teethparams
