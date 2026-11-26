#include "HumanDuckMaterialTextures.h"
#include "HumanDuckCavityEncoding.h"

#include "Algo/AnyOf.h"
#include "HAL/FileManager.h"
#include "IImageWrapper.h"
#include "IImageWrapperModule.h"
#include "ImageCore.h"
#include "Materials/MaterialInstanceConstant.h"
#include "Misc/FileHelper.h"
#include "Modules/ModuleManager.h"
#include "UObject/Package.h"

namespace
{
using namespace HumanDuckTextureContract;
constexpr FSlot Slots[] =
{
    { TEXT("face_base_color"), TEXT("T_HD_Face_BaseColor"), TEXT("Basecolor"), ELocalMap::BaseColor, true },
    { TEXT("face_normal"), TEXT("T_HD_Face_Normal"), TEXT("Normal"), ELocalMap::Normal, true },
    { TEXT("face_roughness"), TEXT("T_HD_Face_Roughness"), TEXT("Roughness"), ELocalMap::Roughness, true },
    { TEXT("body_base_color"), TEXT("T_HD_Body_BaseColor"), TEXT("Basecolor"), ELocalMap::BaseColor, false },
    { TEXT("body_normal"), TEXT("T_HD_Body_Normal"), TEXT("Normal"), ELocalMap::Normal, false },
    { TEXT("body_roughness"), TEXT("T_HD_Body_Roughness"), TEXT("Roughness"), ELocalMap::Roughness, false },
    { TEXT("face_delta_color_1"), TEXT("T_HD_Face_DeltaColor1"), TEXT("Basecolor Animated Delta cm1"), ELocalMap::DeltaColor, true },
    { TEXT("face_delta_color_2"), TEXT("T_HD_Face_DeltaColor2"), TEXT("Basecolor Animated Delta cm2"), ELocalMap::DeltaColor, true },
    { TEXT("face_delta_color_3"), TEXT("T_HD_Face_DeltaColor3"), TEXT("Basecolor Animated Delta cm3"), ELocalMap::DeltaColor, true },
    { TEXT("face_delta_normal_1"), TEXT("T_HD_Face_DeltaNormal1"), TEXT("Normal Animated Delta wm1"), ELocalMap::DeltaNormal, true },
    { TEXT("face_delta_normal_2"), TEXT("T_HD_Face_DeltaNormal2"), TEXT("Normal Animated Delta wm2"), ELocalMap::DeltaNormal, true },
    { TEXT("face_delta_normal_3"), TEXT("T_HD_Face_DeltaNormal3"), TEXT("Normal Animated Delta wm3"), ELocalMap::DeltaNormal, true },
    { TEXT("face_cavity"), TEXT("T_HD_Face_Cavity"), TEXT("Cavity"), ELocalMap::Cavity, true },
    { TEXT("body_cavity"), TEXT("T_HD_Body_Cavity"), TEXT("Cavity"), ELocalMap::Cavity, false },
};
static_assert(UE_ARRAY_COUNT(Slots) == FHumanDuckMaterialTextures::SlotCount);

bool ReadImage(const FString& Path, IImageWrapperModule& Images, int64& TotalDecoded, FImage& Image)
{
    constexpr int64 EncodedLimit = 64 * 1024 * 1024;
    const int64 Size = IFileManager::Get().FileSize(*Path);
    TArray<uint8> Bytes;
    if (Size < 16 || Size > EncodedLimit || !FFileHelper::LoadFileToArray(Bytes, *Path) || Bytes.Num() != Size)
        return false;
    return DecodeImage(Bytes, Images, TotalDecoded, Image);
}
}

TConstArrayView<HumanDuckTextureContract::FSlot> HumanDuckTextureContract::GetSlots()
{
    return MakeArrayView(Slots);
}

bool HumanDuckTextureContract::DecodeImage(TConstArrayView<uint8> Bytes, IImageWrapperModule& Images,
    int64& TotalDecoded, FImage& Image)
{
    const EImageFormat Format = Images.DetectImageFormat(Bytes.GetData(), Bytes.Num());
    if (Format != EImageFormat::PNG && Format != EImageFormat::JPEG)
        return false;
    TSharedPtr<IImageWrapper> Decoder = Images.CreateImageWrapper(Format);
    if (!Decoder || !Decoder->SetCompressed(Bytes.GetData(), Bytes.Num()) ||
        Decoder->GetWidth() < 1 || Decoder->GetWidth() > 8192 || Decoder->GetHeight() < 1 || Decoder->GetHeight() > 8192)
        return false;
    TotalDecoded += 4LL * Decoder->GetWidth() * Decoder->GetHeight();
    Decoder.Reset();
    return TotalDecoded <= 384LL * 1024 * 1024 && Images.DecompressImage(Bytes.GetData(), Bytes.Num(), Image);
}

