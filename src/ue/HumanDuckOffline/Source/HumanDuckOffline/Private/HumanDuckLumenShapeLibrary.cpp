#include "HumanDuckLumenShapeLibrary.h"

#include "HumanDuckLumenWardrobeLibrary.h"

#include "Components/SkeletalMeshComponent.h"
#include "Engine/SkeletalMesh.h"
#include "GameFramework/Actor.h"
#include "HAL/FileManager.h"
#include "MeshDescription.h"
#include "Misc/FileHelper.h"
#include "Misc/PackageName.h"
#include "Rendering/SkeletalMeshModel.h"
#include "Rendering/SkeletalMeshLODModel.h"
#include "Rendering/SkeletalMeshRenderData.h"
#include "Serialization/BufferArchive.h"
#include "SkelMeshDNAUtils.h"

namespace
{
struct FShapeHeader
{
    uint32 Magic;
    uint32 Version;
    int64 Revision;
    uint32 FaceCount;
    uint32 BodyCount;
};

struct FShapeDelta
{
    uint32 Mesh;
    uint32 Position;
    FVector3f Offset;
    FVector3f ReferenceNormal;
    FVector3f Normal;

    bool operator==(const FShapeDelta& Other) const
    {
        return Mesh == Other.Mesh && Position == Other.Position && Offset == Other.Offset &&
            ReferenceNormal == Other.ReferenceNormal && Normal == Other.Normal;
    }
};

struct FWardrobeCounts
{
    uint32 Top;
    uint32 Bottom;
};

struct FWardrobeVertex
{
    FVector3f Position;
    FVector3f Normal;
};

static_assert(sizeof(FShapeHeader) == 24 && sizeof(FShapeDelta) == 44 &&
    sizeof(FWardrobeCounts) == 8 && sizeof(FWardrobeVertex) == 24);

uint64 VertexKey(uint32 Mesh, uint32 Position)
{
    return (uint64(Mesh) << 32) | Position;
}

struct FShapeVertex
{
    uint64 Key;
    FVector3f Position;
    FVector3f TangentX;
    FVector3f TangentY;
    FVector4f TangentZ;
};

struct FShapeMesh
{
    TWeakObjectPtr<USkeletalMeshComponent> Component;
    TArray<FShapeVertex> Base;
    TSet<uint64> Keys;
    TMap<uint64, FShapeDelta> AppliedDeltas;

    bool Initialize(AActor& Character, FName ComponentName)
    {
        TInlineComponentArray<USkeletalMeshComponent*> Components(&Character);
        USkeletalMeshComponent** Found = Components.FindByPredicate([&](const USkeletalMeshComponent* Candidate)
        {
            return Candidate->GetFName() == ComponentName;
        });
        if (!Found)
            return false;
        USkeletalMesh* Mesh = (*Found)->GetSkeletalMeshAsset();
        FSkeletalMeshModel* Model = Mesh ? Mesh->GetImportedModel() : nullptr;
        if (!Model || Model->LODModels.IsEmpty())
            return false;
        TUniquePtr<FDNAToSkelMeshMap> Map(USkelMeshDNAUtils::CreateMapForUpdatingNeutralMesh(Mesh));
        if (!Map || Map->ImportVtxToDNAMeshIndex.IsEmpty() || Map->ImportVtxToDNAVtxIndex.IsEmpty())
            return false;
        const auto& MeshIds = Map->ImportVtxToDNAMeshIndex[0];
        const auto& RawIds = Map->ImportVtxToDNAVtxIndex[0];
        if (MeshIds.Num() != RawIds.Num())
            return false;
        Base.Reserve(MeshIds.Num());
        for (const FSkelMeshSection& Section : Model->LODModels[0].Sections)
        {
            for (int32 Index = 0; Index < Section.SoftVertices.Num(); ++Index)
            {
                const int32 RenderIndex = Section.GetVertexBufferIndex() + Index;
                if (!MeshIds.IsValidIndex(RenderIndex))
                    return false;
                const auto& Vertex = Section.SoftVertices[Index];
                const int32 MeshId = MeshIds[RenderIndex];
                const int32 RawId = RawIds[RenderIndex];
                const uint64 Key = MeshId >= 0 && RawId >= 0 ? VertexKey(MeshId, RawId) : MAX_uint64;
                Base.Add({Key, Vertex.Position, Vertex.TangentX, Vertex.TangentY, Vertex.TangentZ});
                if (Key != MAX_uint64)
                    Keys.Add(Key);
            }
        }
        Component = *Found;
        return !Keys.IsEmpty() && Base.Num() == MeshIds.Num();
    }

