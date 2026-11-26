#pragma once

#include "MetaHumanCharacter.h"

class UMaterialInstanceConstant;
class UMaterialInstance;
class UMaterialInstanceDynamic;
class UTexture2D;

#if WITH_EDITOR
UTexture2D* HumanDuckPrepareLinearCreatorCavity(const FString& Folder, const FString& SourceName, FString& Error);
#endif

struct FHumanDuckSurfaceAppearance
{
    static constexpr TCHAR MetadataKey[] = TEXT("HumanDuck.SurfaceAppearance");

    bool bSkin = false;
    bool bCalibratedTone = false;
    bool bLeftEye = false;
    bool bRightEye = false;
    bool bMakeup = false;
    FMetaHumanCharacterSkinSettings Skin;
    FMetaHumanCharacterEyesSettings Eyes;
    FMetaHumanCharacterMakeupSettings Makeup;
    FLinearColor SkinMultiplier = FLinearColor::White;
    int32 FaceDetail = 0;
    int32 BodyDetail = 0;
    int32 CreatorBodyTextureIndex = INDEX_NONE;

    static bool Read(const FString& Json, FHumanDuckSurfaceAppearance& Out, FString& Error);
    void Store(UMetaHumanCharacter& Character) const;
    bool ApplySkin(UMaterialInstanceConstant& Material, bool bFace, FString& Error, TArray<FName>* Unsupported = nullptr) const;
    bool ApplyEye(UMaterialInstanceConstant& Material, bool bLeft, FString& Error, TArray<FName>* Unsupported = nullptr) const;
    bool ApplyLiveSkin(UMaterialInstanceDynamic& Material, bool bFace, FString& Error, TArray<FName>& Unsupported) const;
    bool ApplyLiveEye(UMaterialInstanceDynamic& Material, bool bLeft, FString& Error, TArray<FName>& Unsupported) const;
    bool HasAutomaticScleraTint() const;
    void ApplyLiveSclera(UMaterialInstanceDynamic& Material, FString& Error, TArray<FName>& Unsupported) const;
    bool HasAuthoredSkinAccents() const;

private:
    FLinearColor AutomaticScleraTint() const;
    bool ApplySkinTo(UMaterialInstance& Material, bool bFace, FString& Error, TArray<FName>* Unsupported) const;
    bool ApplyEyeTo(UMaterialInstance& Material, bool bLeft, FString& Error, TArray<FName>* Unsupported) const;
};
