#include "HumanDuckLumenTextures.h"

#include "Dom/JsonObject.h"
#include "HAL/FileManager.h"
#include "IImageWrapperModule.h"
#include "ImageCore.h"
#include "Materials/MaterialInstanceConstant.h"
#include "Materials/MaterialInstanceDynamic.h"
#include "Misc/FileHelper.h"
#include "Misc/Paths.h"
#include "Modules/ModuleManager.h"
#include "Serialization/JsonSerializer.h"
#include "String/BytesToHex.h"
#include "TextureCompiler.h"
#include "Windows/WindowsHWrapper.h"
#include "Windows/AllowWindowsPlatformTypes.h"
#include <bcrypt.h>
#include "Windows/HideWindowsPlatformTypes.h"

namespace HumanDuckLiveTextures
{
using namespace HumanDuckTextureContract;

constexpr int64 EncodedLimit = 64 * 1024 * 1024;
constexpr int64 DecodedLimit = 384LL * 1024 * 1024;
constexpr int32 ManifestLimit = 16 * 1024;
constexpr TCHAR StockSkin[] =
    TEXT("/MetaHumanCharacter/Lookdev_UHM/Skin/Materials/MI_skin_unified_MH_preset.MI_skin_unified_MH_preset");
constexpr TCHAR ColorOverride[] = TEXT("Use Texture Override");
constexpr const TCHAR* SwitchNames[] =
{
    TEXT("Use Normal Map"), TEXT("Use Roughness Map as Base"), TEXT("Use Cavity"),
    TEXT("Use Animated Maps"), TEXT("Use Delta Maps"), TEXT("Use Delta Calculation")
};
enum ESwitch { Normal, Roughness, Cavity, Animated, DeltaMaps, DeltaCalculation };

const FJsonObject* ObjectField(const FJsonObject& Object, const TCHAR* Key)
{
    const TSharedPtr<FJsonObject>* Child = nullptr;
    return Object.TryGetObjectField(Key, Child) && Child && Child->IsValid() ? Child->Get() : nullptr;
}

bool ImageDimension(const FJsonObject& Object, const TCHAR* Key, int32& Dimension)
{
    double Value = 0;
    if (!Object.TryGetNumberField(Key, Value) || !FMath::IsFinite(Value) || Value < 1 || Value > 8192 ||
        Value != FMath::TruncToDouble(Value))
        return false;
    Dimension = static_cast<int32>(Value);
    return true;
}

bool ReadTextureBytes(const FString& Path, const FString& Expected, TArray<uint8>& Bytes)
{
    const int64 Size = IFileManager::Get().FileSize(*Path);
    if (Size < 16 || Size > EncodedLimit || !FFileHelper::LoadFileToArray(Bytes, *Path) || Bytes.Num() != Size)
        return false;
    BCRYPT_ALG_HANDLE Algorithm = nullptr;
    if (BCryptOpenAlgorithmProvider(&Algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0)
        return false;
    uint8 Digest[32];
    const NTSTATUS Result = BCryptHash(Algorithm, nullptr, 0, Bytes.GetData(), Bytes.Num(), Digest, UE_ARRAY_COUNT(Digest));
    BCryptCloseAlgorithmProvider(Algorithm, 0);
    return Result >= 0 && BytesToHex(Digest, UE_ARRAY_COUNT(Digest)).Equals(Expected, ESearchCase::IgnoreCase);
}

UMaterialInterface* CreatorSkin(bool bFace)
{
    return LoadObject<UMaterialInterface>(nullptr, bFace ?
        TEXT("/MetaHumanCharacter/Materials/MI_Skin_Head_UI_LOD0.MI_Skin_Head_UI_LOD0") :
        TEXT("/MetaHumanCharacter/Materials/MI_Skin_Body_MHC.MI_Skin_Body_MHC"));
}

UMaterialInterface& StockSource(UMaterialInterface& Base, bool bFace)
{
    auto* Instance = Cast<UMaterialInstanceConstant>(&Base);
    const TCHAR* GeneratedName = bFace ? TEXT("MI_HumanDuck_FaceLOD0") : TEXT("MI_HumanDuck_Body");
    return Instance && Instance->Parent && Base.GetName() == GeneratedName ? *Instance->Parent.Get() : Base;
}

bool IsGenericSkin(UMaterialInterface& Base)
{
    if (Base.GetPathName() == StockSkin)
        return true;
    auto* Instance = Cast<UMaterialInstanceConstant>(&Base);
    return Instance && Instance->Parent && Base.GetName() == TEXT("MI_HumanDuck_SkinWithoutTopUnderwear") &&
        Instance->Parent->GetPathName() == StockSkin;
}

UTexture* GetTexture(UMaterialInterface& Material, const TCHAR* Name)
{
    UTexture* Texture = nullptr;
    Material.GetTextureParameterValue(FHashedMaterialParameterInfo(FMaterialParameterInfo(Name)), Texture);
    return Texture;
}

TOptional<bool> ReadSwitch(UMaterialInterface& Material, ESwitch Index)
{
    bool bEnabled = false;
    FGuid Guid;
    return Material.GetStaticSwitchParameterValue(FHashedMaterialParameterInfo(FMaterialParameterInfo(SwitchNames[Index])),
        bEnabled, Guid) ? TOptional<bool>(bEnabled) : TOptional<bool>();
}

TOptional<float> ReadScalar(UMaterialInterface& Material, const TCHAR* Name)
{
    float Value = 0;
    return Material.GetScalarParameterValue(FHashedMaterialParameterInfo(FMaterialParameterInfo(Name)), Value)
        ? TOptional<float>(Value) : TOptional<float>();
}
}

bool FHumanDuckLumenTextures::Load(const FString& Manifest, int64 Revision, FString& Error)
{
    using namespace HumanDuckLiveTextures;
    FString Json;
    TSharedPtr<FJsonObject> Root;
    const int64 Size = IFileManager::Get().FileSize(*Manifest);
    double Version = 0;
    double ManifestRevision = 0;
    if (Size < 2 || Size > ManifestLimit || !FFileHelper::LoadFileToString(Json, *Manifest) ||
        !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Json), Root) || !Root ||
        !Root->TryGetNumberField(TEXT("schema_version"), Version) || Version != 1 ||
        !Root->TryGetNumberField(TEXT("revision"), ManifestRevision) || ManifestRevision != static_cast<double>(Revision))
    {
        Error = TEXT("Invalid live texture revision.");
        return false;
    }
    const auto* SlotObject = ObjectField(*Root, TEXT("slots"));
    const auto Slots = GetSlots();
    if (!SlotObject || SlotObject->Values.Num() != Slots.Num())
    {
        Error = TEXT("Live texture settings must include the complete set of skin and expression slots.");
        return false;
    }

    FEntry Next[FHumanDuckMaterialTextures::SlotCount];
    TArray<UTexture*, TInlineAllocator<FHumanDuckMaterialTextures::SlotCount>> Compiling;
    int64 TotalDecoded = 0;
    IImageWrapperModule& Images = FModuleManager::LoadModuleChecked<IImageWrapperModule>(TEXT("ImageWrapper"));
    const FString Directory = FPaths::GetPath(Manifest);
    for (int32 Index = 0; Index < Slots.Num(); ++Index)
    {
        const auto& Slot = Slots[Index];
        const auto* Entry = ObjectField(*SlotObject, Slot.Key);
        FString Mode;
        if (!Entry || !Entry->TryGetStringField(TEXT("mode"), Mode))
        {
            Error = FString::Printf(TEXT("Missing live texture slot %s."), Slot.Key);
            return false;
        }
        if (Mode == TEXT("assembled") || Mode == TEXT("stock"))
        {
            Next[Index].Mode = Mode == TEXT("assembled") ? EMode::Assembled : EMode::Stock;
            continue;
        }

        auto& ImageEntry = Next[Index];
        FString File;
        double CavityEncoding = 0;
        const bool bHasEncoding = Entry->HasField(TEXT("cavity_encoding"));
        if (Mode != TEXT("image") || !Entry->TryGetStringField(TEXT("file"), File) ||
            (File != FString(Slot.Key) + TEXT(".png") && File != FString(Slot.Key) + TEXT(".jpg")) ||
            !Entry->TryGetStringField(TEXT("sha256"), ImageEntry.Hash) || ImageEntry.Hash.Len() != 64 ||
            !ImageDimension(*Entry, TEXT("width"), ImageEntry.Width) || !ImageDimension(*Entry, TEXT("height"), ImageEntry.Height) ||
            (bHasEncoding && (Slot.Kind != ELocalMap::Cavity ||
                !Entry->TryGetNumberField(TEXT("cavity_encoding"), CavityEncoding) || (CavityEncoding != 0 && CavityEncoding != 1))))
        {
            Error = FString::Printf(TEXT("Invalid live image metadata for %s."), Slot.Key);
            return false;
        }
        TotalDecoded += 4LL * ImageEntry.Width * ImageEntry.Height;
        if (TotalDecoded > DecodedLimit)
        {
            Error = TEXT("Live textures exceed the decoded image budget.");
            return false;
        }

        ImageEntry.Mode = EMode::Image;
        ImageEntry.bCavityVisibility = Slot.Kind == ELocalMap::Cavity && CavityEncoding == 0;
        const auto& Previous = Entries[Index];
        if (Previous.Texture.IsValid() && Previous.Hash.Equals(ImageEntry.Hash, ESearchCase::IgnoreCase) &&
            Previous.Width == ImageEntry.Width && Previous.Height == ImageEntry.Height &&
            Previous.bCavityVisibility == ImageEntry.bCavityVisibility)
        {
            ImageEntry.Texture.Reset(Previous.Texture.Get());
            continue;
        }
        TArray<uint8> Bytes;
        FImage Image;
        int64 Decoded = 0;
        UMaterialInterface* Skin = CreatorSkin(Slot.bFace);
        UTexture* Stock = Skin ? GetTexture(*Skin, Slot.Parameter) : nullptr;
        if (!Stock || Stock->VirtualTextureStreaming || !ReadTextureBytes(Directory / File, ImageEntry.Hash, Bytes) ||
            !DecodeImage(Bytes, Images, Decoded, Image) || Image.SizeX != ImageEntry.Width || Image.SizeY != ImageEntry.Height)
        {
            Error = FString::Printf(TEXT("Could not load a compatible local PNG or JPEG for %s."), Slot.Key);
            return false;
        }
        const FName ObjectName(*FString::Printf(TEXT("Live_%s_%lld"), Slot.Asset, Revision));
        UTexture2D* Texture = NewObject<UTexture2D>(GetTransientPackage(),
            MakeUniqueObjectName(GetTransientPackage(), UTexture2D::StaticClass(), ObjectName), RF_Transient);
        ImageEntry.Texture.Reset(Texture);
        InitializeTexture(*Texture, Image, Slot, Stock->SRGB, ImageEntry.bCavityVisibility);
        Texture->NeverStream = true;
        Texture->PostEditChange();
        Compiling.Add(Texture);
    }
    if (!Compiling.IsEmpty())
        FTextureCompilingManager::Get().FinishCompilation(Compiling);
    for (int32 Index = 0; Index < Slots.Num(); ++Index)
        Entries[Index] = MoveTemp(Next[Index]);
    return true;
}

