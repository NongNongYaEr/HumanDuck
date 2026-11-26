#include "HumanDuckOutfitPreviewCommandlet.h"

#include "HumanDuckOfflineOutfit.h"
#include "HumanDuckOfflineOutfitPalette.h"
#include "HumanDuckOutfitPreviewExport.h"
#include "HumanDuckOutfitPreviewRig.h"

#include "AssetCompilingManager.h"
#include "ChaosOutfitAsset/OutfitAsset.h"
#include "Dom/JsonObject.h"
#include "Engine/SkeletalMesh.h"
#include "HAL/FileManager.h"
#include "MetaHumanCharacter.h"
#include "Misc/FileHelper.h"
#include "Misc/PackageName.h"
#include "Misc/Paths.h"
#include "Misc/ScopeExit.h"
#include "Serialization/JsonSerializer.h"
#include "String/BytesToHex.h"
#include "Windows/WindowsHWrapper.h"
#include "Windows/AllowWindowsPlatformTypes.h"
#include <bcrypt.h>
#include "Windows/HideWindowsPlatformTypes.h"

namespace
{
constexpr int32 MaxPreviewBytes = 16 * 1024 * 1024;
constexpr TCHAR PreviewMount[] = TEXT("/HumanDuckPreview/");

bool ReadPreviewDna(const FString& Host, const TCHAR* Name, const FString& Expected, TArray<uint8>& Data)
{
    const FString Path = Host / Name;
    const int64 Size = IFileManager::Get().FileSize(*Path);
    if (Expected.Len() != 64 || Size < 7 || Size > 256 * 1024 * 1024 ||
        !FFileHelper::LoadFileToArray(Data, *Path) || Data.Num() != Size)
        return false;
    BCRYPT_ALG_HANDLE Algorithm = nullptr;
    if (BCryptOpenAlgorithmProvider(&Algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0)
        return false;
    uint8 Digest[32];
    const NTSTATUS Status = BCryptHash(Algorithm, nullptr, 0, Data.GetData(), Data.Num(), Digest, UE_ARRAY_COUNT(Digest));
    BCryptCloseAlgorithmProvider(Algorithm, 0);
    return Status >= 0 && BytesToHex(Digest, UE_ARRAY_COUNT(Digest)).Equals(Expected, ESearchCase::IgnoreCase);
}

bool ReadFitting(const FJsonObject& Input, FHumanDuckOutfitFitting& Fitting)
{
    const TPair<const TCHAR*, TOptional<bool>*> Fields[] = {
        { TEXT("prune_skin_weights"), &Fitting.PruneSkinWeights }, { TEXT("relax_skin_weights"), &Fitting.RelaxSkinWeights },
        { TEXT("hammer_skin_weights"), &Fitting.HammerSkinWeights }, { TEXT("clamp_skin_weights"), &Fitting.ClampSkinWeights },
        { TEXT("custom_region_resizing"), &Fitting.CustomRegionResizing }, { TEXT("resize_uvs"), &Fitting.ResizeUVs },
        { TEXT("normalize_skin_weights"), &Fitting.NormalizeSkinWeights }
    };
    int32 ReadCount = 0;
    for (const auto& Field : Fields)
    {
        if (!Input.HasField(Field.Key))
            continue;
        bool bValue;
        if (!Input.TryGetBoolField(Field.Key, bValue))
            return false;
        *Field.Value = bValue;
        ++ReadCount;
    }
    return ReadCount == Input.Values.Num();
}

bool CollectPreview(const FString& Request, const FString& Host, FJsonObject& Result, FString& Error)
{
    auto& Files = IFileManager::Get();
    FString Text, Project, AssetPath, SourceSize, HeadHash, BodyHash;
    TSharedPtr<FJsonObject> Input;
    const TSharedPtr<FJsonObject>* PaletteJson = nullptr;
    const TSharedPtr<FJsonObject>* FittingJson = nullptr;
    Error = TEXT("Invalid native Outfit preview request.");
    const int64 RequestSize = Files.FileSize(*Request);
    if (RequestSize < 2 || RequestSize > 96 * 1024 || !FFileHelper::LoadFileToString(Text, *Request) ||
        !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Text), Input) || !Input || Input->Values.Num() != 7 ||
        !Input->TryGetStringField(TEXT("project"), Project) ||
        !Input->TryGetStringField(TEXT("asset"), AssetPath) || AssetPath.Len() > 512 || AssetPath.Contains(TEXT(":")) ||
        !FPackageName::IsValidObjectPath(AssetPath) ||
        !Input->TryGetStringField(TEXT("head_sha256"), HeadHash) || !Input->TryGetStringField(TEXT("body_sha256"), BodyHash) ||
        !Input->TryGetObjectField(TEXT("palette"), PaletteJson) || !PaletteJson || !PaletteJson->IsValid() ||
        !Input->TryGetObjectField(TEXT("fitting"), FittingJson) || !FittingJson || !FittingJson->IsValid())
        return false;
    const auto RequestedSize = Input->TryGetField(TEXT("source_size"));
    FHumanDuckOutfitFitting Fitting;
    if (!RequestedSize.IsValid() || !ReadFitting(**FittingJson, Fitting) || (RequestedSize->Type != EJson::Null &&
        (RequestedSize->Type != EJson::String || !RequestedSize->TryGetString(SourceSize) || SourceSize.IsEmpty() ||
            SourceSize.Len() > 64 || SourceSize != SourceSize.TrimStartAndEnd() || FName(*SourceSize).IsNone() ||
            SourceSize.Contains(TEXT("/")) || SourceSize.Contains(TEXT("\\")) || SourceSize.Contains(TEXT(":")))))
        return false;

