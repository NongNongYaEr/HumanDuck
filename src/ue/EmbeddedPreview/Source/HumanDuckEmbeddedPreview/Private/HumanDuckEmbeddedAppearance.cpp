#include "HumanDuckEmbeddedAppearance.h"
#include "HumanDuckCavityEncoding.h"

#include "Components/SkeletalMeshComponent.h"
#include "Dom/JsonObject.h"
#include "Engine/SkeletalMesh.h"
#include "Engine/Texture2D.h"
#include "Engine/World.h"
#include "GameFramework/Actor.h"
#include "GroomComponent.h"
#include "MaterialDomain.h"
#include "Materials/Material.h"
#include "Materials/MaterialInstanceDynamic.h"
#include "Math/Float16Color.h"
#include "Misc/PackageName.h"
#include "ProceduralMeshComponent.h"
#include "Rendering/SkeletalMeshRenderData.h"
#include "Serialization/JsonSerializer.h"
#include "StaticParameterSet.h"
#include "UObject/StrongObjectPtr.h"

#include "HumanDuckSurfaceAppearance.cpp"

namespace
{
constexpr int32 LocalSlotCount = 7;
constexpr int32 RawSlot = 6;
constexpr int32 TextureCount = 14;
constexpr int32 SkinFace = 0, SkinBody = 1, EyeLeft = 2, EyeRight = 3, Teeth = 4;
constexpr int32 MakeupVariant = 1, FrecklesVariant = 2, AccentsVariant = 4, TextureVariant = 8;
constexpr int32 BodyDetailUnavailable = 8, BodyDetailVariant = 16;
const TCHAR* const SkinNames[] = {
    TEXT("head_shader_shader"), TEXT("head_LOD1_shader_shader"), TEXT("head_LOD2_shader_shader"),
    TEXT("head_LOD3_shader_shader"), TEXT("head_LOD4_shader_shader"), TEXT("head_LOD57_shader_shader")
};
const TCHAR* const OtherMaterialNames[] = {
    TEXT("body_shader_shader"), TEXT("eyeLeft_shader_shader"), TEXT("eyeRight_shader_shader"), TEXT("teeth_shader_shader"),
    TEXT("eyelashes_shader_shader"), TEXT("eyelashes_HiLOD_shader_shader")
};
const TCHAR* const ExistingLocalNames[] = {
    TEXT("WardrobeHair"), TEXT("WardrobeTop"), TEXT("WardrobeBottom"), TEXT("WardrobeEyebrows"),
    TEXT("WardrobeBeard"), TEXT("WardrobePeachFuzz")
};

struct FLocalTextureSlot { const TCHAR* Parameter; bool bBody, bSRGB; };
constexpr FLocalTextureSlot TextureSlots[TextureCount] = {
    { TEXT("Basecolor"), false, true }, { TEXT("Normal"), false, false }, { TEXT("Roughness"), false, false },
    { TEXT("Basecolor"), true, true }, { TEXT("Normal"), true, false }, { TEXT("Roughness"), true, false },
    { TEXT("Basecolor Animated Delta cm1"), false, false }, { TEXT("Basecolor Animated Delta cm2"), false, false },
    { TEXT("Basecolor Animated Delta cm3"), false, false }, { TEXT("Normal Animated Delta wm1"), false, false },
    { TEXT("Normal Animated Delta wm2"), false, false }, { TEXT("Normal Animated Delta wm3"), false, false },
    { TEXT("Cavity"), false, false }, { TEXT("Cavity"), true, false }
};

struct FSurfaceSlot
{
    TWeakObjectPtr<USkeletalMeshComponent> Mesh;
    int32 Index = INDEX_NONE;
    TStrongObjectPtr<UMaterialInterface> Base;
    TStrongObjectPtr<UMaterialInstanceDynamic> Draft;
    TMap<int32, TStrongObjectPtr<UMaterialInstanceDynamic>> CookedDrafts;
};

struct FAppearanceState
{
    struct FSculptHiddenSection { int32 Lod, Section, Material; };
    TWeakObjectPtr<AActor> Actor, RawOwner;
    TWeakObjectPtr<USkeletalMeshComponent> Face, Body;
    TStrongObjectPtr<UMaterialInterface> LocalMaterial;
    TStrongObjectPtr<UMaterialInterface> SculptClay;
    TMap<TWeakObjectPtr<UMeshComponent>, TArray<TStrongObjectPtr<UMaterialInterface>>> SculptMaterials;
    TArray<FSculptHiddenSection> SculptHiddenFaceSections;
    TWeakObjectPtr<UProceduralMeshComponent> LocalMeshes[LocalSlotCount];
    TMap<FName, FSurfaceSlot> Materials;
    TStrongObjectPtr<UTexture2D> Textures[TextureCount];
    int32 TextureModes[TextureCount]{};
    int32 FaceBoundTextures[UE_ARRAY_COUNT(SkinNames)]{};
    int32 BodyBoundTextures = 0;
    bool bUsesCreatorBodyDetail = false;
    int32 UnboundAppearanceMask = 0;
    int32 ReplaceMask = 0;
};

FAppearanceState& State(AActor& Actor)
{
    static FAppearanceState Preview;
    if (Preview.Actor.Get() == &Actor)
        return Preview;

    if (AActor* Owner = Preview.RawOwner.Get())
        Owner->Destroy();
    Preview = {};
    Preview.Actor = &Actor;
    for (auto* Mesh : TInlineComponentArray<USkeletalMeshComponent*>(&Actor))
    {
        if (Mesh->GetFName() == TEXT("Face"))
            Preview.Face = Mesh;
        else if (Mesh->GetFName() == TEXT("Body"))
            Preview.Body = Mesh;
        else if (Mesh->GetFName() == TEXT("WardrobeTop") || Mesh->GetFName() == TEXT("WardrobeBottom") ||
            Mesh->GetFName() == TEXT("WardrobeHair"))
            if (!Preview.LocalMaterial.IsValid())
                Preview.LocalMaterial.Reset(Mesh->GetMaterial(0));
    }
    return Preview;
}

FSurfaceSlot* FindSlot(FAppearanceState& State, const TCHAR* Name, bool bBody)
{
    USkeletalMeshComponent* Mesh = bBody ? State.Body.Get() : State.Face.Get();
    if (!Mesh)
        return nullptr;
    const int32 Index = Mesh->GetMaterialIndex(Name);
    if (Index == INDEX_NONE)
        return nullptr;
    FSurfaceSlot& Slot = State.Materials.FindOrAdd(FName(Name));
    if (!Slot.Base.IsValid())
    {
        Slot.Mesh = Mesh;
        Slot.Index = Index;
        UMaterialInterface* Current = Mesh->GetMaterial(Index);
        if (auto* Dynamic = Cast<UMaterialInstanceDynamic>(Current))
            Current = Dynamic->Parent;
        Slot.Base.Reset(Current);
    }
    return Slot.Base.IsValid() ? &Slot : nullptr;
}

TSharedPtr<FJsonObject> Section(const FJsonObject& Root, const TCHAR* Name)
{
    const TSharedPtr<FJsonObject>* Child = nullptr;
    return Root.TryGetObjectField(Name, Child) ? *Child : nullptr;
}

int32 FaceSkinVariant(const FHumanDuckSurfaceAppearance& Surface)
{
    const auto& Makeup = Surface.Makeup;
    const bool bMakeup = Surface.bMakeup && (Makeup.Foundation.bApplyFoundation ||
        Makeup.Eyes.Type != EMetaHumanCharacterEyeMakeupType::None ||
        Makeup.Blush.Type != EMetaHumanCharacterBlushMakeupType::None ||
        Makeup.Lips.Type != EMetaHumanCharacterLipsMakeupType::None);
    const bool bFreckles = Surface.bSkin && static_cast<int32>(Surface.Skin.Freckles.Mask) != 0;
    return (bMakeup ? MakeupVariant : 0) | (bFreckles ? FrecklesVariant : 0) |
        (Surface.HasAuthoredSkinAccents() ? AccentsVariant : 0);
}

UMaterialInterface* LoadSkinVariant(const USkeletalMeshComponent& Mesh, int32 Slot, int32 Variant)
{
    const auto* Asset = Mesh.GetSkeletalMeshAsset();
    if (!Asset)
        return nullptr;
    const FString Folder = FPackageName::GetLongPackagePath(Asset->GetOutermost()->GetName());
    const FString Name = FString::Printf(TEXT("MI_HumanDuck_EmbeddedSkin_%d_%d"), Slot, Variant);
    return LoadObject<UMaterialInterface>(nullptr, *(Folder / (Name + TEXT(".") + Name)), nullptr, LOAD_NoWarn);
}

bool HasTextureDraft(const FAppearanceState& State, bool bBody)
{
    for (int32 Index = 0; Index < TextureCount; ++Index)
        if (State.TextureModes[Index] != 0 && TextureSlots[Index].bBody == bBody)
            return true;
    return false;
}

bool NeedsSkinTextureVariant(const FAppearanceState& State, bool bBody, int32 Lod)
{
    for (int32 Slot = 0; Slot < TextureCount; ++Slot)
    {
        if (TextureSlots[Slot].bBody != bBody || State.TextureModes[Slot] != 2 || Slot == 0 || Slot == 3)
            continue;
        if ((Slot < 6 || Slot >= 12) || Lod < 2)
            return true;
    }
    return false;
}

bool ExplicitlyDisabled(const UMaterialInterface& Material, const TCHAR* Name)
{
    const FName Key(Name);
    const auto* Instance = Cast<UMaterialInstance>(&Material);
    while (Instance)
    {
        const auto Parameters = Instance->GetStaticParameters();
        for (const auto& Parameter : Parameters.StaticSwitchParameters)
            if (Parameter.ParameterInfo.Name == Key && Parameter.bOverride)
                return !Parameter.Value;
        Instance = Cast<UMaterialInstance>(Instance->Parent);
    }
    return false;
}

void BindTextures(FAppearanceState& State, UMaterialInstanceDynamic& Draft, UMaterialInterface& Base, bool bBody,
    const UMaterialInterface& Active, int32 Lod, int32& Bound, bool bUseCreatorBodyDetail)
{
    auto* Constant = Cast<UMaterialInstance>(&Base);
    UMaterialInterface* Parent = Constant && Constant->Parent ? Constant->Parent.Get() : &Base;
    for (int32 Index = 0; Index < TextureCount; ++Index)
    {
        const FLocalTextureSlot& Texture = TextureSlots[Index];
        if (Texture.bBody != bBody || State.TextureModes[Index] == 0 || (Index >= 6 && Index <= 11 && Lod >= 2))
            continue;
        if (bBody && bUseCreatorBodyDetail && (Index == 4 || Index == 13))
            continue;
        const FMaterialParameterInfo Name(Texture.Parameter);
        UTexture* Current = nullptr;
        if (!Base.GetTextureParameterValue(FHashedMaterialParameterInfo(Name), Current) || !Current ||
            Current->VirtualTextureStreaming)
            continue;
        UTexture* Target = State.Textures[Index].Get();
        if (State.TextureModes[Index] == 1)
        {
            if (!Parent->GetTextureParameterValue(FHashedMaterialParameterInfo(Name), Target))
                continue;
        }
        if (!Target || Target->VirtualTextureStreaming || Current->SRGB != Target->SRGB ||
            (Current->CompressionSettings == TC_Normalmap) != (Target->CompressionSettings == TC_Normalmap))
            continue;
        const TCHAR* Switch = Index == 1 || Index == 4 ? TEXT("Use Normal Map") :
            Index == 2 || Index == 5 ? TEXT("Use Roughness Map as Base") :
            Index >= 6 && Index <= 11 ? TEXT("Use Animated Maps") : Index >= 12 ? TEXT("Use Cavity") : nullptr;
        if (State.TextureModes[Index] == 2 && Switch && ExplicitlyDisabled(Active, Switch))
            continue;
        Draft.SetTextureParameterValueByInfo(Name, Target);
        if (Index == 0 || Index == 3)
            Draft.SetScalarParameterValue(TEXT("Use Texture Override"), State.TextureModes[Index] == 2 ? 1.f : 0.f);
        Bound |= 1 << Index;
    }
}

void ApplyMouth(UMaterialInstanceDynamic& Draft, const FJsonObject& Object)
{
    const auto Vector = [&](const TCHAR* Key, const TCHAR* Parameter)
    {
        const TArray<TSharedPtr<FJsonValue>>* Channels = nullptr;
        if (!Object.TryGetArrayField(Key, Channels) || Channels->Num() != 3)
            return;
        FLinearColor Color(0, 0, 0);
        for (int32 Index = 0; Index < 3; ++Index)
        {
            double Channel = 0;
            if (!(*Channels)[Index]->TryGetNumber(Channel) || !FMath::IsFinite(Channel) || Channel < 0 || Channel > 1)
                return;
            Color.Component(Index) = static_cast<float>(Channel);
        }
        Draft.SetVectorParameterValue(Parameter, Color);
    };
    Vector(TEXT("teeth_color"), TEXT("Teeth Basecolor Multiply"));
    Vector(TEXT("gum_color"), TEXT("Gums Basecolor Multiply"));
    Vector(TEXT("plaque_color"), TEXT("Plaque Basecolor Multiply"));
    double Amount = 0;
    if (Object.TryGetNumberField(TEXT("plaque_amount"), Amount) && FMath::IsFinite(Amount) && Amount >= 0 && Amount <= 1)
        Draft.SetScalarParameterValue(TEXT("Plaque Amount"), static_cast<float>(Amount));
}

UMaterialInterface* MeshMaterial(FAppearanceState& State)
{
    if (State.LocalMaterial.IsValid())
        return State.LocalMaterial.Get();
    if (FPackageName::DoesPackageExist(TEXT("/Game/HumanDuck/M_HumanDuck_Imported")))
        if (auto* Material = LoadObject<UMaterialInterface>(nullptr, TEXT("/Game/HumanDuck/M_HumanDuck_Imported.M_HumanDuck_Imported")))
        {
            State.LocalMaterial.Reset(Material);
            return Material;
        }
    return UMaterial::GetDefaultMaterial(MD_Surface);
}
}

