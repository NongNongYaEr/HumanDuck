#pragma once

#include "Commandlets/Commandlet.h"
#include "HumanDuckOutfitSizesCommandlet.generated.h"

UCLASS()
class UHumanDuckOutfitSizesCommandlet : public UCommandlet
{
    GENERATED_BODY()
public:
    UHumanDuckOutfitSizesCommandlet();
    virtual int32 Main(const FString& Params) override;
};
