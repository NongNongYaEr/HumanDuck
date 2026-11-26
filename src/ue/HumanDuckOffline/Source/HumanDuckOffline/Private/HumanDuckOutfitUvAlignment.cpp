#include "HumanDuckOutfitUvAlignment.h"

#include "ChaosClothAsset/ClothPatternToDynamicMeshMappingSupport.h"
#include "Dataflow/DataflowEdNode.h"
#include "Dataflow/DataflowGraph.h"
#include "Dataflow/DataflowMesh.h"
#include "Dataflow/DataflowObject.h"
#include "Dataflow/DataflowSubGraph.h"
#include "DynamicMesh/DynamicMeshAttributeSet.h"
#include "HAL/FileManager.h"
#include "Misc/EngineVersion.h"
#include "Misc/FileHelper.h"
#include "Misc/PackageName.h"
#include "String/BytesToHex.h"
#include "Selections/MeshConnectedComponents.h"
#include "UObject/Package.h"
#include "UObject/UnrealType.h"
#include "Windows/WindowsHWrapper.h"
#include "Windows/AllowWindowsPlatformTypes.h"
#include <bcrypt.h>
#include "Windows/HideWindowsPlatformTypes.h"

#include UE_INLINE_GENERATED_CPP_BY_NAME(HumanDuckOutfitUvAlignment)

