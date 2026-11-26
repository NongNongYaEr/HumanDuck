#pragma once

#include "CoreMinimal.h"
#include "Kismet/BlueprintFunctionLibrary.h"
#include "HumanDuckLumenShapeLibrary.generated.h"

UCLASS()
class UHumanDuckLumenShapeLibrary final : public UBlueprintFunctionLibrary
{
    GENERATED_BODY()

public:
    UFUNCTION(BlueprintCallable, Category="HumanDuck")
    static FString ApplyShape(AActor* Character, const FString& ShapeFile, int64 Revision);

    UFUNCTION(BlueprintCallable, Category="HumanDuck")
    static FString ExportCookedGeometryMap(const FString& AssetFolder, const FString& OutputFile);
};
