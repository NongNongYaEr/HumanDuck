#include "HumanDuckOfflineWardrobe.h"

#include "Algo/Find.h"
#include "Components/SkinnedMeshComponent.h"
#include "Dom/JsonObject.h"
#include "EdGraph/EdGraph.h"
#include "EdGraphSchema_K2.h"
#include "Engine/Blueprint.h"
#include "Engine/SkeletalMesh.h"
#include "Engine/StaticMesh.h"
#include "GroomAsset.h"
#include "GroomBindingAsset.h"
#include "GroomBindingCompiler.h"
#include "GroomRBFDeformer.h"
#include "HAL/FileManager.h"
#include "HairAttributes.h"
#include "HairDescription.h"
#include "HairStrandsCore.h"
#include "K2Node_CallFunction.h"
#include "K2Node_FunctionEntry.h"
#include "K2Node_VariableGet.h"
#include "Kismet2/BlueprintEditorUtils.h"
#include "Materials/Material.h"
#include "Materials/MaterialExpressionHairAttributes.h"
#include "Materials/MaterialExpressionPower.h"
#include "Materials/MaterialExpressionScalarParameter.h"
#include "Materials/MaterialExpressionVertexColor.h"
#include "Materials/MaterialInterface.h"
#include "Misc/FileHelper.h"
#include "Misc/PackageName.h"
#include "Rendering/SkeletalMeshLODModel.h"
#include "Rendering/SkeletalMeshModel.h"
#include "Rendering/SkeletalMeshRenderData.h"
#include "Serialization/JsonReader.h"
#include "Serialization/JsonSerializer.h"
#include "SkeletalMeshAttributes.h"
#include "UObject/Package.h"
#include "AssetCompilingManager.h"

namespace
{
constexpr int64 FileLimit = 96 * 1024 * 1024;
constexpr int32 VertexLimit = 60000;
constexpr int32 IndexLimit = 240000;
using FJsonValues = TArray<TSharedPtr<FJsonValue>>;
constexpr int32 MaxWardrobeInfluences = 8;
using FWeights = TArray<UE::AnimationCore::FBoneWeight, TInlineAllocator<MaxWardrobeInfluences>>;

struct FVertex
{
    FVector3f Position;
    FVector3f Normal;
    FVector3f Color;
    FWeights Weights;
};

struct FRigWitness
{
    FVector Source;
    FVector Target;
};

struct FCoordinateMap
{
    FIntVector Axes = FIntVector(0, 1, 2);
    FVector Signs = FVector::OneVector;
    FVector Offset = FVector::ZeroVector;

