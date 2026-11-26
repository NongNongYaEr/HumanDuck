#pragma once

#include "CoreMinimal.h"

class AActor;

FString HumanDuckEmbeddedApplyShape(AActor& Character, const TCHAR* ShapeFile, int64 Revision);
FString HumanDuckEmbeddedApplyShapeBytes(AActor& Character, TConstArrayView<uint8> Bytes, int64 Revision);
int64 HumanDuckEmbeddedShapeRevision();
