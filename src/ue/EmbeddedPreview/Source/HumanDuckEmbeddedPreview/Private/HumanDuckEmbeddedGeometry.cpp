#include "HumanDuckEmbeddedGeometry.h"

#include "Algo/AllOf.h"
#include "Components/SkeletalMeshComponent.h"
#include "Engine/SkeletalMesh.h"
#include "GameFramework/Actor.h"
#include "HAL/FileManager.h"
#include "Misc/FileHelper.h"
#include "Misc/Paths.h"
#include "Rendering/SkeletalMeshRenderData.h"
#include "RenderingThread.h"
#include "RHICommandList.h"

namespace
{
struct FShapeHeader
{
    uint32 Magic, Version;
    int64 Revision;
    uint32 FaceCount, BodyCount;
};

struct FShapeDelta
{
    uint32 Mesh, Position;
    FVector3f Offset, ReferenceNormal, Normal;
};

struct FWardrobeCounts { uint32 Top, Bottom; };
struct FWardrobeVertex { FVector3f Position, Normal; };
struct FGeometryMapHeader { uint32 Count, TangentBytes, SourceCount; };

static_assert(sizeof(FShapeHeader) == 24 && sizeof(FShapeDelta) == 44 &&
    sizeof(FWardrobeCounts) == 8 && sizeof(FWardrobeVertex) == 24 && sizeof(FVector3f) == 12);

constexpr int64 MaxGeometryBytes = 8 * 1024 * 1024;
constexpr int64 MaxGeometryMapBytes = 32 * 1024 * 1024;

class FGeometryReader
{
public:
    explicit FGeometryReader(TConstArrayView<uint8> Data) : Remaining(Data) {}

    template<typename T>
    bool Read(T& Value)
    {
        if (Remaining.Num() < sizeof(T))
            return false;
        FMemory::Memcpy(&Value, Remaining.GetData(), sizeof(T));
        Remaining.RightChopInline(sizeof(T));
        return true;
    }

    template<typename T>
    bool ReadArray(TArray<T>& Values, uint32 Count)
    {
        if (Count > Remaining.Num() / sizeof(T))
            return false;
        Values.SetNumUninitialized(Count);
        if (Count)
        {
            FMemory::Memcpy(Values.GetData(), Remaining.GetData(), Count * sizeof(T));
            Remaining.RightChopInline(Count * sizeof(T));
        }
        return true;
    }

    int32 BytesLeft() const { return Remaining.Num(); }

private:
    TConstArrayView<uint8> Remaining;
};

bool LoadGeometry(const TCHAR* File, TArray<uint8>& Bytes, int64 MaxBytes = MaxGeometryBytes)
{
    const int64 Size = IFileManager::Get().FileSize(File);
    return Size > 0 && Size <= MaxBytes && FFileHelper::LoadFileToArray(Bytes, File) && Bytes.Num() == Size;
}

uint64 VertexKey(uint32 Mesh, uint32 Position)
{
    return (uint64(Mesh) << 32) | Position;
}

bool ValidNormal(const FVector3f& Normal)
{
    const float Size = Normal.SizeSquared();
    return !Normal.ContainsNaN() && Size > UE_SMALL_NUMBER && Size <= 4.f;
}

struct FGeometryBuffers
{
    TArray<FVector3f> Positions;
    TArray<uint8> Tangents;
};

struct FGeometrySlot
{
    TWeakObjectPtr<USkeletalMeshComponent> Component;
    TWeakObjectPtr<USkeletalMesh> Asset;
    FGeometryBuffers Base;
    TArray<uint64> Keys;
    TSet<uint64> MappedKeys;
    uint32 SourceCount = 0;
    bool bChanged = false;