    FString PaletteText;
    FHumanDuckOutfitPalette Palette;
    if (!FJsonSerializer::Serialize(PaletteJson->ToSharedRef(), TJsonWriterFactory<>::Create(&PaletteText)) ||
        !ReadHumanDuckOutfitPalette(PaletteText, Palette, Error))
        return false;

    Error = TEXT("The selected source project or its Content directory is unavailable.");
    FPaths::NormalizeFilename(Project);
    if (FPaths::IsRelative(Project) || !FPaths::CollapseRelativeDirectories(Project) ||
        !FPaths::GetExtension(Project).Equals(TEXT("uproject"), ESearchCase::IgnoreCase) || !Files.FileExists(*Project))
        return false;
    const FString SourceRoot = FPaths::GetPath(Project);
    if (FPaths::IsSamePath(SourceRoot, Host) || FPaths::IsUnderDirectory(SourceRoot, Host) || FPaths::IsUnderDirectory(Host, SourceRoot))
        return false;
    const FString Content = (SourceRoot / TEXT("Content")) + TEXT("/");
    const bool bMountSource = AssetPath.StartsWith(TEXT("/Game/"), ESearchCase::IgnoreCase) ||
        Palette.WardrobeItem.StartsWith(TEXT("/Game/"), ESearchCase::IgnoreCase);
    if (bMountSource && !Files.DirectoryExists(*Content))
        return false;
    if (bMountSource)
        FPackageName::RegisterMountPoint(TEXT("/Game/"), Content);
    ON_SCOPE_EXIT { if (bMountSource) FPackageName::UnRegisterMountPoint(TEXT("/Game/"), Content); };

    // All generated packages use a different mount. The source project is only used for loading assets.
    const FString OutputContent = (Host / TEXT("PreviewContent")) + TEXT("/");
    if (!Files.MakeDirectory(*OutputContent, true))
    {
        Error = TEXT("Could not create the isolated Outfit preview content folder.");
        return false;
    }
    FPackageName::RegisterMountPoint(PreviewMount, OutputContent);
    ON_SCOPE_EXIT { FPackageName::UnRegisterMountPoint(PreviewMount, OutputContent); };
    auto* Source = LoadObject<UChaosOutfitAsset>(nullptr, *AssetPath, nullptr, LOAD_NoWarn | LOAD_Quiet | LOAD_NoRedirects);
    if (!Source || !Source->GetPathName().Equals(AssetPath, ESearchCase::IgnoreCase))
    {
        Error = TEXT("The selected Chaos Outfit could not be loaded from the source project.");
        return false;
    }
    TArray<uint8> Head, Body;
    if (!ReadPreviewDna(Host, TEXT("Head.dna"), HeadHash, Head) || !ReadPreviewDna(Host, TEXT("Body.dna"), BodyHash, Body))
    {
        Error = TEXT("The current head or body DNA does not match the Outfit preview request.");
        return false;
    }
    TStrongObjectPtr<USkeletalMesh> FittedHead, FittedBody;
    if (!BuildHumanDuckOutfitPreviewRig(Head, Body, TEXT("/HumanDuckPreview/Rig"), FittedHead, FittedBody, Error))
        return false;
    // The same size and fitting decisions are used for the viewport and final assembly.
    TStrongObjectPtr<UMetaHumanCharacter> Character(NewObject<UMetaHumanCharacter>());
    TArray<TSharedPtr<FJsonValue>> Cases;
    FString AutomaticSize;
    FString SelectedSize;
    auto BuildCase = [&](TOptional<bool> Resize, bool bRequired, FString& Failure)
    {
        const TCHAR* Id = Resize.IsSet() ? (Resize.GetValue() ? TEXT("on") : TEXT("off")) : TEXT("default");
        const FString Folder = FString(TEXT("/HumanDuckPreview")) / Id;
        FHumanDuckNativeOutfit Fitted;
        auto Options = Fitting;
        Options.ResizeUVs = Resize;
        const FName Size = bRequired ? FName(*SourceSize) : FName(*SelectedSize);
        if (!BuildHumanDuckNativeOutfit(*Character, *FittedHead, *FittedBody, Folder, *Source, Size, Options,
            &Palette, Fitted, Failure, bRequired))
            return false;
        if (Fitted.SourceSize.IsEmpty() || (!Size.IsNone() && Fitted.SourceSize != (bRequired ? SourceSize : SelectedSize)))
        {
            Failure = TEXT("The Outfit fitter did not use the requested source size.");
            return false;
        }
        FAssetCompilingManager::Get().FinishAllCompilation();
        const auto Row = MakeShared<FJsonObject>();
        if (!DescribeHumanDuckOutfitPreview(Fitted, *Source, *FittedBody, Fitted.SourceSize, HeadHash, BodyHash,
            Id, Palette, *Row, Failure))
            return false;
        if (bRequired)
        {
            SelectedSize = Fitted.SourceSize;
            AutomaticSize = Fitted.AutomaticSourceSize;
        }
        Cases.Add(MakeShared<FJsonValueObject>(Row));
        return true;
    };
    if (!BuildCase(Fitting.ResizeUVs, true, Error))
        return false;
    if (Fitting.ResizeUVs.IsSet())
    {
        FString AlternateFailure;
        if (!BuildCase(!Fitting.ResizeUVs.GetValue(), false, AlternateFailure))
            UE_LOG(LogTemp, Display, TEXT("Alternate Outfit UV preview is unavailable: %s"), *AlternateFailure);
    }
    Result.SetArrayField(TEXT("cases"), MoveTemp(Cases));
    Result.SetStringField(TEXT("format"), TEXT("HumanDuck.OutfitPreview"));
    Result.SetStringField(TEXT("coordinates"), TEXT("UE-component-cm"));
    Result.SetStringField(TEXT("uv_origin"), TEXT("top-left"));
    Result.SetNumberField(TEXT("lod"), 0);
    const auto Proof = MakeShared<FJsonObject>();
    Proof->SetNumberField(TEXT("version"), 2);
    Proof->SetStringField(TEXT("source"), TEXT("HumanDuckOffline.FitOutfit"));
    Proof->SetStringField(TEXT("wardrobe_item"), Palette.WardrobeItem);
    Proof->SetField(TEXT("source_size"), RequestedSize);
    if (AutomaticSize.IsEmpty())
        Proof->SetField(TEXT("automatic_size"), MakeShared<FJsonValueNull>());
    else
        Proof->SetStringField(TEXT("automatic_size"), AutomaticSize);
    Proof->SetObjectField(TEXT("fitting"), *FittingJson);
    Result.SetObjectField(TEXT("provenance"), Proof);
    return true;
}
}

