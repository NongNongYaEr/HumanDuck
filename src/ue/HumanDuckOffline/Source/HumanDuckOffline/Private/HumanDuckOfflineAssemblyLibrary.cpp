#include "HumanDuckOfflineAssemblyLibrary.h"
#include "HumanDuckFaceBind.h"
#include "HumanDuckMaterialInstances.h"
#include "HumanDuckMaterialTextures.h"
#include "HumanDuckOfflineCloth.h"
#include "HumanDuckOfflineOutfit.h"
#include "HumanDuckOfflineOutfitPalette.h"
#include "HumanDuckOfflineWardrobe.h"
#include "HumanDuckOutfitPreviewRig.h"
#include "HumanDuckSurfaceAppearance.h"

#include "Animation/AnimBlueprint.h"
#include "Animation/AnimBlueprintGeneratedClass.h"
#include "Animation/Skeleton.h"
#include "AssetCompilingManager.h"
#include "AssetRegistry/AssetRegistryModule.h"
#include "ChaosClothAsset/ClothAsset.h"
#include "ChaosClothAsset/ClothComponent.h"
#include "ChaosOutfitAsset/OutfitAsset.h"
#include "Components/LODSyncComponent.h"
#include "Components/SkeletalMeshComponent.h"
#include "DNA.h"
#include "DNAReader.h"
#include "DNAUtils.h"
#include "Dom/JsonObject.h"
#include "Engine/Blueprint.h"
#include "Engine/SCS_Node.h"
#include "Engine/SimpleConstructionScript.h"
#include "Engine/SkeletalMesh.h"
#include "Engine/StaticMesh.h"
#include "Engine/Texture2D.h"
#include "GameFramework/Actor.h"
#include "GroomAsset.h"
#include "GroomBindingAsset.h"
#include "GroomBindingCompiler.h"
#include "GroomComponent.h"
#include "HairStrandsCore.h"
#include "InterchangeDnaModule.h"
#include "Item/MetaHumanDefaultGroomPipeline.h"
#include "Item/MetaHumanMaterialPipelineCommon.h"
#include "Kismet2/KismetEditorUtilities.h"
#include "Materials/Material.h"
#include "Materials/MaterialInstanceConstant.h"
#include "Materials/MaterialInterface.h"
#include "MetaHumanCharacter.h"
#include "MetaHumanCommonDataUtils.h"
#include "MetaHumanWardrobeItem.h"
#include "Misc/PackageName.h"
#include "Modules/ModuleManager.h"
#include "Rendering/SkeletalMeshRenderData.h"
#include "Serialization/JsonSerializer.h"
#include "SkelMeshDNAUtils.h"
#include "Subsystem/MetaHumanCharacterSkinMaterials.h"
#include "UObject/MetaData.h"
#include "UObject/Package.h"
#include "UObject/SavePackage.h"

IMPLEMENT_MODULE(FDefaultModuleImpl, HumanDuckOffline)

namespace
{
constexpr TCHAR MouthAppearanceKey[] = TEXT("HumanDuck.MouthAppearance");
const FName NativeOutfitComponent(TEXT("WardrobeNativeOutfit"));
const FName NativeClothComponent(TEXT("WardrobeNativeCloth"));

struct FNativeOutfitRequest
{
    UChaosOutfitAsset* Asset;
    FName SourceSize;
    FHumanDuckOutfitFitting Fitting;
    const FHumanDuckOutfitPalette* Palette = nullptr;
};

struct FNativeClothRequest
{
    UChaosClothAsset& Asset;
    TArray<FString>& Report;
};

bool SaveAsset(UObject* Asset, FString& Error)
{
    UPackage* Package = Asset->GetOutermost();
    const FString Filename = FPackageName::LongPackageNameToFilename(Package->GetName(),
        FPackageName::GetAssetPackageExtension());
    FSavePackageArgs Args;
    Args.TopLevelFlags = RF_Public | RF_Standalone;
    if (!UPackage::SavePackage(Package, Asset, *Filename, Args))
    {
        Error = FString::Printf(TEXT("Could not save %s."), *Package->GetName());
        return false;
    }
    return true;
}

UMaterialInstanceConstant* CreateMaterial(const FString& Folder, const TCHAR* Name, UMaterialInterface* Parent,
    bool bTransient = false)
{
    auto* Material = bTransient
        ? NewObject<UMaterialInstanceConstant>(GetTransientPackage(), NAME_None, RF_Transient)
        : NewObject<UMaterialInstanceConstant>(CreatePackage(*(Folder / Name)), FName(Name), RF_Public | RF_Standalone);
    Material->SetParentEditorOnly(Parent);
    return Material;
}

bool SaveMaterial(UMaterialInstanceConstant* Material, FString& Error)
{
    Material->PostEditChange();
    FAssetRegistryModule::AssetCreated(Material);
    return SaveAsset(Material, Error);
}

struct FNativeGroom
{
    struct FBaseMaterial
    {
        TOptional<float> Melanin;
        TOptional<float> Redness;
        TOptional<float> Roughness;
        TOptional<float> Whiteness;
        TOptional<float> Lightness;
    };

    struct FHighlights
    {
        bool bEnabled = false;
        FLinearColor Dye = FLinearColor::White;
        float Melanin = 0.f;
        float Redness = 0.f;
        float Blending = 0.f;
        float Intensity = 0.f;
        int32 Variation = 0;
    };

    UGroomAsset* Asset;
    USkeletalMesh* Source;
    int32 Section;
    TOptional<FLinearColor> Dye;
    TOptional<FBaseMaterial> BaseMaterial;
    TOptional<bool> Ombre;
    FLinearColor OmbreDye = FLinearColor::White;
    float Shift = .5f;
    float Contrast = 0.f;
    float Intensity = 1.f;
    TOptional<FHighlights> Highlights;

    bool ReadOptionalStyle(const FString& Json)
    {
        return Asset ? IsValid(Asset) && Section >= 0 && Section <= 63 && ReadStyle(Json)
            : !Source && Section == 0 && Json.IsEmpty();
    }

