#include "HumanDuckOutfitSizesCommandlet.h"

#include "Chaos/CollectionPropertyFacade.h"
#include "ChaosOutfitAsset/CollectionOutfitFacade.h"
#include "ChaosOutfitAsset/Outfit.h"
#include "ChaosOutfitAsset/OutfitAsset.h"
#include "Dom/JsonObject.h"
#include "Engine/SkeletalMesh.h"
#include "HAL/FileManager.h"
#include "Item/MetaHumanOutfitPipeline.h"
#include "MetaHumanWardrobeItem.h"
#include "Misc/FileHelper.h"
#include "Misc/PackageName.h"
#include "Misc/Parse.h"
#include "Misc/Paths.h"
#include "Misc/ScopeExit.h"
#include "Serialization/JsonSerializer.h"
#include "StructUtils/PropertyBag.h"

namespace
{
using UE::Chaos::OutfitAsset::FCollectionOutfitConstFacade;

bool HasNormalizeSelection(const TSharedRef<const FManagedArrayCollection>& Collection)
{
    const Chaos::Softs::FCollectionPropertyConstFacade Properties(Collection);
    if (!Properties.IsValid())
        return false;
    for (const TCHAR* Group : { TEXT("RenderVertices"), TEXT("SimVertices3D") })
    {
        const FName Property(*FString::Printf(TEXT("%s::NormalizeSkinWeightsSelection"), Group));
        const FString Selection = Properties.GetStringValue(Property);
        if (Selection.IsEmpty())
            continue;
        const auto* Weights = Collection->FindAttribute<float>(FName(*Selection), FName(Group));
        if (Weights && Weights->Num() == Collection->NumElements(FName(Group)) &&
            Weights->GetConstArray().ContainsByPredicate([](float Weight) { return FMath::IsFinite(Weight) && Weight > 0.0f; }))
            return true;
    }
    return false;
}

const TCHAR* ReadPalette(const UChaosOutfitAsset& Outfit, const FString& ItemPath, FJsonObject& Report)
{
    using namespace UE::MetaHuman::MaterialUtils;
    const auto* Item = LoadObject<UMetaHumanWardrobeItem>(nullptr, *ItemPath, nullptr, LOAD_NoWarn | LOAD_Quiet | LOAD_NoRedirects);
    const auto* Pipeline = Item ? Cast<UMetaHumanOutfitPipeline>(Item->GetPipeline().Get()) : nullptr;
    if (!Pipeline || Item->PrincipalAsset.ToSoftObjectPath() != FSoftObjectPath(&Outfit))
        return TEXT("palette_item_unmatched");
    const auto& Materials = Outfit.GetMaterials();
    FInstancedPropertyBag Bag;
    GenerateAssemblyParameters(Pipeline->OverrideMaterials, Pipeline->RuntimeMaterialParameters, Materials.Num(),
        MakeFetchSlotNameDelegate(Materials), MakeFetchSlotMaterialDelegate(Materials), Bag);
    TArray<TSharedPtr<FJsonValue>> Rows;
    TSet<FName> Seen;
    TSet<TPair<FName, FName>> Bindings;
    for (const FMetaHumanMaterialParameter& Parameter : Pipeline->RuntimeMaterialParameters)
    {
        const auto& Info = Parameter.MaterialParameter;
        if (Parameter.ParameterType != EMetaHumanRuntimeMaterialParameterType::Vector ||
            Parameter.SlotTarget != EMetaHumanRuntimeMaterialParameterSlotTarget::SlotNames ||
            Parameter.SlotNames.Num() != 1 || Parameter.SlotNames[0].IsNone() ||
            Info.Association != EMaterialParameterAssociation::GlobalParameter || Info.Index != INDEX_NONE || Info.Name.IsNone() ||
            Parameter.InstanceParameterName.IsNone() || Pipeline->OverrideMaterials.Contains(Parameter.SlotNames[0]))
            continue;
        const FName SlotName = Parameter.SlotNames[0];
        const auto* SourceSlot = Materials.FindByPredicate([&](const FSkeletalMaterial& Slot) { return Slot.MaterialSlotName == SlotName; });
        const auto* Original = SourceSlot ? SourceSlot->MaterialInterface.Get() : nullptr;
        // Chaos exports material object names. Distinct slot aliases would collapse to one output identity.
        if (!Original || Original->GetFName() != SlotName || Materials.ContainsByPredicate([&](const FSkeletalMaterial& Slot)
            {
                return (Slot.MaterialSlotName == SlotName) != (Slot.MaterialInterface.Get() == Original);
            }))
            continue;
        const auto Value = Bag.GetValueStruct<FLinearColor>(Parameter.InstanceParameterName);
        if (!Value.HasValue() || !Value.GetValue())
            continue;
        const FLinearColor& Color = *Value.GetValue();
        if (!(Color.R >= 0.f && Color.R <= 65504.f && Color.G >= 0.f && Color.G <= 65504.f &&
            Color.B >= 0.f && Color.B <= 65504.f && Color.A >= 0.f && Color.A <= 1.f))
            continue;
        const TPair<FName, FName> Binding(Parameter.SlotNames[0], Info.Name);
        if (Rows.Num() == 64 || Seen.Contains(Parameter.InstanceParameterName) || Bindings.Contains(Binding))
            return TEXT("palette_unsupported");
        Seen.Add(Parameter.InstanceParameterName);
        Bindings.Add(Binding);
        const auto Row = MakeShared<FJsonObject>();
        Row->SetStringField(TEXT("id"), Parameter.InstanceParameterName.ToString());
        Row->SetStringField(TEXT("slot"), Parameter.SlotNames[0].ToString());
        Row->SetStringField(TEXT("parameter"), Info.Name.ToString());
        const FString* Label = Parameter.PropertyMetadata.Find(FName(TEXT("DisplayName")));
        Row->SetStringField(TEXT("label"), Label && !Label->IsEmpty() ? *Label : Parameter.InstanceParameterName.ToString());
        Row->SetArrayField(TEXT("default"), { MakeShared<FJsonValueNumber>(Color.R), MakeShared<FJsonValueNumber>(Color.G),
            MakeShared<FJsonValueNumber>(Color.B), MakeShared<FJsonValueNumber>(Color.A) });
        Rows.Add(MakeShared<FJsonValueObject>(Row));
    }
    if (Rows.IsEmpty())
        return TEXT("palette_unsupported");
    Report.SetStringField(TEXT("wardrobe_item"), Item->GetPathName());
    Report.SetArrayField(TEXT("colors"), MoveTemp(Rows));
    return nullptr;
}

const TCHAR* ReadSizes(const FString& AssetPath, const FString& WardrobeItem, FJsonObject& Report)
{
    auto* Asset = LoadObject<UChaosOutfitAsset>(nullptr, *AssetPath, nullptr, LOAD_NoWarn | LOAD_Quiet | LOAD_NoRedirects);
    if (!Asset)
        return TEXT("asset_unavailable");
    const FCollectionOutfitConstFacade Facade(Asset->GetOutfitCollection());
    if (!Facade.IsValid() || !Facade.HasValidBodySize(true, false, true))
        return TEXT("not_resizable");
    const int32 Count = Facade.GetNumBodySizes();
    if (Count > 512)
        return TEXT("too_many_sizes");
    TSet<FGuid> NormalizePieces;
    if (const UChaosOutfit* Outfit = Asset->GetOutfit())
        for (const FChaosOutfitPiece& Piece : Outfit->GetPieces())
            if (!Piece.Collections.IsEmpty() && HasNormalizeSelection(Piece.Collections[0]))
                NormalizePieces.Add(Piece.AssetGuid);
    const auto OutfitGuids = Facade.GetOutfitGuids();
    TArray<TSharedPtr<FJsonValue>> Sizes, NormalizeSizes;
    for (int32 Index = 0; Index < Count; ++Index)
    {
        const auto Paths = Facade.GetBodySizeBodyPartsSkeletalMeshPaths(Index);
        const auto Samples = Facade.GetBodySizeInterpolationData(Index);
        if (Paths.IsEmpty() || Paths.Num() != Samples.SampleIndices.Num() || Paths.Num() != Samples.SampleRestPositions.Num())
            continue;
        bool bUsable = true;
        for (int32 Part = 0; Part < Paths.Num(); ++Part)
        {
            if (Paths[Part].IsNull() || Samples.SampleIndices[Part].IsEmpty() ||
                Samples.SampleIndices[Part].Num() != Samples.SampleRestPositions[Part].Num())
            {
                bUsable = false;
                break;
            }
        }
        const FString& Name = Facade.GetBodySizeName(Index);
        if (bUsable && Name.Len() > 0 && Name.Len() <= 64 && !FName(*Name).IsNone())
        {
            Sizes.Add(MakeShared<FJsonValueString>(Name));
            // Match the engine's piece filter for Append(Outfit, SourceSize) without copying geometry.
            const bool bNormalize = !NormalizePieces.IsEmpty() && OutfitGuids.ContainsByPredicate([&](const FGuid& Guid)
            {
                for (const auto& Piece : Facade.GetOutfitPieces(Guid, Index))
                    if (NormalizePieces.Contains(Piece.Key))
                        return true;
                return false;
            });
            if (bNormalize)
                NormalizeSizes.Add(MakeShared<FJsonValueString>(Name));
        }
    }
    if (Sizes.IsEmpty())
        return TEXT("not_resizable");
    Report.SetStringField(TEXT("asset"), Asset->GetPathName());
    Report.SetNumberField(TEXT("skipped"), Count - Sizes.Num());
    Report.SetArrayField(TEXT("sizes"), MoveTemp(Sizes));
    Report.SetArrayField(TEXT("normalize_skin_weights_sizes"), MoveTemp(NormalizeSizes));
    return WardrobeItem.IsEmpty() ? nullptr : ReadPalette(*Asset, WardrobeItem, Report);
}

const TCHAR* ReadRequest(const FString& RequestPath, const FString& Host, FJsonObject& Report)
{
    auto& Files = IFileManager::Get();
    const int64 Bytes = Files.FileSize(*RequestPath);
    FString Json;
    TSharedPtr<FJsonObject> Request;
    FString Project, Asset, WardrobeItem;
    if (Bytes <= 0 || Bytes > 16 * 1024 || !FFileHelper::LoadFileToString(Json, *RequestPath) ||
        !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Json), Request) || !Request.IsValid() ||
        (Request->Values.Num() != 2 && Request->Values.Num() != 3) || !Request->TryGetStringField(TEXT("project"), Project) ||
        !Request->TryGetStringField(TEXT("asset"), Asset) || Asset.Len() > 512 ||
        Asset.Contains(TEXT(":")) || !FPackageName::IsValidObjectPath(Asset))
        return TEXT("invalid_request");
    if (Request->Values.Num() == 3 &&
        (!Request->TryGetStringField(TEXT("wardrobe_item"), WardrobeItem) || WardrobeItem.Len() > 512 ||
            WardrobeItem.Contains(TEXT(":")) || !FPackageName::IsValidObjectPath(WardrobeItem)))
        return TEXT("invalid_request");
    FPaths::NormalizeFilename(Project);
    if (FPaths::IsRelative(Project) || !FPaths::CollapseRelativeDirectories(Project) ||
        !FPaths::GetExtension(Project).Equals(TEXT("uproject"), ESearchCase::IgnoreCase) || !Files.FileExists(*Project))
        return TEXT("invalid_project");
    const FString SourceRoot = FPaths::GetPath(Project);
    if (FPaths::IsSamePath(SourceRoot, Host) || FPaths::IsUnderDirectory(SourceRoot, Host) || FPaths::IsUnderDirectory(Host, SourceRoot))
        return TEXT("invalid_project");
    if (!Asset.StartsWith(TEXT("/Game/"), ESearchCase::IgnoreCase) && !WardrobeItem.StartsWith(TEXT("/Game/"), ESearchCase::IgnoreCase))
        return ReadSizes(Asset, WardrobeItem, Report);
    const FString Content = FPaths::Combine(SourceRoot, TEXT("Content"));
    if (!Files.DirectoryExists(*Content))
        return TEXT("invalid_content");
    const FString Mounted = Content + TEXT("/");
    FPackageName::RegisterMountPoint(TEXT("/Game/"), Mounted);
    ON_SCOPE_EXIT { FPackageName::UnRegisterMountPoint(TEXT("/Game/"), Mounted); };
    return ReadSizes(Asset, WardrobeItem, Report);
}
}

