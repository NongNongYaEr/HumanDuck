#pragma once

#include "CoreMinimal.h"
#include "UObject/StrongObjectPtr.h"

class UChaosOutfitAsset;
class UMaterialInstanceConstant;
class UMetaHumanCharacter;
class USkeletalMesh;
struct FHumanDuckOutfitPalette;

struct FHumanDuckNativeOutfit
{
    TStrongObjectPtr<USkeletalMesh> SkeletalMesh;
    TArray<TStrongObjectPtr<UMaterialInstanceConstant>> Materials;
    TArray<FString> Report;
    FString SourceSize;
    FString AutomaticSourceSize;
};

struct FHumanDuckOutfitFitting
{
    TOptional<bool> PruneSkinWeights;
    TOptional<bool> RelaxSkinWeights;
    TOptional<bool> HammerSkinWeights;
    TOptional<bool> ClampSkinWeights;
    TOptional<bool> CustomRegionResizing;
    TOptional<bool> ResizeUVs;
    TOptional<bool> NormalizeSkinWeights;
};

bool BuildHumanDuckNativeOutfit(UMetaHumanCharacter& Character, USkeletalMesh& Face, USkeletalMesh& Body,
    const FString& Folder, UChaosOutfitAsset& Source, FName SourceSize, const FHumanDuckOutfitFitting& Fitting,
    const FHumanDuckOutfitPalette* Palette, FHumanDuckNativeOutfit& Result, FString& Error,
    bool bMeasureRecommendation = false, bool bTransient = false);
