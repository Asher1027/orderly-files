using System.ComponentModel;
using System.Runtime.InteropServices;
using Guixu.App.Design;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Guixu.App.Explorer;

/// <summary>文件列表里的一项。在后台线程上创建，只放显示需要的数据；画刷在界面线程上按类别取。</summary>
public sealed class Entry(string path, string name, bool isFolder, long size, DateTime modified) : INotifyPropertyChanged
{
    public string Path { get; } = path;
    public string Name { get; } = name;
    public bool IsFolder { get; } = isFolder;
    public long Size { get; } = size;
    public DateTime Modified { get; } = modified;
    public string Kind { get; } = FileKinds.Of(name, isFolder);

    public string SizeText => IsFolder ? "" : Format.Size(Size);
    public string ModifiedText => Modified.ToString("yyyy-MM-dd HH:mm");
    public string Glyph => FileKinds.Glyph(Kind);
    public Brush KindBrush => FileKinds.Foreground(Kind);
    public Brush KindTint => FileKinds.Background(Kind);

    private bool _cut;
    private IReadOnlyList<string> _tags = [];

    /// <summary>剪切后还没粘贴：和资源管理器一样淡显。</summary>
    public bool IsCut
    {
        get => _cut;
        set
        {
            if (_cut == value)
                return;
            _cut = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowOpacity)));
        }
    }

    public double RowOpacity => _cut ? 0.5 : 1;

    /// <summary>这一项的标签；最多在行内显示前两个，其余折叠成 +N，避免虚拟滚动时创建过多控件。</summary>
    public IReadOnlyList<string> Tags => _tags;

    public string TagSummary => _tags.Count switch
    {
        0 => "",
        1 => _tags[0],
        2 => $"{_tags[0]} · {_tags[1]}",
        _ => $"{_tags[0]} · {_tags[1]} +{_tags.Count - 2}",
    };

    public Visibility TagVisibility => _tags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public void SetTags(IReadOnlyList<string>? tags)
    {
        var next = tags is { Count: > 0 } ? tags : [];
        if (_tags.SequenceEqual(next, StringComparer.Ordinal))
            return;
        _tags = next;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TagSummary)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TagVisibility)));
    }

    /// <summary>内容相同（同一路径、同样的大小和时间）时，刷新列表不必替换这一行。</summary>
    public bool SameAs(Entry other) =>
        other.IsFolder == IsFolder && other.Size == Size && other.Modified == Modified && string.Equals(other.Name, Name, StringComparison.Ordinal);

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>按扩展名把文件归成八个类别，决定图标和颜色。</summary>
public static class FileKinds
{
    private static readonly Dictionary<string, string> ByExtension = Build();
    private static readonly Dictionary<string, (Brush Foreground, Brush Background)> Brushes = [];
    private static Ui? _ui;

    private static Dictionary<string, string> Build()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string kind, string extensions)
        {
            foreach (var extension in extensions.Split(' '))
                map["." + extension] = kind;
        }
        Add("doc", "pdf doc docx txt md rtf odt wps epub log");
        Add("sheet", "xls xlsx xlsm csv ods et");
        Add("slides", "ppt pptx pps ppsx odp key dps");
        Add("image", "jpg jpeg png gif bmp webp heic heif svg tif tiff ico psd raw cr2 nef");
        Add("video", "mp4 mkv avi mov wmv flv webm m4v mpg mpeg ts");
        Add("audio", "mp3 wav flac m4a aac ogg wma opus");
        Add("archive", "zip rar 7z tar gz bz2 xz tgz iso cab");
        Add("code", "py js ts tsx jsx cs java c cpp h hpp go rs rb php json xml html htm css scss yaml yml toml sql sh ps1 bat cmd ipynb");
        Add("app", "exe msi msix appx apk dmg lnk");
        return map;
    }

    public static string Of(string name, bool folder) =>
        folder ? "folder" : ByExtension.GetValueOrDefault(System.IO.Path.GetExtension(name), "doc");

    /// <summary>换主题时调用：之后创建的画刷用新主题的颜色。必须在界面线程上。</summary>
    public static void Use(Ui ui)
    {
        if (ReferenceEquals(_ui?.P, ui.P))
            return;
        _ui = ui;
        Brushes.Clear();
    }

    public static string Glyph(string kind) => (_ui ?? new Ui(Tokens.Light)).Kind(kind).Glyph;

    public static Brush Foreground(string kind) => Pair(kind).Foreground;

    public static Brush Background(string kind) => Pair(kind).Background;

    private static (Brush Foreground, Brush Background) Pair(string kind)
    {
        if (!Brushes.TryGetValue(kind, out var pair))
        {
            var color = (_ui ?? new Ui(Tokens.Light)).Kind(kind).Color;
            Brushes[kind] = pair = (Ui.Brush(color), Ui.Brush(Ui.Tint(color, 0x22)));
        }
        return pair;
    }
}

public static partial class Format
{
    public static string Size(long size) => size switch
    {
        < 1024 => $"{size} B",
        < 1024 * 1024 => $"{size / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{size / 1048576.0:F1} MB",
        _ => $"{size / 1073741824.0:F2} GB",
    };

    /// <summary>资源管理器的名称顺序：文件2 排在 文件10 前面。</summary>
    public static int Natural(string left, string right) => StrCmpLogicalW(left, right);

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StrCmpLogicalW(string left, string right);
}
