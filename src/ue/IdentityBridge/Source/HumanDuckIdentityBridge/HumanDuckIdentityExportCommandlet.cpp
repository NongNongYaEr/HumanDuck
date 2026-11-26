#include "HumanDuckIdentityExportCommandlet.h"
#include "HumanDuckIdentityDnaLayout.h"

#include "DNAReader.h"
#include "DNAUtils.h"
#include "dna/Reader.h"
#include "Dom/JsonObject.h"
#include "HAL/FileManager.h"
#include "MetaHumanCharacter.h"
#include "MetaHumanCharacterEditorSubsystem.h"
#include "MetaHumanCharacterIdentity.h"
#include "MetaHumanIdentity.h"
#include "MetaHumanIdentityParts.h"
#include "MetaHumanIdentityPose.h"
#include "Misc/EngineVersion.h"
#include "Misc/FileHelper.h"
#include "Misc/PackageName.h"
#include "Misc/Parse.h"
#include "Misc/Paths.h"
#include "Misc/ScopeExit.h"
#include "Modules/ModuleManager.h"
#include "Serialization/JsonSerializer.h"
#include "Serialization/MemoryWriter.h"
#include "UObject/StrongObjectPtr.h"
#include "UObject/UObjectGlobals.h"

IMPLEMENT_MODULE(FDefaultModuleImpl, HumanDuckIdentityBridge)

// Creator's UE 5.8 subsystem declares this exported Legacy overload locally to select the coordinate transform.
RIGLOGICMODULE_API TSharedPtr<IDNAReader> ReadDNAFromFile(const FString& Path, const FDNAConfig& DNAConfig);

namespace
{
constexpr int32 ConformedHeadVertices = 24049;
constexpr int64 MaximumDonorBytes = 256LL * 1024 * 1024;

template<typename T>
bool SameIndices(TArrayView<const T> A, TArrayView<const T> B)
{
    return A.Num() == B.Num() && (A.IsEmpty() || FMemory::Memcmp(A.GetData(), B.GetData(), A.Num() * sizeof(T)) == 0);
}
}