void HumanDuckTextureContract::InitializeTexture(UTexture2D& Texture, FImage& Image, const FSlot& Slot, bool bSRGB,
    bool bCavityVisibility)
{
    // Animated maps are pre-encoded linear deltas. The normal deltas are not standalone normal maps.
    Image.GammaSpace = Slot.Kind == ELocalMap::BaseColor ? EGammaSpace::sRGB : EGammaSpace::Linear;
    Image.ChangeFormat(Slot.Kind == ELocalMap::DeltaColor ? ERawImageFormat::RGBA16F : ERawImageFormat::BGRA8,
        bSRGB ? EGammaSpace::sRGB : EGammaSpace::Linear);
    if (Slot.Kind == ELocalMap::Cavity && bCavityVisibility)
        for (FColor& Pixel : Image.AsBGRA8())
            Pixel = HumanDuckPackCavityVisibility(Pixel.R);
    Texture.Source.Init(Image);
    Texture.SRGB = bSRGB;
    Texture.CompressionSettings = Slot.Kind == ELocalMap::Normal ? TC_Normalmap :
        (Slot.Kind == ELocalMap::Roughness || Slot.Kind == ELocalMap::Cavity) ? TC_Masks :
        Slot.Kind == ELocalMap::DeltaColor ? TC_HDR_Compressed : TC_Default;
    Texture.LODGroup = Slot.Kind == ELocalMap::Normal || Slot.Kind == ELocalMap::DeltaNormal
        ? TEXTUREGROUP_CharacterNormalMap : TEXTUREGROUP_Character;
}

bool FHumanDuckMaterialTextures::Load(const FString& Folder, const TMap<FString, FString>& Files, FString& Error)
{
    if (Files.IsEmpty())
        return true;
    for (const auto& File : Files)
    {
        if (!Algo::AnyOf(Slots, [&File](const FSlot& Slot) {
            return File.Key == Slot.Key || (Slot.Kind == ELocalMap::Cavity && File.Key == FString(Slot.Key) + TEXT("_visibility"));
        }))
        {
            Error = TEXT("Unknown local MetaHuman material texture slot.");
            return false;
        }
    }
    int64 TotalDecoded = 0;
    IImageWrapperModule& Images = FModuleManager::LoadModuleChecked<IImageWrapperModule>(TEXT("ImageWrapper"));
    for (int32 Index = 0; Index < SlotCount; ++Index)
    {
        const FSlot& Slot = Slots[Index];
        const FString* Path = Files.Find(Slot.Key);
        const FString* Visibility = Slot.Kind == ELocalMap::Cavity ? Files.Find(FString(Slot.Key) + TEXT("_visibility")) : nullptr;
        if (Path && Visibility)
        {
            Error = TEXT("The local cavity slot contains two encodings.");
            return false;
        }
        if (Visibility)
            Path = Visibility;
        if (!Path)
            continue;
        FImage Image;
        if (!ReadImage(*Path, Images, TotalDecoded, Image))
        {
            Error = FString::Printf(TEXT("Could not decode a bounded local PNG or JPEG for %s."), Slot.Key);
            return false;
        }
        UTexture* Default = nullptr;
        const UMaterialInterface* Parent = LoadObject<UMaterialInterface>(nullptr, Slot.bFace ?
            TEXT("/MetaHumanCharacter/Materials/MI_Skin_Head_UI_LOD0.MI_Skin_Head_UI_LOD0") :
            TEXT("/MetaHumanCharacter/Materials/MI_Skin_Body_MHC.MI_Skin_Body_MHC"));
        const FMaterialParameterInfo Parameter(Slot.Parameter);
        if (!Parent || !Parent->GetTextureParameterValue(FHashedMaterialParameterInfo(Parameter), Default) || !Default)
        {
            Error = FString::Printf(TEXT("The installed MetaHuman skin has no %s texture parameter."), Slot.Parameter);
            return false;
        }
        if (Slot.IsAnimated() && (Default->SRGB || Default->VirtualTextureStreaming))
        {
            Error = FString::Printf(TEXT("The installed animated texture parameter %s does not use a linear non-virtual sampler."), Slot.Parameter);
            return false;
        }
        if (Slot.Kind == ELocalMap::Cavity && (Default->SRGB || Default->VirtualTextureStreaming))
        {
            Error = TEXT("The installed MetaHuman Cavity parameter does not use a linear non-virtual sampler.");
            return false;
        }
        UPackage* Package = CreatePackage(*(Folder / Slot.Asset));
        UTexture2D* Texture = NewObject<UTexture2D>(Package, FName(Slot.Asset), RF_Public | RF_Standalone);
        Assets[Index].Reset(Texture);
        InitializeTexture(*Texture, Image, Slot, Default->SRGB, Visibility != nullptr);
        Texture->PostEditChange();
    }
    return true;
}