    FVector Vector(const FVector& Value) const
    {
        return FVector(Value[Axes.X], Value[Axes.Y], Value[Axes.Z]) * Signs;
    }
};

bool Number(const TSharedPtr<FJsonValue>& Value, double& Out, double Min, double Max)
{
    return Value && Value->Type == EJson::Number && Value->TryGetNumber(Out) &&
        FMath::IsFinite(Out) && Out >= Min && Out <= Max;
}

bool Vector(const FJsonValues& Values, int32 Start, FVector& Out, double Min, double Max)
{
    return Number(Values[Start], Out.X, Min, Max) && Number(Values[Start + 1], Out.Y, Min, Max) &&
        Number(Values[Start + 2], Out.Z, Min, Max);
}

bool Vector(const TSharedPtr<FJsonValue>& Value, FVector& Out, double Min, double Max)
{
    const FJsonValues* Values = nullptr;
    return Value && Value->TryGetArray(Values) && Values && Values->Num() == 3 &&
        Vector(*Values, 0, Out, Min, Max);
}

bool GroomObjectPath(const FString& Path)
{
    return Path.Len() <= 512 && !Path.Contains(TEXT(":")) && FPackageName::IsValidObjectPath(Path);
}

bool ReadAuthoredGroom(const FJsonObject& Item, FHumanDuckAuthoredGroom& Out)
{
    const TSharedPtr<FJsonObject>* Fields = nullptr;
    if (!Item.TryGetObjectField(TEXT("authored_groom"), Fields) || !Fields || !Fields->IsValid())
        return false;
    const FJsonObject& Descriptor = *Fields->Get();
    for (const auto& Field : Descriptor.Values)
        if (Field.Key != TEXT("groom") && Field.Key != TEXT("source_mesh") && Field.Key != TEXT("binding") &&
            Field.Key != TEXT("matching_section") && Field.Key != TEXT("materials"))
            return false;
    const auto ReadPath = [&](const TCHAR* Key, FString& Path)
    {
        return Descriptor.TryGetStringField(Key, Path) && GroomObjectPath(Path);
    };
    if (!ReadPath(TEXT("groom"), Out.Groom) ||
        (Descriptor.HasField(TEXT("source_mesh")) && !ReadPath(TEXT("source_mesh"), Out.SourceMesh)) ||
        (Descriptor.HasField(TEXT("binding")) && !ReadPath(TEXT("binding"), Out.Binding)))
        return false;
    if (Descriptor.HasField(TEXT("matching_section")))
    {
        double Section = 0;
        if (!Number(Descriptor.TryGetField(TEXT("matching_section")), Section, 0, 63) || Section != FMath::FloorToDouble(Section))
            return false;
        Out.MatchingSection = static_cast<int32>(Section);
    }
    if (Descriptor.HasField(TEXT("materials")))
    {
        const FJsonValues* Materials = nullptr;
        if (!Descriptor.TryGetArrayField(TEXT("materials"), Materials) || Materials->Num() < 1 || Materials->Num() > 32)
            return false;
        for (const auto& Material : *Materials)
        {
            FString Path;
            if (!Material || (!Material->IsNull() && (!Material->TryGetString(Path) || !GroomObjectPath(Path))))
                return false;
            Out.Materials.Add(MoveTemp(Path));
        }
    }
    return true;
}

bool ResolveCoordinateMap(const FJsonValues& Data, const FReferenceSkeleton& Skeleton,
    const TMap<FName, FVector>* WitnessShiftsCm, FCoordinateMap& Out, FString& Error, double ToleranceCm = 1.5)
{
    if (Data.Num() < 3 || Data.Num() > 20)
        return false;
    const TArray<FTransform>& Local = Skeleton.GetRawRefBonePose();
    TArray<FTransform> World;
    World.Reserve(Local.Num());
    for (int32 Bone = 0; Bone < Local.Num(); ++Bone)
    {
        const int32 Parent = Skeleton.GetRawParentIndex(Bone);
        World.Add(Parent == INDEX_NONE ? Local[Bone] : Local[Bone] * World[Parent]);
    }
    TArray<FRigWitness> Witness;
    TSet<int32> SeenBones;
    for (const TSharedPtr<FJsonValue>& Entry : Data)
    {
        const FJsonValues* Row = nullptr;
        FString Name;
        FVector Point;
        if (!Entry || !Entry->TryGetArray(Row) || !Row || Row->Num() != 4 ||
            !(*Row)[0]->TryGetString(Name) || Name.IsEmpty() || Name.Len() > 128 || !Vector(*Row, 1, Point, -10, 10))
            return false;
        const FName JointName(*Name, FNAME_Find);
        const int32 Bone = Skeleton.FindRawBoneIndex(JointName);
        if (Bone != INDEX_NONE && !SeenBones.Contains(Bone))
        {
            SeenBones.Add(Bone);
            const FVector Shift = WitnessShiftsCm ? WitnessShiftsCm->FindRef(JointName) : FVector::ZeroVector;
            Witness.Add({ Point * 100 + Shift, World[Bone].GetTranslation() });
        }
    }
    if (Witness.Num() < 3)
        return false;

    const FIntVector Axes[] = { {0, 1, 2}, {0, 2, 1}, {1, 0, 2}, {1, 2, 0}, {2, 0, 1}, {2, 1, 0} };
    double Best = TNumericLimits<double>::Max(), Next = Best;
    for (const FIntVector& Axis : Axes)
    {
        for (int32 Mask = 0; Mask < 8; ++Mask)
        {
            FCoordinateMap Trial { Axis, FVector((Mask & 1) ? -1 : 1, (Mask & 2) ? -1 : 1, (Mask & 4) ? -1 : 1) };
            for (const FRigWitness& Bone : Witness)
                Trial.Offset += Bone.Target - Trial.Vector(Bone.Source);
            Trial.Offset /= Witness.Num();
            double Residual = 0;
            for (const FRigWitness& Bone : Witness)
                Residual = FMath::Max(Residual, (Trial.Vector(Bone.Source) + Trial.Offset - Bone.Target).Length());
            if (Residual < Best)
            {
                Next = Best;
                Best = Residual;
                Out = Trial;
            }
            else
                Next = FMath::Min(Next, Residual);
        }
    }
    if (Best <= ToleranceCm && Next - Best > .1)
        return true;
    Error = FString::Printf(TEXT("Wardrobe bind witnesses do not match the imported MetaHuman reference skeleton "
        "(%d matched, best error %.3f cm, next error %.3f cm)."), Witness.Num(), Best, Next);
    return false;
}

bool ReadWeights(const TSharedPtr<FJsonValue>& Value, const FReferenceSkeleton& Skeleton, FWeights& Weights)
{
    const FJsonValues* Values = nullptr;
    if (!Value || !Value->TryGetArray(Values) || !Values || Values->IsEmpty() || Values->Num() > MaxWardrobeInfluences)
        return false;
    TArray<int32, TInlineAllocator<MaxWardrobeInfluences>> Bones;
    double Total = 0;
    for (const TSharedPtr<FJsonValue>& Influence : *Values)
    {
        const FJsonValues* Row = nullptr;
        double Weight;
        FString Name;
        if (!Influence || !Influence->TryGetArray(Row) || !Row || Row->Num() != 2 ||
            !(*Row)[0]->TryGetString(Name) || Name.IsEmpty() || Name.Len() > 128 ||
            !Number((*Row)[1], Weight, 0, 1) || Weight <= 0)
            return false;
        const int32 Bone = Skeleton.FindRawBoneIndex(FName(*Name, FNAME_Find));
        if (Bone == INDEX_NONE || Bones.Contains(Bone))
            return false;
        Bones.Add(Bone);
        Weights.Emplace(Bone, static_cast<float>(Weight));
        Total += Weight;
    }
    return FMath::Abs(Total - 1) <= .005;
}

bool ReadMesh(const FJsonObject& Item, const FReferenceSkeleton& Skeleton,
    const TMap<FName, FVector>* WitnessShiftsCm, TArray<FVertex>& Vertices, TArray<int32>& Indices, FString& Error)
{
    const FJsonValues *Positions = nullptr, *Normals = nullptr, *Colors = nullptr,
        *Triangles = nullptr, *Weights = nullptr, *Witness = nullptr;
    if (!Item.TryGetArrayField(TEXT("positions"), Positions) || !Item.TryGetArrayField(TEXT("normals"), Normals) ||
        !Item.TryGetArrayField(TEXT("colors"), Colors) || !Item.TryGetArrayField(TEXT("indices"), Triangles) ||
        !Item.TryGetArrayField(TEXT("weights"), Weights) || !Item.TryGetArrayField(TEXT("rig_witness"), Witness) ||
        Positions->Num() < 3 || Positions->Num() > VertexLimit || Positions->Num() != Normals->Num() ||
        Positions->Num() != Colors->Num() || Positions->Num() != Weights->Num() ||
        Triangles->Num() < 3 || Triangles->Num() > IndexLimit || Triangles->Num() % 3 != 0)
    {
        Error = TEXT("Invalid wardrobe mesh dimensions or payload size.");
        return false;
    }
    FCoordinateMap Map;
    if (!ResolveCoordinateMap(*Witness, Skeleton, WitnessShiftsCm, Map, Error))
    {
        if (Error.IsEmpty())
            Error = TEXT("Wardrobe bind witnesses do not match the imported MetaHuman reference skeleton.");
        return false;
    }
    Vertices.Reserve(Positions->Num());
    for (int32 Vertex = 0; Vertex < Positions->Num(); ++Vertex)
    {
        FVector Position, Normal, Color;
        FWeights Binding;
        if (!Vector((*Positions)[Vertex], Position, -10, 10) || !Vector((*Normals)[Vertex], Normal, -2, 2) ||
            !Vector((*Colors)[Vertex], Color, 0, 1) || Normal.IsNearlyZero() || !ReadWeights((*Weights)[Vertex], Skeleton, Binding))
        {
            Error = FString::Printf(TEXT("Invalid wardrobe vertex or unknown bone at vertex %d."), Vertex);
            return false;
        }
        Vertices.Add({ FVector3f(Map.Vector(Position * 100) + Map.Offset),
            FVector3f(Map.Vector(Normal).GetSafeNormal()), FVector3f(Color), MoveTemp(Binding) });
    }
    Indices.Reserve(Triangles->Num());
    for (const TSharedPtr<FJsonValue>& Value : *Triangles)
    {
        double Index;
        if (!Number(Value, Index, 0, Vertices.Num() - 1) || static_cast<int32>(Index) != Index)
        {
            Error = TEXT("Wardrobe triangle index is outside the vertex array.");
            return false;
        }
        Indices.Add(static_cast<int32>(Index));
    }
    return true;
}

UMaterial* NewWardrobeMaterial(const FString& Folder, const FString& Name, FString& Error, bool bTransient)
{
    if (bTransient)
        return NewObject<UMaterial>(GetTransientPackage(), NAME_None, RF_Transient);
    const FString Path = Folder / Name;
    if (FPackageName::DoesPackageExist(Path))
    {
        Error = FString::Printf(TEXT("A wardrobe material package already exists: %s."), *Name);
        return nullptr;
    }
    return NewObject<UMaterial>(CreatePackage(*Path), FName(*Name), RF_Public | RF_Standalone);
}

void SetFiberRoughness(UMaterial& Material, TOptional<float> Roughness, float Default)
{
    auto& Input = Material.GetEditorOnlyData()->Roughness;
    if (!Roughness.IsSet())
    {
        Input.UseConstant = true;
        Input.Constant = Default;
        return;
    }
    auto* Parameter = NewObject<UMaterialExpressionScalarParameter>(&Material);
    Parameter->ParameterName = TEXT("HairRoughness");
    Parameter->DefaultValue = Roughness.GetValue();
    Material.GetExpressionCollection().AddExpression(Parameter);
    Input.UseConstant = false;
    Input.Connect(0, Parameter);
}

UMaterial* MakeMaterial(const FString& Folder, const FString& Name, TOptional<float> Roughness, bool bMatteCloth,
    FString& Error, bool bTransient)
{
    UMaterial* Material = NewWardrobeMaterial(Folder, Name, Error, bTransient);
    if (!Material)
        return nullptr;
    auto* Color = NewObject<UMaterialExpressionVertexColor>(Material);
    Material->GetExpressionCollection().AddExpression(Color);
    auto* Data = Material->GetEditorOnlyData();
    Data->BaseColor.Connect(0, Color);
    SetFiberRoughness(*Material, Roughness, .72f);
    if (bMatteCloth)
    {
        // HumanDuck's local garments use diffuse vertex color in the offline viewport.
        Data->Specular.UseConstant = true;
        Data->Specular.Constant = 0.f;
    }
    Material->TwoSided = true;
    Material->SetUsageByFlag(MATUSAGE_SkeletalMesh, true);
    Material->PostEditChange();
    return Material;
}

USkeletalMesh* MakeMesh(const FString& Folder, FName Name, USkeletalMesh& Source, UMaterial& Material,
    const TArray<FVertex>& Vertices, const TArray<int32>& Indices, bool bLocalCloth, FString& Error, bool bTransient)
{
    FMeshDescription MeshDescription;
    FSkeletalMeshAttributes Attributes(MeshDescription);
    Attributes.Register();
    const FReferenceSkeleton& Skeleton = Source.GetRefSkeleton();
    const auto& BoneTransforms = Skeleton.GetRawRefBonePose();
    for (int32 Bone = 0; Bone < Skeleton.GetRawBoneNum(); ++Bone)
    {
        const FBoneID Id = Attributes.CreateBone();
        Attributes.GetBoneNames()[Id] = Skeleton.GetRawRefBoneInfo()[Bone].Name;
        Attributes.GetBoneParentIndices()[Id] = Skeleton.GetRawParentIndex(Bone);
        Attributes.GetBonePoses()[Id] = BoneTransforms[Bone];
    }
    auto Positions = Attributes.GetVertexPositions();
    auto Normals = Attributes.GetVertexInstanceNormals();
    auto Tangents = Attributes.GetVertexInstanceTangents();
    auto Signs = Attributes.GetVertexInstanceBinormalSigns();
    auto Colors = Attributes.GetVertexInstanceColors();
    auto UVs = Attributes.GetVertexInstanceUVs();
    auto Weights = Attributes.GetVertexSkinWeights();
    UVs.SetNumChannels(1);
    const FName MaterialSlot(TEXT("Wardrobe"));
    const FPolygonGroupID Group = MeshDescription.CreatePolygonGroup();
    Attributes.GetPolygonGroupMaterialSlotNames()[Group] = MaterialSlot;
    MeshDescription.ReserveNewVertices(Vertices.Num());
    FBox Bounds(ForceInit);
    for (const FVertex& Vertex : Vertices)
    {
        const FVertexID Id = MeshDescription.CreateVertex();
        Positions[Id] = Vertex.Position;
        Weights.Set(Id, Vertex.Weights);
        Bounds += FVector(Vertex.Position);
    }
    MeshDescription.ReserveNewVertexInstances(Indices.Num());
    MeshDescription.ReserveNewTriangles(Indices.Num() / 3);
    MeshDescription.ReserveNewPolygons(Indices.Num() / 3);
    int32 TriangleCount = 0;
    for (int32 Index = 0; Index < Indices.Num(); Index += 3)
    {
        int32 Corners[3] = { Indices[Index], Indices[Index + 1], Indices[Index + 2] };
        const FVertex& A = Vertices[Corners[0]], &B = Vertices[Corners[1]], &C = Vertices[Corners[2]];
        // Match Unreal's left-handed triangle normal so two-sided lighting sees the outer surface as front-facing.
        const FVector3f FaceNormal = FVector3f::CrossProduct(C.Position - A.Position, B.Position - A.Position);
        if (FaceNormal.SizeSquared() <= UE_SMALL_NUMBER)
            continue;
        if (FVector3f::DotProduct(FaceNormal, A.Normal + B.Normal + C.Normal) < 0)
            Swap(Corners[1], Corners[2]);
        FVertexInstanceID Triangle[3];
        const FVector2f TextureCorners[] = { {0, 0}, {1, 0}, {0, 1} };
        for (int32 Corner = 0; Corner < 3; ++Corner)
        {
            const FVertex& Vertex = Vertices[Corners[Corner]];
            const FVertexInstanceID Id = MeshDescription.CreateVertexInstance(FVertexID(Corners[Corner]));
            Triangle[Corner] = Id;
            Normals[Id] = Vertex.Normal;
            const FVector3f Axis = FMath::Abs(Vertex.Normal.Z) < .9f ? FVector3f::UpVector : FVector3f::RightVector;
            Tangents[Id] = FVector3f::CrossProduct(Axis, Vertex.Normal).GetSafeNormal();
            Signs[Id] = 1;
            Colors[Id] = FVector4f(Vertex.Color.X, Vertex.Color.Y, Vertex.Color.Z, 1);
            UVs.Set(Id, 0, TextureCorners[Corner]);
        }
        MeshDescription.CreatePolygon(Group, MakeArrayView(Triangle));
        ++TriangleCount;
    }
    if (!TriangleCount)
    {
        Error = TEXT("The wardrobe mesh has no usable triangles.");
        return nullptr;
    }

    TStrongObjectPtr<USkeletalMesh> Mesh(bTransient
        ? NewObject<USkeletalMesh>(GetTransientPackage(), NAME_None, RF_Transient)
        : NewObject<USkeletalMesh>(CreatePackage(*(Folder / Name.ToString())), Name, RF_Public | RF_Standalone));
    Mesh->SetSkeleton(Source.GetSkeleton());
    Mesh->SetRefSkeleton(Skeleton);
    Mesh->CalculateInvRefMatrices();
    Mesh->SetImportedBounds(FBoxSphereBounds(Bounds));
    Mesh->SetHasVertexColors(true);
    Mesh->SetVertexColorGuid(FGuid::NewGuid());
    Mesh->GetMaterials().Emplace(&Material, MaterialSlot, MaterialSlot);
    FSkeletalMeshLODInfo& Lod = Mesh->AddLODInfo();
    Lod.BuildSettings.bRecomputeNormals = false;
    Lod.BuildSettings.bRecomputeTangents = false;
    if (bLocalCloth)
    {
        // LOD 0 is the fitted garment. Automatic reduction changes its cut edges and skin weights.
        FSkeletalMeshOptimizationSettings& Reduction = Lod.ReductionSettings;
        Reduction.NumOfTrianglesPercentage = 1.f;
        Reduction.NumOfVertPercentage = 1.f;
        Reduction.MaxNumOfTriangles = MAX_uint32;
        Reduction.MaxNumOfTrianglesPercentage = MAX_uint32;
        Reduction.MaxNumOfVerts = MAX_uint32;
        Reduction.MaxNumOfVertsPercentage = MAX_uint32;
        Reduction.MaxDeviationPercentage = 0.f;
        Lod.BuildSettings.BoneInfluenceLimit = MaxWardrobeInfluences;
        Lod.BuildSettings.bUseHighPrecisionSkinWeights = true;
    }
    Mesh->GetImportedModel()->LODModels.Add(new FSkeletalMeshLODModel());
    Mesh->CreateMeshDescription(0, MoveTemp(MeshDescription));
    if (!Mesh->CommitMeshDescription(0))
    {
        Error = TEXT("Could not commit the wardrobe skeletal mesh.");
        return nullptr;
    }
    Mesh->Build();
    FAssetCompilingManager::Get().FinishCompilationForObjects({ Mesh.Get() });
    const FSkeletalMeshRenderData* RenderData = Mesh->GetResourceForRendering();
    if (!RenderData || RenderData->LODRenderData.IsEmpty() || RenderData->LODRenderData[0].GetNumVertices() == 0)
    {
        Error = TEXT("Could not build wardrobe skeletal render data.");
        return nullptr;
    }
    return Mesh.Get();
}

bool ReadGroom(const FJsonObject& Item, const USkeletalMesh& Face, const TMap<FName, FVector>& FaceWitnessShiftsCm,
    FHairDescription& Hair, FString& Error)
{
    constexpr int32 MaxCurves = 2000;
    constexpr int32 MaxCurvePoints = 8;
    const FJsonValues *Strands = nullptr, *Witness = nullptr;
    if (!Item.TryGetArrayField(TEXT("groom_strands"), Strands) || Strands->Num() < 1 || Strands->Num() > MaxCurves ||
        !Item.TryGetArrayField(TEXT("rig_witness"), Witness))
    {
        Error = TEXT("Invalid Groom curve count or missing face witnesses.");
        return false;
    }
    FCoordinateMap Map;
    if (!ResolveCoordinateMap(*Witness, Face.GetRefSkeleton(), &FaceWitnessShiftsCm, Map, Error, .05))
    {
        if (Error.IsEmpty())
            Error = TEXT("Groom face witnesses are invalid.");
        return false;
    }
    const FBox Bounds = Face.GetImportedBounds().GetBox().ExpandBy(1.0);
    for (int32 Index = 0; Index < Strands->Num(); ++Index)
    {
        const auto& Row = (*Strands)[Index];
        const TSharedPtr<FJsonObject>* Strand = nullptr;
        const FJsonValues *Points = nullptr, *Widths = nullptr;
        FVector Color, Positions[MaxCurvePoints];
        double Diameters[MaxCurvePoints];
        const bool bShape = Row && Row->TryGetObject(Strand) && Strand && Strand->IsValid() &&
            (*Strand)->Values.Num() == 3 && (*Strand)->TryGetArrayField(TEXT("points"), Points) &&
            Points->Num() >= 3 && Points->Num() <= MaxCurvePoints &&
            (*Strand)->TryGetArrayField(TEXT("widths"), Widths) && Widths->Num() == Points->Num() &&
            Vector((*Strand)->TryGetField(TEXT("color")), Color, 0., 1.);
        bool bValid = bShape;
        const int32 PointCount = bShape ? Points->Num() : 0;
        if (bShape)
        {
            double LengthCm = 0.;
            for (int32 Point = 0; Point < PointCount; ++Point)
            {
                if (!Vector((*Points)[Point], Positions[Point], -3., 3.) ||
                    !Number((*Widths)[Point], Diameters[Point], .0000001, .001))
                {
                    bValid = false;
                    break;
                }
                Positions[Point] = Map.Vector(Positions[Point] * 100.) + Map.Offset;
                bValid &= Bounds.IsInsideOrOn(Positions[Point]);
                if (Point > 0)
                {
                    const double SegmentCm = FVector::Distance(Positions[Point - 1], Positions[Point]);
                    bValid &= SegmentCm > .001;
                    LengthCm += SegmentCm;
                }
            }
            bValid &= LengthCm <= 1.5;
        }
        if (!bValid)
        {
            Error = FString::Printf(TEXT("Invalid authored Groom curve at index %d."), Index);
            return false;
        }
        const FStrandID StrandID = Hair.AddStrand();
        SetHairStrandAttribute(Hair, StrandID, HairAttribute::Strand::VertexCount, PointCount);
        SetHairStrandAttribute(Hair, StrandID, HairAttribute::Strand::GroupID, 0);
        for (int32 Point = 0; Point < PointCount; ++Point)
        {
            const FVertexID Vertex = Hair.AddVertex();
            SetHairVertexAttribute(Hair, Vertex, HairAttribute::Vertex::Position, FVector3f(Positions[Point]));
            SetHairVertexAttribute(Hair, Vertex, HairAttribute::Vertex::Width, static_cast<float>(Diameters[Point] * 100.));
            SetHairVertexAttribute(Hair, Vertex, HairAttribute::Vertex::Color, FVector3f(Color));
        }
    }
    return true;
}

UMaterial* MakeFacialGroomMaterial(const FString& Folder, const FString& Name, TOptional<float> Roughness,
    bool bEyebrows, FString& Error, bool bTransient)
{
    UMaterial* Material = NewWardrobeMaterial(Folder, Name, Error, bTransient);
    if (!Material)
        return nullptr;
    auto* Attributes = NewObject<UMaterialExpressionHairAttributes>(Material);
    const int32 BaseColorOutput = Attributes->GetOutputs().IndexOfByPredicate([](const FExpressionOutput& Output)
    {
        return Output.OutputName == TEXT("BaseColor");
    });
    if (BaseColorOutput == INDEX_NONE)
    {
        Error = TEXT("The UE Hair Attributes node does not expose the authored Groom base color.");
        return nullptr;
    }
    Material->SetShadingModel(MSM_Hair);
    Material->SetUsageByFlag(MATUSAGE_HairStrands, true);
    Material->GetExpressionCollection().AddExpression(Attributes);
    auto* Data = Material->GetEditorOnlyData();
    Data->BaseColor.Connect(BaseColorOutput, Attributes);
    if (bEyebrows)
    {
        // UE derives hair absorption from the square of log(BaseColor).
        // This exponent deepens the pigment while retaining each strand's color variation.
        auto* Pigment = NewObject<UMaterialExpressionPower>(Material);
        Pigment->Base.Connect(BaseColorOutput, Attributes);
        Pigment->ConstExponent = 1.6f;
        Material->GetExpressionCollection().AddExpression(Pigment);
        Data->BaseColor.Connect(0, Pigment);

        // The Hair shading model exposes this input as Backlit.
        Data->ClearCoat.UseConstant = true;
        Data->ClearCoat.Constant = 0.f;
    }
    // Facial fibers retain their authored color under the studio's strong specular lights.
    Data->Specular.UseConstant = true;
    Data->Specular.Constant = .08f;
    SetFiberRoughness(*Material, Roughness, .45f);
    Material->PostEditChange();
    return Material;
}

bool MakeGroom(const FHumanDuckWardrobeItem& Item, const FString& Folder, USkeletalMesh& Face, UMaterial& Material,
    FHairDescription&& Hair, FHumanDuckNativeFacialGroom& Result, FString& Error, bool bTransient)
{
    const FString GroomName = TEXT("G_HumanDuck_") + Item.GroomSuffix;
    const FString BindingName = TEXT("GB_HumanDuck_") + Item.GroomSuffix;
    const FString GroomPath = Folder / GroomName;
    const FString BindingPath = Folder / BindingName;
    if (!bTransient && (FPackageName::DoesPackageExist(GroomPath) || FPackageName::DoesPackageExist(BindingPath)))
    {
        Error = TEXT("A Groom or Binding package for this slot already exists.");
        return false;
    }
    Result.Component = FName(*(TEXT("WardrobeNative") + Item.GroomSuffix));
    Result.Groom.Reset(bTransient
        ? NewObject<UGroomAsset>(GetTransientPackage(), NAME_None, RF_Transient)
        : NewObject<UGroomAsset>(CreatePackage(*GroomPath), FName(*GroomName), RF_Public | RF_Standalone));
    UGroomAsset& Groom = *Result.Groom.Get();
    Groom.SetNumGroup(1);
    Groom.GetHairGroupsInterpolation()[0].InterpolationSettings.GuideType = EGroomGuideType::Generated;
    auto& LODs = Groom.GetHairGroupsLOD()[0].LODs;
    LODs.SetNum(1);
    LODs[0].GeometryType = EGroomGeometryType::Strands;
    LODs[0].BindingType = EGroomBindingType::Skinning;
    Groom.GetHairGroupsMaterials().Add({&Material, TEXT("Hair")});
    Groom.GetHairGroupsRendering()[0].MaterialSlotName = TEXT("Hair");
    const int32 SourceCount = Hair.GetNumStrands();
    Groom.CommitHairDescription(MoveTemp(Hair), EHairDescriptionType::Source);
    if (!Groom.CacheDerivedDatas() || Groom.GetHairGroupsInfo().Num() != 1 || Groom.GetHairGroupsInfo()[0].NumCurves != SourceCount)
    {
        Error = TEXT("UE failed to build all authored Groom curves.");
        return false;
    }
    Result.Binding.Reset(bTransient ? CreateHumanDuckTransientGroomBinding(Groom, nullptr, Face, 0)
        : FHairStrandsCore::CreateGroomBindingAsset(EGroomBindingMeshType::SkeletalMesh,
            BindingPath, nullptr, &Groom, nullptr, &Face, 100, 0));
    if (UGroomBindingAsset* Binding = Result.Binding.Get())
    {
        Binding->Build();
        UGroomBindingAsset* Pending[] = { Binding };
        FGroomBindingCompilingManager::Get().FinishCompilation(Pending);
        const auto& Groups = Binding->GetGroupInfos();
        if (Binding->IsValid() && Binding->GetTargetSkeletalMesh() == &Face && Groups.Num() == 1 &&
            Groups[0].RenRootCount == SourceCount && Groups[0].RenLODCount == Face.GetLODNum() &&
            UGroomBindingAsset::IsCompatible(&Face, Binding, true) && UGroomBindingAsset::IsCompatible(&Groom, Binding, true))
            return true;
    }
    Error = TEXT("UE failed to bind all Groom roots to the fitted face LODs.");
    return false;
}

bool FinishGroomBinding(UGroomBindingAsset& Binding, const UGroomAsset& Groom, const USkeletalMesh& Face)
{
    Binding.Build();
    UGroomBindingAsset* Pending[] = { &Binding };
    FGroomBindingCompilingManager::Get().FinishCompilation(Pending);
    return Binding.IsValid() && Binding.GetTargetSkeletalMesh() == &Face &&
        Binding.GetGroupInfos().Num() == Groom.GetHairGroupsInfo().Num() &&
        UGroomBindingAsset::IsCompatible(&Face, &Binding, true) && UGroomBindingAsset::IsCompatible(&Groom, &Binding, true);
}

bool FitAuthoredGroom(const FHumanDuckWardrobeItem& Item, const FString& Folder, USkeletalMesh& Source, USkeletalMesh& Face,
    int32 Section, FHumanDuckNativeFacialGroom& Result, FString& Error, bool bTransient)
{
    TStrongObjectPtr<UGroomAsset> Original(MoveTemp(Result.Groom));
    if (!Original->CanRebuildFromDescription())
    {
        Error = TEXT("This Groom has no editable hair description for fitting to a different face.");
        return false;
    }
    const FString GroomName = TEXT("G_HumanDuck_") + Item.GroomSuffix;
    const FString GroomPath = Folder / GroomName;
    if (!bTransient && FPackageName::DoesPackageExist(GroomPath))
    {
        Error = TEXT("A fitted Groom package for this slot already exists.");
        return false;
    }
    const auto CopyAsset = [bTransient, &Folder](auto* SourceAsset, const FString& Name)
    {
        UPackage* Package = bTransient ? GetTransientPackage() : CreatePackage(*(Folder / Name));
        const FName ObjectName = bTransient
            ? MakeUniqueObjectName(Package, SourceAsset->GetClass(), FName(Name)) : FName(Name);
        auto* Copy = DuplicateObject(SourceAsset, Package, ObjectName);
        if (bTransient)
        {
            Copy->ClearFlags(RF_Public | RF_Standalone);
            Copy->SetFlags(RF_Transient);
        }
        else
        {
            Copy->ClearFlags(RF_Transient);
            Copy->SetFlags(RF_Public | RF_Standalone);
        }
        Copy->ConditionalPostLoad();
        return Copy;
    };
    Result.Groom.Reset(CopyAsset(Original.Get(), GroomName));
    UGroomAsset* Fitted = Result.Groom.Get();
    const auto CopyMeshes = [&](auto& Descriptions, const TCHAR* Kind)
    {
        for (int32 Index = 0; Index < Descriptions.Num(); ++Index)
        {
            auto& Description = Descriptions[Index];
            if (!Description.ImportedMesh)
                continue;
            const FString MeshName = FString::Printf(TEXT("%s_%s_%d"), *GroomName, Kind, Index);
            if (!bTransient && FPackageName::DoesPackageExist(Folder / MeshName))
                return false;
            UStaticMesh* Copy = CopyAsset(Description.ImportedMesh.Get(), MeshName);
            Result.FittedMeshes.Emplace(Copy);
            Description.ImportedMesh = Copy;
        }
        return true;
    };
    if (!CopyMeshes(Fitted->GetHairGroupsCards(), TEXT("Cards")) || !CopyMeshes(Fitted->GetHairGroupsMeshes(), TEXT("Mesh")))
    {
        Error = TEXT("A fitted Groom card or mesh package for this slot already exists.");
        return false;
    }

    TArray<UObject*> FittedMeshObjects;
    for (const auto& Mesh : Result.FittedMeshes)
        FittedMeshObjects.Add(Mesh.Get());
    FAssetCompilingManager::Get().FinishCompilationForObjects(FittedMeshObjects);

    // Creator bakes the source-to-target RBF field into the editable strands and fallback geometry.
    auto& Interpolation = Fitted->GetHairGroupsInterpolation();
    const TArray<FHairGroupsInterpolation> OriginalInterpolation = Interpolation;
    bool bDecimated = false;
    for (FHairGroupsInterpolation& Group : Interpolation)
    {
        if (Group.DecimationSettings.CurveDecimation < 1.f || Group.DecimationSettings.VertexDecimation < 1.f)
        {
            bDecimated = true;
            Group.DecimationSettings.CurveDecimation = 1.f;
            Group.DecimationSettings.VertexDecimation = 1.f;
        }
    }
    const auto RebuildDecimation = [Fitted]()
    {
        FPropertyChangedEvent Event(FHairDecimationSettings::StaticStruct()->FindPropertyByName(
            GET_MEMBER_NAME_CHECKED(FHairDecimationSettings, CurveDecimation)));
        Fitted->PostEditChangeProperty(Event);
    };
    if (bDecimated)
        RebuildDecimation();
    UGroomAsset* TransferGroom = bDecimated ? Fitted : Original.Get();
    TStrongObjectPtr<UGroomBindingAsset> Transfer(CreateHumanDuckTransientGroomBinding(*TransferGroom, &Source, Face, Section));
    if (!Transfer || !FinishGroomBinding(*Transfer.Get(), *TransferGroom, Face))
    {
        Error = TEXT("UE could not transfer the authored Groom from its source face.");
        return false;
    }
    FGroomRBFDeformer().GetRBFDeformedGroomAsset(TransferGroom, Transfer.Get(), nullptr, 0.f, Fitted);
    // Binding reads the card guides twice. Both reads must see the same rebuilt static meshes.
    FAssetCompilingManager::Get().FinishCompilationForObjects(FittedMeshObjects);
    if (bDecimated)
    {
        Interpolation = OriginalInterpolation;
        RebuildDecimation();
    }
    FPropertyChangedEvent CardsChanged(UGroomAsset::StaticClass()->FindPropertyByName(UGroomAsset::GetHairGroupsCardsMemberName()));
    Fitted->PostEditChangeProperty(CardsChanged);
    if (!Fitted->CacheDerivedDatas())
    {
        Error = TEXT("UE could not build the fitted Groom and its fallback geometry.");
        return false;
    }
    return true;
}

bool BindAuthoredGroom(const FHumanDuckWardrobeItem& Item, const FString& Folder, USkeletalMesh& Face,
    FHumanDuckNativeFacialGroom& Result, FString& Error, bool bTransient)
{
    const FHumanDuckAuthoredGroom& Description = Item.AuthoredGroom.GetValue();
    Result.Groom.Reset(LoadObject<UGroomAsset>(nullptr, *Description.Groom, nullptr, LOAD_NoWarn | LOAD_Quiet));
    UGroomAsset* Groom = Result.Groom.Get();
    if (!Groom || Groom->GetHairGroupsInfo().IsEmpty())
    {
        Error = FString::Printf(TEXT("The authored Groom is unavailable or empty: %s."), *Description.Groom);
        return false;
    }
    TStrongObjectPtr<UGroomBindingAsset> Template(Description.Binding.IsEmpty() ? nullptr :
        LoadObject<UGroomBindingAsset>(nullptr, *Description.Binding, nullptr, LOAD_NoWarn | LOAD_Quiet));
    if (!Description.Binding.IsEmpty() && (!Template || Template->GetGroomBindingType() != EGroomBindingMeshType::SkeletalMesh ||
        Template->GetGroom() != Groom || !Template->GetTargetSkeletalMesh()))
    {
        Error = FString::Printf(TEXT("The authored binding does not reference this Groom and a skeletal target: %s."),
            *Description.Binding);
        return false;
    }
    if (Template)
    {
        // Loading a template starts UE's own binding rebuild. Complete it before copying the source Groom.
        UGroomBindingAsset* Pending[] = { Template.Get() };
        FGroomBindingCompilingManager::Get().FinishCompilation(Pending);
    }
    TStrongObjectPtr<USkeletalMesh> Source(Description.SourceMesh.IsEmpty() ? (Template ? Template->GetTargetSkeletalMesh() : nullptr) :
        LoadObject<USkeletalMesh>(nullptr, *Description.SourceMesh, nullptr, LOAD_NoWarn | LOAD_Quiet));
    const int32 Section = Description.MatchingSection.Get(Template ? Template->GetMatchingSection() : 0);
    const auto HasSection = [Section](const USkeletalMesh& Mesh)
    {
        const FSkeletalMeshRenderData* Render = Mesh.GetResourceForRendering();
        return Render && !Render->LODRenderData.IsEmpty() && Render->LODRenderData[0].RenderSections.IsValidIndex(Section);
    };
    if ((!Description.SourceMesh.IsEmpty() && !Source) || !HasSection(Face) || (Source && !HasSection(*Source)))
    {
        Error = TEXT("The authored Groom source mesh or matching section is unavailable.");
        return false;
    }
    if (Description.Materials.Num() > Groom->GetHairGroupsMaterials().Num())
    {
        Error = TEXT("The authored Groom material array exceeds its material slot count.");
        return false;
    }
    for (const FString& Path : Description.Materials)
    {
        TStrongObjectPtr<UMaterialInterface> Material(Path.IsEmpty() ? nullptr :
            LoadObject<UMaterialInterface>(nullptr, *Path, nullptr, LOAD_NoWarn | LOAD_Quiet));
        if (!Path.IsEmpty() && !Material)
        {
            Error = FString::Printf(TEXT("The authored Groom material is unavailable: %s."), *Path);
            return false;
        }
        Result.AuthoredMaterials.Add(MoveTemp(Material));
    }
    const FString BindingPath = Folder / (TEXT("GB_HumanDuck_") + Item.GroomSuffix);
    if (!bTransient && FPackageName::DoesPackageExist(BindingPath))
    {
        Error = TEXT("A Groom Binding package for this slot already exists.");
        return false;
    }
    const bool bFit = Source && Source.Get() != &Face;
    Result.AuthoredSource = Description.Groom;
    Result.bOwnsGroom = bFit;
    if (bFit && !FitAuthoredGroom(Item, Folder, *Source.Get(), Face, Section, Result, Error, bTransient))
        return false;
    Groom = Result.Groom.Get();
    // After fitting, bind the already transformed strands directly to the new face.
    Result.Binding.Reset(bTransient ? CreateHumanDuckTransientGroomBinding(*Groom, nullptr, Face, Section) :
        FHairStrandsCore::CreateGroomBindingAsset(EGroomBindingMeshType::SkeletalMesh,
            BindingPath, nullptr, Groom, nullptr, &Face, 100, Section));
    if (UGroomBindingAsset* Binding = Result.Binding.Get())
    {
        if (FinishGroomBinding(*Binding, *Groom, Face))
        {
            Result.Component = FName(*(TEXT("WardrobeNative") + Item.GroomSuffix));
            Result.bAuthored = true;
            Result.AuthoredStyle = Description.Style;
            return true;
        }
    }
    Error = TEXT("UE could not bind this authored Groom to the fitted face. Check the source mesh, section, and Groom LODs.");
    return false;
}
}