    bool Apply(TMap<uint64, FShapeDelta>&& Deltas)
    {
        USkeletalMeshComponent* Target = Component.Get();
        USkeletalMesh* Mesh = Target ? Target->GetSkeletalMeshAsset() : nullptr;
        FSkeletalMeshModel* Model = Mesh ? Mesh->GetImportedModel() : nullptr;
        if (!Model || Model->LODModels.IsEmpty())
            return false;
        // Each revision describes the entire shape. An empty set also restores a previously edited mesh.
        if (AppliedDeltas.OrderIndependentCompareEqual(Deltas))
            return true;
        int32 Next = 0;
        for (FSkelMeshSection& Section : Model->LODModels[0].Sections)
        {
            for (FSoftSkinVertex& Vertex : Section.SoftVertices)
            {
                const auto& Original = Base[Next++];
                const FShapeDelta* Delta = Deltas.Find(Original.Key);
                Vertex.Position = Original.Position;
                Vertex.TangentX = Original.TangentX;
                Vertex.TangentY = Original.TangentY;
                Vertex.TangentZ = Original.TangentZ;
                if (!Delta)
                    continue;
                Vertex.Position += Delta->Offset;
                const FVector3f From = Delta->ReferenceNormal.GetSafeNormal();
                const FVector3f To = Delta->Normal.GetSafeNormal();
                if (!From.IsNearlyZero() && !To.IsNearlyZero() && !From.Equals(To, .0001f))
                {
                    const FQuat4f Rotation = FQuat4f::FindBetweenNormals(From, To);
                    Vertex.TangentX = Rotation.RotateVector(Original.TangentX);
                    Vertex.TangentY = Rotation.RotateVector(Original.TangentY);
                    const FVector3f Normal = Rotation.RotateVector(FVector3f(Original.TangentZ));
                    Vertex.TangentZ = FVector4f(Normal, Original.TangentZ.W);
                }
            }
        }
        USkelMeshDNAUtils::RebuildRenderData_VertexPosition(Mesh, true);
        // Sculpting changes the rest vertices with the bones held still. Advance the
        // skinning revision so the cached skinned vertices are rebuilt for this frame.
        Target->ClearMotionVector();
        AppliedDeltas = MoveTemp(Deltas);
        return true;
    }
};

struct FLocalWardrobeMesh
{
    TWeakObjectPtr<USkeletalMeshComponent> Component;
    TWeakObjectPtr<USkeletalMesh> Asset;
    TArray<FShapeVertex> Base;
    uint32 RawVertexCount = 0;
    bool bChanged = false;

    bool Initialize(AActor& Character, FName ComponentName, FName AssetName)
    {
        USkeletalMeshComponent* Found = FindHumanDuckLiveWardrobeMesh(Character, ComponentName);
        USkeletalMesh* Mesh = Found ? Found->GetSkeletalMeshAsset() : nullptr;
        const bool bTransient = Mesh && Mesh->HasAnyFlags(RF_Transient) && Found->HasAnyFlags(RF_Transient);
        if (!Mesh || (!bTransient && (Mesh->GetFName() != AssetName ||
            !Mesh->GetOutermost()->GetName().StartsWith(TEXT("/Game/HumanDuck/")))))
            return false;
        const FSkeletalMeshModel* Model = Mesh->GetImportedModel();
        const FMeshDescription* Description = Mesh->GetMeshDescription(0);
        if (!Model || Model->LODModels.Num() != 1 || !Description)
            return false;

        const FSkeletalMeshLODModel& Lod = Model->LODModels[0];
        const int32 SourceCount = Description->Vertices().Num();
        const auto& RawIds = Lod.MeshToImportVertexMap;
        if (SourceCount < 3 || Description->Vertices().GetArraySize() != SourceCount || RawIds.IsEmpty())
            return false;

        // The generated MeshDescription assigns IDs in the order of the wardrobe payload.
        // UE retains those IDs in MeshToImportVertexMap even when a vertex is split for rendering.
        Base.Reset(RawIds.Num());
        for (const FSkelMeshSection& Section : Lod.Sections)
        {
            for (int32 Index = 0; Index < Section.SoftVertices.Num(); ++Index)
            {
                const int32 RenderIndex = Section.GetVertexBufferIndex() + Index;
                if (!RawIds.IsValidIndex(RenderIndex) || RawIds[RenderIndex] < 0 || RawIds[RenderIndex] >= SourceCount)
                    return false;
                const FSoftSkinVertex& Vertex = Section.SoftVertices[Index];
                Base.Add({ static_cast<uint64>(RawIds[RenderIndex]), Vertex.Position, Vertex.TangentX, Vertex.TangentY, Vertex.TangentZ });
            }
        }
        if (Base.Num() != RawIds.Num())
            return false;
        Component = Found;
        Asset = Mesh;
        RawVertexCount = static_cast<uint32>(SourceCount);
        return true;
    }

