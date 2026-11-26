#include "HumanDuckCustomHeadCommandlet.h"
#include "HumanDuckIdentityDnaLayout.h"
#include "DNAReader.h"
#include "DNAUtils.h"
#include "Engine/StaticMesh.h"
#include "HAL/FileManager.h"
#include "MetaHumanCharacter.h"
#include "MetaHumanCharacterEditorSubsystem.h"
#include "MetaHumanCharacterIdentity.h"
#include "MetaHumanConformTargetParams.h"
#include "MetaHumanIdentityParts.h"
#include "Misc/FileHelper.h"
#include "Misc/Paths.h"
#include "Misc/ScopeExit.h"
#include "PromotedFrameUtils.h"
#include "UObject/StrongObjectPtr.h"

namespace
{
bool ReadTarget(const FString& File, FConformTargetParams& Params)
{
    TUniquePtr<FArchive> Input(IFileManager::Get().CreateFileReader(*File));
    if (!Input || Input->TotalSize() < 40)
        return false;
    int32 Version, Vertices, Indices;
    FVector3f Eye, At;
    float Fov;
    *Input << Version << Vertices << Indices << Eye << At << Fov;
    if (Version != 1 || Vertices < 3 || Vertices > 2000000 || Indices < 3 || Indices > 6000000 || Indices % 3 ||
        Input->TotalSize() != 40LL + Vertices * 12LL + Indices * 4LL || Eye.ContainsNaN() || At.ContainsNaN() ||
        Eye.Equals(At) || !FMath::IsFinite(Fov) || Fov < 20 || Fov > 110)
        return false;
    Params.CameraViewInfo.Location = FVector(Eye);
    Params.CameraViewInfo.Rotation = FVector(At - Eye).Rotation();
    Params.CameraViewInfo.FOV = Fov;
    Params.CameraViewInfo.AspectRatio = 1.0f;
    auto& Target = Params.ConformTargetMesh;
    Target.TargetPartsType = ETargetPartsType::HeadOnly;
    Target.HeadVertices.SetNumUninitialized(Vertices);
    Target.HeadVertexIndices.SetNumUninitialized(Indices);
    Input->Serialize(Target.HeadVertices.GetData(), Vertices * 12LL);
    Input->Serialize(Target.HeadVertexIndices.GetData(), Indices * 4LL);
    return !Input->IsError() && !Target.HeadVertices.ContainsByPredicate([](const FVector3f& P){ return P.ContainsNaN(); }) &&
        !Target.HeadVertexIndices.ContainsByPredicate([Vertices](int32 I){ return I < 0 || I >= Vertices; });
}
}

UHumanDuckCustomHeadCommandlet::UHumanDuckCustomHeadCommandlet()
{
    IsClient = false;
    IsServer = false;
    IsEditor = true;
    LogToConsole = true;
}

int32 UHumanDuckCustomHeadCommandlet::Main(const FString& Params)
{
    const FString Work = FPaths::ConvertRelativePathToFull(FPaths::ProjectSavedDir());
    auto Fail = [&](const FString& Message)
    {
        FFileHelper::SaveStringToFile(Message, *(Work / TEXT("solve-error.txt")), FFileHelper::EEncodingOptions::ForceUTF8WithoutBOM);
        UE_LOG(LogTemp, Error, TEXT("%s"), *Message);
        return 1;
    };
    FConformTargetParams Fit;
    if (!ReadTarget(Work / TEXT("target.bin"), Fit))
        return Fail(TEXT("参考头网格或追踪机位无效。"));
    const auto Donor = ReadDNAFromFile(Work / TEXT("donor.dna"));
    const auto Archetype = UMetaHumanIdentityFace::GetPluginArchetypeDNAReader();
    if (!Donor || !Archetype || Donor->GetGUIControlCount() == 0 || Donor->GetBlendShapeTargetCount(0) == 0 ||
        HumanDuckIdentityDna::RigLayoutDifference(*Donor, *Archetype, false))
        return Fail(TEXT("所选头部 DNA 与本机 Creator 的头部拓扑不兼容。"));
    auto* Creator = UMetaHumanCharacterEditorSubsystem::Get();
    TArray<FColor> Pixels;
    if (!Creator || !UPromotedFrameUtils::GetPromotedFrameAsPixelArrayFromDisk(Work / TEXT("reference.png"), Fit.ImageSize, Pixels) ||
        Fit.ImageSize != FIntPoint(720, 720) || Pixels.Num() != Fit.ImageSize.X * Fit.ImageSize.Y)
        return Fail(TEXT("无法读取 Creator 的正面追踪画面。"));
    // The archived front frame is unmirrored. Creator's X axis is the reverse of the standalone DNA preview.
    for (int32 Y = 0; Y < Fit.ImageSize.Y; ++Y)
        for (int32 X = 0; X < Fit.ImageSize.X / 2; ++X)
            Swap(Pixels[Y * Fit.ImageSize.X + X], Pixels[Y * Fit.ImageSize.X + Fit.ImageSize.X - 1 - X]);
    if (!Creator->TrackFaceLandmarksFromImage(Pixels, Fit.ImageSize.X, Fit.ImageSize.Y, Fit.CurveTrackingPoints))
        return Fail(TEXT("Creator 未能从原头正面追踪到五官。"));

    TStrongObjectPtr<UMetaHumanCharacter> Character(NewObject<UMetaHumanCharacter>());
    Creator->InitializeMetaHumanCharacter(Character.Get());
    if (!Character->IsCharacterValid() || !Creator->TryAddObjectToEdit(Character.Get()))
        return Fail(TEXT("本机 MetaHuman Creator 无法初始化编辑状态，请检查核心数据。"));
    ON_SCOPE_EXIT { Creator->RemoveObjectToEdit(Character.Get()); };
    // The synchronous API takes the geometry from Fit and uses the mesh key for its per-target pose state.
    TStrongObjectPtr<UStaticMesh> SourceKey(NewObject<UStaticMesh>());
    FMetaHumanCharacterTargetMeshKey Key;
    Key.HeadMesh = SourceKey.Get();
    Fit.bAutoSolve = true;
    Fit.BodyConformSolveSettings.PipelineName = TEXT("head_only");
    if (!Creator->ConformToTargetMeshes(Character.Get(), Key, Fit))
        return Fail(TEXT("MetaHuman Creator 未能完成头部求解。"));
    // Export before switching back to A pose, using the user's full facial rig as the DNA donor.
    const auto Head = Creator->GetFaceState(Character.Get())->StateToDna(Donor->Unwrap());
    if (const TCHAR* Difference = HumanDuckIdentityDna::RigLayoutDifference(*Head, *Donor))
        return Fail(FString::Printf(TEXT("求解后的面部绑定不匹配：%s"), Difference));
    const FString Output = Work / TEXT("solved.dna");
    WriteDNAToFile(&Head.Get(), EDNADataLayer::All, Output);
    const auto Reopened = ReadDNAFromFile(Output);
    if (!Reopened || HumanDuckIdentityDna::RigLayoutDifference(*Reopened, *Donor))
        return Fail(TEXT("无法重开求解后的完整头部 DNA。"));
    return 0;
}
