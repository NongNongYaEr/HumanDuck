#pragma once

#include "HumanDuckMaterialTextures.h"

class UMaterialInterface;
class UMaterialInstanceDynamic;

struct FHumanDuckLumenTextureBinding
{
    UMaterialInterface* Parent = nullptr;
    TArray<TPair<FName, bool>, TInlineAllocator<6>> Switches;
    TArray<TPair<FName, UTexture*>, TInlineAllocator<10>> Textures;
    TOptional<float> UseBaseColorOverride;
    TArray<TPair<FName, float>, TInlineAllocator<2>> InheritedScalars;
    int32 Variant = 0;

    static constexpr int32 ActiveVariant = 1 << 7;
    void Apply(UMaterialInstanceDynamic& Material, bool bUseCreatorBodyDetail = false) const;
};

class FHumanDuckLumenTextures
{
public:
    bool Load(const FString& Manifest, int64 Revision, FString& Error);
    bool Describe(UMaterialInterface& Base, bool bFace, FHumanDuckLumenTextureBinding& Out, FString& Error) const;

private:
    enum class EMode { Assembled, Stock, Image };
    struct FEntry
    {
        EMode Mode = EMode::Assembled;
        FString Hash;
        int32 Width = 0;
        int32 Height = 0;
        bool bCavityVisibility = false;
        TStrongObjectPtr<UTexture2D> Texture;
    };
    FEntry Entries[FHumanDuckMaterialTextures::SlotCount];
};
