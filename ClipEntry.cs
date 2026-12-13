using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace VideoCombinerGUI;

/// <summary>How a clip's cut points are made.</summary>
public enum CutMode
{
    /// <summary>Lossless: cut points sit on keyframes (start moves back, end moves forward).</summary>
    Snap,

    /// <summary>Frame-accurate: the frames between a cut point and the nearest keyframe are re-encoded.</summary>
    Precise,
}

/// <summary>
/// One entry in the clip list: a source file, optionally trimmed. Splitting a clip makes two entries for the
/// same file. <see cref="Start"/> (inclusive) and <see cref="End"/> (exclusive) are on the file's own timeline;
/// null means the file's start or end.
/// </summary>
public sealed class ClipEntry : INotifyPropertyChanged
{
    private TimeSpan? _start;
    private TimeSpan? _end;
    private CutMode _mode;

    public ClipEntry(string filePath)
    {
        FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string FilePath { get; }

    public string Name => System.IO.Path.GetFileName(FilePath);

    public TimeSpan? Start
    {
        get => _start;
        set => Set(ref _start, value);
    }

    public TimeSpan? End
    {
        get => _end;
        set => Set(ref _end, value);
    }

    public CutMode Mode
    {
        get => _mode;
        set => Set(ref _mode, value);
    }

    public bool IsTrimmed => Start is not null || End is not null;

    public string DisplayText => IsTrimmed
        ? $"{Name}   {Format(Start, "start")} – {Format(End, "end")}{(Mode == CutMode.Precise ? "  (precise)" : "")}"
        : Name;

    public string ToolTipText => IsTrimmed ? $"{FilePath}\n{DisplayText}" : FilePath;

    public ClipEntry CloneWith(TimeSpan? start, TimeSpan? end) =>
        new(FilePath) { _start = start, _end = end, _mode = Mode };

    /// <summary>Times are on the file's own timeline, which is also what the player shows.</summary>
    private static string Format(TimeSpan? time, string whenNull) =>
        time is { } t ? TimelineLayout.FormatPreciseTime(t) : whenNull;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToolTipText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsTrimmed)));
    }
}