UGroomBindingAsset* CreateHumanDuckTransientGroomBinding(UGroomAsset& Groom, USkeletalMesh* Source,
    USkeletalMesh& Target, int32 MatchingSection)
{
    auto* Binding = NewObject<UGroomBindingAsset>(GetTransientPackage(), NAME_None, RF_Transient);
    Binding->SetGroomBindingType(EGroomBindingMeshType::SkeletalMesh);
    Binding->SetGroom(&Groom);
    Binding->SetSourceSkeletalMesh(Source);
    Binding->SetTargetSkeletalMesh(&Target);
    Binding->GetHairGroupsPlatformData().Reserve(Groom.GetHairGroupsPlatformData().Num());
    Binding->SetNumInterpolationPoints(100);
    Binding->SetMatchingSection(MatchingSection);
    return Binding;
}

bool ReadHumanDuckWardrobe(const FString& Path, FHumanDuckWardrobePayload& Payload, FString& Error)
{
    if (Path.IsEmpty())
        return true;
    const int64 Size = IFileManager::Get().FileSize(*Path);
    FString Json;
    TSharedPtr<FJsonObject> Root;
    if (Size < 2 || Size > FileLimit || !FFileHelper::LoadFileToString(Json, *Path) ||
        !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Json), Root) || !Root)
    {
        Error = TEXT("Missing or unsupported HumanDuck wardrobe payload.");
        return false;
    }
    return ReadHumanDuckWardrobe(*Root, Payload, Error);
}

