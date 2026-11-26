#include "HumanDuckOfflineCloth.h"

#include "Algo/Compare.h"
#include "AnimationRuntime.h"
#include "AssetCompilingManager.h"
#include "Chaos/CollectionPropertyFacade.h"
#include "ChaosClothAsset/ClothAsset.h"
#include "ChaosClothAsset/CollectionClothFacade.h"
#include "Engine/SkeletalMesh.h"
#include "MeshDescription.h"
#include "PhysicsEngine/PhysicsAsset.h"
#include "PhysicsEngine/SkeletalBodySetup.h"
#include "Rendering/SkeletalMeshRenderData.h"
#include "UObject/StrongObjectPtr.h"

namespace
{
constexpr float BodyToleranceCm = .05f;

bool MatchAuthoredBody(USkeletalMesh& Body, USkeletalMesh& Authored, float& MaxDelta, FString& Error)
{
    const FMeshDescription* Fitted = Body.GetMeshDescription(0);
    const FMeshDescription* Reference = Authored.GetMeshDescription(0);
    if (!Fitted || !Reference || Reference->Vertices().Num() != Fitted->Vertices().Num() ||
        Reference->Triangles().Num() != Fitted->Triangles().Num())
    {
        Error = TEXT("The authored Cloth reference and fitted body must have matching indexed LOD0 meshes.");
        return false;
    }
    for (const FVertexID Vertex : Reference->Vertices().GetElementIDs())
    {
        if (!Fitted->Vertices().IsValid(Vertex))
        {
            Error = TEXT("The authored Cloth reference uses a different body vertex order.");
            return false;
        }
        const float Delta = FVector3f::Distance(Reference->GetVertexPosition(Vertex), Fitted->GetVertexPosition(Vertex));
        if (!FMath::IsFinite(Delta))
        {
            Error = TEXT("The authored Cloth reference or fitted body has invalid vertex coordinates.");
            return false;
        }
        MaxDelta = FMath::Max(MaxDelta, Delta);
    }
    if (MaxDelta > BodyToleranceCm)
    {
        Error = FString::Printf(TEXT("The authored Cloth reference does not match this fitted body (maximum LOD0 difference %.4f cm). Author the cloth for this body mesh."), MaxDelta);
        return false;
    }
    for (const FTriangleID Triangle : Reference->Triangles().GetElementIDs())
    {
        if (!Fitted->Triangles().IsValid(Triangle) ||
            !Algo::Compare(Reference->GetTriangleVertices(Triangle), Fitted->GetTriangleVertices(Triangle)))
        {
            Error = TEXT("The authored Cloth reference uses different indexed body triangles.");
            return false;
        }
    }
    return true;
}

bool ReadMotionWeights(const TSharedRef<const FManagedArrayCollection>& Collection,
    const UE::Chaos::ClothAsset::FCollectionClothConstFacade& Facade, int32& Pinned, int32& Moving, FString& Error)
{
    const ::Chaos::Softs::FCollectionPropertyConstFacade Properties(Collection);
    const FName Property(TEXT("MaxDistance"));
    const int32 Count = Facade.GetNumSimVertices3D();
    if (!Properties.IsEnabled(Property))
    {
        Error = TEXT("The authored Cloth needs an enabled MaxDistance setup with pinned and movable vertices.");
        return false;
    }
    const FVector2f Range = Properties.GetWeightedFloatValue(Property);
    const FName WeightMap(*Properties.GetStringValue(Property, Property.ToString()));
    const TConstArrayView<float> Weights = Facade.GetWeightMap(WeightMap);
    if (Weights.Num() != Count || !FMath::IsFinite(Range.X) || !FMath::IsFinite(Range.Y))
    {
        Error = TEXT("The authored Cloth MaxDistance map does not match its LOD0 simulation vertices.");
        return false;
    }
    for (float Weight : Weights)
    {
        const float Distance = FMath::Lerp(Range.X, Range.Y, Weight);
        if (!FMath::IsFinite(Distance) || Weight < 0.f || Weight > 1.f || Distance < 0.f)
        {
            Error = TEXT("The authored Cloth MaxDistance map contains an invalid distance.");
            return false;
        }
        if (Distance <= KINDA_SMALL_NUMBER)
            ++Pinned;
        else
            ++Moving;
    }
    if (Pinned == 0 || Moving == 0)
    {
        Error = TEXT("The authored Cloth must include both pinned and movable LOD0 simulation vertices.");
        return false;
    }
    return true;
}

class FCompatibleBones
{
public:
    FCompatibleBones(const FReferenceSkeleton& InCloth, const FReferenceSkeleton& InBody, FString& InError)
        : Cloth(InCloth), Body(InBody), Error(InError) {}

