using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal enum SculptCommand
{
    Radius, Strength, Smaller, Larger, Favorites, Display, Wireframe, Overlays, FrameAll, FrameStroke,
    Projection, Front, Back, Left, Right, Top, Bottom, Opposite, OrbitLeft, OrbitRight, OrbitUp, OrbitDown,
    FrameBox, Isolate, BrushShelf, BrushSettings, StrokeSettings, Stabilizer, Grab, Smooth, Inflate, Mask,
    Draw, DrawSharp, Clay, Pinch, Crease, Scrape, Symmetry, MaskMenu, BoxMask, InvertMask, ClearMask,
    FaceSets, AutoMask, HideFaceSet, IsolateFaceSet, ShowFaceSets, QuickClay, Toolbar, Search,
    ElasticGrab, ContourGrab, Nudge, Scale, Rotate, FineCrease, Flatten, Relax, Restore, LipRoll, MouthDepth,
    RadiusValue, StrengthValue, Hardness, ScreenRadius, FrontOnly, ShowMask, ProtectRig, BrushFalloff,
    FalloffCurve, StrokeAxis, BrushSpacing, StabilizerDistance, PreserveVolume, FaceSetOnly, IgnoreOcclusion,
    PenRadius, PenStrength, PressureCurve, FullPressure, PressureDeadZone, ResetBrush, SaveBrushPreset, LoadBrushPreset
}

internal enum SculptOrbitCenter { View, Surface, LastStroke }

internal sealed class SculptKeymap
{
    internal readonly record struct Binding(SculptCommand Command, string Label, Keys Blender, Keys Legacy = Keys.None);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private static readonly Binding[] StandardBindings =
    [
        new(SculptCommand.Radius, "调整半径", Keys.F),
        new(SculptCommand.Strength, "调整强度", Keys.Shift | Keys.F),
        new(SculptCommand.Smaller, "缩小半径", Keys.OemOpenBrackets, Keys.OemOpenBrackets),
        new(SculptCommand.Larger, "增大半径", Keys.OemCloseBrackets, Keys.OemCloseBrackets),
        new(SculptCommand.Favorites, "常用操作", Keys.Q),
        new(SculptCommand.Display, "显示方式", Keys.Z),
        new(SculptCommand.Wireframe, "显示线框", Keys.Shift | Keys.Z),
        new(SculptCommand.Overlays, "显示覆盖层", Keys.Alt | Keys.Shift | Keys.Z),
        new(SculptCommand.FrameAll, "取景整人", Keys.Home),
        new(SculptCommand.FrameStroke, "取景上一笔", Keys.Decimal, Keys.F),
        new(SculptCommand.Projection, "透视／正交", Keys.NumPad5),
        new(SculptCommand.Front, "正面", Keys.NumPad1),
        new(SculptCommand.Back, "背面", Keys.Control | Keys.NumPad1),
        new(SculptCommand.Left, "左面", Keys.Control | Keys.NumPad3),
        new(SculptCommand.Right, "右面", Keys.NumPad3),
        new(SculptCommand.Top, "顶面", Keys.NumPad7),
        new(SculptCommand.Bottom, "底面", Keys.Control | Keys.NumPad7),
        new(SculptCommand.Opposite, "反向视角", Keys.NumPad9),
        new(SculptCommand.OrbitLeft, "向左环绕", Keys.NumPad4),
        new(SculptCommand.OrbitRight, "向右环绕", Keys.NumPad6),
        new(SculptCommand.OrbitUp, "向上环绕", Keys.NumPad8),
        new(SculptCommand.OrbitDown, "向下环绕", Keys.NumPad2),
        new(SculptCommand.FrameBox, "框选取景", Keys.Shift | Keys.B),
        new(SculptCommand.Isolate, "隔离当前部位", Keys.Divide),
        new(SculptCommand.BrushShelf, "笔刷图标快捷选取", Keys.Shift | Keys.Space, Keys.Shift | Keys.Space),
        new(SculptCommand.BrushSettings, "参数图标快捷选取", Keys.N, Keys.N),
        new(SculptCommand.StrokeSettings, "笔迹方式", Keys.Alt | Keys.E),
        new(SculptCommand.Stabilizer, "稳笔", Keys.Shift | Keys.S),
        new(SculptCommand.Grab, "抓取笔刷", Keys.G),
        new(SculptCommand.Smooth, "平滑笔刷", Keys.S),
        new(SculptCommand.Inflate, "鼓起笔刷", Keys.I),
        new(SculptCommand.Mask, "遮罩笔刷", Keys.M),
        new(SculptCommand.Draw, "绘制笔刷", Keys.V),
        new(SculptCommand.DrawSharp, "锐线笔刷", Keys.Shift | Keys.V),
        new(SculptCommand.Clay, "条状黏土笔刷", Keys.C),
        new(SculptCommand.Pinch, "夹捏笔刷", Keys.P),
        new(SculptCommand.Crease, "褶皱笔刷", Keys.Shift | Keys.C),
        new(SculptCommand.Scrape, "刮平笔刷", Keys.Shift | Keys.T),
        new(SculptCommand.Symmetry, "左右对称", Keys.None, Keys.X),
        new(SculptCommand.MaskMenu, "遮罩菜单", Keys.A),
        new(SculptCommand.BoxMask, "框选遮罩", Keys.B),
        new(SculptCommand.InvertMask, "反转遮罩", Keys.Control | Keys.I),
        new(SculptCommand.ClearMask, "清除遮罩", Keys.Alt | Keys.M),
        new(SculptCommand.FaceSets, "分区菜单", Keys.Alt | Keys.W),
        new(SculptCommand.AutoMask, "自动遮罩", Keys.Alt | Keys.A),
        new(SculptCommand.HideFaceSet, "隐藏指向分区", Keys.H),
        new(SculptCommand.IsolateFaceSet, "隔离指向分区", Keys.Shift | Keys.H),
        new(SculptCommand.ShowFaceSets, "恢复全部分区", Keys.Alt | Keys.H),
        new(SculptCommand.QuickClay, "快速白模", Keys.None, Keys.Q),
        new(SculptCommand.Toolbar, "显示／隐藏雕刻工具架", Keys.T, Keys.T),
        new(SculptCommand.Search, "搜索雕刻命令", Keys.F3)
    ];
    internal static readonly Binding[] Bindings = [.. StandardBindings, .. SculptShelfCatalog.AdditionalBindings(StandardBindings)];

