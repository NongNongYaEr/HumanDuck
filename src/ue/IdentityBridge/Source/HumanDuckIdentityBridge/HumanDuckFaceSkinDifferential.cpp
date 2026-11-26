#include "HumanDuckFaceSkinDifferential.h"
#include "HumanDuckIdentityDnaLayout.h"

#include "DNAUtils.h"
#include "Dom/JsonObject.h"
#include "Misc/FileHelper.h"
#include "dna/BinaryStreamWriter.h"
#include "dna/Reader.h"
#include "status/Status.h"
#include "trio/streams/MemoryStream.h"

namespace
{
constexpr int32 CollarCounts[] = {92, 92, 46, 46, 22, 22, 16, 16};

template<typename T>
bool SameBytes(TArrayView<const T> A, TArrayView<const T> B)
{
    return A.Num() == B.Num() && (A.IsEmpty() || FMemory::Memcmp(A.GetData(), B.GetData(), A.Num() * sizeof(T)) == 0);
}

FVector UpAxis(const dna::CoordinateSystem& System)
{
    const auto Sign = [](dna::Direction Direction)
    {
        return Direction == dna::Direction::up ? 1.0 : Direction == dna::Direction::down ? -1.0 : 0.0;
    };
    return {Sign(System.x), Sign(System.y), Sign(System.z)};
}

// DNA writers take native file coordinates. The legacy IDNAReader adapter swaps Y/Z.
FVector RawVertex(const IDNAReader& Dna, uint16 Mesh, uint32 Index)
{
    const auto P = Dna.Unwrap()->getVertexPosition(Mesh, Index);
    return {P.x, P.y, P.z};
}

bool ReadCollar(const IDNAReader& Donor, uint16 Mesh, int32 Expected, TBitArray<>& Out)
{
    const uint32 VertexCount = Donor.GetVertexPositionCount(Mesh);
    TMap<uint64, int32> EdgeUse;
    for (uint32 Face = 0; Face < Donor.GetFaceCount(Mesh); ++Face)
    {
        const auto Polygon = Donor.GetFaceVertexLayoutIndices(Mesh, Face);
        for (int32 Corner = 0; Corner < Polygon.Num(); ++Corner)
        {
            const uint32 A = Donor.GetVertexLayout(Mesh, Polygon[Corner]).Position;
            const uint32 B = Donor.GetVertexLayout(Mesh, Polygon[(Corner + 1) % Polygon.Num()]).Position;
            if (A >= VertexCount || B >= VertexCount)
                return false;
            if (A != B)
                ++EdgeUse.FindOrAdd((uint64(FMath::Min(A, B)) << 32) | FMath::Max(A, B));
        }
    }
    TMap<uint32, TArray<uint32, TInlineAllocator<2>>> Links;
    int32 OpenEdges = 0;
    for (const auto& Edge : EdgeUse)
        if (Edge.Value == 1)
        {
            ++OpenEdges;
            const uint32 A = Edge.Key >> 32, B = uint32(Edge.Key);
            Links.FindOrAdd(A).Add(B);
            Links.FindOrAdd(B).Add(A);
        }
    if (OpenEdges != Expected || Links.Num() != Expected)
        return false;
    Out.Init(false, VertexCount);
    uint32 Previous = MAX_uint32;
    const uint32 First = Links.CreateConstIterator().Key();
    uint32 Current = First;
    for (int32 Step = 0; Step < Expected; ++Step)
    {
        const auto* Next = Links.Find(Current);
        if (Out[Current] || !Next || Next->Num() != 2)
            return false;
        Out[Current] = true;
        const uint32 Candidate = (*Next)[0] == Previous ? (*Next)[1] : (*Next)[0];
        Previous = Current;
        Current = Candidate;
    }
    return Current == First;
}

void TransferNormals(const IDNAReader& Donor, uint16 Mesh, TConstArrayView<dna::Position> Positions,
    const TBitArray<>& Locked, dna::BinaryStreamWriter& Writer)
{
    const uint32 NormalCount = Donor.GetVertexNormalCount(Mesh);
    TArray<FVector> OldSums, NewSums;
    OldSums.SetNumZeroed(NormalCount);
    NewSums.SetNumZeroed(NormalCount);
    TBitArray<> Protected(false, NormalCount);
    const auto Moved = [&Positions](int32 Index)
    {
        const auto& P = Positions[Index];
        return FVector(P.x, P.y, P.z);
    };
    for (uint32 Face = 0; Face < Donor.GetFaceCount(Mesh); ++Face)
    {
        const auto Polygon = Donor.GetFaceVertexLayoutIndices(Mesh, Face);
        if (Polygon.Num() < 3)
            continue;
        const auto A = Donor.GetVertexLayout(Mesh, Polygon[0]);
        const FVector OldA = RawVertex(Donor, Mesh, A.Position), NewA = Moved(A.Position);
        for (int32 Corner = 1; Corner + 1 < Polygon.Num(); ++Corner)
        {
            const auto B = Donor.GetVertexLayout(Mesh, Polygon[Corner]);
            const auto C = Donor.GetVertexLayout(Mesh, Polygon[Corner + 1]);
            const FVector OldCross = FVector::CrossProduct(RawVertex(Donor, Mesh, B.Position) - OldA,
                RawVertex(Donor, Mesh, C.Position) - OldA);
            const FVector NewCross = FVector::CrossProduct(Moved(B.Position) - NewA, Moved(C.Position) - NewA);
            for (const auto& CornerLayout : {A, B, C})
            {
                OldSums[CornerLayout.Normal] += OldCross;
                NewSums[CornerLayout.Normal] += NewCross;
                if (Locked[CornerLayout.Position])
                    Protected[CornerLayout.Normal] = true;
            }
        }
    }
    TArray<dna::Normal> Normals;
    Normals.Reserve(NormalCount);
    for (uint32 Normal = 0; Normal < NormalCount; ++Normal)
    {
        const auto StoredNormal = Donor.Unwrap()->getVertexNormal(Mesh, Normal);
        const FVector Authored(StoredNormal.x, StoredNormal.y, StoredNormal.z);
        FVector Result = Authored;
        if (!Protected[Normal] && !OldSums[Normal].IsNearlyZero() && !NewSums[Normal].IsNearlyZero())
        {
            FVector A = OldSums[Normal].GetSafeNormal(), B = NewSums[Normal].GetSafeNormal();
            if (FVector::DotProduct(Authored, A) < 0)
            {
                A *= -1;
                B *= -1;
            }
            if (!A.Equals(B, 1.e-8))
                Result = (Authored + B - A).GetSafeNormal(SMALL_NUMBER, Authored);
        }
        Normals.Add({float(Result.X), float(Result.Y), float(Result.Z)});
    }
    Writer.setVertexNormals(Mesh, Normals.GetData(), NormalCount);
}

bool ComparePreservedRig(const IDNAReader& Donor, const IDNAReader& Result)
{
    TArray<uint8> Before, After;
    constexpr EDNADataLayer NonGeometry = EDNADataLayer::RBFBehavior | EDNADataLayer::MachineLearnedBehavior;
    SaveDNAToBuffer(&Donor, NonGeometry, Before);
    SaveDNAToBuffer(&Result, NonGeometry, After);
    if (Before.IsEmpty() || Before != After)
        return false;
    for (uint16 Mesh = 0; Mesh < Donor.GetMeshCount(); ++Mesh)
    {
        for (uint32 V = 0; V < Donor.GetSkinWeightsCount(Mesh); ++V)
            if (!SameBytes(Donor.GetSkinWeightsValues(Mesh, V), Result.GetSkinWeightsValues(Mesh, V)) ||
                !SameBytes(Donor.GetSkinWeightsJointIndices(Mesh, V), Result.GetSkinWeightsJointIndices(Mesh, V)))
                return false;
        for (uint16 Shape = 0; Shape < Donor.GetBlendShapeTargetCount(Mesh); ++Shape)
            if (Donor.GetBlendShapeChannelIndex(Mesh, Shape) != Result.GetBlendShapeChannelIndex(Mesh, Shape) ||
                !SameBytes(Donor.GetBlendShapeTargetVertexIndices(Mesh, Shape), Result.GetBlendShapeTargetVertexIndices(Mesh, Shape)) ||
                !SameBytes(Donor.GetBlendShapeTargetDeltaXs(Mesh, Shape), Result.GetBlendShapeTargetDeltaXs(Mesh, Shape)) ||
                !SameBytes(Donor.GetBlendShapeTargetDeltaYs(Mesh, Shape), Result.GetBlendShapeTargetDeltaYs(Mesh, Shape)) ||
                !SameBytes(Donor.GetBlendShapeTargetDeltaZs(Mesh, Shape), Result.GetBlendShapeTargetDeltaZs(Mesh, Shape)))
                return false;
        if (Donor.GetVertexTextureCoordinateCount(Mesh) != Result.GetVertexTextureCoordinateCount(Mesh) ||
            Donor.GetVertexNormalCount(Mesh) != Result.GetVertexNormalCount(Mesh))
            return false;
        for (uint32 Uv = 0; Uv < Donor.GetVertexTextureCoordinateCount(Mesh); ++Uv)
        {
            const auto A = Donor.GetVertexTextureCoordinate(Mesh, Uv), B = Result.GetVertexTextureCoordinate(Mesh, Uv);
            if (A.U != B.U || A.V != B.V)
                return false;
        }
        for (uint32 Layout = 0; Layout < Donor.GetVertexLayoutCount(Mesh); ++Layout)
        {
            const auto A = Donor.GetVertexLayout(Mesh, Layout), B = Result.GetVertexLayout(Mesh, Layout);
            if (A.Normal != B.Normal || A.TextureCoordinate != B.TextureCoordinate)
                return false;
        }
    }
    return true;
}
}

