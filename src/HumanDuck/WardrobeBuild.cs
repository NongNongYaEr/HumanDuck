using System.Numerics;
using System.Runtime.CompilerServices;

namespace HumanDuck;

internal static class WardrobeBuild
{
    private sealed class Cache
    {
        internal readonly Dictionary<WardrobeSlot, (WardrobeChoice Choice, WardrobePiece Piece)> Pieces = [];
        internal readonly Dictionary<WardrobeSlot, (WardrobeChoice Choice, WardrobePiece Piece)> Prepared = [];
        internal Scene? Neutral;
        internal bool CheckedCreatorBrow;
        internal PreparedCreatorBrow? CreatorBrow;
    }

    private static readonly ConditionalWeakTable<DnaDocument, Cache> Caches = new();

    internal static WardrobePiece Piece(DnaDocument rig, WardrobeSlot slot, WardrobeChoice choice, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var cache = Caches.GetOrCreateValue(rig);
        lock (cache)
        {
            if (cache.Prepared.TryGetValue(slot, out var ready) && ready.Choice == choice)
                return ready.Piece;
            if (cache.Pieces.TryGetValue(slot, out var previous))
            {
                if (previous.Choice == choice)
                    return previous.Piece;
                var beforeBase = previous.Choice.HairBase ?? HairBaseAppearance.Empty;
                var afterBase = choice.HairBase ?? HairBaseAppearance.Empty;
                if (!slot.UsesBody() && choice.IsValid(slot) &&
                    (previous.Choice with { HairBase = choice.HairBase }) == choice &&
                    (beforeBase with { Roughness = afterBase.Roughness }) == afterBase)
                {
                    var reshaded = previous.Piece with { FiberRoughness = afterBase.Roughness };
                    cache.Pieces[slot] = (choice, reshaded);
                    return reshaded;
                }
                var paintOnly = previous.Choice with
                {
                    Color = choice.Color, Ombre = choice.Ombre, Highlights = choice.Highlights, Groom = choice.Groom,
                    HairBase = choice.HairBase
                };
                if (slot == WardrobeSlot.Hair && previous.Piece.HairColorSamples.Length > 0 && paintOnly == choice &&
                    choice.IsValid(slot))
                {
                    var recolored = WardrobeGeometry.RecolorHair(previous.Piece, choice, token);
                    cache.Pieces[slot] = (choice, recolored);
                    return recolored;
                }
            }
            choice.Local?.Validate(token);
            var neutral = cache.Neutral ??= rig.EvaluateNeutralWithoutWardrobe();
            var piece = WardrobeGeometry.Build(slot, choice, neutral, rig, token);
            cache.Pieces[slot] = (choice, piece);
            return piece;
        }
    }

    internal static void KeepPrepared(DnaDocument rig, WardrobeSlot slot, WardrobeChoice choice, WardrobePiece piece)
    {
        var cache = Caches.GetOrCreateValue(rig);
        lock (cache)
            cache.Prepared[slot] = (choice, piece);
    }

    internal static void ReleasePrepared(DnaDocument rig, WardrobeSlot slot, WardrobeChoice? choice = null)
    {
        if (!Caches.TryGetValue(rig, out var cache))
            return;
        lock (cache)
        {
            if (!cache.Prepared.TryGetValue(slot, out var ready) || choice is not null && ready.Choice != choice)
                return;
            cache.Prepared.Remove(slot);
            if (cache.Pieces.TryGetValue(slot, out var latest) && ReferenceEquals(latest.Piece, ready.Piece))
                cache.Pieces.Remove(slot);
        }
    }

    internal static WardrobePiece[] Pieces(DnaDocument head, DnaDocument body, CancellationToken token)
    {
        var appearance = head.WardrobeAppearance;
        return appearance is null ? [] : [.. Face(head, appearance, token), .. Body(body, appearance, token)];
    }

    internal static WardrobePiece[] Face(DnaDocument head, WardrobeAppearance? appearance, CancellationToken token,
        bool includeHair = true)
    {
        if (appearance is not { HasFacePieces: true })
            return [];
        var pieces = new List<WardrobePiece>(WardrobeSlots.Face.Length);
        foreach (var slot in WardrobeSlots.Face)
            if ((includeHair || slot != WardrobeSlot.Hair) && appearance[slot] is { } choice)
                pieces.Add(Piece(head, slot, choice, token));
        return pieces.ToArray();
    }

    internal static PreparedCreatorBrow? CreatorBrow(DnaDocument head, WardrobeChoice? choice, CancellationToken token)
    {
        if (choice is not { Style: "natural", Fit: .4f, Local: null } || CreatorBrowCards.Current is not { } asset ||
            CreatorBrowCards.SurfaceAnchors is not { } anchors)
            return null;
        var cache = Caches.GetOrCreateValue(head);
        lock (cache)
        {
            if (cache.CheckedCreatorBrow)
                return cache.CreatorBrow;
            var neutral = cache.Neutral ??= head.EvaluateNeutralWithoutWardrobe();
            cache.CreatorBrow = anchors.Rebind(asset, neutral, head.ReadWardrobeWeights(), token);
            cache.CheckedCreatorBrow = true;
            return cache.CreatorBrow;
        }
    }