    bool ReadStyle(const FString& Json)
    {
        TSharedPtr<FJsonObject> Root;
        if (Json.Len() > 4096 || !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Json), Root) || !Root)
            return false;
        auto ExactKey = [](const auto& Key, const TCHAR* Name)
        {
            return FStringView(*Key, Key.Len()).Equals(Name, ESearchCase::CaseSensitive);
        };
        for (const auto& Field : Root->Values)
            if (!ExactKey(Field.Key, TEXT("hair_color")) && !ExactKey(Field.Key, TEXT("hair_base")) &&
                !ExactKey(Field.Key, TEXT("ombre")) && !ExactKey(Field.Key, TEXT("highlights")))
                return false;
        auto ReadColor = [](const FJsonObject& Object, const TCHAR* Name, FLinearColor& Color)
        {
            const TArray<TSharedPtr<FJsonValue>>* Channels = nullptr;
            double R, G, B;
            if (!Object.TryGetArrayField(Name, Channels) || !Channels || Channels->Num() != 3)
                return false;
            for (const auto& Channel : *Channels)
                if (!Channel.IsValid() || Channel->Type != EJson::Number)
                    return false;
            if (!(*Channels)[0]->TryGetNumber(R) || !(*Channels)[1]->TryGetNumber(G) || !(*Channels)[2]->TryGetNumber(B) ||
                !(R >= 0 && R <= 1 && G >= 0 && G <= 1 && B >= 0 && B <= 1))
                return false;
            Color = FLinearColor(R, G, B, 1);
            return true;
        };
        auto ReadFraction = [](const FJsonObject& Fields, const TCHAR* Name, float& Out)
        {
            double Value = 0;
            if (!Fields.HasTypedField<EJson::Number>(Name) || !Fields.TryGetNumberField(Name, Value) || !(Value >= 0 && Value <= 1))
                return false;
            Out = Value;
            return true;
        };
        if (Root->HasField(TEXT("hair_color")))
        {
            FLinearColor Color;
            if (!ReadColor(*Root, TEXT("hair_color"), Color))
                return false;
            Dye = Color;
        }
        if (Root->HasField(TEXT("hair_base")))
        {
            const TSharedPtr<FJsonObject>* Option = nullptr;
            if (!Root->TryGetObjectField(TEXT("hair_base"), Option) || !Option || !Option->IsValid())
                return false;
            const FJsonObject& Fields = *Option->Get();
            if (Fields.Values.IsEmpty())
                return false;
            for (const auto& Field : Fields.Values)
                if (!ExactKey(Field.Key, TEXT("melanin")) && !ExactKey(Field.Key, TEXT("redness")) &&
                    !ExactKey(Field.Key, TEXT("roughness")) && !ExactKey(Field.Key, TEXT("whiteness")) &&
                    !ExactKey(Field.Key, TEXT("lightness")) && !ExactKey(Field.Key, TEXT("dye_color")))
                    return false;
            auto ReadOptionalFraction = [&](const TCHAR* Name, TOptional<float>& Out)
            {
                if (!Fields.HasField(Name))
                    return true;
                float Value = 0.f;
                if (!ReadFraction(Fields, Name, Value))
                    return false;
                Out = Value;
                return true;
            };
            FBaseMaterial Style;
            if (!ReadOptionalFraction(TEXT("melanin"), Style.Melanin) || !ReadOptionalFraction(TEXT("redness"), Style.Redness) ||
                Style.Melanin.IsSet() != Style.Redness.IsSet() || !ReadOptionalFraction(TEXT("roughness"), Style.Roughness) ||
                !ReadOptionalFraction(TEXT("whiteness"), Style.Whiteness) || !ReadOptionalFraction(TEXT("lightness"), Style.Lightness))
                return false;
            if (Fields.HasField(TEXT("dye_color")))
            {
                FLinearColor Color;
                if (!ReadColor(Fields, TEXT("dye_color"), Color))
                    return false;
                Dye = Color;
            }
            BaseMaterial = Style;
        }
        if (Root->HasField(TEXT("ombre")))
        {
            const TSharedPtr<FJsonObject>* Option = nullptr;
            bool bEnabled = false;
            double NewShift, NewContrast, NewIntensity;
            if (!Root->TryGetObjectField(TEXT("ombre"), Option) || !Option || !Option->IsValid() ||
                !(*Option)->TryGetBoolField(TEXT("enabled"), bEnabled) || !ReadColor(*Option->Get(), TEXT("color"), OmbreDye) ||
                !(*Option)->TryGetNumberField(TEXT("shift"), NewShift) || !(*Option)->TryGetNumberField(TEXT("contrast"), NewContrast) ||
                !(*Option)->TryGetNumberField(TEXT("intensity"), NewIntensity) ||
                !(NewShift >= 0 && NewShift <= 1 && NewContrast >= 0 && NewContrast <= 1 && NewIntensity >= 0 && NewIntensity <= 1))
                return false;
            Ombre = bEnabled;
            Shift = NewShift;
            Contrast = NewContrast;
            Intensity = NewIntensity;
        }
        if (Root->HasField(TEXT("highlights")))
        {
            const TSharedPtr<FJsonObject>* Option = nullptr;
            if (!Root->TryGetObjectField(TEXT("highlights"), Option) || !Option || !Option->IsValid())
                return false;
            const FJsonObject& Fields = *Option->Get();
            FHighlights Style;
            double Variation = 0;
            if (Fields.Values.Num() != 7 || !Fields.HasTypedField<EJson::Boolean>(TEXT("enabled")) ||
                !Fields.TryGetBoolField(TEXT("enabled"), Style.bEnabled) || !ReadColor(Fields, TEXT("color"), Style.Dye) ||
                !ReadFraction(Fields, TEXT("melanin"), Style.Melanin) || !ReadFraction(Fields, TEXT("redness"), Style.Redness) ||
                !ReadFraction(Fields, TEXT("blending"), Style.Blending) || !ReadFraction(Fields, TEXT("intensity"), Style.Intensity) ||
                !Fields.HasTypedField<EJson::Number>(TEXT("variation")) || !Fields.TryGetNumberField(TEXT("variation"), Variation) ||
                !(Variation >= 0 && Variation <= 3) || Variation != FMath::FloorToDouble(Variation))
                return false;
            Style.Variation = static_cast<int32>(Variation);
            Highlights = Style;
        }
        return true;
    }

    UGroomBindingAsset* Bind(const FString& Folder, USkeletalMesh& Target, FString& Error, bool bTransient = false) const
    {
        auto HasSection = [&](const USkeletalMesh& Mesh)
        {
            const FSkeletalMeshRenderData* Render = Mesh.GetResourceForRendering();
            return Render && !Render->LODRenderData.IsEmpty() && Render->LODRenderData[0].RenderSections.IsValidIndex(Section);
        };
        if (Asset->GetHairGroupsInfo().IsEmpty() || !HasSection(Target) || (Source && !HasSection(*Source)))
        {
            Error = TEXT("The local Groom has no hair groups, or the requested scalp section is unavailable.");
            return nullptr;
        }
        // Use the same engine builder as GroomLibrary; save only after validating the built data.
        TStrongObjectPtr<UGroomBindingAsset> Binding(bTransient
            ? CreateHumanDuckTransientGroomBinding(*Asset, Source, Target, Section)
            : FHairStrandsCore::CreateGroomBindingAsset(EGroomBindingMeshType::SkeletalMesh,
                Folder / TEXT("GB_HumanDuck_Hair"), nullptr, Asset, Source, &Target, 100, Section));
        if (Binding.IsValid())
        {
            Binding->Build();
            UGroomBindingAsset* Pending[] = { Binding.Get() };
            FGroomBindingCompilingManager::Get().FinishCompilation(Pending);
            if (Binding->IsValid() && !Binding->GetGroupInfos().IsEmpty() && Binding->GetTargetSkeletalMesh() == &Target &&
                UGroomBindingAsset::IsCompatible(&Target, Binding.Get(), true) &&
                UGroomBindingAsset::IsCompatible(Asset, Binding.Get(), true))
                return bTransient || SaveAsset(Binding.Get(), Error) ? Binding.Get() : nullptr;
        }
        Error = FString::Printf(TEXT("Could not bind local Groom %s to the fitted face. Check the authored source mesh, scalp section and Groom LODs."),
            *Asset->GetPathName());
        return nullptr;
    }

    bool ApplyStyle(const FString& Folder, UGroomComponent& Component, TArray<FString>& Report, FString& Error,
        bool bTransient = false, const FString& AuthoredSource = {}, FName AuthoredSlot = NAME_None) const
    {
        if (!Dye.IsSet() && !BaseMaterial.IsSet() && !Ombre.IsSet() && !Highlights.IsSet())
            return true;
        const bool bEyelashes = AuthoredSlot == TEXT("WardrobeNativeEyelashes");
        const FString StyleSource = AuthoredSource.IsEmpty() ? Asset->GetPathName() : AuthoredSource;
        const bool bStockHighlights = Highlights.IsSet() && StyleSource ==
            TEXT("/MetaHumanCharacter/Optional/Grooms/GroomAssets/Hair/Hair_L_Straight/Hair_L_Straight.Hair_L_Straight");
        TStrongObjectPtr<UMetaHumanWardrobeItem> StockItem;
        const UMetaHumanDefaultGroomPipeline* StockPipeline = nullptr;
        if (bStockHighlights)
        {
            StockItem.Reset(LoadObject<UMetaHumanWardrobeItem>(nullptr,
                TEXT("/MetaHumanCharacter/Optional/Grooms/Bindings/Hair/WI_Hair_L_Straight.WI_Hair_L_Straight")));
            const UObject* Principal = StockItem ? StockItem->PrincipalAsset.LoadSynchronous() : nullptr;
            const UGroomBindingAsset* PrincipalBinding = Cast<UGroomBindingAsset>(Principal);
            const UGroomAsset* StockGroom = PrincipalBinding ? PrincipalBinding->GetGroom() : Cast<UGroomAsset>(Principal);
            if (StockGroom && StockGroom->GetPathName() == StyleSource)
                StockPipeline = Cast<UMetaHumanDefaultGroomPipeline>(StockItem->GetPipeline().Get());
        }
        TStrongObjectPtr<UTexture> StockMask(StockPipeline && StockPipeline->bSupportsHightlights
            ? StockPipeline->HighlightsMask.LoadSynchronous() : nullptr);
        const TArray<FHairGroupsMaterial>& Materials = Asset->GetHairGroupsMaterials();
        for (int32 Index = 0; Index < FMath::Max(1, Materials.Num()); ++Index)
        {
            UMaterialInterface* Parent = AuthoredSource.IsEmpty()
                ? (Materials.IsValidIndex(Index) ? Materials[Index].Material.Get() : nullptr)
                : Component.GetMaterial(Index);
            TStrongObjectPtr<UMaterialInstanceConstant> Override;
            auto GetOverride = [&]() -> UMaterialInstanceConstant&
            {
                if (!Override.IsValid())
                {
                    const FString Name = AuthoredSlot.IsNone()
                        ? FString::Printf(TEXT("MI_HumanDuck_Groom_%d"), Index)
                        : FString::Printf(TEXT("MI_HumanDuck_%s_%d"), *AuthoredSlot.ToString(), Index);
                    Override.Reset(CreateMaterial(Folder, *Name, Parent, bTransient));
                }
                return *Override.Get();
            };
            auto Record = [&](const TCHAR* Name, bool bSupported)
            {
                Report.Add(FString::Printf(TEXT("%d:%s:%s"), Index, Name, bSupported ? TEXT("applied") : TEXT("unsupported")));
            };
            auto SetColor = [&](const TCHAR* Name, const FLinearColor& Value)
            {
                const FMaterialParameterInfo Parameter(Name);
                FLinearColor Previous;
                const bool bSupported = Parent && Parent->GetVectorParameterValue(FHashedMaterialParameterInfo(Parameter), Previous);
                if (bSupported)
                    GetOverride().SetVectorParameterValueEditorOnly(Parameter, Value);
                Record(Name, bSupported);
            };
            auto SetScalar = [&](const TCHAR* Name, float Value)
            {
                const FMaterialParameterInfo Parameter(Name);
                float Previous;
                const bool bSupported = Parent && Parent->GetScalarParameterValue(FHashedMaterialParameterInfo(Parameter), Previous);
                if (bSupported)
                    GetOverride().SetScalarParameterValueEditorOnly(Parameter, Value);
                Record(Name, bSupported);
            };
            auto SetToggle = [&](const TCHAR* Name, bool bValue)
            {
                const FMaterialParameterInfo Switch(Name);
                bool Previous = false;
                FGuid Id;
                if (Parent && Parent->GetStaticSwitchParameterValue(FHashedMaterialParameterInfo(Switch), Previous, Id))
                {
                    GetOverride().SetStaticSwitchParameterValueEditorOnly(Switch, bValue);
                    Record(Name, true);
                }
                else
                    SetScalar(Name, bValue ? 1.f : 0.f);
            };
            if (BaseMaterial.IsSet())
            {
                auto SetOptionalScalar = [&](const TCHAR* Name, const TOptional<float>& Value)
                {
                    if (Value.IsSet())
                        SetScalar(Name, Value.GetValue());
                };
                const FBaseMaterial& Style = BaseMaterial.GetValue();
                SetOptionalScalar(TEXT("hairMelanin"), Style.Melanin);
                SetOptionalScalar(TEXT("hairRedness"), Style.Redness);
                const FMaterialParameterInfo LashRoughness(TEXT("Roughness"));
                float PreviousRoughness = 0.f;
                const bool bUsesLashRoughness = bEyelashes && Parent &&
                    Parent->GetScalarParameterValue(FHashedMaterialParameterInfo(LashRoughness), PreviousRoughness);
                SetOptionalScalar(bUsesLashRoughness ? TEXT("Roughness") : TEXT("HairRoughness"), Style.Roughness);
                SetOptionalScalar(TEXT("WhiteAmount"), Style.Whiteness);
                SetOptionalScalar(TEXT("LightAmount"), Style.Lightness);
            }
            if (Dye.IsSet())
            {
                const FMaterialParameterInfo LashDye(TEXT("DyeColor"));
                FLinearColor PreviousDye;
                const bool bUsesLashDye = bEyelashes && Parent &&
                    Parent->GetVectorParameterValue(FHashedMaterialParameterInfo(LashDye), PreviousDye);
                SetColor(bUsesLashDye ? TEXT("DyeColor") : TEXT("HairDye"), Dye.GetValue());
            }
            if (Ombre.IsSet())
            {
                SetToggle(TEXT("Ombre"), Ombre.GetValue());
                SetColor(TEXT("OmbreHairDye"), OmbreDye);
                SetScalar(TEXT("OmbreShift"), Shift);
                SetScalar(TEXT("OmbreContrast"), Contrast);
                SetScalar(TEXT("OmbreIntensity"), Intensity);
            }
            if (Highlights.IsSet())
            {
                const FHighlights& Style = Highlights.GetValue();
                SetToggle(TEXT("Highlights"), Style.bEnabled);
                SetColor(TEXT("HighlightsHairDye"), Style.Dye);
                SetScalar(TEXT("HighlightsMelanin"), Style.Melanin);
                SetScalar(TEXT("HighlightsRedness"), Style.Redness);
                SetScalar(TEXT("HighlightsBlending"), Style.Blending);
                SetScalar(TEXT("HighlightsIntensity"), Style.Intensity);
                SetScalar(TEXT("HighlightsVariationNumber"), Style.Variation);

                if (bStockHighlights)
                {
                    using ETarget = EMetaHumanRuntimeMaterialParameterSlotTarget;
                    const bool bAuthoredSlot = StockPipeline && StockPipeline->bSupportsHightlights &&
                        (StockPipeline->SlotTarget == ETarget::AllSlots ||
                         (StockPipeline->SlotTarget == ETarget::SlotIndices && StockPipeline->SlotIndices.Contains(Index)) ||
                         (StockPipeline->SlotTarget == ETarget::SlotNames && Materials.IsValidIndex(Index) &&
                          StockPipeline->SlotNames.Contains(Materials[Index].SlotName)));
                    const FMaterialParameterInfo MaskParameter(TEXT("HighlightsMask"));
                    UTexture* Previous = nullptr;
                    const bool bMaskSupported = bAuthoredSlot && StockMask.IsValid() && Parent &&
                        Parent->GetTextureParameterValue(FHashedMaterialParameterInfo(MaskParameter), Previous);
                    if (bMaskSupported)
                        GetOverride().SetTextureParameterValueEditorOnly(MaskParameter, StockMask.Get());
                    Record(TEXT("HighlightsMask"), bMaskSupported);
                    if (bAuthoredSlot && FMath::IsFinite(StockPipeline->HighlightsRootDistance))
                        SetScalar(TEXT("HighlightsRootDistance"), StockPipeline->HighlightsRootDistance);
                    else
                        Record(TEXT("HighlightsRootDistance"), false);
                }
            }
            if (Override.IsValid())
            {
                if (bTransient)
                    Override->PostEditChange();
                else if (!SaveMaterial(Override.Get(), Error))
                    return false;
                Component.SetMaterial(Index, Override.Get());
            }
        }
        return true;
    }
};

