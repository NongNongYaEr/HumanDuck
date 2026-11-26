#include "HumanDuckBodyRetargetCommandlet.h"

#include "AnimPose.h"
#include "Animation/AnimData/IAnimationDataModel.h"
#include "Animation/AnimNodeBase.h"
#include "Animation/AnimSequence.h"
#include "BoneContainer.h"
#include "Dom/JsonObject.h"
#include "Engine/SkeletalMesh.h"
#include "HAL/FileManager.h"
#include "Misc/FileHelper.h"
#include "Misc/MemStack.h"
#include "Misc/PackageName.h"
#include "Misc/PackagePath.h"
#include "Misc/Parse.h"
#include "Misc/Paths.h"
#include "Misc/ScopeExit.h"
#include "Misc/SecureHash.h"
#include "Retargeter/IKRetargeter.h"
#include "Retargeter/IKRetargetProcessor.h"
#include "Retargeter/RetargetOps/FKChainsOp.h"
#include "Retargeter/RetargetOps/SpeedPlantingOp.h"
#include "Serialization/JsonSerializer.h"
#include "UObject/Package.h"

#if PLATFORM_WINDOWS
#include "Windows/WindowsHWrapper.h"
#include "Windows/AllowWindowsPlatformTypes.h"
#include <bcrypt.h>
#include "Windows/HideWindowsPlatformTypes.h"
#endif

namespace
{
constexpr int32 SampleRate = 60;
constexpr int32 TargetBoneCount = 342;
constexpr int32 MaximumSourceBones = 512;
constexpr int32 TransformValues = 10;
constexpr int32 MaximumFrameBytes = 32 * 1024 * 1024;
constexpr TCHAR FramesFile[] = TEXT("BodyAnimationFrames.f32");

struct FBoneRequest
{
    FName Name;
    FName Parent;
};

struct FRequest
{
    FString Content;
    FString Package;
    FString Retargeter;
    TArray<FBoneRequest> Bones;
};

using FJsonRows = TArray<TSharedPtr<FJsonValue>>;

bool IsProjectPackage(const FString& Package)
{
    return Package.StartsWith(TEXT("/Game/"), ESearchCase::CaseSensitive) && Package.Len() <= 1024 &&
        FPackageName::IsValidLongPackageName(Package) && FPackageName::GetLongPackageAssetName(Package).Len() <= 160;
}

bool ReadRequest(const FString& Filename, FRequest& Request)
{
    const int64 Size = IFileManager::Get().FileSize(*Filename);
    FString Text;
    TSharedPtr<FJsonObject> Json;
    if (Size < 1 || Size > 256 * 1024 || !FFileHelper::LoadFileToString(Text, *Filename) ||
        !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Text), Json) || !Json.IsValid())
        return false;

    const FJsonRows* Bones;
    if (!Json->TryGetStringField(TEXT("content"), Request.Content) ||
        !Json->TryGetStringField(TEXT("package"), Request.Package) || !IsProjectPackage(Request.Package) ||
        !Json->TryGetStringField(TEXT("retargeter"), Request.Retargeter) || !IsProjectPackage(Request.Retargeter) ||
        !Json->TryGetArrayField(TEXT("bones"), Bones) || Bones->Num() != TargetBoneCount)
        return false;

    TSet<FName> Names;
    for (const auto& Row : *Bones)
    {
        const TSharedPtr<FJsonObject>* Bone;
        FString Name, Parent;
        if (!Row->TryGetObject(Bone) || !(*Bone)->TryGetStringField(TEXT("name"), Name) ||
            Name.IsEmpty() || Name.Len() > 128 || Name != Name.TrimStartAndEnd())
            return false;
        const auto ParentValue = (*Bone)->TryGetField(TEXT("parent"));
        if (!ParentValue || (!ParentValue->IsNull() &&
            (!ParentValue->TryGetString(Parent) || Parent.IsEmpty() || Parent.Len() > 128 || Parent != Parent.TrimStartAndEnd())))
            return false;
        const FBoneRequest Entry{FName(*Name), FName(*Parent)};
        if (Entry.Name.IsNone() || Entry.Parent == Entry.Name || Names.Contains(Entry.Name) ||
            (!ParentValue->IsNull() && Entry.Parent.IsNone()))
            return false;
        Names.Add(Entry.Name);
        Request.Bones.Add(Entry);
    }
    return true;
}

