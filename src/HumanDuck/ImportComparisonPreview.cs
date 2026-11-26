using System.Numerics;

namespace HumanDuck;

internal enum ImportComparisonOrder : uint { Depth, SourceFront, FittedFront }

internal readonly record struct ImportComparisonLayer(bool Matcap, float Opacity, Vector3 Color);

internal readonly record struct ImportComparisonStyle(ImportComparisonLayer Source, ImportComparisonLayer Fitted,
    ImportComparisonOrder Order = ImportComparisonOrder.Depth, bool Guides = true)
{
    internal static ImportComparisonStyle Default { get; } = new(
        new(false, 1, new(.3f, .4f, 1)), new(false, 1, new(1, .125f, 0)));
}

internal sealed record ImportComparisonPreview(Scene Source, ImportComparisonStyle Style);