FString HumanDuckEmbeddedApplyAppearance(AActor& Actor, const FString& Json)
{
    TSharedPtr<FJsonObject> Root;
    if (Json.Len() > 64 * 1024 || !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Json), Root) || !Root)
        return TEXT("Invalid embedded appearance JSON.");
    const auto SurfaceObject = Section(*Root, TEXT("surface_appearance"));
    const auto Mouth = Section(*Root, TEXT("mouth_appearance"));
    FHumanDuckSurfaceAppearance Surface;
    FString Error;
    if (SurfaceObject)
    {
        for (const TCHAR* Field : {TEXT("skin"), TEXT("skin_multiplier"), TEXT("left_eye"), TEXT("right_eye"), TEXT("makeup")})
            if (const auto Value = SurfaceObject->TryGetField(Field); Value && Value->IsNull())
                SurfaceObject->RemoveField(Field);
        if (!SurfaceObject->Values.IsEmpty())
        {
            FString SurfaceJson;
            FJsonSerializer::Serialize(SurfaceObject.ToSharedRef(), TJsonWriterFactory<>::Create(&SurfaceJson));
            if (!FHumanDuckSurfaceAppearance::Read(SurfaceJson, Surface, Error))
                return Error;
        }
    }

    auto& Preview = State(Actor);
    FMemory::Memzero(Preview.FaceBoundTextures);
    Preview.BodyBoundTextures = 0;
    Preview.UnboundAppearanceMask = 0;
    Preview.bUsesCreatorBodyDetail = Surface.CreatorBodyTextureIndex != INDEX_NONE;
    TArray<FName> Unsupported;
    auto Update = [&](const TCHAR* Name, bool bBody, bool bEnabled, const auto& Apply)
    {
        FSurfaceSlot* Slot = FindSlot(Preview, Name, bBody);
        if (!Slot)
            return;
        USkeletalMeshComponent* Mesh = Slot->Mesh.Get();
        if (!bEnabled)
        {
            if (Mesh->GetMaterial(Slot->Index) == Slot->Draft.Get())
                Mesh->SetMaterial(Slot->Index, Slot->Base.Get());
            if (Slot->Draft.IsValid())
                Slot->Draft->ClearParameterValues();
            return;
        }
        if (!Slot->Draft.IsValid())
            Slot->Draft.Reset(UMaterialInstanceDynamic::Create(Slot->Base.Get(), &Actor));
        else
            Slot->Draft->ClearParameterValues();
        if (Slot->Draft.IsValid())
        {
            Apply(*Slot->Draft.Get(), *Slot->Base.Get());
            if (Mesh->GetMaterial(Slot->Index) != Slot->Draft.Get())
                Mesh->SetMaterial(Slot->Index, Slot->Draft.Get());
        }
    };

    const auto UpdateSkin = [&](const TCHAR* Name, bool bBody, int32 Lod)
    {
        const bool bBodyDetail = Surface.CreatorBodyTextureIndex != INDEX_NONE;
        FSurfaceSlot* Slot = FindSlot(Preview, Name, bBody);
        if (!Slot)
        {
            if (bBodyDetail && bBody)
                Preview.UnboundAppearanceMask |= BodyDetailUnavailable;
            return;
        }
        USkeletalMeshComponent* Mesh = Slot->Mesh.Get();
        UMaterialInterface& Base = *Slot->Base.Get();
        const int32 SkinFeatures = bBody ? 0 : FaceSkinVariant(Surface);
        const int32 TextureFeatures = NeedsSkinTextureVariant(Preview, bBody, Lod) ? TextureVariant :
            bBody && bBodyDetail ? BodyDetailVariant : 0;
        const int32 Variant = SkinFeatures | TextureFeatures;
        const bool bActiveLod = !bBody && Lod == FMath::Clamp(Mesh->GetPredictedLODLevel(), 0, 5);
        if (!Surface.bSkin && !(Surface.bMakeup && !bBody) && !HasTextureDraft(Preview, bBody))
        {
            if (Mesh->GetMaterial(Slot->Index) != &Base)
                Mesh->SetMaterial(Slot->Index, &Base);
            return;
        }
        auto* Draft = &Slot->Draft;
        UMaterialInterface* Parent = &Base;
        if (Variant)
        {
            if (auto* Existing = Slot->CookedDrafts.Find(Variant); Existing && Existing->IsValid())
                Parent = (*Existing)->Parent;
            else if (auto* Loaded = LoadSkinVariant(*Mesh, bBody ? UE_ARRAY_COUNT(SkinNames) : Lod, Variant))
                Parent = Loaded;
            if (Parent != &Base)
                Draft = &Slot->CookedDrafts.FindOrAdd(Variant);
            else if (bActiveLod)
                Preview.UnboundAppearanceMask |= SkinFeatures;
            else if (bBody && bBodyDetail && (ExplicitlyDisabled(Base, TEXT("Use Normal Map")) ||
                ExplicitlyDisabled(Base, TEXT("Use Cavity"))))
                Preview.UnboundAppearanceMask |= BodyDetailUnavailable;
        }
        if (!Draft->IsValid())
            Draft->Reset(UMaterialInstanceDynamic::Create(Parent, &Actor));
        if (!Draft->IsValid())
            return;
        (*Draft)->ClearParameterValues();
        TArray<FName> Missing;
        Surface.ApplyLiveSkin(*Draft->Get(), !bBody, Error, Missing);
        BindTextures(Preview, *Draft->Get(), Base, bBody, *Parent, Lod,
            bBody ? Preview.BodyBoundTextures : Preview.FaceBoundTextures[Lod], bBodyDetail);
        if (bBodyDetail && (bBody || bActiveLod))
            for (const FName Parameter : Missing)
            {
                const FString Key = Parameter.ToString();
                if (Key.StartsWith(bBody ? TEXT("Normal") : TEXT("Normal_CHEST")) ||
                    Key.StartsWith(bBody ? TEXT("Cavity") : TEXT("Cavity_Chest")))
                {
                    Preview.UnboundAppearanceMask |= BodyDetailUnavailable;
                    UE_LOG(LogTemp, Warning, TEXT("Creator body texture %d could not bind %s to %s"),
                        Surface.CreatorBodyTextureIndex, *Key, Name);
                }
            }
        if (bActiveLod)
        {
            for (const FName Parameter : Missing)
            {
                const FString Key = Parameter.ToString();
                if ((SkinFeatures & MakeupVariant) && Key.StartsWith(TEXT("Makeup ")))
                    Preview.UnboundAppearanceMask |= MakeupVariant;
                if ((SkinFeatures & FrecklesVariant) && Key.StartsWith(TEXT("Freckles")))
                    Preview.UnboundAppearanceMask |= FrecklesVariant;
                if ((SkinFeatures & AccentsVariant) && Key.StartsWith(TEXT("SA_")))
                    Preview.UnboundAppearanceMask |= AccentsVariant;
            }
        }
        if (Mesh->GetMaterial(Slot->Index) != Draft->Get())
            Mesh->SetMaterial(Slot->Index, Draft->Get());
    };
    for (int32 Lod = 0; Lod < UE_ARRAY_COUNT(SkinNames); ++Lod)
        UpdateSkin(SkinNames[Lod], false, Lod);
    UpdateSkin(OtherMaterialNames[0], true, 0);
    for (int32 Eye = 0; Eye < 2; ++Eye)
    {
        const bool bAuthoredEye = Eye == 0 ? Surface.bLeftEye : Surface.bRightEye;
        Update(OtherMaterialNames[Eye + 1], false, bAuthoredEye || Surface.HasAutomaticScleraTint(),
            [&](UMaterialInstanceDynamic& Draft, UMaterialInterface&)
            {
                if (bAuthoredEye)
                    Surface.ApplyLiveEye(Draft, Eye == 0, Error, Unsupported);
                else
                    Surface.ApplyLiveSclera(Draft, Error, Unsupported);
            });
    }
    Update(OtherMaterialNames[3], false, Mouth.IsValid(),
        [&](UMaterialInstanceDynamic& Draft, UMaterialInterface&) { ApplyMouth(Draft, *Mouth); });
    return Error;
}

