#pragma once

#include "CoreMinimal.h"

// Updates the assembly copy of the face DNA for the stock Face Copy Pose graph.
bool AlignHumanDuckFaceBind(TArray<uint8>& FaceDna, TArray<uint8>& BodyDna,
    TMap<FName, FVector>& WardrobeWitnessShiftsCm, FString& Error);
