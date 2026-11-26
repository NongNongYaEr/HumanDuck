#include "HumanDuckEmbeddedPose.h"

#include "HumanDuckLumenPose.inl"

FString HumanDuckEmbeddedApplyPose(AActor* Character, const FString& PoseJson)
{
    return HumanDuckLivePose::ApplyPose(Character, PoseJson);
}
