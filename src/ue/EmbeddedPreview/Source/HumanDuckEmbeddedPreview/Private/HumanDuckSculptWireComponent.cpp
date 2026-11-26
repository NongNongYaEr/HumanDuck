#include "HumanDuckSculptWireComponent.h"

#include "GlobalRenderResources.h"
#include "MeshElementCollector.h"
#include "PrimitiveSceneProxy.h"
#include "PrimitiveViewRelevance.h"
#include "RenderingThread.h"
#include "SceneManagement.h"
#include "SceneView.h"

namespace
{
constexpr uint8 BehindNearPlane = 16;

struct FProjectedWirePoint
{
    FVector3f World;
    FVector2f Pixel;
    // Second moments of the incident edge vectors in screen space, in xx, xy, yy order.
    FVector3f Footprint = FVector3f::ZeroVector;
    float PixelScale;
    uint8 ClipFlags;
};

bool IsProjectedWireEdge(const FProjectedWirePoint& A, const FProjectedWirePoint& B)
{
    return ((A.ClipFlags | B.ClipFlags) & BehindNearPlane) == 0 && (A.ClipFlags & B.ClipFlags) == 0;
}

class FHumanDuckSculptWireProxy final : public FPrimitiveSceneProxy
{
public:
    FHumanDuckSculptWireProxy(const UHumanDuckSculptWireComponent& Component, float Pixels, FLinearColor InColor)
        : FPrimitiveSceneProxy(&Component), Mesh(Component.GetWireMesh()), LinePixels(Pixels), LineColor(InColor)
    {
        bWillEverBeLit = false;
    }

    void Update(TSharedPtr<const FHumanDuckSculptWireMesh, ESPMode::ThreadSafe> InMesh, float Pixels, FLinearColor InColor)
    {
        Mesh = MoveTemp(InMesh);
        LinePixels = Pixels;
        LineColor = InColor;
    }

    virtual SIZE_T GetTypeHash() const override
    {
        static const uint8 TypeTag = 0;
        return reinterpret_cast<SIZE_T>(&TypeTag);
    }

    virtual uint32 GetMemoryFootprint() const override { return sizeof(*this) + GetAllocatedSize(); }

    virtual FPrimitiveViewRelevance GetViewRelevance(const FSceneView* View) const override
    {
        FPrimitiveViewRelevance Relevance;
        Relevance.bDrawRelevance = IsShown(View);
        Relevance.bDynamicRelevance = true;
        Relevance.bRenderInMainPass = ShouldRenderInMainPass();
        Relevance.bNormalTranslucency = true;
        return Relevance;
    }

