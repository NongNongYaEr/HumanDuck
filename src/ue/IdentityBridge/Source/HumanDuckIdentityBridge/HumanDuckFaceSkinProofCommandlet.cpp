#include "HumanDuckFaceSkinProofCommandlet.h"
#include "HumanDuckFaceSkinDifferential.h"
#include "HumanDuckIdentityDnaLayout.h"

#include "DNAUtils.h"
#include "Dom/JsonObject.h"
#include "HAL/FileManager.h"
#include "Hash/Blake3.h"
#include "ImageUtils.h"
#include "MetaHumanCharacterIdentity.h"
#include "MetaHumanFaceTextureSynthesizer.h"
#include "MetaHumanIdentityParts.h"
#include "Misc/EngineVersion.h"
#include "Misc/FileHelper.h"
#include "Misc/Parse.h"
#include "Misc/Paths.h"
#include "Serialization/JsonSerializer.h"

namespace
{
using FCreatorSynth = FMetaHumanFaceTextureSynthesizer;
using EMap = FCreatorSynth::EMapType;

struct FOptions
{
    FString Donor, Output;
    int32 TextureIndex = 12;
    float U = .42f, V = .54f, Offset = .75f;
};

bool ReadOptions(const FString& Params, FOptions& Options)
{
    if (!FParse::Value(*Params, TEXT("Donor="), Options.Donor) ||
        !FParse::Value(*Params, TEXT("Output="), Options.Output) || FPaths::IsRelative(Options.Donor) ||
        FPaths::IsRelative(Options.Output) || !FPaths::GetExtension(Options.Donor).Equals(TEXT("dna"), ESearchCase::IgnoreCase))
        return false;
    FParse::Value(*Params, TEXT("TextureIndex="), Options.TextureIndex);
    FParse::Value(*Params, TEXT("U="), Options.U);
    FParse::Value(*Params, TEXT("V="), Options.V);
    FParse::Value(*Params, TEXT("Offset="), Options.Offset);
    const auto Unit = [](float V) { return FMath::IsFinite(V) && V >= 0 && V <= 1; };
    const int64 DonorBytes = IFileManager::Get().FileSize(*Options.Donor);
    return DonorBytes >= 7 && DonorBytes <= 256LL * 1024 * 1024 && Options.TextureIndex >= 0 &&
        Unit(Options.U) && Unit(Options.V) && Unit(Options.Offset) && Options.Offset > 0;
}

void SaveReport(const FString& Folder, const TSharedRef<FJsonObject>& Report)
{
    FString Json;
    if (FJsonSerializer::Serialize(Report, TJsonWriterFactory<>::Create(&Json)))
        FFileHelper::SaveStringToFile(Json, *(Folder / TEXT("FaceSkinProof.json")));
}

TSharedRef<FJsonObject> Difference(const IDNAReader& Before, const IDNAReader& After)
{
    const double ToMm = Before.GetTranslationUnit() == ETranslationUnit::CM ? 10.0 : 1000.0;
    const uint32 HeadVertices = Before.GetVertexPositionCount(0);
    double HeadMax = 0, HeadSumSquared = 0, JointMax = 0, JointRotationMax = 0;
    int32 ChangedHeadVertices = 0;
    for (uint32 Vertex = 0; Vertex < HeadVertices; ++Vertex)
    {
        const double Distance = FVector::Distance(Before.GetVertexPosition(0, Vertex), After.GetVertexPosition(0, Vertex)) * ToMm;
        HeadMax = FMath::Max(HeadMax, Distance);
        HeadSumSquared += Distance * Distance;
        ChangedHeadVertices += Distance > .001 ? 1 : 0;
    }
    for (uint16 Joint = 0; Joint < Before.GetJointCount(); ++Joint)
    {
        JointMax = FMath::Max(JointMax, FVector::Distance(Before.GetNeutralJointTranslation(Joint), After.GetNeutralJointTranslation(Joint)) * ToMm);
        JointRotationMax = FMath::Max(JointRotationMax, FVector::Distance(Before.GetNeutralJointRotation(Joint), After.GetNeutralJointRotation(Joint)));
    }
    auto Result = MakeShared<FJsonObject>();
    Result->SetNumberField(TEXT("head_max_mm"), HeadMax);
    Result->SetNumberField(TEXT("head_rms_mm"), FMath::Sqrt(HeadSumSquared / HeadVertices));
    Result->SetNumberField(TEXT("head_vertices_over_micron"), ChangedHeadVertices);
    Result->SetNumberField(TEXT("joint_max_mm"), JointMax);
    Result->SetNumberField(TEXT("joint_rotation_max_native_units"), JointRotationMax);
    return Result;
}

bool WriteImage(const FImage& Image, const FString& Output, const TCHAR* Name, const TCHAR* Encoding,
    const TSharedRef<FJsonObject>& Images, FString& Error)
{
    const FString Filename = FString(Name) + TEXT(".png");
    const FString Path = Output / Filename;
    FImage Readback;
    if (!FImageUtils::SaveImageByExtension(*Path, Image) || !FImageUtils::LoadImage(*Path, Readback) ||
        Readback.SizeX != Image.SizeX || Readback.SizeY != Image.SizeY || Readback.Format != Image.Format ||
        Readback.RawData != Image.RawData)
    {
        Error = TEXT("PNG readback did not preserve exact pixel bytes: ") + Filename;
        return false;
    }
    auto Record = MakeShared<FJsonObject>();
    Record->SetStringField(TEXT("file"), Filename);
    Record->SetStringField(TEXT("encoding"), Encoding);
    Record->SetStringField(TEXT("bgra8_blake3"), LexToString(FBlake3::HashBuffer(Image.RawData.GetData(), Image.RawData.Num())));
    Images->SetObjectField(Name, Record);
    return true;
}

bool SynthesizeMaps(const FCreatorSynth& Model, const FOptions& Options, int32 CompareIndex,
    const TSharedRef<FJsonObject>& Report, FString& Error)
{
    const int32 Width = Model.GetTextureSizeX(), Height = Model.GetTextureSizeY();
    if (Width <= 0 || Height <= 0 || Width > 8192 || Height > 8192 || Model.GetTextureFormat() != ERawImageFormat::BGRA8)
    {
        Error = TEXT("Unexpected Creator face texture dimensions or pixel format.");
        return false;
    }
    const TArray<EMap> Albedos = Model.GetSupportedAlbedoMapTypes();
    const TArray<EMap> Normals = Model.GetSupportedNormalMapTypes();
    if (!Albedos.Contains(EMap::Base) || !Normals.Contains(EMap::Base))
    {
        Error = TEXT("The local Creator model does not provide both base color and normal maps.");
        return false;
    }
    Report->SetNumberField(TEXT("width"), Width);
    Report->SetNumberField(TEXT("height"), Height);
    Report->SetNumberField(TEXT("supported_color_maps"), Albedos.Num());
    Report->SetNumberField(TEXT("supported_normal_maps"), Normals.Num());
    const auto Images = MakeShared<FJsonObject>();
    Report->SetObjectField(TEXT("maps"), Images);
    auto Params = FCreatorSynth::FTextureSynthesisParams{FVector2f(Options.U, Options.V), Options.TextureIndex, EMap::Base};
    FImage Color(Width, Height, ERawImageFormat::BGRA8, Model.GetTextureColorSpace());
    FImage Linear(Width, Height, ERawImageFormat::BGRA8, EGammaSpace::Linear);
    const auto ColorMaps = [&]
    {
        static constexpr const TCHAR* Names[] = {TEXT("base_color"), TEXT("cm1"), TEXT("cm2"), TEXT("cm3")};
        for (const EMap Type : Albedos)
        {
            Params.MapType = Type;
            FImage& Image = Type == EMap::Base ? Color : Linear;
            if (!Model.SynthesizeAlbedo(Params, Image) || !WriteImage(Image, Options.Output,
                Names[static_cast<int32>(Type)], Type == EMap::Base ? TEXT("sRGB") : TEXT("creator_color_delta"), Images, Error))
                return false;
        }
        return true;
    };
    const auto NormalMaps = [&]
    {
        static constexpr const TCHAR* Names[] = {TEXT("normal"), TEXT("wm1"), TEXT("wm2"), TEXT("wm3")};
        for (const EMap Type : Normals)
        {
            Params.MapType = Type;
            if (!Model.SelectNormal(Params, Linear) || !WriteImage(Linear, Options.Output,
                Names[static_cast<int32>(Type)], Type == EMap::Base ? TEXT("linear_directx_normal") : TEXT("creator_normal_delta"), Images, Error))
                return false;
        }
        return true;
    };
    if (!ColorMaps() || !NormalMaps() || !Model.SelectCavity(Options.TextureIndex, Linear) ||
        !WriteImage(Linear, Options.Output, TEXT("cavity"), TEXT("creator_rgb_cavity"), Images, Error))
    {
        if (Error.IsEmpty())
            Error = TEXT("The local Creator texture model could not synthesize a supported map.");
        return false;
    }
    const FBlake3Hash SelectedCavity = FBlake3::HashBuffer(Linear.RawData.GetData(), Linear.RawData.Num());
    if (!Model.SelectCavity(CompareIndex, Linear) || SelectedCavity == FBlake3::HashBuffer(Linear.RawData.GetData(), Linear.RawData.Num()))
    {
        Error = TEXT("The comparison Creator index did not produce distinct cavity texture bytes.");
        return false;
    }
    Report->SetStringField(TEXT("comparison_cavity_blake3"), LexToString(FBlake3::HashBuffer(Linear.RawData.GetData(), Linear.RawData.Num())));
    return true;
}
}