template<typename T>
T* LoadSourceAsset(const FString& Content, const FString& Package)
{
    const FString Relative = Package.RightChop(6) + FPackageName::GetAssetPackageExtension();
    const FString Expected = FPaths::Combine(Content, Relative);
    FString Mounted;
    if (!FPackageName::TryConvertLongPackageNameToFilename(Package, Mounted, FPackageName::GetAssetPackageExtension()) ||
        !FPaths::IsSamePath(Mounted, Expected) || !IFileManager::Get().FileExists(*Expected))
        return nullptr;

    const FString ObjectPath = Package + TEXT(".") + FPackageName::GetLongPackageAssetName(Package);
    T* Asset = LoadObject<T>(nullptr, *ObjectPath, nullptr, LOAD_NoWarn | LOAD_Quiet | LOAD_NoRedirects);
    return Asset && FPaths::IsSamePath(Asset->GetOutermost()->GetLoadedPath().GetLocalFullPath(), Expected) ? Asset : nullptr;
}

bool PackTransform(const FTransform& Transform, float* Values)
{
    const FVector Position = Transform.GetTranslation(), Scale = Transform.GetScale3D();
    const FQuat Rotation = Transform.GetRotation();
    const double Length = Rotation.Size();
    if (Transform.ContainsNaN() || Position.GetAbsMax() > 10000 || Scale.GetMin() < 0.05 ||
        Scale.GetMax() > 20 || !FMath::IsFinite(Length) || Length < 0.99 || Length > 1.01)
        return false;

    const FQuat Normal = Rotation / Length;
    Values[0] = static_cast<float>(Position.X);
    Values[1] = static_cast<float>(Position.Y);
    Values[2] = static_cast<float>(Position.Z);
    Values[3] = static_cast<float>(Normal.X);
    Values[4] = static_cast<float>(Normal.Y);
    Values[5] = static_cast<float>(Normal.Z);
    Values[6] = static_cast<float>(Normal.W);
    Values[7] = static_cast<float>(Scale.X);
    Values[8] = static_cast<float>(Scale.Y);
    Values[9] = static_cast<float>(Scale.Z);
    return true;
}

FJsonRows JsonTransform(const float* Values)
{
    FJsonRows Rows;
    for (int32 Index = 0; Index < TransformValues; ++Index)
        Rows.Add(MakeShared<FJsonValueNumber>(Values[Index]));
    return Rows;
}

bool BuildTargetMetadata(const FReferenceSkeleton& Skeleton, const TArray<FBoneRequest>& Bones,
    TArray<int32>& BoneIndices, FJsonRows& Metadata)
{
    if (Skeleton.GetNum() != TargetBoneCount)
        return false;
    const TArray<FTransform>& Local = Skeleton.GetRefBonePose();
    TArray<FTransform> World;
    World.Reserve(TargetBoneCount);
    for (int32 Index = 0; Index < TargetBoneCount; ++Index)
    {
        const int32 Parent = Skeleton.GetParentIndex(Index);
        if (Parent < INDEX_NONE || Parent >= Index || (Index == 0) != (Parent == INDEX_NONE))
            return false;
        World.Add(Parent == INDEX_NONE ? Local[Index] : Local[Index] * World[Parent]);
    }
    for (const FBoneRequest& Bone : Bones)
    {
        const int32 Index = Skeleton.FindBoneIndex(Bone.Name);
        if (Index == INDEX_NONE)
            return false;
        const int32 Parent = Skeleton.GetParentIndex(Index);
        if (Bone.Parent != (Parent == INDEX_NONE ? NAME_None : Skeleton.GetBoneName(Parent)))
            return false;

        float LocalValues[TransformValues], WorldValues[TransformValues];
        if (!PackTransform(Local[Index], LocalValues) || !PackTransform(World[Index], WorldValues))
            return false;
        const auto Entry = MakeShared<FJsonObject>();
        Entry->SetStringField(TEXT("name"), Bone.Name.ToString());
        if (Bone.Parent.IsNone())
            Entry->SetField(TEXT("parent"), MakeShared<FJsonValueNull>());
        else
            Entry->SetStringField(TEXT("parent"), Bone.Parent.ToString());
        Entry->SetBoolField(TEXT("authored"), true);
        Entry->SetArrayField(TEXT("referenceLocal"), JsonTransform(LocalValues));
        Entry->SetArrayField(TEXT("referenceWorld"), JsonTransform(WorldValues));
        Metadata.Add(MakeShared<FJsonValueObject>(Entry));
        BoneIndices.Add(Index);
    }
    return true;
}

