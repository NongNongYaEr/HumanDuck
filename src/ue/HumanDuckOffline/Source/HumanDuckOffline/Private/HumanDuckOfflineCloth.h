#pragma once

#include "CoreMinimal.h"

class UChaosClothAsset;
class USkeletalMesh;

bool ValidateHumanDuckNativeCloth(UChaosClothAsset& Cloth, USkeletalMesh& Body, TArray<FString>& Report, FString& Error);
