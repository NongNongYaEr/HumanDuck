#include "HumanDuckSurfaceAppearance.h"

#include "Dom/JsonObject.h"
#include "Engine/Texture.h"
#include "Engine/Texture2D.h"
#include "Materials/MaterialInstanceConstant.h"
#include "Materials/MaterialInstanceDynamic.h"
#include "Misc/PackageName.h"
#include "Serialization/JsonReader.h"
#include "Serialization/JsonSerializer.h"

#if WITH_EDITOR
#include "AssetRegistry/AssetRegistryModule.h"
#include "UObject/SavePackage.h"
#endif

static constexpr TCHAR CreatorBodySurfaceFolder[] = TEXT("Optional/BodyTextures/SurfaceDetail");
static constexpr TCHAR LinearCavityPrefix[] = TEXT("T_HumanDuck_Linear_");

#if WITH_EDITOR
UTexture2D* HumanDuckPrepareLinearCreatorCavity(const FString& Folder, const FString& SourceName, FString& Error)
{
    const FString Name = LinearCavityPrefix + SourceName;
    const FString PackageName = Folder / Name;
    UPackage* Package = Folder.IsEmpty() ? GetTransientPackage() : CreatePackage(*PackageName);
    if (auto* Ready = FindObject<UTexture2D>(Package, *Name))
        return Ready;
    const FString SourcePath = FString::Printf(TEXT("/MetaHumanCharacter/%s/%s.%s"), CreatorBodySurfaceFolder,
        *SourceName, *SourceName);
    auto* Source = LoadObject<UTexture2D>(nullptr, *SourcePath);
    if (!Source || !Source->Source.IsValid())
    {
        Error = TEXT("Missing Creator cavity source ") + SourcePath;
        return nullptr;
    }
    auto* Linear = DuplicateObject<UTexture2D>(Source, Package, *Name);
    Linear->SRGB = false;
    Linear->CompressionSettings = TC_Masks;
    Linear->LODGroup = TEXTUREGROUP_CharacterSpecular;
    if (Folder.IsEmpty())
    {
        Linear->SetFlags(RF_Transient);
        Linear->ClearFlags(RF_Public | RF_Standalone);
        Linear->PostEditChange();
        return Linear;
    }
    Linear->ClearFlags(RF_Transient);
    Linear->SetFlags(RF_Public | RF_Standalone);
    Linear->PostEditChange();
    FAssetRegistryModule::AssetCreated(Linear);
    FSavePackageArgs Args;
    Args.TopLevelFlags = RF_Public | RF_Standalone;
    const FString File = FPackageName::LongPackageNameToFilename(PackageName, FPackageName::GetAssetPackageExtension());
    if (UPackage::SavePackage(Package, Linear, *File, Args))
        return Linear;
    Error = TEXT("Could not save linear Creator cavity ") + PackageName;
    return nullptr;
}
#endif

namespace
{
constexpr int32 BodySurfaceIds[] = { 5, 18, 23, 12, 13, 15, 35, 11, 21 };

struct FValues
{
    const FJsonObject& Object;
    FString& Error;

    void Invalid(const TCHAR* Name) const
    {
        if (Error.IsEmpty())
            Error = FString::Printf(TEXT("Missing or invalid surface setting '%s'."), Name);
    }

    const FJsonObject* Optional(const TCHAR* Name) const
    {
        if (!Object.HasField(Name))
            return nullptr;
        const TSharedPtr<FJsonObject>* Value = nullptr;
        if (Object.TryGetObjectField(Name, Value) && Value && Value->IsValid())
            return Value->Get();
        Invalid(Name);
        return nullptr;
    }

    FValues Section(const TCHAR* Name) const
    {
        if (const FJsonObject* Value = Optional(Name))
            return { *Value, Error };
        static const FJsonObject Empty;
        Invalid(Name);
        return { Empty, Error };
    }

    float Number(const TCHAR* Name, double Min = 0, double Max = 1) const
    {
        double Value = 0;
        if (Object.TryGetNumberField(Name, Value) && FMath::IsFinite(Value) && Value >= Min && Value <= Max)
            return static_cast<float>(Value);
        Invalid(Name);
        return static_cast<float>(Min);
    }

    int32 Index(const TCHAR* Name, int32 Max) const
    {
        const float Value = Number(Name, 0, Max);
        const int32 Integer = static_cast<int32>(Value);
        if (Value != Integer)
            Invalid(Name);
        return Integer;
    }

    bool Switch(const TCHAR* Name) const
    {
        bool Value = false;
        if (!Object.TryGetBoolField(Name, Value))
            Invalid(Name);
        return Value;
    }

