#pragma once

#include "CoreMinimal.h"

class FJsonObject;
class IDNAReader;

namespace HumanDuckFaceSkinProof
{
bool WriteDonorDifferential(const IDNAReader& Donor, const IDNAReader& Neutral, const IDNAReader& Creator,
    const FString& Output, const TSharedRef<FJsonObject>& Report, FString& Error);
}
