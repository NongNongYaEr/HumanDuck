#pragma once

#include "CoreMinimal.h"
#include "Kismet/BlueprintFunctionLibrary.h"
#include "HumanDuckLumenWardrobeLibrary.generated.h"

class AActor;
class USkeletalMeshComponent;

UCLASS()
class UHumanDuckLumenWardrobeLibrary final : public UBlueprintFunctionLibrary
{
    GENERATED_BODY()

public:
    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static FString ApplyWardrobe(AActor* Character, const FString& BlueprintPath, const FString& WardrobeFile, int64 Revision);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static TArray<FString> ActiveWardrobeSlots(AActor* Character);
};

USkeletalMeshComponent* FindHumanDuckLiveWardrobeMesh(AActor& Character, FName Slot);
void RestoreHumanDuckLiveWardrobeGeometry(AActor& Character);