// StateToDna uses the donor's mesh and joint indexing. Check it before invoking Creator's native fit.
const TCHAR* HumanDuckIdentityDna::RigLayoutDifference(const IDNAReader& Dna, const IDNAReader& Reference, bool bCompareBehavior)
{
    if (Dna.GetTranslationUnit() != Reference.GetTranslationUnit() || Dna.GetRotationUnit() != Reference.GetRotationUnit() ||
        !(Dna.GetCoordinateSystem() == Reference.GetCoordinateSystem()) || !(Dna.GetRotationSign() == Reference.GetRotationSign()) ||
        Dna.GetRotationSequence() != Reference.GetRotationSequence() || Dna.GetFaceWindingOrder() != Reference.GetFaceWindingOrder())
        return TEXT("coordinate conventions");
    if (Dna.GetLODCount() != Reference.GetLODCount() || Dna.GetMeshCount() != Reference.GetMeshCount())
        return TEXT("mesh or LOD count");
    if (Dna.GetJointCount() != Reference.GetJointCount())
        return TEXT("joint count");
    for (uint16 Joint = 0; Joint < Dna.GetJointCount(); ++Joint)
    {
        if (Dna.GetJointName(Joint) != Reference.GetJointName(Joint) ||
            Dna.GetJointParentIndex(Joint) != Reference.GetJointParentIndex(Joint))
            return TEXT("joint hierarchy");
        if (Dna.GetNeutralJointTranslation(Joint).ContainsNaN() || Dna.GetNeutralJointRotation(Joint).ContainsNaN())
            return TEXT("neutral joint values");
    }
    if (bCompareBehavior)
    {
        if (Dna.GetGUIControlCount() != Reference.GetGUIControlCount() || Dna.GetRawControlCount() != Reference.GetRawControlCount() ||
            Dna.GetBlendShapeChannelCount() != Reference.GetBlendShapeChannelCount() || Dna.GetJointGroupCount() != Reference.GetJointGroupCount() ||
            !SameIndices(Dna.GetGUIToRawInputIndices(), Reference.GetGUIToRawInputIndices()) ||
            !SameIndices(Dna.GetGUIToRawOutputIndices(), Reference.GetGUIToRawOutputIndices()) ||
            !SameIndices(Dna.GetBlendShapeChannelOutputIndices(), Reference.GetBlendShapeChannelOutputIndices()))
            return TEXT("facial control or behavior layout");
        for (uint16 Control = 0; Control < Dna.GetGUIControlCount(); ++Control)
            if (Dna.GetGUIControlName(Control) != Reference.GetGUIControlName(Control))
                return TEXT("GUI control order");
        for (uint16 Control = 0; Control < Dna.GetRawControlCount(); ++Control)
            if (Dna.GetRawControlName(Control) != Reference.GetRawControlName(Control))
                return TEXT("raw control order");
        for (uint16 Channel = 0; Channel < Dna.GetBlendShapeChannelCount(); ++Channel)
            if (Dna.GetBlendShapeChannelName(Channel) != Reference.GetBlendShapeChannelName(Channel))
                return TEXT("blend-shape channel order");
    }
    for (uint16 Lod = 0; Lod < Dna.GetLODCount(); ++Lod)
        if (!SameIndices(Dna.GetMeshIndicesForLOD(Lod), Reference.GetMeshIndicesForLOD(Lod)) ||
            (bCompareBehavior && !SameIndices(Dna.GetJointIndicesForLOD(Lod), Reference.GetJointIndicesForLOD(Lod))))
            return TEXT("mesh or joint LOD mapping");
    for (uint16 Mesh = 0; Mesh < Dna.GetMeshCount(); ++Mesh)
    {
        if (Dna.GetMeshName(Mesh) != Reference.GetMeshName(Mesh) ||
            Dna.GetVertexPositionCount(Mesh) != Reference.GetVertexPositionCount(Mesh) ||
            Dna.GetVertexLayoutCount(Mesh) != Reference.GetVertexLayoutCount(Mesh) ||
            Dna.GetFaceCount(Mesh) != Reference.GetFaceCount(Mesh))
            return TEXT("mesh layout");
        if (Dna.GetSkinWeightsCount(Mesh) != Reference.GetSkinWeightsCount(Mesh) ||
            (bCompareBehavior && Dna.GetBlendShapeTargetCount(Mesh) != Reference.GetBlendShapeTargetCount(Mesh)))
            return TEXT("mesh skin or blend-shape layout");
        for (uint32 Vertex = 0; Vertex < Dna.GetVertexPositionCount(Mesh); ++Vertex)
            if (Dna.GetVertexPosition(Mesh, Vertex).ContainsNaN())
                return TEXT("neutral mesh positions");
        for (uint32 Layout = 0; Layout < Dna.GetVertexLayoutCount(Mesh); ++Layout)
            if (Dna.GetVertexLayout(Mesh, Layout).Position != Reference.GetVertexLayout(Mesh, Layout).Position)
                return TEXT("mesh vertex order");
        for (uint32 Face = 0; Face < Dna.GetFaceCount(Mesh); ++Face)
            if (!SameIndices(Dna.GetFaceVertexLayoutIndices(Mesh, Face), Reference.GetFaceVertexLayoutIndices(Mesh, Face)))
                return TEXT("mesh face topology");
    }
    return nullptr;
}