bool FHumanDuckMaterialTextures::HasRegion(bool bFace) const
{
    for (int32 Index = 0; Index < SlotCount; ++Index)
        if (Slots[Index].bFace == bFace && Assets[Index].IsValid())
            return true;
    return false;
}

bool FHumanDuckMaterialTextures::HasAnimatedFace() const
{
    for (int32 Index = 0; Index < SlotCount; ++Index)
        if (Slots[Index].IsAnimated() && Assets[Index].IsValid())
            return true;
    return false;
}

bool FHumanDuckMaterialTextures::Apply(UMaterialInstanceConstant& Material, bool bFace, FString& Error, bool bAnimatedLOD,
    TArray<FName>* Unsupported, bool bAllowAnimated, bool bUseCreatorBodyDetail) const
{
    const auto HasSwitch = [&](const TCHAR* Name)
    {
        const FMaterialParameterInfo Switch(Name);
        bool bStockValue = false;
        FGuid Guid;
        return Material.GetStaticSwitchParameterValue(FHashedMaterialParameterInfo(Switch), bStockValue, Guid);
    };
    const auto SetSwitch = [&](const TCHAR* Name, bool bValue)
    {
        if (!HasSwitch(Name))
        {
            Error = FString::Printf(TEXT("The installed MetaHuman material %s has no %s switch."), *Material.GetName(), Name);
            return false;
        }
        Material.SetStaticSwitchParameterValueEditorOnly(FMaterialParameterInfo(Name), bValue);
        return true;
    };
    const bool bAcceptAnimated = bAllowAnimated && (!Unsupported ||
        (HasSwitch(TEXT("Use Animated Maps")) && HasSwitch(TEXT("Use Delta Maps")) && HasSwitch(TEXT("Use Delta Calculation"))));
    bool bAppliedAnimated = false;
    for (int32 Index = 0; Index < SlotCount; ++Index)
    {
        const FSlot& Slot = Slots[Index];
        if (Slot.bFace != bFace || !Assets[Index].IsValid())
            continue;
        if (!bFace && bUseCreatorBodyDetail && (Slot.Kind == ELocalMap::Normal || Slot.Kind == ELocalMap::Cavity))
            continue;
        const FMaterialParameterInfo Parameter(Slot.Parameter);
        UTexture* Stock = nullptr;
        const TCHAR* Switch = Slot.Kind == ELocalMap::Normal ? TEXT("Use Normal Map") :
            Slot.Kind == ELocalMap::Roughness ? TEXT("Use Roughness Map as Base") :
            Slot.Kind == ELocalMap::Cavity && HasSwitch(TEXT("Use Cavity")) ? TEXT("Use Cavity") : nullptr;
        if (!Material.GetTextureParameterValue(FHashedMaterialParameterInfo(Parameter), Stock) || !Stock ||
            Stock->SRGB != Assets[Index]->SRGB || (Slot.IsAnimated() && Stock->VirtualTextureStreaming) ||
            (Unsupported && (Stock->VirtualTextureStreaming ||
                (Stock->CompressionSettings == TC_Normalmap) != (Assets[Index]->CompressionSettings == TC_Normalmap) ||
                (Switch && !HasSwitch(Switch)) || (Slot.IsAnimated() && !bAcceptAnimated))))
        {
            if (Unsupported)
            {
                Unsupported->AddUnique(Parameter.Name);
                continue;
            }
            Error = FString::Printf(TEXT("The installed MetaHuman material %s has an incompatible %s sampler."),
                *Material.GetName(), Slot.Parameter);
            return false;
        }
        Material.SetTextureParameterValueEditorOnly(Parameter, Assets[Index].Get());
        bAppliedAnimated |= Slot.IsAnimated();
        if (Switch && !SetSwitch(Switch, true))
            return false;
        if (Slot.Kind == ELocalMap::BaseColor)
        {
            const FMaterialParameterInfo Override(TEXT("Use Texture Override"));
            float Previous = 0.f;
            if (!Unsupported || Material.GetScalarParameterValue(FHashedMaterialParameterInfo(Override), Previous))
                Material.SetScalarParameterValueEditorOnly(Override, 1.0f);
        }
    }
    return !bAppliedAnimated ||
        (SetSwitch(TEXT("Use Animated Maps"), bAnimatedLOD) && SetSwitch(TEXT("Use Delta Maps"), true) &&
         SetSwitch(TEXT("Use Delta Calculation"), false));
}
