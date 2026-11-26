#pragma once

#include "CoreMinimal.h"

class IDNAReader;

namespace HumanDuckIdentityDna
{
const TCHAR* RigLayoutDifference(const IDNAReader& Dna, const IDNAReader& Reference, bool bCompareBehavior = true);
}
