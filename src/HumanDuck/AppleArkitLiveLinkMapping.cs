using System.Text.Json;

namespace HumanDuck;

internal sealed class AppleArkitLiveLinkMapping
{
    private const int MaximumMapBytes = 2 * 1024 * 1024, MaximumCurves = 4096;
    private const float UnrealPoseWeightThreshold = .00001f;
    private const string StockPose = "/MetaHumanCharacter/Face/ARKit/PA_MetaHuman_ARKit_Mapping.PA_MetaHuman_ARKit_Mapping";
    private const string StockBlueprint = "/MetaHumanCharacter/Animation/ABP_MH_LiveLink.ABP_MH_LiveLink";
    private const string VerifiedMouthCloseBlueprint = "1001600D3669E81057A6ADABD332251139CA64C5A390019FC336AF219D665C0B";
    private const int JawOpen = 17, MouthClose = 18;
    private static readonly string[] LipsTogether = ["CTRL_expressions_mouthLipsTogetherDL", "CTRL_expressions_mouthLipsTogetherDR",
        "CTRL_expressions_mouthLipsTogetherUL", "CTRL_expressions_mouthLipsTogetherUR"];
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, MaxDepth = 16 };

    private sealed record Shape(string Input, bool Mapped, JsonElement[][] Entries);
    private sealed record Report(int Version, string Engine, string PoseAsset, string PoseAssetSha256,
        string AnimBlueprint, string AnimBlueprintSha256, string BlendOption, bool Additive, string BasePose,
        int? BoneTracks, string[] CurveNames, Shape[] WireShapes, string[] WireRotations);
    private readonly record struct CurveWeight(int ControlIndex, float Value);
    private readonly CurveWeight[][] shapes;
    private readonly int controlCount;
    private readonly int[] lipsTogether;

    private AppleArkitLiveLinkMapping(Report report, IReadOnlyList<string?> dnaCurves)
    {
        if (report.Version != 1 || string.IsNullOrWhiteSpace(report.Engine) || report.Engine.Length > 160 ||
            report.PoseAsset != StockPose || !IsSha256(report.PoseAssetSha256) ||
            report.AnimBlueprint != StockBlueprint || !IsSha256(report.AnimBlueprintSha256) ||
            report.BlendOption != "Linear" || !report.Additive || report.BasePose != "Default" || report.BoneTracks != 0 ||
            report.CurveNames is not { Length: > 0 and <= MaximumCurves } ||
            report.WireShapes is not { Length: AppleArkitLiveLinkFrame.FacialChannelCount } ||
            report.WireRotations is not { Length: AppleArkitLiveLinkFrame.RotationCount } ||
            !AppleArkitLiveLinkFrame.RotationNames.SequenceEqual(report.WireRotations))
            throw InvalidMap();
        if (dnaCurves.Count is <= 0 or > MaximumCurves)
            throw new InvalidDataException("当前头部 DNA 没有可用的 UE 原始动画通道。");

        var dnaIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < dnaCurves.Count; i++)
            if (dnaCurves[i] is { } name && !dnaIndices.TryAdd(name, i))
                throw new InvalidDataException("头部 DNA 中有重复的 UE 动画曲线名。");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in report.CurveNames)
            if (string.IsNullOrWhiteSpace(name) || name.Length > 160 || !names.Add(name))
                throw InvalidMap();

        shapes = new CurveWeight[report.WireShapes.Length][];
        var matched = new HashSet<int>();
        for (int i = 0; i < shapes.Length; i++)
        {
            string expected = AppleArkitLiveLinkFrame.ShapeNames[i];
            Shape? shape = report.WireShapes[i];
            bool hasStockPose = expected != "MouthClose";
            if (shape is null || shape.Input != expected || shape.Mapped != hasStockPose ||
                shape.Entries is null || shape.Entries.Length > report.CurveNames.Length ||
                (shape.Entries.Length > 0) != hasStockPose)
                throw InvalidMap();

            var seen = new HashSet<int>();
            var weights = new List<CurveWeight>();
            foreach (var pair in shape.Entries)
            {
                if (pair is not { Length: 2 } || pair[0].ValueKind != JsonValueKind.Number ||
                    !pair[0].TryGetInt32(out int index) || (uint)index >= report.CurveNames.Length || !seen.Add(index) ||
                    pair[1].ValueKind != JsonValueKind.Number || !pair[1].TryGetSingle(out float value) ||
                    !float.IsFinite(value) || MathF.Abs(value) > 16)
                    throw InvalidMap();
                if (dnaIndices.TryGetValue(report.CurveNames[index], out int control))
                {
                    weights.Add(new(control, value));
                    matched.Add(control);
                }
            }
            shapes[i] = weights.ToArray();
        }
        // The verified Creator graph replaces these four controls after PoseBlend with
        // FClamp(SafeDivide(MouthClose, JawOpen), 0, 1) in its ARKit branch.
        lipsTogether = report.AnimBlueprintSha256.Equals(VerifiedMouthCloseBlueprint, StringComparison.OrdinalIgnoreCase)
            ? LipsTogether.Where(dnaIndices.ContainsKey).Select(name => dnaIndices[name]).ToArray() : [];
        matched.UnionWith(lipsTogether);
        if (matched.Count == 0)
            throw new InvalidDataException("本机 UE 的 ARKit 映射没有与当前头部 DNA 匹配的面部曲线。");

        controlCount = dnaCurves.Count;
        MatchedCurveCount = matched.Count;
        SourceEngine = report.Engine;
    }

    internal int MatchedCurveCount { get; }
    internal string SourceEngine { get; }

    internal static async Task<AppleArkitLiveLinkMapping> ReadAsync(string path, IReadOnlyList<string?> dnaCurves,
        CancellationToken token)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > MaximumMapBytes)
            throw InvalidMap();
        try
        {
            var report = await JsonSerializer.DeserializeAsync<Report>(stream, JsonOptions, token).ConfigureAwait(false);
            return new(report ?? throw InvalidMap(), dnaCurves);
        }
        catch (JsonException error)
        {
            throw InvalidMap(error);
        }
    }

    internal float[] Map(AppleArkitLiveLinkFrame frame)
    {
        var controls = new float[controlCount];
        var input = frame.Shapes;
        for (int i = 0; i < shapes.Length; i++)
            if (input[i] > UnrealPoseWeightThreshold)
                foreach (var weight in shapes[i])
                    controls[weight.ControlIndex] += input[i] * weight.Value;
        for (int i = 0; i < controls.Length; i++)
            controls[i] = Math.Clamp(controls[i], 0, 1);
        if (lipsTogether.Length != 0)
        {
            float close = input[JawOpen] == 0f ? 0f : (float)Math.Min(1d, (double)input[MouthClose] / input[JawOpen]);
            foreach (int control in lipsTogether)
                controls[control] = close;
        }
        return controls;
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static InvalidDataException InvalidMap(Exception? error = null) =>
        new("本机 UE 的 ARKit 映射无效或版本不兼容。", error);
}
