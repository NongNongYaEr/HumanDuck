#pragma once

#include "Commandlets/Commandlet.h"
#include "HumanDuckBodyRetargetCommandlet.generated.h"

UCLASS()
class UHumanDuckBodyRetargetCommandlet : public UCommandlet
{
    GENERATED_BODY()

public:
    UHumanDuckBodyRetargetCommandlet();
    virtual int32 Main(const FString& Params) override;
};
