using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

[JsonConverter(typeof(JsonStringEnumConverter<ViewerMode>))]
public enum ViewerMode { Hidden, Minimized, Normal }

// What an agent may change for one new desktop. Clipboard sharing can only be turned off.
internal sealed record DesktopOptions(int? Width = null, int? Height = null, int? Scale = null, bool? Audio = null,
    bool? Clipboard = null);

public sealed record DeskSettings
{
    internal static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ProductNames.Command);
    public static string FilePath => Path.Combine(DataDirectory, "settings.json");

    public static IReadOnlyList<int> Scales { get; } =
        [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];
    public static IReadOnlyList<int> KeepChoices { get; } = [0, 5, 15, 30, 60];
    // Options of the removed personal desktop and resident modes, dropped on read so older files keep their other values.
    // shortcut: an older resident idle time is not carried into KeepMinutes; the user picks it again in settings.
    private static readonly string[] Removed = ["AllowControl", "ReuseDesktop", "StartResident", "IdleMinutes"];
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    // Zero means follow the primary display at launch, independently for size and scaling.
    public int Width { get; init; }
    public int Height { get; init; }
    public int Scale { get; init; }
    public ViewerMode Window { get; init; }
    public bool Audio { get; init; }
    public bool Clipboard { get; init; }
    // Minutes a desktop stays signed in after a task, for the next task to use. Zero signs it out at once.
    public int KeepMinutes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StartupItem[]? BlockStartup { get; init; }

    public void Validate()
    {
        if ((Width != 0 || Height != 0) && (Width is < 640 or > 8192 || Width % 2 != 0 || Height is < 480 or > 8192))
            throw new InvalidDataException("宽度须为 640 到 8192 之间的偶数，高度须在 480 到 8192 之间。");
        if (Scale != 0 && !Scales.Contains(Scale))
            throw new InvalidDataException("请选择 Anode 支持的缩放比例。");
        if (!Enum.IsDefined(Window))
            throw new InvalidDataException("请选择有效的子会话窗口显示方式。");
        if (!KeepChoices.Contains(KeepMinutes))
            throw new InvalidDataException("请选择有效的桌面保留时间。");
        if (BlockStartup != null && (BlockStartup.Any(i => i == null || !i.Valid()) ||
            BlockStartup.DistinctBy(i => (i.Shortcut, i.Name.ToUpperInvariant())).Count() != BlockStartup.Length))
            throw new InvalidDataException("自启动项无效或重复，请重新选择。");
    }

    public static DeskSettings Load(string path)
    {
        if (!File.Exists(path)) return new();
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new JsonException();
            foreach (string name in Removed) node.Remove(name);
            var settings = node.Deserialize<DeskSettings>(Json) ?? throw new JsonException();
            settings.Validate();
            return settings;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"设置文件格式无效，请打开“{ProductNames.Settings}”检查并重新保存。", ex);
        }
    }

    public void Save(string path)
    {
        Validate();
        WriteJson(path, this);
    }

    internal static void WriteJson<T>(string path, T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, data, Json);
                file.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint mode);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();

    public static (int Width, int Height, int Scale) PrimaryDisplay()
    {
        // Console applications otherwise get DPI-virtualized dimensions.
        var previous = SetThreadDpiAwarenessContext(-4);
        try
        {
            return (GetSystemMetrics(0), GetSystemMetrics(1), (int)Math.Round(GetDpiForSystem() * 100d / 96));
        }
        finally
        {
            if (previous != 0) SetThreadDpiAwarenessContext(previous);
        }
    }

    internal DeskSettings With(DesktopOptions? options) => options == null ? this : this with
    {
        Width = options.Width ?? Width, Height = options.Height ?? Height, Scale = options.Scale ?? Scale,
        Audio = options.Audio ?? Audio, Clipboard = Clipboard && options.Clipboard != false
    };

    // A kept desktop serves a task only when the options fixed at its creation match.
    internal string Display() => $"{Width}x{Height}@{Scale}{(Audio ? "+audio" : "")}{(Clipboard ? "+clipboard" : "")}";

    public DeskSettings Resolve((int Width, int Height, int Scale) screen)
    {
        Validate();
        return this with
        {
            Width = Width == 0 ? Math.Clamp(screen.Width, 640, 8192) & ~1 : Width,
            Height = Height == 0 ? Math.Clamp(screen.Height, 480, 8192) : Height,
            Scale = Scale == 0 ? Scales.MinBy(percent => Math.Abs(percent - screen.Scale)) : Scale
        };
    }

    public string[] StartArguments(string stateDir)
    {
        Validate();
        if (Width == 0 || Scale == 0) throw new InvalidOperationException("尚未读取主屏参数。");
        List<string> args = ["up", "--no-background-rendering",
            "--state-dir", stateDir, "--width", Width.ToString(CultureInfo.InvariantCulture),
            "--height", Height.ToString(CultureInfo.InvariantCulture), "--scale", Scale.ToString(CultureInfo.InvariantCulture)];
        if (Window == ViewerMode.Hidden) args.Insert(1, "--hidden");
        if (Audio) args.Add("--audio");
        if (Clipboard) args.Add("--clipboard");
        return args.ToArray();
    }

    public string DisplaySummary() => $"{Width} × {Height}，缩放 {Scale}%。";

    public string WindowDescription() => Window switch
    {
        ViewerMode.Normal => "正常显示",
        ViewerMode.Minimized => "最小化到任务栏",
        _ => "隐藏到托盘"
    };

    // Agent desktops lock input; only a help request from the agent lets the user take over.
    internal static string ViewerPolicy(string command) => command is "resident" or "operate" ? "locked" : "watch";

    public string Describe() => DisplaySummary() +
        $"声音{(Audio ? "开启" : "关闭")}，剪贴板共享{(Clipboard ? "开启" : "关闭")}。" +
        $"登录后窗口{WindowDescription()}。" +
        (BlockStartup is { Length: > 0 } ? $"子会话禁止自启动 {BlockStartup.Length} 项。" : "");
}