FString HumanDuckEmbeddedApplyTexture(AActor& Actor, int32 Slot, int32 Mode, int32 Width, int32 Height,
    const uint8* Rgba, int32 ByteCount, bool bCavityVisibility)
{
    if (Slot < 0 || Slot >= TextureCount || Mode < 0 || Mode > 2 || (bCavityVisibility && Slot < 12))
        return TEXT("Invalid embedded texture slot.");
    auto& Preview = State(Actor);
    TStrongObjectPtr<UTexture2D> Map;
    if (Mode == 2)
    {
        if (!Rgba || Width < 1 || Width > 8192 || Height < 1 || Height > 8192 || ByteCount != 4LL * Width * Height)
            return TEXT("Invalid embedded texture pixels.");
        const FLocalTextureSlot& Contract = TextureSlots[Slot];
        if (Slot >= 6 && Slot <= 8)
        {
            TArray64<FFloat16Color> Linear;
            Linear.SetNumUninitialized(ByteCount / 4);
            constexpr float Scale = 1.0f / 255;
            for (int64 Index = 0; Index < Linear.Num(); ++Index)
            {
                const uint8* Pixel = Rgba + Index * 4;
                Linear[Index] = FFloat16Color(FLinearColor(Pixel[0] * Scale, Pixel[1] * Scale,
                    Pixel[2] * Scale, Pixel[3] * Scale));
            }
            Map.Reset(UTexture2D::CreateTransient(Width, Height, PF_FloatRGBA, NAME_None,
                TConstArrayView64<uint8>(reinterpret_cast<const uint8*>(Linear.GetData()), Linear.Num() * sizeof(FFloat16Color))));
        }
        else
        {
            TArray64<uint8> Bgra;
            Bgra.Append(Rgba, ByteCount);
            for (int64 Offset = 0; Offset < Bgra.Num(); Offset += 4)
            {
                if (bCavityVisibility)
                {
                    const FColor Packed = HumanDuckPackCavityVisibility(Bgra[Offset]);
                    Bgra[Offset] = Packed.B;
                    Bgra[Offset + 1] = Packed.G;
                    Bgra[Offset + 2] = Packed.R;
                    Bgra[Offset + 3] = Packed.A;
                }
                else
                    Swap(Bgra[Offset], Bgra[Offset + 2]);
            }
            Map.Reset(UTexture2D::CreateTransient(Width, Height, PF_B8G8R8A8, NAME_None, Bgra));
        }
        if (!Map.IsValid())
            return TEXT("Could not allocate the embedded texture.");
        Map->SRGB = Contract.bSRGB;
        Map->NeverStream = true;
        if (Slot == 1 || Slot == 4)
            Map->CompressionSettings = TC_Normalmap;
        Map->UpdateResource();
    }
    Preview.Textures[Slot] = MoveTemp(Map);
    Preview.TextureModes[Slot] = Mode;
    return {};
}

