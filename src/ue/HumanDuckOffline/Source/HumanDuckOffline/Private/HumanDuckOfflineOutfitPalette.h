#pragma once

#include "CoreMinimal.h"
#include "UObject/StrongObjectPtr.h"

class UChaosOutfitAsset;
class UMaterialInstanceConstant;
class USkeletalMesh;

struct FHumanDuckOutfitColorOverride
{
    FName Id;
    FName Slot;
    FName Parameter;
    FLinearColor Value;
};

struct FHumanDuckOutfitPalette
{
    FString WardrobeItem;
    TArray<FHumanDuckOutfitColorOverride> Overrides;
};

bool ReadHumanDuckOutfitPalette(const FString& Json, FHumanDuckOutfitPalette& Palette, FString& Error);
bool ApplyHumanDuckOutfitPalette(const FHumanDuckOutfitPalette& Palette, const UChaosOutfitAsset& Source,
    USkeletalMesh& Mesh, const FString& Folder, TArray<TStrongObjectPtr<UMaterialInstanceConstant>>& Materials,
    TArray<FString>& Report, FString& Error, bool bTransient = false);
