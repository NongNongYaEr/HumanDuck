struct FPreviewToolLine
{
    float X1, Y1, X2, Y2;
};
static_assert(sizeof(FPreviewToolLine) == 16);

struct FPreviewToolMarker
{
    float X, Y;
    int32 Style;
};
static_assert(sizeof(FPreviewToolMarker) == 12);

class FPreviewToolOverlay
{
public:
    int32 Set(const FPreviewToolLine* NewLines, int32 LineCount,
        const FPreviewToolMarker* NewMarkers, int32 MarkerCount)
    {
        constexpr int32 Limit = 2048;
        if (LineCount < 0 || LineCount > Limit || MarkerCount < 0 || MarkerCount > Limit ||
            (LineCount != 0 && !NewLines) || (MarkerCount != 0 && !NewMarkers))
            return 1;

        for (int32 Index = 0; Index < LineCount; ++Index)
        {
            const FPreviewToolLine& Line = NewLines[Index];
            if (!ValidPoint(Line.X1, Line.Y1) || !ValidPoint(Line.X2, Line.Y2))
                return 1;
        }
        for (int32 Index = 0; Index < MarkerCount; ++Index)
        {
            const FPreviewToolMarker& Marker = NewMarkers[Index];
            if (!ValidPoint(Marker.X, Marker.Y))
                return 1;
        }

        Lines.Reset(LineCount);
        Markers.Reset(MarkerCount);
        if (LineCount)
            Lines.Append(NewLines, LineCount);
        if (MarkerCount)
            Markers.Append(NewMarkers, MarkerCount);
        return 0;
    }

    bool HasContent() const
    {
        return !Lines.IsEmpty() || !Markers.IsEmpty();
    }

    void Draw(FCanvas& Canvas, FIntPoint Size) const
    {
        const auto Point = [&Size](float X, float Y) { return FVector2D(X * Size.X, Y * Size.Y); };
        for (const FPreviewToolLine& Line : Lines)
            DrawLine(Canvas, Point(Line.X1, Line.Y1), Point(Line.X2, Line.Y2), FColor(51, 232, 245), 1);

        TOptional<FVector2D> Axes[3], SculptNormal;
        for (const FPreviewToolMarker& Marker : Markers)
            DrawMarker(Canvas, Point(Marker.X, Marker.Y), Marker.Style, Axes, SculptNormal);
    }

private:
    static bool ValidPoint(float X, float Y)
    {
        return FMath::IsFinite(X) && FMath::IsFinite(Y) && FMath::Abs(X) <= 4096.f && FMath::Abs(Y) <= 4096.f;
    }

    static void DrawLine(FCanvas& Canvas, FVector2D From, FVector2D To, FColor Color, int32 Width)
    {
        FCanvasLineItem Item(From, To);
        Item.SetColor(FLinearColor::FromSRGBColor(Color));
        Item.LineThickness = Width;
        Canvas.DrawItem(Item);
    }

    static void DrawCircle(FCanvas& Canvas, FVector2D Center, int32 Radius, FColor Color, int32 Width)
    {
        const int32 Sides = FMath::Clamp(Radius * 2, 12, 72);
        if (Width == 0)
        {
            FCanvasNGonItem Item(Center, FVector2D(Radius, Radius), Sides, FLinearColor::FromSRGBColor(Color));
            Canvas.DrawItem(Item);
            return;
        }

        const FVector2D Start = Center + FVector2D(Radius, 0);
        FVector2D Previous = Start;
        for (int32 Index = 1; Index < Sides; ++Index)
        {
            float Sin, Cos;
            FMath::SinCos(&Sin, &Cos, 2.f * UE_PI * Index / Sides);
            const FVector2D Next = Center + FVector2D(Cos * Radius, Sin * Radius);
            DrawLine(Canvas, Previous, Next, Color, Width);
            Previous = Next;
        }
        DrawLine(Canvas, Previous, Start, Color, Width);
    }

    static void DrawCross(FCanvas& Canvas, FVector2D Point, int32 Extent, FColor Color, int32 Width)
    {
        const FVector2D X(Extent, 0), Y(0, Extent);
        DrawLine(Canvas, Point - X, Point + X, Color, Width);
        DrawLine(Canvas, Point - Y, Point + Y, Color, Width);
    }

    static void DrawMarker(FCanvas& Canvas, FVector2D Point, int32 Style,
        TOptional<FVector2D> (&Axes)[3], TOptional<FVector2D>& SculptNormal)
    {
        const FColor Highlight(224, 224, 224), Neutral(150, 150, 150);
        const FColor AxisColors[] = {FColor(242, 77, 66), FColor(107, 207, 92), FColor(94, 156, 255)};
        const FColor CrossColors[] = {FColor(255, 199, 38), FColor(61, 219, 255), FColor(89, 255, 117), FColor::White};

        // The style values are shared with LiveUnrealPicture and the DX12 viewport.
        if (Style == 3300)
            SculptNormal = Point;
        else if (Style == 3310)
        {
            if (SculptNormal.IsSet())
                DrawLine(Canvas, SculptNormal.GetValue(), Point, AxisColors[0], 2);
            SculptNormal.Reset();
        }
        else if (Style >= 3100 && Style <= 3102)
            Axes[Style - 3100] = Point;
        else if (Style >= 3110 && Style <= 3112)
        {
            const int32 Axis = Style - 3110;
            if (Axes[Axis].IsSet())
                DrawLine(Canvas, Axes[Axis].GetValue(), Point, AxisColors[Axis], 2);
            Axes[Axis] = Point;
        }
        else if (Style >= 3200 && Style <= 3202)
            DrawCircle(Canvas, Point, 5, AxisColors[Style - 3200], 0);
        else if ((Style >= 3403 && Style <= 3424) || (Style >= 3503 && Style <= 3524))
        {
            const int32 Extent = Style % 100;
            const int32 Side = 2 * Extent + 1;
            FCanvasTileItem Item(Point - FVector2D(Extent, Extent), FVector2D(Side, Side),
                FLinearColor::FromSRGBColor(Style >= 3500 ? FColor::White : Highlight));
            Canvas.DrawItem(Item);
        }
        else if (Style > 1000 && Style <= 1512)
            DrawCircle(Canvas, Point, Style - 1000, Highlight, 1);
        else if (Style >= 306 && Style <= 349)
        {
            const int32 Radius = (Style - 300) / 2;
            const FColor Ink = Style % 2 == 1 ? Highlight : Neutral;
            DrawCircle(Canvas, Point, Radius, Ink, FMath::Max(1, Radius / 4));
            DrawCircle(Canvas, Point, FMath::Max(1, Radius / 6), Ink, 0);
        }
        else if (Style >= 2003 && Style <= 2624)
        {
            const int32 Radius = Style % 100;
            if (Radius < 3 || Radius > 24)
                return;

            const FColor Colors[] = {Highlight, Neutral, FColor(110, 110, 110), Neutral,
                AxisColors[0], Highlight, FColor(176, 117, 237)};
            const int32 Ring = FMath::Max(1, Radius / 6);
            const int32 Widths[] = {0, Ring, Ring, 0, 1, 1, 0};
            const int32 Kind = Style / 100 - 20;
            DrawCircle(Canvas, Point, Radius, Colors[Kind], Widths[Kind]);
        }
        else if (Style >= 0 && Style <= 3)
        {
            DrawCross(Canvas, Point, 7, FColor(13, 15, 20), 4);
            DrawCross(Canvas, Point, 6, CrossColors[Style], 2);
        }
    }

    TArray<FPreviewToolLine> Lines;
    TArray<FPreviewToolMarker> Markers;
};
