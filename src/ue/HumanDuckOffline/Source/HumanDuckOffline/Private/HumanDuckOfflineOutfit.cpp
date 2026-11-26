#include "HumanDuckOfflineOutfit.h"
#include "HumanDuckOfflineOutfitPalette.h"
#include "HumanDuckOutfitUvAlignment.h"

#include "AssetCompilingManager.h"
#include "AssetRegistry/AssetRegistryModule.h"
#include "Chaos/CollectionPropertyFacade.h"
#include "ChaosClothAsset/ClothCollectionGroup.h"
#include "ChaosClothAsset/ClothGeometryTools.h"
#include "ChaosClothAsset/CollectionClothFacade.h"
#include "ChaosOutfitAsset/BodyUserData.h"
#include "ChaosOutfitAsset/CollectionOutfitFacade.h"
#include "ChaosOutfitAsset/OutfitAsset.h"
#include "Dataflow/DataflowInstance.h"
#include "Dataflow/DataflowGraph.h"
#include "Dataflow/DataflowObject.h"
#include "Dataflow/DataflowObjectInterface.h"
#include "Dataflow/DataflowTerminalNode.h"
#include "DNA.h"
#include "DNAUtils.h"
#include "Engine/SkeletalMesh.h"
#include "Engine/Texture.h"
#include "GeometryCollection/ManagedArray.h"
#include "GeometryCollection/ManagedArrayCollection.h"
#include "MeshDescription.h"
#include "Materials/MaterialInstanceConstant.h"
#include "MetaHumanCharacter.h"
#include "MetaHumanCharacterBodyIdentity.h"
#include "MetaHumanCharacterEditorSubsystem.h"
#include "MetaHumanCharacterIdentity.h"
#include "MetaHumanCommonDataUtils.h"
#include "Misc/Crc.h"
#include "Misc/PackageName.h"
#include "Misc/ScopeExit.h"
#include "Modules/ModuleManager.h"
#include "PhysicsEngine/PhysicsAsset.h"
#include "Rendering/SkeletalMeshRenderData.h"
#include "SkelMeshDNAUtils.h"
#include "Subsystem/MetaHumanCharacterBuild.h"
#include "UObject/Package.h"
#include "Util/SizedDisjointSet.h"

namespace
{
using UE::Chaos::OutfitAsset::FCollectionOutfitConstFacade;

constexpr TCHAR ResizeGraphPath[] = TEXT("/ChaosOutfitAsset/ResizeOutfitTemplate.ResizeOutfitTemplate");
constexpr TCHAR FittedMeshName[] = TEXT("SK_WardrobeNativeOutfit");
constexpr TCHAR NormalizeSkinWeights[] = TEXT("NormalizeSkinWeights");
const FName RenderVertices(TEXT("RenderVertices"));
const FName SimVertices3D(TEXT("SimVertices3D"));
const FName RenderFaces(TEXT("RenderFaces"));
const FName RenderPosition(TEXT("RenderPosition"));
const FName RenderIndices(TEXT("RenderIndices"));

class FAssemblyOutfitContext final : public UE::Dataflow::FEngineContext
{
    using FBase = UE::Dataflow::FEngineContext;

public:
    FAssemblyOutfitContext(UChaosOutfitAsset& Outfit, const FString& InFolder, bool bInTransient)
        : FBase(&Outfit), Folder(InFolder), bTransient(bInTransient) {}

    UObject* AddAsset(const FString&, const UClass* AssetClass) override
    {
        if (AssetClass != UMaterialInstanceConstant::StaticClass())
            return nullptr;
        if (bTransient)
        {
            auto* Material = NewObject<UMaterialInstanceConstant>(GetTransientPackage(), NAME_None, RF_Transient);
            PendingMaterials.Emplace(Material->GetPathName(), TStrongObjectPtr<UMaterialInstanceConstant>(Material));
            return Material;
        }
        FString Package;
        do
        {
            Package = Folder / FString::Printf(TEXT("MI_WardrobeNativeOutfitUV_%02d"), ++NextMaterial);
        } while (FindPackage(nullptr, *Package) || FPackageName::DoesPackageExist(Package));
        return FBase::AddAsset(Package, AssetClass);
    }

    UObject* CommitAsset(const FString& TransientPath) override
    {
        if (auto* Existing = MaterialsBySource.Find(TransientPath))
            return *Existing;
        UMaterialInstanceConstant* Material = nullptr;
        if (bTransient)
        {
            if (auto* Pending = PendingMaterials.Find(TransientPath))
                Material = Pending->Get();
        }
        else
            Material = Cast<UMaterialInstanceConstant>(FBase::CommitAsset(TransientPath));
        if (Material)
        {
            Materials.Emplace(Material);
            MaterialsBySource.Add(TransientPath, Material);
        }
        return Material;
    }

    ~FAssemblyOutfitContext() override
    {
        if (bTransient)
            return;
        for (const auto& Material : Materials)
        {
            FAssetRegistryModule::AssetDeleted(Material.Get());
            Material->ClearFlags(RF_Public | RF_Standalone);
            Material->GetOutermost()->SetDirtyFlag(false);
        }
    }