int32 HumanDuckEmbeddedUnboundTextures(AActor& Actor)
{
    const auto& Preview = State(Actor);
    const auto* Face = Preview.Face.Get();
    const int32 Lod = Face ? (Face->GetForcedLOD() > 0 ? Face->GetForcedLOD() - 1 : Face->GetPredictedLODLevel()) : 0;
    const int32 Bound = Preview.BodyBoundTextures | Preview.FaceBoundTextures[FMath::Clamp(Lod, 0, UE_ARRAY_COUNT(SkinNames) - 1)];
    int32 Missing = 0;
    for (int32 Index = 0; Index < TextureCount; ++Index)
        if (Preview.TextureModes[Index] != 0 && (Bound & (1 << Index)) == 0 &&
            !(Preview.bUsesCreatorBodyDetail && (Index == 4 || Index == 13)))
            Missing |= 1 << Index;
    return Missing;
}

int32 HumanDuckEmbeddedUnboundAppearance(AActor& Actor)
{
    return State(Actor).UnboundAppearanceMask;
}

int32 HumanDuckEmbeddedReadMaterial(AActor& Actor, int32 Slot, float* Value)
{
    if (!Value || Slot < SkinFace || Slot > Teeth)
        return 1;
    auto* Source = FindSlot(State(Actor), Slot == SkinFace ? SkinNames[0] : OtherMaterialNames[Slot - 1], Slot == SkinBody);
    if (!Source)
        return 1;
    UMaterialInterface* Current = Source->Mesh->GetMaterial(Source->Index);
    const FName Name = Slot <= SkinBody ? TEXT("Roughness UI Multiply") :
        Slot == Teeth ? TEXT("Plaque Amount") : TEXT("Pupil Dilation");
    return Current && Current->GetScalarParameterValue(FHashedMaterialParameterInfo(Name), *Value) ? 0 : 1;
}

