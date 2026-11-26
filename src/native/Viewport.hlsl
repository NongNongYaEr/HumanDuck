cbuffer Camera : register(b0) {
    row_major float4x4 viewProjection;
};

cbuffer ImportComparisonLayer : register(b5) {
    float3 importEye;
    float importDepthOffset;
    float3 importTint;
    float importOpacity;
    float importCompressDepth;
    float importGuideMask;
};

cbuffer Material : register(b1) {
    float3 viewDirection;
    float lashRoughness;
    uint viewportAppearance;
    uint viewportLighting;
    float2 lightRotation;
    uint creatorRectSourcesEnabled;
    uint creatorRectLtcEnabled;
    uint creatorLashCardSlice;
};

Texture2DArray<float4> creatorRectSourceMap : register(t28);
Texture2D<float4> creatorRectLtcMatrix : register(t29);
Texture2D<float2> creatorRectLtcAmplitude : register(t30);
Texture2DArray<float> creatorShadowDepth : register(t31);
Texture2DArray<float> creatorLashCoverage : register(t32);
Texture2D<float4> importHeadGuide : register(t33);
Texture2D<float4> importBodyGuide : register(t34);
SamplerState expressionSampler : register(s1);
SamplerState creatorRectSourceSampler : register(s2);
SamplerComparisonState creatorShadowSampler : register(s3);

cbuffer CreatorShadows : register(b4) {
    row_major float4x4 creatorShadowProjection[12];
    uint4 creatorShadowSlots[2];
    uint creatorShadowEdge;
};

uint CreatorShadowCubeFace(float3 direction) {
    float3 magnitude = abs(direction);
    if (magnitude.x >= magnitude.y && magnitude.x >= magnitude.z)
        return direction.x >= 0 ? 0 : 1;
    if (magnitude.y >= magnitude.z)
        return direction.y >= 0 ? 2 : 3;
    return direction.z >= 0 ? 4 : 5;
}

float CreatorShadowVisibility(float3 world, float3 worldX, float3 worldY, float3 lightToPoint, uint light) {
    uint slot = creatorShadowSlots[light >> 2][light & 3];
    if (slot == 0)
        return 1;
    uint slice = (slot & 0xff) - 1;
    if (slot & 0x80000000u)
        slice += CreatorShadowCubeFace(lightToPoint);
    float4 clip = mul(float4(world, 1), creatorShadowProjection[slice]);
    if (clip.w <= 0)
        return 1;
    float3 projected = clip.xyz / clip.w;
    float2 uv = .5 + float2(.5, -.5) * projected.xy;
    if (any(uv < 0) || any(uv > 1) || projected.z <= 0 || projected.z >= 1)
        return 1;
    float texel = rcp(float(creatorShadowEdge));
    float4 clipX = mul(float4(worldX, 0), creatorShadowProjection[slice]);
    float4 clipY = mul(float4(worldY, 0), creatorShadowProjection[slice]);
    float3 projectedX = (clipX.xyz - projected * clipX.w) / clip.w;
    float3 projectedY = (clipY.xyz - projected * clipY.w) / clip.w;
    float2 uvX = projectedX.xy * float2(.5, -.5);
    float2 uvY = projectedY.xy * float2(.5, -.5);
    float determinant = uvX.x * uvY.y - uvX.y * uvY.x;
    // Compare at each tap's receiver-plane depth rather than reusing the center depth on sloped surfaces.
    float2 gradient = abs(determinant) > 1e-12
        ? float2(projectedX.z * uvY.y - projectedY.z * uvX.y,
            projectedY.z * uvX.x - projectedX.z * uvY.x) / determinant : 0;
    // Move the receiver towards the emitter without moving its sampling UV. This gives a
    // stable 2.5 mm clearance even when the light's fitted near/far projection changes.
    float3 towardLight = -lightToPoint * rsqrt(max(dot(lightToPoint, lightToPoint), 1e-8));
    float4 biasedClip = clip + mul(float4(towardLight * .0025, 0), creatorShadowProjection[slice]);
    float biasedDepth = biasedClip.w > 0 ? min(projected.z, biasedClip.z / biasedClip.w) : projected.z;
    float correctionLimit = max(5 * (projected.z - biasedDepth), .001);
    float2 texelPosition = uv * creatorShadowEdge - .5;
    float2 fraction = frac(texelPosition);
    float2 firstTap = (floor(texelPosition) - .5) * texel;
    float4 weightsX = float4(1 - fraction.x, 1, 1, fraction.x);
    float4 weightsY = float4(1 - fraction.y, 1, 1, fraction.y);
    float occlusion = 0;
    [unroll] for (int y = 0; y < 4; ++y) {
        [unroll] for (int x = 0; x < 4; ++x) {
            float2 tap = clamp(firstTap + float2(x, y) * texel, .5 * texel, 1 - .5 * texel);
            // Bound deeper extrapolation while allowing a sloped receiver to move
            // towards the light by its full plane correction.
            float correction = min(dot(gradient, tap - uv), correctionLimit);
            float receiverDepth = saturate(biasedDepth + correction - .0002);
            float lit = creatorShadowDepth.SampleCmpLevelZero(creatorShadowSampler, float3(tap, slice), receiverDepth);
            occlusion += weightsX[x] * weightsY[y] * (1 - lit);
        }
    }
    return saturate(1 - occlusion / 9);
}

float3 RotatePreviewLight(float3 value) {
    return float3(value.x * lightRotation.y + value.z * lightRotation.x,
        value.y, value.z * lightRotation.y - value.x * lightRotation.x);
}

float3 PreviewKeyLight() {
    float3 key = float3(.4, .75, .65);
    if (viewportLighting == 1)
        key = float3(-.65, .55, .54);
    else if (viewportLighting == 2)
        key = float3(.36, .48, -.80);
    return normalize(RotatePreviewLight(key));
}

float PreviewDiffuse(float direct, float ambientVisibility) {
    float2 coefficients = float2(.30, .65);
    if (viewportLighting == 1)
        coefficients = float2(.54, .44);
    else if (viewportLighting == 2)
        coefficients = float2(.22, .86);
    return coefficients.x * ambientVisibility + coefficients.y * direct;
}

struct CreatorLight {
    float3 position;
    float inverseRadiusSquared;
    float3 ray;
    float outerCosine;
    float3 candela;
    float inverseConeDifference;
    float area;
    int rectangle;
};

struct CreatorRectangle {
    float3 axisU;
    float halfWidth;
    float3 axisV;
    float halfHeight;
    float barnCosine;
    float barnLength;
    int sourceSlice;
};