bool ReadHumanDuckWardrobe(const FJsonObject& Root, FHumanDuckWardrobePayload& Payload, FString& Error)
{
    const FJsonValues* Items = nullptr;
    double Version = 0;
    if (!Number(Root.TryGetField(TEXT("version")), Version, 1, 6) || Version != FMath::FloorToDouble(Version) ||
        !Root.TryGetArrayField(TEXT("items"), Items) || Items->Num() < 1 || Items->Num() > (Version == 1 ? 3 : Version >= 5 ? 8 : 6))
    {
        Error = TEXT("Missing or unsupported HumanDuck wardrobe payload.");
        return false;
    }
    struct FSlot
    {
        const TCHAR* Name;
        const TCHAR* Component;
        bool bFace;
        const TCHAR* GroomSuffix;
        bool bLegacySlot;
        bool bGeneratedGroom;
    };
    constexpr FSlot Slots[] = {
        { TEXT("hair"), TEXT("WardrobeHair"), true, TEXT("Hair"), true, false },
        { TEXT("top"), TEXT("WardrobeTop"), false, nullptr, true, false },
        { TEXT("bottom"), TEXT("WardrobeBottom"), false, nullptr, true, false },
        { TEXT("eyebrows"), TEXT("WardrobeEyebrows"), true, TEXT("Eyebrows"), false, true },
        { TEXT("beard"), TEXT("WardrobeBeard"), true, TEXT("Beard"), false, true },
        { TEXT("peachfuzz"), TEXT("WardrobePeachFuzz"), true, TEXT("PeachFuzz"), false, true },
        { TEXT("eyelashes"), TEXT("WardrobeEyelashes"), true, TEXT("Eyelashes"), false, false },
        { TEXT("mustache"), TEXT("WardrobeMustache"), true, TEXT("Mustache"), false, false },
    };
    TSet<FName> UsedSlots;
    bool bHasAuthoredGroom = false;
    bool bHasAuthoredGroomStyle = false;
    for (const TSharedPtr<FJsonValue>& Value : *Items)
    {
        const TSharedPtr<FJsonObject>* Item = nullptr;
        FString Slot, Name;
        if (!Value || !Value->TryGetObject(Item) || !Item || !Item->IsValid() ||
            !(*Item)->TryGetStringField(TEXT("slot"), Slot) || !(*Item)->TryGetStringField(TEXT("name"), Name) ||
            Name.IsEmpty() || Name.Len() > 100)
        {
            Error = TEXT("Invalid HumanDuck wardrobe slot or item name.");
            return false;
        }
        const FSlot* Style = Algo::FindByPredicate(Slots, [&](const FSlot& Entry) { return Slot == Entry.Name; });
        if (!Style || (Version == 1 && !Style->bLegacySlot))
        {
            Error = TEXT("Invalid HumanDuck wardrobe slot for the payload version.");
            return false;
        }
        const FName Component(Style->Component);
        if (UsedSlots.Contains(Component))
        {
            Error = TEXT("The HumanDuck wardrobe payload contains a duplicate slot.");
            return false;
        }
        UsedSlots.Add(Component);
        const bool bGroom = (*Item)->HasField(TEXT("groom_strands"));
        const bool bAuthored = (*Item)->HasField(TEXT("authored_groom"));
        const bool bHasStyle = (*Item)->HasField(TEXT("groom_style"));
        if (bHasStyle && (Version != 6 || !bAuthored || (Slot != TEXT("hair") && Slot != TEXT("eyelashes"))))
        {
            Error = TEXT("Groom style requires an authored hair or eyelash slot and wardrobe version 6.");
            return false;
        }
        if (bGroom && (Version < 3 || !Style->bGeneratedGroom))
        {
            Error = FString::Printf(TEXT("Wardrobe %s: generated Groom requires a supported facial slot and wardrobe version 3 or later."), *Slot);
            return false;
        }
        TOptional<FHumanDuckAuthoredGroom> Authored;
        if (bAuthored)
        {
            FHumanDuckAuthoredGroom Description;
            if (Version < 5 || !Style->GroomSuffix || bGroom || (*Item)->HasField(TEXT("fiber_roughness")) ||
                (*Item)->HasField(TEXT("rig_witness")) || !ReadAuthoredGroom(**Item, Description))
            {
                Error = FString::Printf(TEXT("Wardrobe %s: invalid authored Groom descriptor."), *Slot);
                return false;
            }
            if (bHasStyle)
            {
                const TSharedPtr<FJsonObject>* Fields = nullptr;
                if (!(*Item)->TryGetObjectField(TEXT("groom_style"), Fields) || !Fields || !Fields->IsValid() ||
                    (*Fields)->Values.IsEmpty() ||
                    (Slot == TEXT("eyelashes") && ((*Fields)->HasField(TEXT("ombre")) || (*Fields)->HasField(TEXT("highlights")))) ||
                    !FJsonSerializer::Serialize(Fields->ToSharedRef(), TJsonWriterFactory<>::Create(&Description.Style)) ||
                    !ValidateHumanDuckAuthoredGroomStyle(Description.Style))
                {
                    Error = FString::Printf(TEXT("Wardrobe %s: invalid authored Groom style."), *Slot);
                    return false;
                }
                bHasAuthoredGroomStyle = true;
            }
            Authored = MoveTemp(Description);
        }
        else if (!Style->bLegacySlot && !Style->bGeneratedGroom)
        {
            Error = FString::Printf(TEXT("Wardrobe %s: this slot requires an authored Groom."), *Slot);
            return false;
        }
        if ((bAuthored || (Version >= 4 && bGroom)) && ((*Item)->HasField(TEXT("positions")) || (*Item)->HasField(TEXT("normals")) ||
            (*Item)->HasField(TEXT("colors")) || (*Item)->HasField(TEXT("indices")) || (*Item)->HasField(TEXT("weights"))))
        {
            Error = FString::Printf(TEXT("Wardrobe %s: a native Groom item cannot also contain a mesh payload."), *Slot);
            return false;
        }
        TOptional<float> FiberRoughness;
        if ((*Item)->HasField(TEXT("fiber_roughness")))
        {
            double Roughness = 0;
            if (Version < 4 || !Style->bFace || !Number((*Item)->TryGetField(TEXT("fiber_roughness")), Roughness, 0, 1))
            {
                Error = FString::Printf(TEXT("Wardrobe %s: fiber roughness requires wardrobe version 4 or later and a value from 0 to 1."), *Slot);
                return false;
            }
            FiberRoughness = static_cast<float>(Roughness);
        }
        Payload.bNativeFacialGroom |= bGroom || bAuthored;
        bHasAuthoredGroom |= bAuthored;
        Payload.bHasFiberRoughness |= FiberRoughness.IsSet();
        Payload.Items.Add({ MoveTemp(Slot), MoveTemp(Name), Component, Style->bFace,
            bGroom || bAuthored ? Style->GroomSuffix : TEXT(""), *Item, FiberRoughness, MoveTemp(Authored) });
    }
    if (Version == 3 && !Payload.bNativeFacialGroom)
    {
        Error = TEXT("Wardrobe version 3 requires at least one native facial Groom.");
        return false;
    }
    if (Version == 4 && !Payload.bHasFiberRoughness)
    {
        Error = TEXT("Wardrobe version 4 requires at least one fiber roughness override.");
        return false;
    }
    if (Version == 5 && !bHasAuthoredGroom)
    {
        Error = TEXT("Wardrobe version 5 requires at least one authored Groom.");
        return false;
    }
    if (Version == 6 && !bHasAuthoredGroomStyle)
    {
        Error = TEXT("Wardrobe version 6 requires at least one styled authored Groom.");
        return false;
    }
    return true;
}