int32 HumanDuckEmbeddedReadEye(AActor& Actor, bool bRight, int32* MaskPattern, int32* NormalPattern,
    float* ScleraRed, float* ScleraGreen, float* ScleraBlue)
{
    if (!MaskPattern || !NormalPattern || !ScleraRed || !ScleraGreen || !ScleraBlue)
        return 1;
    const auto* Source = FindSlot(State(Actor), OtherMaterialNames[bRight ? 2 : 1], false);
    const UMaterialInterface* Current = Source ? Source->Mesh->GetMaterial(Source->Index) : nullptr;
    FLinearColor Tint;
    if (!Current || !Current->GetVectorParameterValue(FHashedMaterialParameterInfo(TEXT("Sclera Color Multiply")), Tint))
        return 1;
    auto Pattern = [&](const TCHAR* Parameter, TCHAR Suffix) -> int32
    {
        UTexture* Value = nullptr;
        if (Current->GetTextureParameterValue(FHashedMaterialParameterInfo(Parameter), Value) && Value)
        {
            const FString Name = Value->GetName();
            if (Name.Len() == 10 && Name.StartsWith(TEXT("T_Iris_"), ESearchCase::IgnoreCase) &&
                Name[7] >= TEXT('A') && Name[7] <= TEXT('I') && Name[8] == TEXT('_') && Name[9] == Suffix)
                return Name[7] - TEXT('A');
        }
        return INDEX_NONE;
    };
    *MaskPattern = Pattern(TEXT("Iris Pattern Masks"), TEXT('M'));
    *NormalPattern = Pattern(TEXT("Iris Normal"), TEXT('N'));
    *ScleraRed = Tint.R;
    *ScleraGreen = Tint.G;
    *ScleraBlue = Tint.B;
    return 0;
}

int32 HumanDuckEmbeddedReadSkinToneGain(AActor& Actor, bool bBody, float* Red, float* Green, float* Blue)
{
    if (!Red || !Green || !Blue)
        return 1;
    const auto* Source = FindSlot(State(Actor), bBody ? OtherMaterialNames[0] : SkinNames[0], bBody);
    const UMaterialInterface* Current = Source ? Source->Mesh->GetMaterial(Source->Index) : nullptr;
    FLinearColor Gain;
    if (!Current || !Current->GetVectorParameterValue(FHashedMaterialParameterInfo(TEXT("Basecolor Global Multiply")), Gain))
        return 1;
    *Red = Gain.R;
    *Green = Gain.G;
    *Blue = Gain.B;
    return 0;
}

