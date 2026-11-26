namespace HumanDuck;

internal enum SculptShelfKeys { None, Brushes, Parameters }

internal static class SculptShelfCatalog
{
    internal readonly record struct Brush(SculptBrush Type, SculptCommand Command, Keys Letter);
    internal readonly record struct Parameter(SculptCommand Command, string Label, Keys Letter);

    internal static readonly Brush[] Brushes =
    [
        new(SculptBrush.Grab, SculptCommand.Grab, Keys.G),
        new(SculptBrush.Inflate, SculptCommand.Inflate, Keys.I),
        new(SculptBrush.Relax, SculptCommand.Relax, Keys.L),
        new(SculptBrush.ClayStrips, SculptCommand.Clay, Keys.C),
        new(SculptBrush.Draw, SculptCommand.Draw, Keys.V),
        new(SculptBrush.Smooth, SculptCommand.Smooth, Keys.S),
        new(SculptBrush.Mask, SculptCommand.Mask, Keys.M),
        new(SculptBrush.ElasticGrab, SculptCommand.ElasticGrab, Keys.E),
        new(SculptBrush.ContourGrab, SculptCommand.ContourGrab, Keys.O),
        new(SculptBrush.Nudge, SculptCommand.Nudge, Keys.N),
        new(SculptBrush.Scale, SculptCommand.Scale, Keys.X),
        new(SculptBrush.Rotate, SculptCommand.Rotate, Keys.R),
        new(SculptBrush.Pinch, SculptCommand.Pinch, Keys.P),
        new(SculptBrush.DrawSharp, SculptCommand.DrawSharp, Keys.D),
        new(SculptBrush.Crease, SculptCommand.Crease, Keys.K),
        new(SculptBrush.FineCrease, SculptCommand.FineCrease, Keys.A),
        new(SculptBrush.ScrapeFill, SculptCommand.Scrape, Keys.T),
        new(SculptBrush.Flatten, SculptCommand.Flatten, Keys.F),
        new(SculptBrush.Restore, SculptCommand.Restore, Keys.U),
        new(SculptBrush.Roll, SculptCommand.LipRoll, Keys.J),
        new(SculptBrush.MouthDepth, SculptCommand.MouthDepth, Keys.B)
    ];

    internal static readonly Parameter[] Parameters =
    [
        new(SculptCommand.RadiusValue, "笔刷半径", Keys.R),
        new(SculptCommand.StrengthValue, "笔刷强度", Keys.S),
        new(SculptCommand.Hardness, "边缘硬度", Keys.H),
        new(SculptCommand.ScreenRadius, "像素半径", Keys.U),
        new(SculptCommand.Symmetry, "左右对称", Keys.Y),
        new(SculptCommand.FrontOnly, "可见面取样", Keys.V),
        new(SculptCommand.ShowMask, "显示遮罩", Keys.M),
        new(SculptCommand.ProtectRig, "保护唇眼与表情", Keys.P),
        new(SculptCommand.BrushFalloff, "影响范围", Keys.F),
        new(SculptCommand.FalloffCurve, "衰减曲线", Keys.C),
        new(SculptCommand.StrokeSettings, "笔迹方式", Keys.B),
        new(SculptCommand.StrokeAxis, "作用轴", Keys.A),
        new(SculptCommand.BrushSpacing, "笔迹间距", Keys.I),
        new(SculptCommand.StabilizerDistance, "稳笔距离", Keys.D),
        new(SculptCommand.PreserveVolume, "保体积平滑", Keys.O),
        new(SculptCommand.FaceSetOnly, "起笔分区", Keys.J),
        new(SculptCommand.IgnoreOcclusion, "穿透遮挡", Keys.X),
        new(SculptCommand.PenRadius, "压感半径", Keys.T),
        new(SculptCommand.PenStrength, "压感强度", Keys.G),
        new(SculptCommand.PressureCurve, "笔压曲线", Keys.E),
        new(SculptCommand.FullPressure, "满压阈值", Keys.K),
        new(SculptCommand.PressureDeadZone, "笔压死区", Keys.Z),
        new(SculptCommand.ResetBrush, "恢复笔刷设置", Keys.L),
        new(SculptCommand.SaveBrushPreset, "保存笔刷预设", Keys.W),
        new(SculptCommand.LoadBrushPreset, "读取笔刷预设", Keys.Q)
    ];

    internal static SculptKeymap.Binding[] AdditionalBindings(IReadOnlyList<SculptKeymap.Binding> existing)
    {
        var used = existing.Select(binding => binding.Command).ToHashSet();
        return Brushes.Select(brush => new SculptKeymap.Binding(brush.Command, SurfaceSculptPanel.BrushLabel(brush.Type), Keys.None))
            .Concat(Parameters.Select(parameter => new SculptKeymap.Binding(parameter.Command, parameter.Label, Keys.None)))
            .Where(binding => !used.Contains(binding.Command)).ToArray();
    }

    internal static string Sequence(SculptKeymap keymap, SculptCommand command)
    {
        Keys letter = Brushes.FirstOrDefault(brush => brush.Command == command).Letter;
        var leader = SculptCommand.BrushShelf;
        if (letter == Keys.None)
        {
            letter = Parameters.FirstOrDefault(parameter => parameter.Command == command).Letter;
            leader = SculptCommand.BrushSettings;
        }
        Keys prefix = keymap.Key(keymap.Definition(leader));
        return letter == Keys.None || prefix == Keys.None ? "" :
            $"{SculptKeymap.Label(prefix)} → {SculptKeymap.Label(letter)}";
    }
}
