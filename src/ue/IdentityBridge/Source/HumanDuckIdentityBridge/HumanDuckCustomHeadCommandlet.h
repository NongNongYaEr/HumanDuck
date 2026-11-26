#pragma once

#include "Commandlets/Commandlet.h"
#include "HumanDuckCustomHeadCommandlet.generated.h"

UCLASS()
class UHumanDuckCustomHeadCommandlet : public UCommandlet
{
    GENERATED_BODY()
public:
    UHumanDuckCustomHeadCommandlet();
    int32 Main(const FString& Params) override;
};
