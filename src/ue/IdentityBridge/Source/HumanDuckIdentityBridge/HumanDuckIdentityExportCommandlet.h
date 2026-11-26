#pragma once

#include "Commandlets/Commandlet.h"
#include "HumanDuckIdentityExportCommandlet.generated.h"

UCLASS()
class UHumanDuckIdentityExportCommandlet : public UCommandlet
{
    GENERATED_BODY()

public:
    UHumanDuckIdentityExportCommandlet();
    int32 Main(const FString& Params) override;
};
