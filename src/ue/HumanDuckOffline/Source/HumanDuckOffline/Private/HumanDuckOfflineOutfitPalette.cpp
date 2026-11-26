#include "HumanDuckOfflineOutfitPalette.h"

#include "AssetRegistry/AssetRegistryModule.h"
#include "ChaosOutfitAsset/OutfitAsset.h"
#include "Dom/JsonObject.h"
#include "Engine/SkeletalMesh.h"
#include "Item/MetaHumanOutfitPipeline.h"
#include "Materials/MaterialInstanceConstant.h"
#include "MetaHumanWardrobeItem.h"
#include "Misc/PackageName.h"
#include "Serialization/JsonSerializer.h"
#include "StructUtils/PropertyBag.h"

namespace
{
bool ReadName(const FJsonObject& Object, const TCHAR* Field, FName& Result)
{
    FString Text;
    if (!Object.TryGetStringField(Field, Text) || Text.IsEmpty() || Text.Len() > 128 || Text.TrimStartAndEnd().IsEmpty())
        return false;
    for (TCHAR Character : Text)
        if (FChar::IsControl(Character))
            return false;
    Result = FName(*Text);
    return !Result.IsNone();
}

struct FTargetColor
{
    FHumanDuckOutfitColorOverride Color;
    TArray<FSkeletalMaterial*> Slots;
};
}

bool ReadHumanDuckOutfitPalette(const FString& Json, FHumanDuckOutfitPalette& Palette, FString& Error)
{
    Error = TEXT("Invalid Outfit color overrides.");
    TSharedPtr<FJsonObject> Root;
    const TArray<TSharedPtr<FJsonValue>>* Rows = nullptr;
    if (Json.IsEmpty() || Json.Len() > 64 * 1024 || !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Json), Root) ||
        !Root || Root->Values.Num() != 2 || !Root->TryGetStringField(TEXT("wardrobe_item"), Palette.WardrobeItem) ||
        Palette.WardrobeItem.Len() > 512 || Palette.WardrobeItem.Contains(TEXT(":")) ||
        !FPackageName::IsValidObjectPath(Palette.WardrobeItem) ||
        !Root->TryGetArrayField(TEXT("overrides"), Rows) || !Rows || Rows->IsEmpty() || Rows->Num() > 64)
        return false;
    TSet<FName> Identifiers;
    TSet<TPair<FName, FName>> Bindings;
    for (const auto& Row : *Rows)
    {
        const TSharedPtr<FJsonObject>* Object = nullptr;
        const TArray<TSharedPtr<FJsonValue>>* Values = nullptr;
        FHumanDuckOutfitColorOverride Color;
        if (!Row->TryGetObject(Object) || !Object || !*Object || (*Object)->Values.Num() != 4 ||
            !ReadName(**Object, TEXT("id"), Color.Id) || !ReadName(**Object, TEXT("slot"), Color.Slot) ||
            !ReadName(**Object, TEXT("parameter"), Color.Parameter) || Identifiers.Contains(Color.Id) ||
            Bindings.Contains({ Color.Slot, Color.Parameter }) ||
            !(*Object)->TryGetArrayField(TEXT("color"), Values) || !Values || Values->Num() != 4)
            return false;
        float Channels[4];
        for (int32 Index = 0; Index < UE_ARRAY_COUNT(Channels); ++Index)
        {
            double Value = 0;
            if ((*Values)[Index]->Type != EJson::Number || !(*Values)[Index]->TryGetNumber(Value) ||
                !FMath::IsFinite(Value) || Value < 0 || Value > (Index == 3 ? 1 : 65504))
                return false;
            Channels[Index] = float(Value);
        }
        Color.Value = FLinearColor(Channels[0], Channels[1], Channels[2], Channels[3]);
        Identifiers.Add(Color.Id);
        Bindings.Add({ Color.Slot, Color.Parameter });
        Palette.Overrides.Add(Color);
    }
    Error.Reset();
    return true;
}