    virtual void GetDynamicMeshElements(const TArray<const FSceneView*>& Views, const FSceneViewFamily&,
        uint32 VisibilityMap, FMeshElementCollector& Collector) const override
    {
        if (!Mesh)
            return;
        for (int32 View = 0; View < Views.Num(); ++View)
        {
            if ((VisibilityMap & (1u << View)) != 0)
                DrawWire(*Views[View], static_cast<FSimpleElementCollector*>(Collector.GetPDI(View))->BatchedElements);
        }
    }

private:
    void DrawWire(const FSceneView& View, FBatchedElements& Batch) const
    {
        const FIntPoint Size = View.UnscaledViewRect.Size();
        if (Size.X <= 0 || Size.Y <= 0 || View.bIsSceneCapture || View.bIsReflectionCapture)
            return;

        const bool Perspective = View.IsPerspectiveProjection();
        const FVector Eye = View.ViewMatrices.GetViewOrigin();
        const FMatrix& Projection = View.ViewMatrices.GetWorldToClip();
        const FMatrix& Unprojection = View.ViewMatrices.GetClipToWorld();
        const FVector3f PixelRight(FVector(Unprojection.TransformVector(FVector(2. / Size.X, 0, 0))));
        const FVector3f PixelUp(FVector(Unprojection.TransformVector(FVector(0, 2. / Size.Y, 0))));
        constexpr double SurfaceBiasCm = .04;
        const FVector OrthoBias = -View.GetViewDirection() * SurfaceBiasCm;
        TArray<FProjectedWirePoint> Points;
        Points.Reserve(Mesh->Points.Num());
        for (const FVector3f& Point : Mesh->Points)
        {
            const FVector World(Point);
            const FVector4 Clip = Projection.TransformFVector4(FVector4(World, 1));
            if (Perspective && Clip.W <= View.NearClippingDistance + SurfaceBiasCm)
            {
                Points.Add({FVector3f::ZeroVector, FVector2f::ZeroVector, FVector3f::ZeroVector, 0, BehindNearPlane});
                continue;
            }
            const double Limit = Clip.W * 1.02;
            const uint8 Flags = (Clip.X < -Limit ? 1 : 0) | (Clip.X > Limit ? 2 : 0) |
                (Clip.Y < -Limit ? 4 : 0) | (Clip.Y > Limit ? 8 : 0);
            // Shift toward the camera along the original ray to keep the overlay on the visible skin.
            const FVector Bias = Perspective ? (Eye - World) * (SurfaceBiasCm / Clip.W) : OrthoBias;
            const FVector2f Pixel(Clip.X * Size.X / (2 * Clip.W), Clip.Y * Size.Y / (2 * Clip.W));
            const float PixelScale = static_cast<float>(Perspective ? Clip.W - SurfaceBiasCm : Clip.W);
            Points.Add({FVector3f(World + Bias), Pixel, FVector3f::ZeroVector, PixelScale, Flags});
        }

        for (const FIntPoint Edge : *Mesh->Edges)
        {
            FProjectedWirePoint& A = Points[Edge.X];
            FProjectedWirePoint& B = Points[Edge.Y];
            if (!IsProjectedWireEdge(A, B))
                continue;
            const FVector2f Delta = B.Pixel - A.Pixel;
            const FVector3f Moment(Delta.X * Delta.X, Delta.X * Delta.Y, Delta.Y * Delta.Y);
            A.Footprint += Moment;
            B.Footprint += Moment;
        }

        // Account for the lower raster resolution of the 50% and 70% viewport quality settings.
        const float FilterWidth = 1.f / FMath::Clamp(View.Family->SecondaryViewFraction, .5f, 1.f);
        const float FadeStart = FMath::Max(.8f * FilterWidth, .65f * LinePixels);
        const float FadeEnd = FadeStart + FMath::Max(2.8f * FilterWidth, 1.55f * LinePixels);
        const float Outer = (LinePixels + FilterWidth) * .5f;
        const float Inner = FMath::Abs(LinePixels - FilterWidth) * .5f;
        const float Coverage = FMath::Min(LinePixels / FilterWidth, 1.f);
        const int32 LastRow = Inner == 0.f ? 2 : 3;
        float Offsets[] = {-Outer, -Inner, Inner, Outer};
        Offsets[LastRow] = Outer;
        const FLinearColor Clear(LineColor.R, LineColor.G, LineColor.B, 0);
        for (const FIntPoint Edge : *Mesh->Edges)
        {
            const FProjectedWirePoint& A = Points[Edge.X];
            const FProjectedWirePoint& B = Points[Edge.Y];
            if (!IsProjectedWireEdge(A, B))
                continue;
            const FVector2f Delta = B.Pixel - A.Pixel;
            const float Length = Delta.Size();
            if (Length * 1.5f <= FadeStart)
                continue;
            const FVector2f Across(-Delta.Y / Length, Delta.X / Length);
            const FVector3f PerpendicularMoment(Across.X * Across.X, 2.f * Across.X * Across.Y, Across.Y * Across.Y);
            // A regular quad grid has two transverse neighbours per endpoint. Their projected spacing
            // also catches long edges crowded together by foreshortening at the silhouette.
            const float AcrossPixels = FMath::Sqrt(FMath::Max(0.f,
                FVector3f::DotProduct(A.Footprint + B.Footprint, PerpendicularMoment) * .25f));
            const float Spacing = FMath::Min(Length * 1.5f, AcrossPixels);
            const float Opacity = Coverage * FMath::SmoothStep(FadeStart, FadeEnd, Spacing);
            if (Opacity < 1.f / 255.f)
                continue;

            const FVector3f AcrossWorld = PixelRight * Across.X + PixelUp * Across.Y;
            const FVector3f AlongWorld = (PixelRight * Delta.X + PixelUp * Delta.Y) * (.25f / Length);
            const FVector3f Start = A.World - AlongWorld * A.PixelScale;
            const FVector3f End = B.World + AlongWorld * B.PixelScale;
            const FLinearColor Ink(LineColor.R, LineColor.G, LineColor.B, Opacity);
            // Simple-element lines draw opaque even through DrawTranslucentLine. A blended strip
            // lets subpixel coverage and the distance fade act on the underlying skin color.
            int32 Previous = INDEX_NONE;
            for (int32 Row = 0; Row <= LastRow; ++Row)
            {
                const FVector3f Offset = AcrossWorld * Offsets[Row];
                const FLinearColor& Color = Row == 0 || Row == LastRow ? Clear : Ink;
                const int32 First = Batch.AddVertexf(FVector4f(Start + Offset * A.PixelScale, 1), FVector2f::ZeroVector, Color, FHitProxyId());
                const int32 Second = Batch.AddVertexf(FVector4f(End + Offset * B.PixelScale, 1), FVector2f::ZeroVector, Color, FHitProxyId());
                if (Previous != INDEX_NONE)
                {
                    Batch.AddTriangle(Previous, Previous + 1, First, GWhiteTexture, SE_BLEND_Translucent);
                    Batch.AddTriangle(First, Previous + 1, Second, GWhiteTexture, SE_BLEND_Translucent);
                }
                Previous = First;
            }
        }
    }