bool HasMappedMotion(const FIKRetargetProcessor& Processor, const FReferenceSkeleton& Source, const TSet<FName>& Authored)
{
    const auto& BoneChains = Processor.GetBoneChains();
    const auto& SourceNames = Processor.GetSkeleton(ERetargetSourceOrTarget::Source).BoneNames;
    for (const FInstancedStruct& Entry : Processor.GetRetargetOps())
    {
        const auto* Op = Entry.GetPtr<FIKRetargetFKChainsOp>();
        if (!Op || !Op->IsEnabled() || !Op->IsInitialized())
            continue;

        for (const FRetargetFKChainSettings& Chain : Op->Settings.ChainsToRetarget)
        {
            const bool bRotates = Chain.RotationMode != EFKChainRotationMode::None && Chain.RotationAlpha != 0;
            const bool bTranslates = Chain.TranslationMode != EFKChainTranslationMode::None && Chain.TranslationAlpha != 0;
            if (!Chain.EnableFK || (!bRotates && !bTranslates))
                continue;
            const FName SourceChainName = Op->Settings.ChainMapping.GetChainMappedTo(Chain.TargetChainName, ERetargetSourceOrTarget::Target);
            const auto* From = BoneChains.GetResolvedBoneChainByName(SourceChainName, ERetargetSourceOrTarget::Source);
            const auto* To = BoneChains.GetResolvedBoneChainByName(
                Chain.TargetChainName, ERetargetSourceOrTarget::Target, Op->GetCustomTargetIKRig());
            if (!From || !To || !From->IsValid() || !To->IsValid())
                continue;

            for (const int32 Bone : From->BoneIndices)
            {
                if (SourceNames.IsValidIndex(Bone) && Authored.Contains(SourceNames[Bone]))
                    return true;
            }
            int32 Parent = Source.FindBoneIndex(From->StartBone);
            while (Parent != INDEX_NONE)
            {
                Parent = Source.GetParentIndex(Parent);
                if (Parent != INDEX_NONE && Authored.Contains(Source.GetBoneName(Parent)))
                    return true;
            }
        }
    }
    return false;
}

