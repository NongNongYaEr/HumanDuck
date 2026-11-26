#pragma once

#include "Math/Color.h"

// The Creator texture stores concavity in red and micro-occlusion in blue.
inline FColor HumanDuckPackCavityVisibility(uint8 Visibility)
{
    return FColor(255 - Visibility, 0, 0, 255);
}