using FSlots = FMetaHumanCharacterSkinMaterials;

constexpr const TCHAR* FaceLods[] = { TEXT("0"), TEXT("1"), TEXT("2"), TEXT("3"), TEXT("4"), TEXT("57") };
static_assert(UE_ARRAY_COUNT(FaceLods) == static_cast<int32>(EMetaHumanCharacterSkinMaterialSlot::Count));

FName FaceSkinSlot(int32 Index)
{
    return FSlots::GetSkinMaterialSlotName(static_cast<EMetaHumanCharacterSkinMaterialSlot>(Index));
}

void ApplyScalar(UMaterialInstanceConstant& Material, const TCHAR* Name, float Value, TArray<FName>* Unsupported)
{
    const FMaterialParameterInfo Parameter(Name);
    float Previous = 0.f;
    if (!Unsupported || Material.GetScalarParameterValue(FHashedMaterialParameterInfo(Parameter), Previous))
        Material.SetScalarParameterValueEditorOnly(Parameter, Value);
    else
        Unsupported->AddUnique(Parameter.Name);
}

void ApplyVector(UMaterialInstanceConstant& Material, const TCHAR* Name, const FLinearColor& Value, TArray<FName>* Unsupported)
{
    const FMaterialParameterInfo Parameter(Name);
    FLinearColor Previous;
    if (!Unsupported || Material.GetVectorParameterValue(FHashedMaterialParameterInfo(Parameter), Previous))
        Material.SetVectorParameterValueEditorOnly(Parameter, Value);
    else
        Unsupported->AddUnique(Parameter.Name);
}

void HideTopUnderwear(UMaterialInstanceConstant& Material, bool bFace, bool bBody)
{
    const auto Clear = [&Material](const TCHAR* Name)
    {
        const FMaterialParameterInfo Parameter(Name);
        float Previous = 0.f;
        if (Material.GetScalarParameterValue(FHashedMaterialParameterInfo(Parameter), Previous))
            Material.SetScalarParameterValueEditorOnly(Parameter, 0.f);
    };
    Clear(TEXT("Show Top Underwear"));
    if (bFace)
        Clear(TEXT("Micro MaskC Strength"));
    if (bBody)
        Clear(TEXT("Micro MaskB Strength"));
}

struct FCharacterMaterials
{
    FCharacterMaterials(const FHumanDuckMaterialInstances& InLinks, bool bInDeferSave)
        : Links(InLinks), bDeferSave(bInDeferSave) {}

    const FHumanDuckMaterialInstances& Links;
    const bool bDeferSave;
    UMaterialInterface* Skin = nullptr;
    UMaterialInterface* EyeLeft = nullptr;
    UMaterialInterface* EyeRight = nullptr;
    UMaterialInterface* LacrimalFluid = nullptr;
    UMaterialInterface* Teeth = nullptr;
    UMaterialInterface* Occlusion = nullptr;
    UMaterialInterface* Hidden = nullptr;
    TStrongObjectPtr<UMaterialInstanceConstant> SkinWithoutTopUnderwear;
    TMap<FName, TStrongObjectPtr<UMaterialInstanceConstant>> FaceInstances;
    TMap<FName, TStrongObjectPtr<UMaterialInstanceConstant>> BodyInstances;
    bool bAnimatedFaceMaps = false;

    bool Load()
    {
        Skin = LoadObject<UMaterialInterface>(nullptr, TEXT("/MetaHumanCharacter/Lookdev_UHM/Skin/Materials/MI_skin_unified_MH_preset.MI_skin_unified_MH_preset"));
        // Match Creator's editable preview. Keep the original fallback for installations missing these assets.
        EyeLeft = LoadObject<UMaterialInterface>(nullptr, TEXT("/MetaHumanCharacter/Materials/MI_Eye_Left_MHC.MI_Eye_Left_MHC"));
        EyeRight = LoadObject<UMaterialInterface>(nullptr, TEXT("/MetaHumanCharacter/Materials/MI_Eye_Right_MHC.MI_Eye_Right_MHC"));
        LacrimalFluid = LoadObject<UMaterialInterface>(nullptr, TEXT("/MetaHumanCharacter/Lookdev_UHM/Eye/Materials/MI_eye_lacrimal_fluid_unified.MI_eye_lacrimal_fluid_unified"));
        Teeth = LoadObject<UMaterialInterface>(nullptr, TEXT("/MetaHumanCharacter/Materials/MI_Teeth_MHC_UI.MI_Teeth_MHC_UI"));
        if (!EyeLeft || !EyeRight)
        {
            UMaterialInterface* Fallback = LoadObject<UMaterialInterface>(nullptr, TEXT("/MetaHumanCharacter/Lookdev_UHM/Eye/Materials/MI_eye_eyeball_unified_MH_preset.MI_eye_eyeball_unified_MH_preset"));
            EyeLeft = EyeLeft ? EyeLeft : Fallback;
            EyeRight = EyeRight ? EyeRight : Fallback;
        }
        if (!Teeth)
            Teeth = LoadObject<UMaterialInterface>(nullptr, TEXT("/MetaHumanCharacter/Lookdev_UHM/Teeth/Materials/MI_teeth_unified_MH_preset.MI_teeth_unified_MH_preset"));
        Occlusion = LoadObject<UMaterialInterface>(nullptr, TEXT("/MetaHumanCharacter/Lookdev_UHM/Eye/Materials/MI_eye_occlusion_unified.MI_eye_occlusion_unified"));
        Hidden = LoadObject<UMaterialInterface>(nullptr, TEXT("/MetaHumanCharacter/Materials/M_Hide.M_Hide"));
        return Skin && EyeLeft && EyeRight && Teeth && Occlusion && Hidden;
    }

    bool HideStockTopUnderwear(const FString& Folder, FString& Error)
    {
        const FMaterialParameterInfo ShowTop(TEXT("Show Top Underwear"));
        float Previous = 0.f;
        if (!Skin->GetScalarParameterValue(FHashedMaterialParameterInfo(ShowTop), Previous))
            return true;
        SkinWithoutTopUnderwear.Reset(CreateMaterial(Folder, TEXT("MI_HumanDuck_SkinWithoutTopUnderwear"), Skin));
        HideTopUnderwear(*SkinWithoutTopUnderwear.Get(), true, true);
        if (!bDeferSave)
            return SaveMaterial(SkinWithoutTopUnderwear.Get(), Error);
        SkinWithoutTopUnderwear->PostEditChange();
        return true;
    }

    bool HasLinkedSkin() const
    {
        if (Links.Get(false, FSlots::BodySlotName))
            return true;
        for (int32 Index = 0; Index < UE_ARRAY_COUNT(FaceLods); ++Index)
            if (Links.Get(true, FaceSkinSlot(Index)))
                return true;
        return false;
    }

    UMaterialInstanceConstant* Generated(bool bFace, FName Slot) const
    {
        const auto* Instance = (bFace ? FaceInstances : BodyInstances).Find(Slot);
        return Instance ? Instance->Get() : nullptr;
    }

    bool SaveDeferred(FString& Error) const
    {
        if (SkinWithoutTopUnderwear.IsValid())
        {
            FAssetRegistryModule::AssetCreated(SkinWithoutTopUnderwear.Get());
            if (!SaveAsset(SkinWithoutTopUnderwear.Get(), Error))
                return false;
        }
        const auto SaveInstances = [&Error](const auto& Instances)
        {
            for (const auto& Pair : Instances)
            {
                FAssetRegistryModule::AssetCreated(Pair.Value.Get());
                if (!SaveAsset(Pair.Value.Get(), Error))
                    return false;
            }
            return true;
        };
        return SaveInstances(FaceInstances) && SaveInstances(BodyInstances);
    }

    bool Make(const FString& Folder, bool bFace, FName Slot, const TCHAR* BaseName, const TCHAR* Name,
        FString& Error, auto Apply)
    {
        UMaterialInstanceConstant* Selected = Links.Get(bFace, Slot);
        UMaterialInterface* Parent = Selected;
        if (!Parent)
        {
            check(BaseName);
            const FString Path = FString::Printf(TEXT("/MetaHumanCharacter/Materials/%s.%s"), BaseName, BaseName);
            Parent = LoadObject<UMaterialInterface>(nullptr, *Path);
            if (!Parent)
            {
                Error = TEXT("Install the local MetaHuman material asset ") + Path;
                return false;
            }
        }
        auto& Instance = (bFace ? FaceInstances : BodyInstances).FindOrAdd(Slot);
        Instance.Reset(CreateMaterial(Folder, Name, Parent));
        TArray<FName> Unsupported;
        if (!Apply(*Instance.Get(), Selected ? &Unsupported : nullptr))
            return false;
        if (bDeferSave)
            Instance->PostEditChange();
        else if (!SaveMaterial(Instance.Get(), Error))
            return false;
        if (!Unsupported.IsEmpty())
        {
            const FString Names = FString::JoinBy(Unsupported, TEXT(", "), [](FName Parameter) { return Parameter.ToString(); });
            UE_LOG(LogTemp, Display, TEXT("HumanDuck inherited material %s skipped unsupported parameters on %s: %s"),
                *Selected->GetPathName(), *Slot.ToString(), *Names);
        }
        return true;
    }