    FLinearColor Color(const TCHAR* Name, double Max = 1) const
    {
        const FValues Rgb = Section(Name);
        return { Rgb.Number(TEXT("x"), 0, Max), Rgb.Number(TEXT("y"), 0, Max), Rgb.Number(TEXT("z"), 0, Max), 1.0f };
    }
};

struct FAccentName
{
    const TCHAR* Key;
    const TCHAR* Parameter;
    FMetaHumanCharacterAccentRegionProperties FMetaHumanCharacterAccentRegions::* Member;
};

constexpr FAccentName AccentNames[] =
{
    { TEXT("scalp"), TEXT("Scalp"), &FMetaHumanCharacterAccentRegions::Scalp },
    { TEXT("forehead"), TEXT("Forehead"), &FMetaHumanCharacterAccentRegions::Forehead },
    { TEXT("nose"), TEXT("Nose"), &FMetaHumanCharacterAccentRegions::Nose },
    { TEXT("under_eye"), TEXT("UnderEye"), &FMetaHumanCharacterAccentRegions::UnderEye },
    { TEXT("cheeks"), TEXT("Cheeks"), &FMetaHumanCharacterAccentRegions::Cheeks },
    { TEXT("lips"), TEXT("Lips"), &FMetaHumanCharacterAccentRegions::Lips },
    { TEXT("chin"), TEXT("Chin"), &FMetaHumanCharacterAccentRegions::Chin },
    { TEXT("ears"), TEXT("Ears"), &FMetaHumanCharacterAccentRegions::Ears },
};

void ReadSkin(FValues Value, FHumanDuckSurfaceAppearance& Out)
{
    auto& Skin = Out.Skin.Skin;
    Skin.U = Value.Number(TEXT("tone_u"));
    Skin.V = Value.Number(TEXT("tone_v"));
    Skin.Roughness = Value.Number(TEXT("roughness"), .85, 1.15);
    Out.FaceDetail = Value.Index(TEXT("face_detail"), 3);
    Out.BodyDetail = Value.Index(TEXT("body_detail"), 3);
    if (const auto Index = Value.Object.TryGetField(TEXT("creator_body_texture_index")); Index && !Index->IsNull())
        Out.CreatorBodyTextureIndex = Value.Index(TEXT("creator_body_texture_index"), 8);
    Skin.FaceTextureIndex = FMath::Min(Out.FaceDetail, 1);
    Skin.BodyTextureIndex = Out.CreatorBodyTextureIndex != INDEX_NONE ? Out.CreatorBodyTextureIndex : Out.BodyDetail;
    Skin.PalmLightness = Value.Number(TEXT("palm_lightness"));
    Skin.PalmTint = Value.Number(TEXT("palm_tint"));
    Skin.PalmCavityDarkness = Value.Number(TEXT("palm_cavity_darkness"));

    const FValues Freckles = Value.Section(TEXT("freckles"));
    Out.Skin.Freckles.Mask = static_cast<EMetaHumanCharacterFrecklesMask>(Freckles.Index(TEXT("style"), 3));
    Out.Skin.Freckles.Density = Freckles.Number(TEXT("density"));
    Out.Skin.Freckles.Strength = Freckles.Number(TEXT("strength"));
    Out.Skin.Freckles.Saturation = Freckles.Number(TEXT("saturation"));
    Out.Skin.Freckles.ToneShift = Freckles.Number(TEXT("tone_shift"));

    const FValues Accents = Value.Section(TEXT("accents"));
    for (const FAccentName& Region : AccentNames)
    {
        const FLinearColor Rgb = Accents.Color(Region.Key);
        auto& Target = Out.Skin.Accents.*(Region.Member);
        Target.Redness = Rgb.R;
        Target.Saturation = Rgb.G;
        Target.Lightness = Rgb.B;
    }

    auto ReadNails = [](FValues Nail, FLinearColor& Color, float& Amount, float& Roughness, float& Metallic)
    {
        Color = Nail.Color(TEXT("color"));
        Amount = Nail.Number(TEXT("amount"));
        Roughness = Nail.Number(TEXT("roughness"));
        Metallic = Nail.Number(TEXT("metallic"));
    };
    ReadNails(Value.Section(TEXT("fingernails")), Skin.FingernailTintColor, Skin.FingernailTintIntensity,
        Skin.FingernailRoughness, Skin.FingernailMetallic);
    ReadNails(Value.Section(TEXT("toenails")), Skin.ToenailTintColor, Skin.ToenailTintIntensity,
        Skin.ToenailRoughness, Skin.ToenailMetallic);
}

void ReadEye(FValues Value, FMetaHumanCharacterEyeProperties& Eye)
{
    auto& Iris = Eye.Iris;
    Iris.IrisPattern = static_cast<EMetaHumanCharacterEyesIrisPattern>(Value.Index(TEXT("pattern"), 8));
    Iris.BlendMethod = Value.Switch(TEXT("structural")) ? EMetaHumanCharacterEyesBlendMethod::Structural :
        EMetaHumanCharacterEyesBlendMethod::Radial;
    Iris.IrisRotation = FMath::Fmod(360.0f + Value.Number(TEXT("rotation"), -180, 180), 360.0f) / 360.0f;
    auto IrisCoordinates = [&](const TCHAR* ColorName, const TCHAR* PaletteName) -> FVector2f
    {
        const FLinearColor Preview = Value.Color(ColorName);
        if (const FJsonObject* Palette = Value.Optional(PaletteName))
        {
            const FValues Coordinates{ *Palette, Value.Error };
            return { Coordinates.Number(TEXT("x")), Coordinates.Number(TEXT("y")) };
        }
        const FLinearColor Hsv = Preview.LinearRGBToHSV();
        return { Hsv.R / 360.0f, Hsv.B };
    };
    const FVector2f Primary = IrisCoordinates(TEXT("primary"), TEXT("primary_palette_uv"));
    const FVector2f Secondary = IrisCoordinates(TEXT("secondary"), TEXT("secondary_palette_uv"));
    Iris.PrimaryColorU = Primary.X;
    Iris.PrimaryColorV = Primary.Y;
    Iris.SecondaryColorU = Secondary.X;
    Iris.SecondaryColorV = Secondary.Y;
    Iris.ColorBlend = Value.Number(TEXT("blend"));
    Iris.ColorBlendSoftness = Value.Number(TEXT("blend_softness"));
    Iris.ShadowDetails = Value.Number(TEXT("shadow"));
    Iris.LimbalRingSize = Value.Number(TEXT("ring_size"));
    Iris.LimbalRingSoftness = Value.Number(TEXT("ring_softness"));
    Iris.LimbalRingColor = Value.Color(TEXT("ring_color"));
    Iris.GlobalSaturation = Value.Number(TEXT("saturation"), 0, 2) * 2.0f;
    Iris.GlobalTint = Value.Color(TEXT("tint"), 2);
    Eye.Pupil.Dilation = Value.Number(TEXT("dilation"), .85, 1.2);
    Eye.Pupil.Feather = Value.Number(TEXT("feather"));
    Eye.Cornea.Size = Value.Number(TEXT("cornea_size"), .145, .185);
    Eye.Cornea.LimbusSoftness = Value.Number(TEXT("limbus_softness"), .03, .15);
    Eye.Cornea.LimbusColor = Value.Color(TEXT("limbus_color"));
    Eye.Sclera.Rotation = Value.Number(TEXT("sclera_rotation"));
    Eye.Sclera.bUseCustomTint = Value.Switch(TEXT("custom_sclera_tint"));
    Eye.Sclera.Tint = Value.Color(TEXT("sclera_tint"));
    Eye.Sclera.TransmissionSpread = Value.Number(TEXT("transmission_spread"), .03, .2);
    Eye.Sclera.TransmissionColor = Value.Color(TEXT("transmission_color"));
    Eye.Sclera.VascularityIntensity = Value.Number(TEXT("vascularity"), 0, 2);
    Eye.Sclera.VascularityCoverage = Value.Number(TEXT("vascularity_coverage"), .1, .4);
}

void ReadMakeup(FValues Value, FMetaHumanCharacterMakeupSettings& Makeup)
{
    const FValues Foundation = Value.Section(TEXT("foundation"));
    Makeup.Foundation.bApplyFoundation = Foundation.Index(TEXT("style"), 1) != 0;
    Makeup.Foundation.Color = Foundation.Color(TEXT("color"));
    Makeup.Foundation.Intensity = Foundation.Number(TEXT("amount"));
    Makeup.Foundation.Roughness = Foundation.Number(TEXT("roughness"));
    Makeup.Foundation.Concealer = Foundation.Number(TEXT("concealer"));

    const FValues Eyes = Value.Section(TEXT("eyes"));
    Makeup.Eyes.Type = static_cast<EMetaHumanCharacterEyeMakeupType>(Eyes.Index(TEXT("style"), 8));
    Makeup.Eyes.PrimaryColor = Eyes.Color(TEXT("color"));
    Makeup.Eyes.SecondaryColor = Eyes.Color(TEXT("secondary"));
    Makeup.Eyes.Opacity = Eyes.Number(TEXT("amount"));
    Makeup.Eyes.Roughness = Eyes.Number(TEXT("roughness"));
    Makeup.Eyes.Metalness = Eyes.Number(TEXT("metallic"));

    const FValues Blush = Value.Section(TEXT("blush"));
    Makeup.Blush.Type = static_cast<EMetaHumanCharacterBlushMakeupType>(Blush.Index(TEXT("style"), 4));
    Makeup.Blush.Color = Blush.Color(TEXT("color"));
    Makeup.Blush.Intensity = Blush.Number(TEXT("amount"));
    Makeup.Blush.Roughness = Blush.Number(TEXT("roughness"));

    const FValues Lips = Value.Section(TEXT("lips"));
    Makeup.Lips.Type = static_cast<EMetaHumanCharacterLipsMakeupType>(Lips.Index(TEXT("style"), 3));
    Makeup.Lips.Color = Lips.Color(TEXT("color"));
    Makeup.Lips.Opacity = Lips.Number(TEXT("amount"));
    Makeup.Lips.Roughness = Lips.Number(TEXT("roughness"));
    Makeup.Lips.Metalness = Lips.Number(TEXT("metallic"));
}

struct FSurfaceMaterial
{
    UMaterialInstance& Instance;
    FString& Error;
    TArray<FName>* Unsupported;