    TArray<TStrongObjectPtr<UMaterialInstanceConstant>> Materials;

private:
    const FString& Folder;
    bool bTransient;
    int32 NextMaterial = 0;
    TMap<FString, TStrongObjectPtr<UMaterialInstanceConstant>> PendingMaterials;
    TMap<FString, UMaterialInstanceConstant*> MaterialsBySource;
};

bool EvaluateResizeGraph(const UDataflow& Graph, UChaosOutfitAsset& Outfit, FAssemblyOutfitContext& Context,
    const FHumanDuckOutfitUvAlignmentResult* UvAlignment)
{
    if (!Graph.Dataflow)
        return false;
    bool bEvaluated = false;
    // This is the installed UpdateOwnerAsset(true) terminal traversal with an assembly-local asset store.
    for (const auto& Node : Graph.Dataflow->GetFilteredNodes(FDataflowTerminalNode::StaticType()))
    {
        if (const auto* Terminal = Node ? Node->AsType<const FDataflowTerminalNode>() : nullptr)
        {
            Terminal->Evaluate(Context);
            if (Terminal->IsActive())
            {
                if (UvAlignment)
                {
                    // The stock terminal pulls Outfit in SetAssetValue. Resolve it before building the transient owner.
                    const FDataflowInput* Input = Terminal->FindInput(FName(TEXT("Outfit")));
                    if (!Input || !Input->GetConnection())
                        return false;
                    Input->PullValue(Context);
                    if (!UvAlignment->Error.IsEmpty())
                        return false;
                }
                Terminal->SetAssetValue(&Outfit, Context);
                if (UvAlignment && !UvAlignment->Error.IsEmpty())
                    return false;
                bEvaluated = true;
            }
        }
    }
    return bEvaluated;
}

bool ReadPreviewMeasurements(const TSharedRef<IDNAReader>& FaceDNA, const TSharedRef<IDNAReader>& BodyDNA,
    TMap<FString, float>& Measurements)
{
    FString FaceModel, BodyModel, LegacyBodies;
    if (!FPackageName::TryConvertLongPackageNameToFilename(FStringView(TEXT("/MetaHumanCharacter/Face/IdentityTemplate")), FaceModel) ||
        !FPackageName::TryConvertLongPackageNameToFilename(FStringView(TEXT("/MetaHumanCharacter/Body/IdentityTemplate")), BodyModel) ||
        !FPackageName::TryConvertLongPackageNameToFilename(FStringView(TEXT("/MetaHumanCharacter/Optional/Body/FixedCompatibility")), LegacyBodies))
        return false;
    const auto Archetype = ReadDNAAssetFromFile(FMetaHumanCommonDataUtils::GetArchetypeDNAPath(EMetaHumanImportDNAType::Face),
        GetTransientPackage());
    if (!Archetype || !Archetype->GetDNAReader())
        return false;
    const auto FaceIdentity = MakeShared<FMetaHumanCharacterIdentity>();
    FMetaHumanCharacterBodyIdentity BodyIdentity;
    if (!FaceIdentity->Init(FaceModel, BodyModel, Archetype->GetDNAReader()->Unwrap(), EMetaHumanCharacterOrientation::Y_UP) ||
        !BodyIdentity.Init(BodyModel, LegacyBodies, FaceIdentity))
        return false;
    const auto State = BodyIdentity.CreateState();
    if (!State)
        return false;
    State->GetMeasurementsForFaceAndBody(FaceDNA, BodyDNA, Measurements);
    return true;
}

bool ReadAssemblyMeasurements(UMetaHumanCharacter& Character, const TSharedRef<IDNAReader>& FaceDNA,
    const TSharedRef<IDNAReader>& BodyDNA, TMap<FString, float>& Measurements, FString& Error)
{
    UMetaHumanCharacterEditorSubsystem* Editor = UMetaHumanCharacterEditorSubsystem::Get();
    if (!Editor)
    {
        Error = TEXT("Could not open the MetaHuman editor state for outfit measurements.");
        return false;
    }

    const bool bAlreadyEditing = Editor->IsObjectAddedForEditing(&Character);
    if (!bAlreadyEditing && !Editor->TryAddObjectToEdit(&Character))
    {
        Error = TEXT("Could not open the MetaHuman state for outfit measurements. Select a valid source size explicitly.");
        return false;
    }
    ON_SCOPE_EXIT
    {
        if (!bAlreadyEditing)
            Editor->RemoveObjectToEdit(&Character);
    };

    Editor->GetBodyState(&Character)->GetMeasurementsForFaceAndBody(FaceDNA, BodyDNA, Measurements);
    return true;
}

bool ReadMeasurements(UMetaHumanCharacter& Character, USkeletalMesh& Face, USkeletalMesh& Body,
    TMap<FString, float>& Measurements, FString& Error, bool bPreview)
{
    const TSharedPtr<IDNAReader> FaceDNA = USkelMeshDNAUtils::GetDNAReader(&Face);
    const TSharedPtr<IDNAReader> BodyDNA = USkelMeshDNAUtils::GetDNAReader(&Body);
    if (!FaceDNA || !BodyDNA)
    {
        Error = TEXT("Outfit automatic sizing requires the fitted face and body DNA readers.");
        return false;
    }
    if (bPreview)
    {
        if (!ReadPreviewMeasurements(FaceDNA.ToSharedRef(), BodyDNA.ToSharedRef(), Measurements))
        {
            Error = TEXT("The installed MetaHuman body measurement model could not be loaded.");
            return false;
        }
    }
    else if (!ReadAssemblyMeasurements(Character, FaceDNA.ToSharedRef(), BodyDNA.ToSharedRef(), Measurements, Error))
        return false;
    const auto IsPositive = [&Measurements](const TCHAR* Key)
    {
        const float Value = Measurements.FindRef(Key);
        return FMath::IsFinite(Value) && Value > 0.0f;
    };
    if (!IsPositive(TEXT("Hip")) || (!IsPositive(TEXT("Bust")) && !IsPositive(TEXT("Chest"))) ||
        !IsPositive(TEXT("Underbust")) || !IsPositive(TEXT("Waist")) || !IsPositive(TEXT("Neck to Waist")) ||
        !IsPositive(TEXT("Rise")) || !IsPositive(TEXT("Inseam")))
    {
        Error = TEXT("Fitted DNA did not produce every valid outfit measurement. Select a valid source size explicitly.");
        return false;
    }
    return true;
}

bool SameIndexedTriangles(const FMeshDescription& Target, const FMeshDescription& Reference)
{
    if (Target.Vertices().Num() != Reference.Vertices().Num() ||
        Target.Triangles().Num() != Reference.Triangles().Num() ||
        Target.Vertices().GetArraySize() != Reference.Vertices().GetArraySize())
        return false;

    const auto TriangleKeys = [](const FMeshDescription& Mesh)
    {
        TArray<FIntVector> Keys;
        Keys.Reserve(Mesh.Triangles().Num());
        for (const FTriangleID Triangle : Mesh.Triangles().GetElementIDs())
        {
            const TArrayView<const FVertexID> Vertices = Mesh.GetTriangleVertices(Triangle);
            const int32 A = Vertices[0].GetValue();
            const int32 B = Vertices[1].GetValue();
            const int32 C = Vertices[2].GetValue();
            const int32 Min = FMath::Min3(A, B, C);
            const int32 Max = FMath::Max3(A, B, C);
            Keys.Emplace(Min, A + B + C - Min - Max, Max);
        }
        Keys.Sort([](const FIntVector& A, const FIntVector& B)
        {
            if (A.X != B.X)
                return A.X < B.X;
            if (A.Y != B.Y)
                return A.Y < B.Y;
            return A.Z < B.Z;
        });
        return Keys;
    };
    return TriangleKeys(Target) == TriangleKeys(Reference);
}

struct FResizeSamples
{
    TArray<FVector3f> Source;
    TArray<FVector3f> Target;
    bool bAllTrianglesIdentical = true;
};

int32 SharedNeighbors(const FMeshDescription& A, const FMeshDescription& B, FVertexID Vertex)
{
    TArray<FVertexID, TInlineAllocator<12>> Neighbors;
    for (const FEdgeID Edge : A.GetVertexConnectedEdgeIDs(Vertex))
    {
        const TArrayView<const FVertexID> Endpoints = A.GetEdgeVertices(Edge);
        Neighbors.Add(Endpoints[0] == Vertex ? Endpoints[1] : Endpoints[0]);
    }
    int32 Shared = 0;
    for (const FEdgeID Edge : B.GetVertexConnectedEdgeIDs(Vertex))
    {
        const TArrayView<const FVertexID> Endpoints = B.GetEdgeVertices(Edge);
        Shared += Neighbors.Contains(Endpoints[0] == Vertex ? Endpoints[1] : Endpoints[0]);
    }
    return Shared;
}

bool ValidateFitReference(USkeletalMesh& Target, const FCollectionOutfitConstFacade& Source,
    int32 SizeIndex, FResizeSamples& ResizeSamples, FString& Error)
{
    const FMeshDescription* TargetMesh = Target.GetMeshDescription(0);
    const TConstArrayView<FSoftObjectPath> References = Source.GetBodySizeBodyPartsSkeletalMeshPaths(SizeIndex);
    const FCollectionOutfitConstFacade::FRBFInterpolationDataWrapper Data = Source.GetBodySizeInterpolationData(SizeIndex);
    if (!TargetMesh || References.IsEmpty() || Data.SampleIndices.Num() != References.Num() ||
        Data.SampleRestPositions.Num() != References.Num())
    {
        Error = TEXT("The outfit size has no usable reference mesh and resize samples.");
        return false;
    }

    for (int32 PartIndex = 0; PartIndex < References.Num(); ++PartIndex)
    {
        USkeletalMesh* Reference = Cast<USkeletalMesh>(References[PartIndex].TryLoad());
        const FMeshDescription* ReferenceMesh = Reference ? Reference->GetMeshDescription(0) : nullptr;
        const TArray<int32>& Samples = Data.SampleIndices[PartIndex];
        if (!ReferenceMesh || TargetMesh->Vertices().Num() != ReferenceMesh->Vertices().Num() ||
            TargetMesh->Triangles().Num() != ReferenceMesh->Triangles().Num())
        {
            Error = FString::Printf(TEXT("The combined fitted character does not share the indexed LOD0 topology of outfit reference %s (target %d vertices/%d triangles, reference %d/%d)."),
                *References[PartIndex].ToString(), TargetMesh->Vertices().Num(), TargetMesh->Triangles().Num(),
                ReferenceMesh ? ReferenceMesh->Vertices().Num() : 0, ReferenceMesh ? ReferenceMesh->Triangles().Num() : 0);
            return false;
        }
        if (Samples.IsEmpty() || Samples.Num() != Data.SampleRestPositions[PartIndex].Num())
        {
            Error = FString::Printf(TEXT("Outfit reference %s has incomplete resize samples."), *References[PartIndex].ToString());
            return false;
        }
        const bool bSameTriangles = SameIndexedTriangles(*TargetMesh, *ReferenceMesh);
        ResizeSamples.bAllTrianglesIdentical &= bSameTriangles;
        int32 UnsupportedSamples = 0;
        float SourceRestMax = 0.0f;
        float TargetSampleMax = 0.0f;
        for (int32 SampleIndex = 0; SampleIndex < Samples.Num(); ++SampleIndex)
        {
            const FVertexID Sample(Samples[SampleIndex]);
            if (!TargetMesh->Vertices().IsValid(Sample) || !ReferenceMesh->Vertices().IsValid(Sample))
            {
                Error = FString::Printf(TEXT("Outfit reference %s uses a resize sample outside the target mesh."), *References[PartIndex].ToString());
                return false;
            }
            const FVector3f SourcePosition = ReferenceMesh->GetVertexPosition(Sample);
            const FVector3f TargetPosition = TargetMesh->GetVertexPosition(Sample);
            SourceRestMax = FMath::Max(SourceRestMax,
                FVector3f::Distance(SourcePosition, Data.SampleRestPositions[PartIndex][SampleIndex]));
            TargetSampleMax = FMath::Max(TargetSampleMax, FVector3f::Distance(SourcePosition, TargetPosition));
            if (!bSameTriangles && SharedNeighbors(*TargetMesh, *ReferenceMesh, Sample) < 2)
                ++UnsupportedSamples;
            ResizeSamples.Source.Add(SourcePosition);
            ResizeSamples.Target.Add(TargetPosition);
        }
        // The graph samples raw vertex IDs. Alternate triangulation may change edges away from a sample.
        // A matching reference rest position and a shared local neighborhood verify the consumed indices.
        if (UnsupportedSamples != 0 || SourceRestMax > 0.05f)
        {
            Error = FString::Printf(TEXT("Could not verify the raw LOD0 resize sample order for %s (%d/%d samples have different neighborhoods; max reference/rest %.4f cm; max target/reference %.4f cm)."),
                *References[PartIndex].ToString(), UnsupportedSamples, Samples.Num(), SourceRestMax, TargetSampleMax);
            return false;
        }
    }
    return true;
}

bool HasHammerSeeds(const FManagedArrayCollection& Collection, FName Group, TConstArrayView<float> Weights, float Threshold)
{
    const bool bRender = Group == RenderVertices;
    const auto* Triangles = Collection.FindAttribute<FIntVector>(bRender ? RenderIndices : FName(TEXT("SimIndices3D")),
        bRender ? RenderFaces : FName(TEXT("SimFaces")));
    if (!Triangles)
        return false;
    for (const FIntVector& Triangle : Triangles->GetConstArray())
    {
        int32 Selected = 0;
        bool bValid = true;
        for (int32 Corner = 0; Corner < 3; ++Corner)
        {
            const int32 Vertex = Triangle[Corner];
            if (!Weights.IsValidIndex(Vertex) || !FMath::IsFinite(Weights[Vertex]))
            {
                bValid = false;
                break;
            }
            Selected += Weights[Vertex] > Threshold;
        }
        if (bValid && Selected > 0 && Selected < 3)
            return true;
    }
    return false;
}

const TManagedArray<float>* FindSkinSelection(const TSharedRef<const FManagedArrayCollection>& Collection, FName Group, const TCHAR* Operation)
{
    const Chaos::Softs::FCollectionPropertyConstFacade Properties(Collection);
    if (!Properties.IsValid())
        return nullptr;
    const FName Property(*FString::Printf(TEXT("%s::%sSelection"), *Group.ToString(), Operation));
    const FString Selection = Properties.GetStringValue(Property);
    if (Selection.IsEmpty())
        return nullptr;
    const auto* Weights = Collection->FindAttribute<float>(FName(*Selection), Group);
    return Weights && Weights->Num() == Collection->NumElements(Group) ? Weights : nullptr;
}

int32 CountSkinSelection(const UChaosOutfit& SelectedSource, const TCHAR* Operation, TOptional<float> HammerThreshold = {})
{
    int32 Total = 0;
    for (const auto& Collection : SelectedSource.GetClothCollections(0))
    {
        for (const FName Group : { RenderVertices, SimVertices3D })
        {
            const auto* Weights = FindSkinSelection(Collection, Group, Operation);
            if (!Weights)
                continue;
            if (HammerThreshold.IsSet() &&
                !HasHammerSeeds(*Collection, Group, Weights->GetConstArray(), HammerThreshold.GetValue()))
                continue;
            for (const float Weight : Weights->GetConstArray())
                Total += FMath::IsFinite(Weight) && Weight > HammerThreshold.Get(0.0f);
        }
    }
    return Total;
}

void ReportRawNormalizedSkin(const UChaosOutfit& Fitted, TArray<FString>& Report)
{
    const TPair<FName, FName> Groups[] = {
        {RenderVertices, TEXT("RenderBoneWeights")}, {SimVertices3D, TEXT("SimBoneWeights")}
    };
    for (const auto& Group : Groups)
    {
        int32 Count = 0;
        uint32 SelectedCrc = 0, OutsideCrc = 0;
        for (const auto& Collection : Fitted.GetClothCollections(0))
        {
            const auto* Weights = Collection->FindAttribute<TArray<float>>(Group.Value, Group.Key);
            if (!Weights)
                continue;
            const auto* Selection = FindSkinSelection(Collection, Group.Key, NormalizeSkinWeights);
            for (int32 Vertex = 0; Vertex < Weights->Num(); ++Vertex)
            {
                const bool bSelected = Selection && Vertex < Selection->Num() && FMath::IsFinite((*Selection)[Vertex]) && (*Selection)[Vertex] > 0.0f;
                const auto& Influence = (*Weights)[Vertex];
                Count += bSelected;
                uint32& Crc = bSelected ? SelectedCrc : OutsideCrc;
                if (!Influence.IsEmpty())
                    Crc = FCrc::MemCrc32(Influence.GetData(), Influence.Num() * sizeof(float), Crc);
            }
        }
        Report.Add(FString::Printf(TEXT("NativeOutfit.NormalizeRaw.%s=selected:%d,selected_crc:%08x,outside_crc:%08x"),
            *Group.Key.ToString(), Count, SelectedCrc, OutsideCrc));
    }
}

int32 CountCustomResizeVertices(const UChaosOutfit& SelectedSource)
{
    using namespace UE::Chaos::ClothAsset;
    int32 Total = 0;
    for (const auto& Collection : SelectedSource.GetClothCollections(0))
    {
        const FCollectionClothConstFacade Cloth(Collection);
        if (!Cloth.IsValid(EClothCollectionExtendedSchemas::Resizing))
            continue;

        const bool bSimulation = Cloth.HasValidSimulationData();
        if (!bSimulation && !Cloth.HasValidRenderData())
            continue;
        const auto Blend = bSimulation ? Cloth.GetSimCustomResizingBlend() : Cloth.GetRenderCustomResizingBlend();
        const FName Group = bSimulation ? ClothCollectionGroup::SimVertices3D : ClothCollectionGroup::RenderVertices;
        TSet<int32> Authored;
        for (const FString& Region : Cloth.GetCustomResizingRegionSet())
        {
            TSet<int32> Vertices;
            if (!FClothGeometryTools::ConvertSelectionToNewGroupType(Collection, FName(*Region), Group, Vertices))
                continue;
            for (const int32 Vertex : Vertices)
                if (Blend.IsValidIndex(Vertex) && FMath::IsFinite(Blend[Vertex]) && Blend[Vertex] > 0.0f)
                    Authored.Add(Vertex);
        }
        Total += Authored.Num();
    }
    return Total;
}

struct FUvResizeAuthoring
{
    int32 MaterialCount = 0;
    bool bValidTopology = true;
    bool bNeedsCornerAlignment = false;
};

bool InspectUvTopology(const UE::Chaos::ClothAsset::FCollectionClothConstFacade& Cloth, const TSet<int32>& Layers,
    bool& bNeedsCornerAlignment)
{
    const auto Positions = Cloth.GetRenderPosition();
    const auto UVs = Cloth.GetRenderUVs();
    TSet<FIntVector3> UniquePositions;
    for (const FVector3f& Position : Positions)
    {
        if (Position.ContainsNaN() || Position.GetAbsMax() > 100000.0f)
            return false;
        const FIntVector3 Key(FMath::RoundToInt(Position.X * 1000.0f),
            FMath::RoundToInt(Position.Y * 1000.0f), FMath::RoundToInt(Position.Z * 1000.0f));
        if (UniquePositions.Contains(Key))
            bNeedsCornerAlignment = true;
        UniquePositions.Add(Key);
    }
    const auto Triangles = Cloth.GetRenderIndices();
    UE::Geometry::FSizedDisjointSet Charts(bNeedsCornerAlignment ? 0 : Triangles.Num());
    TMap<FIntPoint, FIntPoint> Edges;
    int32 ChartCount = Triangles.Num();
    for (int32 Index = 0; Index < Triangles.Num(); ++Index)
    {
        const FIntVector3& Triangle = Triangles[Index];
        if (!Positions.IsValidIndex(Triangle.X) || !Positions.IsValidIndex(Triangle.Y) || !Positions.IsValidIndex(Triangle.Z) ||
            FVector3f::CrossProduct(Positions[Triangle.Y] - Positions[Triangle.X], Positions[Triangle.Z] - Positions[Triangle.X]).IsNearlyZero())
            return false;
        for (const int32 Layer : Layers)
        {
            if (!UVs[Triangle.X].IsValidIndex(Layer) || !UVs[Triangle.Y].IsValidIndex(Layer) || !UVs[Triangle.Z].IsValidIndex(Layer))
                return false;
            const FVector2f U = UVs[Triangle.Y][Layer] - UVs[Triangle.X][Layer];
            const FVector2f V = UVs[Triangle.Z][Layer] - UVs[Triangle.X][Layer];
            const float Area = U.X * V.Y - U.Y * V.X;
            if (!FMath::IsFinite(Area) || FMath::Abs(Area) <= UE_SMALL_NUMBER)
                return false;
        }
        if (!bNeedsCornerAlignment)
        {
            // Authored render UVs are per vertex. Only an edge shared by two triangles joins their charts.
            const int32 Vertices[]{ Triangle.X, Triangle.Y, Triangle.Z };
            for (int32 Corner = 0; Corner < UE_ARRAY_COUNT(Vertices); ++Corner)
            {
                const int32 A = Vertices[Corner], B = Vertices[(Corner + 1) % UE_ARRAY_COUNT(Vertices)];
                const FIntPoint Edge(FMath::Min(A, B), FMath::Max(A, B));
                if (FIntPoint* Existing = Edges.Find(Edge))
                {
                    if (Charts.Find(Index) != Charts.Find(Existing->X))
                    {
                        Charts.Union(Index, Existing->X);
                        --ChartCount;
                    }
                    bNeedsCornerAlignment |= ++Existing->Y > 2;
                }
                else
                    Edges.Add(Edge, FIntPoint(Index, 1));
            }
        }
    }
    bNeedsCornerAlignment |= ChartCount > 1;
    return true;
}

FUvResizeAuthoring ReadUvResizeAuthoring(const UChaosOutfit& Source, bool bCheckTopology)
{
    using namespace UE::Chaos::ClothAsset;
    constexpr TCHAR TextureSuffix[] = TEXT("Texture");
    TSet<const UMaterialInterface*> Eligible;
    FUvResizeAuthoring Result;
    for (const auto& Collection : Source.GetClothCollections(0))
    {
        const Chaos::Softs::FCollectionPropertyConstFacade Properties(Collection);
        const FCollectionClothConstFacade Cloth(Collection);
        if (!Properties.IsValid() || !Properties.GetValue(FName(TEXT("EnableUVResizing")), false) || !Cloth.HasValidRenderData())
            continue;
        int32 NumLayers = 0;
        for (const auto& VertexUvs : Cloth.GetRenderUVs())
            NumLayers = FMath::Max(NumLayers, VertexUvs.Num());
        if (NumLayers < 1 || NumLayers >= MAX_TEXCOORDS / 2)
            continue;
        TSet<int32> Layers;
        for (const FSoftObjectPath& Path : Cloth.GetRenderMaterialSoftObjectPathName())
        {
            const auto* Material = Cast<UMaterialInterface>(Path.TryLoad());
            if (!Material)
                continue;
            TArray<FMaterialParameterInfo> Textures;
            TArray<FGuid> Ids;
            Material->GetAllTextureParameterInfo(Textures, Ids);
            for (const FMaterialParameterInfo& Info : Textures)
            {
                const FString Name = Info.Name.ToString();
                if (!Name.EndsWith(TextureSuffix))
                    continue;
                UTexture* Texture = nullptr;
                float UvIndex = 0.0f;
                const FName UvParameter(*(Name.LeftChop(UE_ARRAY_COUNT(TextureSuffix) - 1) + TEXT("UVIndex")));
                if (Material->GetTextureParameterValue(Info, Texture) && Texture &&
                    Texture->GetTextureAddressX() == TA_Wrap && Texture->GetTextureAddressY() == TA_Wrap &&
                    Material->GetScalarParameterValue(UvParameter, UvIndex) && FMath::IsFinite(UvIndex) && UvIndex >= 0.0f && UvIndex < NumLayers)
                {
                    Eligible.Add(Material);
                    Layers.Add(int32(UvIndex));
                }
            }
        }
        if (bCheckTopology && !Layers.IsEmpty())
            Result.bValidTopology &= InspectUvTopology(Cloth, Layers, Result.bNeedsCornerAlignment);
    }
    Result.MaterialCount = Eligible.Num();
    return Result;
}

bool VerifyResize(const UChaosOutfit& SelectedSource, const UChaosOutfitAsset& Fitted,
    const FResizeSamples& Samples, FString& Report, FString& Error)
{
    if (!Fitted.GetOutfit())
    {
        Error = TEXT("The resize graph did not retain comparable source and fitted cloth geometry.");
        return false;
    }

    const auto Original = SelectedSource.GetClothCollections(0);
    const auto Resized = Fitted.GetOutfit()->GetClothCollections(0);
    if (Original.IsEmpty() || Original.Num() != Resized.Num())
    {
        Error = TEXT("The resize graph did not return the expected outfit pieces for the selected source size.");
        return false;
    }

    FBox3f OriginalBounds(ForceInit);
    FBox3f ResizedBounds(ForceInit);
    bool bIndexed = true;
    double SumSquared = 0;
    float MaxDelta = 0.0f;
    uint32 SourceCrc = 0;
    uint32 FittedCrc = 0;
    int32 SourceVertices = 0;
    int32 FittedVertices = 0;
    for (int32 Piece = 0; Piece < Original.Num(); ++Piece)
    {
        const auto* Before = Original[Piece]->FindAttribute<FVector3f>(RenderPosition, RenderVertices);
        const auto* After = Resized[Piece]->FindAttribute<FVector3f>(RenderPosition, RenderVertices);
        const auto* BeforeFaces = Original[Piece]->FindAttribute<FIntVector>(RenderIndices, RenderFaces);
        const auto* AfterFaces = Resized[Piece]->FindAttribute<FIntVector>(RenderIndices, RenderFaces);
        if (!Before || !After || Before->Num() == 0 || After->Num() == 0)
        {
            Error = TEXT("The resize graph did not return source and fitted render positions for every piece.");
            return false;
        }
        SourceVertices += Before->Num();
        FittedVertices += After->Num();
        SourceCrc = FCrc::MemCrc32(Before->GetConstArray().GetData(), Before->Num() * sizeof(FVector3f), SourceCrc);
        FittedCrc = FCrc::MemCrc32(After->GetConstArray().GetData(), After->Num() * sizeof(FVector3f), FittedCrc);
        for (const FVector3f& Position : Before->GetConstArray())
            OriginalBounds += Position;
        for (const FVector3f& Position : After->GetConstArray())
        {
            if (Position.ContainsNaN())
            {
                Error = TEXT("The resize graph produced non-finite garment positions.");
                return false;
            }
            ResizedBounds += Position;
        }
        bIndexed &= Before->Num() == After->Num() && BeforeFaces && AfterFaces &&
            BeforeFaces->GetConstArray() == AfterFaces->GetConstArray();
        if (bIndexed)
        {
            for (int32 Index = 0; Index < Before->Num(); ++Index)
            {
                const float Distance = FVector3f::Distance((*Before)[Index], (*After)[Index]);
                MaxDelta = FMath::Max(MaxDelta, Distance);
                SumSquared += double(Distance) * Distance;
            }
        }
    }

    const float BoundsDelta = FMath::Max((OriginalBounds.Min - ResizedBounds.Min).GetAbsMax(),
        (OriginalBounds.Max - ResizedBounds.Max).GetAbsMax());
    float TargetDelta = 0.0f;
    for (int32 Index = 0; Index < Samples.Source.Num(); ++Index)
    {
        const FVector3f Position = Samples.Source[Index];
        if (Position.Z >= OriginalBounds.Min.Z && Position.Z <= OriginalBounds.Max.Z)
            TargetDelta = FMath::Max(TargetDelta, FVector3f::Distance(Position, Samples.Target[Index]));
    }
    const float VerifiedDelta = bIndexed ? MaxDelta : BoundsDelta;
    if (TargetDelta > 0.5f && VerifiedDelta <= 0.01f)
    {
        Error = TEXT("The target differs from the selected source in the garment region, but the resize graph did not produce measurable fitted geometry.");
        return false;
    }
    Report = FString::Printf(TEXT("NativeOutfit.Geometry=SourceVertices:%d,FittedVertices:%d,SourceCRC:%08x,FittedCRC:%08x,TargetMaxDeltaCm:%.4f,BoundsDeltaCm:%.4f"),
        SourceVertices, FittedVertices, SourceCrc, FittedCrc, TargetDelta, BoundsDelta);
    if (bIndexed)
    {
        Report += FString::Printf(TEXT(",IndexedRmsDeltaCm:%.4f,IndexedMaxDeltaCm:%.4f"),
            FMath::Sqrt(SumSquared / SourceVertices), MaxDelta);
    }
    return true;
}

bool ValidateBakedMesh(const USkeletalMesh& Mesh, const USkeletalMesh& Body,
    int32& VertexCount, int32& SectionCount, FString& Error)
{
    const FSkeletalMeshRenderData* Render = Mesh.GetResourceForRendering();
    if (!Render || !Render->LODRenderData.IsValidIndex(0))
    {
        Error = TEXT("The fitted outfit did not produce a renderable skeletal mesh.");
        return false;
    }
    const FSkeletalMeshLODRenderData& Lod = Render->LODRenderData[0];
    VertexCount = Lod.GetNumVertices();
    SectionCount = Lod.RenderSections.Num();
    const FSkinWeightVertexBuffer* Weights = Lod.GetSkinWeightVertexBuffer();
    if (VertexCount == 0 || SectionCount == 0 || !Weights || Weights->GetNumVertices() != VertexCount)
    {
        Error = TEXT("The fitted outfit has missing render geometry or skin weights.");
        return false;
    }

    const FReferenceSkeleton& MeshBones = Mesh.GetRefSkeleton();
    const FReferenceSkeleton& BodyBones = Body.GetRefSkeleton();
    bool bHasBodyInfluences = false;
    for (const FSkelMeshRenderSection& Section : Lod.RenderSections)
    {
        for (const FBoneIndexType Index : Section.BoneMap)
        {
            const int32 BodyIndex = MeshBones.GetRefBoneInfo().IsValidIndex(Index)
                ? BodyBones.FindBoneIndex(MeshBones.GetBoneName(Index)) : INDEX_NONE;
            if (BodyIndex == INDEX_NONE)
            {
                Error = TEXT("The fitted outfit uses a bone absent from the actual fitted body.");
                return false;
            }
            bHasBodyInfluences |= BodyIndex > 0;
        }
    }
    if (!bHasBodyInfluences)
    {
        Error = TEXT("The fitted outfit has no articulated body influences.");
        return false;
    }
    return true;
}
}