bool FHumanDuckWardrobePayload::HasAuthoredGroom(const TCHAR* Slot) const
{
    return Items.ContainsByPredicate([Slot](const FHumanDuckWardrobeItem& Item)
    {
        return Item.Slot == Slot && Item.AuthoredGroom.IsSet();
    });
}

bool BuildHumanDuckNativeFacialGrooms(const FHumanDuckWardrobePayload& Payload, const FString& Folder, USkeletalMesh& Face,
    const TMap<FName, FVector>& FaceWitnessShiftsCm, TStrongObjectPtr<UMaterial>& Material,
    TArray<FHumanDuckNativeFacialGroom>& Grooms, FString& Error, bool bTransient)
{
    const bool bHasOtherDefaultGroom = Payload.Items.ContainsByPredicate([](const FHumanDuckWardrobeItem& Item)
    {
        return !Item.GroomSuffix.IsEmpty() && Item.GroomSuffix != TEXT("Eyebrows") && !Item.AuthoredGroom.IsSet() &&
            !Item.FiberRoughness.IsSet();
    });
    for (const FHumanDuckWardrobeItem& Item : Payload.Items)
    {
        if (Item.GroomSuffix.IsEmpty())
            continue;
        FHumanDuckNativeFacialGroom Groom;
        if (Item.AuthoredGroom.IsSet())
        {
            if (!BindAuthoredGroom(Item, Folder, Face, Groom, Error, bTransient))
            {
                Error = FString::Printf(TEXT("Wardrobe %s: %s"), *Item.Slot, *Error);
                return false;
            }
            Grooms.Add(MoveTemp(Groom));
            continue;
        }
        FHairDescription Hair;
        const bool bRead = ReadGroom(*Item.Data, Face, FaceWitnessShiftsCm, Hair, Error);
        UMaterial* SlotMaterial = nullptr;
        if (bRead)
        {
            const bool bEyebrows = Item.GroomSuffix == TEXT("Eyebrows");
            if (Item.FiberRoughness.IsSet() || (bEyebrows && bHasOtherDefaultGroom))
            {
                Groom.MaterialOverride.Reset(MakeFacialGroomMaterial(Folder, TEXT("M_HumanDuck_FacialGroom_") + Item.GroomSuffix,
                    Item.FiberRoughness, bEyebrows, Error, bTransient));
                SlotMaterial = Groom.MaterialOverride.Get();
            }
            else
            {
                if (!Material.IsValid())
                    Material.Reset(MakeFacialGroomMaterial(Folder, TEXT("M_HumanDuck_FacialGroom"), {}, bEyebrows, Error, bTransient));
                SlotMaterial = Material.Get();
            }
        }
        if (!SlotMaterial || !MakeGroom(Item, Folder, Face, *SlotMaterial, MoveTemp(Hair), Groom, Error, bTransient))
        {
            Error = FString::Printf(TEXT("Wardrobe %s: %s"), *Item.Slot, *Error);
            return false;
        }
        Grooms.Add(MoveTemp(Groom));
    }
    return true;
}

