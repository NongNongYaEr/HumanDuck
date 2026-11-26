#pragma once

#include "CoreMinimal.h"

class AActor;
class UGroomComponent;

struct FPreviewLocalVertex
{
    FVector3f Position, Normal, Color;
};
static_assert(sizeof(FPreviewLocalVertex) == 36);

FString HumanDuckEmbeddedApplyAppearance(AActor& Actor, const FString& Json);
FString HumanDuckEmbeddedApplyTexture(AActor& Actor, int32 Slot, int32 Mode, int32 Width, int32 Height,
    const uint8* Rgba, int32 ByteCount, bool bCavityVisibility);
int32 HumanDuckEmbeddedReadMaterial(AActor& Actor, int32 Slot, float* Value);
int32 HumanDuckEmbeddedReadSkinToneGain(AActor& Actor, bool bBody, float* Red, float* Green, float* Blue);
int32 HumanDuckEmbeddedReadSkinScalar(AActor& Actor, bool bBody, const TCHAR* Name, float* Value);
int32 HumanDuckEmbeddedReadBodyDetail(AActor& Actor, int32* Index);
int32 HumanDuckEmbeddedReadEye(AActor& Actor, bool bRight, int32* MaskPattern, int32* NormalPattern,
    float* ScleraRed, float* ScleraGreen, float* ScleraBlue);
int32 HumanDuckEmbeddedUnboundTextures(AActor& Actor);
int32 HumanDuckEmbeddedUnboundAppearance(AActor& Actor);
int32 HumanDuckEmbeddedSetLocalMesh(AActor& Actor, int32 Slot, const FPreviewLocalVertex* Vertices, int32 VertexCount,
    const int32* Indices, int32 IndexCount);
int32 HumanDuckEmbeddedSetLocalMeshVisibility(AActor& Actor, int32 ReplaceMask, int32 VisibleMask);
int32 HumanDuckEmbeddedSetRawMeshVisible(AActor& Actor, int32 Visible);
bool HumanDuckEmbeddedSetSculptClay(AActor& Actor, bool bEnabled);
int32 HumanDuckEmbeddedApplyGroomStyle(UGroomComponent& Groom, const FString& Json, bool bEyelashes = false);
int32 HumanDuckEmbeddedReadEyelashStyle(UGroomComponent& Groom, float* Melanin, float* Redness, float* Roughness);