    TSharedPtr<const FHumanDuckSculptWireMesh, ESPMode::ThreadSafe> Mesh;
    float LinePixels;
    FLinearColor LineColor;
};
}

UHumanDuckSculptWireComponent::UHumanDuckSculptWireComponent()
{
    SetCollisionEnabled(ECollisionEnabled::NoCollision);
    SetCastShadow(false);
    bUseAsOccluder = false;
    bReceivesDecals = false;
    SetGenerateOverlapEvents(false);
}

void UHumanDuckSculptWireComponent::UpdateWire(TSharedPtr<const FHumanDuckSculptWireMesh, ESPMode::ThreadSafe> Mesh,
    float Pixels, FLinearColor Color)
{
    if (WireMesh != Mesh)
    {
        WireMesh = MoveTemp(Mesh);
        UpdateBounds();
        MarkRenderTransformDirty();
    }
    LinePixels = Pixels;
    LineColor = Color;
    if (SceneProxy)
        MarkRenderDynamicDataDirty();
}

FPrimitiveSceneProxy* UHumanDuckSculptWireComponent::CreateSceneProxy()
{
    return WireMesh ? new FHumanDuckSculptWireProxy(*this, LinePixels, LineColor) : nullptr;
}

void UHumanDuckSculptWireComponent::SendRenderDynamicData_Concurrent()
{
    Super::SendRenderDynamicData_Concurrent();
    if (auto* Proxy = static_cast<FHumanDuckSculptWireProxy*>(SceneProxy))
    {
        ENQUEUE_RENDER_COMMAND(HumanDuckSculptWire)(
            [Proxy, Mesh = WireMesh, Pixels = LinePixels, Color = LineColor](FRHICommandListImmediate&) mutable
            {
                Proxy->Update(MoveTemp(Mesh), Pixels, Color);
            });
    }
}

FBoxSphereBounds UHumanDuckSculptWireComponent::CalcBounds(const FTransform&) const
{
    return WireMesh ? FBoxSphereBounds(WireMesh->Bounds) : FBoxSphereBounds(ForceInit);
}
