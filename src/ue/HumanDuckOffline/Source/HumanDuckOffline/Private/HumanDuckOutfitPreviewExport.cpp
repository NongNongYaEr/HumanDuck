#include "HumanDuckOutfitPreviewExport.h"

#include "HumanDuckOfflineOutfit.h"
#include "HumanDuckOfflineOutfitPalette.h"

#include "ChaosOutfitAsset/OutfitAsset.h"
#include "Dom/JsonObject.h"
#include "Engine/SkeletalMesh.h"
#include "Engine/Texture2D.h"
#include "MaterialDomain.h"
#include "Materials/Material.h"
#include "Materials/MaterialExpressionIf.h"
#include "Materials/MaterialExpressionMultiply.h"
#include "Materials/MaterialExpressionScalarParameter.h"
#include "Materials/MaterialExpressionTextureCoordinate.h"
#include "Materials/MaterialExpressionTextureSampleParameter2D.h"
#include "Materials/MaterialExpressionVectorParameter.h"
#include "Materials/MaterialInstanceConstant.h"
#include "Misc/Base64.h"
#include "Rendering/SkeletalMeshRenderData.h"
#include "Rendering/SkinWeightVertexBuffer.h"

namespace
{
constexpr uint32 MaxVertices = 200000;
constexpr int32 MaxIndices = 600000;
constexpr int32 MaxSections = 128;
constexpr int32 MaxBones = 1024;
constexpr uint32 MaxInfluences = 12;
constexpr int64 MaxTextureEdge = 4096;
// Two rows plus metadata must fit the v1 reader's 16 MiB JSON limit.
constexpr int64 MaxEncodedBinaryPerCase = 7 * 1024 * 1024;
const FName UvSwitchParameter(TEXT("HDClothUVIndex"));

bool Fail(FString& Error, const TCHAR* Reason)
{
    Error = Reason;
    return false;
}

bool ValidText(const FString& Value, int32 Limit)
{
    if (Value.IsEmpty() || Value.Len() > Limit || Value.TrimStartAndEnd().IsEmpty())
        return false;
    for (TCHAR Character : Value)
        if (FChar::IsControl(Character))
            return false;
    return true;
}

bool ValidAssetPath(const FString& Value)
{
    if (!ValidText(Value, 512) || !Value.StartsWith(TEXT("/")) || Value.Contains(TEXT("//")))
        return false;
    const int32 Dot = Value.Find(TEXT("."));
    if (Dot <= 0 || Dot >= Value.Len() - 1 || Dot != Value.Find(TEXT("."), ESearchCase::CaseSensitive, ESearchDir::FromEnd) ||
        Dot <= Value.Find(TEXT("/"), ESearchCase::CaseSensitive, ESearchDir::FromEnd))
        return false;
    for (TCHAR Character : Value)
        if (FChar::IsWhitespace(Character) || Character == TEXT('\\') || Character == TEXT(':') ||
            Character == TEXT('"') || Character == TEXT('?'))
            return false;
    return true;
}

bool ValidHash(const FString& Value)
{
    if (Value.Len() != 64)
        return false;
    for (TCHAR Character : Value)
        if (!FChar::IsHexDigit(Character))
            return false;
    return true;
}

bool Finite(float Value, float Max = 10000.f)
{
    return FMath::IsFinite(Value) && FMath::Abs(Value) <= Max;
}

constexpr int64 EncodedSize(int64 ByteCount)
{
    return (ByteCount + 2) / 3 * 4;
}

template <typename T>
FString Bytes(const TArray<T>& Values)
{
    static_assert(PLATFORM_LITTLE_ENDIAN);
    return FBase64::Encode(reinterpret_cast<const uint8*>(Values.GetData()), static_cast<uint32>(Values.Num() * sizeof(T)));
}

bool ReadBind(const FReferenceSkeleton& Skeleton, TArray<FMatrix44f>& Matrices)
{
    const auto& Poses = Skeleton.GetRefBonePose();
    if (Poses.IsEmpty() || Poses.Num() > MaxBones || Poses.Num() != Skeleton.GetNum())
        return false;
    Matrices.Reserve(Poses.Num());
    TSet<FName> Names;
    for (int32 Bone = 0; Bone < Poses.Num(); ++Bone)
    {
        const int32 Parent = Skeleton.GetParentIndex(Bone);
        const FName Name = Skeleton.GetBoneName(Bone);
        if (Name.IsNone() || !ValidText(Name.ToString(), 128) || Names.Contains(Name) ||
            Poses[Bone].ContainsNaN() || (Bone == 0 ? Parent != INDEX_NONE : Parent < 0 || Parent >= Bone))
            return false;
        Names.Add(Name);
        const FMatrix44f Local(Poses[Bone].ToMatrixWithScale());
        const FMatrix44f& Matrix = Matrices.Add_GetRef(Parent == INDEX_NONE ? Local : Local * Matrices[Parent]);
        for (int32 Row = 0; Row < 4; ++Row)
            for (int32 Column = 0; Column < 4; ++Column)
                if (!Finite(Matrix.M[Row][Column]))
                    return false;
        const float Determinant = FMath::Abs(Matrix.Determinant());
        if (!FMath::IsFinite(Determinant) || Determinant < 1.e-6f || Determinant > 1.e6f ||
            FMath::Abs(Matrix.M[0][3]) > 1.e-5f || FMath::Abs(Matrix.M[1][3]) > 1.e-5f ||
            FMath::Abs(Matrix.M[2][3]) > 1.e-5f || FMath::Abs(Matrix.M[3][3] - 1.f) > 1.e-5f)
            return false;
    }
    return true;
}

TArray<TSharedPtr<FJsonValue>> MatrixValues(const FMatrix44f& Matrix)
{
    TArray<TSharedPtr<FJsonValue>> Values;
    Values.Reserve(16);
    for (int32 Row = 0; Row < 4; ++Row)
        for (int32 Column = 0; Column < 4; ++Column)
            Values.Add(MakeShared<FJsonValueNumber>(Matrix.M[Row][Column]));
    return Values;
}

template <typename T>
const T* RgbExpression(const FExpressionInput& Input)
{
    return Input.OutputIndex == 0 && (!Input.Mask || (Input.MaskR && Input.MaskG && Input.MaskB && !Input.MaskA))
        ? Cast<T>(Input.Expression) : nullptr;
}

const UMaterialExpressionTextureCoordinate* UvExpression(const FExpressionInput& Input)
{
    const auto* Coordinate = Input.OutputIndex == 0 && !Input.Mask
        ? Cast<UMaterialExpressionTextureCoordinate>(Input.Expression) : nullptr;
    return Coordinate && Coordinate->UTiling == 1.f && Coordinate->VTiling == 1.f &&
        !Coordinate->UnMirrorU && !Coordinate->UnMirrorV ? Coordinate : nullptr;
}

bool ReadUv(const UMaterialExpressionTextureSampleParameter2D& Sample, const UMaterialInterface& Original,
    const UMaterialInterface& Material, int32 UvCount, bool bOff, int32& Uv)
{
    if (!Sample.Coordinates.Expression)
        Uv = Sample.ConstCoordinate;
    else if (const auto* Coordinate = UvExpression(Sample.Coordinates))
        Uv = Coordinate->CoordinateIndex;
    else
    {
        const auto* Choose = Sample.Coordinates.OutputIndex == 0 && !Sample.Coordinates.Mask
            ? Cast<UMaterialExpressionIf>(Sample.Coordinates.Expression) : nullptr;
        const auto* Selector = Choose && Choose->A.OutputIndex == 0 && !Choose->A.Mask
            ? Cast<UMaterialExpressionScalarParameter>(Choose->A.Expression) : nullptr;
        const auto* Base = Choose ? UvExpression(Choose->AEqualsB) : nullptr;
        const auto* Low = Choose ? UvExpression(Choose->ALessThanB) : nullptr;
        const auto* High = Choose ? UvExpression(Choose->AGreaterThanB) : nullptr;
        float SourceValue = -1.f, Effective = -1.f;
        if (!Selector || Selector->ParameterName != UvSwitchParameter || Selector->bUseCustomPrimitiveData ||
            Choose->B.Expression || Choose->ConstB != 0.f || !FMath::IsFinite(Choose->EqualsThreshold) ||
            Choose->EqualsThreshold < 0.f || Choose->EqualsThreshold >= 1.f || !Base || !Low || !High ||
            Base->CoordinateIndex != 0 || Low->CoordinateIndex != 0 || High->CoordinateIndex != 1 ||
            !Original.GetScalarParameterValue(FMaterialParameterInfo(UvSwitchParameter), SourceValue) || SourceValue != 0.f ||
            !Material.GetScalarParameterValue(FMaterialParameterInfo(UvSwitchParameter), Effective) ||
            (Effective != 0.f && (bOff || Effective != 1.f)))
            return false;
        Uv = static_cast<int32>(Effective);
    }
    return Uv >= 0 && Uv < UvCount;
}

bool ReadTexture(UTexture2D& Texture, int64& Budget, TSharedPtr<FJsonObject>& Output, FString& Error)
{
    const auto& Source = Texture.Source;
    const int64 Width = Source.GetSizeX(), Height = Source.GetSizeY();
    if (!ValidAssetPath(Texture.GetPathName()) || Texture.IsCurrentlyVirtualTextured() || Texture.VirtualTextureStreaming ||
        (Texture.SRGB && Texture.bUseLegacyGamma) || Texture.SourceColorSettings.EncodingOverride != ETextureSourceEncoding::TSE_None ||
        Texture.SourceColorSettings.ColorSpace != ETextureColorSpace::TCS_None ||
        Texture.GetTextureAddressX() != TA_Wrap || Texture.GetTextureAddressY() != TA_Wrap ||
        !Source.IsValid() || Width < 1 || Width > MaxTextureEdge || Height < 1 || Height > MaxTextureEdge ||
        Source.GetFormat() != TSF_BGRA8 || Source.GetNumBlocks() != 1 || Source.GetNumLayers() != 1 || Source.GetNumSlices() != 1)
        return Fail(Error, TEXT("The source texture must be a single non-virtual BGRA8 image with wrap addressing and standard sRGB or linear encoding."));
    const int64 Length = Width * Height * 4;
    Budget += EncodedSize(Length);
    if (Budget > MaxEncodedBinaryPerCase)
        return Fail(Error, TEXT("The fitted mesh and source textures exceed the v1 preview budget."));
    TArray64<uint8> Bgra;
    if (!Texture.Source.GetMipData(Bgra, 0) || Bgra.Num() != Length)
        return Fail(Error, TEXT("The full source texture mip could not be read."));
    TArray<uint8> Rgba;
    Rgba.SetNumUninitialized(static_cast<int32>(Length));
    for (int32 Pixel = 0; Pixel < Rgba.Num(); Pixel += 4)
    {
        Rgba[Pixel] = Bgra[Pixel + 2];
        Rgba[Pixel + 1] = Bgra[Pixel + 1];
        Rgba[Pixel + 2] = Bgra[Pixel];
        Rgba[Pixel + 3] = Bgra[Pixel + 3];
    }
    Output = MakeShared<FJsonObject>();
    Output->SetStringField(TEXT("asset"), Texture.GetPathName());
    Output->SetNumberField(TEXT("width"), Width);
    Output->SetNumberField(TEXT("height"), Height);
    Output->SetBoolField(TEXT("srgb"), Texture.SRGB);
    Output->SetStringField(TEXT("address_u"), TEXT("wrap"));
    Output->SetStringField(TEXT("address_v"), TEXT("wrap"));
    Output->SetStringField(TEXT("format"), TEXT("rgba8"));
    Output->SetStringField(TEXT("rgba8"), Bytes(Rgba));
    return true;
}

bool DescribeMaterial(const FSkeletalMaterial& Slot, const FHumanDuckNativeOutfit& Fitted, const UChaosOutfitAsset& Source,
    const FHumanDuckOutfitPalette& Palette, int32 UvCount, bool bOff, int64& Budget, TSet<FName>& UsedIds,
    FJsonObject& Row, FString& Error)
{
    const UMaterialInterface* Material = Slot.MaterialInterface.Get();
    const UMaterialInterface* Original = Material;
    int32 Depth = 0;
    while (const auto* Instance = Cast<UMaterialInstanceConstant>(Original))
    {
        if (++Depth > 8 || !Instance->Parent || !Fitted.Materials.ContainsByPredicate(
            [Instance](const auto& Generated) { return Generated.Get() == Instance; }))
            return Fail(Error, TEXT("The fitted material instance is outside the verified generated Outfit chain."));
        Original = Instance->Parent.Get();
    }
    const auto* Base = Cast<UMaterial>(Original);
    const auto* Graph = Base ? Base->GetEditorOnlyData() : nullptr;
    if (!Base || !Graph || !Material || !ValidAssetPath(Base->GetPathName()) || !ValidAssetPath(Material->GetPathName()) ||
        Base->MaterialDomain != MD_Surface || Base->bUseMaterialAttributes ||
        Material->GetBlendMode() != BLEND_Opaque || Base->GetBlendMode() != BLEND_Opaque ||
        !Material->GetShadingModels().HasOnlyShadingModel(MSM_DefaultLit) ||
        Graph->FrontMaterial.Expression || Graph->MaterialAttributes.Expression || Graph->WorldPositionOffset.Expression ||
        Graph->PixelDepthOffset.Expression || Graph->Displacement.Expression || Graph->EmissiveColor.Expression ||
        Graph->Normal.Expression || Graph->Tangent.Expression || Graph->Metallic.Expression || Graph->Specular.Expression ||
        Graph->Roughness.Expression || Graph->Anisotropy.Expression || Graph->AmbientOcclusion.Expression)
        return Fail(Error, TEXT("The fitted material is not a supported opaque surface with unmodified geometry and normals."));
    for (const auto& Uv : Graph->CustomizedUVs)
        if (Uv.Expression)
            return Fail(Error, TEXT("The source material uses customized vertex UVs."));

    const FName Canonical = Base->GetFName();
    bool bHasCanonicalSlot = false;
    for (const auto& SourceSlot : Source.GetMaterials())
    {
        const bool bCanonicalName = SourceSlot.MaterialSlotName == Canonical;
        const bool bOriginalMaterial = SourceSlot.MaterialInterface.Get() == Original;
        if (bCanonicalName != bOriginalMaterial)
            return Fail(Error, TEXT("The source material slot is aliased or ambiguous."));
        bHasCanonicalSlot |= bCanonicalName;
    }
    if (!bHasCanonicalSlot || !ValidText(Canonical.ToString(), 128) || (Material == Original && Slot.MaterialSlotName != Canonical))
        return Fail(Error, TEXT("The fitted section has no canonical original Outfit material slot."));

    const auto* Multiply = RgbExpression<UMaterialExpressionMultiply>(Graph->BaseColor);
    const auto* Sample = Multiply ? RgbExpression<UMaterialExpressionTextureSampleParameter2D>(Multiply->A) : nullptr;
    const auto* Tint = Multiply ? RgbExpression<UMaterialExpressionVectorParameter>(Multiply->B) : nullptr;
    if (Multiply && !Sample && !Tint)
    {
        Sample = RgbExpression<UMaterialExpressionTextureSampleParameter2D>(Multiply->B);
        Tint = RgbExpression<UMaterialExpressionVectorParameter>(Multiply->A);
    }
    if (!Sample || !Tint || Sample->ParameterName.IsNone() || Tint->ParameterName.IsNone() || Tint->bUseCustomPrimitiveData ||
        Sample->SamplerSource != SSM_FromTextureAsset || Sample->MipValueMode != TMVM_None || Sample->GatherMode != TGM_None ||
        Sample->TextureObject.Expression || Sample->MipValue.Expression || Sample->CoordinatesDX.Expression ||
        Sample->CoordinatesDY.Expression || Sample->AutomaticViewMipBiasValue.Expression)
        return Fail(Error, TEXT("Base color must be an RGB TextureSampleParameter2D multiplied by a global RGB vector parameter."));

    int32 EffectiveUv = INDEX_NONE;
    if (!ReadUv(*Sample, *Original, *Material, UvCount, bOff, EffectiveUv))
        return Fail(Error, TEXT("The source or fitted material does not have a supported effective UV channel."));

    const FHumanDuckOutfitColorOverride* Color = nullptr;
    for (const auto& Published : Palette.Overrides)
        if (Published.Slot == Canonical && Published.Parameter == Tint->ParameterName)
        {
            if (Color)
                return Fail(Error, TEXT("The requested public tint binding is ambiguous."));
            Color = &Published;
        }
    FLinearColor DefaultColor, EffectiveColor;
    const FMaterialParameterInfo TintParameter(Tint->ParameterName);
    if (!Color || Color->Id.IsNone() || !ValidText(Color->Id.ToString(), 128) || !ValidText(Tint->ParameterName.ToString(), 128) ||
        !Original->GetVectorParameterValue(TintParameter, DefaultColor) || !Material->GetVectorParameterValue(TintParameter, EffectiveColor) ||
        DefaultColor != Color->Value || EffectiveColor != DefaultColor || DefaultColor.A != 1.f ||
        !Finite(DefaultColor.R, 65504.f) || !Finite(DefaultColor.G, 65504.f) || !Finite(DefaultColor.B, 65504.f) ||
        DefaultColor.R < 0.f || DefaultColor.G < 0.f || DefaultColor.B < 0.f)
        return Fail(Error, TEXT("The requested public tint is not the actual opaque linear default of the canonical source."));

    UTexture* SourceTexture = nullptr;
    UTexture* EffectiveTexture = nullptr;
    const FMaterialParameterInfo TextureParameter(Sample->ParameterName);
    if (!Original->GetTextureParameterValue(TextureParameter, SourceTexture) || !SourceTexture ||
        SourceTexture != Sample->Texture.Get() || !Material->GetTextureParameterValue(TextureParameter, EffectiveTexture) ||
        EffectiveTexture != SourceTexture)
        return Fail(Error, TEXT("The fitted texture does not match the original source texture parameter."));
    auto* Image = Cast<UTexture2D>(SourceTexture);
    if (!Image || Sample->SamplerType != (Image->SRGB ? SAMPLERTYPE_Color : SAMPLERTYPE_LinearColor))
        return Fail(Error, TEXT("The texture sample does not use the source image's color space."));
    TSharedPtr<FJsonObject> TextureRow;
    if (!ReadTexture(*Image, Budget, TextureRow, Error))
        return false;

    UsedIds.Add(Color->Id);
    Row.SetObjectField(TEXT("texture"), TextureRow);
    Row.SetStringField(TEXT("canonical_slot"), Canonical.ToString());
    Row.SetStringField(TEXT("source_material"), Original->GetPathName());
    Row.SetStringField(TEXT("material"), Material->GetPathName());
    Row.SetNumberField(TEXT("uv_channel"), EffectiveUv);
    Row.SetStringField(TEXT("tint_id"), Color->Id.ToString());
    Row.SetStringField(TEXT("tint_parameter"), Tint->ParameterName.ToString());
    Row.SetArrayField(TEXT("tint_linear"), { MakeShared<FJsonValueNumber>(DefaultColor.R), MakeShared<FJsonValueNumber>(DefaultColor.G),
        MakeShared<FJsonValueNumber>(DefaultColor.B), MakeShared<FJsonValueNumber>(DefaultColor.A) });
    return true;
}
}

