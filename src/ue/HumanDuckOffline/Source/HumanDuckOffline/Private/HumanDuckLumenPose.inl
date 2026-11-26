#pragma once

#include "Animation/MorphTarget.h"
#include "Components/SkeletalMeshComponent.h"
#include "Dom/JsonObject.h"
#include "Engine/SkeletalMesh.h"
#include "GameFramework/Actor.h"
#include "Materials/MaterialInstanceDynamic.h"
#include "Serialization/JsonSerializer.h"

namespace HumanDuckLivePose
{
struct FLiveMeshPose
{
    TArray<FTransform> ComponentSpace;
    TMap<FName, float> AnimatedMaps;
    TMap<FName, float> Morphs;
};

struct FMapHistory
{
    TWeakObjectPtr<USkeletalMeshComponent> Mesh;
    TSet<FName> Names;
};

const FJsonObject* GetObject(const FJsonObject& Object, const TCHAR* Key)
{
    const TSharedPtr<FJsonObject>* Child = nullptr;
    return Object.TryGetObjectField(Key, Child) && Child && Child->IsValid() ? Child->Get() : nullptr;
}

bool ReadMatrix(const FJsonValue& Value, FMatrix& Out)
{
    const TArray<TSharedPtr<FJsonValue>>* Matrix = nullptr;
    if (!Value.TryGetArray(Matrix) || Matrix->Num() != 16)
        return false;
    for (int32 Index = 0; Index < 16; ++Index)
    {
        double Element = 0;
        if (!(*Matrix)[Index]->TryGetNumber(Element) || !FMath::IsFinite(Element) || FMath::Abs(Element) > 1000000)
            return false;
        Out.M[Index / 4][Index % 4] = Element;
    }
    return FMath::IsNearlyZero(Out.M[0][3], .0001) && FMath::IsNearlyZero(Out.M[1][3], .0001) &&
        FMath::IsNearlyZero(Out.M[2][3], .0001) && FMath::IsNearlyEqual(Out.M[3][3], 1., .0001) &&
        FMath::Abs(Out.RotDeterminant()) >= .000001;
}

bool ReadWeights(const FJsonObject& Object, const TCHAR* Key, TMap<FName, float>& Out, bool bAnimatedMap = false)
{
    if (!Object.HasField(Key))
        return true;
    const FJsonObject* Weights = GetObject(Object, Key);
    if (!Weights || Weights->Values.Num() > 8192)
        return false;
    for (const auto& Entry : Weights->Values)
    {
        const FString Name(*Entry.Key);
        double Weight = 0;
        if (Name.IsEmpty() || Name.Len() > 256 || !Entry.Value->TryGetNumber(Weight) ||
            !FMath::IsFinite(Weight) || FMath::Abs(Weight) > 10)
            return false;
        const FName Curve(bAnimatedMap ? *Name.Replace(TEXT("."), TEXT("_")) : *Name);
        if (Out.Contains(Curve))
            return false;
        Out.Add(Curve, static_cast<float>(Weight));
    }
    return true;
}

FString ReadMeshPose(const FJsonObject& Root, const TCHAR* Key, const USkeletalMeshComponent& Mesh, FLiveMeshPose& Out)
{
    const USkeletalMesh* Asset = Mesh.GetSkeletalMeshAsset();
    const FJsonObject* Component = GetObject(Root, Key);
    const bool bSkinDeltas = Component && Component->HasField(TEXT("skin_deltas"));
    if (bSkinDeltas && Component->HasField(TEXT("bones")))
        return FString::Printf(TEXT("The live %s pose must specify either bones or skin_deltas."), Key);
    const FJsonObject* Bones = Component ? GetObject(*Component, bSkinDeltas ? TEXT("skin_deltas") : TEXT("bones")) : nullptr;
    if (!Asset || !Bones || Bones->Values.IsEmpty() || Bones->Values.Num() > 2048 ||
        Mesh.GetComponentSpaceTransforms().Num() != Asset->GetRefSkeleton().GetNum())
        return FString::Printf(TEXT("The live %s pose requires an initialized bound mesh and its bone transforms."), Key);

    TMap<FName, FMatrix> Input;
    Input.Reserve(Bones->Values.Num());
    for (const auto& Entry : Bones->Values)
    {
        const FString Bone(*Entry.Key);
        FMatrix Transform;
        if (Bone.IsEmpty() || Bone.Len() > 192 || !ReadMatrix(*Entry.Value, Transform) || Input.Contains(FName(*Bone)))
            return FString::Printf(TEXT("Invalid live %s bone matrix."), Key);
        Input.Add(FName(*Bone), Transform);
    }

    const FReferenceSkeleton& Skeleton = Asset->GetRefSkeleton();
    const TArray<FTransform>& Reference = Skeleton.GetRefBonePose();
    const auto& InverseBind = Asset->GetRefBasesInvMatrix();
    if (bSkinDeltas && InverseBind.Num() < Skeleton.GetRawBoneNum())
        return FString::Printf(TEXT("The live %s mesh is missing its Unreal inverse bind matrices."), Key);
    Out.ComponentSpace.SetNumUninitialized(Skeleton.GetNum());
    int32 Matches = 0;
    for (int32 Index = 0; Index < Skeleton.GetNum(); ++Index)
    {
        const FMatrix* Transform = Input.Find(Skeleton.GetBoneName(Index));
        if (Transform && (!bSkinDeltas || InverseBind.IsValidIndex(Index)))
        {
            // Unreal skins a vertex with InvBind * ComponentPose. Apply the evaluated delta
            // to Unreal's own bind so neutral remains neutral across bone-local conventions.
            const FMatrix ComponentPose = bSkinDeltas ? FMatrix(InverseBind[Index]).Inverse() * *Transform : *Transform;
            Out.ComponentSpace[Index].SetFromMatrix(ComponentPose);
            if (!Out.ComponentSpace[Index].IsValid())
                return FString::Printf(TEXT("Invalid live %s component-space transform."), Key);
            ++Matches;
        }
        else
        {
            const int32 Parent = Skeleton.GetParentIndex(Index);
            Out.ComponentSpace[Index] = Parent == INDEX_NONE ? Reference[Index] :
                Reference[Index] * Out.ComponentSpace[Parent];
        }
    }
    if (Matches < FMath::Min(Input.Num(), Skeleton.GetRawBoneNum()) * .95f)
        return FString::Printf(TEXT("The live %s pose does not match the bound mesh skeleton."), Key);

    TMap<FName, float> MorphChannels;
    if (!ReadWeights(*Component, TEXT("animated_maps"), Out.AnimatedMaps, true) ||
        !ReadWeights(*Component, TEXT("morphs"), MorphChannels))
        return FString::Printf(TEXT("Invalid live %s animation weights."), Key);

    if (!MorphChannels.IsEmpty())
    {
        for (const UMorphTarget* Target : Asset->GetMorphTargets())
        {
            const FName TargetName = Target->GetFName();
            const float* Weight = MorphChannels.Find(TargetName);
            if (!Weight)
            {
                FString Channel;
                if (TargetName.ToString().Split(TEXT("__"), nullptr, &Channel))
                    Weight = MorphChannels.Find(FName(*Channel));
            }
            if (Weight && !FMath::IsNearlyZero(*Weight))
                Out.Morphs.Add(TargetName, *Weight);
        }
    }
    return {};
}

void ApplyAnimatedMaps(USkeletalMeshComponent& Mesh, const TMap<FName, float>& Maps, FMapHistory& History)
{
    if (History.Mesh.Get() != &Mesh)
    {
        History.Mesh = &Mesh;
        History.Names.Reset();
    }
    if (Maps.IsEmpty() && History.Names.IsEmpty())
        return;

    for (int32 Index = 0; Index < Mesh.GetNumMaterials(); ++Index)
    {
        UMaterialInterface* Material = Mesh.GetMaterial(Index);
        if (!Material)
            continue;
        auto* Dynamic = Cast<UMaterialInstanceDynamic>(Material);
        if (Dynamic && Dynamic->Parent)
            Material = Dynamic->Parent;

        auto Apply = [&](FName Name, const float* Weight)
        {
            const FMaterialParameterInfo Parameter(Name);
            float Default = 0;
            if (!Material->GetScalarParameterValue(FHashedMaterialParameterInfo(Parameter), Default))
                return;
            if (!Dynamic)
                Dynamic = Mesh.CreateDynamicMaterialInstance(Index, Material);
            if (Dynamic)
                Dynamic->SetScalarParameterValueByInfo(Parameter, Weight ? *Weight : Default);
        };
        for (const auto& Previous : History.Names)
            if (!Maps.Contains(Previous))
                Apply(Previous, nullptr);
        for (const auto& Current : Maps)
            Apply(Current.Key, &Current.Value);
    }
    History.Names.Reset();
    for (const auto& Current : Maps)
        History.Names.Add(Current.Key);
}

void PresentPose(USkeletalMeshComponent& Mesh, FLiveMeshPose&& Pose, FMapHistory& History)
{
    Mesh.SetComponentTickEnabled(false);
    Mesh.HandleExistingParallelEvaluationTask(true, false);
    Mesh.SetDisablePostProcessBlueprint(true);
    // Use one editable/read buffer because the pose is supplied on the game thread.
    Mesh.SetComponentSpaceTransformsDoubleBuffering(false);
    Mesh.GetEditableComponentSpaceTransforms() = MoveTemp(Pose.ComponentSpace);

    Mesh.ClearMorphTargets();
    Mesh.ActiveMorphTargets.Reset();
    Mesh.MorphTargetWeights.Init(0.f, Mesh.GetSkeletalMeshAsset()->GetMorphTargets().Num());
    for (const auto& Morph : Pose.Morphs)
        Mesh.SetMorphTarget(Morph.Key, Morph.Value);
    Mesh.ApplyAnimationCurvesToComponent(nullptr, &Pose.Morphs);
    ApplyAnimatedMaps(Mesh, Pose.AnimatedMaps, History);

    Mesh.FinalizeBoneTransform();
    Mesh.InvalidateCachedBounds();
    Mesh.UpdateBounds();
    Mesh.UpdateMorphMaterialUsageOnProxy();
    Mesh.ForceMotionVector();
    Mesh.MarkRenderDynamicDataDirty();
    Mesh.RefreshFollowerComponents();
}

inline FString ApplyPose(AActor* Character, const FString& PoseJson)
{
    if (!IsValid(Character) || !Character->HasAnyFlags(RF_Transient))
        return TEXT("Live pose requires the transient preview character.");
    TSharedPtr<FJsonObject> Root;
    if (PoseJson.Len() > 2 * 1024 * 1024 || !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(PoseJson), Root) || !Root)
        return TEXT("Invalid live pose JSON.");

    USkeletalMeshComponent* Face = nullptr;
    USkeletalMeshComponent* Body = nullptr;
    for (auto* Mesh : TInlineComponentArray<USkeletalMeshComponent*>(Character))
    {
        if (Mesh->GetFName() == TEXT("Face"))
            Face = Mesh;
        else if (Mesh->GetFName() == TEXT("Body"))
            Body = Mesh;
    }
    if (!Face || !Body)
        return TEXT("Live pose requires the assembled face and body.");

    FLiveMeshPose FacePose;
    FLiveMeshPose BodyPose;
    FString Error = ReadMeshPose(*Root, TEXT("face"), *Face, FacePose);
    if (!Error.IsEmpty())
        return Error;
    Error = ReadMeshPose(*Root, TEXT("body"), *Body, BodyPose);
    if (!Error.IsEmpty())
        return Error;

    static FMapHistory FaceMaps;
    static FMapHistory BodyMaps;
    PresentPose(*Body, MoveTemp(BodyPose), BodyMaps);
    PresentPose(*Face, MoveTemp(FacePose), FaceMaps);
    return {};
}
}
