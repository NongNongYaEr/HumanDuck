#include "HumanDuckLumenAppearanceLibrary.h"

#include "Components/SkeletalMeshComponent.h"
#include "Dom/JsonObject.h"
#include "Engine/Texture.h"
#include "GameFramework/Actor.h"
#include "HumanDuckLumenTextures.h"
#include "HumanDuckSurfaceAppearance.h"
#include "Materials/MaterialInstanceConstant.h"
#include "Materials/MaterialInstanceDynamic.h"
#include "Misc/App.h"
#include "Serialization/JsonSerializer.h"
#include "Subsystem/MetaHumanCharacterSkinMaterials.h"
#include "UObject/StrongObjectPtr.h"

namespace HumanDuckLiveAppearance
{
using FSlots = FMetaHumanCharacterSkinMaterials;
constexpr int32 MakeupVariant = 4;
constexpr int32 FrecklesVariant = 8;
constexpr int32 StockRoughnessVariant = 32;
constexpr int32 AccentsVariant = 64;
constexpr int32 BodyDetailVariant = 256;

struct FSlot
{
    TStrongObjectPtr<UMaterialInterface> Base;
    TMap<int32, TStrongObjectPtr<UMaterialInstanceDynamic>> Variants;
};

struct FPreviewMaterials
{
    TWeakObjectPtr<AActor> Actor;
    TWeakObjectPtr<USkeletalMeshComponent> Face;
    TWeakObjectPtr<USkeletalMeshComponent> Body;
    TMap<int32, FSlot> FaceSlots;
    TMap<int32, FSlot> BodySlots;
    FHumanDuckLumenTextures Textures;
};

struct FMaterialAssignment
{
    USkeletalMeshComponent* Mesh;
    int32 Slot;
    UMaterialInterface* Material;
};

struct FMouth
{
    FLinearColor Teeth;
    FLinearColor Gum;
    FLinearColor Plaque;
    FLinearColor Dye;
    float PlaqueAmount = 0;
    float Roughness = 0;
    float Melanin = 0;
    float Redness = 0;
    int32 Style = 0;
    bool bLashes = false;
};

TSharedPtr<FJsonObject> OptionalObject(const FJsonObject& Object, const TCHAR* Key, FString& Error)
{
    const auto Value = Object.TryGetField(Key);
    if (!Value || Value->IsNull())
        return nullptr;

    const TSharedPtr<FJsonObject>* Child = nullptr;
    if (!Value->TryGetObject(Child) || !Child || !Child->IsValid())
    {
        Error = FString::Printf(TEXT("Invalid live appearance section %s."), Key);
        return nullptr;
    }
    return *Child;
}

bool Fraction(const FJsonObject& Object, const TCHAR* Key, float& Out)
{
    double Value = 0;
    if (!Object.TryGetNumberField(Key, Value) || !FMath::IsFinite(Value) || Value < 0 || Value > 1)
        return false;
    Out = static_cast<float>(Value);
    return true;
}

bool Color(const FJsonObject& Object, const TCHAR* Key, FLinearColor& Out)
{
    const TArray<TSharedPtr<FJsonValue>>* Channels = nullptr;
    if (!Object.TryGetArrayField(Key, Channels) || Channels->Num() != 3)
        return false;
    Out.A = 1;
    for (int32 Index = 0; Index < Channels->Num(); ++Index)
    {
        double Value = 0;
        if (!(*Channels)[Index]->TryGetNumber(Value) || !FMath::IsFinite(Value) || Value < 0 || Value > 1)
            return false;
        Out.Component(Index) = static_cast<float>(Value);
    }
    return true;
}

bool ReadMouth(const FJsonObject& Object, const FJsonObject* Pigment, FMouth& Out)
{
    double Style = 0;
    if (!Color(Object, TEXT("teeth_color"), Out.Teeth) || !Color(Object, TEXT("gum_color"), Out.Gum) ||
        !Color(Object, TEXT("plaque_color"), Out.Plaque) || !Color(Object, TEXT("lash_dye_color"), Out.Dye) ||
        !Fraction(Object, TEXT("plaque_amount"), Out.PlaqueAmount) || !Fraction(Object, TEXT("lash_roughness"), Out.Roughness) ||
        !Object.TryGetBoolField(TEXT("lashes_enabled"), Out.bLashes) || !Object.TryGetNumberField(TEXT("lash_style"), Style) ||
        !FMath::IsFinite(Style) || Style < 0 || Style > 6 || Style != FMath::TruncToDouble(Style))
        return false;
    Out.Style = static_cast<int32>(Style);
    Out.bLashes = Out.bLashes && Out.Style != 0;
    return !Pigment || (Color(*Pigment, TEXT("dye_color"), Out.Dye) && Fraction(*Pigment, TEXT("melanin"), Out.Melanin) &&
        Fraction(*Pigment, TEXT("redness"), Out.Redness));
}

void SetScalar(UMaterialInstanceDynamic& Material, const TCHAR* Name, float Value)
{
    const FMaterialParameterInfo Parameter(Name);
    float Previous = 0;
    if (Material.GetScalarParameterValue(FHashedMaterialParameterInfo(Parameter), Previous) && Previous != Value)
        Material.SetScalarParameterValueByInfo(Parameter, Value);
}

void SetVector(UMaterialInstanceDynamic& Material, const TCHAR* Name, const FLinearColor& Value)
{
    const FMaterialParameterInfo Parameter(Name);
    FLinearColor Previous;
    if (Material.GetVectorParameterValue(FHashedMaterialParameterInfo(Parameter), Previous) && Previous != Value)
        Material.SetVectorParameterValueByInfo(Parameter, Value);
}

UTexture* LashMask(int32 Style)
{
    constexpr const TCHAR* Names[] = { TEXT("T_Eyelashes_S_Sparse_Coverage"), TEXT("T_Eyelashes_S_Fine_Coverage"),
        TEXT("T_Eyelashes_S_Thin_Coverage"), TEXT("T_Eyelashes_L_SlightCurl_Coverage"), TEXT("T_Eyelashes_L_Curl_Coverage"),
        TEXT("T_Eyelashes_L_ThickCurl_Coverage") };
    const TCHAR* Name = Names[Style - 1];
    return LoadObject<UTexture>(nullptr, *FString::Printf(TEXT("/MetaHumanCharacter/Textures/Eyelashes/%s.%s"), Name, Name));
}

int32 SurfaceVariant(const FHumanDuckSurfaceAppearance& Surface, bool bFace)
{
    const bool bMakeup = bFace && Surface.bMakeup;
    const bool bSkin = Surface.bSkin;
    const auto& Makeup = Surface.Makeup;
    const bool bUseMakeup = bMakeup && (Makeup.Foundation.bApplyFoundation ||
        Makeup.Eyes.Type != EMetaHumanCharacterEyeMakeupType::None || Makeup.Blush.Type != EMetaHumanCharacterBlushMakeupType::None ||
        Makeup.Lips.Type != EMetaHumanCharacterLipsMakeupType::None);
    const bool bFreckles = bFace && bSkin && static_cast<int32>(Surface.Skin.Freckles.Mask) != 0;
    const bool bMicro = bSkin && (bFace ? Surface.FaceDetail : Surface.BodyDetail) != 0;
    const bool bAccents = bFace && Surface.HasAuthoredSkinAccents();
    return (bSkin ? 1 : 0) | (bMakeup ? 2 : 0) | (bUseMakeup ? MakeupVariant : 0) |
        (bFreckles ? FrecklesVariant : 0) | (bMicro ? 16 : 0) | (bAccents ? AccentsVariant : 0) |
        (!bFace && Surface.CreatorBodyTextureIndex != INDEX_NONE ? BodyDetailVariant : 0);
}

TStrongObjectPtr<UMaterialInstanceConstant> PrepareSkinParent(UMaterialInterface& Base, int32 Variant,
    const FHumanDuckLumenTextureBinding& Textures, FString& Error)
{
    TArray<TPair<FName, bool>, TInlineAllocator<9>> Switches;
    Switches.Append(Textures.Switches);
    const auto Add = [&](const TCHAR* Name, int32 Flag)
    {
        if ((Variant & Flag) == 0)
            return;
        const FMaterialParameterInfo Parameter(Name);
        bool bEnabled = false;
        FGuid Guid;
        if (Base.GetStaticSwitchParameterValue(FHashedMaterialParameterInfo(Parameter), bEnabled, Guid) && !bEnabled)
            Switches.Emplace(Parameter.Name, true);
    };
    Add(TEXT("Use Skin Accents"), AccentsVariant);
    Add(TEXT("Use Freckles"), FrecklesVariant);
    Add(TEXT("Use Makeup"), MakeupVariant);
    Add(TEXT("Use Normal Map"), BodyDetailVariant);
    Add(TEXT("Use Cavity"), BodyDetailVariant);
    if (Switches.IsEmpty())
        return {};

    TStrongObjectPtr<UMaterialInstanceConstant> Parent(
        NewObject<UMaterialInstanceConstant>(GetTransientPackage(), NAME_None, RF_Transient));
    Parent->SetParentEditorOnly(&Base, false);
    for (const auto& Switch : Switches)
        Parent->SetStaticSwitchParameterValueEditorOnly(FMaterialParameterInfo(Switch.Key), Switch.Value);
    Parent->PostEditChange();
    if (FApp::CanEverRender())
    {
        // A newly requested static feature needs its own shader once. Wait before it
        // replaces the visible material so no live frame uses Unreal's checker fallback.
        Parent->EnsureIsComplete();
        if (!Parent->IsComplete())
            Error = TEXT("The local MetaHuman skin feature shaders could not be compiled.");
    }
    return Parent;
}

bool HasStockSkinParent(const UMaterialInterface& Material, bool bFace)
{
    const auto IsStock = [bFace](const UMaterialInterface& Candidate)
    {
        const FString Path = Candidate.GetPathName();
        return Path == (bFace ?
            TEXT("/MetaHumanCharacter/Materials/MI_Skin_Head_UI_LOD0.MI_Skin_Head_UI_LOD0") :
            TEXT("/MetaHumanCharacter/Materials/MI_Skin_Body_MHC.MI_Skin_Body_MHC")) ||
            Path == TEXT("/MetaHumanCharacter/Lookdev_UHM/Skin/Materials/MI_skin_unified_MH_preset.MI_skin_unified_MH_preset");
    };
    if (IsStock(Material))
        return true;
    const auto* Instance = Cast<UMaterialInstanceConstant>(&Material);
    const FString Name = Material.GetName();
    return Instance && Instance->Parent &&
        (Name == (bFace ? TEXT("MI_HumanDuck_FaceLOD0") : TEXT("MI_HumanDuck_Body")) ||
            Name == TEXT("MI_HumanDuck_SkinWithoutTopUnderwear")) && IsStock(*Instance->Parent);
}

FString UpdateMaterials(USkeletalMeshComponent& Face, USkeletalMeshComponent& Body, FPreviewMaterials& Cache,
    const FHumanDuckSurfaceAppearance& Surface, const FMouth* Mouth)
{
    FString Error;
    TArray<FMaterialAssignment, TInlineAllocator<8>> Assignments;
    auto Prepare = [&](USkeletalMeshComponent& Mesh, TMap<int32, FSlot>& Slots, FName Name, int32 Variant,
        const TCHAR* Fallback, const auto& Apply, bool bRequired = true, bool bSkinSlot = false)
    {
        const int32 Index = Mesh.GetMaterialIndex(Name);
        if (Index == INDEX_NONE)
        {
            if (bRequired && Variant != 0)
                Error = FString::Printf(TEXT("The live mesh has no material slot %s."), *Name.ToString());
            return Error.IsEmpty();
        }

        FSlot& Slot = Slots.FindOrAdd(Index);
        if (!Slot.Base.IsValid())
        {
            UMaterialInterface* Material = Mesh.GetMaterial(Index);
            if (const auto* Dynamic = Cast<UMaterialInstanceDynamic>(Material))
                Material = Dynamic->Parent;
            Slot.Base.Reset(Material);
        }
        if (!Slot.Base.IsValid())
        {
            Error = FString::Printf(TEXT("The live mesh has no base material at %s."), *Name.ToString());
            return false;
        }
        const bool bDefaultRoughness = bSkinSlot && !Surface.bSkin && HasStockSkinParent(*Slot.Base.Get(), &Mesh == &Face);
        FHumanDuckLumenTextureBinding Textures;
        if (bSkinSlot && !Cache.Textures.Describe(*Slot.Base.Get(), &Mesh == &Face, Textures, Error))
            return false;
        Variant |= Textures.Variant;
        if (bDefaultRoughness)
            Variant |= StockRoughnessVariant;
        if (Fallback && Variant == 1 && Slot.Base->GetName() == TEXT("M_Hide"))
            Variant = 0;
        if (Variant == 0)
        {
            Assignments.Add({ &Mesh, Index, Slot.Base.Get() });
            return true;
        }

        auto& Entry = Slot.Variants.FindOrAdd(Variant);
        const bool bNew = !Entry.IsValid();
        if (bNew)
        {
            UMaterialInterface* Parent = Textures.Parent ? Textures.Parent : Slot.Base.Get();
            if (Fallback && Parent->GetName() == TEXT("M_Hide"))
                Parent = LoadObject<UMaterialInterface>(nullptr, Fallback);
            if (!Parent)
            {
                Error = TEXT("The local MetaHuman material could not be loaded.");
                return false;
            }
            TStrongObjectPtr<UMaterialInstanceConstant> StaticParent;
            if (bSkinSlot)
                StaticParent = PrepareSkinParent(*Parent, Variant, Textures, Error);
            if (!Error.IsEmpty())
                return false;
            if (StaticParent.IsValid())
                Parent = StaticParent.Get();
            Entry.Reset(UMaterialInstanceDynamic::Create(Parent, GetTransientPackage()));
            if (!Entry.IsValid())
            {
                Error = TEXT("Could not create the live MetaHuman material.");
                return false;
            }
        }
        else if (Mesh.GetMaterial(Index) != Entry.Get())
        {
            // A cached variant may still have material curves from an older pose.
            Entry->ClearParameterValues();
        }
        if (!Apply(*Entry.Get()))
        {
            if (bNew)
                Entry.Reset();
            return false;
        }
        if (bDefaultRoughness)
            SetScalar(*Entry.Get(), TEXT("Roughness UI Multiply"), 1.06f);
        Textures.Apply(*Entry.Get(), bSkinSlot && &Mesh == &Body && Surface.CreatorBodyTextureIndex != INDEX_NONE);
        Assignments.Add({ &Mesh, Index, Entry.Get() });
        return true;
    };

    auto Skin = [&](UMaterialInstanceDynamic& Material, bool bFace)
    {
        TArray<FName> Unsupported;
        return Surface.ApplyLiveSkin(Material, bFace, Error, Unsupported);
    };
    auto Eye = [&](UMaterialInstanceDynamic& Material, bool bLeft)
    {
        TArray<FName> Unsupported;
        if (bLeft ? Surface.bLeftEye : Surface.bRightEye)
            return Surface.ApplyLiveEye(Material, bLeft, Error, Unsupported);
        Surface.ApplyLiveSclera(Material, Error, Unsupported);
        return Error.IsEmpty();
    };
    const int32 ScleraVariant = Surface.HasAutomaticScleraTint() ? 2 : 0;
    UTexture* Coverage = Mouth && Mouth->bLashes ? LashMask(Mouth->Style) : nullptr;
    if (Mouth && Mouth->bLashes && !Coverage)
        return TEXT("The local MetaHuman eyelash coverage could not be loaded.");

    const auto Teeth = [Mouth](UMaterialInstanceDynamic& Material)
    {
        SetVector(Material, TEXT("Teeth Basecolor Multiply"), Mouth->Teeth);
        SetVector(Material, TEXT("Gums Basecolor Multiply"), Mouth->Gum);
        SetVector(Material, TEXT("Plaque Basecolor Multiply"), Mouth->Plaque);
        SetScalar(Material, TEXT("Plaque Amount"), Mouth->PlaqueAmount);
        return true;
    };
    const auto Lashes = [Mouth, Coverage](UMaterialInstanceDynamic& Material)
    {
        if (Coverage)
        {
            const FMaterialParameterInfo Parameter(TEXT("Texture"));
            UTexture* Previous = nullptr;
            if (Material.GetTextureParameterValue(FHashedMaterialParameterInfo(Parameter), Previous) && Previous &&
                Previous->SRGB == Coverage->SRGB && Previous->VirtualTextureStreaming == Coverage->VirtualTextureStreaming &&
                Previous != Coverage)
                Material.SetTextureParameterValueByInfo(Parameter, Coverage);
            SetVector(Material, TEXT("DyeColor"), Mouth->Dye);
            SetScalar(Material, TEXT("Roughness"), Mouth->Roughness);
            SetScalar(Material, TEXT("HairMelanin"), Mouth->Melanin);
            SetScalar(Material, TEXT("HairRedness"), Mouth->Redness);
        }
        SetScalar(Material, TEXT("Opacity"), Coverage ? 1.f : 0.f);
        SetScalar(Material, TEXT("OpacityRT"), Coverage ? 1.f : 0.f);
        return true;
    };
    const int32 LashVariant = !Mouth ? 0 : Coverage ? 2 : 1;
    if (!Prepare(Face, Cache.FaceSlots, FSlots::GetSkinMaterialSlotName(EMetaHumanCharacterSkinMaterialSlot::LOD0),
            SurfaceVariant(Surface, true), nullptr, [&](UMaterialInstanceDynamic& Material) { return Skin(Material, true); }, true, true) ||
        !Prepare(Body, Cache.BodySlots, FSlots::BodySlotName, SurfaceVariant(Surface, false), nullptr,
            [&](UMaterialInstanceDynamic& Material) { return Skin(Material, false); }, true, true) ||
        !Prepare(Face, Cache.FaceSlots, FSlots::EyeLeftSlotName, Surface.bLeftEye ? 1 : ScleraVariant, nullptr,
            [&](UMaterialInstanceDynamic& Material) { return Eye(Material, true); }) ||
        !Prepare(Face, Cache.FaceSlots, FSlots::EyeRightSlotName, Surface.bRightEye ? 1 : ScleraVariant, nullptr,
            [&](UMaterialInstanceDynamic& Material) { return Eye(Material, false); }) ||
        !Prepare(Face, Cache.FaceSlots, FSlots::TeethSlotName, Mouth ? 1 : 0, nullptr, Teeth) ||
        !Prepare(Face, Cache.FaceSlots, FSlots::EyelashesSlotName, LashVariant,
            TEXT("/MetaHumanCharacter/Materials/MI_Eyelashes_LowerLODs.MI_Eyelashes_LowerLODs"), Lashes, false) ||
        !Prepare(Face, Cache.FaceSlots, FSlots::EyelashesHiLodSlotName, LashVariant,
            TEXT("/MetaHumanCharacter/Materials/MI_Eyelashes_HigherLODs.MI_Eyelashes_HigherLODs"), Lashes, false))
        return Error;

    for (const auto& Change : Assignments)
    {
        UMaterialInterface* Current = Change.Mesh->GetMaterial(Change.Slot);
        const auto* Dynamic = Cast<UMaterialInstanceDynamic>(Current);
        if (Current != Change.Material && (!Dynamic || Dynamic->Parent != Change.Material))
            Change.Mesh->SetMaterial(Change.Slot, Change.Material);
    }
    auto ReleaseInactiveTextures = [](USkeletalMeshComponent& Mesh, TMap<int32, FSlot>& Slots)
    {
        for (auto& Slot : Slots)
        {
            UMaterialInterface* Current = Mesh.GetMaterial(Slot.Key);
            for (auto& Variant : Slot.Value.Variants)
                if ((Variant.Key & FHumanDuckLumenTextureBinding::ActiveVariant) && Variant.Value.IsValid() &&
                    Variant.Value.Get() != Current)
                    Variant.Value->ClearParameterValues();
        }
    };
    ReleaseInactiveTextures(Face, Cache.FaceSlots);
    ReleaseInactiveTextures(Body, Cache.BodySlots);
    return {};
}

FPreviewMaterials* GetCache(AActor& Character)
{
    USkeletalMeshComponent* Face = nullptr;
    USkeletalMeshComponent* Body = nullptr;
    for (auto* Mesh : TInlineComponentArray<USkeletalMeshComponent*>(&Character))
    {
        if (Mesh->GetFName() == TEXT("Face"))
            Face = Mesh;
        else if (Mesh->GetFName() == TEXT("Body"))
            Body = Mesh;
    }
    if (!Face || !Body)
        return nullptr;

    static FPreviewMaterials Cache;
    if (Cache.Actor.Get() != &Character || Cache.Face.Get() != Face || Cache.Body.Get() != Body)
    {
        Cache = {};
        Cache.Actor = &Character;
        Cache.Face = Face;
        Cache.Body = Body;
    }
    return &Cache;
}
}