int32 HumanDuckEmbeddedReadSkinScalar(AActor& Actor, bool bBody, const TCHAR* Name, float* Value)
{
    if (!Name || !Value)
        return 1;
    const auto* Source = FindSlot(State(Actor), bBody ? OtherMaterialNames[0] : SkinNames[0], bBody);
    const UMaterialInterface* Current = Source ? Source->Mesh->GetMaterial(Source->Index) : nullptr;
    return Current && Current->GetScalarParameterValue(FHashedMaterialParameterInfo(Name), *Value) ? 0 : 1;
}

int32 HumanDuckEmbeddedReadBodyDetail(AActor& Actor, int32* Index)
{
    if (!Index)
        return 1;
    const auto Material = [&](bool bBody) -> const UMaterialInterface*
    {
        const auto* Source = FindSlot(State(Actor), bBody ? OtherMaterialNames[0] : SkinNames[0], bBody);
        return Source ? Source->Mesh->GetMaterial(Source->Index) : nullptr;
    };
    const auto* Body = Material(true);
    const auto* Face = Material(false);
    if (!Body || !Face)
        return 1;
    const auto Matches = [](const UMaterialInterface& Source, const TCHAR* Parameter, const FString& Asset)
    {
        UTexture* Texture = nullptr;
        if (!Source.GetTextureParameterValue(FHashedMaterialParameterInfo(Parameter), Texture) || !Texture)
            return false;
        const FString Name = Texture->GetName();
        return Texture->GetOutermost()->GetName() == TEXT("/MetaHumanCharacter/Optional/BodyTextures/SurfaceDetail/") + Asset ||
            (!Texture->SRGB && Name == LinearCavityPrefix + Asset);
    };
    *Index = INDEX_NONE;
    for (int32 Candidate = 0; Candidate < UE_ARRAY_COUNT(BodySurfaceIds); ++Candidate)
    {
        const FString Prefix = FString::Printf(TEXT("T_Chr%04d_"), BodySurfaceIds[Candidate]);
        if (Matches(*Body, TEXT("Normal"), Prefix + TEXT("Body_N")) &&
            Matches(*Body, TEXT("Cavity"), Prefix + TEXT("Body_Ca")) &&
            Matches(*Face, TEXT("Normal_CHEST"), Prefix + TEXT("Chest_N")) &&
            Matches(*Face, TEXT("Cavity_Chest"), Prefix + TEXT("Chest_Ca")))
        {
            *Index = Candidate;
            break;
        }
    }
    return 0;
}

int32 HumanDuckEmbeddedSetLocalMesh(AActor& Actor, int32 Slot, const FPreviewLocalVertex* Vertices, int32 VertexCount,
    const int32* Indices, int32 IndexCount)
{
    if (Slot < 0 || Slot >= LocalSlotCount || VertexCount < 0 || VertexCount > (Slot == RawSlot ? 2000000 : 400000) ||
        IndexCount < 0 || IndexCount > (Slot == RawSlot ? 6000000 : 2400000) || IndexCount % 3 != 0)
        return 1;
    auto& Preview = State(Actor);
    UProceduralMeshComponent* Mesh = Preview.LocalMeshes[Slot].Get();
    if (VertexCount == 0 && IndexCount == 0)
    {
        if (Mesh)
            Mesh->ClearMeshSection(0);
        return 0;
    }
    if (!Vertices || !Indices || VertexCount < 3 || IndexCount < 3)
        return 1;

    TArray<FVector> Positions, Normals;
    TArray<FColor> Colors;
    TArray<int32> Triangles;
    Positions.Reserve(VertexCount);
    Normals.Reserve(VertexCount);
    Colors.Reserve(VertexCount);
    Triangles.Reserve(IndexCount);
    for (int32 Index = 0; Index < VertexCount; ++Index)
    {
        const auto& Vertex = Vertices[Index];
        if (Vertex.Position.ContainsNaN() || Vertex.Normal.ContainsNaN() || Vertex.Color.ContainsNaN())
            return 1;
        Positions.Emplace(Vertex.Position);
        Normals.Emplace(Vertex.Normal.GetSafeNormal());
        Colors.Add(FLinearColor(Vertex.Color.X, Vertex.Color.Y, Vertex.Color.Z).ToFColor(false));
    }
    for (int32 Index = 0; Index < IndexCount; ++Index)
    {
        if (Indices[Index] < 0 || Indices[Index] >= VertexCount)
            return 1;
        Triangles.Add(Indices[Index]);
    }
    if (Slot == RawSlot)
    {
        for (int32 Index = 0; Index < IndexCount; Index += 3)
        {
            const int32 A = Triangles[Index], B = Triangles[Index + 1], C = Triangles[Index + 2];
            const FVector Facing = FVector::CrossProduct(Positions[C] - Positions[A], Positions[B] - Positions[A]);
            if (FVector::DotProduct(Facing, Normals[A] + Normals[B] + Normals[C]) < 0.0)
                Swap(Triangles[Index + 1], Triangles[Index + 2]);
        }
    }

    if (!Mesh)
    {
        AActor* Owner = &Actor;
        if (Slot == RawSlot)
        {
            FActorSpawnParameters Spawn;
            Spawn.ObjectFlags |= RF_Transient;
            Owner = Actor.GetWorld()->SpawnActor<AActor>(AActor::StaticClass(), FTransform::Identity, Spawn);
            if (!Owner)
                return 1;
            Preview.RawOwner = Owner;
        }
        Mesh = NewObject<UProceduralMeshComponent>(Owner, NAME_None, RF_Transient);
        Owner->AddInstanceComponent(Mesh);
        if (Slot == RawSlot)
            Owner->SetRootComponent(Mesh);
        else
            Mesh->SetupAttachment(Actor.GetRootComponent());
        Mesh->SetCollisionEnabled(ECollisionEnabled::NoCollision);
        Mesh->SetMaterial(0, MeshMaterial(Preview));
        Mesh->RegisterComponent();
        Preview.LocalMeshes[Slot] = Mesh;
    }
    // Winding can change even when the source indices are identical after a sculpt stroke.
    const FProcMeshSection* Section = Mesh->GetProcMeshSection(0);
    if (Section && Section->ProcVertexBuffer.Num() == VertexCount && Section->ProcIndexBuffer.Num() == IndexCount &&
        FMemory::Memcmp(Section->ProcIndexBuffer.GetData(), Triangles.GetData(), IndexCount * sizeof(int32)) == 0)
    {
        Mesh->UpdateMeshSection(0, Positions, Normals, TArray<FVector2D>(), Colors, TArray<FProcMeshTangent>());
    }
    else
    {
        Mesh->CreateMeshSection(0, Positions, Triangles, Normals, TArray<FVector2D>(), Colors,
            TArray<FProcMeshTangent>(), false);
    }
    if (Slot == RawSlot && Preview.SculptClay.IsValid())
        HumanDuckEmbeddedSetSculptClay(Actor, true);
    return 0;
}

