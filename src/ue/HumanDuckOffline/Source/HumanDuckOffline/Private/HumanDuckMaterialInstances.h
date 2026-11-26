#pragma once

#include "CoreMinimal.h"
#include "UObject/SoftObjectPath.h"
#include "UObject/StrongObjectPtr.h"

class UMaterialInstanceConstant;
class UMetaHumanCharacter;

class FHumanDuckMaterialInstances
{
public:
    static bool Read(const FString& Json, FHumanDuckMaterialInstances& Out, FString& Error);
    static bool ReadCharacter(const UMetaHumanCharacter& Character, FHumanDuckMaterialInstances& Out, FString& Error);
    static bool ValidateAnimatedFaceParameters(const UMaterialInstanceConstant& Material, FString& Error);

    void Store(UMetaHumanCharacter& Character) const;
    bool IsEnabled() const { return bEnabled; }
    bool ShouldInheritUIAndSource() const { return !bEnabled || bInheritUIAndSource; }
    UMaterialInstanceConstant* Get(bool bFace, FName PhysicalSlot) const;
    bool CheckAssigned(bool bFace, const TSet<FName>& FoundPhysicalSlots, FString& Error) const;

private:
    static constexpr int32 SlotCount = 14;
    bool bEnabled = false;
    bool bInheritUIAndSource = false;
    FSoftObjectPath Paths[SlotCount];
    TStrongObjectPtr<UMaterialInstanceConstant> Assets[SlotCount];

    bool ResolveActive(FString& Error);
};
