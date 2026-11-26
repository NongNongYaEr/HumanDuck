using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace HumanDuck;

internal sealed record DnaControl(string Name, float Minimum, float Maximum);

internal sealed record DnaMetadata(string Name, int Generation, int Version, int LodCount, int JointCount,
    int BlendShapeCount, int VertexCount, int IndexCount, DnaControl[] Controls, MeshPart[] Parts,
    string[]? AnimatedMaps = null, string?[]? RawAnimationCurves = null,
    int LiveLayoutVersion = 0, string[]? BlendShapes = null);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct GlbFitStats(uint SourceTriangles, uint YawDegrees, float Coverage,
    float BeforeRmsMm, float AfterRmsMm, float DeformationFactor);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct FitRegion(uint Samples, uint Matched, float RmsMm);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct GlbFitReview(Vector3 InputCenter, Vector3 AlignedCenter, float InputToCm,
    FitRegion Eyelids, FitRegion Nose, FitRegion Lips)
{
    internal static Vector3 Rotate(Vector3 v, uint yaw) => yaw switch
    {
        90 => new(v.Z, v.Y, -v.X),
        180 => new(-v.X, v.Y, -v.Z),
        270 => new(-v.Z, v.Y, v.X),
        _ => v
    };

    internal Scene AlignSource(Scene input, uint yaw, CancellationToken token)
    {
        var vertices = new Vertex[input.Vertices.Length];
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (int i = 0; i < vertices.Length; ++i)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            var vertex = input.Vertices[i];
            var position = (Rotate((vertex.Position - InputCenter) * InputToCm, yaw) + AlignedCenter) * 0.01f;
            vertices[i] = vertex with { Position = position, Normal = Rotate(vertex.Normal, yaw) };
            min = Vector3.Min(min, position);
            max = Vector3.Max(max, position);
        }
        return input with { Vertices = vertices, Minimum = min, Maximum = max };
    }
}

internal sealed unsafe partial class DnaDocument : IDisposable
{
    private const string Library = "HumanDuck.Dna.dll";
    private const int ErrorSize = 1024;
    private readonly object gate = new();
    private readonly uint[] indices;
    private readonly Vector2[] detailUvs;
    private readonly bool ownsSource;
    private readonly bool isBody;
    private readonly string[] protectedInputs;
    private nint handle;
    private SurfaceLayout? surfaceLayout;
    private bool optionalMicroLayoutUnavailable;

    private sealed record SurfaceLayout(Vector2[] Uvs, Vector3[] Rest, Vector3[] Landmarks, Vector3[] Normals);

    internal string Source { get; }
    internal DnaMetadata Metadata { get; }
    internal string[] AnimatedMapNames => Metadata.AnimatedMaps ?? [];
    internal MouthAppearance Appearance { get; set; } = MouthAppearance.Default;
    internal SurfaceAppearance? SurfaceAppearance { get; set; }
    internal MaterialOverrides? MaterialMaps { get; set; }
    internal UnrealMaterialInstances? MaterialInstances { get; set; }
    internal static bool IsAvailable => File.Exists(Path.Combine(AppContext.BaseDirectory, Library));

    private DnaDocument(string source, nint native, bool ownsSource, string[]? protectedInputs, bool body)
    {
        Source = source;
        this.ownsSource = ownsSource;
        isBody = body;
        this.protectedInputs = protectedInputs ?? [];
        handle = native;
        uint length = HdDnaMetadata(handle, null, 0);
        if (length is 0 or > 4 * 1024 * 1024)
            throw new InvalidDataException("DNA 预览信息大小无效。");
        var json = new byte[length];
        fixed (byte* data = json)
            HdDnaMetadata(handle, data, length);
        Metadata = JsonSerializer.Deserialize<DnaMetadata>(json) ??
            throw new InvalidDataException("DNA 预览信息无法读取。");
        indices = new uint[Metadata.IndexCount];
        byte* error = stackalloc byte[ErrorSize];
        fixed (uint* data = indices)
            if (HdDnaIndices(handle, data, (uint)indices.Length, error, ErrorSize) == 0)
                throw Failure("DNA 索引读取失败", error);
        detailUvs = Metadata.Parts.Any(part => part.Node.StartsWith("eyelashes_", StringComparison.OrdinalIgnoreCase) ||
            part.Node.StartsWith("teeth_", StringComparison.OrdinalIgnoreCase))
            ? new Vector2[Metadata.VertexCount] : [];
        if (detailUvs.Length != 0)
            fixed (Vector2* data = detailUvs)
                if (HdDnaDetailTexCoords(handle, data, (uint)detailUvs.Length, error, ErrorSize) == 0)
                    throw Failure("DNA 牙齿和睫毛坐标读取失败", error);
    }

    internal static DnaDocument Open(string path, bool ownsSource = false, string[]? protectedInputs = null)
        => OpenCore(path, ownsSource, protectedInputs, body: false);

    internal static DnaDocument OpenBody(string path, bool ownsSource = false, string[]? protectedInputs = null)
        => OpenCore(path, ownsSource, protectedInputs, body: true);

    private static DnaDocument OpenCore(string path, bool ownsSource, string[]? protectedInputs, bool body)
    {
        if (!IsAvailable)
            throw new InvalidOperationException("当前构建缺少本地 OpenRigLogic 模块。");
        string fullPath = Path.GetFullPath(path);
        byte* error = stackalloc byte[ErrorSize];
        nint native = body ? HdDnaOpenBody(fullPath, error, ErrorSize) : HdDnaOpenWithLashes(fullPath, error, ErrorSize);
        if (native == 0)
            throw Failure(body ? "打开身体 DNA 失败" : "打开 DNA 失败", error);
        try
        {
            return new(fullPath, native, ownsSource, protectedInputs, body);
        }
        catch
        {
            HdDnaClose(native);
            throw;
        }
    }

    internal float[] NeutralControls() => new float[Metadata.Controls.Length];

    internal Scene Evaluate(float[] controls) => EvaluateWardrobe(controls, WardrobeAppearance, default);

    private AnimatedFaceMapFrame? NewAnimatedMapFrame()
    {
        var names = AnimatedMapNames;
        var blendShapes = Metadata.BlendShapes ?? [];
        return names.Length == 0 && blendShapes.Length == 0 ? null : new AnimatedFaceMapFrame(names, new float[names.Length])
        {
            BlendShapeNames = blendShapes, BlendShapeValues = new float[blendShapes.Length]
        };
    }

    private void ReadAnimatedMapsLocked(AnimatedFaceMapFrame? frame, byte* error)
    {
        if (frame is null)
            return;
        fixed (float* values = frame.Values)
            if (HdDnaReadEvaluatedAnimatedMaps(handle, values, (uint)frame.Values.Length, error, ErrorSize) == 0)
                throw Failure("面部动态贴图权重计算失败", error);
        if (frame.BlendShapeValues.Length != 0)
        {
            fixed (float* weights = frame.BlendShapeValues)
                if (HdDnaReadEvaluatedBlendShapes(handle, weights, (uint)frame.BlendShapeValues.Length, error, ErrorSize) == 0)
                    throw Failure("面部混合形变权重计算失败", error);
        }
    }

    private Scene EvaluateFaceScene(float[] controls, Matrix4x4[]? palette = null, bool rawAnimation = false)
    {
        palette ??= new Matrix4x4[Metadata.JointCount];
        var animatedMaps = NewAnimatedMapFrame();
        return WithRigPose(BuildScene(EvaluateVertices(controls, palette, animatedMaps, rawAnimation), animatedMaps), palette);
    }

    private Scene WithRigPose(Scene scene, Matrix4x4[] palette, int lod = 0)
    {
        var joints = ReadWardrobeSkeleton();
        var positions = new Vector3[joints.Length];
        for (int index = 0; index < positions.Length; index++)
        {
            var neutral = joints[index].NeutralWorld;
            positions[index] = Vector3.Transform(new(neutral[12], neutral[13], neutral[14]), palette[index]);
        }
        var pose = new SceneRigPose(joints, positions, lod, Metadata.BlendShapeCount > 0) { SkinTransforms = palette };
        return isBody ? scene with { BodyRig = pose } : scene with { FaceRig = pose };
    }