    public bool Blender { get; set; } = true;
    public bool EmulateMiddle { get; set; }
    public bool EmulateNumpad { get; set; }
    public bool Trackball { get; set; }
    public bool ZoomAtSurface { get; set; } = true;
    public SculptOrbitCenter OrbitCenter { get; set; } = SculptOrbitCenter.View;
    public Dictionary<SculptCommand, Keys> BlenderOverrides { get; set; } = [];
    public Dictionary<SculptCommand, Keys> LegacyOverrides { get; set; } = [];
    public List<SculptCommand> Favorites { get; set; } =
        [SculptCommand.QuickClay, SculptCommand.Symmetry, SculptCommand.FrameStroke, SculptCommand.ClearMask];

    private Dictionary<SculptCommand, Keys> Overrides => Blender ? BlenderOverrides : LegacyOverrides;
    internal Keys Key(Binding binding)
    {
        if (Overrides.TryGetValue(binding.Command, out Keys assigned))
            return assigned;
        Keys standard = Blender ? binding.Blender : binding.Legacy;
        // Preserve older custom maps when a later release adds another default.
        return standard != Keys.None && Overrides.ContainsValue(standard) ? Keys.None : standard;
    }
    internal Binding Definition(SculptCommand command) => Bindings.First(binding => binding.Command == command);

    internal bool TryGetCommand(Keys key, out SculptCommand command)
    {
        int digit = (int)(key & Keys.KeyCode) - (int)Keys.D0;
        if (Blender && EmulateNumpad && digit is >= 0 and <= 9)
            key = (Keys)((int)Keys.NumPad0 + digit) | (key & Keys.Modifiers);
        foreach (var binding in Bindings)
        {
            if (Key(binding) != key || key == Keys.None)
                continue;
            command = binding.Command;
            return true;
        }
        command = default;
        return false;
    }