    void Scalar(const TCHAR* Name, float Value) const
    {
        const FMaterialParameterInfo Parameter(Name);
        float Previous = 0.f;
        if (!Unsupported || Instance.GetScalarParameterValue(FHashedMaterialParameterInfo(Parameter), Previous))
        {
            if (auto* Dynamic = Cast<UMaterialInstanceDynamic>(&Instance))
            {
                if (Previous != Value)
                    Dynamic->SetScalarParameterValueByInfo(Parameter, Value);
            }
            #if WITH_EDITOR
            else
                CastChecked<UMaterialInstanceConstant>(&Instance)->SetScalarParameterValueEditorOnly(Parameter, Value);
            #endif
        }
        else
            Unsupported->AddUnique(Parameter.Name);
    }

    void Vector(const TCHAR* Name, FLinearColor Value) const
    {
        const FMaterialParameterInfo Parameter(Name);
        FLinearColor Previous;
        if (!Unsupported || Instance.GetVectorParameterValue(FHashedMaterialParameterInfo(Parameter), Previous))
        {
            if (auto* Dynamic = Cast<UMaterialInstanceDynamic>(&Instance))
            {
                if (Previous != Value)
                    Dynamic->SetVectorParameterValueByInfo(Parameter, Value);
            }
            #if WITH_EDITOR
            else
                CastChecked<UMaterialInstanceConstant>(&Instance)->SetVectorParameterValueEditorOnly(Parameter, Value);
            #endif
        }
        else
            Unsupported->AddUnique(Parameter.Name);
    }