    private Vertex[] EvaluateVertices(float[] controls, Matrix4x4[]? palette = null, AnimatedFaceMapFrame? animatedMaps = null,
        bool rawAnimation = false)
    {
        var vertices = new Vertex[Metadata.VertexCount];
        byte* error = stackalloc byte[ErrorSize];
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            fixed (float* values = controls)
            fixed (Vertex* data = vertices)
            fixed (Matrix4x4* skin = palette)
            {
                int result = rawAnimation
                    ? HdDnaEvaluateRawAnimation(handle, values, (uint)controls.Length, data, (uint)vertices.Length, skin,
                        (uint)(palette?.Length ?? 0), error, ErrorSize)
                    : palette is null
                    ? HdDnaEvaluate(handle, values, (uint)controls.Length, data, (uint)vertices.Length, error, ErrorSize)
                    : HdDnaEvaluateWithSkin(handle, values, (uint)controls.Length, data, (uint)vertices.Length, skin,
                        (uint)palette.Length, error, ErrorSize);
                if (result == 0)
                    throw Failure("面部变形计算失败", error);
            }
            ReadAnimatedMapsLocked(animatedMaps, error);
        }
        return vertices;
    }

    internal (Scene Face, Scene Body) EvaluateCharacter(DnaDocument body, float[] controls, BodyPose pose)
        => EvaluateCharacterWardrobe(body, controls, pose, WardrobeAppearance, default);

    internal (Scene Face, Scene Body) EvaluateCharacterWardrobe(DnaDocument body, float[] controls, BodyPose pose,
        WardrobeAppearance? wardrobe, CancellationToken token, bool rawAnimation = false, Matrix4x4[]? bodyAnimation = null,
        LiveHeadTilt headTilt = default)
    {
        if (headTilt != default && (!rawAnimation || bodyAnimation is not null))
            throw new ArgumentException("头部实时旋转需要整人原始面部曲线与手工身体姿态。", nameof(headTilt));
        var faceVertices = new Vertex[Metadata.VertexCount];
        var bodyVertices = new Vertex[body.Metadata.VertexCount];
        var facePalette = new Matrix4x4[Metadata.JointCount];
        var bodyPalette = new Matrix4x4[body.Metadata.JointCount];
        var animatedMaps = NewAnimatedMapFrame();
        byte* error = stackalloc byte[ErrorSize];
        lock (gate)
        lock (body.gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            ObjectDisposedException.ThrowIf(body.handle == 0, body);
            fixed (float* values = controls)
            fixed (Vertex* face = faceVertices, figure = bodyVertices)
            fixed (Matrix4x4* faceSkin = facePalette, bodySkin = bodyPalette)
            fixed (Matrix4x4* animation = bodyAnimation)
            {
                int result = bodyAnimation is not null
                    ? HdDnaEvaluateCharacterBodyAnimation(handle, body.handle, animation, (uint)bodyAnimation.Length,
                        rawAnimation ? 1 : 0, values, (uint)controls.Length, face, (uint)faceVertices.Length,
                        figure, (uint)bodyVertices.Length, faceSkin, (uint)facePalette.Length, bodySkin,
                        (uint)bodyPalette.Length, error, ErrorSize)
                    : headTilt != default
                    ? HdDnaEvaluateCharacterRawHeadTilt(handle, body.handle, pose, headTilt, values, (uint)controls.Length,
                        face, (uint)faceVertices.Length, figure, (uint)bodyVertices.Length,
                        faceSkin, (uint)facePalette.Length, bodySkin, (uint)bodyPalette.Length, error, ErrorSize)
                    : rawAnimation
                    ? HdDnaEvaluateCharacterRawAnimation(handle, body.handle, pose, values, (uint)controls.Length,
                        face, (uint)faceVertices.Length, figure, (uint)bodyVertices.Length,
                        faceSkin, (uint)facePalette.Length, bodySkin, (uint)bodyPalette.Length, error, ErrorSize)
                    : HdDnaEvaluateCharacterWithSkin(handle, body.handle, pose, values, (uint)controls.Length,
                        face, (uint)faceVertices.Length, figure, (uint)bodyVertices.Length,
                        faceSkin, (uint)facePalette.Length, bodySkin, (uint)bodyPalette.Length, error, ErrorSize);
                if (result == 0)
                    throw Failure("头身关节变形计算失败", error);
            }
            ReadAnimatedMapsLocked(animatedMaps, error);
        }
        var headScene = WithRigPose(BuildScene(faceVertices, animatedMaps), facePalette);
        var bodyScene = body.WithRigPose(body.BuildScene(bodyVertices), bodyPalette);
        var dressedHead = AttachFaceWardrobe(headScene, wardrobe, facePalette, token);
        return (dressedHead, body.AttachBodyWardrobe(bodyScene, wardrobe, bodyPalette, token, dressedHead.NativeOutfitRequest));
    }

    private Scene BuildScene(Vertex[] vertices, AnimatedFaceMapFrame? animatedMaps = null)
    {
        var scene = WithLiveVertexLayout(MakeScene(vertices, indices, Metadata.Parts), 0) with
        {
            DetailUvs = detailUvs, Appearance = Appearance, AnimatedFaceMaps = animatedMaps
        };
        scene = WithMaterialMaps(WithSurface(scene, SurfaceAppearance), MaterialMaps);
        if (scene.SurfaceUvs.Length != 0 || (SkinMicroDetail.Current is null && !CreatorImportGuideSet.HasVerifiedFiles) ||
            !scene.Parts.Any(part => part.Material.Equals("DNA", StringComparison.OrdinalIgnoreCase) &&
                (part.Node.StartsWith("head_lod", StringComparison.OrdinalIgnoreCase) ||
                 part.Node.StartsWith("body_lod", StringComparison.OrdinalIgnoreCase))))
            return scene;

        lock (gate)
        {
            if (optionalMicroLayoutUnavailable)
                return scene;
            try { return WithSurfaceLayout(scene); }
            catch (InvalidDataException)
            {
                optionalMicroLayoutUnavailable = true;
                return scene;
            }
        }
    }

    private static Scene MakeScene(Vertex[] vertices, uint[] indices, MeshPart[] parts)
    {
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (var vertex in vertices)
        {
            min = Vector3.Min(min, vertex.Position);
            max = Vector3.Max(max, vertex.Position);
        }
        return new Scene(vertices, indices, parts, min, max, []);
    }

    internal Scene WithSurface(Scene scene, SurfaceAppearance? surface)
    {
        if (surface is null || surface == HumanDuck.SurfaceAppearance.Default)
            return scene.Surface is null ? scene : scene with { Surface = null };
        return WithSurfaceLayout(scene with { Surface = surface });
    }

    internal Scene WithMaterialMaps(Scene scene, MaterialOverrides? maps)
    {
        if (maps is not { IsActive: true })
            return scene.MaterialMaps is null ? scene : scene with { MaterialMaps = null };
        return WithSurfaceLayout(scene with { MaterialMaps = maps });
    }

    internal Scene WithSurfaceLayout(Scene scene)
    {
        SurfaceLayout layout;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            layout = surfaceLayout ??= ReadSurfaceLayout();
        }
        return scene with { SurfaceUvs = layout.Uvs, RestPositions = layout.Rest,
            SurfaceLandmarks = layout.Landmarks };
    }

    private SurfaceLayout ReadSurfaceLayout()
    {
        var uvs = new Vector2[Metadata.VertexCount];
        byte* error = stackalloc byte[ErrorSize];
        fixed (Vector2* data = uvs)
            if (HdDnaSurfaceTexCoords(handle, data, (uint)uvs.Length, error, ErrorSize) == 0)
                throw Failure("DNA 表面 UV 读取失败", error);
        var neutral = EvaluateVertices(NeutralControls());
        var rest = new Vector3[neutral.Length];
        var normals = new Vector3[neutral.Length];
        for (int i = 0; i < rest.Length; i++)
        {
            rest[i] = neutral[i].Position;
            normals[i] = neutral[i].Normal;
        }
        return new(uvs, rest, ReadSurfaceLandmarks(error), normals);
    }

    private Vector3[] ReadSurfaceLandmarks(byte* error)
    {
        if (Metadata.Parts.Any(part => part.Node == "head_lod0_mesh"))
        {
            var points = new Vector3[8];
            fixed (Vector3* positions = points)
                if (HdDnaFusionLandmarks(handle, positions, (uint)points.Length, error, ErrorSize) != 0)
                    return points;
        }
        return [];
    }

    internal void Export(string path, CancellationToken token)
    {
        WriteDnaFile(path, token, temporary =>
        {
            byte* error = stackalloc byte[ErrorSize];
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(handle == 0, this);
                token.ThrowIfCancellationRequested();
                if (HdDnaExport(handle, temporary, error, ErrorSize) == 0)
                    throw Failure("DNA 写入失败", error);
            }
        });
    }

    internal void FitHead(string obj, string binding, string path, CancellationToken token,
        IProgress<ImportProgress>? progress = null)
    {
        if (SamePath(obj, path) || SamePath(binding, path))
            throw new IOException("请为适配结果选择新的文件名，原 OBJ 和配套绑定会保留。");
        token.ThrowIfCancellationRequested();
        progress?.Report(new(10, "读取 OBJ 原始顶点编号"));
        var head = IndexedHead.ReadObj(obj, token);
        string bindingPath = Path.GetFullPath(binding);
        WriteDnaFile(path, token, temporary =>
        {
            progress?.Report(new(35, "核对模板并补齐 LOD0 几何"));
            byte* error = stackalloc byte[ErrorSize];
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(handle == 0, this);
                token.ThrowIfCancellationRequested();
                fixed (Vector3* vertices = head.Positions)
                fixed (uint* corners = head.Corners)
                fixed (uint* ends = head.FaceEnds)
                    if (HdDnaFitHead(handle, bindingPath, vertices, (uint)head.Positions.Length, corners,
                        (uint)head.Corners.Length, ends, (uint)head.FaceEnds.Length, temporary, error, ErrorSize) == 0)
                        throw Failure("离线人头适配失败", error);
            }
            token.ThrowIfCancellationRequested();
            progress?.Report(new(85, "重读 DNA 并检查预览"));
            using var document = Open(temporary);
            document.Evaluate(document.NeutralControls());
        });
    }

    internal GlbFitStats FitGlb(string glb, string output, CancellationToken token,
        IProgress<ImportProgress>? progress = null) => FitGlb(glb, output, token, out _, out _, progress);

    internal GlbFitStats FitGlb(string glb, string output, CancellationToken token,
        out Scene source, out GlbFitReview review, IProgress<ImportProgress>? progress = null, string? residualOutput = null)
    {
        if (SamePath(glb, output))
            throw new IOException("请选择不同的输出文件，原 GLB 会保留。");
        token.ThrowIfCancellationRequested();
        progress?.Report(new(8, "读取中性人头 GLB"));
        source = GlbReader.Read(glb, token, headReference: true);
        return FitHeadSurface(source, output, token, out review, progress, residualOutput);
    }

    internal GlbFitStats FitHeadSurface(Scene scene, string output, CancellationToken token,
        out GlbFitReview review, IProgress<ImportProgress>? progress, string? residualOutput = null, DnaDocument? referenceBody = null)
    {
        var positions = new Vector3[scene.Vertices.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            positions[i] = scene.Vertices[i].Position;
        }
        GlbFitStats stats = default;
        GlbFitReview diagnostics = default;
        WriteDnaFile(output, token, temporary =>
        {
            FitProgress callback = percent =>
            {
                if (token.IsCancellationRequested)
                    return 1;
                if (percent >= 0)
                {
                    string stage = percent switch
                    {
                        < 36 => "分离主要人头表面",
                        < 52 => "构建空间索引并对齐",
                        < 73 => "拟合模板表面",
                        < 79 => "适配面部骨骼",
                        < 87 => "迁移几何和表情形变",
                        _ => "写入本地 DNA"
                    };
                    progress?.Report(new(percent, stage));
                }
                return 0;
            };
            byte* error = stackalloc byte[ErrorSize];
            lock (gate)
            lock (referenceBody?.gate ?? gate)
            {
                ObjectDisposedException.ThrowIf(handle == 0, this);
                if (referenceBody is not null)
                    ObjectDisposedException.ThrowIf(referenceBody.handle == 0, referenceBody);
                token.ThrowIfCancellationRequested();
                fixed (Vector3* vertices = positions)
                fixed (uint* indices = scene.Indices)
                {
                    int result = residualOutput is null
                        ? HdDnaFitGlbReview(handle, vertices, (uint)positions.Length, indices, (uint)scene.Indices.Length,
                            temporary, callback, out stats, out diagnostics, error, ErrorSize)
                        : HdDnaFitGlbReviewWithResidual(handle, referenceBody?.handle ?? 0, vertices, (uint)positions.Length, indices,
                            (uint)scene.Indices.Length, temporary, residualOutput, callback, out stats, out diagnostics,
                            out _, error, ErrorSize);
                    token.ThrowIfCancellationRequested();
                    if (result == 0)
                        throw Failure("GLB 离线拟合失败", error);
                }
            }
            progress?.Report(new(92, "重读拟合结果并检查绑定"));
            using var fitted = Open(temporary);
            if (fitted.Metadata.LodCount != Metadata.LodCount ||
                !fitted.Metadata.Controls.SequenceEqual(Metadata.Controls) ||
                fitted.Metadata.VertexCount != Metadata.VertexCount ||
                !fitted.indices.SequenceEqual(indices))
                throw new InvalidDataException("拟合结果的模板拓扑或控制定义发生变化。");
            fitted.Evaluate(fitted.NeutralControls());
        });
        review = diagnostics;
        return stats;
    }

    internal (DnaDocument Document, Scene Neutral, float Factor) CorrectAnchors(string output,
        AnchorConstraint[] anchors, CancellationToken token, IProgress<ImportProgress> progress)
    {
        Scene? neutral = null;
        float factor = 0;
        WriteDnaFile(output, token, temporary =>
        {
            FitProgress callback = percent =>
            {
                if (token.IsCancellationRequested)
                    return 1;
                if (percent >= 0)
                    progress.Report(new(percent, percent switch
                    {
                        < 40 => "核对配对锚点",
                        < 73 => "求解局部变形并检查网格",
                        < 79 => "更新附近的面部骨骼",
                        < 87 => "更新各级几何和表情形变",
                        _ => "写入修正候选 DNA"
                    }));
                return 0;
            };
            byte* error = stackalloc byte[ErrorSize];
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(handle == 0, this);
                token.ThrowIfCancellationRequested();
                fixed (AnchorConstraint* points = anchors)
                {
                    int result = HdDnaCorrectAnchors(handle, points, (uint)anchors.Length, temporary,
                        callback, out factor, error, ErrorSize);
                    token.ThrowIfCancellationRequested();
                    if (result == 0)
                        throw Failure("局部重拟合失败", error);
                }
            }
            progress.Report(new(92, "重读修正结果并检查绑定"));
            using var fitted = Open(temporary);
            if (fitted.Metadata.LodCount != Metadata.LodCount ||
                !fitted.Metadata.Controls.SequenceEqual(Metadata.Controls) || !fitted.indices.SequenceEqual(indices))
                throw new InvalidDataException("修正结果的拓扑或控制通道发生变化。");
            fitted.Appearance = Appearance;
            fitted.SurfaceAppearance = SurfaceAppearance;
            fitted.MaterialMaps = MaterialMaps;
            fitted.MaterialInstances = MaterialInstances;
            fitted.WardrobeAppearance = WardrobeAppearance;
            neutral = fitted.Evaluate(fitted.NeutralControls());
        });
        return (OpenEditedHead(output), neutral!, factor);
    }

    internal void FitBodySeam(string output, AnchorConstraint[] seam, CancellationToken token,
        IProgress<ImportProgress> progress)
        => TransformDna(output, token, progress, "身体领口适配失败", (temporary, callback, error) =>
        {
            fixed (AnchorConstraint* points = seam)
                return HdDnaFitBodySeam(handle, points, (uint)seam.Length, temporary, callback, error, ErrorSize);
        });

    internal void FitBodyProportions(string output, BodyFrame reference, BodyFrame target, CancellationToken token,
        IProgress<ImportProgress> progress)
        => TransformDna(output, token, progress, "身体比例拟合失败", (temporary, callback, error) =>
            HdDnaFitBodyProportions(handle, reference, target, temporary, callback, error, ErrorSize));

    internal BodyMeasurements MeasureBody(float headTop, float collarBottom, CancellationToken token)
    {
        byte* error = stackalloc byte[ErrorSize];
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            token.ThrowIfCancellationRequested();
            int result = HdDnaMeasureBodyParameters(handle, headTop, collarBottom, out var values,
                callback, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (result == 0)
                throw Failure("无法测量身体参数", error);
            return values.ToManaged();
        }
    }

    internal BodyWarpPredictor CreateBodyWarpPredictor(float headTop, float collarBottom,
        int rawVertexCount, CancellationToken token) => CreateBodyWarpPredictor(headTop, collarBottom, rawVertexCount, default, token);

    internal BodyWarpPredictor CreateRebasedBodyWarpPredictor(float headTop, float collarBottom,
        ReadOnlySpan<Vector3> rebasedRawPositions, CancellationToken token) =>
        CreateBodyWarpPredictor(headTop, collarBottom, rebasedRawPositions.Length, rebasedRawPositions, token);

    private BodyWarpPredictor CreateBodyWarpPredictor(float headTop, float collarBottom, int rawVertexCount,
        ReadOnlySpan<Vector3> rebasedRawPositions, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rawVertexCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rawVertexCount, Metadata.VertexCount);
        byte* error = stackalloc byte[ErrorSize];
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            token.ThrowIfCancellationRequested();
            NativeBodyMeasurements baseline;
            nint pointer;
            fixed (Vector3* positions = rebasedRawPositions)
                pointer = rebasedRawPositions.IsEmpty
                    ? HdDnaCreateBodyWarpPredictor(handle, headTop, collarBottom, (uint)rawVertexCount, out baseline, callback, error, ErrorSize)
                    : HdDnaCreateRebasedBodyWarpPredictor(handle, headTop, collarBottom, positions, (uint)rawVertexCount, out baseline,
                        callback, error, ErrorSize);
            if (pointer == 0)
            {
                token.ThrowIfCancellationRequested();
                throw Failure("无法准备身体变形预测", error);
            }
            var predictor = new BodyWarpPredictor(pointer, baseline.ToManaged(), rawVertexCount);
            if (token.IsCancellationRequested)
            {
                predictor.Dispose();
                token.ThrowIfCancellationRequested();
            }
            return predictor;
        }
    }

    internal sealed partial class BodyWarpPredictor : SafeHandle
    {
        private readonly object gate = new();
        private readonly int vertexCount;
        internal BodyMeasurements Baseline { get; }
        public override bool IsInvalid => handle == 0;

        internal BodyWarpPredictor(nint pointer, BodyMeasurements baseline, int vertexCount)
            : base(0, ownsHandle: true)
        {
            SetHandle(pointer);
            Baseline = baseline;
            this.vertexCount = vertexCount;
        }

        internal void Fill(BodyMeasurements target, Span<Vector3> positions, CancellationToken token,
            BodyChestWarp? chest = null, BodyThighWarp? thigh = null, BodyCalfWarp? calf = null,
            BodyForearmWarp? forearm = null, BodyBicepWarp? bicep = null, BodyWristWarp? wrist = null, BodyElbowWarp? elbow = null,
            BodyKneeWarp? knee = null, BodyHandWarp? hand = null, BodyUnderbustWarp? underbust = null, BodyBustSpanWarp? bustSpan = null,
            BodyFrontInterscyeWarp? frontInterscye = null)
        {
            if (positions.Length != vertexCount)
                throw new ArgumentException("预测缓冲区与原始身体网格的顶点数不同。", nameof(positions));
            byte* error = stackalloc byte[ErrorSize];
            FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(IsClosed || IsInvalid, this);
                token.ThrowIfCancellationRequested();
                fixed (Vector3* positionBuffer = positions)
                {
                    var native = new NativeBodyMeasurements(target);
                    int result;
                    if (wrist.HasValue || elbow.HasValue || knee.HasValue || hand.HasValue || underbust.HasValue || bustSpan.HasValue || frontInterscye.HasValue)
                    {
                        var chestState = chest.GetValueOrDefault();
                        var thighState = thigh.GetValueOrDefault();
                        var calfState = calf.GetValueOrDefault();
                        var forearmState = forearm.GetValueOrDefault();
                        var bicepState = bicep.GetValueOrDefault();
                        var wristState = wrist.GetValueOrDefault();
                        var chestFrame = chestState.Frame;
                        var thighFrame = thighState.Frame;
                        var calfFrame = calfState.Frame;
                        var forearmFrame = forearmState.Frame;
                        var bicepFrame = bicepState.Frame;
                        var wristFrame = wristState.Frame;
                        if (knee.HasValue || hand.HasValue || underbust.HasValue || bustSpan.HasValue || frontInterscye.HasValue)
                        {
                            var elbowState = elbow.GetValueOrDefault();
                            var kneeState = knee.GetValueOrDefault();
                            var elbowFrame = elbowState.Frame;
                            var kneeFrame = kneeState.Frame;
                            if (frontInterscye is { } frontWarp)
                            {
                                var handState = hand.GetValueOrDefault();
                                var underbustState = underbust.GetValueOrDefault();
                                var bustSpanState = bustSpan.GetValueOrDefault();
                                var handFrame = handState.Frame;
                                var underbustFrame = underbustState.Frame;
                                var bustSpanFrame = bustSpanState.Frame;
                                result = HdDnaReadBodyWarpCandidateWithFrontInterscye(this, native,
                                    chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                                    calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                                    bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                                    elbow.HasValue ? &elbowFrame : null, elbowState.Scale, knee.HasValue ? &kneeFrame : null, kneeState.Scale,
                                    hand.HasValue ? &handFrame : null, handState.Scale, underbust.HasValue ? &underbustFrame : null, underbustState.Scale,
                                    bustSpan.HasValue ? &bustSpanFrame : null, bustSpanState.OffsetCm, frontWarp.Frame, frontWarp.OffsetCm,
                                    positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                            }
                            else if (bustSpan is { } spanWarp)
                            {
                                var handState = hand.GetValueOrDefault();
                                var underbustState = underbust.GetValueOrDefault();
                                var handFrame = handState.Frame;
                                var underbustFrame = underbustState.Frame;
                                result = HdDnaReadBodyWarpCandidateWithBustSpan(this, native,
                                    chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                                    calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                                    bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                                    elbow.HasValue ? &elbowFrame : null, elbowState.Scale, knee.HasValue ? &kneeFrame : null, kneeState.Scale,
                                    hand.HasValue ? &handFrame : null, handState.Scale, underbust.HasValue ? &underbustFrame : null, underbustState.Scale,
                                    spanWarp.Frame, spanWarp.OffsetCm, positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                            }
                            else if (underbust is { } underbustWarp)
                            {
                                var handState = hand.GetValueOrDefault();
                                var handFrame = handState.Frame;
                                result = HdDnaReadBodyWarpCandidateWithUnderbust(this, native,
                                    chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                                    calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                                    bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                                    elbow.HasValue ? &elbowFrame : null, elbowState.Scale, knee.HasValue ? &kneeFrame : null, kneeState.Scale,
                                    hand.HasValue ? &handFrame : null, handState.Scale, underbustWarp.Frame, underbustWarp.Scale,
                                    positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                            }
                            else if (hand is { } handWarp)
                                result = HdDnaReadBodyWarpCandidateWithHand(this, native,
                                    chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                                    calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                                    bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                                    elbow.HasValue ? &elbowFrame : null, elbowState.Scale, knee.HasValue ? &kneeFrame : null, kneeState.Scale,
                                    handWarp.Frame, handWarp.Scale, positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                            else
                                result = HdDnaReadBodyWarpCandidateWithKnee(this, native,
                                    chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                                    calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                                    bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                                    elbow.HasValue ? &elbowFrame : null, elbowState.Scale, kneeFrame, kneeState.Scale,
                                    positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                        }
                        else if (elbow is { } elbowWarp)
                            result = HdDnaReadBodyWarpCandidateWithElbow(this, native,
                                chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                                calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                                bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                                elbowWarp.Frame, elbowWarp.Scale, positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                        else
                            result = HdDnaReadBodyWarpCandidateWithWrist(this, native,
                                chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                                calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                                bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wristFrame, wristState.Scale,
                                positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                    }
                    else if (bicep is { } bicepWarp)
                    {
                        var chestState = chest.GetValueOrDefault();
                        var thighState = thigh.GetValueOrDefault();
                        var calfState = calf.GetValueOrDefault();
                        var forearmState = forearm.GetValueOrDefault();
                        var chestFrame = chestState.Frame;
                        var thighFrame = thighState.Frame;
                        var calfFrame = calfState.Frame;
                        var forearmFrame = forearmState.Frame;
                        result = HdDnaReadBodyWarpCandidateWithBicep(this, native,
                            chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                            calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                            bicepWarp.Frame, bicepWarp.Scale, positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                    }
                    else if (forearm is { } forearmWarp)
                    {
                        var chestState = chest.GetValueOrDefault();
                        var thighState = thigh.GetValueOrDefault();
                        var calfState = calf.GetValueOrDefault();
                        var chestFrame = chestState.Frame;
                        var thighFrame = thighState.Frame;
                        var calfFrame = calfState.Frame;
                        result = HdDnaReadBodyWarpCandidateWithForearm(this, native,
                            chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                            calf.HasValue ? &calfFrame : null, calfState.Scale, forearmWarp.Frame, forearmWarp.Scale,
                            positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                    }
                    else if (calf is { } calfWarp)
                    {
                        var chestState = chest.GetValueOrDefault();
                        var thighState = thigh.GetValueOrDefault();
                        var chestFrame = chestState.Frame;
                        var thighFrame = thighState.Frame;
                        result = HdDnaReadBodyWarpCandidateWithCalf(this, native,
                            chest.HasValue ? &chestFrame : null, chestState.Scale,
                            thigh.HasValue ? &thighFrame : null, thighState.Scale, calfWarp.Frame, calfWarp.Scale,
                            positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                    }
                    else if (thigh is { } thighWarp)
                    {
                        var chestWarp = chest.GetValueOrDefault();
                        var chestFrame = chestWarp.Frame;
                        result = HdDnaReadBodyWarpCandidateWithSurfaceEdits(this, native,
                            chest.HasValue ? &chestFrame : null, chestWarp.Scale, thighWarp.Frame, thighWarp.Scale,
                            positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                    }
                    else if (chest is { } warp)
                        result = HdDnaReadBodyWarpCandidateWithChest(this, native, warp.Frame, warp.Scale,
                            positionBuffer, (uint)positions.Length, callback, error, ErrorSize);
                    else
                        result = HdDnaReadBodyWarpCandidate(this, native, positionBuffer, (uint)positions.Length,
                            callback, error, ErrorSize);
                    token.ThrowIfCancellationRequested();
                    if (result < 0)
                        throw new ExactBodyCandidateRejectedException(Failure("身体目标超出可变形范围", error).Message);
                    if (result == 0)
                        throw Failure("无法预测身体目标", error);
                }
            }
        }

        protected override bool ReleaseHandle()
        {
            HdDnaCloseBodyWarpPredictor(handle);
            return true;
        }
    }

    internal DnaDocument EditBody(string output, float headTop, float collarBottom, BodyMeasurements target,
        CancellationToken token, IProgress<ImportProgress> progress, BodyChestWarp? chest = null,
        BodyThighWarp? thigh = null, BodyCalfWarp? calf = null, BodyForearmWarp? forearm = null, BodyBicepWarp? bicep = null,
        BodyWristWarp? wrist = null, BodyElbowWarp? elbow = null, BodyKneeWarp? knee = null, BodyHandWarp? hand = null,
        BodyUnderbustWarp? underbust = null, BodyBustSpanWarp? bustSpan = null, BodyFrontInterscyeWarp? frontInterscye = null)
    {
        var native = new NativeBodyMeasurements(target);
        TransformDna(output, token, progress, "身体参数写入失败", (temporary, callback, error) =>
        {
            if (wrist.HasValue || elbow.HasValue || knee.HasValue || hand.HasValue || underbust.HasValue || bustSpan.HasValue || frontInterscye.HasValue)
            {
                var chestState = chest.GetValueOrDefault();
                var thighState = thigh.GetValueOrDefault();
                var calfState = calf.GetValueOrDefault();
                var forearmState = forearm.GetValueOrDefault();
                var bicepState = bicep.GetValueOrDefault();
                var wristState = wrist.GetValueOrDefault();
                var chestFrame = chestState.Frame;
                var thighFrame = thighState.Frame;
                var calfFrame = calfState.Frame;
                var forearmFrame = forearmState.Frame;
                var bicepFrame = bicepState.Frame;
                var wristFrame = wristState.Frame;
                if (knee.HasValue || hand.HasValue || underbust.HasValue || bustSpan.HasValue || frontInterscye.HasValue)
                {
                    var elbowState = elbow.GetValueOrDefault();
                    var kneeState = knee.GetValueOrDefault();
                    var elbowFrame = elbowState.Frame;
                    var kneeFrame = kneeState.Frame;
                    if (frontInterscye is { } frontWarp)
                    {
                        var handState = hand.GetValueOrDefault();
                        var underbustState = underbust.GetValueOrDefault();
                        var bustSpanState = bustSpan.GetValueOrDefault();
                        var handFrame = handState.Frame;
                        var underbustFrame = underbustState.Frame;
                        var bustSpanFrame = bustSpanState.Frame;
                        return HdDnaEditBodyParametersWithFrontInterscye(handle, headTop, collarBottom, native,
                            chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                            calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                            bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                            elbow.HasValue ? &elbowFrame : null, elbowState.Scale, knee.HasValue ? &kneeFrame : null, kneeState.Scale,
                            hand.HasValue ? &handFrame : null, handState.Scale, underbust.HasValue ? &underbustFrame : null, underbustState.Scale,
                            bustSpan.HasValue ? &bustSpanFrame : null, bustSpanState.OffsetCm, frontWarp.Frame, frontWarp.OffsetCm,
                            temporary, callback, error, ErrorSize);
                    }
                    if (bustSpan is { } spanWarp)
                    {
                        var handState = hand.GetValueOrDefault();
                        var underbustState = underbust.GetValueOrDefault();
                        var handFrame = handState.Frame;
                        var underbustFrame = underbustState.Frame;
                        return HdDnaEditBodyParametersWithBustSpan(handle, headTop, collarBottom, native,
                            chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                            calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                            bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                            elbow.HasValue ? &elbowFrame : null, elbowState.Scale, knee.HasValue ? &kneeFrame : null, kneeState.Scale,
                            hand.HasValue ? &handFrame : null, handState.Scale, underbust.HasValue ? &underbustFrame : null, underbustState.Scale,
                            spanWarp.Frame, spanWarp.OffsetCm, temporary, callback, error, ErrorSize);
                    }
                    if (underbust is { } underbustWarp)
                    {
                        var handState = hand.GetValueOrDefault();
                        var handFrame = handState.Frame;
                        return HdDnaEditBodyParametersWithUnderbust(handle, headTop, collarBottom, native,
                            chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                            calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                            bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                            elbow.HasValue ? &elbowFrame : null, elbowState.Scale, knee.HasValue ? &kneeFrame : null, kneeState.Scale,
                            hand.HasValue ? &handFrame : null, handState.Scale, underbustWarp.Frame, underbustWarp.Scale,
                            temporary, callback, error, ErrorSize);
                    }
                    if (hand is { } handWarp)
                        return HdDnaEditBodyParametersWithHand(handle, headTop, collarBottom, native,
                            chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                            calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                            bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                            elbow.HasValue ? &elbowFrame : null, elbowState.Scale, knee.HasValue ? &kneeFrame : null, kneeState.Scale,
                            handWarp.Frame, handWarp.Scale, temporary, callback, error, ErrorSize);
                    return HdDnaEditBodyParametersWithKnee(handle, headTop, collarBottom, native,
                        chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                        calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                        bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                        elbow.HasValue ? &elbowFrame : null, elbowState.Scale, kneeFrame, kneeState.Scale,
                        temporary, callback, error, ErrorSize);
                }
                if (elbow is { } elbowWarp)
                    return HdDnaEditBodyParametersWithElbow(handle, headTop, collarBottom, native,
                        chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                        calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                        bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wrist.HasValue ? &wristFrame : null, wristState.Scale,
                        elbowWarp.Frame, elbowWarp.Scale, temporary, callback, error, ErrorSize);
                return HdDnaEditBodyParametersWithWrist(handle, headTop, collarBottom, native,
                    chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                    calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                    bicep.HasValue ? &bicepFrame : null, bicepState.Scale, wristFrame, wristState.Scale,
                    temporary, callback, error, ErrorSize);
            }
            if (bicep is { } bicepWarp)
            {
                var chestState = chest.GetValueOrDefault();
                var thighState = thigh.GetValueOrDefault();
                var calfState = calf.GetValueOrDefault();
                var forearmState = forearm.GetValueOrDefault();
                var chestFrame = chestState.Frame;
                var thighFrame = thighState.Frame;
                var calfFrame = calfState.Frame;
                var forearmFrame = forearmState.Frame;
                return HdDnaEditBodyParametersWithBicep(handle, headTop, collarBottom, native,
                    chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                    calf.HasValue ? &calfFrame : null, calfState.Scale, forearm.HasValue ? &forearmFrame : null, forearmState.Scale,
                    bicepWarp.Frame, bicepWarp.Scale, temporary, callback, error, ErrorSize);
            }
            if (forearm is { } forearmWarp)
            {
                var chestState = chest.GetValueOrDefault();
                var thighState = thigh.GetValueOrDefault();
                var calfState = calf.GetValueOrDefault();
                var chestFrame = chestState.Frame;
                var thighFrame = thighState.Frame;
                var calfFrame = calfState.Frame;
                return HdDnaEditBodyParametersWithForearm(handle, headTop, collarBottom, native,
                    chest.HasValue ? &chestFrame : null, chestState.Scale, thigh.HasValue ? &thighFrame : null, thighState.Scale,
                    calf.HasValue ? &calfFrame : null, calfState.Scale, forearmWarp.Frame, forearmWarp.Scale,
                    temporary, callback, error, ErrorSize);
            }
            if (calf is { } calfWarp)
            {
                var chestState = chest.GetValueOrDefault();
                var thighState = thigh.GetValueOrDefault();
                var chestFrame = chestState.Frame;
                var thighFrame = thighState.Frame;
                return HdDnaEditBodyParametersWithCalf(handle, headTop, collarBottom, native,
                    chest.HasValue ? &chestFrame : null, chestState.Scale,
                    thigh.HasValue ? &thighFrame : null, thighState.Scale, calfWarp.Frame, calfWarp.Scale,
                    temporary, callback, error, ErrorSize);
            }
            if (thigh is { } thighWarp)
            {
                var chestWarp = chest.GetValueOrDefault();
                var chestFrame = chestWarp.Frame;
                return HdDnaEditBodyParametersWithSurfaceEdits(handle, headTop, collarBottom, native,
                    chest.HasValue ? &chestFrame : null, chestWarp.Scale, thighWarp.Frame, thighWarp.Scale,
                    temporary, callback, error, ErrorSize);
            }
            return chest is { } warp
                ? HdDnaEditBodyParametersWithChest(handle, headTop, collarBottom, native, warp.Frame, warp.Scale,
                    temporary, callback, error, ErrorSize)
                : HdDnaEditBodyParameters(handle, headTop, collarBottom, native, temporary, callback, error, ErrorSize);
        });
        return OpenBody(output, ownsSource: true, protectedInputs: [Source, .. protectedInputs]);
    }

    internal DnaDocument CopyBody(string output, CancellationToken token)
    {
        Export(output, token);
        return OpenBody(output, ownsSource: true, protectedInputs: [Source, .. protectedInputs]);
    }

    internal DnaDocument CopyHead(string output, CancellationToken token)
    {
        Export(output, token);
        return OpenEditedHead(output);
    }

    internal DnaDocument RaiseHead(string output, float offset, CancellationToken token, IProgress<ImportProgress>? progress)
    {
        PlaceHead(output, 1, new(0, offset, 0), token, progress);
        return OpenEditedHead(output);
    }

    internal void PlaceHead(string output, float scale, Vector3 offset, CancellationToken token,
        IProgress<ImportProgress>? progress)
        => TransformDna(output, token, progress, "头部位置适配失败", (temporary, callback, error) =>
            HdDnaPlaceHead(handle, scale, offset, temporary, callback, error, ErrorSize));

    internal HeadProportionFrame ReadHeadProportionFrame(CancellationToken token)
    {
        byte* error = stackalloc byte[ErrorSize];
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            token.ThrowIfCancellationRequested();
            int result = HdDnaReadHeadProportionFrame(handle, out var frame, callback, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (result == 0)
                throw Failure("无法准备整体头部比例", error);
            return frame;
        }
    }

    internal DnaDocument EditHead(string output, HeadEditOperation[] operations, float lockBelow, CancellationToken token,
        IProgress<ImportProgress>? progress, float proportion = 1, HeadProportionFrame? proportionFrame = null,
        DnaDocument? body = null)
    {
        if (proportion != 1 && body?.IsInputPath(output) == true)
            throw new IOException("请选择新的头部 DNA 文件名，原身体 DNA 会保留。");
        var frame = proportion == 1 ? default : proportionFrame ??
            throw new InvalidDataException("缺少整体比例的头颈保护范围。");
        TransformDna(output, token, progress, "头部塑形写入失败", (temporary, callback, error) =>
        {
            fixed (HeadEditOperation* edits = operations)
            {
                if (proportion == 1)
                    return HdDnaEditHead(handle, edits, (uint)operations.Length, lockBelow, temporary, callback, error, ErrorSize);
                if (body is null)
                    return HdDnaEditHeadProportions(handle, 0, edits, (uint)operations.Length, lockBelow, proportion,
                        frame, temporary, callback, error, ErrorSize);
                lock (body.gate)
                {
                    ObjectDisposedException.ThrowIf(body.handle == 0, body);
                    return HdDnaEditHeadProportions(handle, body.handle, edits, (uint)operations.Length, lockBelow,
                        proportion, frame, temporary, callback, error, ErrorSize);
                }
            }
        });
        return OpenEditedHead(output);
    }

    internal DnaDocument EditTeeth(string output, TeethParameters target, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        TransformDna(output, token, progress, "牙齿几何写入失败", (temporary, callback, error) =>
            HdDnaEditTeeth(handle, target, temporary, callback, error, ErrorSize));
        return OpenEditedHead(output);
    }

    internal DnaDocument OpenEditedHead(string output, string[]? additionalInputs = null)
    {
        var document = Open(output, ownsSource: true, protectedInputs: [Source, .. protectedInputs, .. (additionalInputs ?? [])]);
        document.CopyAppearanceFrom(this);
        return document;
    }

    internal void CopyAppearanceFrom(DnaDocument source)
    {
        Appearance = source.Appearance;
        SurfaceAppearance = source.SurfaceAppearance;
        MaterialMaps = source.MaterialMaps;
        MaterialInstances = source.MaterialInstances;
        WardrobeAppearance = source.WardrobeAppearance;
    }

    internal void ValidateFusionWith(DnaDocument other, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte* error = stackalloc byte[ErrorSize];
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        lock (gate)
        lock (other.gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            ObjectDisposedException.ThrowIf(other.handle == 0, other);
            int result = HdDnaValidateFusion(handle, other.handle, callback, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (result == 0)
                throw Failure("所选人物的绑定不兼容，请选择使用相同 MetaHuman 模板拟合的人物", error);
        }
    }

    internal Vector3[] FusionLandmarks()
    {
        var points = new Vector3[8];
        byte* error = stackalloc byte[ErrorSize];
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            fixed (Vector3* positions = points)
                if (HdDnaFusionLandmarks(handle, positions, (uint)points.Length, error, ErrorSize) == 0)
                    throw Failure("无法读取头部融合点", error);
        }
        return points;
    }

    internal int[]? FusionSurfaceVertices(uint[] positionIds)
    {
        var indices = new int[positionIds.Length];
        byte* error = stackalloc byte[ErrorSize];
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            fixed (uint* ids = positionIds)
            fixed (int* mapped = indices)
            {
                int result = HdDnaFusionSurfaceVertices(handle, ids, (uint)indices.Length, mapped, error, ErrorSize);
                if (result == 0)
                    throw Failure("无法读取融合点的网格位置", error);
                return result == 1 ? indices : null;
            }
        }
    }

    internal void FuseWith(DnaDocument other, FusionShape shape, string output, CancellationToken token,
        IProgress<ImportProgress> progress, FusionInfluence[]? regions = null, DnaDocument? third = null,
        FusionThird thirdShape = default, float? thirdCollarWeight = null)
    {
        if (SamePath(other.Source, output) || (third is not null && SamePath(third.Source, output)))
            throw new IOException("融合 DNA 需要写入新的文件。");
        TransformDna(output, token, progress, "融合 DNA 写入失败", (temporary, callback, error) =>
        {
            return WithFusionDonors(other, third, Fuse);

            int Fuse(nint secondHandle, nint thirdHandle)
            {
                if (regions is not { Length: > 0 } && third is null && thirdCollarWeight is null)
                    return HdDnaFuse(handle, secondHandle, shape, temporary, callback, error, ErrorSize);
                fixed (FusionInfluence* weights = regions)
                {
                    uint count = (uint)(regions?.Length ?? 0);
                    if (thirdCollarWeight is { } collarWeight)
                        return HdDnaFuseCharacterRegions(handle, secondHandle, shape, weights, count,
                            thirdHandle, thirdShape, collarWeight, temporary, callback, error, ErrorSize);
                    return HdDnaFuseRegions(handle, secondHandle, shape, weights, count, thirdHandle, thirdShape,
                        temporary, callback, error, ErrorSize);
                }
            }
        });
    }

    internal void FuseTracks(DnaDocument other, DnaDocument? third, FusionComponentTracks tracks, string output,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        if (SamePath(other.Source, output) || (third is not null && SamePath(third.Source, output)))
            throw new IOException("融合 DNA 需要写入新的文件。");
        TransformDna(output, token, progress, "融合 DNA 写入失败", (temporary, callback, error) =>
            WithFusionDonors(other, third, (secondHandle, thirdHandle) =>
            {
                fixed (FusionInfluence* shape = tracks.ShapeRegions, skeleton = tracks.SkeletonRegions)
                    return HdDnaFuseComponentTracks(handle, secondHandle, thirdHandle, tracks.Shape, shape,
                        (uint)tracks.ShapeRegions.Length, tracks.Skeleton, skeleton, (uint)tracks.SkeletonRegions.Length,
                        tracks.CollarTransfer, temporary, callback, error, ErrorSize);
            }));
    }

    internal Vertex[] PreviewFusionTracks(DnaDocument other, DnaDocument? third, FusionComponentTracks tracks,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var vertices = new Vertex[Metadata.VertexCount];
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            WithFusionDonors(other, third, Preview);
        }
        return vertices;

        int Preview(nint secondHandle, nint thirdHandle)
        {
            byte* error = stackalloc byte[ErrorSize];
            fixed (FusionInfluence* shape = tracks.ShapeRegions, skeleton = tracks.SkeletonRegions)
            fixed (Vertex* output = vertices)
            {
                int result = HdDnaPreviewComponentTracks(handle, secondHandle, thirdHandle, tracks.Shape, shape,
                    (uint)tracks.ShapeRegions.Length, tracks.Skeleton, skeleton, (uint)tracks.SkeletonRegions.Length,
                    tracks.CollarTransfer, output, (uint)vertices.Length, callback, error, ErrorSize);
                token.ThrowIfCancellationRequested();
                if (result == 0)
                    throw Failure("独立形状与骨骼融合预览失败", error);
                return result;
            }
        }
    }

    private static int WithFusionDonors(DnaDocument other, DnaDocument? third, Func<nint, nint, int> evaluate)
    {
        lock (other.gate)
        {
            ObjectDisposedException.ThrowIf(other.handle == 0, other);
            if (third is null)
                return evaluate(other.handle, 0);
            lock (third.gate)
            {
                ObjectDisposedException.ThrowIf(third.handle == 0, third);
                return evaluate(other.handle, third.handle);
            }
        }
    }

    private delegate int DnaTransform(string temporary, FitProgress callback, byte* error);

    private void TransformDna(string output, CancellationToken token, IProgress<ImportProgress>? progress,
        string failure, DnaTransform transform, Func<bool>? hasOutput = null)
    {
        WriteDnaFile(output, token, temporary =>
        {
            FitProgress callback = percent =>
            {
                if (token.IsCancellationRequested)
                    return 1;
                if (percent >= 0)
                    progress?.Report(new(percent, percent < 73 ? "检查局部网格" : "更新 DNA 几何和绑定"));
                return 0;
            };
            byte* error = stackalloc byte[ErrorSize];
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(handle == 0, this);
                int result = transform(temporary, callback, error);
                token.ThrowIfCancellationRequested();
                if (result == 0)
                    throw Failure(failure, error);
            }
        }, hasOutput);
    }

    private static bool SamePath(string first, string second) =>
        string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

    internal bool IsInputPath(string path) =>
        SamePath(Source, path) || protectedInputs.Any(input => SamePath(input, path)) ||
        IdentitySculptBaseline?.IsInputPath(path) == true;

    private void WriteDnaFile(string path, CancellationToken token, Action<string> write, Func<bool>? hasOutput = null)
    {
        string target = Path.GetFullPath(path);
        if (IsInputPath(target))
            throw new IOException("请选择新的 DNA 文件名，原模板和输入模型会保留。");
        string directory = Path.GetDirectoryName(target)!;
        string temporary = Path.Combine(directory, $".humanduck-{Guid.NewGuid():N}.tmp");
        try
        {
            token.ThrowIfCancellationRequested();
            write(temporary);
            token.ThrowIfCancellationRequested();
            if (hasOutput?.Invoke() != false)
                File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            DeleteScratch(temporary);
        }
    }

    private static InvalidDataException Failure(string title, byte* error)
    {
        var bytes = new ReadOnlySpan<byte>(error, ErrorSize);
        int length = bytes.IndexOf((byte)0);
        return new($"{title}。{Encoding.UTF8.GetString(length >= 0 ? bytes[..length] : bytes)}");
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (handle == 0)
                return;
            HdDnaClose(handle);
            handle = 0;
            identitySculptReference?.Release();
            identitySculptReference = null;
            previewLods.Clear();
            previewLandmarks = null;
            if (ownsSource)
                DeleteScratch(Source);
        }
    }

    internal static void DeleteScratch(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint HdDnaOpenWithLashes([MarshalAs(UnmanagedType.LPWStr)] string path, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint HdDnaOpenBody([MarshalAs(UnmanagedType.LPWStr)] string path, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void HdDnaClose(nint document);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint HdDnaMetadata(nint document, byte* data, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaIndices(nint document, uint* data, uint count, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaDetailTexCoords(nint document, Vector2* data, uint count, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaSurfaceTexCoords(nint document, Vector2* data, uint count, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEvaluate(nint document, float* values, uint count, Vertex* data,
        uint vertexCount, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadEvaluatedAnimatedMaps(nint document, float* values, uint count, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaExport(nint document, [MarshalAs(UnmanagedType.LPWStr)] string path,
        byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaValidateFusion(nint first, nint second, FitProgress progress,
        byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFuse(nint first, nint second, in FusionShape shape,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFusionLandmarks(nint document, Vector3* points, uint count, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFusionSurfaceVertices(nint document, uint* positionIds, uint count,
        int* vertices, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFuseRegions(nint first, nint second, in FusionShape shape,
        FusionInfluence* regions, uint count, nint third, in FusionThird thirdShape,
        [MarshalAs(UnmanagedType.LPWStr)] string path,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFuseCharacterRegions(nint first, nint second, in FusionShape shape,
        FusionInfluence* regions, uint count, nint third, in FusionThird thirdShape, float thirdCollarWeight,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFuseComponentTracks(nint first, nint second, nint third,
        in FusionTrack shape, FusionInfluence* shapeRegions, uint shapeCount,
        in FusionTrack skeleton, FusionInfluence* skeletonRegions, uint skeletonCount, in Vector3 collarTransfer,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaPreviewComponentTracks(nint first, nint second, nint third,
        in FusionTrack shape, FusionInfluence* shapeRegions, uint shapeCount,
        in FusionTrack skeleton, FusionInfluence* skeletonRegions, uint skeletonCount, in Vector3 collarTransfer,
        Vertex* output, uint vertexCount, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFitBodySeam(nint document, AnchorConstraint* seam, uint count,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFitBodyProportions(nint document, in BodyFrame reference, in BodyFrame target,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaMeasureBodyParameters(nint document, float headTop, float collarBottom,
        out NativeBodyMeasurements values, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint HdDnaCreateBodyWarpPredictor(nint document, float headTop, float collarBottom,
        uint count, out NativeBodyMeasurements baseline, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint HdDnaCreateRebasedBodyWarpPredictor(nint document, float headTop, float collarBottom,
        Vector3* positions, uint count, out NativeBodyMeasurements baseline, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidate(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithChest(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        in BodyChestFrame chest, float scale, Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithSurfaceEdits(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, in BodyThighFrame thigh, float thighScale,
        Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithCalf(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale, in BodyCalfFrame calf, float calfScale,
        Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithForearm(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale, BodyCalfFrame* calf, float calfScale,
        in BodyArmFrame forearm, float forearmScale, Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithBicep(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale, BodyCalfFrame* calf, float calfScale,
        BodyArmFrame* forearm, float forearmScale, in BodyArmFrame bicep, float bicepScale,
        Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithWrist(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale, BodyCalfFrame* calf, float calfScale,
        BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale, in BodyArmFrame wrist, float wristScale,
        Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithElbow(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale, BodyCalfFrame* calf, float calfScale,
        BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale, BodyArmFrame* wrist, float wristScale,
        in BodyElbowFrame elbow, float elbowScale, Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithKnee(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale, BodyCalfFrame* calf, float calfScale,
        BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale, BodyArmFrame* wrist, float wristScale,
        BodyElbowFrame* elbow, float elbowScale, in BodyKneeFrame knee, float kneeScale, Vector3* positions, uint count,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithHand(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale, BodyCalfFrame* calf, float calfScale,
        BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale, BodyArmFrame* wrist, float wristScale,
        BodyElbowFrame* elbow, float elbowScale, BodyKneeFrame* knee, float kneeScale, in BodyHandFrame hand, float handScale,
        Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithUnderbust(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale, BodyCalfFrame* calf, float calfScale,
        BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale, BodyArmFrame* wrist, float wristScale,
        BodyElbowFrame* elbow, float elbowScale, BodyKneeFrame* knee, float kneeScale, BodyHandFrame* hand, float handScale,
        in BodyUnderbustFrame underbust, float underbustScale, Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithBustSpan(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale, BodyCalfFrame* calf, float calfScale,
        BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale, BodyArmFrame* wrist, float wristScale,
        BodyElbowFrame* elbow, float elbowScale, BodyKneeFrame* knee, float kneeScale, BodyHandFrame* hand, float handScale,
        BodyUnderbustFrame* underbust, float underbustScale, in BodyBustSpanFrame bustSpan, float bustSpanOffset,
        Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadBodyWarpCandidateWithFrontInterscye(BodyWarpPredictor predictor, in NativeBodyMeasurements target,
        BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale, BodyCalfFrame* calf, float calfScale,
        BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale, BodyArmFrame* wrist, float wristScale,
        BodyElbowFrame* elbow, float elbowScale, BodyKneeFrame* knee, float kneeScale, BodyHandFrame* hand, float handScale,
        BodyUnderbustFrame* underbust, float underbustScale, BodyBustSpanFrame* bustSpan, float bustSpanOffset,
        in BodyFrontInterscyeFrame frontInterscye, float frontInterscyeOffset,
        Vector3* positions, uint count, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void HdDnaCloseBodyWarpPredictor(nint predictor);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParameters(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, [MarshalAs(UnmanagedType.LPWStr)] string path,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithChest(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, in BodyChestFrame chest, float scale, [MarshalAs(UnmanagedType.LPWStr)] string path,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithSurfaceEdits(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, in BodyThighFrame thigh, float thighScale,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithCalf(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        in BodyCalfFrame calf, float calfScale, [MarshalAs(UnmanagedType.LPWStr)] string path,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithForearm(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        BodyCalfFrame* calf, float calfScale, in BodyArmFrame forearm, float forearmScale,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithBicep(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        BodyCalfFrame* calf, float calfScale, BodyArmFrame* forearm, float forearmScale, in BodyArmFrame bicep, float bicepScale,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithWrist(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        BodyCalfFrame* calf, float calfScale, BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale,
        in BodyArmFrame wrist, float wristScale, [MarshalAs(UnmanagedType.LPWStr)] string path,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithElbow(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        BodyCalfFrame* calf, float calfScale, BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale,
        BodyArmFrame* wrist, float wristScale, in BodyElbowFrame elbow, float elbowScale, [MarshalAs(UnmanagedType.LPWStr)] string path,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithKnee(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        BodyCalfFrame* calf, float calfScale, BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale,
        BodyArmFrame* wrist, float wristScale, BodyElbowFrame* elbow, float elbowScale, in BodyKneeFrame knee, float kneeScale,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithHand(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        BodyCalfFrame* calf, float calfScale, BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale,
        BodyArmFrame* wrist, float wristScale, BodyElbowFrame* elbow, float elbowScale, BodyKneeFrame* knee, float kneeScale,
        in BodyHandFrame hand, float handScale, [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithUnderbust(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        BodyCalfFrame* calf, float calfScale, BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale,
        BodyArmFrame* wrist, float wristScale, BodyElbowFrame* elbow, float elbowScale, BodyKneeFrame* knee, float kneeScale,
        BodyHandFrame* hand, float handScale, in BodyUnderbustFrame underbust, float underbustScale,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithBustSpan(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        BodyCalfFrame* calf, float calfScale, BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale,
        BodyArmFrame* wrist, float wristScale, BodyElbowFrame* elbow, float elbowScale, BodyKneeFrame* knee, float kneeScale,
        BodyHandFrame* hand, float handScale, BodyUnderbustFrame* underbust, float underbustScale,
        in BodyBustSpanFrame bustSpan, float bustSpanOffset, [MarshalAs(UnmanagedType.LPWStr)] string path,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditBodyParametersWithFrontInterscye(nint document, float headTop, float collarBottom,
        in NativeBodyMeasurements target, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        BodyCalfFrame* calf, float calfScale, BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale,
        BodyArmFrame* wrist, float wristScale, BodyElbowFrame* elbow, float elbowScale, BodyKneeFrame* knee, float kneeScale,
        BodyHandFrame* hand, float handScale, BodyUnderbustFrame* underbust, float underbustScale,
        BodyBustSpanFrame* bustSpan, float bustSpanOffset, in BodyFrontInterscyeFrame frontInterscye, float frontInterscyeOffset,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaPlaceHead(nint document, float scale, in Vector3 offset,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditHead(nint document, HeadEditOperation* edits, uint count, float lockBelow,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaReadHeadProportionFrame(nint document, out HeadProportionFrame frame,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditHeadProportions(nint document, nint body, HeadEditOperation* edits, uint count,
        float lockBelow, float scale, in HeadProportionFrame frame, [MarshalAs(UnmanagedType.LPWStr)] string path,
        FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaEditTeeth(nint document, in TeethParameters target,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFitHead(nint document, [MarshalAs(UnmanagedType.LPWStr)] string binding,
        Vector3* positions, uint vertexCount, uint* corners, uint cornerCount, uint* faceEnds, uint faceCount,
        [MarshalAs(UnmanagedType.LPWStr)] string path, byte* error, uint capacity);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FitProgress(int percent);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFitGlbReview(nint document, Vector3* vertices, uint vertexCount,
        uint* indices, uint indexCount, [MarshalAs(UnmanagedType.LPWStr)] string path,
        FitProgress progress, out GlbFitStats stats, out GlbFitReview review, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaFitGlbReviewWithResidual(nint document, nint referenceBody, Vector3* vertices,
        uint vertexCount, uint* indices, uint indexCount, [MarshalAs(UnmanagedType.LPWStr)] string path,
        [MarshalAs(UnmanagedType.LPWStr)] string residualPath, FitProgress progress, out GlbFitStats stats,
        out GlbFitReview review, out int written, byte* error, uint capacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaCorrectAnchors(nint document, AnchorConstraint* anchors, uint count,
        [MarshalAs(UnmanagedType.LPWStr)] string path, FitProgress progress, out float factor, byte* error, uint capacity);
}
