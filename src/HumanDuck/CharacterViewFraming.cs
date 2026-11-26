using System.Numerics;

namespace HumanDuck;

internal enum CharacterViewportFrame { Face, Body, Far, Hands, Feet }

internal static class CharacterViewFraming
{
    internal static bool HasBody(Scene scene) => scene.Parts.Any(part => part.Node == "body_lod0_mesh");

    internal static bool TryCreate(CharacterViewportFrame frame, Scene scene, DnaDocument? body, Size size, out Camera view,
        CameraLens lens = default, bool mirrorX = true)
    {
        view = Camera.Empty;
        if (scene.Vertices.Length == 0)
            return false;
        Vector3 minimum = scene.Minimum, maximum = scene.Maximum;
        float pitch = 0;
        if (frame is CharacterViewportFrame.Hands or CharacterViewportFrame.Feet)
        {
            bool hands = frame == CharacterViewportFrame.Hands;
            if (body is null || !TryLimbBounds(scene, body, hands, out minimum, out maximum))
                return false;
            var margin = (maximum - minimum) * .06f + new Vector3(.006f);
            minimum -= margin;
            maximum += margin;
            pitch = hands ? 0 : MathF.PI / 4;
        }
        else if (frame == CharacterViewportFrame.Face && scene.Parts.FirstOrDefault(part => part.Node == "head_lod0_mesh") is { } head)
        {
            minimum = new(float.PositiveInfinity);
            maximum = new(float.NegativeInfinity);
            foreach (uint index in scene.Indices.AsSpan(head.FirstIndex, head.IndexCount))
            {
                var position = scene.Vertices[index].Position;
                minimum = Vector3.Min(minimum, position);
                maximum = Vector3.Max(maximum, position);
            }
            if (head.IndexCount == 0)
                return false;
            var span = maximum - minimum;
            minimum.Y += span.Y * .18f;
            maximum.Y += span.Y * .035f;
        }
        view = Camera.FrameFront(minimum, maximum, size, pitch, lens, mirrorX);
        if (frame == CharacterViewportFrame.Far)
            view = view with { Distance = view.Distance * 1.38f };
        return true;
    }

    private static bool TryLimbBounds(Scene scene, DnaDocument body, bool hands, out Vector3 minimum, out Vector3 maximum)
    {
        minimum = new(float.PositiveInfinity);
        maximum = new(float.NegativeInfinity);
        var part = scene.Parts.FirstOrDefault(item => item.Node == "body_lod0_mesh");
        var rigPart = body.Metadata.Parts.FirstOrDefault(item => item.Node == "body_lod0_mesh");
        int offset = scene.Vertices.Length - body.Metadata.VertexCount;
        if (part is null || rigPart is null || part.IndexCount != rigPart.IndexCount || offset < 0)
            return false;

        string joint = hands ? "hand" : "foot";
        var skeleton = body.ReadWardrobeSkeleton();
        int left = Array.FindIndex(skeleton, item => item.Name == joint + "_l");
        int right = Array.FindIndex(skeleton, item => item.Name == joint + "_r");
        if (left < 0 || right < 0)
            return false;
        var sides = new byte[skeleton.Length];
        for (int i = 0; i < sides.Length; i++)
        {
            int parent = i;
            for (int step = 0; (uint)parent < (uint)skeleton.Length && step < skeleton.Length; step++)
            {
                if (parent == left || parent == right)
                {
                    sides[i] = parent == left ? (byte)1 : (byte)2;
                    break;
                }
                parent = skeleton[parent].Parent;
            }
        }

        // The assembled viewport appends the skinned body after the head, preserving body vertex order.
        var weights = body.ReadWardrobeWeights();
        int sidesFound = 0;
        foreach (uint index in scene.Indices.AsSpan(part.FirstIndex, part.IndexCount))
        {
            int local = (int)index - offset;
            if ((uint)local >= (uint)weights.Length)
                return false;
            ref var skin = ref weights[local];
            float leftWeight = 0, rightWeight = 0;
            for (int i = 0; i < WardrobeWeights.Count; i++)
            {
                int id = skin.Joint(i);
                if ((uint)id >= (uint)sides.Length)
                    continue;
                if (sides[id] == 1)
                    leftWeight += skin.Weight(i);
                else if (sides[id] == 2)
                    rightWeight += skin.Weight(i);
            }
            if (Math.Max(leftWeight, rightWeight) < .5f)
                continue;
            var position = scene.Vertices[index].Position;
            minimum = Vector3.Min(minimum, position);
            maximum = Vector3.Max(maximum, position);
            sidesFound |= leftWeight >= rightWeight ? 1 : 2;
        }
        return sidesFound == 3;
    }
}