    void Switch(const TCHAR* Name, bool Value) const
    {
#if WITH_EDITOR
        auto* Constant = Cast<UMaterialInstanceConstant>(&Instance);
        if (!Constant)
            return;
        const FMaterialParameterInfo Parameter(Name);
        bool bPrevious = false;
        FGuid Guid;
        if (!Unsupported || Instance.GetStaticSwitchParameterValue(FHashedMaterialParameterInfo(Parameter), bPrevious, Guid))
            Constant->SetStaticSwitchParameterValueEditorOnly(Parameter, Value);
        else
            Unsupported->AddUnique(Parameter.Name);
#endif
    }

    void Texture(const TCHAR* Parameter, const TCHAR* Folder, const FString& Asset, UTexture* Override = nullptr) const
    {
        const FMaterialParameterInfo Info(Parameter);
        UTexture* Previous = nullptr;
        if (Unsupported && !Instance.GetTextureParameterValue(FHashedMaterialParameterInfo(Info), Previous))
        {
            Unsupported->AddUnique(Info.Name);
            return;
        }
        const FString Path = FString::Printf(TEXT("/MetaHumanCharacter/%s/%s.%s"), Folder, *Asset, *Asset);
        if (UTexture* Value = Override ? Override : LoadObject<UTexture>(nullptr, *Path))
        {
            if (Unsupported && Previous && (Previous->SRGB != Value->SRGB || Previous->VirtualTextureStreaming != Value->VirtualTextureStreaming))
            {
                Unsupported->AddUnique(Info.Name);
                UE_LOG(LogTemp, Warning, TEXT("Creator texture %s has incompatible sampling for %s (sRGB %d/%d, virtual %d/%d)"),
                    *Path, Parameter, Previous->SRGB ? 1 : 0, Value->SRGB ? 1 : 0,
                    Previous->VirtualTextureStreaming ? 1 : 0, Value->VirtualTextureStreaming ? 1 : 0);
            }
            else if (auto* Dynamic = Cast<UMaterialInstanceDynamic>(&Instance))
            {
                if (Previous != Value)
                    Dynamic->SetTextureParameterValueByInfo(Info, Value);
            }
            #if WITH_EDITOR
            else
                CastChecked<UMaterialInstanceConstant>(&Instance)->SetTextureParameterValueEditorOnly(Info, Value);
            #endif
        }
        else
        {
#if WITH_EDITOR
            if (Error.IsEmpty())
                Error = TEXT("Install the local MetaHuman material asset ") + Path;
#else
            if (Unsupported)
                Unsupported->AddUnique(Info.Name);
#endif
        }
    }

