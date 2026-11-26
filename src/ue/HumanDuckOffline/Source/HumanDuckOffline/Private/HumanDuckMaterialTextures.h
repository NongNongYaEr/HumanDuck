#pragma once

#include "CoreMinimal.h"
#include "Engine/Texture2D.h"

class UMaterialInstanceConstant;
class IImageWrapperModule;
struct FImage;

namespace HumanDuckTextureContract
{
enum class ELocalMap { BaseColor, Normal, Roughness, DeltaColor, DeltaNormal, Cavity };

struct FSlot
{
    const TCHAR* Key;
    const TCHAR* Asset;
    const TCHAR* Parameter;
    ELocalMap Kind;
    bool bFace;

    constexpr bool IsAnimated() const { return Kind == ELocalMap::DeltaColor || Kind == ELocalMap::DeltaNormal; }
};

TConstArrayView<FSlot> GetSlots();
bool DecodeImage(TConstArrayView<uint8> Bytes, IImageWrapperModule& Images, int64& TotalDecoded, FImage& Image);
void InitializeTexture(UTexture2D& Texture, FImage& Image, const FSlot& Slot, bool bSRGB, bool bCavityVisibility);
}

struct FHumanDuckMaterialTextures
{
    static constexpr int32 SlotCount = 14;
    TStrongObjectPtr<UTexture2D> Assets[SlotCount];

    bool Load(const FString& Folder, const TMap<FString, FString>& Files, FString& Error);
    bool HasRegion(bool bFace) const;
    bool HasAnimatedFace() const;
    bool Apply(UMaterialInstanceConstant& Material, bool bFace, FString& Error, bool bAnimatedLOD = false,
        TArray<FName>* Unsupported = nullptr, bool bAllowAnimated = true, bool bUseCreatorBodyDetail = false) const;
};