// BEGIN CREATOR LIGHT DATA
static const CreatorLight creatorLights[30] = {
    { float3(1.7389893, 3.0966873, 2.5239246), 0.0100000,
      float3(-0.4830384, -0.5501981, -0.6811431), 0.8386706,
      float3(39.0000000, 39.0000000, 39.0000000), 6.2043543, 0.0000000, -1 }, // Studio/KeyLight
    { float3(-3.2633726, 2.2614098, -0.3549481), 0.0297265,
      float3(0.9556777, -0.2833560, 0.0799338), 0.8386706,
      float3(7.9000001, 7.9000001, 7.9000001), 9.8988287, 0.0000000, -1 }, // Studio/BounceLight
    { float3(0.0919807, 0.3520540, 2.7475509), 0.0625000,
      float3(-0.0363294, 0.2335217, -0.9716727), 0.8660254,
      float3(9.8999996, 9.8999996, 9.8999996), 10.0099677, 0.0000000, -1 }, // Studio/FillLight
    { float3(0.0000014, 0.4788316, -0.7158319), 0.0100000,
      float3(-0.0000021, 0.2351417, -0.9719611), 0.9770987,
      float3(6.1794268, 5.4336903, 5.1357453), 43.9579014, 0.0000000, -1 }, // Split/BackgroundLight
    { float3(0.4437985, 2.0108742, 2.1846824), 0.0100000,
      float3(-0.1845143, -0.1733114, -0.9674284), 0.7193398,
      float3(1.5000000, 1.5000000, 1.5000000), 3.5630275, 0.0000000, -1 }, // Split/FillSpotLight_01
    { float3(1.2999999, 1.6000000, 0.6919745), 0.0025000,
      float3(-0.9003535, -0.4167567, 0.1252095), 0.3420201,
      float3(11.8999996, 11.8999996, 11.8999996), 1.5198034, 0.0000000, -1 }, // Split/KeySpotLight
    { float3(-1.0482048, 1.4007834, 0.9962878), 0.0100000,
      float3(0.6938507, 0.0113167, -0.7200300), 0.7193398,
      float3(0.4074233, 0.5000000, 0.3615276), 3.5630275, 0.0000000, -1 }, // Split/FillSpotLight_02
    { float3(-1.5137959, 1.6276921, 1.9539477), 0.0625000,
      float3(0.7202244, 0.4967117, -0.4843081), 0.5000000,
      float3(8.6509825, 4.9601010, 1.7784802), 2.2743161, 0.0000000, -1 }, // Fireside/FillLight_Spot
    { float3(0.3900000, 1.0700000, 0.7300000), 0.0625000,
      float3(-0.1866373, 0.4004765, -0.8970982), 0.3583679,
      float3(2.0432895, 1.5937650, 0.8030213), 2.8674753, 0.0000000, -1 }, // Fireside/KeyLight_Spot
    { float3(-1.5137959, 1.6276921, 1.9539477), 0.0100000,
      float3(0.7202275, 0.4967078, -0.4843074), 0.0000000,
      float3(1.5937996, 0.8606866, 0.3251294), 0.0000000, 0.4000000, 0 }, // Fireside/FillLight_Rect
    { float3(0.3900000, 1.0700000, 0.7300000), 0.0123457,
      float3(-0.1866079, 0.4004743, -0.8971053), 0.0000000,
      float3(3.7278732, 2.7386827, 1.4537751), 0.0000000, 0.0390000, 1 }, // Fireside/KeyLight_Rect
    { float3(-0.2856711, 1.1170230, 1.1170494), 0.0156250,
      float3(0.1050518, -0.0384044, -0.9937249), 0.3420201,
      float3(0.7347143, 1.7935259, 3.6259006), 2.3583554, 0.0000000, -1 }, // Moonlight/FillLight
    { float3(-0.6340013, 2.7919699, 0.6702711), 0.0277778,
      float3(0.1916829, -0.9671266, -0.1671043), 0.4226183,
      float3(3.0991262, 7.1254885, 15.1766390), 1.9339578, 0.0000000, -1 }, // Moonlight/KeyLight_Spot
    { float3(1.3630012, 1.4094252, -0.8734162), 0.0400000,
      float3(-0.8269848, -0.0173943, 0.5619551), 0.1736482,
      float3(0.5937085, 1.4493140, 2.9300208), 1.8917067, 0.0000000, -1 }, // Moonlight/RimLIght
    { float3(-0.6340013, 2.7919699, 0.6702711), 0.0123457,
      float3(0.1916842, -0.9671263, -0.1671044), 0.0000000,
      float3(2.3243447, 5.3441163, 11.3824792), 0.0000000, 4.2534521, 2 }, // Moonlight/KeyLight_Rect
    { float3(-2.1695567, 1.4744696, 0.2483212), 0.0100000,
      float3(0.3411880, -0.0697565, -0.9374032), 0.9659258,
      float3(25.0000000, 5.9599393, 0.0000000), 29.3477403, 0.0000000, -1 }, // Tungsten/BackgroundLight
    { float3(-0.6388166, 0.8351495, 1.7765704), 0.0625000,
      float3(0.2532209, -0.3936033, -0.8837169), 0.1994494,
      float3(8.0000000, 3.7422704, 0.3614896), 1.4049229, 0.0000000, -1 }, // Tungsten/FillLight
    { float3(1.6981130, 0.8351495, -0.8250374), 0.0625000,
      float3(-0.7984935, -0.3936033, 0.4555047), 0.1736482,
      float3(4.0000000, 1.8711352, 0.1807448), 1000.0000000, 0.0000000, -1 }, // Tungsten/RimLight
    { float3(-1.7085034, 1.7546967, 0.4193582), 0.0625000,
      float3(0.9627657, -0.0400826, -0.2673493), 0.8130039,
      float3(11.0000000, 5.1456218, 0.4970482), 10.1803724, 0.0000000, -1 }, // Tungsten/KeyLight
    { float3(0.0919779, 0.3754401, -1.3875173), 0.0156250,
      float3(-0.0363291, 0.5055409, -0.8620375), 0.9063078,
      float3(30.2969933, 30.2969933, 30.2969933), 11.0705682, 0.0000000, -1 }, // Portrait/BackgroundLight
    { float3(0.0000103, 2.2500000, 0.9551279), 0.0100000,
      float3(-0.0000856, -0.7660444, -0.6427877), 0.7193398,
      float3(1.2500000, 1.2500000, 1.2500000), 3.5630275, 0.0000000, -1 }, // Portrait/TopLight
    { float3(1.4099999, 2.2411667, 2.0600038), 0.0625000,
      float3(-0.2838025, -0.0473812, -0.9577114), 0.3907311,
      float3(25.0000000, 25.0000000, 25.0000000), 3.1607995, 0.0000000, -1 }, // Portrait/KeyLight1
    { float3(-1.3700040, 2.3420996, 1.9640227), 0.0625000,
      float3(0.3135787, -0.1146272, -0.9426182), 0.3907311,
      float3(25.0000000, 25.0000000, 25.0000000), 3.1607995, 0.0000000, -1 }, // Portrait/KeyLight2
    { float3(-2.1695570, 1.4744696, 0.2483201), 0.0100000,
      float3(0.3411880, -0.0697564, -0.9374032), 0.9659258,
      float3(25.0000000, 5.9599393, 0.0000000), 29.3477403, 0.0000000, -1 }, // RedLantern/BackgroundLight
    { float3(0.0499986, 2.1214098, 1.6393176), 0.0325305,
      float3(0.0000002, -0.4226182, -0.9063078), 0.5000000,
      float3(4.2429853, 4.1852879, 5.6844317), 2.2743161, 0.0000000, -1 }, // RedLantern/KeyLight
    { float3(0.0743812, 0.4651596, 2.2769204), 0.0625000,
      float3(-0.0363294, 0.2335217, -0.9716727), 0.7660444,
      float3(6.5000000, 6.5000000, 6.5000000), 4.2771005, 0.0000000, -1 }, // RedLantern/FillLight
    { float3(-0.1824310, 2.0764122, -0.5152977), 0.0625000,
      float3(0.1764354, -0.7842856, 0.5947829), 0.3420201,
      float3(10.0000000, 0.8865559, 0.3954624), 3.3248277, 0.0000000, -1 }, // RedLantern/RimLight_Spot
    { float3(-0.1824310, 2.0764122, -0.5152977), 0.0100000,
      float3(0.1764301, -0.7842853, 0.5947849), 0.0000000,
      float3(3.0000000, 0.2659668, 0.1186387), 0.0000000, 0.4096000, 3 }, // RedLantern/RimLight_Rect
    { float3(1.2211169, 1.1739882, 2.2770343), 0.0103182,
      float3(-0.3794803, -0.1340307, -0.9154400), 0.0000000,
      float3(23.0000000, 23.0000000, 23.0000000), 0.0000000, 1.0793580, 4 }, // TextureBooth/LGT_StrobeLeft
    { float3(-0.6753215, 1.2904308, 2.4548313), 0.0100000,
      float3(0.1965779, -0.1786484, -0.9640757), 0.0000000,
      float3(23.0000000, 23.0000000, 23.0000000), 0.0000000, 1.1286979, 5 }, // TextureBooth/LGT_StrobeRight
};
static const uint2 creatorLightRanges[8] = {
    uint2(0, 3), // Studio
    uint2(3, 7), // Split
    uint2(7, 11), // Fireside
    uint2(11, 15), // Moonlight
    uint2(15, 19), // Tungsten
    uint2(19, 23), // Portrait
    uint2(23, 28), // RedLantern
    uint2(28, 30), // TextureBooth
};
static const float3 creatorFill[8] = {
    float3(0.9300000, 0.9300000, 0.9300000), // Studio
    float3(0.0000000, 0.1319434, 0.1500000), // Split
    float3(0.0002428, 0.0190615, 0.1091449), // Fireside
    float3(0.0004856, 0.0381230, 0.2182898), // Moonlight
    float3(0.7500000, 0.2709801, 0.0000000), // Tungsten
    float3(2.8000000, 2.8000000, 2.8000000), // Portrait
    float3(0.3900000, 0.0075591, 0.0075591), // RedLantern
    float3(0.0000000, 0.0000000, 0.0000000), // TextureBooth
};
static const CreatorRectangle creatorRectangles[6] = {
    { float3(0.6376634, -0.1990335, 0.7441579), 0.2500000, float3(-0.2732357, 0.8447881, 0.4600818), 0.4000000, 0.9888308, 0.0370876, -1 }, // Fireside/FillLight_Rect
    { float3(0.9781134, -0.0098170, -0.2078409), 0.0750000, float3(0.0920418, 0.9162554, 0.3898773), 0.1300000, 0.9995524, 0.0217669, 0 }, // Fireside/KeyLight_Rect
    { float3(0.9647445, 0.2169555, -0.1489910), 0.9777927, float3(-0.1803474, 0.1326538, -0.9746167), 1.0875138, 0.0348995, 0.0786747, 1 }, // Moonlight/KeyLight_Rect
    { float3(-0.9587112, 0.0000004, 0.2843815), 0.3200000, float3(0.2230365, 0.6204004, 0.7519030), 0.3200000, 0.0348995, 0.2000000, -1 }, // RedLantern/RimLight_Rect
    { float3(0.9250166, -0.0352732, -0.3782857), 0.4542311, float3(-0.0184114, 0.9903492, -0.1373661), 0.5940577, 1.0000000, 0.0000000, 2 }, // TextureBooth/LGT_StrobeLeft
    { float3(0.9804518, 0.0442877, 0.1917103), 0.4542311, float3(-0.0084479, 0.9829157, -0.1838621), 0.6212135, 1.0000000, 0.0000000, 2 }, // TextureBooth/LGT_StrobeRight
};
// END CREATOR LIGHT DATA

