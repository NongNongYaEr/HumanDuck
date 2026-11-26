#pragma once

struct FusionPaletteRegion {
    headfit::Vec center, inverseRadius;
};
static_assert(sizeof(FusionPaletteRegion) == 24);

struct FusionPaletteSource {
    float collar;
    headfit::Vec neckDelta;
};
static_assert(sizeof(FusionPaletteSource) == 16);

// Rows contain absolute source shares: a component default, a shared collar default,
// and one row for each local influence volume.
class FusionPaletteField {
public:
    FusionPaletteField(const FusionPaletteSource* sources, std::uint32_t count,
        const FusionPaletteRegion* regions, std::uint32_t regionCount, const float* weights,
        const XMMATRIX& basis, float unit, bool body)
        : sources_(sources), count_(count), regions_(regions), weights_(weights), collar_(weights + count),
        basis_(basis), unit_(unit), body_(body), active_(count), neck_(count) {
        for (std::uint32_t row = 0; row < regionCount + 2; ++row) {
            const auto* values = weights + static_cast<std::size_t>(row) * count;
            float sum = 0;
            for (std::uint32_t index = 0; index < count; ++index) {
                const float share = values[index];
                if (!std::isfinite(share) || share < 0 || share > 1)
                    throw std::runtime_error("Invalid multi-source fusion share");
                active_[index] = active_[index] || share > 0;
                sum += share;
            }
            if (std::abs(sum - 1) > .0001f)
                throw std::runtime_error("Multi-source fusion shares must total 100 percent");
            if (row >= 2 && !std::equal(values, values + count, weights))
                overrides_.push_back(row - 2);
        }
        sameCollar_ = overrides_.empty() && std::equal(weights, weights + count, collar_);
        auto motion = XMVectorZero();
        for (std::uint32_t index = 0; index < count; ++index) {
            const auto& delta = sources[index].neckDelta;
            if (!std::isfinite(sources[index].collar) || !std::isfinite(delta.x) ||
                !std::isfinite(delta.y) || !std::isfinite(delta.z))
                throw std::runtime_error("Invalid multi-source fusion collar");
            neck_[index] = XMVector3TransformNormal(XMVectorSet(delta.x, delta.y, delta.z, 0),
                XMMatrixTranspose(basis_)) / unit_;
            motion += neck_[index] * collar_[index];
        }
        XMStoreFloat3(&collarMotion_, motion);
    }

    bool Uses(std::uint32_t index) const { return active_[index]; }
    XMVECTOR CollarMotion() const { return XMLoadFloat3(&collarMotion_); }

    XMVECTOR Position(const std::vector<XMVECTOR>& points, float* shares, float& fade) const {
        std::copy_n(weights_, count_, shares);
        if (!overrides_.empty()) {
            XMFLOAT3 p;
            XMStoreFloat3(&p, XMVector3TransformNormal((points[0] + points[1]) * .5f, basis_) * unit_);
            const headfit::Vec sample{p.x, p.y, p.z};
            float sum = 0;
            for (const auto index : overrides_) {
                const auto& region = regions_[index];
                const auto relative = sample - region.center;
                float x = relative.x * region.inverseRadius.x, y = relative.y * region.inverseRadius.y,
                    z = relative.z * region.inverseRadius.z;
                float weight = std::max(0.f, 1 - x * x - y * y - z * z);
                if (weight == 0)
                    continue;
                weight *= weight;
                const auto* local = weights_ + static_cast<std::size_t>(index + 2) * count_;
                for (std::uint32_t source = 0; source < count_; ++source)
                    shares[source] += (local[source] - weights_[source]) * weight;
                sum += weight;
            }
            if (sum > 1)
                for (std::uint32_t source = 0; source < count_; ++source)
                    shares[source] = weights_[source] + (shares[source] - weights_[source]) / sum;
        }

        float distance = Height(points[0], 0);
        for (std::uint32_t index = 1; index < count_; ++index)
            if (Uses(index))
                distance = std::min(distance, Height(points[index], index));
        float edge = std::clamp((distance - .004f) / .055f, 0.f, 1.f);
        fade = edge * edge * (3 - 2 * edge);
        float blend = sameCollar_ ? 1 : fade;
        auto p = points[0];
        for (std::uint32_t source = 1; source < count_; ++source) {
            const float change = (shares[source] - collar_[source]) * blend;
            shares[source] = collar_[source] + change;
            p += (points[source] - points[0]) * shares[source];
            if (!body_)
                p -= neck_[source] * change;
        }
        shares[0] = collar_[0] + (shares[0] - collar_[0]) * blend;
        return p;
    }

private:
    const FusionPaletteSource* sources_;
    std::uint32_t count_;
    const FusionPaletteRegion* regions_;
    const float* weights_;
    const float* collar_;
    const XMMATRIX& basis_;
    float unit_;
    bool body_, sameCollar_;
    std::vector<bool> active_;
    std::vector<std::uint32_t> overrides_;
    std::vector<XMVECTOR> neck_;
    XMFLOAT3 collarMotion_;

    float Height(XMVECTOR point, std::uint32_t index) const {
        float height = XMVectorGetY(XMVector3TransformNormal(point, basis_)) * unit_ - sources_[index].collar;
        return body_ ? -height : height;
    }
};
