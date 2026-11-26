#pragma once

#include "CoreMinimal.h"

class FJsonObject;
class UChaosOutfitAsset;
class USkeletalMesh;
struct FHumanDuckNativeOutfit;
struct FHumanDuckOutfitPalette;

bool DescribeHumanDuckOutfitPreview(const FHumanDuckNativeOutfit& Fitted, const UChaosOutfitAsset& Source,
    const USkeletalMesh& Body, const FString& SourceSize, const FString& HeadHash, const FString& BodyHash,
    const TCHAR* Id, const FHumanDuckOutfitPalette& Palette, FJsonObject& Row, FString& Error);