    bool ApplyMouthAppearance(const FString& Folder, const FMetaHumanCharacterHeadModelSettings& Settings, FString& Error)
    {
        const FMetaHumanCharacterTeethProperties& TeethProperties = Settings.Teeth;
        if (!Make(Folder, true, FSlots::TeethSlotName, TEXT("MI_Teeth_MHC_UI"), TEXT("MI_HumanDuck_Teeth"), Error,
            [&](UMaterialInstanceConstant& Material, TArray<FName>* Unsupported)
            {
                ApplyVector(Material, TEXT("Teeth Basecolor Multiply"), TeethProperties.TeethColor, Unsupported);
                ApplyVector(Material, TEXT("Gums Basecolor Multiply"), TeethProperties.GumColor, Unsupported);
                ApplyVector(Material, TEXT("Plaque Basecolor Multiply"), TeethProperties.PlaqueColor, Unsupported);
                ApplyScalar(Material, TEXT("Plaque Amount"), TeethProperties.PlaqueAmount, Unsupported);
                return true;
            }))
            return false;

        const FMetaHumanCharacterEyelashesProperties& LashProperties = Settings.Eyelashes;
        const bool bEnabled = LashProperties.Type != EMetaHumanCharacterEyelashesType::None;
        UTexture2D* Coverage = nullptr;
        if (bEnabled)
        {
            constexpr const TCHAR* CoverageNames[] =
            {
                TEXT("T_Eyelashes_S_Sparse_Coverage"), TEXT("T_Eyelashes_S_Fine_Coverage"), TEXT("T_Eyelashes_S_Thin_Coverage"),
                TEXT("T_Eyelashes_L_SlightCurl_Coverage"), TEXT("T_Eyelashes_L_Curl_Coverage"), TEXT("T_Eyelashes_L_ThickCurl_Coverage")
            };
            const int32 CoverageIndex = static_cast<int32>(LashProperties.Type) - 1;
            if (CoverageIndex < 0 || CoverageIndex >= UE_ARRAY_COUNT(CoverageNames))
            {
                Error = TEXT("Unsupported MetaHuman eyelash style.");
                return false;
            }
            const TCHAR* CoverageName = CoverageNames[CoverageIndex];
            Coverage = LoadObject<UTexture2D>(nullptr, *FString::Printf(
                TEXT("/MetaHumanCharacter/Textures/Eyelashes/%s.%s"), CoverageName, CoverageName));
            if (!Coverage)
            {
                Error = TEXT("The local MetaHuman eyelash coverage could not be loaded.");
                return false;
            }
        }
        const auto ApplyLashes = [&](UMaterialInstanceConstant& Material, TArray<FName>* Unsupported)
        {
            if (Coverage)
            {
                const FMaterialParameterInfo Parameter(TEXT("Texture"));
                UTexture* Previous = nullptr;
                if (!Unsupported || (Material.GetTextureParameterValue(FHashedMaterialParameterInfo(Parameter), Previous) &&
                    Previous && Previous->SRGB == Coverage->SRGB && Previous->VirtualTextureStreaming == Coverage->VirtualTextureStreaming))
                    Material.SetTextureParameterValueEditorOnly(Parameter, Coverage);
                else
                    Unsupported->AddUnique(Parameter.Name);
                ApplyVector(Material, TEXT("DyeColor"), LashProperties.DyeColor, Unsupported);
                ApplyScalar(Material, TEXT("Roughness"), LashProperties.Roughness, Unsupported);
                ApplyScalar(Material, TEXT("HairMelanin"), LashProperties.Melanin, Unsupported);
                ApplyScalar(Material, TEXT("HairRedness"), LashProperties.Redness, Unsupported);
            }
            ApplyScalar(Material, TEXT("Opacity"), bEnabled ? 1.f : 0.f, Unsupported);
            ApplyScalar(Material, TEXT("OpacityRT"), bEnabled ? 1.f : 0.f, Unsupported);
            return true;
        };
        return (bEnabled || Links.Get(true, FSlots::EyelashesSlotName)
                ? Make(Folder, true, FSlots::EyelashesSlotName, TEXT("MI_Eyelashes_LowerLODs"), TEXT("MI_HumanDuck_Lashes"), Error, ApplyLashes)
                : true) &&
            (bEnabled || Links.Get(true, FSlots::EyelashesHiLodSlotName)
                ? Make(Folder, true, FSlots::EyelashesHiLodSlotName, TEXT("MI_Eyelashes_HigherLODs"), TEXT("MI_HumanDuck_LashesHiLOD"), Error, ApplyLashes)
                : true);
    }

    bool ApplySurfaceAppearance(const FString& Folder, const FHumanDuckSurfaceAppearance& Appearance,
        const FHumanDuckMaterialTextures& Textures, bool bLocalTop, FString& Error)
    {
        bAnimatedFaceMaps = Textures.HasAnimatedFace();
        if (Appearance.bSkin || Appearance.bMakeup || Textures.HasRegion(true))
        {
            for (int32 Index = 0; Index < UE_ARRAY_COUNT(FaceLods); ++Index)
            {
                const TCHAR* Lod = FaceLods[Index];
                if (!Make(Folder, true, FaceSkinSlot(Index), *(FString(TEXT("MI_Skin_Head_UI_LOD")) + Lod),
                    *(FString(TEXT("MI_HumanDuck_FaceLOD")) + Lod), Error,
                    [&](UMaterialInstanceConstant& Material, TArray<FName>* Unsupported)
                    {
                        // Stock MetaHuman only evaluates animated skin maps at LOD0 and LOD1.
                        FString AnimatedReason;
                        const bool bAllowAnimated = !Unsupported || Index >= 2 || !bAnimatedFaceMaps ||
                            FHumanDuckMaterialInstances::ValidateAnimatedFaceParameters(Material, AnimatedReason);
                        if (!bAllowAnimated)
                            UE_LOG(LogTemp, Display, TEXT("HumanDuck skipped inherited animated maps: %s"), *AnimatedReason);
                        if (bLocalTop && !Unsupported)
                            HideTopUnderwear(Material, true, false);
                        return Appearance.ApplySkin(Material, true, Error, Unsupported) &&
                            Textures.Apply(Material, true, Error, Index < 2, Unsupported, bAllowAnimated);
                    }))
                    return false;
            }
        }
        if ((Appearance.bSkin || Textures.HasRegion(false)) &&
            !Make(Folder, false, FSlots::BodySlotName, TEXT("MI_Skin_Body_MHC"), TEXT("MI_HumanDuck_Body"), Error,
            [&](UMaterialInstanceConstant& Material, TArray<FName>* Unsupported)
            {
                if (bLocalTop && !Unsupported)
                    HideTopUnderwear(Material, false, true);
                return Appearance.ApplySkin(Material, false, Error, Unsupported) &&
                    Textures.Apply(Material, false, Error, false, Unsupported, true, Appearance.CreatorBodyTextureIndex != INDEX_NONE);
            }))
            return false;
        const bool bSclera = Appearance.HasAutomaticScleraTint();
        if ((Appearance.bLeftEye || bSclera) && !Make(Folder, true, FSlots::EyeLeftSlotName, TEXT("MI_Eye_Left_MHC"), TEXT("MI_HumanDuck_EyeLeft"), Error,
            [&](UMaterialInstanceConstant& Material, TArray<FName>* Unsupported) { return Appearance.ApplyEye(Material, true, Error, Unsupported); }))
            return false;
        if ((Appearance.bRightEye || bSclera) && !Make(Folder, true, FSlots::EyeRightSlotName, TEXT("MI_Eye_Right_MHC"), TEXT("MI_HumanDuck_EyeRight"), Error,
            [&](UMaterialInstanceConstant& Material, TArray<FName>* Unsupported) { return Appearance.ApplyEye(Material, false, Error, Unsupported); }))
            return false;
        return true;
    }

    bool CompleteLinkedChildren(const FString& Folder, FString& Error)
    {
        if (!Links.IsEnabled())
            return true;
        const auto Add = [&](bool bFace, FName Slot)
        {
            return !Links.Get(bFace, Slot) || Generated(bFace, Slot) ||
                Make(Folder, bFace, Slot, nullptr, *(FString(TEXT("MI_HumanDuck_Link_")) + Slot.ToString()), Error,
                    [](UMaterialInstanceConstant&, TArray<FName>*) { return true; });
        };
        for (int32 Index = 0; Index < UE_ARRAY_COUNT(FaceLods); ++Index)
            if (!Add(true, FaceSkinSlot(Index)))
                return false;
        for (FName Slot : { FSlots::EyeLeftSlotName, FSlots::EyeRightSlotName, FSlots::EyeShellSlotName,
            FSlots::EyeEdgeSlotName, FSlots::TeethSlotName, FSlots::EyelashesSlotName, FSlots::EyelashesHiLodSlotName })
            if (!Add(true, Slot))
                return false;
        return Add(false, FSlots::BodySlotName);
    }

    UMaterialInterface* ForSlot(FName Physical, bool bFace) const
    {
        if (UMaterialInstanceConstant* Instance = Generated(bFace, Physical))
            return Instance;
        if (UMaterialInstanceConstant* Selected = Links.Get(bFace, Physical))
            return Selected;

        // Preserve the default assembly's aliases for legacy DNA without redirecting an explicit link.
        const auto DefaultFor = [&](FName Canonical, UMaterialInterface* Default)
        {
            UMaterialInstanceConstant* Instance = Links.Get(bFace, Canonical) ? nullptr : Generated(bFace, Canonical);
            return Instance ? static_cast<UMaterialInterface*>(Instance) : Default;
        };
        UMaterialInterface* DefaultSkin = SkinWithoutTopUnderwear.IsValid() ? SkinWithoutTopUnderwear.Get() : Skin;
        if (!bFace)
            return DefaultFor(FSlots::BodySlotName, DefaultSkin);
        const FString Slot = Physical.ToString();
        if (Slot.Contains(TEXT("head")) || Slot.Contains(TEXT("body")) || Slot.Contains(TEXT("combined")))
        {
            constexpr const TCHAR* LodKeys[] = { TEXT("_lod1_"), TEXT("_lod2_"), TEXT("_lod3_"), TEXT("_lod4_"), TEXT("_lod57_") };
            for (int32 Index = 0; Index < UE_ARRAY_COUNT(LodKeys); ++Index)
                if (Slot.Contains(LodKeys[Index]))
                    return DefaultFor(FaceSkinSlot(Index + 1), DefaultSkin);
            return DefaultFor(FaceSkinSlot(0), DefaultSkin);
        }
        if (Slot.Contains(TEXT("teeth")))
            return DefaultFor(FSlots::TeethSlotName, Teeth);
        if (Slot.Contains(TEXT("eyelashes")))
            return DefaultFor(Slot.Contains(TEXT("hilod")) ? FSlots::EyelashesHiLodSlotName : FSlots::EyelashesSlotName, Hidden);
        if (Slot.Contains(TEXT("eyeLeft")))
            return DefaultFor(FSlots::EyeLeftSlotName, EyeLeft);
        if (Slot.Contains(TEXT("eyeRight")))
            return DefaultFor(FSlots::EyeRightSlotName, EyeRight);
        if (Slot.Contains(TEXT("eyeEdge")))
            return DefaultFor(FSlots::EyeEdgeSlotName, LacrimalFluid ? LacrimalFluid : Hidden);
        if (Slot.Contains(TEXT("eyeshell")))
            return Occlusion;
        return Hidden;
    }
};
USkeletalMesh* ImportMesh(const FString& Folder, const FString& Name, const TSharedPtr<IDNAReader>& Reader,
    bool bFace, FString& Error)
{
    const FStringView SkeletonPath = bFace ? FMetaHumanCommonDataUtils::GetCharacterPluginFaceSkeletonPath() :
        FMetaHumanCommonDataUtils::GetCharacterPluginBodySkeletonPath();
    const FStringView PostProcessPath = bFace ? FMetaHumanCommonDataUtils::GetCharacterPluginFacePostProcessABPPath() :
        FMetaHumanCommonDataUtils::GetCharacterPluginBodyPostProcessABPPath();
    const FStringView ControlRigPath = bFace ? FMetaHumanCommonDataUtils::GetCharacterPluginFaceControlRigPath() :
        TEXTVIEW("/MetaHumanCharacter/Common/MetaHuman_ControlRig.MetaHuman_ControlRig");
    TSoftObjectPtr<USkeleton> Skeleton{ FSoftObjectPath(SkeletonPath) };
    TSoftObjectPtr<UObject> ControlRig{ FSoftObjectPath(ControlRigPath) };
    TStrongObjectPtr<USkeleton> LoadedSkeleton(Skeleton.LoadSynchronous());
    TStrongObjectPtr<UObject> LoadedRig(ControlRig.LoadSynchronous());
    TStrongObjectPtr<UAnimBlueprint> PostProcess(LoadObject<UAnimBlueprint>(nullptr, *FString(PostProcessPath)));
    if (!LoadedSkeleton.IsValid() || !LoadedRig.IsValid())
    {
        Error = FString::Printf(TEXT("%s could not load %s."), *Name,
            !LoadedSkeleton.IsValid() ? *FString(SkeletonPath) : *FString(ControlRigPath));
        return nullptr;
    }
    if (!Reader)
    {
        Error = FString::Printf(TEXT("%s lacks readable DNA."), *Name);
        return nullptr;
    }
    if (!PostProcess.IsValid() || !PostProcess->GetAnimBlueprintGeneratedClass())
    {
        Error = FString::Printf(TEXT("%s could not load its MetaHuman post-process Animation Blueprint."), *Name);
        return nullptr;
    }

    FInterchangeDnaModule& Interchange = FInterchangeDnaModule::GetModule();
    USkeletalMesh* Mesh = Interchange.ImportSync(Name, Folder, Reader, Skeleton,
        FDNAConfig::Legacy(ECoordinateSystemTransformPolicy::Transform));
    if (!Mesh || Mesh->GetSkeleton() != LoadedSkeleton.Get() || Mesh->GetLODNum() == 0)
    {
        Error = FString::Printf(TEXT("Could not create %s on the MetaHuman skeleton."), *Name);
        return nullptr;
    }

    Interchange.CreateAndAttachDNAToSkeletalMesh(Mesh, Reader);
    Mesh->SetPostProcessAnimBlueprint(PostProcess->GetAnimBlueprintGeneratedClass());
    Mesh->SetDefaultAnimatingRig(ControlRig);
    return Mesh;
}