    bool Initialize(AActor& Character, FName ComponentName, FGeometryReader& Reader, bool bOptional)
    {
        FGeometryMapHeader Header{};
        if (!Reader.Read(Header))
            return false;
        if (bOptional && !Header.Count && !Header.TangentBytes && !Header.SourceCount)
            return true;
        for (USkeletalMeshComponent* Found : TInlineComponentArray<USkeletalMeshComponent*>(&Character))
        {
            if (Found->GetFName() == ComponentName)
            {
                Component = Found;
                Asset = Found->GetSkeletalMeshAsset();
                break;
            }
        }
        const FSkeletalMeshLODRenderData* Lod = RenderLod();
        if (!Lod || !Header.Count || Header.Count != Lod->GetNumVertices() ||
            Header.TangentBytes != Header.Count * TangentStride(*Lod) ||
            (bOptional != (Header.SourceCount != 0)) || !Reader.ReadArray(Keys, Header.Count) ||
            !Reader.ReadArray(Base.Positions, Header.Count) || !Reader.ReadArray(Base.Tangents, Header.TangentBytes))
            return false;

        SourceCount = Header.SourceCount;
        if (bOptional)
            return Algo::AllOf(Keys, [this](uint64 Key) { return Key < SourceCount; });
        for (uint64 Key : Keys)
        {
            if (Key != MAX_uint64)
                MappedKeys.Add(Key);
        }
        return !MappedKeys.IsEmpty();
    }

    FSkeletalMeshLODRenderData* RenderLod() const
    {
        USkeletalMeshComponent* Target = Component.Get();
        USkeletalMesh* Mesh = Asset.Get();
        FSkeletalMeshRenderData* Render = Mesh ? Mesh->GetResourceForRendering() : nullptr;
        return Target && Target->GetSkeletalMeshAsset() == Mesh && Render && !Render->LODRenderData.IsEmpty()
            ? &Render->LODRenderData[0] : nullptr;
    }

    static uint32 TangentStride(const FSkeletalMeshLODRenderData& Lod)
    {
        return Lod.StaticVertexBuffers.StaticMeshVertexBuffer.GetUseHighPrecisionTangentBasis() ? 16 : 8;
    }

    bool ReadDeltas(FGeometryReader& Reader, uint32 Count, TMap<uint64, FShapeDelta>& Deltas) const
    {
        Deltas.Reserve(Count);
        for (uint32 Index = 0; Index < Count; ++Index)
        {
            FShapeDelta Delta{};
            if (!Reader.Read(Delta) || Delta.Offset.ContainsNaN() || Delta.Offset.SizeSquared() > FMath::Square(250.f) ||
                !ValidNormal(Delta.ReferenceNormal) || !ValidNormal(Delta.Normal))
                return false;
            const uint64 Key = VertexKey(Delta.Mesh, Delta.Position);
            if (MappedKeys.Contains(Key))
            {
                if (Deltas.Contains(Key))
                    return false;
                Deltas.Add(Key, Delta);
            }
        }
        return !Count || !Deltas.IsEmpty();
    }

    bool ReadWardrobe(FGeometryReader& Reader, uint32 Count, TArray<FWardrobeVertex>& Vertices) const
    {
        return (!Count || Count == SourceCount) && Reader.ReadArray(Vertices, Count) &&
            Algo::AllOf(Vertices, [](const FWardrobeVertex& Vertex)
            {
                return !Vertex.Position.ContainsNaN() && Vertex.Position.GetAbsMax() <= 10000.f && ValidNormal(Vertex.Normal);
            });
    }

    bool CanApply(bool bHasChanges) const
    {
        const FSkeletalMeshLODRenderData* Lod = RenderLod();
        return (!bHasChanges && !bChanged) || (Lod && Lod->GetNumVertices() == Keys.Num() &&
            Lod->IsDataReady() && Lod->StaticVertexBuffers.PositionVertexBuffer.GetStride() == sizeof(FVector3f));
    }

    template<typename TPacked>
    static void RotateTangent(uint8* Data, const FVector3f& From, const FVector3f& To)
    {
        using FTangent = TStaticMeshVertexTangentDatum<TPacked>;
        FTangent Packed;
        FMemory::Memcpy(&Packed, Data, sizeof(Packed));
        const FVector3f OriginalNormal(Packed.GetTangentZ());
        const FVector3f Source = From.IsNearlyZero() ? OriginalNormal.GetSafeNormal() : From.GetSafeNormal();
        const FVector3f Target = To.GetSafeNormal();
        if (Source.Equals(Target, 0.0001f))
            return;
        const FQuat4f Rotation = FQuat4f::FindBetweenNormals(Source, Target);
        Packed.SetTangents(Rotation.RotateVector(Packed.GetTangentX()), Rotation.RotateVector(Packed.GetTangentY()),
            Rotation.RotateVector(OriginalNormal));
        FMemory::Memcpy(Data, &Packed, sizeof(Packed));
    }

