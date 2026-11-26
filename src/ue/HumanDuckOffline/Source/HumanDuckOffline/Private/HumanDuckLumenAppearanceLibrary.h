#pragma once

#include "Kismet/BlueprintFunctionLibrary.h"
#include "HumanDuckLumenAppearanceLibrary.generated.h"

class AActor;

UCLASS()
class UHumanDuckLumenAppearanceLibrary : public UBlueprintFunctionLibrary
{
    GENERATED_BODY()

public:
    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static FString PrepareTextures(AActor* Character, const FString& ManifestFile, int64 Revision);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static FString ApplyAppearance(AActor* Character, const FString& SettingsJson);
};
