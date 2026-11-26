#pragma once

#include "CoreMinimal.h"
#include "UObject/StrongObjectPtr.h"

class UBlueprint;
class UGroomAsset;
class UGroomBindingAsset;
class UGroomComponent;
class UMaterial;
class UMaterialInterface;
class USkeletalMesh;
class UStaticMesh;
class FJsonObject;

struct FHumanDuckWardrobeAsset
{
    FName Component;
    FString DisplayName;
    bool bFace = false;
    TStrongObjectPtr<USkeletalMesh> Mesh;
    TStrongObjectPtr<UMaterial> MaterialOverride;
};

struct FHumanDuckAuthoredGroom
{
    FString Groom;
    FString SourceMesh;
    FString Binding;
    TOptional<int32> MatchingSection;
    TArray<FString> Materials;
    FString Style;
};

struct FHumanDuckWardrobeItem
{
    FString Slot;
    FString Name;
    FName Component;
    bool bFace;
    FString GroomSuffix;
    TSharedPtr<FJsonObject> Data;
    TOptional<float> FiberRoughness;
    TOptional<FHumanDuckAuthoredGroom> AuthoredGroom;
};

struct FHumanDuckWardrobePayload
{
    TArray<FHumanDuckWardrobeItem> Items;
    bool bNativeFacialGroom = false;
    bool bHasFiberRoughness = false;

    bool HasAuthoredGroom(const TCHAR* Slot) const;
};

struct FHumanDuckNativeFacialGroom
{
    FName Component;
    TStrongObjectPtr<UGroomAsset> Groom;
    TStrongObjectPtr<UGroomBindingAsset> Binding;
    TStrongObjectPtr<UMaterial> MaterialOverride;
    TArray<TStrongObjectPtr<UMaterialInterface>> AuthoredMaterials;
    TArray<TStrongObjectPtr<UStaticMesh>> FittedMeshes;
    FString AuthoredSource;
    FString AuthoredStyle;
    bool bAuthored = false;
    bool bOwnsGroom = true;
};

bool ReadHumanDuckWardrobe(const FString& Path, FHumanDuckWardrobePayload& Payload, FString& Error);
bool ReadHumanDuckWardrobe(const FJsonObject& Root, FHumanDuckWardrobePayload& Payload, FString& Error);

UGroomBindingAsset* CreateHumanDuckTransientGroomBinding(UGroomAsset& Groom, USkeletalMesh* Source,
    USkeletalMesh& Target, int32 MatchingSection);
bool ConfigureHumanDuckLiveNativeGroom(UGroomComponent& Component, UGroomAsset& Groom, USkeletalMesh* Source,
    USkeletalMesh& Target, int32 MatchingSection, const FString& StyleJson, FString& Error);
bool ValidateHumanDuckAuthoredGroomStyle(const FString& StyleJson);
bool ApplyHumanDuckAuthoredGroomStyle(const FHumanDuckNativeFacialGroom& Asset, const FString& Folder,
    UGroomComponent& Component, FString& Error, bool bTransient = false);

bool BuildHumanDuckNativeFacialGrooms(const FHumanDuckWardrobePayload& Payload, const FString& Folder, USkeletalMesh& Face,
    const TMap<FName, FVector>& FaceWitnessShiftsCm, TStrongObjectPtr<UMaterial>& Material,
    TArray<FHumanDuckNativeFacialGroom>& Grooms, FString& Error, bool bTransient = false);

bool BuildHumanDuckWardrobe(const FHumanDuckWardrobePayload& Payload, const FString& Folder, USkeletalMesh& Body, USkeletalMesh& Face,
    const TMap<FName, FVector>& FaceWitnessShiftsCm,
    bool bReplaceHair, bool bReplaceOutfit, TStrongObjectPtr<UMaterial>& Material,
    TArray<FHumanDuckWardrobeAsset>& Assets, FString& Error, bool bTransient = false);

bool WireHumanDuckWardrobe(UBlueprint& Blueprint, const TArray<FHumanDuckWardrobeAsset>& Assets,
    FName Body, FName Face, FString& Error);
