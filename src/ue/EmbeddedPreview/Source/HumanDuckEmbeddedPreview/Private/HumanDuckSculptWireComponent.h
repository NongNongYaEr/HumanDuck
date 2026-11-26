#pragma once

#include "Components/PrimitiveComponent.h"
#include "HumanDuckSculptWireComponent.generated.h"

struct FHumanDuckSculptWireMesh
{
    TArray<FVector3f> Points;
    TSharedPtr<const TArray<FIntPoint>, ESPMode::ThreadSafe> Edges;
    FBox Bounds{ForceInit};
};

UCLASS()
class UHumanDuckSculptWireComponent final : public UPrimitiveComponent
{
    GENERATED_BODY()

public:
    UHumanDuckSculptWireComponent();
    void UpdateWire(TSharedPtr<const FHumanDuckSculptWireMesh, ESPMode::ThreadSafe> Mesh, float Pixels, FLinearColor Color);
    const TSharedPtr<const FHumanDuckSculptWireMesh, ESPMode::ThreadSafe>& GetWireMesh() const { return WireMesh; }

private:
    virtual FPrimitiveSceneProxy* CreateSceneProxy() override;
    virtual void SendRenderDynamicData_Concurrent() override;
    virtual FBoxSphereBounds CalcBounds(const FTransform& LocalToWorld) const override;

    TSharedPtr<const FHumanDuckSculptWireMesh, ESPMode::ThreadSafe> WireMesh;
    float LinePixels = 1.f;
    FLinearColor LineColor = FLinearColor::Black;
};