    bool CanApply(uint32 Count) const
    {
        if (Count == 0 && !bChanged)
            return true;
        const USkeletalMeshComponent* Target = Component.Get();
        const USkeletalMesh* Mesh = Asset.Get();
        const FSkeletalMeshModel* Model = Mesh ? Mesh->GetImportedModel() : nullptr;
        if (!Target || Target->GetSkeletalMeshAsset() != Mesh || !Model || Model->LODModels.Num() != 1 ||
            (Count != 0 && Count != RawVertexCount))
            return false;

        int32 RenderVertexCount = 0;
        for (const FSkelMeshSection& Section : Model->LODModels[0].Sections)
            RenderVertexCount += Section.SoftVertices.Num();
        return RenderVertexCount == Base.Num();
    }

    void Apply(const TArray<FWardrobeVertex>& Vertices)
    {
        if (Vertices.IsEmpty() && !bChanged)
            return;

        USkeletalMesh* Mesh = Asset.Get();
        int32 Next = 0;
        for (FSkelMeshSection& Section : Mesh->GetImportedModel()->LODModels[0].Sections)
        {
            for (FSoftSkinVertex& Vertex : Section.SoftVertices)
            {
                const FShapeVertex& Original = Base[Next++];
                Vertex.Position = Original.Position;
                Vertex.TangentX = Original.TangentX;
                Vertex.TangentY = Original.TangentY;
                Vertex.TangentZ = Original.TangentZ;
                if (Vertices.IsEmpty())
                    continue;

                const FWardrobeVertex& Updated = Vertices[static_cast<int32>(Original.Key)];
                const FVector3f Normal = Updated.Normal.GetSafeNormal();
                const FQuat4f Rotation = FQuat4f::FindBetweenNormals(FVector3f(Original.TangentZ).GetSafeNormal(), Normal);
                Vertex.Position = Updated.Position;
                Vertex.TangentX = Rotation.RotateVector(Original.TangentX);
                Vertex.TangentY = Rotation.RotateVector(Original.TangentY);
                Vertex.TangentZ = FVector4f(Normal, Original.TangentZ.W);
            }
        }
        USkelMeshDNAUtils::RebuildRenderData_VertexPosition(Mesh, true);
        Component->ClearMotionVector();
        bChanged = !Vertices.IsEmpty();
    }
};

struct FLiveShape
{
    TWeakObjectPtr<AActor> Actor;
    FShapeMesh Face;
    FShapeMesh Body;
    FLocalWardrobeMesh Top;
    FLocalWardrobeMesh Bottom;
};

TUniquePtr<FLiveShape> Shape;

bool ReadDeltas(const uint8*& Data, uint32 Count, const FShapeMesh& Target, TMap<uint64, FShapeDelta>& Out)
{
    Out.Reserve(Count);
    for (uint32 Index = 0; Index < Count; ++Index, Data += sizeof(FShapeDelta))
    {
        FShapeDelta Delta;
        FMemory::Memcpy(&Delta, Data, sizeof(Delta));
        if (Delta.Offset.ContainsNaN() || Delta.ReferenceNormal.ContainsNaN() || Delta.Normal.ContainsNaN() ||
            Delta.Offset.SizeSquared() > FMath::Square(250.f))
            return false;
        const uint64 Key = VertexKey(Delta.Mesh, Delta.Position);
        if (Target.Keys.Contains(Key))
        {
            if (Out.Contains(Key))
                return false;
            Out.Add(Key, Delta);
        }
    }
    return Count == 0 || !Out.IsEmpty();
}

bool ReadWardrobe(const uint8*& Data, uint32 Count, TArray<FWardrobeVertex>& Out)
{
    Out.SetNumUninitialized(Count);
    if (Count != 0)
        FMemory::Memcpy(Out.GetData(), Data, Count * sizeof(FWardrobeVertex));
    Data += Count * sizeof(FWardrobeVertex);
    for (const FWardrobeVertex& Vertex : Out)
    {
        const float NormalSquared = Vertex.Normal.SizeSquared();
        if (Vertex.Position.ContainsNaN() || Vertex.Position.GetAbsMax() > 10000.f || Vertex.Normal.ContainsNaN() ||
            NormalSquared < UE_SMALL_NUMBER || NormalSquared > 4.f)
            return false;
    }
    return true;
}

bool WriteCookedGeometryMap(FBufferArchive& Output, USkeletalMesh* Mesh, bool bDna)
{
    const FSkeletalMeshModel* Model = Mesh ? Mesh->GetImportedModel() : nullptr;
    const FSkeletalMeshRenderData* Render = Mesh ? Mesh->GetResourceForRendering() : nullptr;
    if (!Model || Model->LODModels.IsEmpty() || !Render || Render->LODRenderData.IsEmpty())
        return false;

    const FSkeletalMeshLODModel& Lod = Model->LODModels[0];
    const FStaticMeshVertexBuffers& Buffers = Render->LODRenderData[0].StaticVertexBuffers;
    const FStaticMeshVertexBuffer& Tangents = Buffers.StaticMeshVertexBuffer;
    const uint32 Count = Buffers.PositionVertexBuffer.GetNumVertices();
    const uint32 TangentBytes = Tangents.GetTangentSize();
    if (Count == 0 || Count != Lod.NumVertices || !Buffers.PositionVertexBuffer.GetVertexData() ||
        Tangents.GetNumVertices() != Count || !Tangents.GetTangentData() ||
        TangentBytes != Count * (Tangents.GetUseHighPrecisionTangentBasis() ? 16u : 8u))
        return false;

    TUniquePtr<FDNAToSkelMeshMap> DnaMap(bDna ? USkelMeshDNAUtils::CreateMapForUpdatingNeutralMesh(Mesh) : nullptr);
    if (bDna && (!DnaMap || DnaMap->ImportVtxToDNAMeshIndex.IsEmpty() || DnaMap->ImportVtxToDNAVtxIndex.IsEmpty() ||
        DnaMap->ImportVtxToDNAMeshIndex[0].Num() != Count || DnaMap->ImportVtxToDNAVtxIndex[0].Num() != Count))
        return false;
    const uint32 SourceCount = bDna ? 0 : (Mesh->GetMeshDescription(0) ? Mesh->GetMeshDescription(0)->Vertices().Num() : 0);
    if (!bDna && (!SourceCount || Lod.MeshToImportVertexMap.Num() != Count))
        return false;

    uint32 Header[] = {Count, TangentBytes, SourceCount};
    Output.Serialize(Header, sizeof(Header));
    for (uint32 Index = 0; Index < Count; ++Index)
    {
        const int32 MeshId = bDna ? DnaMap->ImportVtxToDNAMeshIndex[0][Index] : 0;
        const int32 RawId = bDna ? DnaMap->ImportVtxToDNAVtxIndex[0][Index] : Lod.MeshToImportVertexMap[Index];
        if (!bDna && (RawId < 0 || static_cast<uint32>(RawId) >= SourceCount))
            return false;
        uint64 Key = MeshId >= 0 && RawId >= 0 ? VertexKey(MeshId, RawId) : MAX_uint64;
        Output << Key;
    }
    Output.Serialize(const_cast<void*>(Buffers.PositionVertexBuffer.GetVertexData()), Count * sizeof(FVector3f));
    Output.Serialize(const_cast<void*>(Tangents.GetTangentData()), TangentBytes);
    return true;
}
}

