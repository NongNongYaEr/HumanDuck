// These view modes use the same UE viewport, camera, and character as the lit preview.
extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SculptClayVersion()
{
    return 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetDisplay(int32 Mode, int32 ResolutionPercent, int32 DirectShadows)
{
    UGameViewportClient* Client = GEngine ? GEngine->GameViewport : nullptr;
    if (!IsInGameThread() || !Client || (ResolutionPercent != 50 && ResolutionPercent != 70 && ResolutionPercent != 100) ||
        (DirectShadows != 0 && DirectShadows != 1))
        return 1;

    EViewModeIndex ViewMode = VMI_Lit;
    switch (Mode)
    {
    case 0: break;
    case 1: ViewMode = VMI_LightingOnly; break;
    case 2: ViewMode = VMI_Wireframe; break;
    case 3: ViewMode = VMI_Unlit; break;
    case 4: break;
    default: return 1;
    }

    if (AActor* Actor = Preview.PreviewCharacter(); Actor && !HumanDuckEmbeddedSetSculptClay(*Actor, Mode == 4))
        return 1;
    Client->ViewModeIndex = ViewMode;
    FEngineShowFlags& Flags = *Client->GetEngineShowFlags();
    static TOptional<FEngineShowFlags> FlagsBeforeClay;
    if (Mode == 4 && !FlagsBeforeClay.IsSet())
        FlagsBeforeClay = Flags;
    if (Mode != 4 && FlagsBeforeClay.IsSet())
    {
        Flags = FlagsBeforeClay.GetValue();
        FlagsBeforeClay.Reset();
    }
    ApplyViewMode(ViewMode, true, Flags);
    Flags.SetDynamicShadows(DirectShadows != 0);
    if (Mode == 4)
    {
        Flags.SetLumenGlobalIllumination(false);
        Flags.SetLumenReflections(false);
        Flags.SetScreenSpaceReflections(false);
        Flags.SetContactShadows(false);
    }
    if (IConsoleVariable* Screen = IConsoleManager::Get().FindConsoleVariable(TEXT("r.SecondaryScreenPercentage.GameViewport")))
        Screen->Set(static_cast<float>(ResolutionPercent), ECVF_SetByCode);
    return 0;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetSculptWireframe(int32 Enabled, float Pixels, uint32 Rgb,
    const FVector3f* Points, int32 PointCount, const FIntPoint* Edges, int32 EdgeCount)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    if (!Actor || (Enabled != 0 && Enabled != 1))
        return 1;
    static TWeakObjectPtr<UHumanDuckSculptWireComponent> Wire;
    UHumanDuckSculptWireComponent* Component = Wire.Get();
    if (Component && Component->GetOwner() != Actor)
    {
        Component->DestroyComponent();
        Wire.Reset();
        Component = nullptr;
    }
    if (!Enabled)
    {
        if (Component)
            Component->SetVisibility(false);
        return 0;
    }
    if (!FMath::IsFinite(Pixels) || Pixels < .5f || Pixels > 3.f || Rgb > 0xffffffu ||
        PointCount < 0 || PointCount > 500000 || EdgeCount < 0 || EdgeCount > 1500000 ||
        ((PointCount != 0) != (Points != nullptr)) || ((EdgeCount != 0) != (Edges != nullptr)) || (!Points && Edges))
        return 1;
    TSharedPtr<const FHumanDuckSculptWireMesh, ESPMode::ThreadSafe> Mesh = Component ? Component->GetWireMesh() : nullptr;
    if (Points)
    {
        auto Updated = MakeShared<FHumanDuckSculptWireMesh, ESPMode::ThreadSafe>();
        Updated->Edges = Edges ? MakeShared<TArray<FIntPoint>, ESPMode::ThreadSafe>(Edges, EdgeCount) : Mesh ? Mesh->Edges : nullptr;
        if (!Updated->Edges || (!Edges && PointCount != Mesh->Points.Num()))
            return 1;
        if (Edges)
            for (const FIntPoint& Edge : *Updated->Edges)
                if (static_cast<uint32>(Edge.X) >= static_cast<uint32>(PointCount) ||
                    static_cast<uint32>(Edge.Y) >= static_cast<uint32>(PointCount))
                    return 1;
        Updated->Points.Append(Points, PointCount);
        for (const FVector3f& Point : Updated->Points)
        {
            if (Point.ContainsNaN())
                return 1;
            Updated->Bounds += FVector(Point);
        }
        Mesh = MoveTemp(Updated);
    }
    if (!Mesh)
        return 1;
    const FLinearColor Color = FLinearColor::FromSRGBColor(FColor((Rgb >> 16) & 255, (Rgb >> 8) & 255, Rgb & 255));
    if (!Component)
    {
        Component = NewObject<UHumanDuckSculptWireComponent>(Actor);
        Actor->AddInstanceComponent(Component);
        Component->UpdateWire(MoveTemp(Mesh), Pixels, Color);
        Component->RegisterComponent();
        Wire = Component;
    }
    else
    {
        Component->UpdateWire(MoveTemp(Mesh), Pixels, Color);
        Component->SetVisibility(true);
    }
    return 0;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetHeadOnly(int32 Enabled)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    if (!Actor || (Enabled != 0 && Enabled != 1))
        return 1;
    static TWeakObjectPtr<AActor> Owner;
    static TMap<TWeakObjectPtr<USceneComponent>, bool> OriginalHidden;
    if (Owner.Get() != Actor)
    {
        Owner = Actor;
        OriginalHidden.Reset();
    }
    if (Enabled == 0)
    {
        for (const auto& Item : OriginalHidden)
            if (USceneComponent* Component = Item.Key.Get())
                Component->SetHiddenInGame(Item.Value);
        OriginalHidden.Reset();
        return 0;
    }
    for (USceneComponent* Component : TInlineComponentArray<USceneComponent*>(Actor))
    {
        if (!Component)
            continue;
        const FString Name = Component->GetName();
        if (Name != TEXT("Body") && !Name.StartsWith(TEXT("WardrobeTop")) &&
            !Name.StartsWith(TEXT("WardrobeBottom")) && !Name.StartsWith(TEXT("WardrobeNative")))
            continue;
        if (!OriginalHidden.Contains(Component))
            OriginalHidden.Add(Component, Component->bHiddenInGame != 0);
        Component->SetHiddenInGame(true);
    }
    return 0;
}