FString UHumanDuckLumenAppearanceLibrary::PrepareTextures(AActor* Character, const FString& ManifestFile, int64 Revision)
{
    using namespace HumanDuckLiveAppearance;
    if (!IsValid(Character) || !Character->HasAnyFlags(RF_Transient) || Revision < 1)
        return TEXT("Live textures require a transient preview character and a valid revision.");
    FPreviewMaterials* Cache = GetCache(*Character);
    if (!Cache)
        return TEXT("Live textures require the assembled face and body.");
    FString Error;
    Cache->Textures.Load(ManifestFile, Revision, Error);
    return Error;
}

FString UHumanDuckLumenAppearanceLibrary::ApplyAppearance(AActor* Character, const FString& SettingsJson)
{
    using namespace HumanDuckLiveAppearance;
    if (!IsValid(Character) || !Character->HasAnyFlags(RF_Transient))
        return TEXT("Live appearance requires the transient preview character.");
    TSharedPtr<FJsonObject> Root;
    if (SettingsJson.Len() > 64 * 1024 || !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(SettingsJson), Root) || !Root)
        return TEXT("Invalid live appearance JSON.");

    FString Error;
    const auto SurfaceObject = OptionalObject(*Root, TEXT("surface_appearance"), Error);
    const auto MouthObject = OptionalObject(*Root, TEXT("mouth_appearance"), Error);
    const auto Pigment = OptionalObject(*Root, TEXT("lash_pigment"), Error);
    if (!Error.IsEmpty())
        return Error;
    FHumanDuckSurfaceAppearance Surface;
    if (SurfaceObject)
    {
        for (const TCHAR* Field : { TEXT("skin"), TEXT("skin_multiplier"), TEXT("left_eye"), TEXT("right_eye"), TEXT("makeup") })
            if (const auto Value = SurfaceObject->TryGetField(Field); Value && Value->IsNull())
                SurfaceObject->RemoveField(Field);
        if (!SurfaceObject->Values.IsEmpty())
        {
            FString SurfaceJson;
            const auto Writer = TJsonWriterFactory<TCHAR, TCondensedJsonPrintPolicy<TCHAR>>::Create(&SurfaceJson);
            FJsonSerializer::Serialize(SurfaceObject.ToSharedRef(), Writer);
            if (!FHumanDuckSurfaceAppearance::Read(SurfaceJson, Surface, Error))
                return Error;
        }
    }
    FMouth Mouth;
    if ((MouthObject && !ReadMouth(*MouthObject, Pigment.Get(), Mouth)) || (Pigment && !MouthObject))
        return TEXT("Invalid live mouth appearance or eyelash pigment.");

    FPreviewMaterials* Cache = GetCache(*Character);
    if (!Cache)
        return TEXT("Live appearance requires the assembled face and body.");
    return UpdateMaterials(*Cache->Face.Get(), *Cache->Body.Get(), *Cache, Surface, MouthObject ? &Mouth : nullptr);
}
