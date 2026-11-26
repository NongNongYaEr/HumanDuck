#include "HumanDuckFaceBind.h"

#include "DNAUtils.h"
#include "dna/BinaryStreamWriter.h"
#include "dna/Reader.h"
#include "status/Status.h"
#include "tdm/Quat.h"
#include "trio/streams/MemoryStream.h"

namespace
{
const tdm::rot_sign SourceSigns{tdm::rot_dir::positive, tdm::rot_dir::positive, tdm::rot_dir::positive};

bool ReadWorldBind(const IDNAReader& Reader, TArray<FTransform>& World)
{
    World.Reserve(Reader.GetJointCount());
    for (uint16 Joint = 0; Joint < Reader.GetJointCount(); ++Joint)
    {
        const uint16 Parent = Reader.GetJointParentIndex(Joint);
        if (Parent > Joint)
            return false;

        const FVector Translation = Reader.GetNeutralJointTranslation(Joint);
        const FVector Rotation = Reader.GetNeutralJointRotation(Joint);
        if (Translation.ContainsNaN() || Rotation.ContainsNaN())
            return false;

        const FVector Radians = Reader.GetRotationUnit() == ERotationUnit::Degrees
            ? Rotation * (UE_DOUBLE_PI / 180.0) : Rotation;
        const tdm::quat<double> Quaternion(
            {tdm::rad<double>(Radians.X), tdm::rad<double>(Radians.Y), tdm::rad<double>(Radians.Z)},
            tdm::rot_seq::xyz, SourceSigns);
        const FTransform Local(FQuat(Quaternion.x, Quaternion.y, Quaternion.z, Quaternion.w), Translation);
        FTransform& Transform = World.Add_GetRef(Parent == Joint ? Local : Local * World[Parent]);
        Transform.NormalizeRotation();
    }
    return !World.IsEmpty();
}
}

bool AlignHumanDuckFaceBind(TArray<uint8>& FaceDna, TArray<uint8>& BodyDna,
    TMap<FName, FVector>& WardrobeWitnessShiftsCm, FString& Error)
{
    const FDNAConfig Source = FDNAConfig::Source(ECoordinateSystemTransformPolicy::Transform);
    const TSharedPtr<IDNAReader> Face = LoadDNAFromBuffer(&FaceDna, Source);
    const TSharedPtr<IDNAReader> Body = LoadDNAFromBuffer(&BodyDna, Source);
    TArray<FTransform> FaceWorld, BodyWorld;
    if (!Face || !Body || Face->GetTranslationUnit() != Body->GetTranslationUnit() ||
        !ReadWorldBind(*Face, FaceWorld) || !ReadWorldBind(*Body, BodyWorld))
    {
        Error = TEXT("Could not read compatible face and body reference joints.");
        return false;
    }

    TMap<FName, uint16> BodyJoints;
    for (uint16 Joint = 0; Joint < Body->GetJointCount(); ++Joint)
        BodyJoints.Add(FName(*Body->GetJointName(Joint)), Joint);

    const auto Coordinate = Face->Unwrap()->getCoordinateSystem();
    if (!Coordinate.valid<double>())
    {
        Error = TEXT("The source face DNA has invalid coordinate axes.");
        return false;
    }
    const auto Basis = Coordinate.basis<double>();
    const double UnitToCm = Face->GetTranslationUnit() == ETranslationUnit::CM ? 1.0 : 100.0;
    WardrobeWitnessShiftsCm.Reset();

    // Copy Pose sets the shared bones to the body's component-space pose. Use
    // that same reference for skinning, while preserving independent face bones
    // in world space so their authored neutral positions stay with the face.
    TBitArray<> Changed(false, FaceWorld.Num());
    bool bNeedsAlignment = false;
    for (uint16 Joint = 0; Joint < Face->GetJointCount(); ++Joint)
    {
        const FName JointName(*Face->GetJointName(Joint));
        if (const uint16* BodyJoint = BodyJoints.Find(JointName))
        {
            if (!FaceWorld[Joint].Equals(BodyWorld[*BodyJoint], 1e-6))
            {
                // Wardrobe witnesses refer to the source rig in canonical axes. Record the
                // exact translation applied by this alignment in the same space and in cm.
                const FVector Delta = BodyWorld[*BodyJoint].GetTranslation() - FaceWorld[Joint].GetTranslation();
                WardrobeWitnessShiftsCm.Add(JointName, UnitToCm * FVector(
                    Delta.X * Basis[0][0] + Delta.Y * Basis[1][0] + Delta.Z * Basis[2][0],
                    Delta.X * Basis[0][1] + Delta.Y * Basis[1][1] + Delta.Z * Basis[2][1],
                    Delta.X * Basis[0][2] + Delta.Y * Basis[1][2] + Delta.Z * Basis[2][2]));
                FaceWorld[Joint] = BodyWorld[*BodyJoint];
                Changed[Joint] = true;
                bNeedsAlignment = true;
            }
        }
    }
    if (!bNeedsAlignment)
        return true;

    TArray<dna::Vector3> Translations, Rotations;
    Translations.Reserve(FaceWorld.Num());
    Rotations.Reserve(FaceWorld.Num());
    for (uint16 Joint = 0; Joint < Face->GetJointCount(); ++Joint)
    {
        const uint16 Parent = Face->GetJointParentIndex(Joint);
        FVector Translation = Face->GetNeutralJointTranslation(Joint);
        FVector Rotation = Face->GetNeutralJointRotation(Joint);
        if (Changed[Joint] || Changed[Parent])
        {
            const FTransform Local = Parent == Joint ? FaceWorld[Joint] :
                FaceWorld[Joint].GetRelativeTransform(FaceWorld[Parent]);
            Translation = Local.GetTranslation();
            const FQuat Quaternion = Local.GetRotation().GetNormalized();
            const auto Angles = tdm::quat<double>(Quaternion.X, Quaternion.Y, Quaternion.Z, Quaternion.W)
                .euler<tdm::rot_seq::xyz>(SourceSigns);
            Rotation = FVector(Angles[0].value, Angles[1].value, Angles[2].value);
            if (Face->GetRotationUnit() == ERotationUnit::Degrees)
                Rotation *= 180.0 / UE_DOUBLE_PI;
        }
        Translations.Add({float(Translation.X), float(Translation.Y), float(Translation.Z)});
        Rotations.Add({float(Rotation.X), float(Rotation.Y), float(Rotation.Z)});
    }

    auto Stream = pma::makeScoped<trio::MemoryStream>();
    auto Writer = pma::makeScoped<dna::BinaryStreamWriter>(Stream.get());
    Writer->setFrom(Face->Unwrap(), dna::DataLayer::All, dna::UnknownLayerPolicy::Preserve);
    Writer->setNeutralJointTranslations(Translations.GetData(), Face->GetJointCount());
    Writer->setNeutralJointRotations(Rotations.GetData(), Face->GetJointCount());
    Writer->write();
    if (!dna::Status::isOk() || Stream->size() == 0 || Stream->size() > MAX_int32)
    {
        Error = TEXT("Could not write the aligned face reference joints.");
        return false;
    }

    TArray<uint8> Aligned;
    Aligned.SetNumUninitialized(static_cast<int32>(Stream->size()));
    Stream->seek(0);
    if (Stream->read(reinterpret_cast<char*>(Aligned.GetData()), Aligned.Num()) != static_cast<size_t>(Aligned.Num()))
    {
        Error = TEXT("Could not read the aligned face DNA buffer.");
        return false;
    }
    FaceDna = MoveTemp(Aligned);
    return true;
}