    void BodyDetailTexture(const TCHAR* Parameter, int32 MapId, const TCHAR* Map) const
    {
        const FString Name = FString::Printf(TEXT("T_Chr%04d_%s"), MapId, Map);
        const FMaterialParameterInfo Info(Parameter);
        UTexture* Previous = nullptr;
        const bool bPlain = Instance.GetTextureParameterValue(FHashedMaterialParameterInfo(Info), Previous) &&
            Previous && !Previous->VirtualTextureStreaming;
        const FString VirtualParameter = FString(Parameter) + TEXT(" VT");
        const bool bVirtual = !bPlain && Instance.GetTextureParameterValue(FHashedMaterialParameterInfo(*VirtualParameter), Previous) &&
            Previous && Previous->VirtualTextureStreaming;
        const FString Asset = bVirtual ? Name + TEXT("_VT") : Name;
        const TCHAR* Destination = bVirtual ? *VirtualParameter : Parameter;
        UTexture* Linear = nullptr;
        if (MapId == 35 && FCString::Strstr(Map, TEXT("_Ca")))
        {
#if WITH_EDITOR
            const FString Package = Instance.GetOutermost()->GetName();
            const FString Output = Package.StartsWith(TEXT("/Game/HumanDuck/")) && Instance.HasAnyFlags(RF_Public | RF_Standalone)
                ? FPackageName::GetLongPackagePath(Package) : FString();
            Linear = HumanDuckPrepareLinearCreatorCavity(Output, Asset, Error);
#else
            const FString Package = Instance.Parent ? Instance.Parent->GetOutermost()->GetName() : FString();
            const FString Output = FPackageName::GetLongPackagePath(Package);
            const FString LinearName = LinearCavityPrefix + Asset;
            Linear = LoadObject<UTexture2D>(nullptr, *(Output / (LinearName + TEXT(".") + LinearName)), nullptr, LOAD_NoWarn);
#endif
            if (!Linear)
            {
                if (Unsupported)
                    Unsupported->AddUnique(FName(Destination));
                return;
            }
        }
        Texture(Destination, CreatorBodySurfaceFolder, Asset, Linear);
    }

    template<typename Style>
    void MakeupMask(const TCHAR* Parameter, const TCHAR* Category, Style Variant) const
    {
        if (static_cast<int32>(Variant) == 0)
            return;
        const FString StyleName = StaticEnum<Style>()->GetAuthoredNameStringByValue(static_cast<int64>(Variant));
        Texture(Parameter, *FString::Printf(TEXT("Textures/ArtistDelights/%s"), Category),
            FString::Printf(TEXT("T_%s_%s"), Category, *StyleName));
    }
};

void ApplyMakeup(FSurfaceMaterial Material, const FMetaHumanCharacterMakeupSettings& Makeup)
{
    const auto& Foundation = Makeup.Foundation;
    Material.Switch(TEXT("Use Makeup"), Foundation.bApplyFoundation || Makeup.Eyes.Type != EMetaHumanCharacterEyeMakeupType::None ||
        Makeup.Blush.Type != EMetaHumanCharacterBlushMakeupType::None || Makeup.Lips.Type != EMetaHumanCharacterLipsMakeupType::None);
    if (Foundation.bApplyFoundation)
        Material.Texture(TEXT("Makeup FoundationConcealer Mask"), TEXT("Textures/ArtistDelights/Foundation"),
            TEXT("T_FoundationConcealer_001"));
    Material.Vector(TEXT("Makeup Foundation Color"), Foundation.Color);
    Material.Scalar(TEXT("Makeup Foundation Roughness"), Foundation.Roughness);
    Material.Scalar(TEXT("Makeup Foundation Opacity"), Foundation.bApplyFoundation ? Foundation.Intensity : 0);
    FLinearColor Concealer = Foundation.Color.LinearRGBToHSV();
    Concealer.B = FMath::Min(1.0f, Concealer.B + .17f);
    Material.Vector(TEXT("Makeup Concealer Color"), Concealer.HSVToLinearRGB());
    Material.Scalar(TEXT("Makeup Concealer Opacity"), Foundation.bApplyFoundation ? Foundation.Concealer : 0);

    const auto& Eye = Makeup.Eyes;
    const float EyeOpacity = Eye.Type == EMetaHumanCharacterEyeMakeupType::None ? 0 : Eye.Opacity;
    Material.MakeupMask(TEXT("Makeup EyeMask"), TEXT("EyeMakeup"), Eye.Type);
    Material.Vector(TEXT("Makeup Eye Primary Color"), Eye.PrimaryColor);
    Material.Vector(TEXT("Makeup Eye Secondary Color"), Eye.SecondaryColor);
    Material.Scalar(TEXT("Makeup Eye Primary Roughness"), Eye.Roughness);
    Material.Scalar(TEXT("Makeup Eye Secondary Roughness"), Eye.Roughness);
    Material.Scalar(TEXT("Makeup Eye Primary Opacity"), EyeOpacity);
    Material.Scalar(TEXT("Makeup Eye Secondary Opacity"), EyeOpacity);
    Material.Scalar(TEXT("Makeup Eye Primary Metallic"), Eye.Metalness);
    Material.Scalar(TEXT("Makeup Eye Secondary Metallic"), Eye.Metalness);

    const auto& Blush = Makeup.Blush;
    Material.MakeupMask(TEXT("Makeup Blusher Mask"), TEXT("BlushMakeup"), Blush.Type);
    Material.Vector(TEXT("Makeup Blusher Color"), Blush.Color);
    Material.Scalar(TEXT("Makeup Blusher Roughness"), Blush.Roughness);
    Material.Scalar(TEXT("Makeup Blusher Opacity"), Blush.Type == EMetaHumanCharacterBlushMakeupType::None ? 0 : Blush.Intensity);

    const auto& Lips = Makeup.Lips;
    Material.MakeupMask(TEXT("Makeup Lipstick Mask"), TEXT("LipsMakeup"), Lips.Type);
    Material.Vector(TEXT("Makeup Lipstick Color"), Lips.Color);
    Material.Scalar(TEXT("Makeup Lipstick Roughness"), Lips.Roughness);
    Material.Scalar(TEXT("Makeup Lipstick Opacity"), Lips.Type == EMetaHumanCharacterLipsMakeupType::None ? 0 : Lips.Opacity);
    Material.Scalar(TEXT("Makeup Lipstick Metallic"), Lips.Metalness);
}
}