    void Apply(const TMap<uint64, FShapeDelta>& Deltas, const TArray<FWardrobeVertex>& Wardrobe)
    {
        const bool bHasChanges = !Deltas.IsEmpty() || !Wardrobe.IsEmpty();
        if (!bHasChanges && !bChanged)
            return;
        TRefCountPtr<FSkeletalMeshLODRenderData> Lod = RenderLod();
        check(Lod);
        FGeometryBuffers Buffers = Base;
        const uint32 Stride = TangentStride(*Lod);
        for (int32 Index = 0; bHasChanges && Index < Keys.Num(); ++Index)
        {
            const FShapeDelta* Delta = Wardrobe.IsEmpty() ? Deltas.Find(Keys[Index]) : nullptr;
            if (!Delta && Wardrobe.IsEmpty())
                continue;
            const FWardrobeVertex* Vertex = Wardrobe.IsEmpty() ? nullptr : &Wardrobe[static_cast<int32>(Keys[Index])];
            Buffers.Positions[Index] = Vertex ? Vertex->Position : Base.Positions[Index] + Delta->Offset;
            const FVector3f From = Vertex ? FVector3f::ZeroVector : Delta->ReferenceNormal;
            const FVector3f To = Vertex ? Vertex->Normal : Delta->Normal;
            uint8* Tangent = Buffers.Tangents.GetData() + Index * Stride;
            if (Stride == 16)
                RotateTangent<FPackedRGBA16N>(Tangent, From, To);
            else
                RotateTangent<FPackedNormal>(Tangent, From, To);
        }
        // Keep the existing vertex factories, skin weights and Groom roots. Replace only their reference inputs.
        ENQUEUE_RENDER_COMMAND(HumanDuckEmbeddedShapeBuffers)(
            [Lod = MoveTemp(Lod), Buffers = MoveTemp(Buffers)](FRHICommandListImmediate& Commands)
            {
                FPositionVertexBuffer& Positions = Lod->StaticVertexBuffers.PositionVertexBuffer;
                FStaticMeshVertexBuffer& Tangents = Lod->StaticVertexBuffers.StaticMeshVertexBuffer;
                const uint32 PositionBytes = Buffers.Positions.Num() * sizeof(FVector3f);
                const uint32 TangentBytes = Buffers.Tangents.Num();
                if (Positions.GetAllowCPUAccess() && Positions.GetVertexData())
                    FMemory::Memcpy(Positions.GetVertexData(), Buffers.Positions.GetData(), PositionBytes);
                if (Tangents.GetAllowCPUAccess() && Tangents.GetTangentData())
                    FMemory::Memcpy(Tangents.GetTangentData(), Buffers.Tangents.GetData(), TangentBytes);
                void* PositionsGpu = Commands.LockBuffer(Positions.VertexBufferRHI, 0, PositionBytes, RLM_WriteOnly);
                FMemory::Memcpy(PositionsGpu, Buffers.Positions.GetData(), PositionBytes);
                Commands.UnlockBuffer(Positions.VertexBufferRHI);
                void* TangentsGpu = Commands.LockBuffer(Tangents.TangentsVertexBuffer.VertexBufferRHI, 0, TangentBytes, RLM_WriteOnly);
                FMemory::Memcpy(TangentsGpu, Buffers.Tangents.GetData(), TangentBytes);
                Commands.UnlockBuffer(Tangents.TangentsVertexBuffer.VertexBufferRHI);
            });
        Component->ClearMotionVector();
        Component->MarkRenderDynamicDataDirty();
        bChanged = bHasChanges;
    }
};

struct FGeometryState
{
    TWeakObjectPtr<AActor> Actor;
    FGeometrySlot Face, Body, Top, Bottom;
    int64 Revision = 0;

