#pragma once
#include "Commandlets/Commandlet.h"
#include "CheckHumanDuckCommandlet.generated.h"
UCLASS()
class UCheckHumanDuckCommandlet : public UCommandlet
{
    GENERATED_BODY()
public:
    UCheckHumanDuckCommandlet();
    int32 Main(const FString& Params) override;
};