    internal static WardrobePiece[] Body(DnaDocument body, WardrobeAppearance? appearance, CancellationToken token)
    {
        var pieces = new List<WardrobePiece>(2);
        if (appearance?.Top is { } top)
            pieces.Add(Piece(body, WardrobeSlot.Top, top, token));
        if (appearance?.Bottom is { } bottom)
            pieces.Add(Piece(body, WardrobeSlot.Bottom, bottom, token));
        return pieces.ToArray();
    }
}

internal static class WardrobeRendering
{
    internal static Scene Apply(Scene scene, bool alwaysUseHairCards = false)
    {
        if (scene.WardrobeLayers.Length == 0)
            return scene;
        var brow = alwaysUseHairCards ? scene.CreatorBrowCards : null;
        if (brow is not null && scene.NativeOutfitLayer is { } outfit &&
            outfit.Request.Mesh.Sections.Select(section => section.Texture).Distinct(ReferenceEqualityComparer.Instance).Count() >=
                NativeOutfitViewportRendering.MaximumTextureSlots)
            brow = null;
        bool UsesCards(WardrobeLayer layer) => brow is not null && layer.Piece.Slot == WardrobeSlot.Eyebrows;
        var vertices = new Vertex[scene.Vertices.Length + scene.WardrobeLayers.Sum(layer =>
            UsesCards(layer) ? brow!.Asset.Vertices.Length : layer.Piece.Vertices.Length)];
        var indices = new uint[scene.Indices.Length + scene.WardrobeLayers.Sum(layer =>
            UsesCards(layer) ? brow!.Asset.Indices.Length : layer.Piece.Indices.Length)];
        var parts = new List<MeshPart>(scene.Parts);
        scene.Vertices.CopyTo(vertices, 0);
        scene.Indices.CopyTo(indices, 0);
        int vertexStart = scene.Vertices.Length, indexStart = scene.Indices.Length;
        foreach (var layer in scene.WardrobeLayers)
        {
            var piece = layer.Piece;
            if (brow is not null && UsesCards(layer))
            {
                var asset = brow.Asset;
                Vector3 color = Vector3.Zero;
                foreach (var vertex in piece.Vertices)
                    color += vertex.Color;
                color /= piece.Vertices.Length;
                for (int i = 0; i < asset.Vertices.Length; i++)
                    vertices[vertexStart + i] = Pose(asset.Vertices[i] with { Color = color }, brow.Skin[i], layer.Palette);
                for (int i = 0; i < asset.Indices.Length; i++)
                    indices[indexStart + i] = checked((uint)vertexStart + asset.Indices[i]);
                parts.Add(new("wardrobe_eyebrow_cards", piece.Name, indexStart, asset.Indices.Length,
                    FiberRoughness: piece.FiberRoughness, CreatorBrow: new(asset.Coverage, vertexStart, asset.Uvs)));
                vertexStart += asset.Vertices.Length;
                indexStart += asset.Indices.Length;
                continue;
            }
            for (int i = 0; i < piece.Vertices.Length; i++)
                vertices[vertexStart + i] = Pose(piece.Vertices[i], piece.Weights[i], layer.Palette);
            for (int i = 0; i < piece.Indices.Length; i++)
                indices[indexStart + i] = checked((uint)vertexStart + piece.Indices[i]);
            parts.Add(new($"wardrobe_{piece.Slot.ToString().ToLowerInvariant()}", piece.Name, indexStart, piece.Indices.Length,
                FiberRoughness: piece.FiberRoughness));
            vertexStart += piece.Vertices.Length;
            indexStart += piece.Indices.Length;
        }
        return scene with { Vertices = vertices, Indices = indices, Parts = parts.ToArray(), WardrobeLayers = [] };
    }

    internal static Vertex Pose(Vertex vertex, WardrobeWeights weights, Matrix4x4[]? palette)
    {
        if (palette is null)
            return vertex;
        Vector3 position = Vector3.Zero, normal = Vector3.Zero;
        float total = 0;
        for (int j = 0; j < WardrobeWeights.Count; j++)
        {
            float amount = weights.Weight(j);
            if (amount <= 0)
                continue;
            var transform = palette[weights.Joint(j)];
            position += Vector3.Transform(vertex.Position, transform) * amount;
            normal += Vector3.TransformNormal(vertex.Normal, transform) * amount;
            total += amount;
        }
        if (total <= 0)
            return vertex;
        return vertex with { Position = position / total,
            Normal = normal.LengthSquared() > 1e-10f ? Vector3.Normalize(normal) : vertex.Normal };
    }
}
