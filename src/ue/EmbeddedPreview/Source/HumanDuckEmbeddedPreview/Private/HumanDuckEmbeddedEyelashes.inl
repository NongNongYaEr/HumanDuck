class FPreviewEyelashes
{
public:
    void ReadPaths()
    {
        for (int32 Style = 1; Style <= StyleCount; ++Style)
            GConfig->GetString(TEXT("HumanDuck.EmbeddedPreview"), *FString::Printf(TEXT("EyelashGroomVariant%d"), Style),
                Paths[Style - 1], GGameIni);
    }

    void Bind(int32 InIndex, UGroomComponent& Component)
    {
        Index = InIndex;
        OriginalBinding.Reset(Component.BindingAsset.Get());
        OriginalUseCards = Component.bUseCards;
        OriginalGroups = Component.GroomGroupsDesc;
        for (const TObjectPtr<UMaterialInterface>& Material : Component.OverrideMaterials)
            OriginalMaterials.Emplace(Material.Get());
        Visible = Component.GetVisibleFlag();
    }

    bool Matches(int32 InIndex) const { return Index != INDEX_NONE && Index == InIndex; }
    int32 ComponentIndex() const { return Index; }
    int32 Variant() const { return Requested; }
    bool UsesOriginalCards() const { return OriginalUseCards; }

    UGroomBindingAsset* FindBinding(int32 Style)
    {
        if (Style == -1)
            return OriginalBinding.Get();
        if (Style < 1 || Style > StyleCount || Paths[Style - 1].IsEmpty())
            return nullptr;
        auto& Binding = Bindings[Style - 1];
        if (!Binding.IsValid())
            Binding.Reset(LoadObject<UGroomBindingAsset>(nullptr, *Paths[Style - 1]));
        return Binding.Get();
    }

    bool RequiresInstall(int32 Style) const { return Style != 0 && Style != Installed; }

    void Install(UGroomComponent& Component, UGroomAsset* Asset, UGroomBindingAsset* Binding, int32 Style)
    {
        Component.EmptyOverrideMaterials();
        Component.GroomGroupsDesc = Style == -1 ? OriginalGroups : TArray<FHairGroupDesc>();
        Component.SetGroomAsset(Asset, Binding);
        if (Style == -1)
            for (int32 Material = 0; Material < OriginalMaterials.Num(); ++Material)
                if (OriginalMaterials[Material].IsValid())
                    Component.SetMaterial(Material, OriginalMaterials[Material].Get());
        Installed = Style;
    }

    void Select(UGroomComponent& Component, int32 Style)
    {
        Requested = Style;
        Component.SetVisibility(Visible && Style != 0);
    }

    bool SetVisibility(bool InVisible)
    {
        Visible = InVisible;
        return Visible && Requested != 0;
    }

private:
    static constexpr int32 StyleCount = 6;
    FString Paths[StyleCount];
    TStrongObjectPtr<UGroomBindingAsset> Bindings[StyleCount], OriginalBinding;
    TArray<TStrongObjectPtr<UMaterialInterface>> OriginalMaterials;
    TArray<FHairGroupDesc> OriginalGroups;
    int32 Index = INDEX_NONE, Requested = -1, Installed = -1;
    bool Visible = true, OriginalUseCards = false;
};