bool FHumanDuckSurfaceAppearance::Read(const FString& Json, FHumanDuckSurfaceAppearance& Out, FString& Error)
{
    TSharedPtr<FJsonObject> Root;
    if (Json.Len() > 64 * 1024 || !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Json), Root) || !Root.IsValid())
    {
        Error = TEXT("Invalid surface settings JSON.");
        return false;
    }
    const FValues Value { *Root, Error };
    if (const FJsonObject* Section = Value.Optional(TEXT("skin")))
    {
        Out.bSkin = true;
        ReadSkin({ *Section, Error }, Out);
        Out.SkinMultiplier = Value.Color(TEXT("skin_multiplier"), 4);
        Out.bCalibratedTone = Root->HasTypedField<EJson::Object>(TEXT("skin_target")) &&
            Root->HasTypedField<EJson::Object>(TEXT("skin_source"));
        if (Out.bCalibratedTone)
        {
            const FLinearColor Target = Value.Color(TEXT("skin_target"));
            const FLinearColor Source = Value.Color(TEXT("skin_source"));
            const auto Gain = [](float Desired, float Existing)
            {
                // A zero texel channel has no detail to recover by scaling. Keep calibrated gains bounded.
                return FMath::Clamp(Desired / FMath::Max(Existing, .015f), .10f, 8.f);
            };
            Out.SkinMultiplier = FLinearColor(Gain(Target.R, Source.R), Gain(Target.G, Source.G),
                Gain(Target.B, Source.B), 1.f);
        }
    }
    if (const FJsonObject* Section = Value.Optional(TEXT("left_eye")))
    {
        Out.bLeftEye = true;
        ReadEye({ *Section, Error }, Out.Eyes.EyeLeft);
    }
    if (const FJsonObject* Section = Value.Optional(TEXT("right_eye")))
    {
        Out.bRightEye = true;
        ReadEye({ *Section, Error }, Out.Eyes.EyeRight);
    }
    if (const FJsonObject* Section = Value.Optional(TEXT("makeup")))
    {
        Out.bMakeup = true;
        ReadMakeup({ *Section, Error }, Out.Makeup);
    }
    if (!Out.bSkin && !Out.bLeftEye && !Out.bRightEye && !Out.bMakeup)
        Value.Invalid(TEXT("surface_appearance"));
    return Error.IsEmpty();
}

void FHumanDuckSurfaceAppearance::Store(UMetaHumanCharacter& Character) const
{
    if (bSkin)
    {
        Character.SkinSettings.Skin = Skin.Skin;
        if (bCalibratedTone)
        {
            // HumanDuck's saved controls increase toward light/warm; Creator UV increases toward dark/cool.
            Character.SkinSettings.Skin.U = 1.f - Skin.Skin.U;
            Character.SkinSettings.Skin.V = 1.f - Skin.Skin.V;
        }
        Character.SkinSettings.Freckles = Skin.Freckles;
        Character.SkinSettings.Accents = Skin.Accents;
    }
    if (bLeftEye)
        Character.EyesSettings.EyeLeft = Eyes.EyeLeft;
    if (bRightEye)
        Character.EyesSettings.EyeRight = Eyes.EyeRight;
    if (bMakeup)
        Character.MakeupSettings = Makeup;
}

bool FHumanDuckSurfaceAppearance::ApplySkin(UMaterialInstanceConstant& Instance, bool bFace, FString& Error, TArray<FName>* Unsupported) const
{
    return ApplySkinTo(Instance, bFace, Error, Unsupported);
}

bool FHumanDuckSurfaceAppearance::ApplyLiveSkin(UMaterialInstanceDynamic& Instance, bool bFace, FString& Error, TArray<FName>& Unsupported) const
{
    return ApplySkinTo(Instance, bFace, Error, &Unsupported);
}

bool FHumanDuckSurfaceAppearance::HasAuthoredSkinAccents() const
{
    if (bSkin)
    {
        for (const FAccentName& Region : AccentNames)
        {
            const auto& Accent = Skin.Accents.*(Region.Member);
            if (Accent.Redness != .5f || Accent.Saturation != .5f || Accent.Lightness != .5f)
                return true;
        }
    }
    return false;
}

