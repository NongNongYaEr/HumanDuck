namespace HumanDuck;

internal sealed partial class MainForm
{
    private UnrealTarget? unrealTarget;

    private bool SelectUnrealTarget()
    {
        unrealTarget ??= UnrealCharacterTransfer.ReadTarget();
        using var project = new OpenFileDialog
        {
            Title = "选择已关闭的目标 UE 项目",
            Filter = "Unreal Engine 项目 (*.uproject)|*.uproject",
            CheckFileExists = true,
            FileName = unrealTarget?.Project ?? string.Empty
        };
        if (project.ShowDialog(this) != DialogResult.OK)
            return false;

        using var editor = new OpenFileDialog
        {
            Title = "选择本机 UE 的 UnrealEditor-Cmd.exe",
            Filter = "UE 命令行编辑器 (UnrealEditor-Cmd.exe)|UnrealEditor-Cmd.exe",
            CheckFileExists = true,
            FileName = unrealTarget?.Editor ?? "UnrealEditor-Cmd.exe"
        };
        if (editor.ShowDialog(this) != DialogResult.OK)
            return false;
        var target = new UnrealTarget(project.FileName, editor.FileName);
        if (!target.IsAvailable)
        {
            ShowError("请选择有效的 .uproject 和 UnrealEditor-Cmd.exe。", "设置 UE 项目");
            return false;
        }

        RememberUnrealTarget(target);
        return true;
    }

    private void RememberUnrealTarget(UnrealTarget target)
    {
        unrealTarget = target;
        characterAssemblyPanel.SetTarget(target);
        try
        {
            UnrealCharacterTransfer.SaveTarget(target);
            status.Text = $"UE 目标项目 {Path.GetFileNameWithoutExtension(target.Project)}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            status.Text = "UE 目标仅在本次运行中可用，设置未保存";
        }
        characterAssemblyPanel.SetOutcome(status.Text);
    }

    private int MaximumAssemblyMinimumLod => UnrealCharacterTransfer.SupportsAssemblyProfiles &&
        dna is { } head && wholeCharacter is { } character &&
        head.WardrobeAppearance?.AuthoredGrooms is not { IsEmpty: false }
            ? Math.Max(0, Math.Min(head.Metadata.LodCount - 1, (character.Body.Metadata.LodCount - 1) * 2)) : 0;

    internal Task SendUnrealCharacterAsync(UnrealTarget target, UnrealAssemblyProfile profile = UnrealAssemblyProfile.Full) =>
        CanImport && markingAnchor is null && wholeCharacter is { } character && dna is { } head &&
        Enum.IsDefined(profile) && (int)profile <= MaximumAssemblyMinimumLod
            ? operationTask = TransferUnrealCharacterAsync(target, head, character.Body, useNativeFacialGrooms, profile)
            : Task.CompletedTask;

    private async Task TransferUnrealCharacterAsync(UnrealTarget target, DnaDocument head, DnaDocument body,
        bool nativeFacialGrooms, UnrealAssemblyProfile profile)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备发送到 UE");
        characterAssemblyPanel.SetOutcome("正在检查项目与离线装配插件…");
        string package = Path.Combine(Path.GetTempPath(), $"HumanDuck-{Guid.NewGuid():N}.hdue");
        try
        {
            status.Text = "检查目标项目中的离线装配插件";
            bool requireAppearance = head.Appearance != MouthAppearance.Default ||
                (head.SurfaceAppearance is { } surface && surface != SurfaceAppearance.Default) ||
                head.MaterialMaps is { IsActive: true } ||
                head.MaterialInstances is not null ||
                head.WardrobeAppearance is { IsEmpty: false };
            await UnrealCharacterTransfer.EnsurePluginAsync(target, current.Token, requireAppearance);
            var name = displayedName ?? "HumanDuckCharacter";
            var progressSink = new Progress<ImportProgress>(value =>
                UpdateCharacterProgress(current, new(value.Percent * 3 / 4, value.Stage)));
            await Task.Run(() => UnrealCharacterPackage.Write(package, name, head, body,
                CreateFitScratch, current.Token, progressSink, head.Appearance, head.SurfaceAppearance, nativeFacialGrooms), current.Token);
            current.Token.ThrowIfCancellationRequested();
            progress.Style = ProgressBarStyle.Marquee;
            status.Text = $"UE 正在导入头身 DNA 并离线装配 · {Path.GetFileNameWithoutExtension(target.Project)}";
            characterAssemblyPanel.SetOutcome(status.Text);
            string asset = await UnrealCharacterTransfer.ImportAsync(target, package, current.Token, profile);
            status.Text = $"UE 角色蓝图已保存 · {asset}";
            characterAssemblyPanel.SetOutcome($"UE 角色蓝图已保存\n{asset}");
        }
        catch (OperationCanceledException)
        {
            status.Text = "已取消等待 UE 导入，请在目标项目确认是否已生成角色";
            characterAssemblyPanel.SetOutcome(status.Text);
        }
        catch (Exception error)
        {
            status.Text = "发送到 UE 失败";
            characterAssemblyPanel.SetOutcome("发送到 UE 失败。项目日志位于 Saved/HumanDuckImport。", error: true);
            if (!closing)
                ShowError(error.Message, "发送到 UE", error);
        }
        finally
        {
            progress.Style = ProgressBarStyle.Continuous;
            DnaDocument.DeleteScratch(package);
            EndOperation();
        }
    }
}