UHumanDuckOutfitSizesCommandlet::UHumanDuckOutfitSizesCommandlet()
{
    IsClient = false;
    IsServer = false;
    IsEditor = true;
    LogToConsole = true;
    ShowErrorCount = false;
}

int32 UHumanDuckOutfitSizesCommandlet::Main(const FString& Params)
{
    FString Request, Output;
    if (!FParse::Value(*Params, TEXT("Request="), Request, false) ||
        !FParse::Value(*Params, TEXT("Output="), Output, false) || FPaths::IsRelative(Request) || FPaths::IsRelative(Output))
        return 2;
    FPaths::NormalizeFilename(Request);
    FPaths::NormalizeFilename(Output);
    FString Host = FPaths::ConvertRelativePathToFull(FPaths::ProjectDir());
    FPaths::NormalizeDirectoryName(Host);
    auto& Files = IFileManager::Get();
    if (!FPaths::CollapseRelativeDirectories(Request) || !FPaths::CollapseRelativeDirectories(Output) ||
        !FPaths::IsSamePath(FPaths::GetPath(Request), Host) || !FPaths::IsSamePath(FPaths::GetPath(Output), Host) ||
        FPaths::GetCleanFilename(Output) != TEXT("OutfitSizes.json") || Files.FileExists(*Output))
        return 2;
    const auto Report = MakeShared<FJsonObject>();
    const TCHAR* Error = ReadRequest(Request, Host, *Report);
    Report->SetNumberField(TEXT("version"), 1);
    Report->SetBoolField(TEXT("success"), !Error);
    if (Error)
        Report->SetStringField(TEXT("error"), Error);
    FString Json;
    return FJsonSerializer::Serialize(Report, TJsonWriterFactory<>::Create(&Json)) &&
        FFileHelper::SaveStringToFile(Json, *Output, FFileHelper::EEncodingOptions::ForceUTF8WithoutBOM,
            &Files, FILEWRITE_NoReplaceExisting) ? 0 : 3;
}
