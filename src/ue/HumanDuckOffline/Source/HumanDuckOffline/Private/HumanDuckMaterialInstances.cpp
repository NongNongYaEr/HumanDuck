#include "HumanDuckMaterialInstances.h"

#include "Algo/AnyOf.h"
#include "Algo/Find.h"
#include "Dom/JsonObject.h"
#include "HumanDuckOfflineAssemblyLibrary.h"
#include "Internationalization/Regex.h"
#include "MaterialDomain.h"
#include "Materials/Material.h"
#include "Materials/MaterialInstanceConstant.h"
#include "MetaHumanCharacter.h"
#include "Misc/PackageName.h"
#include "Serialization/JsonSerializer.h"
#include "Subsystem/MetaHumanCharacterSkinMaterials.h"

namespace
{
using ESkin = EMetaHumanCharacterSkinMaterialSlot;
using EFeature = EMetaHumanCharacterTeethAndEyesSlot;
using FSlots = FMetaHumanCharacterSkinMaterials;

struct FSlot
{
    const TCHAR* Key;
    FName Physical;
    ESkin Skin = ESkin::Count;
    EFeature Feature = EFeature::Count;

    bool IsFace() const { return Skin != ESkin::Count || Feature != EFeature::Count; }
};

const FSlot (&Slots())[14]
{
    static const FSlot Values[] = {
        { TEXT("head_lod0"), FSlots::GetSkinMaterialSlotName(ESkin::LOD0), ESkin::LOD0 },
        { TEXT("head_lod1"), FSlots::GetSkinMaterialSlotName(ESkin::LOD1), ESkin::LOD1 },
        { TEXT("head_lod2"), FSlots::GetSkinMaterialSlotName(ESkin::LOD2), ESkin::LOD2 },
        { TEXT("head_lod3"), FSlots::GetSkinMaterialSlotName(ESkin::LOD3), ESkin::LOD3 },
        { TEXT("head_lod4"), FSlots::GetSkinMaterialSlotName(ESkin::LOD4), ESkin::LOD4 },
        { TEXT("head_lod57"), FSlots::GetSkinMaterialSlotName(ESkin::LOD5to7), ESkin::LOD5to7 },
        { TEXT("eye_left"), FSlots::EyeLeftSlotName, ESkin::Count, EFeature::EyeLeft },
        { TEXT("eye_right"), FSlots::EyeRightSlotName, ESkin::Count, EFeature::EyeRight },
        { TEXT("eye_shell"), FSlots::EyeShellSlotName, ESkin::Count, EFeature::EyeShell },
        { TEXT("lacrimal_fluid"), FSlots::EyeEdgeSlotName, ESkin::Count, EFeature::LacrimalFluid },
        { TEXT("teeth"), FSlots::TeethSlotName, ESkin::Count, EFeature::Teeth },
        { TEXT("eyelashes"), FSlots::EyelashesSlotName, ESkin::Count, EFeature::Eyelashes },
        { TEXT("eyelashes_hi_lods"), FSlots::EyelashesHiLodSlotName, ESkin::Count, EFeature::EyelashesHiLods },
        { TEXT("body"), FSlots::BodySlotName },
    };
    return Values;
}

bool ValidObjectPath(const FString& Path)
{
    if (Path.IsEmpty() || Path.Len() > 512)
        return false;
    static const FRegexPattern Pattern(TEXT("\\A/[\\p{L}\\p{N}_-]+(?:/[\\p{L}\\p{N}_-]+)+\\.[\\p{L}\\p{N}_-]+\\z"));
    return FRegexMatcher(Pattern, Path).FindNext();
}

FString InvalidPath(const FSlot& Slot)
{
    return FString::Printf(TEXT("Expected a fully qualified local Unreal Material Instance object path for %s."), Slot.Key);
}
}

