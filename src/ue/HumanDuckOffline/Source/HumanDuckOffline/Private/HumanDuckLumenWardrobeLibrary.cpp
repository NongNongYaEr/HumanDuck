#include "HumanDuckLumenWardrobeLibrary.h"

#include "HumanDuckFaceBind.h"
#include "HumanDuckOfflineCloth.h"
#include "HumanDuckOfflineOutfit.h"
#include "HumanDuckOfflineOutfitPalette.h"
#include "HumanDuckOfflineWardrobe.h"

#include "Algo/Find.h"
#include "ChaosClothAsset/ClothAsset.h"
#include "ChaosClothAsset/ClothComponent.h"
#include "ChaosOutfitAsset/OutfitAsset.h"
#include "Components/MeshComponent.h"
#include "Components/SkeletalMeshComponent.h"
#include "Dom/JsonObject.h"
#include "Engine/SkeletalMesh.h"
#include "GameFramework/Actor.h"
#include "GroomAsset.h"
#include "GroomBindingAsset.h"
#include "GroomComponent.h"
#include "HAL/FileManager.h"
#include "Materials/Material.h"
#include "Materials/MaterialInstanceConstant.h"
#include "MetaHumanCharacter.h"
#include "Misc/App.h"
#include "Misc/FileHelper.h"
#include "Misc/PackageName.h"
#include "Serialization/JsonSerializer.h"