struct CreatorLighting {
    float3 diffuse;
    float3 specular;
    float3 areaSpecular;
};

float3 UnitRectRay(float3 ray) {
    return ray * rsqrt(max(dot(ray, ray), 1e-12));
}

void ClipCreatorBarnDoors(CreatorRectangle rect, float3 axisU, float3 axisV, float3 planeNormal,
    inout float3 center, inout float2 halfExtent) {
    // Project the four symmetric door edges onto the emitter plane, as in UE RectLight GetRect.
    // Lengths and the two denominator floors are converted from UE centimeters to viewport meters.
    float2 local = float2(dot(axisU, center), dot(axisV, center));
    float planeDistance = dot(planeNormal, center);
    float doorDepth = rect.barnCosine * rect.barnLength;
    float depth = min(planeDistance, doorDepth);
    float spread = sqrt(saturate(1 - rect.barnCosine * rect.barnCosine)) * rect.barnLength *
        (depth / max(doorDepth, 1e-6));
    float2 facing = sign(local);
    float2 edge = halfExtent + spread;
    float2 projected = depth * (max(abs(local), edge) - edge) / max(planeDistance - depth, 1e-5);
    float2 nearEdge = clamp(-halfExtent + (projected - spread) * max(0, -facing), -halfExtent, halfExtent);
    float2 farEdge = clamp(halfExtent - (projected - spread) * max(0, facing), -halfExtent, halfExtent);
    float2 offset = .5 * (nearEdge + farEdge);
    center -= axisU * offset.x + axisV * offset.y;
    halfExtent = .5 * (farEdge - nearEdge);
}

float3 RectEdgeIrradiance(float3 first, float3 last) {
    float cosine = dot(first, last);
    float weight = (1.5708 - .175 * cosine) * rsqrt(max(1 + cosine, 1e-4));
    return cross(first, last) * weight;
}

float3 RectDiffuseRay(float3 toLight, float3 width, float3 height, float3 centerRay) {
    float3 a = UnitRectRay(toLight - width - height);
    float3 b = UnitRectRay(toLight + width - height);
    float3 c = UnitRectRay(toLight + width + height);
    float3 d = UnitRectRay(toLight - width + height);
    float3 irradiance = RectEdgeIrradiance(a, b) + RectEdgeIrradiance(b, c) +
        RectEdgeIrradiance(c, d) + RectEdgeIrradiance(d, a);
    float facing = dot(irradiance, toLight);
    return abs(facing) > 1e-8 ? UnitRectRay(facing < 0 ? -irradiance : irradiance) : centerRay;
}

float3 SampleCreatorRectSource(CreatorRectangle rect, float3 toLight, float3 planeNormal,
    float3 axisU, float3 axisV, float3 ray) {
    // Project onto the full emitter. A cropped diffuse ray must still use the original texture coordinates.
    ray += planeNormal * saturate(.001 - dot(planeNormal, ray));
    float denominator = dot(planeNormal, ray);
    float distance = dot(planeNormal, toLight) / max(denominator, 1e-5);
    if (denominator <= 1e-5 || distance <= 1e-5 || !isfinite(distance))
        return 1;

    float3 fromCenter = ray * distance - toLight;
    float2 halfExtent = float2(rect.halfWidth, rect.halfHeight);
    float2 uv = .5 + float2(.5, -.5) * float2(dot(fromCenter, axisU), dot(fromCenter, axisV)) / halfExtent;
    // The local 256-pixel atlas slices stop at 2×2. Clamp to the coarser trilinear footprint.
    float mip = clamp(log2(distance * rsqrt(halfExtent.x * halfExtent.y)) + 6, 0, 7);
    float border = exp2(ceil(mip)) / 512;
    uv = clamp(uv, border, 1 - border);
    return creatorRectSourceMap.SampleLevel(creatorRectSourceSampler, float3(uv, rect.sourceSlice), mip).rgb;
}

float3 RectLtcEdge(float3 first, float3 last) {
    float cosine = clamp(dot(first, last), -1, 1);
    float magnitude = abs(cosine);
    float weight = (.8543985 + (.4965155 + .0145206 * magnitude) * magnitude) /
        (3.417594 + (4.1616724 + magnitude) * magnitude);
    if (cosine <= 0)
        weight = .5 * rsqrt(max(1 - cosine * cosine, 1e-4)) - weight;
    return cross(first, last) * weight;
}

bool EvaluateRectLtc(float3 center, float3 u, float3 v, float3 normal, float3 view,
    float roughness, float3 f0, out float3 meanRay, out float3 specular) {
    meanRay = 0;
    specular = 0;
    if (dot(u, u) == 0 || dot(v, v) == 0)
        return true;

    float noV = saturate(abs(dot(normal, view)) + 1e-5);
    float2 uv = (float2(saturate(roughness), sqrt(1 - noV)) * 63 + .5) / 64;
    float4 coefficients = creatorRectLtcMatrix.SampleLevel(creatorRectSourceSampler, uv, 0);
    float det = coefficients.x * coefficients.w - coefficients.y * coefficients.z;
    if (abs(det) < 1e-8)
        return false;

    float3 projectedView = view - normal * dot(normal, view);
    if (dot(projectedView, projectedView) < 1e-10)
        projectedView = cross(abs(normal.y) < .9 ? float3(0, 1, 0) : float3(1, 0, 0), normal);
    float3 tangent = UnitRectRay(projectedView);
    float3 bitangent = cross(normal, tangent);
    float3x3 tangentBasis = float3x3(tangent, bitangent, normal);
    float3x3 ltc = float3x3(coefficients.x, 0, coefficients.z, 0, 1, 0, coefficients.y, 0, coefficients.w);
    float3x3 transform = mul(ltc, tangentBasis);
    float3 a = UnitRectRay(mul(transform, center - u - v));
    float3 b = UnitRectRay(mul(transform, center + u - v));
    float3 c = UnitRectRay(mul(transform, center + u + v));
    float3 d = UnitRectRay(mul(transform, center - u + v));
    float3 vectorIrradiance = RectLtcEdge(a, b) + RectLtcEdge(b, c) + RectLtcEdge(c, d) + RectLtcEdge(d, a);
    float irradiance = length(vectorIrradiance);
    if (irradiance < 1e-8)
        return true;

    float3 local = vectorIrradiance / irradiance;
    float sine = sqrt(irradiance);
    float horizon = max(0, sine + local.z);
    float cosine = local.z >= sine ? local.z : horizon * horizon / (4 * sine);
    meanRay = tangent * ((coefficients.w * local.x - coefficients.z * local.z) / det) + bitangent * local.y +
        normal * ((-coefficients.y * local.x + coefficients.x * local.z) / det);
    float2 amplitude = creatorRectLtcAmplitude.SampleLevel(creatorRectSourceSampler, uv, 0);
    float3 f90 = saturate(50 * f0);
    specular = max(0, irradiance * cosine) * (f90 * amplitude.y + (amplitude.x - amplitude.y) * f0);
    return true;
}