FString UHumanDuckLumenShapeLibrary::ExportCookedGeometryMap(const FString& AssetFolder, const FString& OutputFile)
{
    FBufferArchive Output;
    uint32 Magic = 0x4d474448; // HDGM
    uint32 Version = 1;
    Output << Magic << Version;
    const TCHAR* Names[] = {TEXT("SK_Face"), TEXT("SK_Body"), TEXT("SK_WardrobeTop"), TEXT("SK_WardrobeBottom")};
    for (int32 Slot = 0; Slot < UE_ARRAY_COUNT(Names); ++Slot)
    {
        const FString Package = AssetFolder / Names[Slot];
        const FString Path = Package + TEXT(".") + Names[Slot];
        if (Slot >= 2 && !FPackageName::DoesPackageExist(Package))
        {
            uint32 Empty[3] = {};
            Output.Serialize(Empty, sizeof(Empty));
            continue;
        }
        if (!WriteCookedGeometryMap(Output, LoadObject<USkeletalMesh>(nullptr, *Path), Slot < 2))
            return FString::Printf(TEXT("Could not export the cooked geometry map for %s."), *Path);
    }
    return FFileHelper::SaveArrayToFile(Output, *OutputFile) ? FString() : TEXT("Could not write the cooked geometry map.");
}