UHumanDuckFaceSkinProofCommandlet::UHumanDuckFaceSkinProofCommandlet()
{
    IsClient = false;
    IsServer = false;
    IsEditor = true;
    LogToConsole = true;
}

int32 UHumanDuckFaceSkinProofCommandlet::Main(const FString& Params)
{
    FOptions Options;
    if (!ReadOptions(Params, Options) || IFileManager::Get().DirectoryExists(*Options.Output) ||
        !IFileManager::Get().MakeDirectory(*Options.Output, true))
    {
        UE_LOG(LogTemp, Error, TEXT("Expected absolute -Donor=<face.dna>, fresh absolute -Output=<directory>, and optional -TextureIndex -U -V -Offset (>0)."));
        return 1;
    }
    const auto Report = MakeShared<FJsonObject>();
    Report->SetBoolField(TEXT("success"), false);
    Report->SetStringField(TEXT("engine"), FEngineVersion::Current().ToString());
    Report->SetStringField(TEXT("donor"), Options.Donor);
    const auto Fail = [&](const FString& Error)
    {
        Report->SetStringField(TEXT("error"), Error);
        SaveReport(Options.Output, Report);
        UE_LOG(LogTemp, Error, TEXT("%s"), *Error);
        return 1;
    };
    const auto Donor = ReadDNAFromFile(Options.Donor);
    const auto Archetype = UMetaHumanIdentityFace::GetPluginArchetypeDNAReader();
    if (!Donor || !Archetype || Donor->GetLODCount() != 8 || Donor->GetMeshCount() == 0 ||
        Donor->GetMeshName(0) != TEXT("head_lod0_mesh") || Donor->GetVertexPositionCount(0) != 24049 ||
        Donor->GetGUIControlCount() == 0 || Donor->GetBlendShapeChannelCount() == 0)
        return Fail(TEXT("A local, complete eight-LOD Creator-compatible face DNA is required."));
    if (const TCHAR* Layout = HumanDuckIdentityDna::RigLayoutDifference(*Donor, *Archetype, false))
        return Fail(FString(TEXT("Donor differs from the installed face archetype in ")) + Layout);

    const FString Content = FPaths::EnginePluginsDir() / TEXT("MetaHuman/MetaHumanCharacter/Content");
    const FString ModelPath = Content / TEXT("Optional/TextureSynthesis/TS-1.3-F_UE_res-1024_nchr-153");
    FCreatorSynth TextureModel;
    if (!TextureModel.Init(ModelPath, 2) || !TextureModel.IsValid())
        return Fail(TEXT("The local Creator face texture model is unavailable."));
    const int32 TextureCount = TextureModel.GetMaxHighFrequencyIndex();
    if (TextureCount < 2 || Options.TextureIndex >= TextureCount)
        return Fail(TEXT("The selected texture index is outside the installed model."));
    const int32 CompareIndex = (Options.TextureIndex + 1) % TextureCount;
    Report->SetNumberField(TEXT("texture_index"), Options.TextureIndex);
    Report->SetNumberField(TEXT("comparison_texture_index"), CompareIndex);
    Report->SetNumberField(TEXT("texture_model_index_count"), TextureCount);
    Report->SetNumberField(TEXT("creator_u"), Options.U);
    Report->SetNumberField(TEXT("creator_v"), Options.V);
    Report->SetNumberField(TEXT("texture_position_offset"), Options.Offset);
    FString Error;
    if (!SynthesizeMaps(TextureModel, Options, CompareIndex, Report, Error))
        return Fail(Error);
    TextureModel.Clear();

    FMetaHumanCharacterIdentity Identity;
    if (!Identity.Init(Content / TEXT("Face/IdentityTemplate"), Content / TEXT("Body/IdentityTemplate"),
        Archetype->Unwrap(), EMetaHumanCharacterOrientation::Y_UP))
        return Fail(TEXT("The local Creator face identity template is unavailable."));
    const auto State = Identity.CreateState();
    const FFitToTargetOptions Fit{EAlignmentOptions::None, true, false};
    if (!State || !State->FitToFaceDna(Donor.ToSharedRef(), Fit))
        return Fail(TEXT("The Creator statistical state could not be fitted from the supplied donor."));
    const int32 Variants = State->GetNumHighFrequencyVariants();
    if (Variants < 2 || FMath::Min(Options.TextureIndex, Variants - 1) == FMath::Min(CompareIndex, Variants - 1))
        return Fail(TEXT("The Creator identity does not have a distinct geometry variant for this comparison."));
    Report->SetNumberField(TEXT("face_identity_variant_count"), Variants);
    const auto Sample = [&](int32 Index, float Scale)
    {
        State->SetHighFrequencyVariant(FMath::Min(Index, Variants - 1));
        auto Settings = State->GetSettings();
        Settings.SetGlobalHighFrequencyScale(Scale);
        State->SetSettings(Settings);
        return State->StateToDna(Donor->Unwrap());
    };
    const auto Neutral = Sample(Options.TextureIndex, 0);
    const auto Candidate = Sample(Options.TextureIndex, Options.Offset);
    const auto Comparison = Sample(CompareIndex, Options.Offset);
    for (const IDNAReader* Dna : {&Neutral.Get(), &Candidate.Get(), &Comparison.Get()})
        if (const TCHAR* Layout = HumanDuckIdentityDna::RigLayoutDifference(*Dna, *Donor))
            return Fail(FString(TEXT("Synthesized state changed the donor's ")) + Layout);

    const auto OffsetDifference = Difference(Neutral.Get(), Candidate.Get());
    const auto IndexDifference = Difference(Candidate.Get(), Comparison.Get());
    Report->SetObjectField(TEXT("fit_difference_from_donor"), Difference(*Donor, Neutral.Get()));
    Report->SetObjectField(TEXT("offset_difference"), OffsetDifference);
    Report->SetObjectField(TEXT("index_difference"), IndexDifference);
    if (OffsetDifference->GetNumberField(TEXT("head_vertices_over_micron")) == 0 ||
        IndexDifference->GetNumberField(TEXT("head_vertices_over_micron")) == 0)
        return Fail(TEXT("Creator's skin index and offset did not both change head geometry."));

    const FString CandidatePath = Options.Output / TEXT("head-hf.dna");
    WriteDNAToFile(&Candidate.Get(), EDNADataLayer::All, CandidatePath);
    const auto Readback = ReadDNAFromFile(CandidatePath);
    if (!Readback || HumanDuckIdentityDna::RigLayoutDifference(*Readback, Candidate.Get()))
        return Fail(TEXT("The candidate face DNA did not retain the donor rig layout on disk."));
    for (uint16 Mesh = 0; Mesh < Candidate->GetMeshCount(); ++Mesh)
        for (uint32 Vertex = 0; Vertex < Candidate->GetVertexPositionCount(Mesh); ++Vertex)
            if (!Candidate->GetVertexPosition(Mesh, Vertex).Equals(Readback->GetVertexPosition(Mesh, Vertex), .0001))
                return Fail(TEXT("The candidate face DNA changed neutral vertices on disk."));
    Report->SetNumberField(TEXT("lod_count"), Readback->GetLODCount());
    Report->SetNumberField(TEXT("joint_count"), Readback->GetJointCount());
    Report->SetNumberField(TEXT("raw_controls"), Readback->GetRawControlCount());
    Report->SetStringField(TEXT("head"), TEXT("head-hf.dna"));
    if (!HumanDuckFaceSkinProof::WriteDonorDifferential(*Donor, Neutral.Get(), Candidate.Get(), Options.Output, Report, Error))
        return Fail(Error);
    Report->SetBoolField(TEXT("success"), true);
    SaveReport(Options.Output, Report);
    return 0;
}