bool FHumanDuckLumenTextures::Describe(UMaterialInterface& Base, bool bFace,
    FHumanDuckLumenTextureBinding& Out, FString& Error) const
{
    using namespace HumanDuckLiveTextures;
    Out.Parent = &Base;
    const auto Slots = GetSlots();
    bool bChanged = false;
    bool bHasImages = false;
    for (int32 Index = 0; Index < Slots.Num(); ++Index)
    {
        if (Slots[Index].bFace != bFace)
            continue;
        bChanged |= Entries[Index].Mode != EMode::Assembled;
        bHasImages |= Entries[Index].Mode == EMode::Image;
    }
    if (!bChanged)
        return true;
    Out.Variant = FHumanDuckLumenTextureBinding::ActiveVariant;

    UMaterialInterface& Stock = StockSource(Base, bFace);
    if (bHasImages && IsGenericSkin(Base))
    {
        Out.Parent = CreatorSkin(bFace);
        if (!Out.Parent)
        {
            Error = TEXT("The local Creator skin material is missing.");
            return false;
        }
        Out.Variant |= 1 << 20;
        for (const TCHAR* Name : { TEXT("Show Top Underwear"), bFace ? TEXT("Micro MaskC Strength") : TEXT("Micro MaskB Strength") })
            if (auto Value = ReadScalar(Base, Name); Value.IsSet())
                Out.InheritedScalars.Emplace(FName(Name), Value.GetValue());
    }

    auto QueueSwitch = [&](ESwitch Which, TOptional<bool> Desired, bool bRequired = false)
    {
        const auto Current = ReadSwitch(*Out.Parent, Which);
        if (!Current.IsSet() && bRequired)
        {
            Error = FString::Printf(TEXT("The current skin material has no %s switch."), SwitchNames[Which]);
            return false;
        }
        if (Desired.IsSet() && Current.IsSet() && Current.GetValue() != Desired.GetValue())
        {
            Out.Switches.Emplace(FName(SwitchNames[Which]), Desired.GetValue());
            Out.Variant |= (Desired.GetValue() ? 2 : 1) << (8 + 2 * Which);
        }
        return true;
    };

    bool bChangedAnimated = false;
    bool bAnimatedOverride = false;
    for (int32 Index = 0; Index < Slots.Num(); ++Index)
    {
        const auto& Slot = Slots[Index];
        if (Slot.bFace != bFace)
            continue;
        const auto& Entry = Entries[Index];
        const bool bImage = Entry.Mode == EMode::Image;
        const bool bStock = Entry.Mode == EMode::Stock;
        UMaterialInterface& Source = bStock ? Stock : Base;
        UTexture* Target = GetTexture(*Out.Parent, Slot.Parameter);
        UTexture* Chosen = bImage ? Entry.Texture.Get() : GetTexture(Source, Slot.Parameter);
        if (bImage && (!Target || !Chosen || Target->VirtualTextureStreaming || Target->SRGB != Chosen->SRGB ||
            (Target->CompressionSettings == TC_Normalmap) != (Chosen->CompressionSettings == TC_Normalmap)))
        {
            Error = FString::Printf(TEXT("The current skin material has an incompatible %s sampler."), Slot.Parameter);
            return false;
        }
        if (Target && Chosen && Target->SRGB == Chosen->SRGB &&
            Target->VirtualTextureStreaming == Chosen->VirtualTextureStreaming)
            Out.Textures.Emplace(FName(Slot.Parameter), Chosen);

        if (Slot.Kind == ELocalMap::BaseColor)
        {
            const auto Current = ReadScalar(*Out.Parent, ColorOverride);
            if (bImage && !Current.IsSet())
            {
                Error = TEXT("The current skin material has no Use Texture Override parameter.");
                return false;
            }
            Out.UseBaseColorOverride = bImage ? TOptional<float>(1.f) : ReadScalar(Source, ColorOverride);
        }
        else if (Slot.Kind == ELocalMap::Normal || Slot.Kind == ELocalMap::Roughness || Slot.Kind == ELocalMap::Cavity)
        {
            const ESwitch Which = Slot.Kind == ELocalMap::Normal ? Normal : Slot.Kind == ELocalMap::Roughness ? Roughness : Cavity;
            if (!QueueSwitch(Which, bImage ? TOptional<bool>(true) : ReadSwitch(Source, Which), bImage && Which != Cavity))
                return false;
        }
        else if (Slot.IsAnimated())
        {
            bChangedAnimated |= Entry.Mode != EMode::Assembled;
            bAnimatedOverride |= bImage || (!bStock && Chosen && Chosen != GetTexture(Stock, Slot.Parameter));
        }
    }
    if (bChangedAnimated &&
        (!QueueSwitch(Animated, bAnimatedOverride ? TOptional<bool>(true) : ReadSwitch(Stock, Animated), bAnimatedOverride) ||
         !QueueSwitch(DeltaMaps, bAnimatedOverride ? TOptional<bool>(true) : ReadSwitch(Stock, DeltaMaps), bAnimatedOverride) ||
         !QueueSwitch(DeltaCalculation, bAnimatedOverride ? TOptional<bool>(false) : ReadSwitch(Stock, DeltaCalculation), bAnimatedOverride)))
        return false;
    return true;
}

void FHumanDuckLumenTextureBinding::Apply(UMaterialInstanceDynamic& Material, bool bUseCreatorBodyDetail) const
{
    for (const auto& Pair : Textures)
    {
        if (bUseCreatorBodyDetail && (Pair.Key == TEXT("Normal") || Pair.Key == TEXT("Cavity")))
            continue;
        const FMaterialParameterInfo Info(Pair.Key);
        UTexture* Previous = nullptr;
        if (Material.GetTextureParameterValue(FHashedMaterialParameterInfo(Info), Previous) && Previous != Pair.Value)
            Material.SetTextureParameterValueByInfo(Info, Pair.Value);
    }
    auto SetScalar = [&Material](FName Name, float Value)
    {
        const FMaterialParameterInfo Info(Name);
        float Previous = 0;
        if (Material.GetScalarParameterValue(FHashedMaterialParameterInfo(Info), Previous) && Previous != Value)
            Material.SetScalarParameterValueByInfo(Info, Value);
    };
    if (UseBaseColorOverride.IsSet())
        SetScalar(FName(HumanDuckLiveTextures::ColorOverride), UseBaseColorOverride.GetValue());
    for (const auto& Pair : InheritedScalars)
        SetScalar(Pair.Key, Pair.Value);
}