bool DescribeHumanDuckOutfitPreview(const FHumanDuckNativeOutfit& Fitted, const UChaosOutfitAsset& Source,
    const USkeletalMesh& Body, const FString& SourceSize, const FString& HeadHash, const FString& BodyHash,
    const TCHAR* Id, const FHumanDuckOutfitPalette& Palette, FJsonObject& Row, FString& Error)
{
    Error.Reset();
    const bool bOff = Id && FCString::Strcmp(Id, TEXT("off")) == 0;
    if (!Id || (!bOff && FCString::Strcmp(Id, TEXT("on")) != 0 && FCString::Strcmp(Id, TEXT("default")) != 0) ||
        !ValidText(SourceSize, 64) || SourceSize != SourceSize.TrimStartAndEnd() || SourceSize.Contains(TEXT("/")) ||
        SourceSize.Contains(TEXT("\\")) || SourceSize.Contains(TEXT(":")) || SourceSize.Equals(TEXT("None"), ESearchCase::IgnoreCase) ||
        !ValidHash(HeadHash) || !ValidHash(BodyHash) || !ValidAssetPath(Source.GetPathName()) || !ValidAssetPath(Body.GetPathName()) ||
        !ValidAssetPath(Palette.WardrobeItem) || Palette.Overrides.IsEmpty() || Palette.Overrides.Num() > 64)
        return Fail(Error, TEXT("The Outfit source size, case, palette, or exact DNA hashes are invalid."));

    const USkeletalMesh* Outfit = Fitted.SkeletalMesh.Get();
    const auto* Render = Outfit ? Outfit->GetResourceForRendering() : nullptr;
    if (!Outfit || !ValidAssetPath(Outfit->GetPathName()) || !Render || !Render->LODRenderData.IsValidIndex(0))
        return Fail(Error, TEXT("The fitted Outfit has no readable render LOD0."));
    const auto& Lod = Render->LODRenderData[0];
    const uint32 Count = Lod.GetNumVertices();
    const int32 UvCount = Lod.GetNumTexCoords();
    const auto* Skin = Lod.GetSkinWeightVertexBuffer();
    const auto& Positions = Lod.StaticVertexBuffers.PositionVertexBuffer;
    const auto& Attributes = Lod.StaticVertexBuffers.StaticMeshVertexBuffer;
    if (Count < 3 || Count > MaxVertices || UvCount < 1 || UvCount > 8 || Lod.RenderSections.IsEmpty() ||
        Lod.RenderSections.Num() > MaxSections || !Skin || Skin->GetNumVertices() != Count ||
        !Skin->GetDataVertexBuffer()->GetWeightData() || (Skin->GetVariableBonesPerVertex() &&
            (Skin->GetLookupVertexBuffer()->GetNumVertices() != Count || !Skin->GetLookupVertexBuffer()->GetLookupData())) ||
        Positions.GetNumVertices() != Count || Attributes.GetNumVertices() != Count || !Positions.GetVertexData() ||
        !Attributes.GetTangentData() || !Attributes.GetTexCoordData() || !Lod.MultiSizeIndexContainer.IsIndexBufferValid())
        return Fail(Error, TEXT("The fitted mesh has invalid or unavailable CPU render vertices, UVs, sections or skin weights."));

    const auto* IndexBuffer = Lod.MultiSizeIndexContainer.GetIndexBuffer();
    const int32 IndexCount = IndexBuffer->Num();
    const uint8 IndexStride = Lod.MultiSizeIndexContainer.GetDataTypeSize();
    if (IndexCount < 3 || IndexCount > MaxIndices || IndexCount % 3 != 0 || (IndexStride != 2 && IndexStride != 4) ||
        IndexBuffer->GetResourceDataSize() < static_cast<int64>(IndexCount) * IndexStride)
        return Fail(Error, TEXT("The fitted mesh index buffer is missing or outside the preview bounds."));
    int64 Budget = EncodedSize(int64(Count) * 6 * sizeof(float)) + EncodedSize(int64(Count) * UvCount * 2 * sizeof(float)) +
        EncodedSize(int64(IndexCount) * sizeof(uint32)) + EncodedSize((int64(Count) + 1) * sizeof(uint32));
    if (Budget > MaxEncodedBinaryPerCase)
        return Fail(Error, TEXT("The fitted mesh exceeds the v1 preview budget."));
    TArray<uint32> Indices;
    Lod.MultiSizeIndexContainer.GetIndexBuffer(Indices);

    const auto& OutfitRef = Outfit->GetRefSkeleton();
    const auto& BodyRef = Body.GetRefSkeleton();
    TArray<FMatrix44f> OutfitBind, BodyBind;
    if (!ReadBind(OutfitRef, OutfitBind) || !ReadBind(BodyRef, BodyBind))
        return Fail(Error, TEXT("The Outfit or actual leader body has an invalid reference skeleton."));
    TArray<int32> BodyIndices;
    TArray<TSharedPtr<FJsonValue>> Bones;
    BodyIndices.Reserve(OutfitBind.Num());
    Bones.Reserve(OutfitBind.Num());
    for (int32 Bone = 0; Bone < OutfitBind.Num(); ++Bone)
    {
        const FName Name = OutfitRef.GetBoneName(Bone);
        const int32 BodyBone = BodyRef.FindBoneIndex(Name);
        BodyIndices.Add(BodyBone);
        auto BoneRow = MakeShared<FJsonObject>();
        BoneRow->SetStringField(TEXT("name"), Name.ToString());
        BoneRow->SetNumberField(TEXT("parent"), OutfitRef.GetParentIndex(Bone));
        BoneRow->SetArrayField(TEXT("outfit_bind"), MatrixValues(OutfitBind[Bone]));
        if (BodyBind.IsValidIndex(BodyBone))
            BoneRow->SetArrayField(TEXT("body_bind"), MatrixValues(BodyBind[BodyBone]));
        else
            BoneRow->SetField(TEXT("body_bind"), MakeShared<FJsonValueNull>());
        Bones.Add(MakeShared<FJsonValueObject>(BoneRow));
    }

    TArray<int32> Owners;
    Owners.Init(INDEX_NONE, Count);
    TArray<TSharedPtr<FJsonValue>> Sections;
    TSet<FName> UsedIds;
    uint32 NextIndex = 0;
    for (int32 SectionId = 0; SectionId < Lod.RenderSections.Num(); ++SectionId)
    {
        const auto& Section = Lod.RenderSections[SectionId];
        if (Section.bDisabled || Section.BaseIndex != NextIndex || Section.NumTriangles == 0 ||
            Section.NumTriangles > (uint32(IndexCount) - NextIndex) / 3 || Section.NumVertices == 0 ||
            Section.BaseVertexIndex >= Count || Section.NumVertices > Count - Section.BaseVertexIndex ||
            !Outfit->GetMaterials().IsValidIndex(Section.MaterialIndex))
            return Fail(Error, TEXT("A fitted Outfit section has an invalid material, index span or vertex range."));
        const uint32 LastVertex = Section.BaseVertexIndex + Section.NumVertices;
        for (uint32 Vertex = Section.BaseVertexIndex; Vertex < LastVertex; ++Vertex)
        {
            if (Owners[Vertex] != INDEX_NONE)
                return Fail(Error, TEXT("Fitted Outfit sections overlap vertex ownership and BoneMaps."));
            Owners[Vertex] = SectionId;
        }
        const uint32 SectionIndexCount = Section.NumTriangles * 3;
        for (uint32 Index = NextIndex; Index < NextIndex + SectionIndexCount; ++Index)
            if (Indices[Index] < Section.BaseVertexIndex || Indices[Index] >= LastVertex)
                return Fail(Error, TEXT("A fitted triangle lies outside its section BoneMap's vertex range."));

        auto MaterialRow = MakeShared<FJsonObject>();
        MaterialRow->SetNumberField(TEXT("first_index"), NextIndex);
        MaterialRow->SetNumberField(TEXT("index_count"), SectionIndexCount);
        if (!DescribeMaterial(Outfit->GetMaterials()[Section.MaterialIndex], Fitted, Source, Palette, UvCount, bOff,
            Budget, UsedIds, *MaterialRow, Error))
        {
            Error = FString::Printf(TEXT("Outfit render section %d: %s"), SectionId, *Error);
            return false;
        }
        Sections.Add(MakeShared<FJsonValueObject>(MaterialRow));
        NextIndex += SectionIndexCount;
    }
    if (NextIndex != uint32(IndexCount) || Owners.Contains(INDEX_NONE) || UsedIds.Num() != Palette.Overrides.Num())
        return Fail(Error, TEXT("The fitted sections do not cover all render geometry and published colors."));

    TArray<float> Vertices, Uvs;
    TArray<uint32> Offsets;
    TArray<uint16> Pairs;
    Vertices.Reserve(Count * 6);
    Uvs.Reserve(Count * UvCount * 2);
    Offsets.Reserve(Count + 1);
    for (uint32 Vertex = 0; Vertex < Count; ++Vertex)
    {
        const FVector3f Position = Positions.VertexPosition(Vertex);
        const FVector4f Normal = Attributes.VertexTangentZ(Vertex);
        const float NormalSquared = Normal.X * Normal.X + Normal.Y * Normal.Y + Normal.Z * Normal.Z;
        if (!Finite(Position.X) || !Finite(Position.Y) || !Finite(Position.Z) || !Finite(Normal.X, 2.f) ||
            !Finite(Normal.Y, 2.f) || !Finite(Normal.Z, 2.f) || NormalSquared < .5f || NormalSquared > 1.5f)
            return Fail(Error, TEXT("A fitted position or geometric normal is invalid."));
        Vertices.Append({ Position.X, Position.Y, Position.Z, Normal.X, Normal.Y, Normal.Z });
        for (int32 Uv = 0; Uv < UvCount; ++Uv)
        {
            const auto Value = Attributes.GetVertexUV(Vertex, Uv);
            if (!Finite(Value.X) || !Finite(Value.Y))
                return Fail(Error, TEXT("A fitted UV coordinate is non-finite or outside the supported range."));
            Uvs.Append({ Value.X, Value.Y });
        }

        uint32 WeightOffset = 0, InfluenceCount = 0;
        Skin->GetVertexInfluenceOffsetCount(Vertex, WeightOffset, InfluenceCount);
        const auto* PackedWeights = Skin->GetDataVertexBuffer();
        if (InfluenceCount == 0 || InfluenceCount > Skin->GetMaxBoneInfluences() ||
            uint64(WeightOffset) + uint64(InfluenceCount) * PackedWeights->GetBoneIndexAndWeightByteSize() >
            uint64(PackedWeights->GetVertexDataSize()))
            return Fail(Error, TEXT("The render skin influence lookup is invalid."));
        const auto& BoneMap = Lod.RenderSections[Owners[Vertex]].BoneMap;
        const int32 FirstPair = Pairs.Num();
        Offsets.Add(FirstPair / 2);
        uint32 WeightSum = 0;
        for (uint32 Influence = 0; Influence < InfluenceCount; ++Influence)
        {
            const uint16 Weight = Skin->GetBoneWeight(Vertex, Influence);
            if (!Weight)
                continue;
            const uint32 LocalBone = Skin->GetBoneIndex(Vertex, Influence);
            if (LocalBone >= uint32(BoneMap.Num()))
                return Fail(Error, TEXT("A fitted influence lies outside its render section BoneMap."));
            const uint16 Bone = BoneMap[LocalBone];
            if (!BodyIndices.IsValidIndex(Bone) || !BodyBind.IsValidIndex(BodyIndices[Bone]))
                return Fail(Error, TEXT("A fitted influence is missing from the actual leader body."));
            const int32 Parent = OutfitRef.GetParentIndex(Bone), BodyParent = BodyRef.GetParentIndex(BodyIndices[Bone]);
            if (Parent == INDEX_NONE ? BodyParent != INDEX_NONE : BodyParent == INDEX_NONE ||
                OutfitRef.GetBoneName(Parent) != BodyRef.GetBoneName(BodyParent))
                return Fail(Error, TEXT("A fitted influence has a different hierarchy from the leader body."));
            for (int32 Previous = FirstPair; Previous < Pairs.Num(); Previous += 2)
                if (Pairs[Previous] == Bone)
                    return Fail(Error, TEXT("A fitted vertex contains a repeated weighted bone."));
            Pairs.Append({ Bone, Weight });
            WeightSum += Weight;
        }
        if (WeightSum < 65528 || WeightSum > 65542 || (Pairs.Num() - FirstPair) / 2 > MaxInfluences ||
            Budget + EncodedSize(int64(Pairs.Num()) * sizeof(uint16)) > MaxEncodedBinaryPerCase)
            return Fail(Error, TEXT("The fitted weights are unnormalized or outside the preview influence or byte budget."));
    }
    Offsets.Add(Pairs.Num() / 2);

    Row.SetStringField(TEXT("id"), Id);
    Row.SetStringField(TEXT("outfit"), Source.GetPathName());
    Row.SetStringField(TEXT("source_size"), SourceSize);
    Row.SetStringField(TEXT("mesh"), Outfit->GetPathName());
    Row.SetStringField(TEXT("body_mesh"), Body.GetPathName());
    Row.SetStringField(TEXT("head_sha256"), HeadHash);
    Row.SetStringField(TEXT("body_sha256"), BodyHash);
    Row.SetNumberField(TEXT("vertex_count"), Count);
    Row.SetNumberField(TEXT("index_count"), Indices.Num());
    Row.SetNumberField(TEXT("uv_count"), UvCount);
    Row.SetStringField(TEXT("vertices_f32le"), Bytes(Vertices));
    Row.SetStringField(TEXT("uvs_f32le"), Bytes(Uvs));
    Row.SetStringField(TEXT("indices_u32le"), Bytes(Indices));
    Row.SetStringField(TEXT("skin_offsets_u32le"), Bytes(Offsets));
    Row.SetStringField(TEXT("skin_pairs_u16le"), Bytes(Pairs));
    Row.SetArrayField(TEXT("bones"), MoveTemp(Bones));
    Row.SetArrayField(TEXT("sections"), MoveTemp(Sections));
    return true;
}