bool HashFrames(TArrayView64<uint8> Frames, FString& Hash)
{
#if PLATFORM_WINDOWS
    BCRYPT_ALG_HANDLE Algorithm = nullptr;
    if (BCryptOpenAlgorithmProvider(&Algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0)
        return false;
    ON_SCOPE_EXIT { BCryptCloseAlgorithmProvider(Algorithm, 0); };
    FSHA256Signature Signature;
    if (BCryptHash(Algorithm, nullptr, 0, Frames.GetData(), static_cast<uint32>(Frames.Num()),
        Signature.Signature, static_cast<uint32>(sizeof(Signature.Signature))) < 0)
        return false;
    Hash = Signature.ToString();
    return true;
#else
    return false;
#endif
}

bool HasCompatibleAdditiveBase(const UAnimSequence& Clip)
{
    if (!Clip.IsValidAdditive())
        return false;
    if (Clip.RefPoseType != ABPT_AnimScaled && Clip.RefPoseType != ABPT_AnimFrame)
        return true;

    const UAnimSequence* Base = Clip.GetAdditiveBasePose();
    return Base && Base->GetSkeleton() == Clip.GetSkeleton() && Base->GetAdditiveAnimType() == AAT_None &&
        Base->GetDataModel() && FMath::IsFinite(Base->GetPlayLength()) && Base->GetPlayLength() >= 0;
}

const TCHAR* Retarget(const FRequest& Request, FJsonObject& Report, TArray<float>& Frames)
{
    UAnimSequence* Clip = LoadSourceAsset<UAnimSequence>(Request.Content, Request.Package);
    if (!Clip)
        return TEXT("not_sequence");
    UIKRetargeter* Retargeter = LoadSourceAsset<UIKRetargeter>(Request.Content, Request.Retargeter);
    if (!Retargeter)
        return TEXT("retargeter");
    const EAdditiveAnimationType AdditiveType = Clip->GetAdditiveAnimType();
    const bool bAdditive = AdditiveType != AAT_None;
    if (bAdditive && AdditiveType != AAT_LocalSpaceBase && AdditiveType != AAT_RotationOffsetMeshSpace)
        return TEXT("additive");
    const double Duration = Clip->GetPlayLength();
    if (!FMath::IsFinite(Duration) || Duration <= 0 || Duration > 30)
        return TEXT("duration");

    USkeletalMesh* SourceMesh = Retargeter->GetPreviewMesh(ERetargetSourceOrTarget::Source);
    USkeletalMesh* TargetMesh = Retargeter->GetPreviewMesh(ERetargetSourceOrTarget::Target);
    if (!SourceMesh || !SourceMesh->GetSkeleton() || Clip->GetSkeleton() != SourceMesh->GetSkeleton())
        return TEXT("retarget_source");
    if (bAdditive && !HasCompatibleAdditiveBase(*Clip))
        return TEXT("additive_base");
    if (!TargetMesh || !TargetMesh->GetSkeleton())
        return TEXT("retarget_target");

    const FReferenceSkeleton& Source = SourceMesh->GetRefSkeleton();
    const FReferenceSkeleton& Target = TargetMesh->GetRefSkeleton();
    const IAnimationDataModel* Model = Clip->GetDataModel();
    if (!Model || Source.GetNum() < 1 || Source.GetNum() > MaximumSourceBones)
        return TEXT("retarget_source");
    TArray<FName> Tracks;
    Model->GetBoneTrackNames(Tracks);
    if (Tracks.IsEmpty())
        return TEXT("no_tracks");
    TSet<FName> Authored;
    for (FName Track : Tracks)
    {
        if (Source.FindBoneIndex(Track) == INDEX_NONE)
            return TEXT("retarget_source");
        Authored.Add(Track);
    }

    TArray<int32> TargetIndices;
    FJsonRows Metadata;
    if (!BuildTargetMetadata(Target, Request.Bones, TargetIndices, Metadata))
        return TEXT("retarget_target");

    FRetargetProfile Profile;
    Profile.FillProfileWithAssetSettings(Retargeter);
    FRetargetInitParameters Init;
    Init.SourceSkeletalMesh = SourceMesh;
    Init.TargetSkeletalMesh = TargetMesh;
    Init.RetargeterAsset = Retargeter;
    Init.CustomProfile = &Profile;
    Init.bSuppressWarnings = true;
    FIKRetargetProcessor Processor;
    Processor.Initialize(Init);
    if (!Processor.IsInitialized() || !HasMappedMotion(Processor, Source, Authored))
        return TEXT("retarget_mapping");
    const auto& SourceNames = Processor.GetSkeleton(ERetargetSourceOrTarget::Source).BoneNames;
    const auto& TargetNames = Processor.GetSkeleton(ERetargetSourceOrTarget::Target).BoneNames;
    if (SourceNames.Num() != Source.GetNum() || TargetNames.Num() != Target.GetNum())
        return TEXT("retarget_mapping");
    for (int32 Index = 0; Index < TargetNames.Num(); ++Index)
    {
        if (TargetNames[Index] != Target.GetBoneName(Index))
            return TEXT("retarget_target");
    }

    TArray<FName> SpeedPlantOps;
    TSet<FName> SpeedCurves;
    for (const FIKRetargetOpBase* Op : Processor.GetRetargetOpsByType(FIKRetargetSpeedPlantingOp::StaticStruct()))
    {
        if (!Op->IsEnabled())
            continue;
        const auto* SpeedPlant = static_cast<const FIKRetargetSpeedPlantingOp*>(Op);
        for (FName Curve : SpeedPlant->GetRequiredSpeedCurves())
        {
            // Preserve the engine's missing-curve state. A real zero sample plants the foot.
            if (Clip->HasCurveData(Curve, false))
                SpeedCurves.Add(Curve);
        }
        SpeedPlantOps.Add(Op->GetName());
    }
    FBoneContainer SpeedCurveBones;
    if (!SpeedCurves.IsEmpty())
    {
        const FBoneIndexType Root = 0;
        SpeedCurveBones.InitializeTo(MakeArrayView(&Root, 1), UE::Anim::FCurveFilterSettings(), *SourceMesh);
    }

    const int32 FrameCount = FMath::CeilToInt(Duration * SampleRate) + 1;
    const int32 ValuesPerFrame = TargetBoneCount * TransformValues;
    if (int64(FrameCount) * ValuesPerFrame * sizeof(float) > MaximumFrameBytes)
        return TEXT("sample_limit");
    Frames.SetNumUninitialized(FrameCount * ValuesPerFrame);

    FAnimPoseEvaluationOptions PoseOptions;
    PoseOptions.OptionalSkeletalMesh = SourceMesh;
    PoseOptions.bShouldRetarget = false;
    // Stock batch retargeting composes the source delta onto its selected base before IK.
    PoseOptions.bRetrieveAdditiveAsFullPose = true;
    PoseOptions.bEvaluateCurves = false;
    TArray<FTransform> SourceComponent;
    SourceComponent.SetNumUninitialized(SourceNames.Num());
    FRetargetRunParameters Run;
    Run.SourceGlobalPose = &SourceComponent;
    Run.Profile = &Profile;
    Processor.OnPlaybackReset();
    double Previous = 0;
    for (int32 Frame = 0; Frame < FrameCount; ++Frame)
    {
        const double Time = FMath::Min(static_cast<double>(Frame) / SampleRate, Duration);
        FAnimPose Pose;
        UAnimPoseExtensions::GetAnimPoseAtTime(Clip, Time, PoseOptions, Pose);
        if (!Pose.IsValid())
            return TEXT("retarget_evaluation");
        if (Frame == 0)
        {
            TArray<FName> PoseNames;
            UAnimPoseExtensions::GetBoneNames(Pose, PoseNames);
            for (FName Name : SourceNames)
            {
                if (!PoseNames.Contains(Name))
                    return TEXT("retarget_source");
            }
        }
        for (int32 Bone = 0; Bone < SourceNames.Num(); ++Bone)
        {
            FTransform& Transform = SourceComponent[Bone];
            Transform = UAnimPoseExtensions::GetBonePose(Pose, SourceNames[Bone], EAnimPoseSpaces::World);
            float Unused[TransformValues];
            if (!PackTransform(Transform, Unused))
                return TEXT("invalid_value");
            // Match the engine's offline retargeter. Component translation already includes scale.
            Transform.SetScale3D(FVector::OneVector);
        }
        Processor.ApplySourceScaleToPose(SourceComponent);
        Processor.UpdateOpsFromAnimSequence(Clip, static_cast<float>(Time));
        if (!SpeedCurves.IsEmpty())
        {
            // Speed Plant receives curves from the stock AnimGraph hooks, separately from pose extraction.
            FMemMark CurveMemory(FMemStack::Get());
            FPoseContext CurveInput(SpeedCurveBones);
            const FAnimExtractContext CurveTime(Time);
            for (FName Curve : SpeedCurves)
            {
                const float Value = Clip->EvaluateCurveData(Curve, CurveTime, false);
                if (!FMath::IsFinite(Value))
                    return TEXT("invalid_value");
                CurveInput.Curve.Set(Curve, Value);
            }
            for (FName Name : SpeedPlantOps)
            {
                if (FIKRetargetOpBase* Op = Processor.GetRetargetOpByName(Name))
                    Op->AnimGraphEvaluateAnyThread(CurveInput);
            }
        }
        Run.DeltaTime = static_cast<float>(Time - Previous);
        Previous = Time;
        const TArray<FTransform>& TargetComponent = Processor.RunRetargeter(Run);
        if (TargetComponent.Num() != TargetBoneCount)
            return TEXT("retarget_evaluation");
        for (int32 Index = 0; Index < TargetBoneCount; ++Index)
        {
            const int32 Bone = TargetIndices[Index];
            const int32 Parent = Target.GetParentIndex(Bone);
            const FTransform Local = Parent == INDEX_NONE ? TargetComponent[Bone] :
                TargetComponent[Bone].GetRelativeTransform(TargetComponent[Parent]);
            if (!PackTransform(Local, Frames.GetData() + Frame * ValuesPerFrame + Index * TransformValues))
                return TEXT("invalid_value");
        }
    }

    FString Sha256;
    if (!HashFrames(TArrayView64<uint8>(reinterpret_cast<uint8*>(Frames.GetData()),
        int64(Frames.Num()) * sizeof(float)), Sha256))
        return TEXT("retarget_evaluation");
    Report.SetNumberField(TEXT("version"), 1);
    Report.SetStringField(TEXT("name"), Clip->GetName());
    Report.SetStringField(TEXT("package"), Request.Package);
    Report.SetStringField(TEXT("sourceSkeleton"), TargetMesh->GetSkeleton()->GetPathName());
    Report.SetStringField(TEXT("inputSkeleton"), SourceMesh->GetSkeleton()->GetPathName());
    Report.SetStringField(TEXT("targetMesh"), TargetMesh->GetPathName());
    Report.SetStringField(TEXT("retargeter"), Request.Retargeter);
    Report.SetNumberField(TEXT("durationSeconds"), Duration);
    Report.SetNumberField(TEXT("sampleRate"), SampleRate);
    Report.SetNumberField(TEXT("frameCount"), FrameCount);
    Report.SetNumberField(TEXT("framesBytes"), Frames.Num() * sizeof(float));
    Report.SetStringField(TEXT("framesSha256"), Sha256);
    Report.SetNumberField(TEXT("boneTrackCount"), TargetBoneCount);
    Report.SetArrayField(TEXT("bones"), MoveTemp(Metadata));
    Report.SetBoolField(TEXT("isAdditive"), bAdditive);
    return nullptr;
}
}