int32 HumanDuckEmbeddedSetLocalMeshVisibility(AActor& Actor, int32 ReplaceMask, int32 VisibleMask)
{
    if ((ReplaceMask | VisibleMask) & ~63)
        return 1;
    auto& Preview = State(Actor);
    for (int32 Slot = 0; Slot < RawSlot; ++Slot)
    {
        const int32 Bit = 1 << Slot;
        if (auto* Mesh = Preview.LocalMeshes[Slot].Get())
            Mesh->SetVisibility((VisibleMask & Bit) != 0);
        if (((ReplaceMask ^ Preview.ReplaceMask) & Bit) == 0)
            continue;
        for (auto* Mesh : TInlineComponentArray<USkeletalMeshComponent*>(&Actor))
            if (Mesh->GetFName() == FName(ExistingLocalNames[Slot]))
                Mesh->SetVisibility((ReplaceMask & Bit) == 0);
    }
    Preview.ReplaceMask = ReplaceMask;
    return 0;
}

int32 HumanDuckEmbeddedSetRawMeshVisible(AActor& Actor, int32 Visible)
{
    if (Visible < 0 || Visible > 1)
        return 1;
    auto& Preview = State(Actor);
    if (Visible == 1 && !Preview.LocalMeshes[RawSlot].IsValid())
        return 1;
    if (auto* Mesh = Preview.LocalMeshes[RawSlot].Get())
        Mesh->SetVisibility(Visible != 0);
    Actor.SetActorHiddenInGame(Visible != 0);
    return 0;
}

bool HumanDuckEmbeddedSetSculptClay(AActor& Actor, bool bEnabled)
{
    auto& Preview = State(Actor);
    if (!bEnabled)
    {
        if (USkeletalMeshComponent* Face = Preview.Face.Get())
            for (const auto& Section : Preview.SculptHiddenFaceSections)
                Face->ShowMaterialSection(Section.Material, Section.Section, true, Section.Lod);
        Preview.SculptHiddenFaceSections.Reset();
        for (const auto& Item : Preview.SculptMaterials)
            if (UMeshComponent* Mesh = Item.Key.Get())
                for (int32 Slot = 0; Slot < Item.Value.Num(); ++Slot)
                    Mesh->SetMaterial(Slot, Item.Value[Slot].Get());
        Preview.SculptMaterials.Reset();
        Preview.SculptClay.Reset();
        return true;
    }

    if (!Preview.SculptClay.IsValid())
    {
        UMaterialInterface* Clay = LoadObject<UMaterialInterface>(nullptr,
            TEXT("/Game/HumanDuck/M_HumanDuck_SculptClay.M_HumanDuck_SculptClay"));
        if (!Clay)
            return false;
        Preview.SculptClay.Reset(Clay);

        // Opaque clay would reveal the transparent occlusion, tear film and lash cards as solid geometry.
        if (USkeletalMeshComponent* Face = Preview.Face.Get())
        {
            const USkeletalMesh* Asset = Face->GetSkeletalMeshAsset();
            const FSkeletalMeshRenderData* Render = Asset ? Asset->GetResourceForRendering() : nullptr;
            const auto Names = Face->GetMaterialSlotNames();
            for (int32 Lod = 0; Render && Lod < Render->LODRenderData.Num(); ++Lod)
            {
                const auto& Sections = Render->LODRenderData[Lod].RenderSections;
                const auto* LodInfo = Asset->GetLODInfo(Lod);
                for (int32 Section = 0; Section < Sections.Num(); ++Section)
                {
                    const int32 BaseMaterial = Sections[Section].MaterialIndex;
                    const int32 Mapped = LodInfo && LodInfo->LODMaterialMap.IsValidIndex(Section) ?
                        LodInfo->LODMaterialMap[Section] : INDEX_NONE;
                    const int32 Material = Mapped == INDEX_NONE ? BaseMaterial : Mapped;
                    if (!Names.IsValidIndex(Material) || !Face->IsMaterialSectionShown(Material, Lod))
                        continue;
                    const FString Name = Names[Material].ToString();
                    if (Name.StartsWith(TEXT("eyelashes")) || Name.StartsWith(TEXT("eyeshell")) || Name.StartsWith(TEXT("eyeEdge")))
                    {
                        Preview.SculptHiddenFaceSections.Add({Lod, Section, BaseMaterial});
                        Face->ShowMaterialSection(BaseMaterial, Section, false, Lod);
                    }
                }
            }
        }
    }
    const auto SetClay = [&Preview](UMeshComponent* Mesh)
    {
        if (!Mesh || Preview.SculptMaterials.Contains(Mesh))
            return;
        auto& Original = Preview.SculptMaterials.Add(Mesh);
        const int32 Count = Mesh->GetNumMaterials();
        Original.Reserve(Count);
        for (int32 Slot = 0; Slot < Count; ++Slot)
        {
            Original.Emplace(Mesh->GetMaterial(Slot));
            Mesh->SetMaterial(Slot, Preview.SculptClay.Get());
        }
    };
    SetClay(Preview.Face.Get());
    SetClay(Preview.Body.Get());
    SetClay(Preview.LocalMeshes[RawSlot].Get());
    return true;
}

