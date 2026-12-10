using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace StickerPocket.Core;

public sealed class LibraryData
{
    public int Version { get; set; } = 1;

    public DateTimeOffset? UpdatedAt { get; set; }

    public List<LibraryItem> Items { get; set; } = new();

    /// <summary>用户自建的表情分组；没有分组的表情归入「未分组」。</summary>
    public List<StickerGroup> Groups { get; set; } = new();
}

public sealed class StickerGroup
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class LibraryItem : INotifyPropertyChanged
{
    private bool _starred;
    private bool _isSelected;
    private ImageSource? _thumbnail;

    public string Id { get; set; } = "";

    public string File { get; set; } = "";

    public string Name { get; set; } = "";

    public string Mime { get; set; } = "";

    public int Width { get; set; }

    public int Height { get; set; }

    public long Bytes { get; set; }

    public string Source { get; set; } = "";

    public string? PackId { get; set; }

    /// <summary>所属分组 Id；为空表示「未分组」，也是新导入表情的默认归属。</summary>
    public string? GroupId { get; set; }

    [JsonIgnore]
    internal Dictionary<string, string> PhoneImportGroups { get; } = new();

    public bool Starred
    {
        get => _starred;
        set
        {
            if (_starred == value) return;
            _starred = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StarGlyph));
        }
    }

    public DateTimeOffset AddedAt { get; set; }

    public string Origin { get; set; } = "";

    public string OcrText { get; set; } = "";

    public bool OcrIndexed { get; set; }

    public bool OcrEdited { get; set; }

    public List<string> Tags { get; set; } = new();

    public bool Tagged { get; set; }

    public bool TagsEdited { get; set; }

    [JsonIgnore]
    public string FilePath { get; set; } = "";

    [JsonIgnore]
    public bool IsWechat => Source == "wechat";

    [JsonIgnore]
    public string TypeLabel
    {
        get
        {
            var sub = Mime.Split('/').LastOrDefault() ?? "";
            return sub.Equals("jpeg", StringComparison.OrdinalIgnoreCase) ? "JPG" : sub.ToUpperInvariant();
        }
    }

    [JsonIgnore]
    public string Dimensions => $"{Width}×{Height}";

    [JsonIgnore]
    public string TagSummary => Tags.Count == 0 ? "" : string.Join(" · ", Tags.Take(2));

    [JsonIgnore]
    public string FullTagSummary => Tags.Count == 0 ? "暂无标签" : string.Join(" · ", Tags);

    [JsonIgnore]
    public string StarGlyph => Starred ? "★" : "☆";

    public void NotifyTagsChanged()
    {
        OnPropertyChanged(nameof(TagSummary));
        OnPropertyChanged(nameof(FullTagSummary));
    }

    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedVisibility));
        }
    }

    [JsonIgnore]
    public Visibility SelectedVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public ImageSource? Thumbnail
    {
        get
        {
            if (_thumbnail != null || string.IsNullOrEmpty(FilePath) || !System.IO.File.Exists(FilePath))
            {
                return _thumbnail;
            }

            var bitmap = new BitmapImage
            {
                DecodePixelWidth = 320,
                UriSource = new Uri(FilePath),
            };
            _thumbnail = bitmap;
            return _thumbnail;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