UHumanDuckBodyRetargetCommandlet::UHumanDuckBodyRetargetCommandlet()
{
    IsClient = false;
    IsServer = false;
    IsEditor = true;
    LogToConsole = true;
    ShowErrorCount = false;
}

int32 UHumanDuckBodyRetargetCommandlet::Main(const FString& Params)
{
    FString RequestPath, OutputPath;
    if (!FParse::Value(*Params, TEXT("Request="), RequestPath, false) ||
        !FParse::Value(*Params, TEXT("Output="), OutputPath, false) ||
        FPaths::IsRelative(RequestPath) || FPaths::IsRelative(OutputPath))
        return 2;
    FPaths::NormalizeFilename(RequestPath);
    FPaths::NormalizeFilename(OutputPath);
    FString Host = FPaths::ConvertRelativePathToFull(FPaths::ProjectDir());
    FPaths::NormalizeDirectoryName(Host);
    auto& Files = IFileManager::Get();
    if (!FPaths::CollapseRelativeDirectories(RequestPath) || !FPaths::CollapseRelativeDirectories(OutputPath) ||
        !FPaths::IsUnderDirectory(RequestPath, Host) || !FPaths::IsUnderDirectory(OutputPath, Host) ||
        FPaths::GetCleanFilename(OutputPath) != TEXT("BodyAnimationResult.json") ||
        Files.FileExists(*OutputPath))
        return 2;
    const FString OutputDirectory = FPaths::GetPath(OutputPath);
    if (!FPaths::IsSamePath(FPaths::GetPath(RequestPath), OutputDirectory) || !Files.DirectoryExists(*OutputDirectory))
        return 2;

    const FString FramesPath = FPaths::Combine(OutputDirectory, FramesFile);
    const FString FramesPart = FramesPath + TEXT(".part");
    const FString OutputPart = OutputPath + TEXT(".part");
    if (Files.FileExists(*FramesPath) || Files.FileExists(*FramesPart) || Files.FileExists(*OutputPart))
        return 2;
    ON_SCOPE_EXIT { Files.Delete(*FramesPart); Files.Delete(*OutputPart); };

    FRequest Request;
    const auto Report = MakeShared<FJsonObject>();
    TArray<float> Frames;
    const TCHAR* Error = TEXT("invalid_request");
    if (ReadRequest(RequestPath, Request))
    {
        Error = TEXT("invalid_content");
        FPaths::NormalizeDirectoryName(Request.Content);
        if (!FPaths::IsRelative(Request.Content) && FPaths::CollapseRelativeDirectories(Request.Content) &&
            FPaths::GetCleanFilename(Request.Content).Equals(TEXT("Content"), ESearchCase::IgnoreCase) &&
            Files.DirectoryExists(*Request.Content))
        {
            const FString SourceProject = FPaths::GetPath(Request.Content);
            TArray<FString> ProjectFiles;
            Files.FindFiles(ProjectFiles, *FPaths::Combine(SourceProject, TEXT("*.uproject")), true, false);
            if (!FPaths::IsSamePath(SourceProject, Host) && !FPaths::IsUnderDirectory(Host, SourceProject) &&
                !FPaths::IsUnderDirectory(SourceProject, Host) && ProjectFiles.Num() == 1)
            {
                // Only the isolated bridge host is launched. The mounted project is used for asset reads.
                const FString Mounted = Request.Content + TEXT("/");
                FPackageName::RegisterMountPoint(TEXT("/Game/"), Mounted);
                ON_SCOPE_EXIT { FPackageName::UnRegisterMountPoint(TEXT("/Game/"), Mounted); };
                Error = Retarget(Request, *Report, Frames);
            }
        }
    }
    Report->SetBoolField(TEXT("success"), !Error);
    if (Error)
        Report->SetStringField(TEXT("error"), Error);
    FString Json;
    if (!FJsonSerializer::Serialize(Report, TJsonWriterFactory<>::Create(&Json)) ||
        !FFileHelper::SaveStringToFile(Json, *OutputPart, FFileHelper::EEncodingOptions::ForceUTF8WithoutBOM,
            &Files, FILEWRITE_NoReplaceExisting))
        return 3;
    if (!Error && (!FFileHelper::SaveArrayToFile(
        TArrayView64<const uint8>(reinterpret_cast<const uint8*>(Frames.GetData()), int64(Frames.Num()) * sizeof(float)),
        *FramesPart, &Files, FILEWRITE_NoReplaceExisting) || !Files.Move(*FramesPath, *FramesPart, false)))
        return 3;
    if (Files.Move(*OutputPath, *OutputPart, false))
        return 0;
    if (!Error)
        Files.Delete(*FramesPath);
    return 3;
}