CreatorLighting EvaluateCreatorLighting(float3 world, float3 normal, float exponent, float ambientVisibility,
    bool areaGloss, float roughness, float3 f0) {
    uint preset = viewportLighting - 3;
    uint2 lights = creatorLightRanges[preset];
    CreatorLighting result;
    // Fixed local exposure across the entire gallery. These gains convert the low-frequency fill
    // and authored candelas to the offline preview's linear output, independent of the chosen preset.
    result.diffuse = (.025 + .16 * creatorFill[preset]) * ambientVisibility;
    result.specular = 0;
    result.areaSpecular = 0;
    float3 towardsCamera = normalize(viewDirection);
    float3 worldX = ddx(world), worldY = ddy(world);
    [loop] for (uint index = lights.x; index < lights.y; ++index) {
        CreatorLight light = creatorLights[index];
        float3 toLight = RotatePreviewLight(light.position) - world;
        float distanceSquared = max(dot(toLight, toLight), .001);
        float3 direction = toLight * rsqrt(distanceSquared);
        float radial = distanceSquared * light.inverseRadiusSquared;
        radial = saturate(1 - radial * radial);
        float3 ray = RotatePreviewLight(light.ray);
        float emission = dot(-direction, ray);
        float shape = light.inverseConeDifference > 0
            ? saturate((emission - light.outerCosine) * light.inverseConeDifference)
            : saturate(emission);
        // Approximate finite area by a distance floor derived from the authored rectangular area.
        float3 incident = light.candela * (.30 * radial * radial * shape * shape /
            max(distanceSquared, max(.025, light.area / 3.14159265)));
        float lambert = saturate(dot(normal, direction));
        float3 diffuseSource = 1, specularSource = 1;
        float3 areaSpecular = 0;
        bool integratedSpecular = false;
        bool useLtc = creatorRectLtcEnabled && areaGloss && radial > 0;
        [branch] if (light.rectangle >= 0 && (lambert > 0 || useLtc) && shape > 0) {
            CreatorRectangle rect = creatorRectangles[light.rectangle];
            float3 axisU = RotatePreviewLight(rect.axisU);
            float3 axisV = RotatePreviewLight(rect.axisV);
            float3 visibleCenter = toLight;
            float2 visibleExtent = float2(rect.halfWidth, rect.halfHeight);
            [branch] if (rect.barnLength > 0 && rect.barnCosine > .035) {
                ClipCreatorBarnDoors(rect, axisU, axisV, -ray, visibleCenter, visibleExtent);
                float2 fraction = visibleExtent / float2(rect.halfWidth, rect.halfHeight);
                // Apply occluded area to the local distance-based illumination model.
                incident *= saturate(fraction.x * fraction.y);
            }
            bool textured = creatorRectSourcesEnabled && rect.sourceSlice >= 0;
            [branch] if (textured && lambert > 0) {
                float3 diffuseRay = RectDiffuseRay(visibleCenter, axisU * visibleExtent.x, axisV * visibleExtent.y, direction);
                diffuseSource = SampleCreatorRectSource(rect, toLight, -ray, axisU, axisV, diffuseRay);
            }
            [branch] if (useLtc) {
                float3 meanRay, response;
                integratedSpecular = EvaluateRectLtc(visibleCenter, axisU * visibleExtent.x, axisV * visibleExtent.y,
                    normal, towardsCamera, roughness, f0, meanRay, response);
                if (integratedSpecular && any(response > 0)) {
                    if (textured)
                        response *= SampleCreatorRectSource(rect, toLight, -ray, axisU, axisV, meanRay);
                    // LTC includes solid angle and Fresnel. Retain the local exposure and falloff outside it.
                    areaSpecular = light.candela * (.30 * radial * radial * shape * shape * 2 / light.area) * response;
                }
            }
            [branch] if (!integratedSpecular && textured && exponent > 0 && lambert > 0)
                specularSource = SampleCreatorRectSource(rect, toLight, -ray, axisU, axisV, reflect(-towardsCamera, normal));
        }
        [branch] if (creatorShadowEdge && shape > 0 && radial > 0 && (lambert > 0 || integratedSpecular)) {
            float visibility = CreatorShadowVisibility(world, worldX, worldY, -toLight, index - lights.x);
            incident *= visibility;
            areaSpecular *= visibility;
        }
        result.areaSpecular += areaSpecular;
        result.diffuse += (incident * lambert) * diffuseSource;
        if (!integratedSpecular && exponent > 0 && lambert > 0) {
            float3 halfVector = normalize(towardsCamera + direction);
            result.specular += (incident * lambert * pow(saturate(dot(normal, halfVector)), exponent)) * specularSource;
        }
    }
    return result;
}

float3 DisplayColor(float3 linearColor) {
    linearColor = saturate(linearColor);
    return lerp(12.92 * linearColor, 1.055 * pow(linearColor, 1.0 / 2.4) - .055, step(.0031308, linearColor));
}

struct Vertex {
    float3 position : POSITION;
    float3 normal : NORMAL;
    float3 color : COLOR;
};

struct Pixel {
    float4 position : SV_Position;
    float3 normal : NORMAL;
    float3 color : COLOR;
    float3 world : TEXCOORD0;
};

Pixel VertexMain(Vertex vertex) {
    Pixel output;
    output.position = mul(float4(vertex.position, 1), viewProjection);
    output.normal = vertex.normal;
    output.color = vertex.color;
    output.world = vertex.position;
    return output;
}

Pixel VertexImportMatcap(Vertex vertex) {
    Pixel output = VertexMain(vertex);
    if (importDepthOffset != 0 && output.position.w > 0 && output.position.z >= 0 && output.position.z <= output.position.w) {
        float depth;
        if (importCompressDepth) {
            // Keep relative source depth when the requested one-metre shift would cross a clip plane.
            float originalDepth = output.position.z / output.position.w;
            depth = originalDepth * .002 + (importDepthOffset < 0 ? 0 : .99799994);
        } else {
            float3 ray = normalize(vertex.position - importEye);
            float4 shifted = mul(float4(vertex.position + ray * importDepthOffset, 1), viewProjection);
            depth = shifted.w > .000001 ? clamp(shifted.z / shifted.w, 0, .99999994) : 0;
        }
        output.position.z = depth * output.position.w;
    }
    return output;
}

void ClipImportCoverage(float2 position) {
    // The stock graph uses DitherTemporalAA. Use one stable coverage phase for repeatable offline inspection.
    const uint rank[16] = {0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5};
    uint2 tile = uint2(position) & 3;
    clip(importOpacity - (rank[tile.x + 4 * tile.y] + .5) / 16);
}

float4 ImportMatcapColor(float3 normal, float3 world, float3 tint) {
    float facing = saturate(dot(normalize(normal), normalize(importEye - world)));
    float3 color = tint * facing + .1 * pow(facing, 32);
    return float4(DisplayColor(color), 1);
}

float4 PixelImportMatcap(Pixel pixel) : SV_Target {
    ClipImportCoverage(pixel.position.xy);
    return ImportMatcapColor(pixel.normal, pixel.world, importTint);
}

struct ImportGuideVertex {
    float3 position : POSITION;
    float3 normal : NORMAL;
    float3 color : COLOR;
    float3 uvRegion : TEXCOORD0;
};

struct ImportGuidePixel {
    float4 position : SV_Position;
    float3 normal : NORMAL;
    float3 world : TEXCOORD0;
    float2 uv : TEXCOORD1;
    nointerpolation uint region : TEXCOORD2;
};

