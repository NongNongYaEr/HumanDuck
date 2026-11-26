#pragma once

#include "Kismet/BlueprintFunctionLibrary.h"
#include "HumanDuckLumenViewportLibrary.generated.h"

class ACameraActor;

UCLASS()
class UHumanDuckLumenViewportLibrary : public UBlueprintFunctionLibrary
{
    GENERATED_BODY()

public:
    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static FString WriteViewportFrame(ACameraActor* Camera, int32 Width, int32 Height, int64 Sequence, bool bMirror,
        const FString& OutputPath);
};