UHumanDuckOutfitPreviewCommandlet::UHumanDuckOutfitPreviewCommandlet()
{
    IsClient = false;
    IsServer = false;
    IsEditor = true;
    LogToConsole = true;
    ShowErrorCount = false;
}

int32 UHumanDuckOutfitPreviewCommandlet::Main(const FString& Params)
{
    FString Request, Output;
    if (!FParse::Value(*Params, TEXT("Request="), Request, false) || !FParse::Value(*Params, TEXT("Output="), Output, false) ||
        FPaths::IsRelative(Request) || FPaths::IsRelative(Output))
        return 2;
    FPaths::NormalizeFilename(Request);
    FPaths::NormalizeFilename(Output);
    FString Host = FPaths::ConvertRelativePathToFull(FPaths::ProjectDir());
    FPaths::NormalizeDirectoryName(Host);
    auto& Files = IFileManager::Get();
    if (!FPaths::CollapseRelativeDirectories(Request) || !FPaths::CollapseRelativeDirectories(Output) ||
        !FPaths::IsSamePath(FPaths::GetPath(Request), Host) || !FPaths::IsSamePath(FPaths::GetPath(Output), Host) ||
        FPaths::GetCleanFilename(Request) != TEXT("OutfitPreviewRequest.json") ||
        FPaths::GetCleanFilename(Output) != TEXT("OutfitPreview.json") || Files.FileExists(*Output))
        return 2;
    auto Result = MakeShared<FJsonObject>();
    FString Error, Json;
    bool bSuccess = CollectPreview(Request, Host, *Result, Error);
    Result->SetNumberField(TEXT("version"), 2);
    Result->SetBoolField(TEXT("success"), bSuccess);
    if (bSuccess && (!FJsonSerializer::Serialize(Result, TJsonWriterFactory<>::Create(&Json)) || FTCHARToUTF8(*Json).Length() > MaxPreviewBytes))
    {
        bSuccess = false;
        Error = TEXT("The fitted Outfit exceeds the local preview cache size limit.");
    }
    if (!bSuccess)
    {
        Result = MakeShared<FJsonObject>();
        Result->SetNumberField(TEXT("version"), 2);
        Result->SetBoolField(TEXT("success"), false);
        Result->SetStringField(TEXT("error"), Error);
        Json.Reset();
        if (!FJsonSerializer::Serialize(Result, TJsonWriterFactory<>::Create(&Json)))
            return 3;
    }
    return FFileHelper::SaveStringToFile(Json, *Output, FFileHelper::EEncodingOptions::ForceUTF8WithoutBOM,
        &Files, FILEWRITE_NoReplaceExisting) ? 0 : 3;
}
