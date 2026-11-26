#include "CheckHumanDuckCommandlet.h"

#include "Animation/AnimData/IAnimationDataController.h"
#include "Animation/AnimSequence.h"
#include "Components/LODSyncComponent.h"
#include "Components/SkeletalMeshComponent.h"
#include "DNAReader.h"
#include "Dom/JsonObject.h"
#include "Engine/SkeletalMesh.h"
#include "Engine/World.h"
#include "EngineUtils.h"
#include "FileHelpers.h"
#include "Misc/FileHelper.h"
#include "Rendering/SkeletalMeshRenderData.h"
#include "Serialization/JsonSerializer.h"
#include "SkelMeshDNAUtils.h"

namespace
{
UAnimSequence* MakePose(USkeletalMesh* Mesh, TArrayView<const TPair<FName, float>> Curves, bool bBodyPose)
{
    UAnimSequence* Seq = NewObject<UAnimSequence>();
    Seq->SetSkeleton(Mesh->GetSkeleton());
    auto& Controller = Seq->GetController();
    Controller.InitializeModel();
    Controller.OpenBracket(FText::FromString(TEXT("HumanDuck saved actor check")), false);
    Controller.SetFrameRate(FFrameRate(30, 1), false);
    Controller.SetNumberOfFrames(1, false);

    bool bOkay = true;
    for (const auto& Curve : Curves)
    {
        FAnimationCurveIdentifier Id(Curve.Key, ERawCurveTrackTypes::RCT_Float);
        bOkay &= Controller.AddCurve(Id, 4, false) &&
            Controller.SetCurveKey(Id, FRichCurveKey(0, Curve.Value), false) &&
            Controller.SetCurveKey(Id, FRichCurveKey(1.0f / 30.0f, Curve.Value), false);
    }
    if (bBodyPose)
    {
        const TPair<FName, FRotator> Rotations[] = {
            { TEXT("upperarm_l"), FRotator(0, 0, 35) }, { TEXT("lowerarm_l"), FRotator(0, 50, 0) },
            { TEXT("calf_l"), FRotator(35, 0, 0) }, { TEXT("head"), FRotator(0, 28, 0) }
        };
        const FReferenceSkeleton& Ref = Mesh->GetRefSkeleton();
        for (const auto& Rotation : Rotations)
        {
            const int32 Index = Ref.FindBoneIndex(Rotation.Key);
            if (Index == INDEX_NONE)
            {
                bOkay = false;
                break;
            }
            const FTransform Rest = Ref.GetRefBonePose()[Index];
            const FQuat Pose = Rest.GetRotation() * Rotation.Value.Quaternion();
            const TArray<FVector> Locations{Rest.GetTranslation(), Rest.GetTranslation()};
            const TArray<FQuat> Rot{Pose, Pose};
            const TArray<FVector> Scales{Rest.GetScale3D(), Rest.GetScale3D()};
            bOkay &= Controller.AddBoneCurve(Rotation.Key, false) &&
                Controller.SetBoneTrackKeys(Rotation.Key, Locations, Rot, Scales, false);
        }
    }
    Controller.NotifyPopulated();
    Controller.CloseBracket(false);
    return bOkay ? Seq : nullptr;
}

bool ApplyPose(USkeletalMeshComponent* Component, UAnimSequence* Sequence)
{
    if (!Sequence)
        return false;
    Component->SetUpdateAnimationInEditor(true);
    Component->SetForcedLOD(1);
    Component->SetAnimationMode(EAnimationMode::AnimationSingleNode);
    Component->SetAnimation(Sequence);
    Component->SetPosition(0, false);
    Component->TickAnimation(0.0f, false);
    Component->RefreshBoneTransforms();
    return Component->GetPostProcessInstance() != nullptr;
}

TArray<FVector3f> Skin(USkeletalMeshComponent* Component)
{
    const auto* Data = Component->GetSkeletalMeshAsset()->GetResourceForRendering();
    auto* Weights = Component->GetSkinWeightBuffer(0);
    TArray<FMatrix44f> RefToLocal;
    Component->GetCurrentRefToLocalMatrices(RefToLocal, 0);
    TArray<FVector3f> Vertices;
    if (!Data || !Data->LODRenderData.IsValidIndex(0) || !Weights || RefToLocal.IsEmpty())
        return Vertices;
    const auto& Lod = Data->LODRenderData[0];
    Vertices.Reserve(Lod.GetNumVertices());
    for (uint32 Index = 0; Index < Lod.GetNumVertices(); ++Index)
        Vertices.Add(USkinnedMeshComponent::GetSkinnedVertexPosition(Component, Index, Lod, *Weights, RefToLocal));
    return Vertices;
}

bool Check(const TSharedRef<FJsonObject>& Report)
{
    UWorld* World = UEditorLoadingAndSavingUtils::LoadMap(TEXT("/Game/HumanDuckAssemblyCheck"));
    if (!World)
        return false;
    AActor* Actor = nullptr;
    for (TActorIterator<AActor> It(World); It; ++It)
    {
        if (It->GetActorLabel() == TEXT("HumanDuck Assembly Check"))
        {
            Actor = *It;
            break;
        }
    }
    if (!Actor)
        return false;
    Report->SetStringField(TEXT("saved_blueprint_class"), Actor->GetClass()->GetPathName());
    USkeletalMeshComponent* Body = nullptr;
    USkeletalMeshComponent* Face = nullptr;
    for (auto* Component : TInlineComponentArray<USkeletalMeshComponent*>(Actor))
    {
        if (Component->GetFName() == TEXT("Body")) Body = Component;
        if (Component->GetFName() == TEXT("Face")) Face = Component;
    }
    if (!Body || !Face || Face->GetAttachParent() != Body || !Actor->FindComponentByClass<ULODSyncComponent>())
        return false;
    auto* BodyMesh = Body->GetSkeletalMeshAsset();
    auto* FaceMesh = Face->GetSkeletalMeshAsset();
    if (!BodyMesh || !FaceMesh)
        return false;
    const auto BodyDna = USkelMeshDNAUtils::GetDNAReader(BodyMesh);
    const auto FaceDna = USkelMeshDNAUtils::GetDNAReader(FaceMesh);
    if (!BodyDna || !FaceDna || FaceDna->GetBlendShapeChannelCount() == 0)
        return false;
    Report->SetStringField(TEXT("body_mesh"), BodyMesh->GetPathName());
    Report->SetStringField(TEXT("face_mesh"), FaceMesh->GetPathName());
    Report->SetNumberField(TEXT("body_lods"), BodyMesh->GetLODNum());
    Report->SetNumberField(TEXT("face_lods"), FaceMesh->GetLODNum());
    Report->SetNumberField(TEXT("face_morph_targets"), FaceMesh->GetMorphTargets().Num());
    Report->SetBoolField(TEXT("default_control_rigs"), !BodyMesh->GetDefaultAnimatingRig().IsNull() && !FaceMesh->GetDefaultAnimatingRig().IsNull());
    if (!ApplyPose(Body, MakePose(BodyMesh, {}, false)) || !ApplyPose(Face, MakePose(FaceMesh, {}, false)))
        return false;
    const FName HeadBone(TEXT("head"));
    const FQuat FaceNeutral = Face->GetBoneTransform(HeadBone, RTS_Component).GetRotation();
    const TArray<FName> TestBones{TEXT("upperarm_l"), TEXT("lowerarm_l"), TEXT("calf_l"), HeadBone};
    TArray<FQuat> NeutralBody;
    for (FName Bone : TestBones)
        NeutralBody.Add(Body->GetBoneTransform(Bone, RTS_Component).GetRotation());

    if (!ApplyPose(Body, MakePose(BodyMesh, {}, true)) || !ApplyPose(Face, MakePose(FaceMesh, {}, false)))
        return false;
    auto BodyAngles = MakeShared<FJsonObject>();
    bool bPass = true;
    for (int32 Index = 0; Index < TestBones.Num(); ++Index)
    {
        const double Degrees = FMath::RadiansToDegrees(NeutralBody[Index].AngularDistance(
            Body->GetBoneTransform(TestBones[Index], RTS_Component).GetRotation()));
        BodyAngles->SetNumberField(TestBones[Index].ToString(), Degrees);
        bPass &= Degrees > 5;
    }
    Report->SetObjectField(TEXT("body_pose_degrees"), BodyAngles);
    const FQuat FaceTurned = Face->GetBoneTransform(HeadBone, RTS_Component).GetRotation();
    const double HeadTurn = FMath::RadiansToDegrees(FaceNeutral.AngularDistance(FaceTurned));
    Report->SetNumberField(TEXT("face_followed_head_degrees"), HeadTurn);
    bPass &= HeadTurn > 5;

    const TArray<FVector3f> Neutral = Skin(Face);
    if (Neutral.IsEmpty())
        return false;
    const struct { FString Key; TArray<TPair<FName, float>> Value; } Expressions[] = {
        { TEXT("blink"), {{TEXT("CTRL_expressions_eyeBlinkL"), 1}, {TEXT("CTRL_expressions_eyeBlinkR"), 1}} },
        { TEXT("jaw"), {{TEXT("CTRL_expressions_jawOpen"), 0.8f}} },
        { TEXT("smile"), {{TEXT("CTRL_expressions_mouthCornerPullL"), 0.8f}, {TEXT("CTRL_expressions_mouthCornerPullR"), 0.8f}} }
    };
    auto Movements = MakeShared<FJsonObject>();
    for (const auto& Expression : Expressions)
    {
        if (!ApplyPose(Face, MakePose(FaceMesh, Expression.Value, false)))
            return false;
        const TArray<FVector3f> Vertices = Skin(Face);
        if (Vertices.Num() != Neutral.Num())
            return false;
        int32 Changed = 0;
        for (int32 Index = 0; Index < Vertices.Num(); ++Index)
        {
            const float Distance = (Vertices[Index] - Neutral[Index]).Size();
            if (!FMath::IsFinite(Distance))
                return false;
            Changed += Distance > 0.001f;
        }
        Movements->SetNumberField(Expression.Key, Changed);
        bPass &= Changed > 10;
    }
    Report->SetObjectField(TEXT("expression_moved_vertices_at_turned_head"), Movements);
    return bPass;
}
}

UCheckHumanDuckCommandlet::UCheckHumanDuckCommandlet()
{
    IsClient = false;
    IsServer = false;
    IsEditor = true;
    LogToConsole = true;
}

int32 UCheckHumanDuckCommandlet::Main(const FString& Params)
{
    FString ReportPath;
    if (!FParse::Value(*Params, TEXT("Report="), ReportPath))
        return 2;
    const auto Report = MakeShared<FJsonObject>();
    const bool bPass = Check(Report);
    Report->SetBoolField(TEXT("passed"), bPass);
    FString Json;
    const auto Writer = TJsonWriterFactory<>::Create(&Json);
    if (!FJsonSerializer::Serialize(Report, Writer) || !FFileHelper::SaveStringToFile(Json, *ReportPath))
        return 2;
    return bPass ? 0 : 1;
}