    bool Check(int32 Index)
    {
        if (Checked.Contains(Index))
            return true;
        if (!Cloth.IsValidIndex(Index))
        {
            Error = TEXT("The authored Cloth contains a skin or collider joint outside its reference skeleton.");
            return false;
        }
        const FName Name = Cloth.GetBoneName(Index);
        const int32 BodyIndex = Body.FindBoneIndex(Name);
        if (BodyIndex == INDEX_NONE)
        {
            Error = FString::Printf(TEXT("The authored Cloth joint %s is missing from the fitted body skeleton."), *Name.ToString());
            return false;
        }
        const FTransform ClothRest = FAnimationRuntime::GetComponentSpaceTransformRefPose(Cloth, Index);
        const FTransform BodyRest = FAnimationRuntime::GetComponentSpaceTransformRefPose(Body, BodyIndex);
        if (ClothRest.ContainsNaN() || BodyRest.ContainsNaN() ||
            FVector::Distance(ClothRest.GetLocation(), BodyRest.GetLocation()) > BodyToleranceCm ||
            ClothRest.GetRotation().AngularDistance(BodyRest.GetRotation()) > FMath::DegreesToRadians(.25) ||
            !ClothRest.GetScale3D().Equals(BodyRest.GetScale3D(), .001))
        {
            Error = FString::Printf(TEXT("The authored Cloth joint %s has a different rest transform from the fitted body."), *Name.ToString());
            return false;
        }
        Checked.Add(Index);
        return true;
    }

    bool CheckSkin(TConstArrayView<TArray<int32>> Indices, TConstArrayView<TArray<float>> Weights, int32 VertexCount)
    {
        if (Indices.Num() != VertexCount || Weights.Num() != VertexCount)
        {
            Error = TEXT("The authored Cloth skin weights do not cover its mesh vertices.");
            return false;
        }
        for (int32 Vertex = 0; Vertex < VertexCount; ++Vertex)
        {
            if (Indices[Vertex].Num() != Weights[Vertex].Num())
            {
                Error = TEXT("The authored Cloth has mismatched skin weight and joint arrays.");
                return false;
            }
            float TotalWeight = 0.f;
            for (int32 Influence = 0; Influence < Indices[Vertex].Num(); ++Influence)
            {
                const float Weight = Weights[Vertex][Influence];
                if (!FMath::IsFinite(Weight) || Weight < 0.f)
                {
                    Error = TEXT("The authored Cloth has an invalid skin influence.");
                    return false;
                }
                if (Weight > 0.f && !Check(Indices[Vertex][Influence]))
                    return false;
                TotalWeight += Weight;
            }
            if (!FMath::IsNearlyEqual(TotalWeight, 1.f, .01f))
            {
                Error = TEXT("The authored Cloth has a vertex without normalized skin weights.");
                return false;
            }
        }
        return true;
    }

    int32 Count() const { return Checked.Num(); }

private:
    const FReferenceSkeleton& Cloth;
    const FReferenceSkeleton& Body;
    FString& Error;
    TSet<int32> Checked;
};
}