ImportGuidePixel VertexImportGuide(ImportGuideVertex vertex) {
    Vertex plain;
    plain.position = vertex.position;
    plain.normal = vertex.normal;
    plain.color = vertex.color;
    Pixel base = VertexImportMatcap(plain);
    ImportGuidePixel result;
    result.position = base.position;
    result.normal = base.normal;
    result.world = base.world;
    result.uv = float2(vertex.uvRegion.x, 1 - vertex.uvRegion.y);
    result.region = uint(vertex.uvRegion.z);
    return result;
}

float4 PixelImportGuide(ImportGuidePixel pixel) : SV_Target {
    float3 tint = importTint;
    if ((uint(importGuideMask) & pixel.region) != 0)
        tint = pixel.region == 1 ? importHeadGuide.Sample(expressionSampler, pixel.uv).rgb :
            importBodyGuide.Sample(expressionSampler, pixel.uv).rgb;
    ClipImportCoverage(pixel.position.xy);
    return ImportMatcapColor(pixel.normal, pixel.world, tint);
}

float4 PixelMain(Pixel pixel) : SV_Target {
    float3 normal = normalize(pixel.normal);
    if (viewportAppearance == 3)
        return float4(DisplayColor(pixel.color), 1);
    if (viewportAppearance == 4 || viewportAppearance == 8)
        return float4(.5 + .5 * normal, 1);
    float3 color = viewportAppearance == 0 ? pixel.color : float3(0.39, 0.43, 0.48);
    if (viewportAppearance == 6 || viewportAppearance == 7)
        return float4(DisplayColor(color), 1);
    [branch] if (viewportLighting >= 3) {
        float reflectance = lerp(.04, .009, lashRoughness);
        CreatorLighting lighting = EvaluateCreatorLighting(pixel.world, normal,
            lashRoughness >= 0 ? lerp(56, 7, lashRoughness) : 0, 1, lashRoughness >= 0, lashRoughness, reflectance);
        float3 specular = lashRoughness >= 0 ? reflectance * lighting.specular : 0;
        float3 shaded = color * lighting.diffuse + specular;
        if (creatorRectLtcEnabled)
            shaded += lighting.areaSpecular;
        return float4(DisplayColor(shaded), 1);
    }
    float3 keyLight = PreviewKeyLight();
    float light = saturate(dot(normal, keyLight));
    float3 shaded = color * PreviewDiffuse(light, 1);
    if (lashRoughness >= 0) {
        float3 halfVector = normalize(normalize(viewDirection) + keyLight);
        float gloss = pow(saturate(dot(normal, halfVector)), lerp(56, 7, lashRoughness));
        shaded += gloss * lerp(0.04, 0.009, lashRoughness) * light;
    }
    return float4(DisplayColor(shaded), 1);
}

float4 PixelWireMain(Pixel pixel) : SV_Target {
    if (viewportAppearance == 5)
        return float4(.74, .84, .89, 1);
    return float4(PixelMain(pixel).rgb * 0.68, 1);
}

float4 VertexGuideMain(float3 position : POSITION) : SV_Position {
    return mul(float4(position, 1), viewProjection);
}

float4 PixelGuideMain() : SV_Target {
    return float4(0.20, 0.91, 0.96, 1);
}

struct BonePixel {
    float4 position : SV_Position;
    float4 color : COLOR;
};

BonePixel VertexBoneMain(float3 position : POSITION, float4 color : COLOR) {
    BonePixel result;
    result.position = mul(float4(position, 1), viewProjection);
    result.color = color;
    return result;
}

float4 PixelBoneMain(BonePixel pixel) : SV_Target {
    return pixel.color;
}

cbuffer SurfaceMaterial : register(b2) {
    float4 look[28];
};

Texture2D faceBaseColor : register(t0);
Texture2D faceNormal : register(t1);
Texture2D faceRoughness : register(t2);
Texture2D bodyBaseColor : register(t3);
Texture2D bodyNormal : register(t4);
Texture2D bodyRoughness : register(t5);
Texture2D faceColorDeltas[3] : register(t6);
Texture2D faceNormalDeltas[3] : register(t9);
Texture2D faceExpressionMasks[10] : register(t12);
Texture2D faceCavity : register(t22);
Texture2D bodyCavity : register(t23);
Texture2D skinMicroNormal : register(t24);
Texture2D skinAccentMaskOne : register(t25);
Texture2D skinAccentMaskTwo : register(t26);
Texture2D skinMicroCavity : register(t27);
Texture2D nativeOutfitBaseColor : register(t35);
SamplerState materialSampler : register(s0);

cbuffer ExpressionMaterial : register(b3) {
    float4 expressionWeights[11];
};

struct SurfaceVertex {
    float3 position : POSITION;
    float3 normal : NORMAL;
    float3 color : COLOR;
    float2 uv : TEXCOORD0;
    float3 rest : TEXCOORD1;
};

struct SurfacePixel {
    float4 position : SV_Position;
    float3 normal : NORMAL;
    float3 color : COLOR;
    float2 uv : TEXCOORD0;
    float3 rest : TEXCOORD1;
    float3 world : TEXCOORD2;
    float2 microProjection : TEXCOORD3;
};

SurfacePixel VertexSurfaceMain(SurfaceVertex vertex) {
    SurfacePixel output;
    output.position = mul(float4(vertex.position, 1), viewProjection);
    output.normal = vertex.normal;
    output.color = vertex.color;
    output.uv = vertex.uv;
    output.rest = vertex.rest;
    output.world = vertex.position;
    output.microProjection = float2(output.position.w,
        length(float3(viewProjection[0].x, viewProjection[1].x, viewProjection[2].x)));
    return output;
}

float Luma(float3 rgb) { return dot(rgb, float3(.2126, .7152, .0722)); }

float Hash(float2 p) {
    float3 q = frac(float3(p.xyx) * .1031);
    q += dot(q, q.yzx + 33.33);
    return frac((q.x + q.y) * q.z);
}

float Grain(float2 uv, float scale, float seed) {
    float2 p = uv * scale;
    float2 i = floor(p);
    float2 f = frac(p);
    f = f * f * (3 - 2 * f);
    i += seed;
    float a = lerp(Hash(i), Hash(i + float2(1, 0)), f.x);
    float b = lerp(Hash(i + float2(0, 1)), Hash(i + 1), f.x);
    return (lerp(a, b, f.y) - .5) * (1 - smoothstep(.25, 1.5, length(fwidth(p))));
}

float Ellipse(float2 p, float2 radius, float inner) {
    return 1 - smoothstep(inner, 1, length(p / radius));
}

float Feature(float3 p, float3 center, float3 radius) {
    return 1 - smoothstep(.20, 1, length((p - center) / radius));
}

void BlendLayer(inout float3 color, inout float roughness, inout float metalness,
    float3 layer, float coverage, float rough, float metal) {
    color = lerp(color, layer, coverage);
    roughness = lerp(roughness, rough, coverage);
    metalness = lerp(metalness, metal, coverage);
}

float3 Accents(float3 color, float3 p) {
    float3 forehead = look[19].xyz;
    float3 leftEye = look[20].xyz, rightEye = look[21].xyz;
    float3 leftCheek = look[24].xyz, rightCheek = look[25].xyz;
    float weights[8] = {
        smoothstep(forehead.y + .04, forehead.y + .46, p.y),
        Feature(p, forehead, float3(.62, .37, .47)),
        Feature(p, look[22].xyz, float3(.30, .41, .52)),
        max(Feature(p, leftEye - float3(0, .17, 0), float3(.35, .24, .41)),
            Feature(p, rightEye - float3(0, .17, 0), float3(.35, .24, .41))),
        max(Feature(p, leftCheek, float3(.43, .39, .50)), Feature(p, rightCheek, float3(.43, .39, .50))),
        Feature(p, look[23].xyz, float3(.43, .15, .34)),
        Feature(p, look[26].xyz, float3(.44, .36, .45)),
        smoothstep(.94, 1.20, abs(p.x)) * Ellipse(p.yz + float2(.21, .60), float2(.66, .65), .52)
    };
    float3 adjustment = 0;
    [unroll] for (int i = 0; i < 8; ++i)
        adjustment += (look[11 + i].xyz - .5) * weights[i];
    color = lerp(Luma(color).xxx, color, max(0, 1 + adjustment.y));
    return color * max(.2, 1 + adjustment.z * .65) + adjustment.x * float3(.14, -.031, -.018);
}