bool FHumanDuckMaterialInstances::Read(const FString& Json, FHumanDuckMaterialInstances& Out, FString& Error)
{
    FHumanDuckMaterialInstances Links;
    TSharedPtr<FJsonObject> Root;
    const TSharedPtr<FJsonObject>* References = nullptr;
    if (Json.Len() > 16 * 1024 || !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Json), Root) ||
        !Root.IsValid() || Root->Values.Num() != 3 ||
        Algo::AnyOf(Root->Values, [](const auto& Entry)
        {
            const FStringView Key = Entry.Key.ToView();
            return !Key.Equals(TEXT("enabled")) && !Key.Equals(TEXT("inherit_ui_and_source")) &&
                !Key.Equals(TEXT("slots"));
        }) ||
        !Root->HasTypedField<EJson::Boolean>(TEXT("enabled")) ||
        !Root->HasTypedField<EJson::Boolean>(TEXT("inherit_ui_and_source")) ||
        !Root->TryGetBoolField(TEXT("enabled"), Links.bEnabled) ||
        !Root->TryGetBoolField(TEXT("inherit_ui_and_source"), Links.bInheritUIAndSource) ||
        !Root->TryGetObjectField(TEXT("slots"), References) || !References || !References->IsValid() ||
        (*References)->Values.Num() > SlotCount)
    {
        Error = TEXT("Invalid HumanDuck Material Instance override settings.");
        return false;
    }

    const auto& Definitions = Slots();
    static_assert(UE_ARRAY_COUNT(Definitions) == SlotCount);
    for (const auto& Entry : (*References)->Values)
    {
        const FSlot* Slot = Algo::FindByPredicate(Definitions, [&](const FSlot& Value)
        {
            return Entry.Key.ToView().Equals(Value.Key);
        });
        if (!Slot)
        {
            Error = FString::Printf(TEXT("Unknown Material Instance slot %s."), *Entry.Key);
            return false;
        }
        FString Path;
        if (!Entry.Value.IsValid() || Entry.Value->Type != EJson::String || !Entry.Value->TryGetString(Path) ||
            !ValidObjectPath(Path))
        {
            Error = InvalidPath(*Slot);
            return false;
        }
        Links.Paths[Slot - Definitions] = FSoftObjectPath(Path);
    }
    if (!Links.ResolveActive(Error))
        return false;
    Out = MoveTemp(Links);
    return true;
}

bool FHumanDuckMaterialInstances::ReadCharacter(const UMetaHumanCharacter& Character,
    FHumanDuckMaterialInstances& Out, FString& Error)
{
    FHumanDuckMaterialInstances Links;
    const auto& Settings = Character.SkinSettings.TextureMaterialOverrides;
    const auto& References = Settings.MaterialOverrides;
    Links.bEnabled = Settings.bEnableMaterialOverrides;
    Links.bInheritUIAndSource = Settings.bInheritUIParamsAndSrcTextures;
    int32 SkinSlots = 0, FeatureSlots = 0;
    for (int32 Index = 0; Index < SlotCount; ++Index)
    {
        const FSlot& Slot = Slots()[Index];
        const TSoftObjectPtr<UMaterialInstanceConstant>* Reference = nullptr;
        if (Slot.Skin != ESkin::Count)
        {
            Reference = References.Skin.Find(Slot.Skin);
            SkinSlots += Reference != nullptr;
        }
        else if (Slot.Feature != EFeature::Count)
        {
            Reference = References.TeethAndEyes.Find(Slot.Feature);
            FeatureSlots += Reference != nullptr;
        }
        else
            Reference = &References.Body;
        if (Reference && !Reference->IsNull())
        {
            Links.Paths[Index] = Reference->ToSoftObjectPath();
            if (!ValidObjectPath(Links.Paths[Index].ToString()))
            {
                Error = InvalidPath(Slot);
                return false;
            }
        }
    }
    if (SkinSlots != References.Skin.Num() || FeatureSlots != References.TeethAndEyes.Num())
    {
        Error = TEXT("The MetaHuman Character contains an unknown Material Instance slot.");
        return false;
    }
    if (!Links.ResolveActive(Error))
        return false;
    Out = MoveTemp(Links);
    return true;
}

bool FHumanDuckMaterialInstances::ResolveActive(FString& Error)
{
    if (!bEnabled)
        return true;
    for (int32 Index = 0; Index < SlotCount; ++Index)
    {
        const FSoftObjectPath& Path = Paths[Index];
        if (Path.IsNull())
            continue;
        auto* Material = FPackageName::IsValidObjectPath(Path.ToString())
            ? Cast<UMaterialInstanceConstant>(Path.TryLoad()) : nullptr;
        if (!Material || !Material->IsAsset())
        {
            Error = FString::Printf(TEXT("Missing local Material Instance Constant or wrong asset type for %s: %s."),
                Slots()[Index].Key, *Path.ToString());
            return false;
        }
        const UMaterial* Base = Material->GetMaterial();
        if (!Base || Base->MaterialDomain != MD_Surface || !Material->GetUsageByFlag(MATUSAGE_SkeletalMesh))
        {
            Error = FString::Printf(TEXT("Material Instance %s for %s requires a Surface parent marked Used with Skeletal Mesh."),
                *Path.ToString(), Slots()[Index].Key);
            return false;
        }
        Assets[Index].Reset(Material);
    }
    return true;
}