void RestoreHumanDuckLiveWardrobeGeometry(AActor& Character)
{
    if (!Shape || Shape->Actor.Get() != &Character)
        return;
    for (FLocalWardrobeMesh* Slot : { &Shape->Top, &Shape->Bottom })
    {
        if (Slot->CanApply(0))
            Slot->Apply({});
        *Slot = {};
    }
}

FString UHumanDuckLumenShapeLibrary::ApplyShape(AActor* Character, const FString& ShapeFile, int64 Revision)
{
    if (!IsValid(Character) || !Character->HasAnyFlags(RF_Transient))
        return TEXT("A transient assembled HumanDuck character is required for live geometry.");

    const int64 Size = IFileManager::Get().FileSize(*ShapeFile);
    TArray<uint8> Bytes;
    if (Size < sizeof(FShapeHeader) || Size > 8 * 1024 * 1024 ||
        !FFileHelper::LoadFileToArray(Bytes, *ShapeFile) || Bytes.Num() != Size)
        return TEXT("Could not read the current live DNA geometry file.");
    FShapeHeader Header;
    FMemory::Memcpy(&Header, Bytes.GetData(), sizeof(Header));
    if (Header.Magic != 0x48534448 || (Header.Version != 1 && Header.Version != 2) || Header.Revision != Revision)
        return TEXT("The live DNA geometry file does not match its revision.");
    FWardrobeCounts Wardrobe{};
    int64 HeaderSize = sizeof(Header);
    if (Header.Version == 2)
    {
        HeaderSize += sizeof(Wardrobe);
        if (Size < HeaderSize)
            return TEXT("The live wardrobe geometry file is missing its vertex counts.");
        FMemory::Memcpy(&Wardrobe, Bytes.GetData() + sizeof(Header), sizeof(Wardrobe));
    }
    const int64 Entries = int64(Header.FaceCount) + Header.BodyCount;
    const int64 WardrobeVertices = int64(Wardrobe.Top) + Wardrobe.Bottom;
    if (Size != HeaderSize + Entries * sizeof(FShapeDelta) + WardrobeVertices * sizeof(FWardrobeVertex))
        return TEXT("The live DNA geometry file does not match its revision.");

    if (!Shape || Shape->Actor.Get() != Character)
    {
        auto Next = MakeUnique<FLiveShape>();
        Next->Actor = Character;
        if (!Next->Face.Initialize(*Character, TEXT("Face")) || !Next->Body.Initialize(*Character, TEXT("Body")))
            return TEXT("Could not map the assembled head and body to their original DNA vertices.");
        Shape = MoveTemp(Next);
    }

    TMap<uint64, FShapeDelta> Face, Body;
    const uint8* Data = Bytes.GetData() + HeaderSize;
    if (!ReadDeltas(Data, Header.FaceCount, Shape->Face, Face) || !ReadDeltas(Data, Header.BodyCount, Shape->Body, Body))
        return TEXT("The live DNA geometry contains invalid or unmapped position changes.");
    if ((Wardrobe.Top && !Shape->Top.Component.IsValid() && !Shape->Top.Initialize(*Character, TEXT("WardrobeTop"), TEXT("SK_WardrobeTop"))) ||
        (Wardrobe.Bottom && !Shape->Bottom.Component.IsValid() && !Shape->Bottom.Initialize(*Character, TEXT("WardrobeBottom"), TEXT("SK_WardrobeBottom"))) ||
        !Shape->Top.CanApply(Wardrobe.Top) || !Shape->Bottom.CanApply(Wardrobe.Bottom))
        return TEXT("Could not map the generated local wardrobe to the current live geometry.");
    TArray<FWardrobeVertex> Top, Bottom;
    if (!ReadWardrobe(Data, Wardrobe.Top, Top) || !ReadWardrobe(Data, Wardrobe.Bottom, Bottom))
        return TEXT("The live wardrobe geometry contains invalid positions or normals.");
    if (!Shape->Face.Apply(MoveTemp(Face)) || !Shape->Body.Apply(MoveTemp(Body)))
        return TEXT("Could not update the assembled skeletal meshes.");
    Shape->Top.Apply(Top);
    Shape->Bottom.Apply(Bottom);
    return {};
}
