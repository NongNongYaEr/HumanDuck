#pragma once

#include "Kismet/BlueprintFunctionLibrary.h"
#include "HumanDuckOfflineAssemblyLibrary.generated.h"

class UBlueprint;
class UGroomAsset;
class UGroomBindingAsset;
class UMetaHumanCharacter;
class USkeletalMesh;

UCLASS()
class UHumanDuckOfflineAssemblyLibrary : public UBlueprintFunctionLibrary
{
    GENERATED_BODY()

public:
    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsAnimatedFaceMaps();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsCavityTextures();

    UFUNCTION(BlueprintCallable, Category="HumanDuck|Assembly")
    static bool SupportsCavityVisibility();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsGroomHighlights();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsHairBaseMaterial();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsEyePaletteCoordinates();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsOutfitHammer();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsOutfitClamp();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsOutfitCustomRegion();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsOutfitUvResize();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsOutfitNormalize();

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static bool SetMouthAppearance(UMetaHumanCharacter* Character, FLinearColor TeethColor,
        FLinearColor GumColor, FLinearColor PlaqueColor, float PlaqueAmount, int32 LashStyle,
        bool bLashesEnabled, FLinearColor LashDyeColor, float LashRoughness);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static bool SetLashPigment(UMetaHumanCharacter* Character, FLinearColor LashDyeColor, float Melanin, float Redness);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static FString SetSurfaceAppearance(UMetaHumanCharacter* Character, const FString& SurfaceJson);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static FString PrepareEmbeddedSkinVariants(const FString& Role, TArray<FString>& Packages);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static FString ValidateMaterialInstances(const FString& Json);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static FString SetMaterialInstances(UMetaHumanCharacter* Character, const FString& Json);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UBlueprint* Assemble(UMetaHumanCharacter* Character, FString& Error);

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsFacialWardrobe();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsNativeFacialGroom();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsAuthoredWardrobeGroom();

    UFUNCTION(BlueprintPure, Category = "HumanDuck")
    static bool SupportsAuthoredGroomStyle();

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UGroomBindingAsset* PrepareLongStraightScalpGroom(USkeletalMesh* Face, UGroomBindingAsset* StockBinding,
        FString& Error);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UGroomBindingAsset* PrepareCreatorEyelashGroom(USkeletalMesh* Face, UGroomBindingAsset* StockBinding,
        FString& Error);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UBlueprint* AssembleWithWardrobe(UMetaHumanCharacter* Character, const FString& WardrobePath, FString& Error);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UBlueprint* AssembleWithLocalAssets(UMetaHumanCharacter* Character, const FString& WardrobePath,
        const TMap<FString, FString>& TextureFiles, FString& Error);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UBlueprint* AssembleWithMinimumLod(UMetaHumanCharacter* Character, const FString& WardrobePath,
        const TMap<FString, FString>& TextureFiles, int32 MinimumLod, FString& Error);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UBlueprint* AssembleWithNativeGroom(UMetaHumanCharacter* Character, const FString& WardrobePath,
        const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
        int32 MatchingSection, const FString& GroomStyleJson, TArray<FString>& GroomStyleReport, FString& Error);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UBlueprint* AssembleWithNativeWardrobe(UMetaHumanCharacter* Character, const FString& WardrobePath,
        const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
        int32 MatchingSection, const FString& GroomStyleJson, const FString& NativeOutfitPath,
        const FString& NativeOutfitSourceSize, TArray<FString>& GroomStyleReport, TArray<FString>& OutfitReport, FString& Error);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UBlueprint* AssembleWithNativeWardrobePrune(UMetaHumanCharacter* Character, const FString& WardrobePath,
        const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
        int32 MatchingSection, const FString& GroomStyleJson, const FString& NativeOutfitPath,
        const FString& NativeOutfitSourceSize, bool bPruneSkinWeights,
        TArray<FString>& GroomStyleReport, TArray<FString>& OutfitReport, FString& Error);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UBlueprint* AssembleWithNativeWardrobeFitting(UMetaHumanCharacter* Character, const FString& WardrobePath,
        const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
        int32 MatchingSection, const FString& GroomStyleJson, const FString& NativeOutfitPath,
        const FString& NativeOutfitSourceSize, const TMap<FString, bool>& FittingOptions,
        TArray<FString>& GroomStyleReport, TArray<FString>& OutfitReport, FString& Error);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UBlueprint* AssembleWithNativeWardrobePalette(UMetaHumanCharacter* Character, const FString& WardrobePath,
        const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
        int32 MatchingSection, const FString& GroomStyleJson, const FString& NativeOutfitPath,
        const FString& NativeOutfitSourceSize, const TMap<FString, bool>& FittingOptions, const FString& PaletteJson,
        TArray<FString>& GroomStyleReport, TArray<FString>& OutfitReport, FString& Error);

    UFUNCTION(BlueprintCallable, Category = "HumanDuck")
    static UBlueprint* AssembleWithNativeCloth(UMetaHumanCharacter* Character, const FString& WardrobePath,
        const TMap<FString, FString>& TextureFiles, UGroomAsset* Groom, USkeletalMesh* GroomSourceMesh,
        int32 MatchingSection, const FString& GroomStyleJson, const FString& NativeClothPath,
        TArray<FString>& GroomStyleReport, TArray<FString>& ClothReport, FString& Error);
};