namespace
{
const FName HairSlot(TEXT("WardrobeNativeGroom"));
const FName OutfitSlot(TEXT("WardrobeNativeOutfit"));
const FName ClothSlot(TEXT("WardrobeNativeCloth"));
const FName AssembledSlots[] = {
    TEXT("WardrobeHair"), TEXT("WardrobeEyebrows"), TEXT("WardrobeBeard"), TEXT("WardrobePeachFuzz"),
    TEXT("WardrobeNativeEyebrows"), TEXT("WardrobeNativeBeard"), TEXT("WardrobeNativePeachFuzz"),
    TEXT("WardrobeNativeHair"), TEXT("WardrobeNativeEyelashes"), TEXT("WardrobeNativeMustache"),
    TEXT("WardrobeTop"), TEXT("WardrobeBottom"), HairSlot, OutfitSlot, ClothSlot
};

struct FAssembledComponent
{
    TWeakObjectPtr<USceneComponent> Component;
    bool bVisible;
    bool bHiddenInGame;
};

struct FLiveWardrobe
{
    TWeakObjectPtr<AActor> Actor;
    TArray<FAssembledComponent> Assembled;
    TArray<TWeakObjectPtr<USceneComponent>> Active;
    bool bOverride = false;
};

TUniquePtr<FLiveWardrobe> LiveWardrobe;

bool IsAssembledSlot(FName Name)
{
    return MakeArrayView(AssembledSlots).Contains(Name);
}

FLiveWardrobe& GetWardrobe(AActor& Character)
{
    if (!LiveWardrobe || LiveWardrobe->Actor.Get() != &Character)
    {
        LiveWardrobe = MakeUnique<FLiveWardrobe>();
        LiveWardrobe->Actor = &Character;
        TInlineComponentArray<USceneComponent*> Components(&Character);
        for (USceneComponent* Component : Components)
        {
            if (IsAssembledSlot(Component->GetFName()))
                LiveWardrobe->Assembled.Add({Component, Component->GetVisibleFlag(), Component->bHiddenInGame != 0});
        }
    }
    return *LiveWardrobe;
}

void RemovePreviewComponents(FLiveWardrobe& Wardrobe)
{
    for (const auto& Component : Wardrobe.Active)
    {
        if (USceneComponent* Scene = Component.Get())
            Scene->DestroyComponent();
    }
    Wardrobe.Active.Reset();
}

void SetAssembledVisibility(const FLiveWardrobe& Wardrobe, bool bRestore)
{
    for (const auto& Original : Wardrobe.Assembled)
    {
        if (USceneComponent* Component = Original.Component.Get())
        {
            Component->SetVisibility(bRestore && Original.bVisible);
            Component->SetHiddenInGame(!bRestore || Original.bHiddenInGame);
        }
    }
}

bool ReadObject(const FJsonObject& Root, const TCHAR* Name, TSharedPtr<FJsonObject>& Value)
{
    const auto Field = Root.TryGetField(Name);
    if (!Field || Field->IsNull())
        return true;
    const TSharedPtr<FJsonObject>* Object = nullptr;
    if (!Field->TryGetObject(Object) || !Object || !Object->IsValid())
        return false;
    Value = *Object;
    return true;
}

bool ReadAssetPath(const FJsonObject& Object, const TCHAR* Field, FString& Path)
{
    return Object.TryGetStringField(Field, Path) && Path.Len() <= 512 && !Path.Contains(TEXT(":")) &&
        FPackageName::IsValidObjectPath(Path);
}

UMetaHumanCharacter* LoadCharacterAsset(const FString& BlueprintPath)
{
    if (!BlueprintPath.StartsWith(TEXT("/Game/HumanDuck/")) || !FPackageName::IsValidObjectPath(BlueprintPath))
        return nullptr;
    FString Path = FPackageName::GetLongPackagePath(FPackageName::ObjectPathToPackageName(BlueprintPath));
    if (!Path.RemoveFromEnd(TEXT("_Assembled")))
        return nullptr;
    const FString AssetName = FPackageName::GetLongPackageAssetName(Path);
    return LoadObject<UMetaHumanCharacter>(nullptr, *(Path + TEXT(".") + AssetName));
}

USkeletalMeshComponent* FindSkeletalComponent(AActor& Character, FName Name)
{
    TInlineComponentArray<USkeletalMeshComponent*> Components(&Character);
    auto* Found = Components.FindByPredicate([Name](const USkeletalMeshComponent* Item)
    {
        return Item->GetFName() == Name;
    });
    return Found ? *Found : nullptr;
}

template<typename T>
T* NewWardrobeComponent(AActor& Character, FName Slot, USkeletalMeshComponent& Leader)
{
    const FName Name = MakeUniqueObjectName(&Character, T::StaticClass(), FName(*(TEXT("Live") + Slot.ToString())));
    auto* Component = NewObject<T>(&Character, Name, RF_Transient);
    Component->ComponentTags.Add(Slot);
    Component->SetupAttachment(&Leader);
    return Component;
}

bool ReadOutfitFitting(const FJsonObject& Outfit, const TSharedPtr<FJsonObject>& Overrides, FHumanDuckOutfitFitting& Result)
{
    const TPair<const TCHAR*, TOptional<bool> FHumanDuckOutfitFitting::*> Options[] = {
        {TEXT("prune_skin_weights"), &FHumanDuckOutfitFitting::PruneSkinWeights},
        {TEXT("relax_skin_weights"), &FHumanDuckOutfitFitting::RelaxSkinWeights},
        {TEXT("hammer_skin_weights"), &FHumanDuckOutfitFitting::HammerSkinWeights},
        {TEXT("clamp_skin_weights"), &FHumanDuckOutfitFitting::ClampSkinWeights},
        {TEXT("custom_region_resizing"), &FHumanDuckOutfitFitting::CustomRegionResizing},
        {TEXT("resize_uvs"), &FHumanDuckOutfitFitting::ResizeUVs},
        {TEXT("normalize_skin_weights"), &FHumanDuckOutfitFitting::NormalizeSkinWeights}
    };
    if (Outfit.HasField(TEXT("prune_skin_weights")))
    {
        bool bEnabled;
        if (!Outfit.TryGetBoolField(TEXT("prune_skin_weights"), bEnabled) || Overrides)
            return false;
        Result.PruneSkinWeights = bEnabled;
    }
    if (!Overrides)
        return true;
    for (const auto& Entry : Overrides->Values)
    {
        const auto* Option = Algo::FindByPredicate(Options, [&](const auto& Candidate) { return Entry.Key == Candidate.Key; });
        bool bEnabled;
        if (!Option || !Entry.Value->TryGetBool(bEnabled))
            return false;
        Result.*(Option->Value) = bEnabled;
    }
    return true;
}

FString EncodeObject(const TSharedRef<FJsonObject>& Object)
{
    FString Text;
    FJsonSerializer::Serialize(Object, TJsonWriterFactory<>::Create(&Text));
    return Text;
}

bool BuildNativeOutfit(const FJsonObject& Outfit, const TSharedPtr<FJsonObject>& Overrides,
    const TSharedPtr<FJsonObject>& PaletteJson, UMetaHumanCharacter& Character, USkeletalMesh& Face, USkeletalMesh& Body,
    TArray<FHumanDuckWardrobeAsset>& Assets, FString& Error)
{
    FString Path, SourceSize;
    FHumanDuckOutfitFitting Fitting;
    if (!ReadAssetPath(Outfit, TEXT("asset"), Path) ||
        (Outfit.HasField(TEXT("source_size")) && (!Outfit.TryGetStringField(TEXT("source_size"), SourceSize) ||
            SourceSize.IsEmpty() || SourceSize.Len() > 128 || SourceSize.TrimStartAndEnd() != SourceSize ||
            FName(*SourceSize).IsNone())) || !ReadOutfitFitting(Outfit, Overrides, Fitting))
    {
        Error = TEXT("Invalid live Chaos Outfit source, size or fitting options.");
        return false;
    }
    TStrongObjectPtr<UChaosOutfitAsset> Source(LoadObject<UChaosOutfitAsset>(nullptr, *Path, nullptr, LOAD_NoWarn | LOAD_Quiet));
    if (!Source)
    {
        Error = FString::Printf(TEXT("The selected Chaos Outfit is unavailable in the Lumen project: %s."), *Path);
        return false;
    }
    FHumanDuckOutfitPalette Palette;
    if (PaletteJson && !ReadHumanDuckOutfitPalette(EncodeObject(PaletteJson.ToSharedRef()), Palette, Error))
        return false;
    FHumanDuckNativeOutfit Result;
    if (!BuildHumanDuckNativeOutfit(Character, Face, Body, {}, *Source, FName(*SourceSize), Fitting,
        PaletteJson ? &Palette : nullptr, Result, Error, false, true))
        return false;
    Assets.Add({OutfitSlot, Source->GetName(), false, MoveTemp(Result.SkeletalMesh)});
    return true;
}

bool BuildNativeHair(const FJsonObject& Descriptor, AActor& Character, USkeletalMeshComponent& Face,
    TArray<TStrongObjectPtr<USceneComponent>>& Components, FString& Error)
{
    FString Path, SourcePath;
    int32 Section = 0;
    if (!ReadAssetPath(Descriptor, TEXT("groom"), Path) ||
        (Descriptor.HasField(TEXT("source_mesh")) && !ReadAssetPath(Descriptor, TEXT("source_mesh"), SourcePath)) ||
        (Descriptor.HasField(TEXT("matching_section")) && !Descriptor.TryGetNumberField(TEXT("matching_section"), Section)) ||
        Section < 0 || Section > 63)
    {
        Error = TEXT("Invalid live native Groom source or scalp section.");
        return false;
    }
    TStrongObjectPtr<UGroomAsset> Groom(LoadObject<UGroomAsset>(nullptr, *Path, nullptr, LOAD_NoWarn | LOAD_Quiet));
    TStrongObjectPtr<USkeletalMesh> Source(SourcePath.IsEmpty() ? nullptr :
        LoadObject<USkeletalMesh>(nullptr, *SourcePath, nullptr, LOAD_NoWarn | LOAD_Quiet));
    if (!Groom || (!SourcePath.IsEmpty() && !Source))
    {
        Error = FString::Printf(TEXT("The selected Groom or its source mesh is unavailable in the Lumen project: %s."), *Path);
        return false;
    }
    const auto Style = MakeShared<FJsonObject>();
    for (const TCHAR* Name : {TEXT("hair_color"), TEXT("hair_base"), TEXT("ombre"), TEXT("highlights")})
    {
        if (const auto Value = Descriptor.TryGetField(Name); Value && !Value->IsNull())
            Style->SetField(Name, Value);
    }
    auto* Component = NewWardrobeComponent<UGroomComponent>(Character, HairSlot, Face);
    Components.Emplace(Component);
    if (!ConfigureHumanDuckLiveNativeGroom(*Component, *Groom, Source.Get(), *Face.GetSkeletalMeshAsset(),
        Section, EncodeObject(Style), Error))
        return false;
    Component->SetForcedLOD(0);
    return true;
}
}

