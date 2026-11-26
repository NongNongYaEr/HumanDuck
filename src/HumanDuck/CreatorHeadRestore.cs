namespace HumanDuck;

internal sealed record HeadRestoreTools(string Editor, FaceTrackingEngine Tracker, string CurveConfig)
{
    internal static HeadRestoreTools? Find(string? editor, out string issue)
    {
        issue = "";
        try
        {
            if (string.IsNullOrWhiteSpace(editor) || !UnrealIdentityImport.IsEditor(editor))
                throw new InvalidDataException("请选择本机 UE 5.8 的 UnrealEditor-Cmd.exe。");
            string plugins = Path.GetFullPath("../../Plugins/MetaHuman", Path.GetDirectoryName(editor)!);
            if (!File.Exists(Path.Combine(plugins, "MetaHumanCharacter/Binaries/Win64/UnrealEditor-MetaHumanCharacterEditor.dll")) ||
                !File.Exists(Path.Combine(plugins, "MetaHumanCoreTechLib/Content/ArchetypeDNA/SKM_Face.dna")))
                throw new InvalidDataException("请为所选 UE 安装 MetaHuman Creator 编辑器和面部核心数据。");
            var tracker = FaceTrackingEngine.Find(editor) ??
                throw new InvalidDataException("请检查 HumanDuck.FaceTracking.exe，以及所选 UE 的 MetaHuman 面部追踪组件。");
            string config = FaceContourSolver.FindInstalledConfig(editor) ??
                throw new InvalidDataException("所选 UE 缺少 MetaHuman Animator 的头部曲线定义。");
            UnrealIdentityImport.ValidateHostBundle(editor);
            return new(editor, tracker, config);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            issue = error.Message;
            return null;
        }
    }
}

internal sealed record CreatorHeadRestore(DnaDocument Head, Scene Neutral, Scene SourcePreview, string Detail)
{
    internal static async Task<CreatorHeadRestore> RunAsync(string editor, string template, DnaDocument baseline,
        FitComparison fit, FaceTrackingArchive tracking, string config, Func<string> scratch, bool restoreBaseColor, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        string output = scratch();
        DnaDocument? head = null;
        try
        {
            await UnrealIdentityImport.SolveCustomHeadAsync(editor, template, fit.Source, tracking, output, token, progress)
                .ConfigureAwait(false);
            head = baseline.OpenEditedHead(output, [template]);
            baseline.ValidateFusionWith(head, token);
            var neutral = head.EvaluateNeutralWithoutWardrobe();
            progress.Report(new(92, "核对官方头模的眼角、嘴角和表情绑定"));
            var check = FaceContourSolver.MeasureCreatorPlacement(head, neutral, fit.Source, tracking, config, token);
            if (check is not null && check.Offset != System.Numerics.Vector3.Zero)
            {
                string placed = scratch();
                try
                {
                    var next = FaceContourSolver.PlaceCreatorHead(head, placed, check.Offset, token);
                    head.Dispose();
                    head = next;
                }
                catch
                {
                    DnaDocument.DeleteScratch(placed);
                    throw;
                }
            }
            token.ThrowIfCancellationRequested();
            var transfer = new HeadTextureTransfer.Result(fit.Source, "使用模板材质");
            if (restoreBaseColor)
            {
                progress.Report(new(94, "将原头基础色投射到 MetaHuman 面部 UV"));
                transfer = HeadTextureTransfer.Apply(head, fit, token);
            }
            var result = new CreatorHeadRestore(head, head.Evaluate(head.NeutralControls()), transfer.SourcePreview,
                "MetaHuman Creator · 自定义头模自动求解\n" + (check?.Summary ?? "保留官方位置 · 对应点不足以核对校位") +
                "\n" + transfer.Detail);
            head = null;
            return result;
        }
        catch
        {
            head?.Dispose();
            DnaDocument.DeleteScratch(output);
            throw;
        }
    }
}
