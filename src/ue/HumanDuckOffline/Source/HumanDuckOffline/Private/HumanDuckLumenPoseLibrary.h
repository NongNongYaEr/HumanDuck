#pragma once

#include "Kismet/BlueprintFunctionLibrary.h"
#include "HumanDuckLumenPoseLibrary.generated.h"

class AActor;

UCLASS()
class UHumanDuckLumenPoseLibrary : public UBlueprintFunctionLibrary
{
    GENERATED_BODY()

public:
    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static FString ApplyPose(AActor* Character, const FString& PoseJson);
};