namespace
{
using HumanDuckIdentityDna::RigLayoutDifference;

struct FConformedHeadResult
{
    const TCHAR* Status = nullptr;
    FString Message;
    TSharedPtr<IDNAReader> Candidate;
    TSharedPtr<FJsonObject> GlobalDeltaProof;
    TArray<uint8> GlobalDeltaBasis;
    float GlobalDelta = 1.0f;
};

bool IsLocalDnaFile(const FString& Path)
{
    if (FPaths::IsRelative(Path) || !FPaths::GetExtension(Path).Equals(TEXT("dna"), ESearchCase::IgnoreCase))
        return false;
    const int64 Bytes = IFileManager::Get().FileSize(*Path);
    return Bytes >= 7 && Bytes <= MaximumDonorBytes;
}

bool IsStandaloneBody(const IDNAReader& Body)
{
    if (Body.GetLODCount() != 4 || Body.GetJointCount() != 342)
        return false;
    for (uint16 Mesh = 0; Mesh < Body.GetMeshCount(); ++Mesh)
        if (Body.GetMeshName(Mesh) == TEXT("head_lod0_mesh"))
            return false;
    for (uint16 Lod = 0; Lod < Body.GetLODCount(); ++Lod)
    {
        const FString Name = FString::Printf(TEXT("body_lod%d_mesh"), Lod);
        bool bFound = false;
        for (uint16 Mesh : Body.GetMeshIndicesForLOD(Lod))
        {
            if (Mesh >= Body.GetMeshCount() || Body.GetMeshName(Mesh) != Name)
                continue;
            const uint32 Count = Body.GetVertexPositionCount(Mesh);
            if (!Count || Body.GetSkinWeightsCount(Mesh) != Count)
                return false;
            for (uint32 Vertex = 0; Vertex < Count; ++Vertex)
                if (Body.GetVertexPosition(Mesh, Vertex).ContainsNaN())
                    return false;
            bFound = true;
            break;
        }
        if (!bFound)
            return false;
    }
    return true;
}

TSharedPtr<IDNAReader> ReadBodyFitDna(const FString& Path)
{
    return ReadDNAFromFile(Path, FDNAConfig::Source(ECoordinateSystemTransformPolicy::Transform));
}

TSharedPtr<FJsonObject> ProbeHeadGlobalDelta(const FMetaHumanCharacterIdentity::FState& Source,
    const IDNAReader& Donor)
{
    // The three states share the fitted model and differ only in Creator's vertex delta scale.
    FMetaHumanCharacterIdentity::FState State(Source);
    auto Settings = State.GetSettings();
    const auto Sample = [&](float Scale)
    {
        Settings.SetGlobalVertexDeltaScale(Scale);
        State.SetSettings(Settings);
        return State.StateToDna(Donor.Unwrap());
    };
    const auto Base = Sample(0.0f);
    const auto Middle = Sample(0.5f);
    const auto Full = Sample(1.0f);
    if (RigLayoutDifference(*Base, Donor) || RigLayoutDifference(*Middle, Donor) || RigLayoutDifference(*Full, Donor))
        return nullptr;

    const double ToMillimeters = Donor.GetTranslationUnit() == ETranslationUnit::CM ? 10.0 : 1000.0;
    double ShapeDelta = 0.0, ShapeError = 0.0, JointDelta = 0.0, JointError = 0.0, RotationDelta = 0.0;
    int32 VertexCount = 0;
    for (uint16 Mesh = 0; Mesh < Donor.GetMeshCount(); ++Mesh)
    {
        for (uint32 Vertex = 0; Vertex < Donor.GetVertexPositionCount(Mesh); ++Vertex)
        {
            const FVector A = Base->GetVertexPosition(Mesh, Vertex);
            const FVector B = Full->GetVertexPosition(Mesh, Vertex);
            const FVector Half = Middle->GetVertexPosition(Mesh, Vertex);
            if (A.ContainsNaN() || B.ContainsNaN() || Half.ContainsNaN())
                return nullptr;
            ShapeDelta = FMath::Max(ShapeDelta, FVector::Distance(A, B));
            ShapeError = FMath::Max(ShapeError, FVector::Distance((A + B) * 0.5, Half));
            ++VertexCount;
        }
    }
    for (uint16 Joint = 0; Joint < Donor.GetJointCount(); ++Joint)
    {
        const FVector A = Base->GetNeutralJointTranslation(Joint);
        const FVector B = Full->GetNeutralJointTranslation(Joint);
        const FVector Half = Middle->GetNeutralJointTranslation(Joint);
        if (A.ContainsNaN() || B.ContainsNaN() || Half.ContainsNaN())
            return nullptr;
        JointDelta = FMath::Max(JointDelta, FVector::Distance(A, B));
        JointError = FMath::Max(JointError, FVector::Distance((A + B) * 0.5, Half));
        const FVector Rotation = Base->GetNeutralJointRotation(Joint);
        RotationDelta = FMath::Max3(RotationDelta, FVector::Distance(Rotation, Full->GetNeutralJointRotation(Joint)),
            FVector::Distance(Rotation, Middle->GetNeutralJointRotation(Joint)));
    }

    const auto Result = MakeShared<FJsonObject>();
    Result->SetNumberField(TEXT("vertex_count"), VertexCount);
    Result->SetNumberField(TEXT("mesh_count"), Donor.GetMeshCount());
    Result->SetNumberField(TEXT("lod_count"), Donor.GetLODCount());
    Result->SetNumberField(TEXT("joint_count"), Donor.GetJointCount());
    Result->SetNumberField(TEXT("vertex_delta_mm"), ShapeDelta * ToMillimeters);
    Result->SetNumberField(TEXT("vertex_half_interpolation_error_mm"), ShapeError * ToMillimeters);
    Result->SetNumberField(TEXT("joint_delta_mm"), JointDelta * ToMillimeters);
    Result->SetNumberField(TEXT("joint_half_interpolation_error_mm"), JointError * ToMillimeters);
    Result->SetNumberField(TEXT("joint_rotation_change_in_source_units"), RotationDelta);
    return Result;
}

TArray<uint8> SampleHeadGlobalDelta(const FMetaHumanCharacterIdentity::FState& Source, const IDNAReader& Donor)
{
    FMetaHumanCharacterIdentity::FState State(Source);
    auto Settings = State.GetSettings();
    TArray<uint8> Payload;
    FMemoryWriter Output(Payload, true);
    const auto Write = [&](const auto& Value)
    {
        float X = Value.x, Y = Value.y, Z = Value.z;
        if (!FMath::IsFinite(X) || !FMath::IsFinite(Y) || !FMath::IsFinite(Z))
            return false;
        Output << X << Y << Z;
        return true;
    };
    uint32 Magic = 0x52464448u; // HDFR
    uint16 Version = 1, Samples = 5, MeshCount = Donor.GetMeshCount(), JointCount = Donor.GetJointCount();
    Output << Magic << Version << Samples << MeshCount << JointCount;
    for (uint16 Mesh = 0; Mesh < MeshCount; ++Mesh)
    {
        uint32 Count = Donor.GetVertexPositionCount(Mesh);
        Output << Count;
    }

    for (uint16 Sample = 0; Sample < Samples; ++Sample)
    {
        Settings.SetGlobalVertexDeltaScale(Sample / float(Samples - 1));
        State.SetSettings(Settings);
        const auto Dna = State.StateToDna(Donor.Unwrap());
        if (RigLayoutDifference(*Dna, Donor))
            return {};
        // Write in the file's coordinate conventions, matching WriteDNAToFile and the offline DNA reader.
        const auto& Raw = *Dna->Unwrap();
        for (uint16 Mesh = 0; Mesh < MeshCount; ++Mesh)
        {
            for (uint32 Vertex = 0; Vertex < Donor.GetVertexPositionCount(Mesh); ++Vertex)
                if (!Write(Raw.getVertexPosition(Mesh, Vertex)))
                    return {};
        }
        for (uint16 Joint = 0; Joint < JointCount; ++Joint)
        {
            if (!Dna->GetNeutralJointRotation(Joint).Equals(Donor.GetNeutralJointRotation(Joint), 0.0001) ||
                !Write(Raw.getNeutralJointTranslation(Joint)))
                return {};
        }
    }
    return Output.IsError() ? TArray<uint8>() : MoveTemp(Payload);
}

FConformedHeadResult FitConformedHead(const UMetaHumanIdentity& Identity, const UMetaHumanIdentityFace& Face,
    const FString& DonorPath, const FString& BodyReferencePath, const FImportFromIdentityParams& Options,
    bool bProbeGlobalDelta, bool bExportGlobalDelta)
{
    if (!IsLocalDnaFile(DonorPath))
        return { TEXT("invalid_donor"), TEXT("Select an existing complete UE 5.8 face DNA file as the head donor.") };

    const auto Donor = ReadDNAFromFile(DonorPath);
    if (!Donor || Donor->GetLODCount() != 8 || Donor->GetMeshCount() == 0 || Donor->GetMeshName(0) != TEXT("head_lod0_mesh") ||
        Donor->GetVertexPositionCount(0) != ConformedHeadVertices || Donor->GetJointCount() == 0 ||
        Donor->GetGUIControlCount() == 0 || Donor->GetRawControlCount() == 0 || Donor->GetJointGroupCount() == 0 ||
        Donor->GetBlendShapeChannelCount() == 0 || Donor->GetBlendShapeTargetCount(0) == 0 ||
        Donor->GetSkinWeightsCount(0) != ConformedHeadVertices || Donor->GetGUIToRawInputIndices().IsEmpty() ||
        Donor->GetBlendShapeChannelOutputIndices().IsEmpty())
        return { TEXT("invalid_donor"), TEXT("The head donor must be a complete standalone UE 5.8 face DNA with eight LODs and facial binding.") };

    const auto Archetype = UMetaHumanIdentityFace::GetPluginArchetypeDNAReader();
    if (!Archetype)
        return { TEXT("creator_unavailable"), TEXT("The local UE MetaHuman face archetype could not be loaded.") };
    // The Animator archetype defines the model's indexing. Creator-compatible donors can have different facial behavior.
    if (const TCHAR* Difference = RigLayoutDifference(*Donor, *Archetype, false))
        return { TEXT("invalid_donor"), FString::Printf(TEXT("The head donor differs from the local UE 5.8 face rig in %s."), Difference) };

    if (!Face.IsConformalRigValid())
        return { TEXT("invalid_conform"), TEXT("The saved conformed Identity is missing its local face rig mesh.") };
    const auto Conformal = Face.GetConformalVerticesWorldPos(EIdentityPoseType::Neutral);
    const auto* Head = Conformal.Find(EIdentityPartMeshes::Head);
    if (!Head || Head->Num() != ConformedHeadVertices)
        return { TEXT("invalid_conform"), TEXT("The saved conformed Identity has no complete neutral head geometry.") };
    for (const FVector& Position : *Head)
        if (Position.ContainsNaN())
            return { TEXT("invalid_conform"), TEXT("The saved conformed head has invalid vertex positions.") };

    TSharedPtr<IDNAReader> BodyReference, BodyFitHead;
    if (!BodyReferencePath.IsEmpty())
    {
        if (!IsLocalDnaFile(BodyReferencePath))
            return { TEXT("invalid_body_reference"), TEXT("Select an existing standalone UE 5.8 body DNA as the body reference.") };
        BodyReference = ReadBodyFitDna(BodyReferencePath);
        if (!BodyReference || !IsStandaloneBody(*BodyReference))
            return { TEXT("invalid_body_reference"), TEXT("The body reference must be a complete standalone UE 5.8 body DNA with four LODs.") };
        BodyFitHead = ReadBodyFitDna(DonorPath);
        if (!BodyFitHead)
            return { TEXT("invalid_donor"), TEXT("The selected head donor could not be opened in the body reference coordinate system.") };
    }

    auto* Subsystem = UMetaHumanCharacterEditorSubsystem::Get();
    if (!Subsystem)
        return { TEXT("creator_unavailable"), TEXT("The local MetaHuman Creator editor subsystem is unavailable.") };
    TStrongObjectPtr<UMetaHumanCharacter> Character(NewObject<UMetaHumanCharacter>(GetTransientPackage()));
    Subsystem->InitializeMetaHumanCharacter(Character.Get());
    if (!Character->IsCharacterValid() || !Subsystem->TryAddObjectToEdit(Character.Get()))
        return { TEXT("creator_unavailable"), TEXT("The local MetaHuman Creator could not initialize a temporary character.") };
    ON_SCOPE_EXIT { Subsystem->RemoveObjectToEdit(Character.Get()); };

    if (BodyReference)
    {
        // The reader overload performs the same body fit without recording the file-import analytics event.
        const EImportErrorCode BodyImported = Subsystem->ImportBodyWholeRig(Character.Get(), BodyReference.ToSharedRef(), BodyFitHead);
        if (BodyImported != EImportErrorCode::Success)
            return { TEXT("invalid_body_reference"), FString::Printf(TEXT("The local Creator could not fit the selected body reference (code %d)."), static_cast<int32>(BodyImported)) };
    }

    const EImportErrorCode Imported = Subsystem->ImportFromIdentity(Character.Get(), &Identity, Options);
    if (Imported == EImportErrorCode::NoEyeMeshesPresent)
        return { TEXT("missing_eye_meshes"), TEXT("The Identity is missing its conformed eye meshes.") };
    if (Imported == EImportErrorCode::NoTeethMeshPresent)
        return { TEXT("missing_teeth_mesh"), TEXT("The Identity is missing its conformed teeth mesh.") };
    if (Imported != EImportErrorCode::Success)
        return { TEXT("conform_fit_failed"), FString::Printf(TEXT("The local Creator could not fit this saved Identity (code %d)."), static_cast<int32>(Imported)) };
    const auto FaceState = Subsystem->GetFaceState(Character.Get());
    const auto Candidate = FaceState->StateToDna(Donor->Unwrap());
    if (const TCHAR* Difference = RigLayoutDifference(*Candidate, *Donor))
        return { TEXT("export_invalid"), FString::Printf(TEXT("The fitted DNA changed the donor's %s."), Difference) };
    const auto DeltaProof = bProbeGlobalDelta ? ProbeHeadGlobalDelta(*FaceState, *Donor) : nullptr;
    if (bProbeGlobalDelta && !DeltaProof)
        return { TEXT("export_invalid"), TEXT("The Global Delta samples changed the donor layout or contained invalid geometry.") };
    auto DeltaBasis = bExportGlobalDelta ? SampleHeadGlobalDelta(*FaceState, *Donor) : TArray<uint8>();
    const float GlobalDelta = FaceState->GetSettings().GlobalVertexDeltaScale();
    if (!FMath::IsFinite(GlobalDelta) || GlobalDelta < 0 || GlobalDelta > 1)
        DeltaBasis.Reset();
    if (bProbeGlobalDelta && bExportGlobalDelta && DeltaBasis.IsEmpty())
        return { TEXT("export_invalid"), TEXT("The Global Delta samples could not be stored in the donor layout.") };
    return { nullptr, {}, Candidate, DeltaProof, MoveTemp(DeltaBasis), GlobalDelta };
}
}