    internal string? SetKey(SculptCommand command, Keys key)
    {
        var code = key & Keys.KeyCode;
        if (key != Keys.None)
        {
            if (code is Keys.None or Keys.Escape or Keys.Tab or Keys.Return or Keys.ControlKey or Keys.ShiftKey or Keys.Menu
                or Keys.LWin or Keys.RWin or Keys.F4 or Keys.LButton or Keys.RButton or Keys.MButton
                or >= Keys.D0 and <= Keys.D9 ||
                key is (Keys.Control | Keys.Z) or (Keys.Control | Keys.Shift | Keys.Z) or (Keys.Control | Keys.Y)
                    or (Keys.Control | Keys.O) or (Keys.Control | Keys.S) or (Keys.Alt | Keys.Left)
                    or (Keys.Alt | Keys.Right) or (Keys.Alt | Keys.Up) or (Keys.Alt | Keys.Down))
                return "该键位用于系统、保存、撤销、机位书签或页面导航。";
            foreach (var binding in Bindings)
                if (binding.Command != command && Key(binding) == key)
                    return $"已用于「{binding.Label}」。";
        }
        Overrides[command] = key;
        return null;
    }

    internal string? RestoreKey(SculptCommand command)
    {
        var binding = Definition(command);
        if (SetKey(command, Blender ? binding.Blender : binding.Legacy) is { } error)
            return error;
        Overrides.Remove(command);
        return null;
    }
    internal void ResetKeys() => Overrides.Clear();
    internal static string Label(Keys keys)
    {
        if (keys == Keys.None)
            return "";
        var code = keys & Keys.KeyCode;
        var label = code switch
        {
            Keys.OemOpenBrackets => "[", Keys.OemCloseBrackets => "]",
            Keys.Decimal => "小键盘 .", Keys.Divide => "小键盘 /",
            >= Keys.NumPad0 and <= Keys.NumPad9 => $"小键盘 {((int)code - (int)Keys.NumPad0)}",
            _ => new KeysConverter().ConvertToInvariantString(code) ?? ""
        };
        return (keys.HasFlag(Keys.Control) ? "Ctrl+" : "") + (keys.HasFlag(Keys.Shift) ? "Shift+" : "") +
            (keys.HasFlag(Keys.Alt) ? "Alt+" : "") + label;
    }

    internal SculptKeymap Copy() => new()
    {
        Blender = Blender, EmulateMiddle = EmulateMiddle, EmulateNumpad = EmulateNumpad, Trackball = Trackball,
        ZoomAtSurface = ZoomAtSurface, OrbitCenter = OrbitCenter, Favorites = [.. Favorites],
        BlenderOverrides = new(BlenderOverrides), LegacyOverrides = new(LegacyOverrides)
    };

    internal static SculptKeymap Load(string? path)
    {
        if (path is null || !File.Exists(path))
            return new();
        try
        {
            return Read(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    internal static SculptKeymap Read(string path)
    {
        var keymap = JsonSerializer.Deserialize<SculptKeymap>(File.ReadAllText(path), JsonOptions)
            ?? throw new JsonException("未找到雕刻快捷键。");
        if (keymap.BlenderOverrides is null || keymap.LegacyOverrides is null || keymap.Favorites is null)
            throw new JsonException("雕刻快捷键配置不完整。");
        bool selected = keymap.Blender;
        ValidateScheme(blender: false);
        ValidateScheme(blender: true);
        keymap.Blender = selected;
        if (!Enum.IsDefined(keymap.OrbitCenter) || keymap.Favorites.Any(command => !Enum.IsDefined(command)))
            throw new JsonException("雕刻快捷键配置包含未知操作。");
        return keymap;

        void ValidateScheme(bool blender)
        {
            keymap.Blender = blender;
            var requested = keymap.Overrides.ToArray();
            keymap.Overrides.Clear();
            foreach ((var command, var key) in requested)
            {
                if (!Enum.IsDefined(command))
                    throw new JsonException("雕刻快捷键配置包含未知操作。");
                keymap.Overrides[command] = key;
            }
            foreach ((var command, var key) in requested)
                if (keymap.SetKey(command, key) is { } message)
                    throw new JsonException(message);
        }
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string staging = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(staging, path, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }
}