bool FHumanDuckSurfaceAppearance::ApplySkinTo(UMaterialInstance& Instance, bool bFace, FString& Error, TArray<FName>* Unsupported) const
{
    const FSurfaceMaterial Material { Instance, Error, Unsupported };
    if (bSkin)
    {
        const auto& Props = Skin.Skin;
        // Match the same source tone on head and body so existing neckline color continuity is preserved.
        Material.Vector(TEXT("Basecolor Global Multiply"), SkinMultiplier);
        Material.Scalar(TEXT("Roughness UI Multiply"), Props.Roughness);
        // Keep the micro-normal strengths used by legacy saved characters.
        const int32 Detail = bFace ? FaceDetail : BodyDetail;
        if (Detail > 0 && (bFace || CreatorBodyTextureIndex == INDEX_NONE))
            Material.Scalar(TEXT("Micro Skin Normal Strength"), .7f + Detail * .25f);
        if (CreatorBodyTextureIndex != INDEX_NONE)
        {
            const int32 MapId = BodySurfaceIds[CreatorBodyTextureIndex];
            if (!bFace)
            {
                Material.Switch(TEXT("Use Normal Map"), true);
                Material.Switch(TEXT("Use Cavity"), true);
            }
            Material.BodyDetailTexture(bFace ? TEXT("Normal_CHEST") : TEXT("Normal"), MapId,
                bFace ? TEXT("Chest_N") : TEXT("Body_N"));
            Material.BodyDetailTexture(bFace ? TEXT("Cavity_Chest") : TEXT("Cavity"), MapId,
                bFace ? TEXT("Chest_Ca") : TEXT("Body_Ca"));
        }

        if (bFace)
        {
            Material.Switch(TEXT("Use Skin Accents"), true);
            for (const FAccentName& Region : AccentNames)
            {
                const auto& Accent = Skin.Accents.*(Region.Member);
                const FString Prefix = FString(TEXT("SA_")) + Region.Parameter;
                Material.Scalar(*(Prefix + TEXT("Redness")), Accent.Redness);
                Material.Scalar(*(Prefix + TEXT("Saturation")), Accent.Saturation);
                Material.Scalar(*(Prefix + TEXT("Lightness")), Accent.Lightness);
            }
            const auto& Freckles = Skin.Freckles;
            const int32 FreckleStyle = static_cast<int32>(Freckles.Mask);
            Material.Switch(TEXT("Use Freckles"), FreckleStyle > 0);
            Material.Scalar(TEXT("Freckles"), FreckleStyle > 0 ? 1 : 0);
            if (FreckleStyle > 0)
                Material.Texture(TEXT("FrecklesMask"), TEXT("Textures/ArtistDelights/Freckles"),
                    FString::Printf(TEXT("T_Freckles_%03d"), FreckleStyle));
            Material.Scalar(TEXT("FrecklesDensity"), Freckles.Density);
            Material.Scalar(TEXT("FrecklesStrength"), Freckles.Strength);
            Material.Scalar(TEXT("FrecklesSaturation"), Freckles.Saturation);
            Material.Scalar(TEXT("FrecklesToneShift"), Freckles.ToneShift);
        }
        else
        {
            Material.Scalar(TEXT("Palm Lightness"), Props.PalmLightness);
            Material.Scalar(TEXT("Palm Tint"), Props.PalmTint);
            Material.Scalar(TEXT("Palm Cavity Darkness"), Props.PalmCavityDarkness);
            Material.Vector(TEXT("Fingernail Tint Color"), Props.FingernailTintColor);
            Material.Scalar(TEXT("Fingernail Tint Intensity"), Props.FingernailTintIntensity);
            Material.Scalar(TEXT("Fingernail Roughness"), Props.FingernailRoughness);
            Material.Scalar(TEXT("Fingernail Metallic"), Props.FingernailMetallic);
            Material.Vector(TEXT("Toenail Tint Color"), Props.ToenailTintColor);
            Material.Scalar(TEXT("Toenail Tint Intensity"), Props.ToenailTintIntensity);
            Material.Scalar(TEXT("Toenail Roughness"), Props.ToenailRoughness);
            Material.Scalar(TEXT("Toenail Metallic"), Props.ToenailMetallic);
        }
    }
    if (bFace && bMakeup)
        ApplyMakeup(Material, Makeup);
    return Error.IsEmpty();
}

bool FHumanDuckSurfaceAppearance::ApplyEye(UMaterialInstanceConstant& Instance, bool bLeft, FString& Error, TArray<FName>* Unsupported) const
{
    if (bLeft ? bLeftEye : bRightEye)
        return ApplyEyeTo(Instance, bLeft, Error, Unsupported);
    FSurfaceMaterial{ Instance, Error, Unsupported }.Vector(TEXT("Sclera Color Multiply"), AutomaticScleraTint());
    return Error.IsEmpty();
}