float3 AccentAdjustment(float3 original, float3 sliders) {
    float saturation = lerp(.6, 1.4, sliders.y);
    float redness = lerp(.5, 1.5, sliders.x);
    float lightness = lerp(.8, 1.2, sliders.z);
    return saturate(float3(original.x * lightness, .5 + (original.y - .5) * saturation,
        .5 + (original.z - .5) * saturation * redness));
}

float3 AuthoredAccents(float3 color, float2 uv) {
    float4 first = skinAccentMaskOne.Sample(expressionSampler, uv);
    float4 second = skinAccentMaskTwo.Sample(expressionSampler, uv);
    float luma = dot(color, float3(.299, .587, .114));
    float3 original = float3(luma, .5 + (color.b - luma) * .564, .5 + (color.r - luma) * .713);
    // Each region transforms the original color. Sequential blends preserve authored overlap order.
    float3 result = lerp(original, AccentAdjustment(original, look[15].xyz), first.r); // cheeks
    result = lerp(result, AccentAdjustment(original, look[17].xyz), first.g); // chin
    result = lerp(result, AccentAdjustment(original, look[18].xyz), first.b); // ears
    result = lerp(result, AccentAdjustment(original, look[12].xyz), first.a); // forehead
    result = lerp(result, AccentAdjustment(original, look[16].xyz), second.r); // lips
    result = lerp(result, AccentAdjustment(original, look[14].xyz), second.g); // under-eye
    result = lerp(result, AccentAdjustment(original, look[13].xyz), second.b); // nose
    result = lerp(result, AccentAdjustment(original, look[11].xyz), second.a); // scalp
    float2 chroma = result.yz - .5;
    return saturate(result.x + float3(1.402 * chroma.y, -dot(chroma, float2(.34414, .71414)), 1.772 * chroma.x));
}

float2 EyeMakeupMask(float3 p, float3 center, float side, int style) {
    float3 q = p - center;
    float x = q.x * side;
    float t = saturate(abs(x) / .27);
    float arch = .095 * (1 - t * t) - .022 * t;
    float front = smoothstep(-.22, -.07, q.z);
    float wing = style == 4 ? .13 : (style == 7 || style == 8 ? .08 : .022);
    float outer = smoothstep(.20, .28, x);
    float span = 1 - smoothstep(.25 + wing * outer, .30 + wing * outer, abs(x));
    float lineY = arch + outer * wing * .56;
    float width = style == 8 ? .043 : (style == 5 || style == 6 ? .030 : .018);
    float upper = 1 - smoothstep(width * .36, width, abs(q.y - lineY));
    float lower = (style == 3 || style == 5 || style == 6 || style == 7)
        ? 1 - smoothstep(.008, width, abs(q.y + arch * .72 + .028)) : 0;
    float shadowWidth = (style == 2 || style == 6) ? .21 : (style == 5 ? .15 : .085);
    float shadow = Ellipse(float2(x - .020, q.y - .12), float2(.36, shadowWidth), .20);
    if (style == 7)
        upper = max(upper, .8 * (1 - smoothstep(.004, .015, abs(q.y - lineY - .058))));
    return float2(shadow * .85, max(upper, lower) * span) * front;
}

float BlushMask(float3 p, float3 center, float side, int style) {
    float3 q = p - center;
    float x = q.x * side - .045;
    float lift = style == 3 ? -.085 : (style == 4 ? .14 : .015);
    float slope = style == 1 ? .47 : (style == 4 ? .23 : -.08);
    float2 size = style == 2 ? float2(.35, .23) : float2(.43, .19);
    return Ellipse(float2(x, q.y - lift - slope * x), size, .10) * smoothstep(-.26, -.065, q.z);
}

float LipMask(float3 p, int style) {
    float3 q = p - look[23].xyz;
    float width = style == 1 ? .36 : (style == 2 ? .43 : .38);
    float height = style == 1 ? .098 : .115;
    float cupid = style == 3 ? .026 * exp(-abs(q.x) * 23) : 0;
    return Ellipse(float2(q.x, q.y + .018 + cupid), float2(width, height), .73) * smoothstep(-.24, -.045, q.z);
}

void FaceLook(SurfacePixel pixel, float2 imageUv, bool authoredAccents, inout float3 color, inout float roughness, inout float metalness) {
    float3 p = pixel.rest;
    [branch] if (authoredAccents)
        color = AuthoredAccents(color, imageUv);
    else
        color = Accents(color, p);
    float detail = look[0].z;
    float variation = Grain(pixel.uv, 190 + detail * 67, detail * 89 + 4);
    color *= 1 + variation * (.014 + detail * .011);
    roughness += variation * (.09 + detail * .018);

    if (look[9].w > .5) {
        float2 uv = pixel.uv * (69 + look[9].w * 13);
        float2 cell = floor(uv);
        float rand = Hash(cell + look[9].w * 31);
        float2 jitter = float2(Hash(cell + 17), Hash(cell + 53)) * .54 + .23;
        float freckle = (1 - smoothstep(.09, .14 + rand * .16, length(frac(uv) - jitter))) *
            step(1 - look[10].x * .68, rand) * (1 - smoothstep(.18, 1, length(fwidth(uv))));
        float3 nose = look[22].xyz;
        float mask = Ellipse((p - nose).xy - float2(0, .15),
            float2(.78 + look[9].w * .10, .29 + look[9].w * .044), .25) * smoothstep(-1.08, -.24, p.z - nose.z);
        float3 tint = lerp(float3(.17, .081, .040), float3(.46, .13, .050), look[10].w);
        tint = lerp(Luma(tint).xxx, tint, look[10].z);
        color = lerp(color, tint * max(.40, Luma(color)), freckle * mask * look[10].y);
    }

    if (look[3].z > .5) {
        float front = smoothstep(-.72, -.12, p.z) * smoothstep(look[26].y - .11, look[26].y + .33, p.y);
        BlendLayer(color, roughness, metalness, look[2].xyz, look[2].w * front, look[3].x, 0);
        float3 low = float3(0, .19, 0);
        float cover = max(Feature(p, look[20].xyz - low, float3(.36, .28, .42)),
            Feature(p, look[21].xyz - low, float3(.36, .28, .42)));
        color = lerp(color, lerp(look[2].xyz, 1, .13), cover * look[3].y * .67);
    }
    int eyeStyle = int(look[5].w);
    if (eyeStyle > 0) {
        float2 mask = max(EyeMakeupMask(p, look[20].xyz, sign(look[20].x), eyeStyle),
            EyeMakeupMask(p, look[21].xyz, sign(look[21].x), eyeStyle));
        BlendLayer(color, roughness, metalness, look[4].xyz, look[4].w * mask.x, look[6].x, look[6].y);
        BlendLayer(color, roughness, metalness, look[5].xyz, look[4].w * mask.y, look[6].x, look[6].y);
    }
    int blushStyle = int(look[6].z);
    if (blushStyle > 0) {
        float blush = max(BlushMask(p, look[24].xyz, sign(look[24].x), blushStyle),
            BlushMask(p, look[25].xyz, sign(look[25].x), blushStyle));
        BlendLayer(color, roughness, metalness, look[7].xyz, blush * look[7].w * .75, look[9].x, 0);
    }
    int lipStyle = int(look[6].w);
    if (lipStyle > 0)
        BlendLayer(color, roughness, metalness, look[8].xyz, LipMask(p, lipStyle) * look[8].w, look[9].y, look[9].z);
}

void BodyLook(SurfacePixel pixel, inout float3 color, inout float roughness, inout float metalness) {
    float3 p = pixel.rest;
    float detail = look[0].z;
    float grain = Grain(pixel.uv, 155 + detail * 64, detail * 71);
    color *= 1 + grain * (.015 + detail * .012);
    roughness += grain * (.08 + detail * .02);
    float hand = smoothstep(look[11].x * .75, look[11].x * .94, abs(p.x));
    float palm = hand * smoothstep(look[11].y, look[11].y + .027, p.z);
    float cavities = abs(Grain(pixel.uv, 96, 37));
    color = lerp(color, lerp(color * 1.15, float3(.63, .34, .25), look[2].y * .45), palm * look[2].x);
    color *= 1 - palm * cavities * look[2].z;
    float fingers = smoothstep(look[11].x * .944, look[11].x * .985, abs(p.x)) *
        (1 - smoothstep(look[11].y - .010, look[11].y + .010, p.z));
    float toes = smoothstep(.006, .015, p.y) * (1 - smoothstep(.029, .041, p.y)) *
        smoothstep(look[11].z - .021, look[11].z - .006, p.z);
    BlendLayer(color, roughness, metalness, look[3].xyz, fingers * look[3].w, look[5].x, look[5].y);
    BlendLayer(color, roughness, metalness, look[4].xyz, toes * look[4].w, look[5].z, look[5].w);
}