bool ApplyHumanDuckOutfitPalette(const FHumanDuckOutfitPalette& Palette, const UChaosOutfitAsset& Source,
    USkeletalMesh& Mesh, const FString& Folder, TArray<TStrongObjectPtr<UMaterialInstanceConstant>>& Materials,
    TArray<FString>& Report, FString& Error, bool bTransient)
{
    using namespace UE::MetaHuman::MaterialUtils;
    const auto* Item = LoadObject<UMetaHumanWardrobeItem>(nullptr, *Palette.WardrobeItem, nullptr, LOAD_NoWarn | LOAD_Quiet | LOAD_NoRedirects);
    const auto* Pipeline = Item ? Cast<UMetaHumanOutfitPipeline>(Item->GetPipeline().Get()) : nullptr;
    if (!Pipeline || Item->PrincipalAsset.ToSoftObjectPath() != FSoftObjectPath(&Source))
    {
        Error = TEXT("The Outfit color Wardrobe Item does not identify the linked Chaos Outfit.");
        return false;
    }

    const auto& SourceMaterials = Source.GetMaterials();
    FInstancedPropertyBag Bag;
    GenerateAssemblyParameters(Pipeline->OverrideMaterials, Pipeline->RuntimeMaterialParameters, SourceMaterials.Num(),
        MakeFetchSlotNameDelegate(SourceMaterials), MakeFetchSlotMaterialDelegate(SourceMaterials), Bag);

    TArray<FTargetColor> Targets;
    for (const auto& Color : Palette.Overrides)
    {
        const FMetaHumanMaterialParameter* Public = nullptr;
        for (const auto& Parameter : Pipeline->RuntimeMaterialParameters)
        {
            if (Parameter.InstanceParameterName != Color.Id)
                continue;
            if (Public)
            {
                Error = FString::Printf(TEXT("The Outfit color identifier %s is ambiguous."), *Color.Id.ToString());
                return false;
            }
            Public = &Parameter;
        }
        if (!Public || Public->ParameterType != EMetaHumanRuntimeMaterialParameterType::Vector ||
            Public->SlotTarget != EMetaHumanRuntimeMaterialParameterSlotTarget::SlotNames ||
            Public->SlotNames.Num() != 1 || Public->SlotNames[0] != Color.Slot || Pipeline->OverrideMaterials.Contains(Color.Slot) ||
            Public->MaterialParameter.Association != EMaterialParameterAssociation::GlobalParameter ||
            Public->MaterialParameter.Index != INDEX_NONE || Public->MaterialParameter.Name != Color.Parameter ||
            !Bag.GetValueStruct<FLinearColor>(Color.Id).HasValue())
        {
            Error = FString::Printf(TEXT("The Outfit color %s is no longer published for slot %s."),
                *Color.Id.ToString(), *Color.Slot.ToString());
            return false;
        }
        const auto* SourceSlot = SourceMaterials.FindByPredicate(
            [&](const FSkeletalMaterial& Slot) { return Slot.MaterialSlotName == Color.Slot; });
        const auto* Original = SourceSlot ? SourceSlot->MaterialInterface.Get() : nullptr;
        // The baked slot and the generated UV instance preserve material identity, not arbitrary source aliases.
        if (!Original || Original->GetFName() != Color.Slot || SourceMaterials.ContainsByPredicate([&](const FSkeletalMaterial& Slot)
            {
                return (Slot.MaterialSlotName == Color.Slot) != (Slot.MaterialInterface.Get() == Original);
            }))
        {
            Error = FString::Printf(TEXT("The Outfit source slot %s is missing, non-canonical, or shares an aliased material."),
                *Color.Slot.ToString());
            return false;
        }
        auto& Target = Targets.AddDefaulted_GetRef();
        Target.Color = Color;
        for (auto& Slot : Mesh.GetMaterials())
        {
            const auto* UvMaterial = Materials.FindByPredicate(
                [&](const auto& Generated) { return Generated.Get() == Slot.MaterialInterface; });
            if (!(UvMaterial && (*UvMaterial)->Parent == Original) &&
                !(!UvMaterial && Slot.MaterialSlotName == Color.Slot && Slot.MaterialInterface == Original))
                continue;
            FLinearColor Current;
            if (!Slot.MaterialInterface->GetVectorParameterValue(Public->MaterialParameter, Current))
            {
                Error = FString::Printf(TEXT("The fitted Outfit material has no vector %s."), *Color.Parameter.ToString());
                return false;
            }
            Target.Slots.Add(&Slot);
        }
        if (Target.Slots.IsEmpty())
        {
            Error = FString::Printf(TEXT("The selected source size has no fitted Outfit slot %s."), *Color.Slot.ToString());
            return false;
        }
    }

    TMap<UMaterialInterface*, UMaterialInstanceConstant*> OutputByParent;
    for (const auto& Material : Materials)
        OutputByParent.Add(Material.Get(), Material.Get());
    int32 Number = 0;
    for (const auto& Target : Targets)
    {
        for (auto* Slot : Target.Slots)
        {
            auto* Current = Slot->MaterialInterface.Get();
            auto* Output = OutputByParent.FindRef(Current);
            if (!Output)
            {
                if (bTransient)
                    Output = NewObject<UMaterialInstanceConstant>(GetTransientPackage(), NAME_None, RF_Transient);
                else
                {
                    FString PackageName, AssetName;
                    do
                    {
                        AssetName = FString::Printf(TEXT("MI_WardrobeNativeOutfitColor_%02d"), ++Number);
                        PackageName = Folder / AssetName;
                    } while (FindPackage(nullptr, *PackageName) || FPackageName::DoesPackageExist(PackageName));
                    Output = NewObject<UMaterialInstanceConstant>(CreatePackage(*PackageName), *AssetName, RF_Public | RF_Standalone);
                }
                Output->SetParentEditorOnly(Current);
                if (!bTransient)
                    FAssetRegistryModule::AssetCreated(Output);
                Materials.Emplace(Output);
                OutputByParent.Add(Current, Output);
                OutputByParent.Add(Output, Output);
            }
            const FMaterialParameterInfo Info(Target.Color.Parameter);
            Output->SetVectorParameterValueEditorOnly(Info, Target.Color.Value);
            FLinearColor Readback;
            if (!Output->GetVectorParameterValue(Info, Readback) || Readback != Target.Color.Value)
            {
                Error = FString::Printf(TEXT("Could not write Outfit color %s."), *Target.Color.Id.ToString());
                return false;
            }
            Slot->MaterialInterface = Output;
        }
        Report.Add(FString::Printf(TEXT("NativeOutfit.Color=%s; slot=%s; parameter=%s; value=%s"),
            *Target.Color.Id.ToString(), *Target.Color.Slot.ToString(), *Target.Color.Parameter.ToString(), *Target.Color.Value.ToString()));
    }
    for (const auto& Material : Materials)
        Material->PostEditChange();
    return true;
}