USkeletalMeshComponent* FindHumanDuckLiveWardrobeMesh(AActor& Character, FName Slot)
{
    if (LiveWardrobe && LiveWardrobe->Actor.Get() == &Character && LiveWardrobe->bOverride)
    {
        for (const auto& Active : LiveWardrobe->Active)
        {
            auto* Mesh = Cast<USkeletalMeshComponent>(Active.Get());
            if (Mesh && Mesh->ComponentHasTag(Slot))
                return Mesh;
        }
        return nullptr;
    }
    return FindSkeletalComponent(Character, Slot);
}

FString UHumanDuckLumenWardrobeLibrary::ApplyWardrobe(AActor* Character, const FString& BlueprintPath,
    const FString& WardrobeFile, int64 Revision)
{
    if (!IsValid(Character) || !Character->HasAnyFlags(RF_Transient))
        return TEXT("A transient assembled character is required for live wardrobe.");

    bool bRestore = Revision == 0;
    TSharedPtr<FJsonObject> Root;
    if (!bRestore)
    {
        constexpr int64 MaxFileSize = 97 * 1024 * 1024;
        const int64 Size = IFileManager::Get().FileSize(*WardrobeFile);
        FString Text;
        int64 Schema, FileRevision;
        if (Size < 2 || Size > MaxFileSize || !FFileHelper::LoadFileToString(Text, *WardrobeFile) ||
            !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Text), Root) || !Root ||
            !Root->TryGetNumberField(TEXT("schema_version"), Schema) || Schema != 1 ||
            !Root->TryGetNumberField(TEXT("revision"), FileRevision) || FileRevision != Revision ||
            (Root->HasField(TEXT("restore_assembled")) && !Root->TryGetBoolField(TEXT("restore_assembled"), bRestore)))
            return TEXT("The live wardrobe file does not match its revision.");
    }

    FLiveWardrobe& Wardrobe = GetWardrobe(*Character);
    if (bRestore)
    {
        RestoreHumanDuckLiveWardrobeGeometry(*Character);
        RemovePreviewComponents(Wardrobe);
        SetAssembledVisibility(Wardrobe, true);
        Wardrobe.bOverride = false;
        return {};
    }

    TSharedPtr<FJsonObject> Local, NativeHair, Outfit, OutfitFitting, OutfitPalette, Cloth;
    if (!ReadObject(*Root, TEXT("wardrobe"), Local) || !ReadObject(*Root, TEXT("groom_asset"), NativeHair) ||
        !ReadObject(*Root, TEXT("outfit_asset"), Outfit) || !ReadObject(*Root, TEXT("outfit_fitting"), OutfitFitting) ||
        !ReadObject(*Root, TEXT("outfit_palette"), OutfitPalette) || !ReadObject(*Root, TEXT("cloth_asset"), Cloth) ||
        (Outfit && Cloth) || (!Outfit && (OutfitFitting || OutfitPalette)))
        return TEXT("Invalid live wardrobe fields.");

    FString Error;
    FHumanDuckWardrobePayload Payload;
    if (Local && !ReadHumanDuckWardrobe(*Local, Payload, Error))
        return Error;
    if (NativeHair && Payload.HasAuthoredGroom(TEXT("hair")))
        return TEXT("An authored hair Groom and a legacy hair Groom cannot occupy the same slot.");
    auto* Face = FindSkeletalComponent(*Character, TEXT("Face"));
    auto* Body = FindSkeletalComponent(*Character, TEXT("Body"));
    auto* FaceMesh = Face ? Face->GetSkeletalMeshAsset() : nullptr;
    auto* BodyMesh = Body ? Body->GetSkeletalMeshAsset() : nullptr;
    if (!FaceMesh || !BodyMesh)
        return TEXT("The live wardrobe needs assembled face and body meshes.");

    const bool bLocalFace = Payload.Items.ContainsByPredicate(
        [](const auto& Item) { return Item.bFace && !Item.AuthoredGroom.IsSet(); });
    TStrongObjectPtr<UMetaHumanCharacter> Source((bLocalFace || Outfit) ? LoadCharacterAsset(BlueprintPath) : nullptr);
    if ((bLocalFace || Outfit) && !Source)
        return TEXT("The source MetaHuman Character for live wardrobe is unavailable.");
    TMap<FName, FVector> FaceWitnessShiftsCm;
    if (bLocalFace)
    {
        TArray<uint8> FaceDna = Source->GetFaceDNABuffer();
        TArray<uint8> BodyDna = Source->GetBodyDNABuffer();
        if (!AlignHumanDuckFaceBind(FaceDna, BodyDna, FaceWitnessShiftsCm, Error))
            return Error;
    }

    TArray<FHumanDuckWardrobeAsset> MeshAssets;
    TArray<FHumanDuckNativeFacialGroom> FacialGrooms;
    TStrongObjectPtr<UMaterial> LocalMaterial, FacialMaterial;
    if (!BuildHumanDuckWardrobe(Payload, {}, *BodyMesh, *FaceMesh, FaceWitnessShiftsCm,
        NativeHair.IsValid(), Outfit.IsValid() || Cloth.IsValid(), LocalMaterial, MeshAssets, Error, true) ||
        !BuildHumanDuckNativeFacialGrooms(Payload, {}, *FaceMesh, FaceWitnessShiftsCm,
            FacialMaterial, FacialGrooms, Error, true) ||
        (Outfit && !BuildNativeOutfit(*Outfit, OutfitFitting, OutfitPalette, *Source, *FaceMesh, *BodyMesh, MeshAssets, Error)))
        return Error;

    TStrongObjectPtr<UChaosClothAsset> ClothAsset;
    if (Cloth)
    {
        FString Path;
        if (!ReadAssetPath(*Cloth, TEXT("asset"), Path))
            return TEXT("Invalid live Chaos Cloth asset path.");
        ClothAsset.Reset(LoadObject<UChaosClothAsset>(nullptr, *Path, nullptr, LOAD_NoWarn | LOAD_Quiet));
        if (!ClothAsset)
            return FString::Printf(TEXT("The selected Chaos Cloth is unavailable in the Lumen project: %s."), *Path);
        TArray<FString> Report;
        if (!ValidateHumanDuckNativeCloth(*ClothAsset, *BodyMesh, Report, Error))
            return Error;
    }

    TArray<TStrongObjectPtr<USceneComponent>> Pending;
    if (NativeHair && !BuildNativeHair(*NativeHair, *Character, *Face, Pending, Error))
        return Error;
    for (const auto& Asset : MeshAssets)
    {
        USkeletalMeshComponent* Leader = Asset.bFace ? Face : Body;
        auto* Component = NewWardrobeComponent<USkeletalMeshComponent>(*Character, Asset.Component, *Leader);
        Pending.Emplace(Component);
        Component->SetSkeletalMeshAsset(Asset.Mesh.Get());
        Component->SetCollisionProfileName(TEXT("NoCollision"));
        Component->SetForcedLOD(1);
        Component->SetLeaderPoseComponent(Leader);
    }
    for (const auto& Asset : FacialGrooms)
    {
        auto* Component = NewWardrobeComponent<UGroomComponent>(*Character, Asset.Component, *Face);
        Pending.Emplace(Component);
        Component->SetGroomAsset(Asset.Groom.Get(), Asset.Binding.Get(), false);
        for (int32 Index = 0; Index < Asset.AuthoredMaterials.Num(); ++Index)
            if (Asset.AuthoredMaterials[Index])
                Component->SetMaterial(Index, Asset.AuthoredMaterials[Index].Get());
        if (!ApplyHumanDuckAuthoredGroomStyle(Asset, {}, *Component, Error, true))
            return Error;
        Component->SetForcedLOD(0);
    }
    if (ClothAsset)
    {
        auto* Component = NewWardrobeComponent<UChaosClothComponent>(*Character, ClothSlot, *Body);
        Pending.Emplace(Component);
        Component->SetAsset(ClothAsset.Get());
        Component->SetEnableSimulation(true);
    }
    if (FApp::CanEverRender())
    {
        TSet<UMaterialInterface*> Materials;
        for (const auto& Component : Pending)
        {
            if (const auto* Mesh = Cast<UMeshComponent>(Component.Get()))
            {
                for (int32 Index = 0; Index < Mesh->GetNumMaterials(); ++Index)
                {
                    UMaterialInterface* Material = Mesh->GetMaterial(Index);
                    if (Material && Material->HasAnyFlags(RF_Transient))
                        Materials.Add(Material);
                }
            }
        }
        for (UMaterialInterface* Material : Materials)
        {
            // The first live frame needs the authored material rather than the shader fallback.
            Material->EnsureIsComplete();
            if (!Material->IsComplete())
                return FString::Printf(TEXT("A live wardrobe material failed to compile: %s."), *Material->GetPathName());
        }
    }
    for (const auto& Component : Pending)
    {
        Component->RegisterComponent();
        if (!Component->IsRegistered())
        {
            for (const auto& PendingComponent : Pending)
                PendingComponent->DestroyComponent();
            return TEXT("Could not register the new live wardrobe components.");
        }
    }

    RestoreHumanDuckLiveWardrobeGeometry(*Character);
    RemovePreviewComponents(Wardrobe);
    SetAssembledVisibility(Wardrobe, false);
    for (const auto& Component : Pending)
        Wardrobe.Active.Emplace(Component.Get());
    Wardrobe.bOverride = true;
    return {};
}

TArray<FString> UHumanDuckLumenWardrobeLibrary::ActiveWardrobeSlots(AActor* Character)
{
    TArray<FString> Result;
    if (!IsValid(Character) || !Character->HasAnyFlags(RF_Transient))
        return Result;
    FLiveWardrobe& Wardrobe = GetWardrobe(*Character);
    if (Wardrobe.bOverride)
    {
        for (const auto& Item : Wardrobe.Active)
        {
            if (const USceneComponent* Component = Item.Get(); Component && !Component->ComponentTags.IsEmpty())
                Result.Add(Component->ComponentTags[0].ToString());
        }
    }
    else
    {
        for (const auto& Original : Wardrobe.Assembled)
        {
            if (const USceneComponent* Component = Original.Component.Get(); Component && Original.bVisible && !Original.bHiddenInGame)
                Result.Add(Component->GetName());
        }
    }
    Result.Sort();
    return Result;
}