float3 EyeLook(float3 p, out float cornea) {
    float pattern = look[0].y;
    float r = length(p.xy);
    float angle = atan2(p.y, p.x + 1e-6) + look[0].z;
    float irisR = .53 * look[6].w / .165;
    float u = saturate(r / max(.3, irisR));
    float silhouette = 1 - smoothstep(irisR - .032, irisR + .028, r);
    float facing = smoothstep(.30, .55, p.z);
    float strands = .53 + .26 * sin(angle * (34 + 6 * pattern) + u * 11 + sin(angle * (13 + pattern) - u * 14)) +
        .17 * sin(angle * (73 + 7 * pattern) - u * (14 + pattern * .7));
    strands = lerp(.53, strands, 1 - smoothstep(.011, .075, fwidth(angle)));
    float structural = sin(angle * (12 + pattern) + u * 4) * .14;
    float blend = smoothstep(look[1].w - look[2].w * .37 - .015, look[1].w + look[2].w * .37 + .015,
        u + structural * look[0].w);
    float3 iris = lerp(look[1].xyz, look[2].xyz, blend);
    iris = max(0, lerp(Luma(iris).xxx, iris, look[3].w)) * look[3].xyz;
    iris *= .72 + strands * (.55 - .24 * look[5].y);
    float ringSoftness = max(.002, look[5].x);
    float ring = smoothstep(look[4].w - ringSoftness, look[4].w + ringSoftness, u);
    iris = lerp(iris, iris * .34 + look[4].xyz * .62, ring * .84);
    float pupilR = .178 * look[5].z;
    float pupilSoft = .008 + look[5].w * .054 + length(fwidth(p.xy)) * .4;
    iris = lerp(float3(.005, .004, .004), iris, smoothstep(pupilR - pupilSoft, pupilR + pupilSoft, r));

    float veinsAngle = atan2(p.y, p.x + 1e-6) + look[7].w;
    float vein = pow(saturate(1 - abs(sin(veinsAngle * 11 + sin(veinsAngle * 7 + r * 17) * .52))), 15);
    vein *= smoothstep(.85 - look[9].z * .65, 1, r) * look[9].y * .18;
    float3 sclera = look[7].xyz * float3(.72, .68, .65);
    float limbus = 1 - smoothstep(0, max(.02, look[9].x), abs(r - irisR));
    sclera *= lerp(float3(1, 1, 1), look[6].xyz, limbus * .48);
    float spread = 1 - smoothstep(0, max(.03, look[8].w), abs(p.z - .45));
    sclera *= lerp(float3(1, 1, 1), look[8].xyz, spread * .48);
    sclera = lerp(sclera, float3(.46, .14, .14), saturate(vein));
    if (look[9].w > .5) {
        // Fade the exposed sclera toward the upper lid and both corners.
        float upperLid = smoothstep(.03, .53, p.y);
        float corner = smoothstep(.40, .94, abs(p.x));
        sclera *= (1 - .25 * upperLid) * (1 - .18 * corner);
    }
    cornea = silhouette * facing;
    return lerp(sclera, iris, cornea);
}

float3 MappedNormal(float3 normal, float3 world, float2 uv, float3 mapped) {
    float2 dx = ddx(uv), dy = ddy(uv);
    float3 px = ddx(world), py = ddy(world);
    float determinant = dx.x * dy.y - dx.y * dy.x;
    if (abs(determinant) < 1e-14)
        return normal;
    float handedness = determinant < 0 ? -1 : 1;
    float3 tangent = (px * dy.y - py * dx.y) * handedness;
    tangent -= normal * dot(normal, tangent);
    if (dot(tangent, tangent) < 1e-20)
        return normal;
    tangent = normalize(tangent);
    float3 bitangent = cross(normal, tangent);
    float3 alongV = (py * dx.x - px * dy.x) * handedness;
    bitangent *= dot(bitangent, alongV) < 0 ? -1 : 1;
    float3 direction = mapped.x * tangent + mapped.y * bitangent + mapped.z * normal;
    return dot(direction, direction) > 1e-6 ? normalize(direction) : normal;
}

float ExpressionWeight(Texture2D mask, float4 weights, float2 uv) {
    [branch] if (dot(weights, 1.0) > 0.00001)
        return dot(mask.Sample(expressionSampler, uv), weights);
    return 0;
}

float3 FaceExpressionWeights(float2 uv, int slots) {
    float3 weight = 0;
    [branch] if (slots & 9) {
        weight.x = ExpressionWeight(faceExpressionMasks[0], expressionWeights[0], uv) +
            ExpressionWeight(faceExpressionMasks[1], expressionWeights[1], uv) +
            ExpressionWeight(faceExpressionMasks[2], expressionWeights[2], uv) +
            ExpressionWeight(faceExpressionMasks[9], expressionWeights[9], uv) +
            ExpressionWeight(faceExpressionMasks[3], expressionWeights[3], uv);
    }
    [branch] if (slots & 18) {
        weight.y = ExpressionWeight(faceExpressionMasks[4], expressionWeights[4], uv) +
            ExpressionWeight(faceExpressionMasks[5], expressionWeights[5], uv) +
            ExpressionWeight(faceExpressionMasks[6], expressionWeights[6], uv);
    }
    [branch] if (slots & 36) {
        weight.z = ExpressionWeight(faceExpressionMasks[7], expressionWeights[7], uv) +
            ExpressionWeight(faceExpressionMasks[8], expressionWeights[8], uv) +
            ExpressionWeight(faceExpressionMasks[9], expressionWeights[10], uv);
    }
    return weight;
}

float3 ExpressionColorDifference(Texture2D delta, float2 uv, float3 linearBase, float3 srgbBase) {
    float3 encoded = srgbBase + (delta.Sample(expressionSampler, uv).rgb - 0.5) * 0.5;
    float3 high = pow(max((encoded + 0.055) / 1.055, 0), 2.4);
    return lerp(encoded / 12.92, high, step(0.04045, encoded)) - linearBase;
}

void ApplyFaceExpression(float2 uv, int slots, inout float3 color, inout float3 tangentNormal) {
    float3 weights = FaceExpressionWeights(uv, slots);
    if (slots & 7) {
        float3 baseColor = color;
        float3 srgb = lerp(12.92 * color, 1.055 * pow(max(color, 0), 1.0 / 2.4) - 0.055,
            step(0.0031308, color));
        [branch] if (slots & 1)
            color += weights.x * ExpressionColorDifference(faceColorDeltas[0], uv, baseColor, srgb);
        [branch] if (slots & 2)
            color += weights.y * ExpressionColorDifference(faceColorDeltas[1], uv, baseColor, srgb);
        [branch] if (slots & 4)
            color += weights.z * ExpressionColorDifference(faceColorDeltas[2], uv, baseColor, srgb);
    }
    [branch] if (slots & 8)
        tangentNormal += weights.x * (4 * faceNormalDeltas[0].Sample(expressionSampler, uv).rgb - 2);
    [branch] if (slots & 16)
        tangentNormal += weights.y * (4 * faceNormalDeltas[1].Sample(expressionSampler, uv).rgb - 2);
    [branch] if (slots & 32)
        tangentNormal += weights.z * (4 * faceNormalDeltas[2].Sample(expressionSampler, uv).rgb - 2);
}

float SkinMicroRulerGate(float2 projection) {
    // Clip W is forward depth in meters. The first projection column has the horizontal cotangent length.
    float viewDepthCm = projection.x * 100;
    return saturate((projection.y / max(viewDepthCm, .0001) + .05) / .55);
}