bool BuildHumanDuckWardrobe(const FHumanDuckWardrobePayload& Payload, const FString& Folder, USkeletalMesh& Body, USkeletalMesh& Face,
    const TMap<FName, FVector>& FaceWitnessShiftsCm, bool bReplaceHair, bool bReplaceOutfit, TStrongObjectPtr<UMaterial>& Material,
    TArray<FHumanDuckWardrobeAsset>& Assets, FString& Error, bool bTransient)
{
    for (const FHumanDuckWardrobeItem& Item : Payload.Items)
    {
        if (!Item.GroomSuffix.IsEmpty() || (Item.Slot == TEXT("hair") && bReplaceHair) || (!Item.bFace && bReplaceOutfit))
            continue;
        USkeletalMesh& Source = Item.bFace ? Face : Body;
        TArray<FVertex> Vertices;
        TArray<int32> Indices;
        if (!ReadMesh(*Item.Data, Source.GetRefSkeleton(), Item.bFace ? &FaceWitnessShiftsCm : nullptr, Vertices, Indices, Error))
        {
            Error = FString::Printf(TEXT("Wardrobe %s: %s"), *Item.Slot, *Error);
            return false;
        }
        TStrongObjectPtr<UMaterial> Override;
        const bool bLocalCloth = !Item.bFace;
        const bool bSeparateMaterial = bLocalCloth || Item.FiberRoughness.IsSet();
        if (bSeparateMaterial)
            Override.Reset(MakeMaterial(Folder, TEXT("M_HumanDuck_Wardrobe_") + Item.Component.ToString(),
                Item.FiberRoughness, bLocalCloth, Error, bTransient));
        else if (!Material.IsValid())
            Material.Reset(MakeMaterial(Folder, TEXT("M_HumanDuck_Wardrobe"), {}, false, Error, bTransient));
        UMaterial* SlotMaterial = bSeparateMaterial ? Override.Get() : Material.Get();
        if (!SlotMaterial)
            return false;
        const FName MeshName(*(FString(TEXT("SK_")) + Item.Component.ToString()));
        USkeletalMesh* Mesh = MakeMesh(Folder, MeshName, Source, *SlotMaterial, Vertices, Indices, bLocalCloth, Error, bTransient);
        if (!Mesh)
            return false;
        Assets.Add({ Item.Component, Item.Name, Item.bFace, TStrongObjectPtr<USkeletalMesh>(Mesh), MoveTemp(Override) });
    }
    return true;
}