bool ValidateMeshReader(const TSharedPtr<IDNAReader>& Reader, const FCharacterMaterials& Materials, bool bFace, FString& Error)
{
    if (bFace && Materials.bAnimatedFaceMaps && Reader &&
        (Reader->GetLODCount() == 0 || Reader->GetAnimatedMapIndicesForLOD(0).IsEmpty()))
    {
        Error = TEXT("The face DNA has no RigLogic animated material curves for the local face delta maps.");
        return false;
    }
    return true;
}

bool ConfigureMesh(USkeletalMesh& Mesh, const FCharacterMaterials& Materials, bool bFace, FString& Error)
{
    if (!USkelMeshDNAUtils::GetMeshDNAAsset(&Mesh))
    {
        Error = FString::Printf(TEXT("Could not attach DNA to %s."), *Mesh.GetName());
        return false;
    }
    TSet<FName> FoundSlots;
    for (const FSkeletalMaterial& Material : Mesh.GetMaterials())
        FoundSlots.Add(Material.MaterialSlotName);
    if (!Materials.Links.CheckAssigned(bFace, FoundSlots, Error))
        return false;

    const UMaterialInstanceConstant* Teeth = Materials.Generated(true, FSlots::TeethSlotName);
    const UMaterialInstanceConstant* Lashes = Materials.Generated(true, FSlots::EyelashesSlotName);
    const UMaterialInstanceConstant* LashesHiLod = Materials.Generated(true, FSlots::EyelashesHiLodSlotName);
    bool bTeethAssigned = false;
    bool bLashesAssigned = false;
    for (FSkeletalMaterial& Material : Mesh.GetMaterials())
    {
        UMaterialInterface* Instance = Materials.ForSlot(Material.MaterialSlotName, bFace);
        Material.MaterialInterface = Instance;
        bTeethAssigned |= Teeth && Instance == Teeth;
        bLashesAssigned |= (Lashes && Instance == Lashes) || (LashesHiLod && Instance == LashesHiLod);
    }
    if (bFace && ((Teeth && !bTeethAssigned) || ((Lashes || LashesHiLod) && !bLashesAssigned)))
    {
        Error = TEXT("The imported face is missing the material slots required by the selected mouth appearance.");
        return false;
    }
    Mesh.PostEditChange();
    FAssetCompilingManager::Get().FinishAllCompilation();
    return true;
}

bool SaveConfiguredMesh(USkeletalMesh& Mesh, FString& Error)
{
    return SaveAsset(USkelMeshDNAUtils::GetMeshDNAAsset(&Mesh), Error) && SaveAsset(&Mesh, Error);
}

USkeletalMesh* CreateMesh(const FString& Folder, const FString& Name, TArray<uint8>& Buffer,
    const FCharacterMaterials& Materials, bool bFace, FString& Error, bool bSave = true)
{
    const TSharedPtr<IDNAReader> Reader = ReadDNAFromBuffer(&Buffer);
    if (!ValidateMeshReader(Reader, Materials, bFace, Error))
        return nullptr;
    USkeletalMesh* Mesh = ImportMesh(Folder, Name, Reader, bFace, Error);
    return Mesh && ConfigureMesh(*Mesh, Materials, bFace, Error) && (!bSave || SaveConfiguredMesh(*Mesh, Error)) ? Mesh : nullptr;
}
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsAnimatedFaceMaps()
{
    return true;
}