void FHumanDuckMaterialInstances::Store(UMetaHumanCharacter& Character) const
{
    auto& Settings = Character.SkinSettings.TextureMaterialOverrides;
    FMetaHumanCharacterMaterialOverrideSet References;
    for (int32 Index = 0; Index < SlotCount; ++Index)
    {
        if (Paths[Index].IsNull())
            continue;
        const FSlot& Slot = Slots()[Index];
        const TSoftObjectPtr<UMaterialInstanceConstant> Reference(Paths[Index]);
        if (Slot.Skin != ESkin::Count)
            References.Skin.Add(Slot.Skin, Reference);
        else if (Slot.Feature != EFeature::Count)
            References.TeethAndEyes.Add(Slot.Feature, Reference);
        else
            References.Body = Reference;
    }
    Character.Modify();
    Settings.MaterialOverrides = MoveTemp(References);
    Settings.bEnableMaterialOverrides = bEnabled;
    Settings.bInheritUIParamsAndSrcTextures = bInheritUIAndSource;
    Character.MarkPackageDirty();
}

UMaterialInstanceConstant* FHumanDuckMaterialInstances::Get(bool bFace, FName PhysicalSlot) const
{
    for (int32 Index = 0; Index < SlotCount; ++Index)
    {
        const FSlot& Slot = Slots()[Index];
        if (Slot.IsFace() == bFace && Slot.Physical == PhysicalSlot)
            return Assets[Index].Get();
    }
    return nullptr;
}

bool FHumanDuckMaterialInstances::CheckAssigned(bool bFace, const TSet<FName>& FoundPhysicalSlots, FString& Error) const
{
    for (int32 Index = 0; Index < SlotCount; ++Index)
    {
        const FSlot& Slot = Slots()[Index];
        if (Assets[Index].IsValid() && Slot.IsFace() == bFace && !FoundPhysicalSlots.Contains(Slot.Physical))
        {
            Error = FString::Printf(TEXT("The imported skeletal mesh has no slot %s for Material Instance override %s."),
                *Slot.Physical.ToString(), Slot.Key);
            return false;
        }
    }
    return true;
}

bool FHumanDuckMaterialInstances::ValidateAnimatedFaceParameters(const UMaterialInstanceConstant& Material, FString& Error)
{
    const auto* Reference = LoadObject<UMaterialInstanceConstant>(nullptr,
        TEXT("/MetaHumanCharacter/Materials/MI_Skin_Head_UI_LOD0.MI_Skin_Head_UI_LOD0"));
    if (!Reference)
    {
        Error = TEXT("Install the local MetaHuman LOD0 material to validate animated face parameters.");
        return false;
    }
    TArray<FMaterialParameterInfo> Parameters;
    TArray<FGuid> Guids;
    Reference->GetAllScalarParameterInfo(Parameters, Guids);
    int32 Count = 0;
    for (const FMaterialParameterInfo& Parameter : Parameters)
    {
        if (!Parameter.Name.ToString().StartsWith(TEXT("head_wm"), ESearchCase::CaseSensitive))
            continue;
        ++Count;
        float Value = 0.f;
        if (!Material.GetScalarParameterValue(FHashedMaterialParameterInfo(Parameter), Value))
        {
            Error = FString::Printf(TEXT("Material Instance %s cannot inherit animated face maps because %s is missing."),
                *Material.GetPathName(), *Parameter.Name.ToString());
            return false;
        }
    }
    if (Count != 41)
    {
        Error = TEXT("The installed MetaHuman LOD0 material does not expose the expected 41 animated face parameters.");
        return false;
    }
    return true;
}

FString UHumanDuckOfflineAssemblyLibrary::ValidateMaterialInstances(const FString& Json)
{
    FHumanDuckMaterialInstances Links;
    FString Error;
    FHumanDuckMaterialInstances::Read(Json, Links, Error);
    return Error;
}

FString UHumanDuckOfflineAssemblyLibrary::SetMaterialInstances(UMetaHumanCharacter* Character, const FString& Json)
{
    if (!IsValid(Character))
        return TEXT("A valid MetaHuman Character is required for Material Instance overrides.");
    FHumanDuckMaterialInstances Links;
    FString Error;
    if (FHumanDuckMaterialInstances::Read(Json, Links, Error))
        Links.Store(*Character);
    return Error;
}