    bool Initialize(AActor& Character)
    {
        const FString Path = FPaths::Combine(FPaths::ProjectDir(), TEXT("Binaries/Win64/GeometryMap.bin"));
        TArray<uint8> Bytes;
        if (!LoadGeometry(*Path, Bytes, MaxGeometryMapBytes))
            return false;
        FGeometryReader Reader(Bytes);
        uint32 Magic = 0, Version = 0;
        if (!Reader.Read(Magic) || !Reader.Read(Version) || Magic != 0x4d474448 || Version != 1 ||
            !Face.Initialize(Character, TEXT("Face"), Reader, false) || !Body.Initialize(Character, TEXT("Body"), Reader, false) ||
            !Top.Initialize(Character, TEXT("WardrobeTop"), Reader, true) || !Bottom.Initialize(Character, TEXT("WardrobeBottom"), Reader, true) ||
            Reader.BytesLeft() != 0)
            return false;
        Actor = &Character;
        return true;
    }
};

TUniquePtr<FGeometryState> State;
}

FString HumanDuckEmbeddedApplyShape(AActor& Character, const TCHAR* ShapeFile, int64 Revision)
{
    TArray<uint8> Bytes;
    if (!ShapeFile || !*ShapeFile || Revision <= 0 || !LoadGeometry(ShapeFile, Bytes))
        return TEXT("Could not read the embedded shape file.");
    return HumanDuckEmbeddedApplyShapeBytes(Character, Bytes, Revision);
}

FString HumanDuckEmbeddedApplyShapeBytes(AActor& Character, TConstArrayView<uint8> Bytes, int64 Revision)
{
    if (Revision <= 0 || Bytes.IsEmpty() || Bytes.Num() > MaxGeometryBytes)
        return TEXT("The embedded shape data is empty or too large.");
    FGeometryReader Reader(Bytes);
    FShapeHeader Header{};
    FWardrobeCounts Wardrobe{};
    if (!Reader.Read(Header) || Header.Magic != 0x48534448 || Header.Revision != Revision ||
        (Header.Version != 1 && Header.Version != 2) || (Header.Version == 2 && !Reader.Read(Wardrobe)) ||
        Reader.BytesLeft() != (int64(Header.FaceCount) + Header.BodyCount) * sizeof(FShapeDelta) +
            (int64(Wardrobe.Top) + Wardrobe.Bottom) * sizeof(FWardrobeVertex))
        return TEXT("The embedded shape data does not match its revision and counts.");

    if (!State || State->Actor.Get() != &Character)
    {
        auto Next = MakeUnique<FGeometryState>();
        if (!Next->Initialize(Character))
            return TEXT("The staged DNA geometry map could not be matched to the assembled character.");
        State = MoveTemp(Next);
    }
    TMap<uint64, FShapeDelta> Face, Body;
    TArray<FWardrobeVertex> Top, Bottom;
    if (!State->Face.ReadDeltas(Reader, Header.FaceCount, Face) || !State->Body.ReadDeltas(Reader, Header.BodyCount, Body) ||
        !State->Top.ReadWardrobe(Reader, Wardrobe.Top, Top) || !State->Bottom.ReadWardrobe(Reader, Wardrobe.Bottom, Bottom) ||
        !State->Face.CanApply(!Face.IsEmpty()) || !State->Body.CanApply(!Body.IsEmpty()) ||
        !State->Top.CanApply(!Top.IsEmpty()) || !State->Bottom.CanApply(!Bottom.IsEmpty()))
        return TEXT("The embedded shape contains invalid or incompatible head, body or wardrobe vertices.");

    State->Face.Apply(Face, {});
    State->Body.Apply(Body, {});
    State->Top.Apply({}, Top);
    State->Bottom.Apply({}, Bottom);
    State->Revision = Revision;
    return {};
}

int64 HumanDuckEmbeddedShapeRevision()
{
    return State && State->Actor.IsValid() ? State->Revision : 0;
}