bool BuildHumanDuckOutfitPreviewRig(TArray<uint8>& Head, TArray<uint8>& Body, const FString& Folder,
    TStrongObjectPtr<USkeletalMesh>& FittedHead, TStrongObjectPtr<USkeletalMesh>& FittedBody, FString& Error)
{
    TMap<FName, FVector> Witness;
    if (!AlignHumanDuckFaceBind(Head, Body, Witness, Error))
        return false;
    const FHumanDuckMaterialInstances Links;
    FCharacterMaterials Materials(Links, true);
    if (!Materials.Load())
    {
        Error = TEXT("The local MetaHuman Creator core materials are unavailable.");
        return false;
    }
    FittedBody.Reset(CreateMesh(Folder, TEXT("PreviewBody"), Body, Materials, false, Error, false));
    if (!FittedBody.IsValid())
        return false;
    FittedHead.Reset(CreateMesh(Folder, TEXT("PreviewFace"), Head, Materials, true, Error, false));
    return FittedHead.IsValid();
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsCavityTextures()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsCavityVisibility()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsGroomHighlights()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsHairBaseMaterial()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsEyePaletteCoordinates()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsOutfitHammer()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsOutfitClamp()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsOutfitCustomRegion()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsOutfitUvResize()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsOutfitNormalize()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SetMouthAppearance(UMetaHumanCharacter* Character, FLinearColor TeethColor,
    FLinearColor GumColor, FLinearColor PlaqueColor, float PlaqueAmount, int32 LashStyle, bool bLashesEnabled,
    FLinearColor LashDyeColor, float LashRoughness)
{
    auto Fraction = [](float Value) { return FMath::IsFinite(Value) && Value >= 0.0f && Value <= 1.0f; };
    auto Color = [&](const FLinearColor& Value) { return Fraction(Value.R) && Fraction(Value.G) && Fraction(Value.B); };
    if (!IsValid(Character) || !Color(TeethColor) || !Color(GumColor) || !Color(PlaqueColor) || !Color(LashDyeColor) ||
        !Fraction(PlaqueAmount) || !Fraction(LashRoughness) || LashStyle < 0 ||
        LashStyle >= static_cast<int32>(EMetaHumanCharacterEyelashesType::Count))
        return false;

    // The imported DNA already contains the geometry. Keep this material assignment separate
    // from Creator's variant solver so the original face vertices and controls remain intact.
    FMetaHumanCharacterHeadModelSettings& Settings = Character->HeadModelSettings;
    Settings.Teeth.TeethColor = FLinearColor(TeethColor.R, TeethColor.G, TeethColor.B);
    Settings.Teeth.GumColor = FLinearColor(GumColor.R, GumColor.G, GumColor.B);
    Settings.Teeth.PlaqueColor = FLinearColor(PlaqueColor.R, PlaqueColor.G, PlaqueColor.B);
    Settings.Teeth.PlaqueAmount = PlaqueAmount;
    Settings.Eyelashes.Type = bLashesEnabled ? static_cast<EMetaHumanCharacterEyelashesType>(LashStyle) :
        EMetaHumanCharacterEyelashesType::None;
    Settings.Eyelashes.DyeColor = FLinearColor(LashDyeColor.R, LashDyeColor.G, LashDyeColor.B);
    Settings.Eyelashes.Roughness = LashRoughness;
    Settings.Eyelashes.bEnableGrooms = false;
    Character->GetOutermost()->GetMetaData().SetValue(Character, MouthAppearanceKey, TEXT("1"));
    Character->MarkPackageDirty();
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SetLashPigment(UMetaHumanCharacter* Character, FLinearColor LashDyeColor,
    float Melanin, float Redness)
{
    const auto Fraction = [](float Value) { return FMath::IsFinite(Value) && Value >= 0.f && Value <= 1.f; };
    if (!IsValid(Character) || !Fraction(LashDyeColor.R) || !Fraction(LashDyeColor.G) || !Fraction(LashDyeColor.B) ||
        !Fraction(Melanin) || !Fraction(Redness))
        return false;

    auto& Eyelashes = Character->HeadModelSettings.Eyelashes;
    Eyelashes.DyeColor = FLinearColor(LashDyeColor.R, LashDyeColor.G, LashDyeColor.B);
    Eyelashes.Melanin = Melanin;
    Eyelashes.Redness = Redness;
    Character->GetOutermost()->GetMetaData().SetValue(Character, MouthAppearanceKey, TEXT("1"));
    Character->MarkPackageDirty();
    return true;
}

FString UHumanDuckOfflineAssemblyLibrary::SetSurfaceAppearance(UMetaHumanCharacter* Character, const FString& SurfaceJson)
{
    if (!IsValid(Character))
        return TEXT("Invalid MetaHuman Character.");
    FString Error;
    FHumanDuckSurfaceAppearance Appearance;
    if (!FHumanDuckSurfaceAppearance::Read(SurfaceJson, Appearance, Error))
        return Error;
    Appearance.Store(*Character);
    Character->GetOutermost()->GetMetaData().SetValue(Character, FHumanDuckSurfaceAppearance::MetadataKey, *SurfaceJson);
    Character->MarkPackageDirty();
    return {};
}

static UBlueprint* AssembleCharacter(UMetaHumanCharacter* Character, const FString& WardrobePath,
    const TMap<FString, FString>& TextureFiles, FString& Error, int32 MinimumLod = 0, const FNativeGroom* Groom = nullptr,
    TArray<FString>* GroomStyleReport = nullptr, const FNativeOutfitRequest* Outfit = nullptr,
    TArray<FString>* OutfitReport = nullptr, const FNativeClothRequest* Cloth = nullptr)
{
    if (MinimumLod != 0 && MinimumLod != 2 && MinimumLod != 4)
    {
        Error = TEXT("The assembly minimum LOD must be 0, 2 or 4.");
        return nullptr;
    }
    if (MinimumLod && (Groom || Outfit || Cloth))
    {
        Error = TEXT("External native Groom, Outfit and Cloth require the full-detail assembly profile.");
        return nullptr;
    }
    if (!IsValid(Character) || !Character->HasFaceDNA() || !Character->HasBodyDNA())
    {
        Error = TEXT("The MetaHuman Character must contain both full DNA files.");
        return nullptr;
    }

    const FString Folder = Character->GetOutermost()->GetName() + TEXT("_Assembled");
    const FString Name = TEXT("BP_") + Character->GetName();
    const FString PackageName = Folder / Name;
    if (FPackageName::DoesPackageExist(PackageName))
    {
        Error = TEXT("An assembled Blueprint already exists for this Character.");
        return nullptr;
    }

    FHumanDuckWardrobePayload WardrobePayload;
    if (!ReadHumanDuckWardrobe(WardrobePath, WardrobePayload, Error))
        return nullptr;
    if (WardrobePayload.HasAuthoredGroom(TEXT("hair")) && Groom)
    {
        Error = TEXT("An authored hair Groom and a legacy hair Groom cannot occupy the same slot.");
        return nullptr;
    }
    if (MinimumLod && WardrobePayload.Items.ContainsByPredicate(
        [](const FHumanDuckWardrobeItem& Item) { return Item.AuthoredGroom.IsSet(); }))
    {
        Error = TEXT("Authored Groom assets require the full-detail assembly profile.");
        return nullptr;
    }
    const bool bLocalTop = !Outfit && !Cloth && WardrobePayload.Items.ContainsByPredicate(
        [](const FHumanDuckWardrobeItem& Item) { return Item.Slot == TEXT("top"); });
    const bool bStage = MinimumLod != 0 || WardrobePayload.bNativeFacialGroom || WardrobePayload.bHasFiberRoughness;
    TStrongObjectPtr<USkeletalMesh> Face;
    TStrongObjectPtr<USkeletalMesh> Body;
    TStrongObjectPtr<UMaterial> FacialGroomMaterial;
    TArray<FHumanDuckNativeFacialGroom> FacialGrooms;
    TArray<uint8> BodyDna = Character->GetBodyDNABuffer();
    TArray<uint8> FaceDna = Character->GetFaceDNABuffer();
    TMap<FName, FVector> FaceWitnessShiftsCm;

    FHumanDuckMaterialInstances MaterialLinks;
    if (!FHumanDuckMaterialInstances::ReadCharacter(*Character, MaterialLinks, Error))
        return nullptr;
    FCharacterMaterials Materials(MaterialLinks, bStage);
    if (!Materials.Load())
    {
        Error = TEXT("Install the local MetaHuman Creator core content before assembling.");
        return nullptr;
    }
    FHumanDuckMaterialTextures Textures;
    const auto SaveTextures = [&]()
    {
        for (const auto& Texture : Textures.Assets)
        {
            if (!Texture.IsValid())
                continue;
            FAssetRegistryModule::AssetCreated(Texture.Get());
            if (!SaveAsset(Texture.Get(), Error))
                return false;
        }
        return true;
    };
    bool bUseDefaultLocalSkin = false;
    if (MaterialLinks.ShouldInheritUIAndSource())
    {
        if (Character->GetOutermost()->GetMetaData().HasValue(Character, MouthAppearanceKey) &&
            !Materials.ApplyMouthAppearance(Folder, Character->HeadModelSettings, Error))
            return nullptr;
        const FString& Surface = Character->GetOutermost()->GetMetaData().GetValue(Character, FHumanDuckSurfaceAppearance::MetadataKey);
        FHumanDuckSurfaceAppearance Appearance;
        if ((!Surface.IsEmpty() && !FHumanDuckSurfaceAppearance::Read(Surface, Appearance, Error)) ||
            !Textures.Load(Folder, TextureFiles, Error))
            return nullptr;
        // The unified fallback gives the visible chest and neck different tones. Use the
        // same head and body preview materials as edited skin when both sides are unassigned.
        bUseDefaultLocalSkin = bLocalTop && !Appearance.bSkin && !Materials.HasLinkedSkin() &&
            !Textures.HasRegion(true) && !Textures.HasRegion(false);
        Appearance.bSkin |= bUseDefaultLocalSkin;
        if (!bStage && !SaveTextures())
            return nullptr;
        if (!Materials.ApplySurfaceAppearance(Folder, Appearance, Textures, bLocalTop, Error) ||
            !Materials.CompleteLinkedChildren(Folder, Error))
            return nullptr;
    }
    if (bLocalTop && !bUseDefaultLocalSkin && !Materials.HideStockTopUnderwear(Folder, Error))
        return nullptr;
    if (!AlignHumanDuckFaceBind(FaceDna, BodyDna, FaceWitnessShiftsCm, Error))
        return nullptr;
    if (bStage)
    {
        Face.Reset(CreateMesh(Folder, TEXT("SK_Face"), FaceDna, Materials, true, Error, false));
        if (!Face.IsValid())
            return nullptr;
        if (MinimumLod)
        {
            Body.Reset(CreateMesh(Folder, TEXT("SK_Body"), BodyDna, Materials, false, Error, false));
            if (!Body.IsValid())
                return nullptr;
            if (Face->GetLODNum() <= MinimumLod || Body->GetLODNum() <= MinimumLod / 2)
            {
                Error = FString::Printf(TEXT("The selected assembly profile requires face LOD%d and body LOD%d."),
                    MinimumLod, MinimumLod / 2);
                return nullptr;
            }
        }
        // Bind against the final, configured Face. The engine invalidates bindings when its render data changes.
        if (WardrobePayload.bNativeFacialGroom &&
            !BuildHumanDuckNativeFacialGrooms(WardrobePayload, Folder, *Face.Get(), FaceWitnessShiftsCm,
                FacialGroomMaterial, FacialGrooms, Error))
            return nullptr;
        if (!SaveTextures() || !Materials.SaveDeferred(Error))
            return nullptr;
    }
    if (!Body.IsValid())
        Body.Reset(CreateMesh(Folder, TEXT("SK_Body"), BodyDna, Materials, false, Error));
    else if (!SaveConfiguredMesh(*Body.Get(), Error))
        return nullptr;
    if (!Body.IsValid())
        return nullptr;
    if (Cloth && !ValidateHumanDuckNativeCloth(Cloth->Asset, *Body.Get(), Cloth->Report, Error))
        return nullptr;
    if (!Face.IsValid())
        Face.Reset(CreateMesh(Folder, TEXT("SK_Face"), FaceDna, Materials, true, Error));
    else if (!SaveConfiguredMesh(*Face.Get(), Error))
        return nullptr;
    if (!Face.IsValid())
        return nullptr;

    TStrongObjectPtr<UGroomBindingAsset> GroomBinding;
    if (Groom)
    {
        GroomBinding.Reset(Groom->Bind(Folder, *Face.Get(), Error));
        if (!GroomBinding.IsValid())
            return nullptr;
    }

    TStrongObjectPtr<UMaterial> WardrobeMaterial;
    TArray<FHumanDuckWardrobeAsset> Wardrobe;
    TArray<TStrongObjectPtr<UMaterialInstanceConstant>> OutfitMaterials;
    int32 OutfitLODCount = 0;
    if (Outfit)
    {
        FHumanDuckNativeOutfit Fitted;
        if (!BuildHumanDuckNativeOutfit(*Character, *Face.Get(), *Body.Get(), Folder, *Outfit->Asset,
            Outfit->SourceSize, Outfit->Fitting, Outfit->Palette, Fitted, Error))
            return nullptr;
        if (!Fitted.SkeletalMesh.IsValid() || Fitted.SkeletalMesh->GetLODNum() == 0)
        {
            Error = TEXT("Native Outfit fitting did not produce a usable skeletal mesh.");
            return nullptr;
        }
        OutfitLODCount = Fitted.SkeletalMesh->GetLODNum();
        OutfitMaterials = MoveTemp(Fitted.Materials);
        Fitted.SkeletalMesh->GetOutermost()->GetMetaData().SetValue(Fitted.SkeletalMesh.Get(),
            TEXT("HumanDuck.NativeOutfitSource"), *Outfit->Asset->GetPathName());
        check(OutfitReport);
        OutfitReport->Append(MoveTemp(Fitted.Report));
        OutfitReport->Add(FString::Printf(TEXT("mesh=%s"), *Fitted.SkeletalMesh->GetPathName()));
        Wardrobe.Add({ NativeOutfitComponent, Outfit->Asset->GetName(), false, MoveTemp(Fitted.SkeletalMesh) });
    }
    if (!BuildHumanDuckWardrobe(WardrobePayload, Folder, *Body.Get(), *Face.Get(), FaceWitnessShiftsCm,
        Groom != nullptr, Outfit != nullptr || Cloth != nullptr, WardrobeMaterial, Wardrobe, Error))
        return nullptr;
    const auto SaveWardrobeMaterial = [&](UMaterial* Material)
    {
        if (!Material)
            return true;
        FAssetRegistryModule::AssetCreated(Material);
        return SaveAsset(Material, Error);
    };
    if (!SaveWardrobeMaterial(WardrobeMaterial.Get()) || !SaveWardrobeMaterial(FacialGroomMaterial.Get()))
        return nullptr;
    for (const FHumanDuckWardrobeAsset& Asset : Wardrobe)
    {
        if (!SaveWardrobeMaterial(Asset.MaterialOverride.Get()))
            return nullptr;
        Asset.Mesh->GetOutermost()->GetMetaData().SetValue(Asset.Mesh.Get(), TEXT("HumanDuck.WardrobeItem"), *Asset.DisplayName);
        FAssetRegistryModule::AssetCreated(Asset.Mesh.Get());
        if (!SaveAsset(Asset.Mesh.Get(), Error))
            return nullptr;
    }
    for (const FHumanDuckNativeFacialGroom& Slot : FacialGrooms)
    {
        if (!SaveWardrobeMaterial(Slot.MaterialOverride.Get()))
            return nullptr;
        for (const auto& Mesh : Slot.FittedMeshes)
        {
            FAssetRegistryModule::AssetCreated(Mesh.Get());
            if (!SaveAsset(Mesh.Get(), Error))
                return nullptr;
        }
        if (Slot.bOwnsGroom)
        {
            if (!Slot.AuthoredSource.IsEmpty())
                Slot.Groom->GetOutermost()->GetMetaData().SetValue(Slot.Groom.Get(), TEXT("HumanDuck.AuthoredGroomSource"), *Slot.AuthoredSource);
            FAssetRegistryModule::AssetCreated(Slot.Groom.Get());
            if (!SaveAsset(Slot.Groom.Get(), Error))
                return nullptr;
        }
        if (!SaveAsset(Slot.Binding.Get(), Error))
            return nullptr;
    }

    UBlueprint* Blueprint = FKismetEditorUtilities::CreateBlueprint(AActor::StaticClass(), CreatePackage(*PackageName),
        FName(Name), BPTYPE_Normal, UBlueprint::StaticClass(), UBlueprintGeneratedClass::StaticClass());
    if (!Blueprint)
    {
        Error = TEXT("Could not create the character Blueprint.");
        return nullptr;
    }
    USimpleConstructionScript* Script = Blueprint->SimpleConstructionScript;
    USCS_Node* BodyNode = Script->CreateNode(USkeletalMeshComponent::StaticClass(), TEXT("Body"));
    USCS_Node* FaceNode = Script->CreateNode(USkeletalMeshComponent::StaticClass(), TEXT("Face"));
    CastChecked<USkeletalMeshComponent>(BodyNode->ComponentTemplate)->SetSkeletalMesh(Body.Get());
    CastChecked<USkeletalMeshComponent>(FaceNode->ComponentTemplate)->SetSkeletalMesh(Face.Get());
    Script->AddNode(BodyNode);
    BodyNode->AddChildNode(FaceNode);
    constexpr TCHAR GroomComponentName[] = TEXT("WardrobeNativeGroom");
    if (Groom)
    {
        USCS_Node* Node = Script->CreateNode(UGroomComponent::StaticClass(), GroomComponentName);
        auto* Component = CastChecked<UGroomComponent>(Node->ComponentTemplate);
        Component->SetGroomAsset(Groom->Asset, GroomBinding.Get());
        FaceNode->AddChildNode(Node);
        check(GroomStyleReport);
        if (!Groom->ApplyStyle(Folder, *Component, *GroomStyleReport, Error))
            return nullptr;
    }
    for (const FHumanDuckNativeFacialGroom& Slot : FacialGrooms)
    {
        USCS_Node* Node = Script->CreateNode(UGroomComponent::StaticClass(), Slot.Component);
        auto* Component = CastChecked<UGroomComponent>(Node->ComponentTemplate);
        Component->SetGroomAsset(Slot.Groom.Get(), Slot.Binding.Get(), false);
        for (int32 Index = 0; Index < Slot.AuthoredMaterials.Num(); ++Index)
            if (Slot.AuthoredMaterials[Index])
                Component->SetMaterial(Index, Slot.AuthoredMaterials[Index].Get());
        if (!ApplyHumanDuckAuthoredGroomStyle(Slot, Folder, *Component, Error))
            return nullptr;
        FaceNode->AddChildNode(Node);
    }
    for (const FHumanDuckWardrobeAsset& Asset : Wardrobe)
    {
        USCS_Node* Node = Script->CreateNode(USkeletalMeshComponent::StaticClass(), Asset.Component);
        auto* Component = CastChecked<USkeletalMeshComponent>(Node->ComponentTemplate);
        Component->SetSkeletalMesh(Asset.Mesh.Get());
        Component->SetCollisionProfileName(TEXT("NoCollision"));
        (Asset.bFace ? FaceNode : BodyNode)->AddChildNode(Node);
    }
    if (Cloth)
    {
        USCS_Node* Node = Script->CreateNode(UChaosClothComponent::StaticClass(), NativeClothComponent);
        auto* Component = CastChecked<UChaosClothComponent>(Node->ComponentTemplate);
        Component->SetAsset(&Cloth->Asset);
        Component->SetEnableSimulation(true);
        BodyNode->AddChildNode(Node);
    }

    USCS_Node* LodNode = Script->CreateNode(ULODSyncComponent::StaticClass(), TEXT("LODSync"));
    ULODSyncComponent* Lod = CastChecked<ULODSyncComponent>(LodNode->ComponentTemplate);
    Lod->NumLODs = Face->GetLODNum();
    Lod->MinLOD = MinimumLod;
    Lod->ComponentsToSync = { { TEXT("Body"), ESyncOption::Drive }, { TEXT("Face"), ESyncOption::Drive } };
    if (Groom)
        Lod->ComponentsToSync.Add({ GroomComponentName, ESyncOption::Passive });
    for (const FHumanDuckNativeFacialGroom& Slot : FacialGrooms)
    {
        Lod->ComponentsToSync.Add({ Slot.Component, ESyncOption::Passive });
        if (!Slot.bAuthored)
            Lod->CustomLODMapping.Add(Slot.Component).Mapping.Init(0, Lod->NumLODs);
    }
    const auto MapBodyLods = [Lod](FName Component, int32 NumLODs)
    {
        TArray<int32>& Mapping = Lod->CustomLODMapping.Add(Component).Mapping;
        for (int32 Index = 0; Index < Lod->NumLODs; ++Index)
            Mapping.Add(FMath::Min(Index / 2, NumLODs - 1));
    };
    MapBodyLods(TEXT("Body"), Body->GetLODNum());
    if (Outfit)
    {
        Lod->ComponentsToSync.Add({ NativeOutfitComponent, ESyncOption::Passive });
        MapBodyLods(NativeOutfitComponent, OutfitLODCount);
    }
    if (Cloth)
    {
        Lod->ComponentsToSync.Add({ NativeClothComponent, ESyncOption::Passive });
        MapBodyLods(NativeClothComponent, Cloth->Asset.GetLODNum());
    }
    Script->AddNode(LodNode);

    FKismetEditorUtilities::CompileBlueprint(Blueprint);
    if (!Wardrobe.IsEmpty() && Blueprint->Status != BS_Error && Blueprint->GeneratedClass)
    {
        if (!WireHumanDuckWardrobe(*Blueprint, Wardrobe, BodyNode->GetVariableName(), FaceNode->GetVariableName(), Error))
            return nullptr;
        FKismetEditorUtilities::CompileBlueprint(Blueprint);
    }
    if (Blueprint->Status == BS_Error || !Blueprint->GeneratedClass)
    {
        Error = TEXT("The character Blueprint failed to compile.");
        return nullptr;
    }
    FAssetRegistryModule::AssetCreated(Blueprint);
    for (const auto& Material : OutfitMaterials)
        if (!SaveAsset(Material.Get(), Error))
            return nullptr;
    return SaveAsset(Blueprint, Error) ? Blueprint : nullptr;
}

bool ConfigureHumanDuckLiveNativeGroom(UGroomComponent& Component, UGroomAsset& Groom, USkeletalMesh* Source,
    USkeletalMesh& Target, int32 MatchingSection, const FString& StyleJson, FString& Error)
{
    FNativeGroom Request { &Groom, Source, MatchingSection };
    if (!Request.ReadOptionalStyle(StyleJson))
    {
        Error = TEXT("Native Groom preview requires a valid Groom, scalp section and styling values.");
        return false;
    }
    TStrongObjectPtr<UGroomBindingAsset> Binding(Request.Bind({}, Target, Error, true));
    if (!Binding.IsValid())
        return false;
    Component.SetGroomAsset(&Groom, Binding.Get());
    TArray<FString> Report;
    return Request.ApplyStyle({}, Component, Report, Error, true);
}

bool ValidateHumanDuckAuthoredGroomStyle(const FString& StyleJson)
{
    FNativeGroom Request{};
    return Request.ReadStyle(StyleJson);
}

bool ApplyHumanDuckAuthoredGroomStyle(const FHumanDuckNativeFacialGroom& Asset, const FString& Folder,
    UGroomComponent& Component, FString& Error, bool bTransient)
{
    if (Asset.AuthoredStyle.IsEmpty())
        return true;
    FNativeGroom Request{Asset.Groom.Get(), nullptr, 0};
    TArray<FString> Report;
    if (Request.ReadOptionalStyle(Asset.AuthoredStyle) &&
        Request.ApplyStyle(Folder, Component, Report, Error, bTransient, Asset.AuthoredSource, Asset.Component))
    {
        if (Report.ContainsByPredicate([](const FString& Entry) { return Entry.EndsWith(TEXT(":applied")); }))
            return true;
        Error = FString::Printf(TEXT("No authored style parameters are supported for Groom %s."), *Asset.AuthoredSource);
    }
    else if (Error.IsEmpty())
        Error = FString::Printf(TEXT("Invalid material settings for Groom %s."), *Asset.AuthoredSource);
    return false;
}

UBlueprint* UHumanDuckOfflineAssemblyLibrary::Assemble(UMetaHumanCharacter* Character, FString& Error)
{
    return AssembleCharacter(Character, {}, {}, Error);
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsFacialWardrobe()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsNativeFacialGroom()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsAuthoredWardrobeGroom()
{
    return true;
}

bool UHumanDuckOfflineAssemblyLibrary::SupportsAuthoredGroomStyle()
{
    return true;
}

static UGroomBindingAsset* PrepareCreatorPreviewGroom(USkeletalMesh* Face, UGroomBindingAsset* StockBinding,
    const TCHAR* Slot, const FString& Suffix, FString& Error)
{
    UGroomAsset* StockGroom = StockBinding ? StockBinding->GetGroom() : nullptr;
    USkeletalMesh* Source = StockBinding ? StockBinding->GetSourceSkeletalMesh() : nullptr;
    if (!Source && StockBinding)
        Source = StockBinding->GetTargetSkeletalMesh();
    const FString FacePackage = Face ? Face->GetOutermost()->GetName() : FString();
    if (!Face || !FacePackage.StartsWith(TEXT("/Game/HumanDuck/")) ||
        !FacePackage.EndsWith(TEXT("_Assembled/SK_Face")) || !Source || !StockGroom)
    {
        Error = TEXT("A saved HumanDuck face and a local Creator Groom with a skeletal binding are required.");
        return nullptr;
    }

    FHumanDuckWardrobePayload Payload;
    FHumanDuckWardrobeItem& Item = Payload.Items.AddDefaulted_GetRef();
    Item.Slot = Slot;
    Item.bFace = true;
    Item.GroomSuffix = Suffix;
    Item.AuthoredGroom.Emplace();
    Item.AuthoredGroom->Groom = StockGroom->GetPathName();
    Item.AuthoredGroom->SourceMesh = Source->GetPathName();
    Item.AuthoredGroom->Binding = StockBinding->GetPathName();
    Item.AuthoredGroom->MatchingSection = StockBinding->GetMatchingSection();

    TStrongObjectPtr<UMaterial> UnusedMaterial;
    TArray<FHumanDuckNativeFacialGroom> Grooms;
    if (!BuildHumanDuckNativeFacialGrooms(Payload, FPackageName::GetLongPackagePath(FacePackage), *Face,
        {}, UnusedMaterial, Grooms, Error))
        return nullptr;

    const FHumanDuckNativeFacialGroom& Fitted = Grooms[0];
    if (!Fitted.bOwnsGroom || !Fitted.Binding.IsValid())
    {
        Error = FString::Printf(TEXT("Creator Groom %s was not fitted to the target face."), *Suffix);
        return nullptr;
    }
    for (const auto& Mesh : Fitted.FittedMeshes)
    {
        FAssetRegistryModule::AssetCreated(Mesh.Get());
        if (!SaveAsset(Mesh.Get(), Error))
            return nullptr;
    }
    Fitted.Groom->GetOutermost()->GetMetaData().SetValue(Fitted.Groom.Get(), TEXT("HumanDuck.AuthoredGroomSource"), *Fitted.AuthoredSource);
    FAssetRegistryModule::AssetCreated(Fitted.Groom.Get());
    if (!SaveAsset(Fitted.Groom.Get(), Error) || !SaveAsset(Fitted.Binding.Get(), Error))
        return nullptr;
    return Fitted.Binding.Get();
}

UGroomBindingAsset* UHumanDuckOfflineAssemblyLibrary::PrepareLongStraightScalpGroom(USkeletalMesh* Face,
    UGroomBindingAsset* StockBinding, FString& Error)
{
    constexpr TCHAR StockPath[] = TEXT("/MetaHumanCharacter/Optional/Grooms/Bindings/Hair/Hair_L_Straight_Binding.Hair_L_Straight_Binding");
    if (!StockBinding || StockBinding->GetPathName() != StockPath)
    {
        Error = TEXT("The local Creator Hair_L_Straight binding is required.");
        return nullptr;
    }
    return PrepareCreatorPreviewGroom(Face, StockBinding, TEXT("hair"), TEXT("Hair_LongStraight"), Error);
}

UGroomBindingAsset* UHumanDuckOfflineAssemblyLibrary::PrepareCreatorEyelashGroom(USkeletalMesh* Face,
    UGroomBindingAsset* StockBinding, FString& Error)
{
    static const TCHAR* Styles[] = { TEXT("S_Sparse"), TEXT("S_Fine"), TEXT("S_Thin"), TEXT("L_SlightCurl"),
        TEXT("L_Curl"), TEXT("L_ThickCurl") };
    if (StockBinding)
    {
        const FString Path = StockBinding->GetPathName();
        for (const TCHAR* Style : Styles)
        {
            const FString Suffix = FString(TEXT("Eyelashes_")) + Style;
            const FString Name = Suffix + TEXT("_Binding");
            if (Path == FString(TEXT("/MetaHumanCharacter/Optional/Grooms/Bindings/Eyelashes/")) + Name + TEXT(".") + Name)
                return PrepareCreatorPreviewGroom(Face, StockBinding, TEXT("eyelashes"), Suffix, Error);
        }
    }
    Error = TEXT("An installed MetaHuman Creator eyelash binding is required.");
    return nullptr;
}

UBlueprint* UHumanDuckOfflineAssemblyLibrary::AssembleWithWardrobe(UMetaHumanCharacter* Character, const FString& WardrobePath, FString& Error)
{
    if (WardrobePath.IsEmpty())
    {
        Error = TEXT("Wardrobe assembly requires a validated local payload.");
        return nullptr;
    }
    return AssembleCharacter(Character, WardrobePath, {}, Error);
}

UBlueprint* UHumanDuckOfflineAssemblyLibrary::AssembleWithLocalAssets(UMetaHumanCharacter* Character,
    const FString& WardrobePath, const TMap<FString, FString>& TextureFiles, FString& Error)
{
    if (TextureFiles.IsEmpty())
    {
        Error = TEXT("Local texture assembly requires at least one validated image.");
        return nullptr;
    }
    return AssembleCharacter(Character, WardrobePath, TextureFiles, Error);
}

UBlueprint* UHumanDuckOfflineAssemblyLibrary::AssembleWithMinimumLod(UMetaHumanCharacter* Character,
    const FString& WardrobePath, const TMap<FString, FString>& TextureFiles, int32 MinimumLod, FString& Error)
{
    return AssembleCharacter(Character, WardrobePath, TextureFiles, Error, MinimumLod);
}

UBlueprint* UHumanDuckOfflineAssemblyLibrary::AssembleWithNativeGroom(UMetaHumanCharacter* Character,
    const FString& WardrobePath, const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
    int32 MatchingSection, const FString& GroomStyleJson, TArray<FString>& GroomStyleReport, FString& Error)
{
    FNativeGroom Request { Groom, GroomSourceMesh, MatchingSection };
    if (!IsValid(Groom) || MatchingSection < 0 || MatchingSection > 63 || !Request.ReadStyle(GroomStyleJson))
    {
        Error = TEXT("Native Groom assembly requires a valid local Groom, scalp section and styling values.");
        return nullptr;
    }
    GroomStyleReport.Reset();
    return AssembleCharacter(Character, WardrobePath, TextureFiles, Error, 0, &Request, &GroomStyleReport);
}

static UBlueprint* AssembleNativeWardrobe(UMetaHumanCharacter* Character,
    const FString& WardrobePath, const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
    int32 MatchingSection, const FString& GroomStyleJson, const FString& NativeOutfitPath, const FString& NativeOutfitSourceSize,
    const FHumanDuckOutfitFitting& Fitting, TArray<FString>& GroomStyleReport, TArray<FString>& OutfitReport, FString& Error,
    const FHumanDuckOutfitPalette* Palette = nullptr)
{
    GroomStyleReport.Reset();
    OutfitReport.Reset();
    FNativeGroom GroomRequest { Groom, GroomSourceMesh, MatchingSection };
    if (!GroomRequest.ReadOptionalStyle(GroomStyleJson))
    {
        Error = TEXT("Native Groom assembly requires a valid local Groom, scalp section and styling values.");
        return nullptr;
    }

    FNativeOutfitRequest OutfitRequest { nullptr, NAME_None, {} };
    TStrongObjectPtr<UChaosOutfitAsset> Outfit;
    if (!NativeOutfitPath.IsEmpty())
    {
        if (NativeOutfitPath.Len() > 512 || NativeOutfitPath.Contains(TEXT(":")) ||
            !FPackageName::IsValidObjectPath(NativeOutfitPath) || NativeOutfitSourceSize.Len() > 128)
        {
            Error = TEXT("Native Outfit assembly requires a fully qualified local Chaos Outfit asset path and a valid source size.");
            return nullptr;
        }
        Outfit.Reset(LoadObject<UChaosOutfitAsset>(nullptr, *NativeOutfitPath));
        if (!Outfit.IsValid())
        {
            Error = FString::Printf(TEXT("Cannot find a local Chaos Outfit asset at %s."), *NativeOutfitPath);
            return nullptr;
        }
        OutfitRequest = { Outfit.Get(), FName(*NativeOutfitSourceSize), Fitting, Palette };
    }
    else if (!NativeOutfitSourceSize.IsEmpty() || Fitting.PruneSkinWeights.IsSet() ||
        Fitting.RelaxSkinWeights.IsSet() || Fitting.HammerSkinWeights.IsSet() || Fitting.ClampSkinWeights.IsSet() ||
        Fitting.CustomRegionResizing.IsSet() || Fitting.ResizeUVs.IsSet() || Fitting.NormalizeSkinWeights.IsSet() || Palette)
    {
        Error = TEXT("Select a local Chaos Outfit asset before specifying a source size or fitting override.");
        return nullptr;
    }
    return AssembleCharacter(Character, WardrobePath, TextureFiles, Error, 0, Groom ? &GroomRequest : nullptr,
        &GroomStyleReport, Outfit ? &OutfitRequest : nullptr, &OutfitReport);
}

UBlueprint* UHumanDuckOfflineAssemblyLibrary::AssembleWithNativeWardrobe(UMetaHumanCharacter* Character,
    const FString& WardrobePath, const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
    int32 MatchingSection, const FString& GroomStyleJson, const FString& NativeOutfitPath, const FString& NativeOutfitSourceSize,
    TArray<FString>& GroomStyleReport, TArray<FString>& OutfitReport, FString& Error)
{
    return AssembleNativeWardrobe(Character, WardrobePath, TextureFiles, Groom, GroomSourceMesh, MatchingSection,
        GroomStyleJson, NativeOutfitPath, NativeOutfitSourceSize, {}, GroomStyleReport, OutfitReport, Error);
}

UBlueprint* UHumanDuckOfflineAssemblyLibrary::AssembleWithNativeWardrobePrune(UMetaHumanCharacter* Character,
    const FString& WardrobePath, const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
    int32 MatchingSection, const FString& GroomStyleJson, const FString& NativeOutfitPath, const FString& NativeOutfitSourceSize,
    bool bPruneSkinWeights, TArray<FString>& GroomStyleReport, TArray<FString>& OutfitReport, FString& Error)
{
    return AssembleNativeWardrobe(Character, WardrobePath, TextureFiles, Groom, GroomSourceMesh, MatchingSection,
        GroomStyleJson, NativeOutfitPath, NativeOutfitSourceSize, { bPruneSkinWeights, {}, {}, {}, {}, {}, {} }, GroomStyleReport, OutfitReport, Error);
}

static bool ReadNativeOutfitFitting(const TMap<FString, bool>& FittingOptions, bool bRequireAdvanced,
    FHumanDuckOutfitFitting& Fitting, FString& Error)
{
    const bool* Prune = FittingOptions.Find(TEXT("PruneSkinWeights"));
    const bool* Relax = FittingOptions.Find(TEXT("RelaxSkinWeights"));
    const bool* Hammer = FittingOptions.Find(TEXT("HammerSkinWeights"));
    const bool* Clamp = FittingOptions.Find(TEXT("ClampSkinWeights"));
    const bool* CustomRegion = FittingOptions.Find(TEXT("CustomRegionResizing"));
    const bool* ResizeUVs = FittingOptions.Find(TEXT("ResizeUVs"));
    const bool* Normalize = FittingOptions.Find(TEXT("NormalizeSkinWeights"));
    const int32 KnownOptions = (Prune ? 1 : 0) + (Relax ? 1 : 0) + (Hammer ? 1 : 0) + (Clamp ? 1 : 0) +
        (CustomRegion ? 1 : 0) + (ResizeUVs ? 1 : 0) + (Normalize ? 1 : 0);
    if ((bRequireAdvanced && !Relax && !Hammer && !Clamp && !CustomRegion && !ResizeUVs && !Normalize) ||
        FittingOptions.Num() != KnownOptions)
    {
        Error = TEXT("Native Outfit fitting requires a supported explicit fitting override and accepts only known fitting keys.");
        return false;
    }
    if (Prune)
        Fitting.PruneSkinWeights = *Prune;
    if (Relax)
        Fitting.RelaxSkinWeights = *Relax;
    if (Hammer)
        Fitting.HammerSkinWeights = *Hammer;
    if (Clamp)
        Fitting.ClampSkinWeights = *Clamp;
    if (CustomRegion)
        Fitting.CustomRegionResizing = *CustomRegion;
    if (ResizeUVs)
        Fitting.ResizeUVs = *ResizeUVs;
    if (Normalize)
        Fitting.NormalizeSkinWeights = *Normalize;
    return true;
}

UBlueprint* UHumanDuckOfflineAssemblyLibrary::AssembleWithNativeWardrobeFitting(UMetaHumanCharacter* Character,
    const FString& WardrobePath, const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
    int32 MatchingSection, const FString& GroomStyleJson, const FString& NativeOutfitPath, const FString& NativeOutfitSourceSize,
    const TMap<FString, bool>& FittingOptions, TArray<FString>& GroomStyleReport, TArray<FString>& OutfitReport, FString& Error)
{
    FHumanDuckOutfitFitting Fitting;
    if (!ReadNativeOutfitFitting(FittingOptions, true, Fitting, Error))
        return nullptr;
    return AssembleNativeWardrobe(Character, WardrobePath, TextureFiles, Groom, GroomSourceMesh, MatchingSection,
        GroomStyleJson, NativeOutfitPath, NativeOutfitSourceSize, Fitting, GroomStyleReport, OutfitReport, Error);
}

UBlueprint* UHumanDuckOfflineAssemblyLibrary::AssembleWithNativeWardrobePalette(UMetaHumanCharacter* Character,
    const FString& WardrobePath, const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
    int32 MatchingSection, const FString& GroomStyleJson, const FString& NativeOutfitPath, const FString& NativeOutfitSourceSize,
    const TMap<FString, bool>& FittingOptions, const FString& PaletteJson,
    TArray<FString>& GroomStyleReport, TArray<FString>& OutfitReport, FString& Error)
{
    FHumanDuckOutfitFitting Fitting;
    FHumanDuckOutfitPalette Palette;
    if (!ReadNativeOutfitFitting(FittingOptions, false, Fitting, Error) || !ReadHumanDuckOutfitPalette(PaletteJson, Palette, Error))
        return nullptr;
    return AssembleNativeWardrobe(Character, WardrobePath, TextureFiles, Groom, GroomSourceMesh, MatchingSection,
        GroomStyleJson, NativeOutfitPath, NativeOutfitSourceSize, Fitting, GroomStyleReport, OutfitReport, Error, &Palette);
}

UBlueprint* UHumanDuckOfflineAssemblyLibrary::AssembleWithNativeCloth(UMetaHumanCharacter* Character,
    const FString& WardrobePath, const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
    int32 MatchingSection, const FString& GroomStyleJson, const FString& NativeClothPath,
    TArray<FString>& GroomStyleReport, TArray<FString>& ClothReport, FString& Error)
{
    GroomStyleReport.Reset();
    ClothReport.Reset();
    FNativeGroom GroomRequest { Groom, GroomSourceMesh, MatchingSection };
    if (!GroomRequest.ReadOptionalStyle(GroomStyleJson))
    {
        Error = TEXT("Native Groom assembly requires a valid local Groom, scalp section and styling values.");
        return nullptr;
    }
    if (NativeClothPath.Len() > 512 || NativeClothPath.Contains(TEXT(":")) || !FPackageName::IsValidObjectPath(NativeClothPath))
    {
        Error = TEXT("Native Cloth assembly requires a fully qualified local Chaos Cloth Asset path.");
        return nullptr;
    }
    TStrongObjectPtr<UChaosClothAsset> Cloth(LoadObject<UChaosClothAsset>(nullptr, *NativeClothPath));
    if (!Cloth.IsValid())
    {
        Error = FString::Printf(TEXT("Cannot find a local Chaos Cloth Asset at %s."), *NativeClothPath);
        return nullptr;
    }
    const FNativeClothRequest Request { *Cloth.Get(), ClothReport };
    return AssembleCharacter(Character, WardrobePath, TextureFiles, Error, 0, Groom ? &GroomRequest : nullptr,
        &GroomStyleReport, nullptr, nullptr, &Request);
}
