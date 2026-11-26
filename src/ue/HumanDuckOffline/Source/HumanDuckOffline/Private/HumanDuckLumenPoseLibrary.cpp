#include "HumanDuckLumenPoseLibrary.h"

#include "HumanDuckLumenPose.inl"

FString UHumanDuckLumenPoseLibrary::ApplyPose(AActor* Character, const FString& PoseJson)
{
    return HumanDuckLivePose::ApplyPose(Character, PoseJson);
}