namespace
{
using namespace UE::Geometry;
using UE::Chaos::ClothAsset::FClothPatternToDynamicMeshMappingSupport;

constexpr TCHAR SupportedTemplateSha256[] = TEXT("D918136483CF3FB7009CB78F5CF805DBBD1573BBF0CD8647D7F8D43BD38C15CF");

bool IsSupportedUvTemplate(const UDataflow& Graph)
{
    const FEngineVersion& Version = FEngineVersion::Current();
    if (Version.GetMajor() != 5 || Version.GetMinor() != 8 || Version.GetPatch() != 4 || Graph.GetOutermost()->IsDirty())
        return false;
    FString Filename;
    if (!FPackageName::DoesPackageExist(Graph.GetOutermost()->GetName(), &Filename, false))
        return false;
    const int64 Size = IFileManager::Get().FileSize(*Filename);
    if (Size <= 0 || Size > 2 * 1024 * 1024)
        return false;
    TArray<uint8> Bytes;
    if (!FFileHelper::LoadFileToArray(Bytes, *Filename) || Bytes.Num() != Size)
        return false;
    BCRYPT_ALG_HANDLE Algorithm = nullptr;
    if (BCryptOpenAlgorithmProvider(&Algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0)
        return false;
    uint8 Digest[32];
    const NTSTATUS Status = BCryptHash(Algorithm, nullptr, 0, Bytes.GetData(), static_cast<uint32>(Bytes.Num()), Digest, UE_ARRAY_COUNT(Digest));
    BCryptCloseAlgorithmProvider(Algorithm, 0);
    return Status >= 0 && BytesToHex(Digest, UE_ARRAY_COUNT(Digest)) == SupportedTemplateSha256;
}

bool ReadCorners(const FDynamicMesh3& Mesh, const FDynamicMeshUVOverlay& Uv, int32 Triangle,
    FIndex3i& Elements)
{
    if (!Uv.IsSetTriangle(Triangle))
        return false;
    const FIndex3i Vertices = Mesh.GetTriangle(Triangle);
    Elements = Uv.GetTriangle(Triangle);
    FVector2d Coordinates[3];
    for (int32 Corner = 0; Corner < 3; ++Corner)
    {
        if (!Uv.IsElement(Elements[Corner]) || Uv.GetParentVertex(Elements[Corner]) != Vertices[Corner])
            return false;
        Coordinates[Corner] = FVector2d(Uv.GetElement(Elements[Corner]));
        if (!FMath::IsFinite(Coordinates[Corner].X) || !FMath::IsFinite(Coordinates[Corner].Y))
            return false;
    }
    const FVector2d A = Coordinates[1] - Coordinates[0], B = Coordinates[2] - Coordinates[0];
    const FVector3d P = Mesh.GetVertex(Vertices[0]);
    const FVector3d G1 = Mesh.GetVertex(Vertices[1]) - P, G2 = Mesh.GetVertex(Vertices[2]) - P;
    const double GeometryAreaSquared = FVector3d::CrossProduct(G1, G2).SquaredLength();
    return FMath::Abs(A.X * B.Y - A.Y * B.X) > 1.e-12 && FMath::IsFinite(GeometryAreaSquared) && GeometryAreaSquared > 1.e-16;
}

FString AlignClothUv(const FDynamicMesh3& Base, int32 BaseChannel, FDynamicMesh3& Fitted, int32 Channel,
    FHumanDuckOutfitUvAlignmentResult& Result)
{
    if (!Base.HasAttributes() || !Fitted.HasAttributes() || BaseChannel < 0 || Channel < 0 ||
        BaseChannel >= Base.Attributes()->NumUVLayers() || Channel >= Fitted.Attributes()->NumUVLayers())
        return TEXT("missing source or fitted UV channel");
    const FDynamicMeshUVOverlay& Original = *Base.Attributes()->GetUVLayer(BaseChannel);
    FDynamicMeshUVOverlay& Unwrapped = *Fitted.Attributes()->GetUVLayer(Channel);
    const FClothPatternToDynamicMeshMappingSupport BaseMapping(Base), FittedMapping(Fitted);
    if (Base.TriangleCount() == 0 || Base.TriangleCount() != Fitted.TriangleCount())
        return TEXT("source and fitted triangle counts differ");

    TMap<int32, int32> BaseTriangles;
    for (int32 Triangle : Base.TriangleIndicesItr())
    {
        const int32 SourceTriangle = BaseMapping.GetOriginalTriangleID(Triangle);
        if (SourceTriangle < 0 || BaseTriangles.Contains(SourceTriangle))
            return TEXT("source cloth triangle mapping is ambiguous");
        BaseTriangles.Add(SourceTriangle, Triangle);
    }

    TSet<int32> MatchedTriangles;
    TMap<int32, int32> BaseByFitted, FittedByBase;
    for (int32 Triangle : Fitted.TriangleIndicesItr())
    {
        const int32 SourceTriangle = FittedMapping.GetOriginalTriangleID(Triangle);
        const int32* BaseTriangle = BaseTriangles.Find(SourceTriangle);
        if (!BaseTriangle || MatchedTriangles.Contains(SourceTriangle))
            return TEXT("fitted cloth triangle mapping is ambiguous");
        MatchedTriangles.Add(SourceTriangle);
        FIndex3i OldElements, NewElements;
        if (!ReadCorners(Base, Original, *BaseTriangle, OldElements) || !ReadCorners(Fitted, Unwrapped, Triangle, NewElements))
            return TEXT("missing or degenerate source or fitted UV triangle");
        const FIndex3i OldVertices = Base.GetTriangle(*BaseTriangle), NewVertices = Fitted.GetTriangle(Triangle);
        for (int32 Corner = 0; Corner < 3; ++Corner)
        {
            const int32 ClothVertex = FittedMapping.GetOriginalVertexID(NewVertices[Corner]);
            int32 OldCorner = INDEX_NONE;
            for (int32 Index = 0; Index < 3; ++Index)
            {
                if (BaseMapping.GetOriginalVertexID(OldVertices[Index]) != ClothVertex)
                    continue;
                if (OldCorner != INDEX_NONE)
                    return TEXT("source cloth corner mapping is ambiguous");
                OldCorner = Index;
            }
            if (OldCorner == INDEX_NONE)
                return TEXT("fitted cloth corner is absent from source triangle");
            const int32 Old = OldElements[OldCorner], New = NewElements[Corner];
            const int32* PriorOld = BaseByFitted.Find(New);
            const int32* PriorNew = FittedByBase.Find(Old);
            if ((PriorOld && *PriorOld != Old) || (PriorNew && *PriorNew != New))
                return TEXT("unwrap changed the authored UV seam partition");
            BaseByFitted.Add(New, Old);
            FittedByBase.Add(Old, New);
        }
    }

    FMeshConnectedComponents Islands(&Fitted);
    Islands.FindConnectedTriangles([&](int32 A, int32 B) { return Unwrapped.AreTrianglesConnected(A, B); });
    TMap<int32, FVector2f> ValuesByElement, ValuesByClothVertex;
    for (const auto& Island : Islands.Components)
    {
        TSet<int32> Seen;
        for (int32 Triangle : Island.Indices)
        {
            const FIndex3i Elements = Unwrapped.GetTriangle(Triangle);
            Seen.Add(Elements.A);
            Seen.Add(Elements.B);
            Seen.Add(Elements.C);
        }
        TArray<int32> Elements = Seen.Array();
        Elements.Sort();
        if (Elements.Num() < 3)
            return TEXT("UV island has fewer than three corners");
        FVector2d BaseCenter = FVector2d::ZeroVector, FittedCenter = FVector2d::ZeroVector;
        for (int32 Element : Elements)
        {
            BaseCenter += FVector2d(Original.GetElement(BaseByFitted.FindChecked(Element)));
            FittedCenter += FVector2d(Unwrapped.GetElement(Element));
        }
        BaseCenter /= double(Elements.Num());
        FittedCenter /= double(Elements.Num());
        double Variance = 0, Dot = 0, Cross = 0;
        for (int32 Element : Elements)
        {
            const FVector2d A = FVector2d(Original.GetElement(BaseByFitted.FindChecked(Element))) - BaseCenter;
            const FVector2d B = FVector2d(Unwrapped.GetElement(Element)) - FittedCenter;
            Variance += A.SquaredLength();
            Dot += FVector2d::DotProduct(A, B);
            Cross += A.X * B.Y - A.Y * B.X;
        }
        const double Correlation = Dot * Dot + Cross * Cross;
        if (Variance <= 1.e-16 || Correlation <= 1.e-32 || !FMath::IsFinite(Correlation))
            return TEXT("UV island has no invertible similarity fit");
        const double Real = Variance * Dot / Correlation, Imaginary = -Variance * Cross / Correlation;
        for (int32 Element : Elements)
        {
            const FVector2d B = FVector2d(Unwrapped.GetElement(Element)) - FittedCenter;
            const FVector2f Value(BaseCenter + FVector2d(Real * B.X - Imaginary * B.Y, Imaginary * B.X + Real * B.Y));
            const int32 ClothVertex = FittedMapping.GetOriginalVertexID(Unwrapped.GetParentVertex(Element));
            const FVector2f* Prior = ValuesByClothVertex.Find(ClothVertex);
            if (ClothVertex < 0 || !FMath::IsFinite(Value.X) || !FMath::IsFinite(Value.Y) || (Prior && !Prior->Equals(Value, 2.e-6f)))
                return TEXT("one cloth render vertex cannot store both seam coordinates");
            ValuesByClothVertex.Add(ClothVertex, Value);
            ValuesByElement.Add(Element, Value);
        }
    }
    for (const auto& Entry : ValuesByElement)
        Unwrapped.SetElement(Entry.Key, Entry.Value);
    Result.Charts += Islands.Components.Num();
    Result.Elements += ValuesByElement.Num();
    return {};
}
}

FHumanDuckOutfitUvAlignment::FHumanDuckOutfitUvAlignment(const UE::Dataflow::FNodeParameters& Parameters, TSharedRef<FHumanDuckOutfitUvAlignmentResult> InResult)
    : FDataflowNode(Parameters), Result(MoveTemp(InResult))
{
    RegisterInputConnection(&ResizingMesh);
    RegisterInputConnection(&BaseMesh);
    RegisterInputConnection(&UVChannelIndex);
    RegisterInputConnection(&BaseUVChannelIndex);
    RegisterOutputConnection(&ResizingMesh);
}

void FHumanDuckOutfitUvAlignment::Evaluate(UE::Dataflow::FContext& Context, const FDataflowOutput* Output) const
{
    if (!Output->IsA(&ResizingMesh) || !Result)
        return;
    if (!Result->Error.IsEmpty())
    {
        SetValue(Context, TObjectPtr<UDataflowMesh>(), &ResizingMesh);
        return;
    }
    const TObjectPtr<UDataflowMesh> Source = GetValue(Context, &BaseMesh);
    const TObjectPtr<UDataflowMesh> Fitted = GetValue(Context, &ResizingMesh);
    const int32 Channel = GetValue(Context, &UVChannelIndex);
    const int32 SourceChannel = GetValue(Context, &BaseUVChannelIndex);
    if (!Source || !Fitted || !Source->GetDynamicMesh() || !Fitted->GetDynamicMesh())
        Result->Error = TEXT("UV alignment input mesh was absent");
    else
    {
        UE::Geometry::FDynamicMesh3 Copy;
        Copy.Copy(Fitted->GetDynamicMeshRef());
        Result->Error = AlignClothUv(Source->GetDynamicMeshRef(), SourceChannel == -1 ? Channel : SourceChannel, Copy, Channel, *Result);
        if (Result->Error.IsEmpty())
        {
            TObjectPtr<UDataflowMesh> Aligned(NewObject<UDataflowMesh>());
            Aligned->SetDynamicMesh(MoveTemp(Copy));
            Aligned->SetMaterials(Fitted->GetMaterials());
            SetValue(Context, Aligned, &ResizingMesh);
            return;
        }
    }
    Context.Warning(FString(TEXT("Outfit UV alignment: ")) + Result->Error, this, Output);
    SetValue(Context, TObjectPtr<UDataflowMesh>(), &ResizingMesh);
}

UDataflow* CreateHumanDuckOutfitUvGraph(UDataflow& Original, TSharedRef<FHumanDuckOutfitUvAlignmentResult> Result)
{
    const auto Fail = [&](const FString& Reason) -> UDataflow*
    {
        Result->Error = Reason;
        return nullptr;
    };
    if (!IsSupportedUvTemplate(Original))
        return Fail(TEXT("Complex Outfit UV resizing needs the verified UE 5.8.4 Chaos Outfit resize template. Turn Resize UVs off or use the supported template."));
    UDataflow* Clone = DuplicateObject<UDataflow>(&Original, GetTransientPackage());
    if (!Clone || !Clone->Dataflow || Clone->Dataflow == Original.Dataflow || Clone->GetSubGraphs().Num() != Original.GetSubGraphs().Num())
        return Fail(FString::Printf(TEXT("duplicate graph or subgraph shape invalid: clone=%d separate graph=%d original subgraphs=%d clone subgraphs=%d"),
            Clone != nullptr, Clone && Clone->Dataflow && Clone->Dataflow != Original.Dataflow, Original.GetSubGraphs().Num(),
            Clone ? Clone->GetSubGraphs().Num() : -1));
    Clone->SetFlags(RF_Transient);
    const auto Rebind = [Clone](UEdGraph& Graph)
    {
        for (UEdGraphNode* EdNode : Graph.Nodes)
            if (auto* Node = Cast<UDataflowEdNode>(EdNode))
                Node->SetDataflowGraph(Clone->Dataflow);
    };
    Rebind(*Clone);
    for (int32 Index = 0; Index < Clone->GetSubGraphs().Num(); ++Index)
    {
        UDataflowSubGraph* SubGraph = Clone->GetSubGraphs()[Index];
        if (!SubGraph || SubGraph == Original.GetSubGraphs()[Index])
            return Fail(FString::Printf(TEXT("subgraph %d was not independently cloned"), Index));
        Rebind(*SubGraph);
    }

    auto& Graph = *Clone->Dataflow;
    FDataflowNode* Stock = nullptr;
    for (const auto& Node : Graph.GetNodes())
        if (Node && Node->GetName() == FName(TEXT("AlignUVMeshNode")))
            Stock = Node.Get();
    if (!Stock || Stock->GetType() != FName(TEXT("FAlignUVMeshNode")))
        return Fail(FString::Printf(TEXT("stock node not found or type differs: type=%s cloned nodes=%d"),
            Stock ? *Stock->GetType().ToString() : TEXT("none"), Graph.GetNodes().Num()));
    const FName Mesh(TEXT("ResizingMesh"));
    FDataflowOutput* StockOutput = Stock ? Stock->FindOutput(Mesh) : nullptr;
    if (!StockOutput || StockOutput->GetConnectedInputs().Num() != 1)
        return Fail(FString::Printf(TEXT("stock mesh output has %d consumers"), StockOutput ? StockOutput->GetConnectedInputs().Num() : -1));
    const auto* Scale = FindFProperty<FBoolProperty>(Stock->TypedScriptStruct(), TEXT("bScale"));
    if (!Scale || !Scale->GetPropertyValue_InContainer(Stock))
        return Fail(Scale ? TEXT("stock node disables alignment scale") : TEXT("stock node scale property absent"));
    FDataflowInput* Destination = StockOutput->GetConnectedInputs()[0];
    if (!Destination || Destination->GetName() != FName(TEXT("ResizedMesh")) || Destination->GetOwningNode()->GetName() != FName(TEXT("Output_5")))
        return Fail(FString::Printf(TEXT("stock consumer differs: %s.%s"), Destination ? *Destination->GetOwningNode()->GetName().ToString() : TEXT("none"),
            Destination ? *Destination->GetName().ToString() : TEXT("none")));
    const auto Replacement = MakeShared<FHumanDuckOutfitUvAlignment>(UE::Dataflow::FNodeParameters{ FName(TEXT("HumanDuckOutfitUvAlignment")), Clone }, Result);
    Graph.AddNode(Replacement);
    struct FPinSignature { const TCHAR* Input; const TCHAR* SourceNode; const TCHAR* SourceOutput; };
    const FPinSignature Pins[] = {
        { TEXT("ResizingMesh"), TEXT("UVUnwrapNode"), TEXT("Mesh") },
        { TEXT("BaseMesh"), TEXT("ReRouteNode_v1_15"), TEXT("Value") },
        { TEXT("UVChannelIndex"), TEXT("UVUnwrapNode"), TEXT("UVChannelIndex") },
        { TEXT("BaseUVChannelIndex"), TEXT("GetArrayElement_3"), TEXT("Element") }
    };
    for (const FPinSignature& Pin : Pins)
    {
        FDataflowInput* Old = Stock->FindInput(FName(Pin.Input));
        FDataflowInput* New = Replacement->FindInput(FName(Pin.Input));
        FDataflowOutput* Source = Old ? Old->GetConnection() : nullptr;
        if (!Source || !New || Source->GetOwningNode()->GetName() != FName(Pin.SourceNode) ||
            Source->GetName() != FName(Pin.SourceOutput) || !Graph.Connect(*Source, *New))
            return Fail(FString::Printf(TEXT("Unexpected Outfit UV alignment input %s."), Pin.Input));
    }
    FDataflowOutput* NewOutput = Replacement->FindOutput(Mesh);
    if (!NewOutput || !Graph.Connect(*NewOutput, *Destination) || StockOutput->GetConnectedInputs().Num() != 0)
        return Fail(FString::Printf(TEXT("could not replace stock mesh output: replacement=%d old consumers=%d"),
            NewOutput != nullptr, StockOutput->GetConnectedInputs().Num()));
    return Clone;
}
