#pragma once

#include "CoreMinimal.h"
#include "UObject/StrongObjectPtr.h"

class USkeletalMesh;

bool BuildHumanDuckOutfitPreviewRig(TArray<uint8>& Head, TArray<uint8>& Body, const FString& Folder,
    TStrongObjectPtr<USkeletalMesh>& FittedHead, TStrongObjectPtr<USkeletalMesh>& FittedBody, FString& Error);