int32 HumanDuckEmbeddedApplyGroomStyle(UGroomComponent& Groom, const FString& Json, bool bEyelashes)
{
    TSharedPtr<FJsonObject> Root;
    if (!FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Json), Root) || !Root)
        return 1;
    const auto Basis = Section(*Root, TEXT("basis"));
    const auto Ombre = Section(*Root, TEXT("ombre"));
    const auto Highlights = Section(*Root, TEXT("highlights"));
    for (int32 Index = 0; Index < Groom.GetNumMaterials(); ++Index)
    {
        UMaterialInterface* Current = Groom.GetMaterial(Index);
        auto* Prior = Cast<UMaterialInstanceDynamic>(Current);
        UMaterialInterface* Base = Prior ? Prior->Parent.Get() : Current;
        if (!Base)
            continue;
        if (Root->Values.IsEmpty())
        {
            if (Prior)
                Groom.SetMaterial(Index, Base);
            continue;
        }
        auto* Draft = Prior ? Prior : UMaterialInstanceDynamic::Create(Base, &Groom);
        if (!Draft)
            continue;
        Draft->ClearParameterValues();
        const auto Number = [&](const TSharedPtr<FJsonObject>& Object, const TCHAR* Key, const TCHAR* Parameter)
        {
            double Value = 0;
            float Current = 0;
            const FMaterialParameterInfo Info(Parameter);
            if (Object && Object->TryGetNumberField(Key, Value) && FMath::IsFinite(Value) && Value >= 0 && Value <= 3 &&
                Draft->GetScalarParameterValue(FHashedMaterialParameterInfo(Info), Current))
                Draft->SetScalarParameterValueByInfo(Info, static_cast<float>(Value));
        };
        const auto Color = [&](const TSharedPtr<FJsonObject>& Object, const TCHAR* Key, const TCHAR* Parameter)
        {
            if (!Object || !Object->HasTypedField<EJson::Object>(Key))
                return;
            FString Error;
            const FLinearColor Value = FValues{*Object, Error}.Color(Key);
            const FMaterialParameterInfo Info(Parameter);
            FLinearColor Current;
            if (Error.IsEmpty() && Draft->GetVectorParameterValue(FHashedMaterialParameterInfo(Info), Current))
                Draft->SetVectorParameterValueByInfo(Info, Value);
        };
        Number(Basis, TEXT("melanin"), TEXT("hairMelanin"));
        Number(Basis, TEXT("redness"), TEXT("hairRedness"));
        Number(Basis, TEXT("roughness"), TEXT("HairRoughness"));
        Number(Basis, TEXT("whiteness"), TEXT("WhiteAmount"));
        Number(Basis, TEXT("lightness"), TEXT("LightAmount"));
        Color(Root, TEXT("dye"), TEXT("HairDye"));
        if (bEyelashes)
        {
            Number(Basis, TEXT("melanin"), TEXT("HairMelanin"));
            Number(Basis, TEXT("redness"), TEXT("HairRedness"));
            Number(Basis, TEXT("roughness"), TEXT("Roughness"));
            Color(Root, TEXT("dye"), TEXT("DyeColor"));
        }
        Color(Ombre, TEXT("color"), TEXT("OmbreHairDye"));
        Number(Ombre, TEXT("enabled"), TEXT("Ombre"));
        Number(Ombre, TEXT("shift"), TEXT("OmbreShift"));
        Number(Ombre, TEXT("contrast"), TEXT("OmbreContrast"));
        Number(Ombre, TEXT("intensity"), TEXT("OmbreIntensity"));
        Color(Highlights, TEXT("color"), TEXT("HighlightsHairDye"));
        Number(Highlights, TEXT("enabled"), TEXT("Highlights"));
        Number(Highlights, TEXT("melanin"), TEXT("HighlightsMelanin"));
        Number(Highlights, TEXT("redness"), TEXT("HighlightsRedness"));
        Number(Highlights, TEXT("blending"), TEXT("HighlightsBlending"));
        Number(Highlights, TEXT("intensity"), TEXT("HighlightsIntensity"));
        Number(Highlights, TEXT("variation"), TEXT("HighlightsVariationNumber"));
        if (!Prior)
            Groom.SetMaterial(Index, Draft);
    }
    return 0;
}

int32 HumanDuckEmbeddedReadEyelashStyle(UGroomComponent& Groom, float* Melanin, float* Redness, float* Roughness)
{
    if (!Melanin || !Redness || !Roughness)
        return 1;
    for (int32 Index = 0; Index < Groom.GetNumMaterials(); ++Index)
    {
        const UMaterialInterface* Material = Groom.GetMaterial(Index);
        if (!Material)
            continue;
        const auto Read = [Material](const TCHAR* Primary, const TCHAR* Secondary, float& Value)
        {
            return Material->GetScalarParameterValue(FHashedMaterialParameterInfo(Primary), Value) ||
                Material->GetScalarParameterValue(FHashedMaterialParameterInfo(Secondary), Value);
        };
        if (Read(TEXT("HairMelanin"), TEXT("hairMelanin"), *Melanin) &&
            Read(TEXT("HairRedness"), TEXT("hairRedness"), *Redness) &&
            Read(TEXT("HairRoughness"), TEXT("Roughness"), *Roughness))
            return 0;
    }
    return 1;
}