bool BuildHumanDuckNativeOutfit(UMetaHumanCharacter& Character, USkeletalMesh& Face, USkeletalMesh& Body,
    const FString& Folder, UChaosOutfitAsset& Source, FName SourceSize, const FHumanDuckOutfitFitting& Fitting,
    const FHumanDuckOutfitPalette* Palette, FHumanDuckNativeOutfit& Result, FString& Error,
    bool bMeasureRecommendation, bool bTransient)
{
    Result = {};
    if (!Body.GetSkeleton() || !Body.HasMeshDescription(0) || !Face.HasMeshDescription(1))
    {
        Error = TEXT("Native outfit fitting needs mesh descriptions from fitted body LOD0 and face LOD1.");
        return false;
    }
    const FCollectionOutfitConstFacade SourceFacade(Source.GetOutfitCollection());
    if (!SourceFacade.IsValid() || SourceFacade.GetNumBodySizes() == 0)
    {
        Error = TEXT("The selected Chaos Outfit has no resizable source sizes.");
        return false;
    }
    const bool bAutomaticSize = SourceSize.IsNone();
    TMap<FString, float> Measurements;
    int32 AutomaticSize = INDEX_NONE;
    if (bAutomaticSize || bMeasureRecommendation)
    {
        FString MeasurementError;
        if (ReadMeasurements(Character, Face, Body, Measurements, MeasurementError, bMeasureRecommendation))
            AutomaticSize = SourceFacade.FindClosestBodySize(Measurements);
        else if (bAutomaticSize)
        {
            Error = MoveTemp(MeasurementError);
            return false;
        }
    }
    const int32 SizeIndex = bAutomaticSize ? AutomaticSize : SourceFacade.FindBodySize(SourceSize.ToString());
    if (SizeIndex == INDEX_NONE)
    {
        TArray<FString> Names;
        for (int32 Index = 0; Index < SourceFacade.GetNumBodySizes(); ++Index)
            Names.Add(SourceFacade.GetBodySizeName(Index));
        Error = FString::Printf(TEXT("Could not select a source size for %s. Available sizes: %s."),
            *Source.GetPathName(), *FString::Join(Names, TEXT(", ")));
        return false;
    }

    if (!Source.GetOutfit())
    {
        Error = TEXT("The selected Chaos Outfit has no editable source cloth geometry.");
        return false;
    }
    const FString& SelectedName = SourceFacade.GetBodySizeName(SizeIndex);
    TStrongObjectPtr<UChaosOutfit> SelectedSource(NewObject<UChaosOutfit>());
    SelectedSource->Append(*Source.GetOutfit(), SelectedName);
    TStrongObjectPtr<UDataflow> Graph(LoadObject<UDataflow>(nullptr, ResizeGraphPath));
    if (!Graph.IsValid())
    {
        Error = TEXT("The installed Chaos Outfit resize Dataflow could not be loaded.");
        return false;
    }
    TOptional<float> HammerThreshold;
    if (Fitting.HammerSkinWeights.IsSet())
    {
        const auto Threshold = Graph->Variables.GetValueFloat(TEXT("HammerSelectionThreshold"));
        if (!Threshold.HasValue() || !FMath::IsFinite(Threshold.GetValue()) ||
            Threshold.GetValue() < 0.0f || Threshold.GetValue() >= 1.0f)
        {
            Error = TEXT("The installed Chaos Outfit resize graph does not expose a valid HammerSelectionThreshold.");
            return false;
        }
        HammerThreshold = Threshold.GetValue();
    }
    TOptional<int32> ClampingNumber;
    if (Fitting.ClampSkinWeights.IsSet())
    {
        const auto Limit = Graph->Variables.GetValueInt32(TEXT("ClampingNumber"));
        if (!Limit.HasValue() || Limit.GetValue() < 1)
        {
            Error = TEXT("The installed Chaos Outfit resize graph does not expose a positive ClampingNumber.");
            return false;
        }
        ClampingNumber = Limit.GetValue();
    }
    struct FSkinCorrection
    {
        const TCHAR* Name;
        TOptional<bool> Override;
        TOptional<float> HammerThreshold;
        int32 AuthoredVertices = 0;
    };
    FSkinCorrection Corrections[] = {
        { TEXT("PruneSkinWeights"), Fitting.PruneSkinWeights, {} },
        { TEXT("RelaxSkinWeights"), Fitting.RelaxSkinWeights, {} },
        { TEXT("HammerSkinWeights"), Fitting.HammerSkinWeights, HammerThreshold },
        { TEXT("ClampSkinWeights"), Fitting.ClampSkinWeights, {} },
        { NormalizeSkinWeights, Fitting.NormalizeSkinWeights, {} },
    };
    for (FSkinCorrection& Correction : Corrections)
    {
        if (!Correction.Override.IsSet())
            continue;
        Correction.AuthoredVertices = CountSkinSelection(*SelectedSource.Get(), Correction.Name, Correction.HammerThreshold);
        if (Correction.AuthoredVertices == 0)
        {
            Error = Correction.HammerThreshold.IsSet()
                ? TEXT("The selected Outfit source size does not have a HammerSkinWeights selection with connected unselected neighbor seeds.")
                : FString::Printf(TEXT("The selected Outfit source size does not have an authored %s selection. Use the UE default or select a supported size."),
                    Correction.Name);
            return false;
        }
    }
    const int32 CustomResizeVertices = Fitting.CustomRegionResizing.IsSet() ? CountCustomResizeVertices(*SelectedSource.Get()) : 0;
    if (Fitting.CustomRegionResizing.IsSet() && CustomResizeVertices == 0)
    {
        Error = TEXT("The selected Outfit source size does not have an authored custom resizing region with a positive blend. Use the UE default or select a supported size.");
        return false;
    }
    const auto DefaultResizeUv = Graph->Variables.GetValueBool(TEXT("ResizeUVs"));
    const bool bResizeUv = Fitting.ResizeUVs.Get(DefaultResizeUv.HasValue() && DefaultResizeUv.GetValue());
    const FUvResizeAuthoring UvAuthoring = (bResizeUv || Fitting.ResizeUVs.IsSet())
        ? ReadUvResizeAuthoring(*SelectedSource.Get(), bResizeUv) : FUvResizeAuthoring{};
    if (Fitting.ResizeUVs.Get(false) && UvAuthoring.MaterialCount == 0)
    {
        Error = TEXT("The selected Outfit size does not enable UV resizing with a wrapped texture and matching UV index parameter.");
        return false;
    }
    if (!UvAuthoring.bValidTopology)
    {
        Error = TEXT("The selected Outfit has invalid or degenerate source geometry or UV triangles. Repair the source or turn Resize UVs off.");
        return false;
    }
    TSharedPtr<FHumanDuckOutfitUvAlignmentResult> UvAlignment;
    if (bResizeUv && UvAuthoring.MaterialCount > 0 && UvAuthoring.bNeedsCornerAlignment)
    {
        UvAlignment = MakeShared<FHumanDuckOutfitUvAlignmentResult>();
        UDataflow* Clone = CreateHumanDuckOutfitUvGraph(*Graph.Get(), UvAlignment.ToSharedRef());
        if (!Clone)
        {
            Error = UvAlignment->Error;
            return false;
        }
        Graph.Reset(Clone);
    }

    const FString MeshPackage = Folder / FittedMeshName;
    if (!bTransient && FPackageName::DoesPackageExist(MeshPackage))
    {
        Error = TEXT("The target folder already contains native outfit output assets.");
        return false;
    }

    TStrongObjectPtr<USkeletalMesh> Merged(FMetaHumanCharacterEditorBuild::MergeHeadAndBody_CreateTransient(
        &Face, &Body, GetTransientPackage(), ELodUpdateOption::LOD0Only));
    if (!Merged.IsValid())
    {
        Error = TEXT("UE could not merge the fitted body LOD0 and face LOD1 for outfit sizing.");
        return false;
    }
    FResizeSamples ResizeSamples;
    if (!ValidateFitReference(*Merged.Get(), SourceFacade, SizeIndex, ResizeSamples, Error))
        return false;

    if (bAutomaticSize)
    {
        auto* UserData = NewObject<UChaosOutfitAssetBodyUserData>(Merged.Get());
        UserData->Measurements = MoveTemp(Measurements);
        Merged->AddAssetUserData(UserData);
    }

    TStrongObjectPtr<UChaosOutfitAsset> Fitted(NewObject<UChaosOutfitAsset>(GetTransientPackage(), NAME_None, RF_Transient));
    Fitted->SetDataflow(Graph.Get());
    FDataflowInstance& Dataflow = Fitted->GetDataflowInstance();
    FDataflowVariableOverrides& Variables = Dataflow.GetVariableOverrides();
    if (!Variables.OverrideVariableObject(TEXT("TargetBody"), Merged.Get()) ||
        !Variables.OverrideVariableObject(TEXT("ResizableOutfit"), &Source) ||
        !Variables.OverrideVariableBool(TEXT("TransferSkinWeights"), true) ||
        !Variables.OverrideVariableBool(TEXT("GenerateLOD0Only"), true) ||
        !Variables.OverrideVariableBool(TEXT("StripSimMesh"), false) ||
        (!bAutomaticSize && !Variables.OverrideVariableName(TEXT("OverrideBodySizeName"), *SelectedName)))
    {
        Error = TEXT("The installed Chaos Outfit resize graph does not expose the expected fitting variables.");
        return false;
    }
    for (const FSkinCorrection& Correction : Corrections)
    {
        if (Correction.Override.IsSet() && !Variables.OverrideVariableBool(Correction.Name, Correction.Override.GetValue()))
        {
            Error = FString::Printf(TEXT("The installed Chaos Outfit resize graph does not expose %s as a boolean fitting variable."),
                Correction.Name);
            return false;
        }
    }
    if (Fitting.CustomRegionResizing.IsSet() &&
        !Variables.OverrideVariableBool(TEXT("CustomRegionResizing"), Fitting.CustomRegionResizing.GetValue()))
    {
        Error = TEXT("The installed Chaos Outfit resize graph does not expose CustomRegionResizing as a boolean fitting variable.");
        return false;
    }
    if (Fitting.ResizeUVs.IsSet() && !Variables.OverrideVariableBool(TEXT("ResizeUVs"), Fitting.ResizeUVs.GetValue()))
    {
        Error = TEXT("The installed Chaos Outfit resize graph does not expose ResizeUVs as a boolean fitting variable.");
        return false;
    }
    FAssemblyOutfitContext ResizeContext(*Fitted.Get(), Folder, bTransient);
    if (!EvaluateResizeGraph(*Graph.Get(), *Fitted.Get(), ResizeContext, UvAlignment.Get()))
    {
        Error = UvAlignment && !UvAlignment->Error.IsEmpty()
            ? FString(TEXT("Could not preserve the Outfit UV seams: ")) + UvAlignment->Error
            : TEXT("The Chaos Outfit resize Dataflow did not produce a fitted asset. See the UE log for node errors.");
        return false;
    }
    if (UvAlignment && UvAlignment->Charts == 0)
    {
        Error = TEXT("The Outfit resize graph did not produce a UV alignment for the selected source size.");
        return false;
    }
    if (Fitting.ResizeUVs.Get(false) && ResizeContext.Materials.IsEmpty())
    {
        Error = TEXT("The installed Outfit resize graph did not produce a UV-remapped material for the selected source size.");
        return false;
    }

    FAssetCompilingManager::Get().FinishAllCompilation();
    const UChaosClothAssetBase& Cloth = *Fitted.Get();
    const FCollectionOutfitConstFacade FittedFacade(Fitted->GetOutfitCollection());
    if (!FittedFacade.IsValid() || Cloth.GetNumClothSimulationModels() == 0)
    {
        Error = TEXT("The resize graph returned an empty outfit collection.");
        return false;
    }
    int32 CollectionRenderVertices = 0;
    int32 SimulationVertices = 0;
    int32 CollisionModels = 0;
    for (int32 ModelIndex = 0; ModelIndex < Cloth.GetNumClothSimulationModels(); ++ModelIndex)
    {
        const TArray<TSharedRef<const FManagedArrayCollection>>& Collections = Cloth.GetCollections(ModelIndex);
        if (!Collections.IsEmpty())
        {
            CollectionRenderVertices += Collections[0]->NumElements(RenderVertices);
            SimulationVertices += Collections[0]->NumElements(SimVertices3D);
        }
        const UPhysicsAsset* Physics = Cloth.GetPhysicsAssetForModel(ModelIndex);
        if (Physics && !Physics->SkeletalBodySetups.IsEmpty())
            ++CollisionModels;
    }
    if (CollectionRenderVertices == 0)
    {
        Error = TEXT("The fitted outfit collection contains no render vertices.");
        return false;
    }
    FString GeometryReport;
    if (!VerifyResize(*SelectedSource.Get(), *Fitted.Get(), ResizeSamples, GeometryReport, Error))
        return false;
    if (!FModuleManager::LoadModulePtr<IModuleInterface>(TEXT("ChaosClothAssetTools")))
    {
        Error = TEXT("The installed Chaos Cloth skeletal mesh converter could not be loaded.");
        return false;
    }
    TStrongObjectPtr<USkeletalMesh> Mesh(bTransient
        ? NewObject<USkeletalMesh>(GetTransientPackage(), NAME_None, RF_Transient)
        : NewObject<USkeletalMesh>(CreatePackage(*MeshPackage), FName(FittedMeshName), RF_Public | RF_Standalone));
    if (!Cloth.ExportToSkeletalMesh(*Mesh.Get()))
    {
        Error = TEXT("The fitted Chaos Outfit could not be converted to a skeletal mesh.");
        return false;
    }
    for (const auto& Material : ResizeContext.Materials)
    {
        if (!Mesh->GetMaterials().ContainsByPredicate([&](const FSkeletalMaterial& Slot) { return Slot.MaterialInterface == Material.Get(); }))
        {
            Error = TEXT("A generated Outfit UV material was not retained by the exported skeletal mesh.");
            return false;
        }
    }
    const int32 UvMaterialCount = ResizeContext.Materials.Num();
    if (Palette && !ApplyHumanDuckOutfitPalette(*Palette, Source, *Mesh, Folder, ResizeContext.Materials, Result.Report, Error, bTransient))
        return false;
    Mesh->SetSkeleton(Body.GetSkeleton());
    Mesh->PostEditChange();
    FAssetCompilingManager::Get().FinishAllCompilation();
    int32 VertexCount = 0;
    int32 SectionCount = 0;
    if (!ValidateBakedMesh(*Mesh.Get(), Body, VertexCount, SectionCount, Error))
        return false;

    Result.SourceSize = SelectedName;
    if (AutomaticSize != INDEX_NONE)
        Result.AutomaticSourceSize = SourceFacade.GetBodySizeName(AutomaticSize);
    Result.Report.Add(FString::Printf(TEXT("NativeOutfit.Asset=%s"), *Source.GetPathName()));
    Result.Report.Add(FString::Printf(TEXT("NativeOutfit.SourceSize=%s (%s)"),
        *SelectedName, bAutomaticSize ? TEXT("fitted DNA measurements") : TEXT("explicit")));
    for (const FSkinCorrection& Correction : Corrections)
        if (Correction.Override.IsSet())
            Result.Report.Add(FString::Printf(TEXT("NativeOutfit.%s=%s; authored_vertices=%d"), Correction.Name,
                Correction.Override.GetValue() ? TEXT("on") : TEXT("off"), Correction.AuthoredVertices));
    if (Fitting.NormalizeSkinWeights.IsSet() && Fitted->GetOutfit())
        ReportRawNormalizedSkin(*Fitted->GetOutfit(), Result.Report);
    if (HammerThreshold.IsSet())
        Result.Report.Add(FString::Printf(TEXT("NativeOutfit.HammerSelectionThreshold=%.6f"), HammerThreshold.GetValue()));
    if (ClampingNumber.IsSet())
        Result.Report.Add(FString::Printf(TEXT("NativeOutfit.ClampingNumber=%d"), ClampingNumber.GetValue()));
    if (Fitting.CustomRegionResizing.IsSet())
        Result.Report.Add(FString::Printf(TEXT("NativeOutfit.CustomRegionResizing=%s; authored_vertices=%d"),
            Fitting.CustomRegionResizing.GetValue() ? TEXT("on") : TEXT("off"), CustomResizeVertices));
    if (Fitting.ResizeUVs.IsSet())
        Result.Report.Add(FString::Printf(TEXT("NativeOutfit.ResizeUVs=%s; eligible_materials=%d; generated_materials=%d"),
            Fitting.ResizeUVs.GetValue() ? TEXT("on") : TEXT("off"), UvAuthoring.MaterialCount, UvMaterialCount));
    Result.Report.Add(FString::Printf(TEXT("NativeOutfit.Fit=BodyLOD0+FaceLOD1; ResizeSamples=%d; Topology=%s; SkinTransferred=true"),
        ResizeSamples.Source.Num(), ResizeSamples.bAllTrianglesIdentical ? TEXT("indexed triangles") : TEXT("indexed sample neighborhoods")));
    if (UvAlignment)
        Result.Report.Add(FString::Printf(TEXT("NativeOutfit.UvSeamAlignment=charts:%d,elements:%d"), UvAlignment->Charts, UvAlignment->Elements));
    Result.Report.Add(MoveTemp(GeometryReport));
    Result.Report.Add(FString::Printf(TEXT("NativeOutfit.Output=Vertices:%d,Sections:%d,SimVertices:%d,CollisionModels:%d"),
        VertexCount, SectionCount, SimulationVertices, CollisionModels));
    Result.SkeletalMesh = MoveTemp(Mesh);
    Result.Materials = MoveTemp(ResizeContext.Materials);
    return true;
}
