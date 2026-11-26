struct FPreviewClothingVisibility
{
    void SetVisible(AActor& Character, bool bVisible)
    {
        if (Owner.Get() != &Character)
        {
            Owner = &Character;
            Hidden.Reset();
        }
        if (bVisible)
        {
            for (const FHiddenClothing& Original : Hidden)
            {
                if (USceneComponent* Component = Original.Component.Get())
                {
                    Component->SetHiddenInGame(Original.bHiddenInGame);
                    Component->SetVisibility(Original.bVisible);
                }
            }
            Hidden.Reset();
            return;
        }

        static const FName Slots[] = {
            TEXT("WardrobeTop"), TEXT("WardrobeBottom"), TEXT("WardrobeNativeOutfit"), TEXT("WardrobeNativeCloth")
        };
        for (USceneComponent* Component : TInlineComponentArray<USceneComponent*>(&Character))
        {
            if (!Component || !MakeArrayView(Slots).Contains(Component->GetFName()) ||
                Hidden.ContainsByPredicate([Component](const FHiddenClothing& Original) { return Original.Component.Get() == Component; }))
                continue;
            Hidden.Add({Component, Component->GetVisibleFlag(), Component->bHiddenInGame != 0});
            Component->SetVisibility(false);
            Component->SetHiddenInGame(true);
        }
    }

private:
    struct FHiddenClothing
    {
        TWeakObjectPtr<USceneComponent> Component;
        bool bVisible, bHiddenInGame;
    };

    TWeakObjectPtr<AActor> Owner;
    TArray<FHiddenClothing, TInlineAllocator<4>> Hidden;
};