bool FHumanDuckSurfaceAppearance::ApplyLiveEye(UMaterialInstanceDynamic& Instance, bool bLeft, FString& Error, TArray<FName>& Unsupported) const
{
    return ApplyEyeTo(Instance, bLeft, Error, &Unsupported);
}

bool FHumanDuckSurfaceAppearance::HasAutomaticScleraTint() const
{
    return bSkin && (bCalibratedTone || Skin.Skin.U != .5f || Skin.Skin.V != .5f);
}

FLinearColor FHumanDuckSurfaceAppearance::AutomaticScleraTint() const
{
    const float U = bCalibratedTone ? 1.f - Skin.Skin.U : Skin.Skin.U;
    return FMath::Lerp(FLinearColor::White, FLinearColor{ .77f, .71f, .68f }, U);
}

void FHumanDuckSurfaceAppearance::ApplyLiveSclera(UMaterialInstanceDynamic& Instance, FString& Error,
    TArray<FName>& Unsupported) const
{
    FSurfaceMaterial{ Instance, Error, &Unsupported }.Vector(TEXT("Sclera Color Multiply"), AutomaticScleraTint());
}

bool FHumanDuckSurfaceAppearance::ApplyEyeTo(UMaterialInstance& Instance, bool bLeft, FString& Error, TArray<FName>* Unsupported) const
{
    const FSurfaceMaterial Material { Instance, Error, Unsupported };
    const auto& Eye = bLeft ? Eyes.EyeLeft : Eyes.EyeRight;
    const auto& Iris = Eye.Iris;
    const TCHAR Pattern = TEXT('A') + static_cast<int32>(Iris.IrisPattern);
    Material.Texture(TEXT("Iris Pattern Masks"), TEXT("Lookdev_UHM/Eye/Textures/Iris"),
        FString::Printf(TEXT("T_Iris_%c_M"), Pattern));
    Material.Texture(TEXT("Iris Normal"), TEXT("Lookdev_UHM/Eye/Textures/Iris"),
        FString::Printf(TEXT("T_%s_%c_N"), Pattern == TEXT('A') ? TEXT("Iris") : TEXT("iris"), Pattern));
    Material.Scalar(TEXT("Iris Rotation"), Iris.IrisRotation);
    Material.Scalar(TEXT("Iris Primary Color Hue"), Iris.PrimaryColorU);
    Material.Scalar(TEXT("Iris Primary Color Value"), Iris.PrimaryColorV);
    Material.Scalar(TEXT("Iris Secondary Color Hue"), Iris.SecondaryColorU);
    Material.Scalar(TEXT("Iris Secondary Color Value"), Iris.SecondaryColorV);
    Material.Scalar(TEXT("Iris Color Blend Coverage"), Iris.ColorBlend);
    Material.Scalar(TEXT("Iris Color Blend Coverage Softness"), Iris.ColorBlendSoftness);
    Material.Scalar(TEXT("Iris Color Blend Switch"), static_cast<float>(Iris.BlendMethod));
    Material.Scalar(TEXT("Iris Shadow Details Amount"), Iris.ShadowDetails);
    Material.Scalar(TEXT("Limbal Ring Size"), Iris.LimbalRingSize);
    Material.Scalar(TEXT("Limbal Ring Softness"), Iris.LimbalRingSoftness);
    Material.Vector(TEXT("Limbal Ring Color (Mult)"), Iris.LimbalRingColor);
    Material.Scalar(TEXT("Iris Global Saturation"), Iris.GlobalSaturation);
    Material.Vector(TEXT("Iris Color Multiply"), Iris.GlobalTint);
    Material.Scalar(TEXT("Pupil Dilation"), Eye.Pupil.Dilation);
    Material.Scalar(TEXT("Pupil Feather Strength"), Eye.Pupil.Feather);
    Material.Scalar(TEXT("Cornea Size"), Eye.Cornea.Size);
    Material.Scalar(TEXT("Corneal Limbus Softness"), Eye.Cornea.LimbusSoftness);
    Material.Vector(TEXT("Corneal Limbus Color (Mult)"), Eye.Cornea.LimbusColor);
    Material.Scalar(TEXT("Sclera Rotation"), Eye.Sclera.Rotation);
    const FLinearColor ScleraTint = Eye.Sclera.bUseCustomTint ? Eye.Sclera.Tint : AutomaticScleraTint();
    Material.Vector(TEXT("Sclera Color Multiply"), ScleraTint);
    Material.Scalar(TEXT("Sclera Transmission Spread"), Eye.Sclera.TransmissionSpread);
    Material.Vector(TEXT("Sclera Transmission Color (Mult)"), Eye.Sclera.TransmissionColor);
    Material.Scalar(TEXT("Sclera Irritation Veins Opacity"), Eye.Sclera.VascularityIntensity);
    Material.Scalar(TEXT("Sclera Irritation Area Size"), Eye.Sclera.VascularityCoverage);
    return Error.IsEmpty();
}
