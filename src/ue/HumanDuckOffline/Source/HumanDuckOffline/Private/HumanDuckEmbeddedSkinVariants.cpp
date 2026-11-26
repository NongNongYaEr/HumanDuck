#include "HumanDuckOfflineAssemblyLibrary.h"
#include "HumanDuckSurfaceAppearance.h"

#include "AssetRegistry/AssetRegistryModule.h"
#include "Engine/SkeletalMesh.h"
#include "Engine/Texture2D.h"
#include "Materials/MaterialInstanceConstant.h"
#include "Misc/PackageName.h"
#include "UObject/SavePackage.h"

namespace
{
constexpr int32 Makeup = 1;
constexpr int32 Freckles = 2;
constexpr int32 Accents = 4;
constexpr int32 TextureMaps = 8;
constexpr int32 BodySurfaceMaps = 16;
constexpr int32 BodySlot = 6;
const FName FaceSlots[] = {
    TEXT("head_shader_shader"), TEXT("head_LOD1_shader_shader"), TEXT("head_LOD2_shader_shader"),
    TEXT("head_LOD3_shader_shader"), TEXT("head_LOD4_shader_shader"), TEXT("head_LOD57_shader_shader")
};

bool PrepareVariant(UMaterialInterface& Base, const FString& Role, int32 Slot, int32 Variant,
    TArray<FString>& Packages, FString& Error)
{
    TArray<TPair<FMaterialParameterInfo, bool>, TInlineAllocator<9>> Overrides;
    const auto Add = [&](const TCHAR* Name, bool Enabled = true)
    {
        const FMaterialParameterInfo Parameter(Name);
        bool Existing = false;
        FGuid Guid;
        if (Base.GetStaticSwitchParameterValue(FHashedMaterialParameterInfo(Parameter), Existing, Guid))
            Overrides.Emplace(Parameter, Enabled);
    };
    if (Variant & Makeup)
        Add(TEXT("Use Makeup"));
    if (Variant & Freckles)
        Add(TEXT("Use Freckles"));
    if (Variant & Accents)
        Add(TEXT("Use Skin Accents"));
    if (Variant & (TextureMaps | BodySurfaceMaps))
    {
        Add(TEXT("Use Normal Map"));
        Add(TEXT("Use Cavity"));
    }
    if (Variant & TextureMaps)
    {
        Add(TEXT("Use Roughness Map as Base"));
        if (Slot < 2)
        {
            Add(TEXT("Use Animated Maps"));
            Add(TEXT("Use Delta Maps"));
            Add(TEXT("Use Delta Calculation"), false);
        }
    }
    if (Overrides.IsEmpty())
        return true;

    const FString Name = FString::Printf(TEXT("MI_HumanDuck_EmbeddedSkin_%d_%d"), Slot, Variant);
    const FString PackageName = Role / Name;
    UPackage* Package = CreatePackage(*PackageName);
    auto* Instance = NewObject<UMaterialInstanceConstant>(Package, FName(Name), RF_Public | RF_Standalone);
    Instance->SetParentEditorOnly(&Base, false);
    for (const auto& Override : Overrides)
        Instance->SetStaticSwitchParameterValueEditorOnly(Override.Key, Override.Value);
    Instance->PostEditChange();
    FAssetRegistryModule::AssetCreated(Instance);
    const FString File = FPackageName::LongPackageNameToFilename(PackageName, FPackageName::GetAssetPackageExtension());
    FSavePackageArgs Args;
    Args.TopLevelFlags = RF_Public | RF_Standalone;
    if (!UPackage::SavePackage(Package, Instance, *File, Args))
    {
        Error = TEXT("Could not save embedded skin material ") + PackageName;
        return false;
    }
    Packages.Add(PackageName);
    return true;
}
}

FString UHumanDuckOfflineAssemblyLibrary::PrepareEmbeddedSkinVariants(const FString& Role, TArray<FString>& Packages)
{
    if (!Role.StartsWith(TEXT("/Game/HumanDuck/")) || !FPackageName::IsValidLongPackageName(Role))
        return TEXT("Invalid HumanDuck assembled role package.");
    auto* Face = LoadObject<USkeletalMesh>(nullptr, *(Role / TEXT("SK_Face.SK_Face")));
    auto* Body = LoadObject<USkeletalMesh>(nullptr, *(Role / TEXT("SK_Body.SK_Body")));
    if (!Face || !Body)
        return TEXT("Could not load the assembled face and body skin.");
    const auto FindMaterial = [](USkeletalMesh& Mesh, FName Name)
    {
        const FSkeletalMaterial* Entry = Mesh.GetMaterials().FindByPredicate([Name](const FSkeletalMaterial& Item)
        {
            return Item.MaterialSlotName == Name;
        });
        return Entry ? Entry->MaterialInterface.Get() : nullptr;
    };
    FString Error;
    for (int32 Slot = 0; Slot < UE_ARRAY_COUNT(FaceSlots); ++Slot)
    {
        UMaterialInterface* Base = FindMaterial(*Face, FaceSlots[Slot]);
        if (!Base && Slot == 0)
            return TEXT("The assembled face has no primary skin material.");
        if (!Base)
            continue;
        for (int32 Variant = 1; Variant < TextureMaps * 2; ++Variant)
            if (!PrepareVariant(*Base, Role, Slot, Variant, Packages, Error))
                return Error;
    }
    UMaterialInterface* BodySkin = FindMaterial(*Body, TEXT("body_shader_shader"));
    if (!BodySkin)
        return TEXT("The assembled body has no skin material.");
    if (!PrepareVariant(*BodySkin, Role, BodySlot, TextureMaps, Packages, Error) ||
        !PrepareVariant(*BodySkin, Role, BodySlot, BodySurfaceMaps, Packages, Error))
        return Error;
    // Creator's stock 0035 cavity textures are tagged as color. Cook copies for linear mask sampling.
    for (const TCHAR* Name : { TEXT("T_Chr0035_Body_Ca"), TEXT("T_Chr0035_Chest_Ca") })
    {
        auto* Linear = HumanDuckPrepareLinearCreatorCavity(Role, Name, Error);
        if (!Linear)
            return Error;
        Packages.Add(Linear->GetOutermost()->GetName());
    }
    if (Packages.IsEmpty())
        return TEXT("No embedded skin material variants were created.");
    return {};
}