bool WireHumanDuckWardrobe(UBlueprint& Blueprint, const TArray<FHumanDuckWardrobeAsset>& Assets,
    FName Body, FName Face, FString& Error)
{
    UEdGraph* Graph = FBlueprintEditorUtils::FindUserConstructionScript(&Blueprint);
    TArray<UK2Node_FunctionEntry*> Entries;
    if (Graph)
        Graph->GetNodesOfClass(Entries);
    UEdGraphPin* Exec = Entries.Num() == 1 ? Entries[0]->FindPin(UEdGraphSchema_K2::PN_Then) : nullptr;
    UFunction* Function = USkinnedMeshComponent::StaticClass()->FindFunctionByName(
        GET_FUNCTION_NAME_CHECKED(USkinnedMeshComponent, SetLeaderPoseComponent));
    if (!Exec || !Exec->LinkedTo.IsEmpty() || !Function)
    {
        Error = TEXT("Could not create the wardrobe Blueprint construction graph.");
        return false;
    }
    const UEdGraphSchema* Schema = Graph->GetSchema();
    int32 X = 300;
    for (const FHumanDuckWardrobeAsset& Item : Assets)
    {
        auto Getter = [&](FName Component, int32 Y)
        {
            FGraphNodeCreator<UK2Node_VariableGet> Creator(*Graph);
            auto* Node = Creator.CreateNode();
            Node->VariableReference.SetSelfMember(Component);
            Node->NodePosX = X;
            Node->NodePosY = Y;
            Creator.Finalize();
            return Node->FindPin(Component);
        };
        FGraphNodeCreator<UK2Node_CallFunction> Creator(*Graph);
        auto* Node = Creator.CreateNode();
        Node->SetFromFunction(Function);
        Node->NodePosX = X;
        Node->NodePosY = 0;
        Creator.Finalize();
        UEdGraphPin* Follower = Getter(Item.Component, 150);
        UEdGraphPin* Leader = Getter(Item.bFace ? Face : Body, 225);
        UEdGraphPin* Target = Node->FindPin(UEdGraphSchema_K2::PN_Self);
        UEdGraphPin* LeaderInput = Node->FindPin(TEXT("NewLeaderBoneComponent"));
        UEdGraphPin* Execute = Node->FindPin(UEdGraphSchema_K2::PN_Execute);
        if (!Follower || !Leader || !Target || !LeaderInput || !Execute ||
            !Schema->TryCreateConnection(Follower, Target) || !Schema->TryCreateConnection(Leader, LeaderInput) ||
            !Schema->TryCreateConnection(Exec, Execute))
        {
            Error = TEXT("Could not connect a wardrobe component to the MetaHuman pose in Blueprint.");
            return false;
        }
        Exec = Node->FindPin(UEdGraphSchema_K2::PN_Then);
        if (!Exec)
        {
            Error = TEXT("Could not chain the wardrobe Blueprint construction nodes.");
            return false;
        }
        X += 390;
    }
    return true;
}