float4 PixelLashCardMain(SurfacePixel pixel) : SV_Target {
    Pixel legacy;
    legacy.position = pixel.position;
    legacy.normal = pixel.normal;
    legacy.color = pixel.color;
    legacy.world = pixel.world;
    // Creator's normal card pass uses the linear red mask at UV0 with an opacity of one.
    float2 imageUv = float2(pixel.uv.x, 1 - pixel.uv.y);
    float coverage = creatorLashCoverage.Sample(expressionSampler, float3(imageUv, creatorLashCardSlice));
    return float4(PixelMain(legacy).rgb, coverage);
}

float4 PixelSurfaceMain(SurfacePixel pixel) : SV_Target {
    int kind = int(look[0].x);
    if (kind == 0) {
        Pixel legacy;
        legacy.position = pixel.position;
        legacy.normal = pixel.normal;
        legacy.color = pixel.color;
        legacy.world = pixel.world;
        return PixelMain(legacy);
    }
    if (kind == 4 || kind == 6) {
        float alpha = 1;
        if (kind == 6) {
            // Brow card coverage is stored in the linear red channel.
            alpha = nativeOutfitBaseColor.Sample(expressionSampler, pixel.uv).r;
            clip(alpha - .01);
        }
        float3 fiberNormal = normalize(pixel.normal);
        if (viewportAppearance == 3)
            return float4(DisplayColor(pixel.color), alpha);
        if (viewportAppearance == 4)
            return float4(.5 + .5 * fiberNormal, alpha);
        float fiberRoughness = saturate(kind == 6 ? look[0].z : look[0].y);
        [branch] if (viewportLighting >= 3) {
            float reflectance = lerp(.12, .023, fiberRoughness);
            CreatorLighting lighting = EvaluateCreatorLighting(pixel.world, fiberNormal, lerp(112, 9, fiberRoughness),
                1, true, fiberRoughness, reflectance);
            float3 shaded = pixel.color * lighting.diffuse + lighting.specular * reflectance;
            if (creatorRectLtcEnabled)
                shaded += lighting.areaSpecular;
            return float4(DisplayColor(shaded), alpha);
        }
        float3 fiberKey = PreviewKeyLight();
        float3 fiberHalf = normalize(normalize(viewDirection) + fiberKey);
        float fiberLight = saturate(dot(fiberNormal, fiberKey));
        float shine = pow(saturate(dot(fiberNormal, fiberHalf)), lerp(112, 9, fiberRoughness));
        float3 shadedFiber = pixel.color * PreviewDiffuse(fiberLight, 1) +
            shine * lerp(.12, .023, fiberRoughness) * fiberLight;
        return float4(DisplayColor(shadedFiber), alpha);
    }
    float3 color = pixel.color;
    float roughness = .54, metalness = 0, cavity = 1;
    float microSpecular = 1;
    float3 normal = normalize(pixel.normal);
    bool glossEnabled = true;
    float eyeReflectance = .17;
    if (kind == 3) {
        float cornea;
        color = EyeLook(pixel.rest, cornea);
        bool texturedDefault = look[9].w > .5;
        roughness = texturedDefault ? .10 : .18;
        if (texturedDefault)
            eyeReflectance = lerp(.022, .14, cornea);
    } else if (kind == 5) {
        // The Outfit export keeps the material's selected UV channel in its original top-left convention.
        color = nativeOutfitBaseColor.Sample(expressionSampler, pixel.uv).rgb * look[1].rgb;
        roughness = .5;
    } else {
        int maps = int(look[0].w);
        bool procedural = (maps & 8) == 0;
        roughness = .54 * look[0].y;
        // Each region has a separate image. DNA keeps its tile offset and bottom-left origin.
        float2 tileUv = pixel.uv - look[27].xy;
        float2 imageUv = float2(tileUv.x, 1 - tileUv.y);
        int expression = (maps >> 4) & 63;
        [branch] if (maps & 1)
            color = kind == 1 ? faceBaseColor.Sample(materialSampler, imageUv).rgb :
                bodyBaseColor.Sample(materialSampler, imageUv).rgb;
        else
            color = lerp(color, look[1].xyz, look[1].w);
        float3 tangentNormal = float3(0, 0, 1);
        [branch] if (maps & 2) {
            float3 value = kind == 1 ? faceNormal.Sample(materialSampler, imageUv).rgb :
                bodyNormal.Sample(materialSampler, imageUv).rgb;
            tangentNormal = value * 2 - 1;
        } else if (look[27].z > 0) {
            float2 detail = skinMicroNormal.Sample(expressionSampler, imageUv * look[27].z).rg * 2 - 1;
            float3 mapped = float3(detail, sqrt(saturate(1 - dot(detail, detail))));
            tangentNormal = lerp(tangentNormal, mapped, look[27].w);
        }
        [branch] if (expression)
            ApplyFaceExpression(imageUv, expression, color, tangentNormal);
        // The material's global color multiplier applies to the composed linear texture color.
        if (maps & 1)
            color *= look[1].xyz;
        [branch] if ((maps & 2) || any(tangentNormal != float3(0, 0, 1)))
            normal = MappedNormal(normal, pixel.world, imageUv, tangentNormal);
        [branch] if (maps & 4) {
            roughness = kind == 1 ? faceRoughness.Sample(materialSampler, imageUv).r :
                bodyRoughness.Sample(materialSampler, imageUv).r;
            roughness *= lerp(1, look[0].y, look[1].w);
        }
        [branch] if (maps & 1024) {
            float3 cavitySample = kind == 1 ? faceCavity.Sample(materialSampler, imageUv).rgb :
                bodyCavity.Sample(materialSampler, imageUv).rgb;
            if (maps & 8192) {
                // Creator RGB stores concavity in R and micro cavity in B, with black as the neutral value.
                cavity = 1 - .7 * cavitySample.r;
                microSpecular = lerp(1, .6, cavitySample.b);
            } else {
                cavity = cavitySample.r;
            }
        }
        // A skin base color map still uses the skin's default roughness when no roughness map is present.
        glossEnabled = procedural || (maps & (1 | 4)) != 0;
        // Default DNA skin keeps its matte legacy path and has a separate finite-area GGX response.
        if (!glossEnabled && creatorRectLtcEnabled)
            roughness = .54;
        if (procedural) {
            if (kind == 1)
                FaceLook(pixel, imageUv, (maps & 2048) != 0, color, roughness, metalness);
            else
                BodyLook(pixel, color, roughness, metalness);
        }
        [branch] if ((maps & 4096) && (glossEnabled || creatorRectLtcEnabled)) {
            float gate = SkinMicroRulerGate(pixel.microProjection);
            // Both supported local profiles use a zero-RGBA regional mask. The authored cavity R only affects specular.
            float cavityR = skinMicroCavity.Sample(expressionSampler, imageUv * look[24].w).r;
            microSpecular = lerp(1, lerp(1, .6, cavityR), gate);
            if ((maps & 4) == 0)
                roughness *= lerp(1, 1.05, gate);
        }
    }
    if (viewportAppearance == 3)
        return float4(DisplayColor(color), 1);
    if (viewportAppearance == 4)
        return float4(.5 + .5 * normal, 1);
    float glossPower = lerp(150, 7, saturate(roughness));
    float3 reflectance = lerp(kind == 3 ? eyeReflectance : .045, color * .52, metalness) * microSpecular;
    [branch] if (viewportLighting >= 3) {
        CreatorLighting lighting = EvaluateCreatorLighting(pixel.world, normal, glossEnabled ? glossPower : 0,
            cavity, true, roughness, reflectance);
        float3 shaded = color * lighting.diffuse * (1 - metalness * .42) +
            lighting.specular * reflectance * (1.03 - saturate(roughness) * .62);
        if (creatorRectLtcEnabled)
            shaded += lighting.areaSpecular * (1.03 - saturate(roughness) * .62);
        return float4(DisplayColor(shaded), 1);
    }
    float3 key = PreviewKeyLight();
    float3 halfVector = normalize(normalize(viewDirection) + key);
    float lambert = saturate(dot(normal, key));
    float gloss = glossEnabled ? pow(saturate(dot(normal, halfVector)), glossPower) : 0;
    float3 linearColor = color * PreviewDiffuse(lambert, cavity) * (1 - metalness * .42) +
        gloss * reflectance * lambert * (1.03 - saturate(roughness) * .62);
    return float4(DisplayColor(linearColor), 1);
}
