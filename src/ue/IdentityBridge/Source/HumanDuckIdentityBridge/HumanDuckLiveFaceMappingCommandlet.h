#pragma once

#include "Commandlets/Commandlet.h"
#include "HumanDuckLiveFaceMappingCommandlet.generated.h"

UCLASS()
class UHumanDuckLiveFaceMappingCommandlet : public UCommandlet
{
    GENERATED_BODY()

public:
    UHumanDuckLiveFaceMappingCommandlet();
    virtual int32 Main(const FString& Params) override;
};
