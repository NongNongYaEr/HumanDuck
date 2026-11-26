#pragma once

#include "Commandlets/Commandlet.h"
#include "HumanDuckFaceSkinProofCommandlet.generated.h"

UCLASS()
class UHumanDuckFaceSkinProofCommandlet : public UCommandlet
{
    GENERATED_BODY()

public:
    UHumanDuckFaceSkinProofCommandlet();
    int32 Main(const FString& Params) override;
};
