#pragma once

#include "Commandlets/Commandlet.h"
#include "HumanDuckOutfitPreviewCommandlet.generated.h"

UCLASS()
class UHumanDuckOutfitPreviewCommandlet : public UCommandlet
{
    GENERATED_BODY()

public:
    UHumanDuckOutfitPreviewCommandlet();
    virtual int32 Main(const FString& Params) override;
};