bool HumanDuckFaceSkinProof::WriteDonorDifferential(const IDNAReader& Donor, const IDNAReader& Neutral,
    const IDNAReader& Creator, const FString& Output, const TSharedRef<FJsonObject>& Report, FString& Error)
{
    const auto Fail = [&Error](const TCHAR* Message) { Error = Message; return false; };
    const FVector Up = UpAxis(Donor.Unwrap()->getCoordinateSystem());
    if (Up.IsZero() || Donor.GetLODCount() != UE_ARRAY_COUNT(CollarCounts))
        return Fail(TEXT("The donor has no supported eight-LOD collar coordinate system."));
    const double ToMm = Donor.GetTranslationUnit() == ETranslationUnit::CM ? 10.0 : 1000.0;
    TMap<uint16, TBitArray<>> Collars;
    double CollarTop = -UE_DOUBLE_BIG_NUMBER;
    for (uint16 Lod = 0; Lod < UE_ARRAY_COUNT(CollarCounts); ++Lod)
    {
        const FString Name = FString::Printf(TEXT("head_lod%d_mesh"), Lod);
        uint16 HeadMesh = MAX_uint16;
        for (const uint16 Mesh : Donor.GetMeshIndicesForLOD(Lod))
            if (Donor.GetMeshName(Mesh) == Name)
                HeadMesh = Mesh;
        if (HeadMesh == MAX_uint16)
            return Fail(TEXT("The donor is missing a canonical head skin LOD."));
        auto& Ring = Collars.Add(HeadMesh);
        if (!ReadCollar(Donor, HeadMesh, CollarCounts[Lod], Ring))
            return Fail(TEXT("The donor does not contain the expected closed open-boundary collar."));
        for (TConstSetBitIterator<> Bit(Ring); Bit; ++Bit)
            CollarTop = FMath::Max(CollarTop, FVector::DotProduct(RawVertex(Donor, HeadMesh, Bit.GetIndex()), Up));
    }

    auto Stream = pma::makeScoped<trio::MemoryStream>();
    auto Writer = pma::makeScoped<dna::BinaryStreamWriter>(Stream.get());
    Writer->setFrom(Donor.Unwrap(), dna::DataLayer::All, dna::UnknownLayerPolicy::Preserve);
    int32 Changed = 0;
    const double LockHeight = CollarTop + 2.0 / ToMm;
    for (const auto& Item : Collars)
    {
        const uint16 Mesh = Item.Key;
        const uint32 Count = Donor.GetVertexPositionCount(Mesh);
        TArray<dna::Position> Positions;
        Positions.Reserve(Count);
        TBitArray<> Locked(false, Count);
        for (uint32 Vertex = 0; Vertex < Count; ++Vertex)
        {
            const FVector Base = RawVertex(Donor, Mesh, Vertex);
            const double Distance = (FVector::DotProduct(Base, Up) - LockHeight) * ToMm;
            Locked[Vertex] = Item.Value[Vertex] || Distance <= 0;
            const double Weight = Locked[Vertex] ? 0 : FMath::SmoothStep(0.0, 60.0, Distance);
            const FVector Delta = (RawVertex(Creator, Mesh, Vertex) - RawVertex(Neutral, Mesh, Vertex)) * Weight;
            const FVector P = Base + Delta;
            if (P.ContainsNaN())
                return Fail(TEXT("The Creator differential contained a non-finite position."));
            Changed += Delta.SizeSquared() * ToMm * ToMm > 1.e-6 ? 1 : 0;
            Positions.Add({float(P.X), float(P.Y), float(P.Z)});
        }
        Writer->setVertexPositions(Mesh, Positions.GetData(), Count);
        TransferNormals(Donor, Mesh, Positions, Locked, *Writer.get());
    }
    Writer->write();
    if (Changed == 0 || !dna::Status::isOk() || Stream->size() == 0 || Stream->size() > MAX_int32)
        return Fail(TEXT("The donor-preserving high-frequency differential could not be serialized."));
    TArray<uint8> Bytes;
    Bytes.SetNumUninitialized(static_cast<int32>(Stream->size()));
    Stream->seek(0);
    if (Stream->read(reinterpret_cast<char*>(Bytes.GetData()), Bytes.Num()) != static_cast<size_t>(Bytes.Num()))
        return Fail(TEXT("The donor-preserving face DNA could not be read back from its stream."));
    const FString Filename = TEXT("head-hf-donor-differential.dna");
    const FString Path = Output / Filename;
    if (!FFileHelper::SaveArrayToFile(Bytes, *Path))
        return Fail(TEXT("The donor-preserving face DNA could not be saved."));
    const auto Result = ReadDNAFromFile(Path);
    if (!Result || HumanDuckIdentityDna::RigLayoutDifference(*Result, Donor) || !ComparePreservedRig(Donor, *Result))
        return Fail(TEXT("Donor joint, behavior, skin, corrective, or UV data changed during the differential."));

    double CollarMax = 0, CollarNormalMax = 0, UnchangedMeshMax = 0, HeadMax = 0;
    int32 CollarVertexCount = 0;
    for (uint16 Mesh = 0; Mesh < Donor.GetMeshCount(); ++Mesh)
    {
        const TBitArray<>* Collar = Collars.Find(Mesh);
        if (Collar)
            for (uint32 Layout = 0; Layout < Donor.GetVertexLayoutCount(Mesh); ++Layout)
            {
                const auto L = Donor.GetVertexLayout(Mesh, Layout);
                if ((*Collar)[L.Position])
                    CollarNormalMax = FMath::Max(CollarNormalMax, FVector::Distance(
                        Donor.GetVertexNormal(Mesh, L.Normal), Result->GetVertexNormal(Mesh, L.Normal)));
            }
        for (uint32 Vertex = 0; Vertex < Donor.GetVertexPositionCount(Mesh); ++Vertex)
        {
            const double Move = FVector::Distance(Donor.GetVertexPosition(Mesh, Vertex), Result->GetVertexPosition(Mesh, Vertex)) * ToMm;
            if (!Collar)
                UnchangedMeshMax = FMath::Max(UnchangedMeshMax, Move);
            else if ((*Collar)[Vertex])
            {
                ++CollarVertexCount;
                CollarMax = FMath::Max(CollarMax, Move);
            }
            else
                HeadMax = FMath::Max(HeadMax, Move);
        }
    }
    const auto Proof = MakeShared<FJsonObject>();
    Proof->SetStringField(TEXT("file"), Filename);
    Proof->SetBoolField(TEXT("unchanged_joint_and_rig_bytes"), true);
    Proof->SetBoolField(TEXT("unchanged_skin_weights_correctives_and_uvs"), true);
    Proof->SetNumberField(TEXT("head_vertices_over_micron_all_lods"), Changed);
    Proof->SetNumberField(TEXT("head_max_mm"), HeadMax);
    Proof->SetNumberField(TEXT("collar_vertices_all_lods"), CollarVertexCount);
    Proof->SetNumberField(TEXT("collar_max_mm"), CollarMax);
    Proof->SetNumberField(TEXT("collar_normal_vector_max"), CollarNormalMax);
    Proof->SetNumberField(TEXT("non_skin_mesh_max_mm"), UnchangedMeshMax);
    Proof->SetNumberField(TEXT("neck_fade_mm"), 60);
    Report->SetObjectField(TEXT("donor_differential"), Proof);
    if (CollarMax != 0 || CollarNormalMax != 0 || UnchangedMeshMax != 0 || HeadMax <= .001)
        return Fail(TEXT("The donor differential did not leave the collar and every attachment mesh exactly unchanged."));
    return true;
}