UHumanDuckIdentityExportCommandlet::UHumanDuckIdentityExportCommandlet()
{
    IsClient = false;
    IsServer = false;
    IsEditor = true;
    LogToConsole = true;
}

int32 UHumanDuckIdentityExportCommandlet::Main(const FString& Params)
{
    FString SourceContent, IdentityPackage, Output;
    if (!FParse::Value(*Params, TEXT("SourceContent="), SourceContent, false) ||
        !FParse::Value(*Params, TEXT("IdentityPackage="), IdentityPackage) ||
        !FParse::Value(*Params, TEXT("Output="), Output, false) || FPaths::IsRelative(SourceContent) || FPaths::IsRelative(Output))
    {
        UE_LOG(LogTemp, Error, TEXT("Expected absolute -SourceContent and -Output directories and a -IdentityPackage=/Game/.../Asset path."));
        return 2;
    }

    FPaths::NormalizeDirectoryName(SourceContent);
    FPaths::NormalizeDirectoryName(Output);
    if (!FPaths::CollapseRelativeDirectories(SourceContent) || !FPaths::CollapseRelativeDirectories(Output))
        return 2;
    const FString SourceRoot = FPaths::GetPath(SourceContent);
    if (SourceRoot.IsEmpty() || FPaths::IsSamePath(Output, SourceRoot) || FPaths::IsUnderDirectory(Output, SourceRoot))
    {
        UE_LOG(LogTemp, Error, TEXT("Identity export output must be outside the source project."));
        return 2;
    }

    IFileManager& Files = IFileManager::Get();
    const FString HeadName = TEXT("Identity-Head.dna");
    const FString BrowsName = TEXT("Identity-Brows.bin");
    const FString DeltaBasisName = TEXT("Identity-Head-Delta.bin");
    const FString Head = Output / HeadName;
    const FString Brows = Output / BrowsName;
    const FString DeltaBasisPath = Output / DeltaBasisName;
    const FString ReportPath = Output / TEXT("Identity-DNA.json");
    if (!Files.MakeDirectory(*Output, true) || Files.FileExists(*Head) || Files.FileExists(*Brows) ||
        Files.FileExists(*DeltaBasisPath) || Files.FileExists(*ReportPath))
    {
        UE_LOG(LogTemp, Error, TEXT("Identity export needs an output directory without existing export files."));
        return 2;
    }

    const TSharedRef<FJsonObject> Report = MakeShared<FJsonObject>();
    Report->SetStringField(TEXT("asset"), IdentityPackage);
    Report->SetStringField(TEXT("engine"), FEngineVersion::Current().ToString());
    const auto Finish = [&](bool bSuccess, const TCHAR* Status, const TCHAR* Message) -> int32
    {
        Report->SetBoolField(TEXT("success"), bSuccess);
        Report->SetStringField(TEXT("status"), Status);
        Report->SetStringField(TEXT("message"), Message);
        FString Json;
        if (!FJsonSerializer::Serialize(Report, TJsonWriterFactory<>::Create(&Json)) ||
            !FFileHelper::SaveStringToFile(Json, *ReportPath, FFileHelper::EEncodingOptions::ForceUTF8WithoutBOM))
            return 3;
        return bSuccess ? 0 : 1;
    };

    if (!SourceContent.EndsWith(TEXT("/Content"), ESearchCase::IgnoreCase) || !Files.DirectoryExists(*SourceContent))
        return Finish(false, TEXT("invalid_source"), TEXT("The source project's Content directory was not found."));
    if (!IdentityPackage.StartsWith(TEXT("/Game/")) || !FPackageName::IsValidLongPackageName(IdentityPackage))
        return Finish(false, TEXT("invalid_package"), TEXT("Select a MetaHuman Identity package under /Game/."));
    if (FModuleManager::Get().IsModuleLoaded(TEXT("HumanDuckOffline")))
        return Finish(false, TEXT("invalid_host"), TEXT("Run the dedicated IdentityBridge host with the receiving module disabled."));

    // All engine writes stay in the host. The source project is never launched or saved.
    const FString MountedContent = SourceContent + TEXT("/");
    FPackageName::RegisterMountPoint(TEXT("/Game/"), MountedContent);
    ON_SCOPE_EXIT { FPackageName::UnRegisterMountPoint(TEXT("/Game/"), MountedContent); };
    const FString AssetName = FPackageName::GetLongPackageAssetName(IdentityPackage);
    const FString ObjectPath = IdentityPackage + TEXT(".") + AssetName;
    UObject* Asset = LoadObject<UObject>(nullptr, *ObjectPath, nullptr, LOAD_NoWarn | LOAD_Quiet);
    if (!Asset)
        return Finish(false, TEXT("identity_not_found"), TEXT("The selected asset could not be loaded from the source Content directory."));
    UMetaHumanIdentity* Identity = Cast<UMetaHumanIdentity>(Asset);
    if (!Identity)
        return Finish(false, TEXT("not_identity"), TEXT("The selected asset is not a MetaHuman Identity."));
    const UMetaHumanIdentityFace* Face = Identity->FindPartOfClass<UMetaHumanIdentityFace>();
    if (!Face)
        return Finish(false, TEXT("missing_face"), TEXT("This MetaHuman Identity has no Face part."));
    const bool bEmbedded = Face->bIsAutoRigged != 0;
    Report->SetBoolField(TEXT("auto_rigged"), bEmbedded);
    Report->SetBoolField(TEXT("conformed"), Face->bIsConformed != 0);
    TSharedPtr<IDNAReader> Candidate;
    TArray<uint8> DeltaBasis;
    float GlobalDelta = 1.0f;
    if (bEmbedded)
    {
        Report->SetStringField(TEXT("mode"), TEXT("embedded"));
        if (!Face->HasDNABuffer())
            return Finish(false, TEXT("missing_dna"), TEXT("This MetaHuman Identity has no saved face DNA. An existing local DNA payload is required."));
        TArray<uint8> Payload = Face->GetDNABuffer();
        if (Payload.Num() < 7 || !LoadDNAFromBuffer(&Payload))
            return Finish(false, TEXT("invalid_dna"), TEXT("The saved face DNA payload cannot be read offline."));
    }
    else if (Face->bIsConformed)
    {
        Report->SetStringField(TEXT("mode"), TEXT("conformed_donor"));
        FString HeadDonor, BodyReference;
        if (!FParse::Value(*Params, TEXT("HeadDonor="), HeadDonor, false) || HeadDonor.IsEmpty())
            return Finish(false, TEXT("donor_required"), TEXT("This conformed Identity needs a complete local UE 5.8 head donor DNA."));
        FParse::Value(*Params, TEXT("BodyReference="), BodyReference, false);
        Report->SetBoolField(TEXT("body_reference"), !BodyReference.IsEmpty());
        FImportFromIdentityParams Options;
        Options.bUseEyeMeshes = FParse::Param(*Params, TEXT("UseEyeMeshes"));
        Options.bUseTeethMesh = FParse::Param(*Params, TEXT("UseTeethMesh"));
        Options.bUseMetricScale = FParse::Param(*Params, TEXT("UseMetricScale"));
        const auto FitOptions = MakeShared<FJsonObject>();
        FitOptions->SetBoolField(TEXT("use_eye_meshes"), Options.bUseEyeMeshes);
        FitOptions->SetBoolField(TEXT("use_teeth_mesh"), Options.bUseTeethMesh);
        FitOptions->SetBoolField(TEXT("use_metric_scale"), Options.bUseMetricScale);
        Report->SetObjectField(TEXT("fit_options"), FitOptions);
        auto Fit = FitConformedHead(*Identity, *Face, HeadDonor, BodyReference, Options,
            FParse::Param(*Params, TEXT("ProbeGlobalDelta")), FParse::Param(*Params, TEXT("ExportGlobalDelta")));
        if (Fit.Status)
            return Finish(false, Fit.Status, *Fit.Message);
        Candidate = Fit.Candidate;
        if (Fit.GlobalDeltaProof)
            Report->SetObjectField(TEXT("global_delta_proof"), Fit.GlobalDeltaProof);
        DeltaBasis = MoveTemp(Fit.GlobalDeltaBasis);
        GlobalDelta = Fit.GlobalDelta;
    }
    else
    {
        if (!Face->HasDNABuffer())
            return Finish(false, TEXT("missing_dna"), TEXT("This MetaHuman Identity has no saved face DNA. An existing local DNA payload is required."));
        return Finish(false, TEXT("not_rigged"), TEXT("The selected MetaHuman Identity is neither bound nor conformed."));
    }

    bool bKeepExport = false;
    ON_SCOPE_EXIT
    {
        if (!bKeepExport)
        {
            Files.Delete(*Head, false, false, true);
            Files.Delete(*Brows, false, false, true);
            Files.Delete(*DeltaBasisPath, false, false, true);
        }
    };
    if (Candidate)
        WriteDNAToFile(Candidate.Get(), EDNADataLayer::All, Head);
    else if (!Identity->ExportDNADataToFiles(Head, Brows))
        return Finish(false, TEXT("export_failed"), TEXT("Unreal failed to export the saved face DNA."));
    const TSharedPtr<IDNAReader> Readback = Candidate ? ReadDNAFromFile(Head) : LoadDNAFromFile(Head);
    const int64 HeadBytes = Files.FileSize(*Head);
    if (HeadBytes < 7 || !Readback || !Readback->GetLODCount() || !Readback->GetJointCount())
        return Finish(false, TEXT("export_invalid"), TEXT("The exported face DNA failed readback validation."));
    if (Candidate)
    {
        if (const TCHAR* Difference = RigLayoutDifference(*Readback, *Candidate))
            return Finish(false, TEXT("export_invalid"), *FString::Printf(TEXT("The exported DNA readback changed its %s."), Difference));
        for (uint32 Vertex = 0; Vertex < ConformedHeadVertices; ++Vertex)
        {
            const FVector Point = Readback->GetVertexPosition(0, Vertex);
            if (Point.ContainsNaN() || !Point.Equals(Candidate->GetVertexPosition(0, Vertex), 0.0001))
                return Finish(false, TEXT("export_invalid"), TEXT("The exported DNA did not retain its fitted neutral head on readback."));
        }
        Report->SetNumberField(TEXT("raw_head_vertices"), ConformedHeadVertices);
        Report->SetNumberField(TEXT("gui_control_count"), Readback->GetGUIControlCount());
        Report->SetNumberField(TEXT("blend_shape_channel_count"), Readback->GetBlendShapeChannelCount());
    }

    Report->SetStringField(TEXT("head"), HeadName);
    Report->SetNumberField(TEXT("head_bytes"), HeadBytes);
    Report->SetNumberField(TEXT("lod_count"), Readback->GetLODCount());
    Report->SetNumberField(TEXT("joint_count"), Readback->GetJointCount());
    if (!DeltaBasis.IsEmpty())
    {
        if (!FFileHelper::SaveArrayToFile(DeltaBasis, *DeltaBasisPath))
            return Finish(false, TEXT("export_failed"), TEXT("Could not save the sampled Global Delta basis."));
        Report->SetStringField(TEXT("global_delta_basis"), DeltaBasisName);
        Report->SetNumberField(TEXT("global_delta_basis_bytes"), DeltaBasis.Num());
        Report->SetNumberField(TEXT("global_delta_initial"), GlobalDelta);
    }
    const int64 BrowsBytes = Files.FileSize(*Brows);
    if (BrowsBytes > 0)
    {
        Report->SetStringField(TEXT("brows"), BrowsName);
        Report->SetNumberField(TEXT("brows_bytes"), BrowsBytes);
    }
    else
        Files.Delete(*Brows, false, false, true);

    const int32 Result = Finish(true, TEXT("exported"), Candidate ?
        TEXT("Exported a local donor-bound face fitted to the saved conformed Identity.") :
        TEXT("Exported the existing local Identity face DNA."));
    bKeepExport = Result == 0;
    return Result;
}