bool ValidateHumanDuckNativeCloth(UChaosClothAsset& Cloth, USkeletalMesh& Body, TArray<FString>& Report, FString& Error)
{
    FAssetCompilingManager::Get().FinishCompilationForObjects({ &Cloth, &Body });
    const auto& Collections = static_cast<const UChaosClothAsset&>(Cloth).GetClothCollections();
    const FSkeletalMeshRenderData* RenderData = Cloth.GetResourceForRendering();
    if (!Cloth.HasValidClothSimulationModels() || Cloth.GetLODNum() == 0 || Collections.IsEmpty() || !RenderData ||
        RenderData->LODRenderData.IsEmpty() || RenderData->LODRenderData[0].GetNumVertices() == 0)
    {
        Error = TEXT("The local Chaos Cloth Asset has no built simulation model or render mesh.");
        return false;
    }
    const UE::Chaos::ClothAsset::FCollectionClothConstFacade Base(Collections[0]);
    if (!Base.HasValidData())
    {
        Error = TEXT("The local Chaos Cloth Asset needs both simulation and render geometry in LOD0.");
        return false;
    }
    TStrongObjectPtr<USkeletalMesh> AuthoredBody(Cast<USkeletalMesh>(Base.GetSkeletalMeshSoftObjectPathName().TryLoad()));
    if (!AuthoredBody.IsValid())
    {
        Error = TEXT("The local Chaos Cloth Asset must reference the skeletal body mesh it was authored for.");
        return false;
    }
    float MaxDelta = 0.f;
    if (!MatchAuthoredBody(Body, *AuthoredBody.Get(), MaxDelta, Error))
        return false;
    int32 Pinned = 0, Moving = 0;
    if (!ReadMotionWeights(Collections[0], Base, Pinned, Moving, Error))
        return false;

    const FReferenceSkeleton& ClothSkeleton = Cloth.GetRefSkeleton();
    FCompatibleBones Bones(ClothSkeleton, Body.GetRefSkeleton(), Error);
    for (const auto& Collection : Collections)
    {
        const UE::Chaos::ClothAsset::FCollectionClothConstFacade Lod(Collection);
        if (!Lod.IsValid())
        {
            Error = TEXT("The authored Cloth contains an invalid LOD collection.");
            return false;
        }
        if (!Bones.CheckSkin(Lod.GetSimBoneIndices(), Lod.GetSimBoneWeights(), Lod.GetNumSimVertices3D()) ||
            !Bones.CheckSkin(Lod.GetRenderBoneIndices(), Lod.GetRenderBoneWeights(), Lod.GetNumRenderVertices()))
            return false;
    }
    const UPhysicsAsset* Physics = Cloth.GetPhysicsAsset();
    int32 PrimitiveCount = 0;
    if (Physics)
    {
        for (const USkeletalBodySetup* Setup : Physics->SkeletalBodySetups)
        {
            if (!Setup)
                continue;
            const FKAggregateGeom& Shapes = Setup->AggGeom;
            const int32 Supported = Shapes.SphereElems.Num() + Shapes.SphylElems.Num() + Shapes.TaperedCapsuleElems.Num() +
                Shapes.BoxElems.Num() + Shapes.ConvexElems.Num();
            if (Supported == 0)
                continue;
            if (!Bones.Check(ClothSkeleton.FindBoneIndex(Setup->BoneName)))
                return false;
            PrimitiveCount += Supported;
        }
    }
    if (PrimitiveCount == 0)
    {
        Error = TEXT("The authored Cloth needs a local Physics Asset with a supported collision shape bound to its skeleton.");
        return false;
    }

    Report.Add(FString::Printf(TEXT("NativeCloth.Asset=%s"), *Cloth.GetPathName()));
    Report.Add(FString::Printf(TEXT("NativeCloth.BodyReference=%s; MaxLod0DeltaCm=%.4f; MatchedBones=%d"),
        *AuthoredBody->GetPathName(), MaxDelta, Bones.Count()));
    Report.Add(FString::Printf(TEXT("NativeCloth.Simulation=LOD0Pinned:%d,LOD0Moving:%d,LODs:%d"), Pinned, Moving, Cloth.GetLODNum()));
    Report.Add(FString::Printf(TEXT("NativeCloth.PhysicsAsset=%s; ColliderPrimitives=%d"), *Physics->GetPathName(), PrimitiveCount));
    return true;
}
