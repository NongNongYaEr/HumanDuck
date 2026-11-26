#include "HumanDuckLiveFaceMappingCommandlet.h"

#include "ARTrackable.h"
#include "AnimNodes/AnimNode_PoseBlendNode.h"
#include "Animation/AnimBlueprint.h"
#include "Animation/AnimBlueprintGeneratedClass.h"
#include "Animation/PoseAsset.h"
#include "Dom/JsonObject.h"
#include "GenericPlatform/GenericPlatformMisc.h"
#include "HAL/FileManager.h"
#include "Misc/EngineVersion.h"
#include "Misc/FileHelper.h"
#include "Misc/PackageName.h"
#include "Misc/Parse.h"
#include "Misc/Paths.h"
#include "Serialization/JsonSerializer.h"
#include "UObject/UnrealType.h"

#if PLATFORM_WINDOWS
#include "Windows/WindowsHWrapper.h"
#include "Windows/AllowWindowsPlatformTypes.h"
#include <bcrypt.h>
#include "Windows/HideWindowsPlatformTypes.h"
#endif

namespace
{
constexpr TCHAR PoseAssetPath[] = TEXT("/MetaHumanCharacter/Face/ARKit/PA_MetaHuman_ARKit_Mapping.PA_MetaHuman_ARKit_Mapping");
constexpr TCHAR BlueprintPath[] = TEXT("/MetaHumanCharacter/Animation/ABP_MH_LiveLink.ABP_MH_LiveLink");
constexpr int32 CurveLimit = 4096;
constexpr int32 EntryLimit = 16384;

using FJsonRows = TArray<TSharedPtr<FJsonValue>>;

bool GetStockAssetHash(const TCHAR* ObjectPath, const TCHAR* RelativeFile, FString& Hash)
{
#if PLATFORM_WINDOWS
    const FString Expected = FPaths::ConvertRelativePathToFull(FPaths::Combine(
        FPaths::EnginePluginsDir(), TEXT("MetaHuman/MetaHumanCharacter/Content"), RelativeFile));
    FString Mounted;
    const FString Package = FPackageName::ObjectPathToPackageName(FString(ObjectPath));
    if (!FPackageName::TryConvertLongPackageNameToFilename(Package, Mounted, FPackageName::GetAssetPackageExtension()) ||
        !FPaths::IsSamePath(FPaths::ConvertRelativePathToFull(Mounted), Expected))
        return false;

    const int64 Size = IFileManager::Get().FileSize(*Expected);
    TArray<uint8> Bytes;
    if (Size < 1 || Size > 16 * 1024 * 1024 || !FFileHelper::LoadFileToArray(Bytes, *Expected) || Bytes.Num() != Size)
        return false;
    BCRYPT_ALG_HANDLE Algorithm = nullptr;
    if (BCryptOpenAlgorithmProvider(&Algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0)
        return false;
    FSHA256Signature Signature;
    const NTSTATUS Result = BCryptHash(Algorithm, nullptr, 0, Bytes.GetData(), static_cast<uint32>(Bytes.Num()),
        Signature.Signature, static_cast<uint32>(sizeof(Signature.Signature)));
    BCryptCloseAlgorithmProvider(Algorithm, 0);
    if (Result < 0)
        return false;
    Hash = Signature.ToString();
    return true;
#else
    return false;
#endif
}

bool HasLinearPoseBlend(const UAnimBlueprint& Blueprint, const UPoseAsset& Asset)
{
    const UAnimBlueprintGeneratedClass* Class = Blueprint.GetAnimBlueprintGeneratedClass();
    if (!Class)
        return false;
    const UObject* Default = Class->GetDefaultObject();
    const FAnimNode_PoseBlendNode* Match = nullptr;
    for (const FStructProperty* Property : Class->GetAnimNodeProperties())
    {
        if (Property->Struct != FAnimNode_PoseBlendNode::StaticStruct())
            continue;
        const auto* Node = Property->ContainerPtrToValuePtr<FAnimNode_PoseBlendNode>(Default);
        if (Node && Node->PoseAsset.Get() == &Asset)
        {
            if (Match)
                return false;
            Match = Node;
        }
    }
    return Match && Match->BlendOption == EAlphaBlendOption::Linear && !Match->bIgnorePoseAssetSourceAnimationCurves;
}

bool ReadMapping(const UPoseAsset& Asset, FJsonObject& Output)
{
    constexpr int32 ShapeCount = static_cast<int32>(EARFaceBlendShape::HeadYaw);
    constexpr int32 ChannelCount = static_cast<int32>(EARFaceBlendShape::MAX);
    const UEnum* Wire = StaticEnum<EARFaceBlendShape>();
    const TArray<FName> Curves = Asset.GetCurveFNames();
    const int32 BaseIndex = Asset.GetBasePoseIndex();
    if (!Wire || ShapeCount != 52 || ChannelCount != 61 || Curves.IsEmpty() || Curves.Num() > CurveLimit ||
        Curves.Num() != Asset.GetNumCurves() || Asset.GetNumPoses() < 1 || Asset.GetNumPoses() > 256 ||
        Asset.GetPoseNameByIndex(BaseIndex) != FName(TEXT("Default")))
        return false;

    FJsonRows CurveNames, Shapes, Rotations;
    TSet<FName> Seen;
    for (FName Curve : Curves)
    {
        const FString Name = Curve.ToString();
        if (Curve.IsNone() || Name.Len() > 160 || Seen.Contains(Curve))
            return false;
        Seen.Add(Curve);
        CurveNames.Add(MakeShared<FJsonValueString>(Name));
    }

    int32 Written = 0;
    for (int32 Index = 0; Index < ChannelCount; ++Index)
    {
        const FString Name = Wire->GetNameStringByValue(Index);
        if (Name.IsEmpty())
            return false;
        if (Index >= ShapeCount)
        {
            Rotations.Add(MakeShared<FJsonValueString>(Name));
            continue;
        }
        const int32 Pose = Asset.GetPoseIndexByName(FName(*Name));
        const bool bMapped = Pose != INDEX_NONE && Pose != BaseIndex;
        if (bMapped != (Name != TEXT("MouthClose")))
            return false;
        FJsonRows Entries;
        if (bMapped)
        {
            const TArray<float>& Values = Asset.GetRawCurveValues(Pose);
            if (Values.Num() != Curves.Num())
                return false;
            for (int32 Curve = 0; Curve < Values.Num(); ++Curve)
            {
                const float Value = Values[Curve];
                if (!FMath::IsFinite(Value) || FMath::Abs(Value) > 16.f)
                    return false;
                if (Value != 0.f)
                {
                    if (++Written > EntryLimit)
                        return false;
                    FJsonRows Pair { MakeShared<FJsonValueNumber>(Curve), MakeShared<FJsonValueNumber>(Value) };
                    Entries.Add(MakeShared<FJsonValueArray>(MoveTemp(Pair)));
                }
            }
            if (Entries.IsEmpty())
                return false;
        }
        auto Row = MakeShared<FJsonObject>();
        Row->SetStringField(TEXT("input"), Name);
        Row->SetBoolField(TEXT("mapped"), bMapped);
        Row->SetArrayField(TEXT("entries"), MoveTemp(Entries));
        Shapes.Add(MakeShared<FJsonValueObject>(Row));
    }
    Output.SetStringField(TEXT("base_pose"), Asset.GetPoseNameByIndex(BaseIndex).ToString());
    Output.SetBoolField(TEXT("additive"), true);
    Output.SetStringField(TEXT("blend_option"), TEXT("Linear"));
    Output.SetNumberField(TEXT("bone_tracks"), Asset.GetNumTracks());
    Output.SetArrayField(TEXT("curve_names"), MoveTemp(CurveNames));
    Output.SetArrayField(TEXT("wire_shapes"), MoveTemp(Shapes));
    Output.SetArrayField(TEXT("wire_rotations"), MoveTemp(Rotations));
    return true;
}
}

UHumanDuckLiveFaceMappingCommandlet::UHumanDuckLiveFaceMappingCommandlet()
{
    IsClient = false;
    IsServer = false;
    IsEditor = true;
    LogToConsole = true;
}

int32 UHumanDuckLiveFaceMappingCommandlet::Main(const FString& Params)
{
    FString Output;
    if (!FParse::Value(*Params, TEXT("Output="), Output, false) || FPaths::IsRelative(Output) ||
        FPaths::GetCleanFilename(Output) != TEXT("LiveFaceMapping.json") ||
        !IFileManager::Get().DirectoryExists(*FPaths::GetPath(Output)) || IFileManager::Get().FileExists(*Output))
        return 2;
    const auto Report = MakeShared<FJsonObject>();
    Report->SetNumberField(TEXT("version"), 1);
    Report->SetStringField(TEXT("engine"), FEngineVersion::Current().ToString());
    const auto Finish = [&](bool bSuccess, const TCHAR* Status, const TCHAR* Message)
    {
        Report->SetBoolField(TEXT("success"), bSuccess);
        Report->SetStringField(TEXT("status"), Status);
        Report->SetStringField(TEXT("message"), Message);
        FString Json;
        if (!FJsonSerializer::Serialize(Report, TJsonWriterFactory<>::Create(&Json)) ||
            !FFileHelper::SaveStringToFile(Json, *Output, FFileHelper::EEncodingOptions::ForceUTF8WithoutBOM))
            return 2;
        return bSuccess ? 0 : 1;
    };

    FString PoseHash, BlueprintHash;
    if (!GetStockAssetHash(PoseAssetPath, TEXT("Face/ARKit/PA_MetaHuman_ARKit_Mapping.uasset"), PoseHash) ||
        !GetStockAssetHash(BlueprintPath, TEXT("Animation/ABP_MH_LiveLink.uasset"), BlueprintHash))
        return Finish(false, TEXT("missing_stock_assets"), TEXT("The local UE MetaHuman ARKit pose or Live Link blueprint could not be verified."));
    const UPoseAsset* Pose = LoadObject<UPoseAsset>(nullptr, PoseAssetPath);
    const UAnimBlueprint* Blueprint = LoadObject<UAnimBlueprint>(nullptr, BlueprintPath);
    if (!Pose || !Blueprint || !Pose->GetSkeleton() || !Pose->IsValidAdditive() || Pose->GetNumTracks() != 0 ||
        !HasLinearPoseBlend(*Blueprint, *Pose) || !ReadMapping(*Pose, *Report))
        return Finish(false, TEXT("unsupported_stock_mapping"), TEXT("The installed MetaHuman ARKit mapping does not use the supported additive linear curve profile."));

    Report->SetStringField(TEXT("pose_asset"), Pose->GetPathName());
    Report->SetStringField(TEXT("pose_asset_sha256"), PoseHash);
    Report->SetStringField(TEXT("anim_blueprint"), Blueprint->GetPathName());
    Report->SetStringField(TEXT("anim_blueprint_sha256"), BlueprintHash);
    return Finish(true, TEXT("exported"), TEXT("Read the installed MetaHuman ARKit curve mapping."));
}
