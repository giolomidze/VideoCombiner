using System.Diagnostics;
using System.IO;

namespace VideoCombinerGUI;

/// <summary>A frame to show while scrubbing. Not exact when it's the closest one prepared so far.</summary>
public readonly record struct ScrubFrame(byte[] Jpeg, bool IsExact);

/// <summary>
/// Small, independently decodable copies of a clip's frames, so scrubbing can show any frame at once. Decoding a 4K
/// HEVC frame on demand takes 0.5–0.8 s (measured). Keyframes are prepared first, because they take a fraction of the
/// time; every other frame follows, on the GPU when possible.
/// </summary>
public sealed class ScrubProxy : IDisposable
{
    /// <summary>Longest side of a proxy frame, in pixels.</summary>
    private const int Size = 640;

    /// <summary>Most frames kept per clip (5 minutes at 60 fps); longer clips keep every 2nd, 3rd… frame.</summary>
    private const int MaxFrames = 18_000;

    private readonly string _ffmpegPath;
    private readonly SourceInfo _source;
    private readonly int[] _keyframeIndexes;
    private readonly CancellationTokenSource _cancel = new();
    private volatile JpegStore? _keyframes;
    private volatile JpegStore? _frames;

    public ScrubProxy(string ffmpegPath, SourceInfo source, int maxFrames = MaxFrames)
    {
        _ffmpegPath = ffmpegPath;
        _source = source;
        Stride = StrideFor(source.Frames.Count, maxFrames);
        _keyframeIndexes = source.Keyframes.Select(k => CutPlanner.FrameIndexAt(source, k.Pts)).ToArray();
    }

    /// <summary>1 when every frame is kept, 2 for every second one, and so on.</summary>
    public int Stride { get; }

    public static int StrideFor(int frames, int maxFrames) => Math.Max(1, (frames + maxFrames - 1) / maxFrames);

    /// <summary>
    /// The frame with this number (in display order), or the closest one before it that's ready; null when none is.
    /// </summary>
    public ScrubFrame? TryGet(int frameIndex)
    {
        if (frameIndex < 0 || frameIndex >= _source.Frames.Count) return null;
        if (_frames?.TryRead(frameIndex / Stride) is { } frame) return new ScrubFrame(frame, frameIndex % Stride == 0);

        var i = Array.BinarySearch(_keyframeIndexes, frameIndex);
        if (i < 0) i = Math.Max(~i - 1, 0);
        return i < _keyframeIndexes.Length && _keyframes?.TryRead(i) is { } keyframe
            ? new ScrubFrame(keyframe, _keyframeIndexes[i] == frameIndex)
            : null;
    }

    /// <summary>Prepares the keyframes. Quick: the decoder skips everything else.</summary>
    public async Task BuildKeyframesAsync()
    {
        var store = _keyframes = new JpegStore();
        await RunAsync(KeyframeArguments(_source), store, _cancel.Token);
        if (store.Count != _keyframeIndexes.Length) store.Dispose(); // can't tell which is which
    }

    /// <summary>Prepares every frame, on the GPU if it can. Frames are usable as they arrive.</summary>
    public async Task BuildAsync()
    {
        if (!await TryBuildAsync(useGpu: true) && !await TryBuildAsync(useGpu: false))
            throw new InvalidOperationException($"{Path.GetFileName(_source.FilePath)} can't be prepared for instant scrubbing.");
    }

    internal async Task<bool> TryBuildAsync(bool useGpu)
    {
        var store = new JpegStore();
        _frames?.Dispose();
        _frames = store;
        try
        {
            await RunAsync(FrameArguments(_source, Stride, useGpu), store, _cancel.Token);
        }
        catch (InvalidOperationException) when (useGpu)
        {
            store.Dispose(); // no usable GPU decoder for this clip
            return false;
        }
        // Frames are found by number, so the decoded frames must match the clip's.
        if (store.Count == (_source.Frames.Count + Stride - 1) / Stride) return true;
        store.Dispose();
        return false;
    }

    internal static IReadOnlyList<string> KeyframeArguments(SourceInfo source) =>
        ["-v", "error", "-noautorotate", "-skip_frame", "nokey", "-i", source.FilePath, .. Output(Filters(source, 1, useGpu: false))];

    internal static IReadOnlyList<string> FrameArguments(SourceInfo source, int stride, bool useGpu) => useGpu
        ? ["-v", "error", "-noautorotate", "-hwaccel", "cuda", "-hwaccel_output_format", "cuda", "-i", source.FilePath, .. Output(Filters(source, stride, useGpu))]
        : ["-v", "error", "-noautorotate", "-i", source.FilePath, .. Output(Filters(source, stride, useGpu))];

    private static IEnumerable<string> Output(string filters) =>
        ["-map", "0:v:0", "-an", "-fps_mode", "passthrough", "-vf", filters,
         "-c:v", "mjpeg", "-q:v", "5", "-pix_fmt", "yuvj420p", "-f", "image2pipe", "-"];

    /// <summary>The colour matrix and range are set to what JPEG viewers assume, so colours match the sharp frame.</summary>
    internal static string Filters(SourceInfo source, int stride, bool useGpu)
    {
        var filters = new List<string>();
        if (stride > 1) filters.Add($@"select=not(mod(n\,{stride}))");
        var size = source.Width >= source.Height ? (W: Math.Min(Size, source.Width), H: -2) : (W: -2, H: Math.Min(Size, source.Height));
        if (useGpu)
        {
            // Halving averages neighbouring pixels. The GPU scaler skips pixels when it shrinks further than that, which
            // loses detail (measured), so the bicubic scaler below does the rest.
            var halve = Math.Max(source.Width, source.Height) >= 2 * Size ? "w=iw/2:h=ih/2:interp_algo=bilinear:" : "";
            filters.Add($"scale_cuda={halve}format=yuv420p,hwdownload,format=yuv420p");
        }
        filters.Add($"scale=w={size.W}:h={size.H}:flags=bicubic:out_color_matrix=bt601:out_range=pc");
        // Rotated here, after scaling, because FFmpeg's automatic rotation can't work on GPU frames.
        filters.AddRange(Rotation(source.Rotation));
        return string.Join(",", filters);
    }

    /// <param name="degrees">Counter-clockwise, as FFmpeg reports it.</param>
    private static IEnumerable<string> Rotation(int degrees) => (((degrees % 360) + 360) % 360) switch
    {
        90 => ["transpose=cclock"],
        180 => ["hflip", "vflip"],
        270 => ["transpose=clock"],
        _ => [],
    };

    private async Task RunAsync(IReadOnlyList<string> arguments, JpegStore store, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in arguments) startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo)!;
        LowerPriority(process);
        await using var registration = token.Register(() => ProcessRunner.Kill(process));
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var buffer = new byte[256 * 1024];
        int read;
        while ((read = await process.StandardOutput.BaseStream.ReadAsync(buffer, token)) > 0)
            store.Append(buffer.AsSpan(0, read));
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg couldn't prepare {Path.GetFileName(_source.FilePath)} for scrubbing: {(await errors).Trim()}");
    }

    private static void LowerPriority(Process process)
    {
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal; // playback and editing come first
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already exited, or not allowed; it only affects speed.
        }
    }

    public void Dispose()
    {
        _cancel.Cancel();
        _keyframes?.Dispose();
        _frames?.Dispose();
    }
}

/// <summary>
/// JPEG images in a temp file, readable while more are added. The file is opened with
/// <see cref="FileOptions.DeleteOnClose"/>, so Windows removes it even if the app is killed.
/// </summary>
public sealed class JpegStore : IDisposable
{
    private readonly object _lock = new();
    private readonly List<(long Position, int Length)> _images = new();
    private readonly JpegSplitter _splitter = new();
    private readonly FileStream _file = new(Path.Combine(Path.GetTempPath(), $"videocombiner-scrub-{Guid.NewGuid():N}.tmp"),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    private long _length;
    private bool _disposed;

    public int Count
    {
        get
        {
            lock (_lock) return _images.Count;
        }
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (_disposed) return;
            RandomAccess.Write(_file.SafeFileHandle, data, _length);
            _length += data.Length;
            foreach (var end in _splitter.Append(data))
            {
                var start = _images.Count == 0 ? 0 : _images[^1].Position + _images[^1].Length;
                _images.Add((start, (int)(end - start)));
            }
        }
    }

    public byte[]? TryRead(int index)
    {
        lock (_lock)
        {
            if (_disposed || index < 0 || index >= _images.Count) return null;
            var (position, length) = _images[index];
            var bytes = new byte[length];
            return RandomAccess.Read(_file.SafeFileHandle, bytes, position) == length ? bytes : null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _file.Dispose();
        }
    }
}

/// <summary>
/// Finds where each JPEG ends in a stream of them. Inside a JPEG's image data FFmpeg writes 0xFF as <c>FF 00</c>, so
/// the end marker <c>FF D9</c> can't occur there.
/// </summary>
public sealed class JpegSplitter
{
    private long _position;
    private bool _afterFf;

    /// <summary>Positions (from the start of the stream) just after each image that ends in this data.</summary>
    public IReadOnlyList<long> Append(ReadOnlySpan<byte> data)
    {
        var ends = new List<long>();
        for (var i = 0; i < data.Length; i++)
        {
            if (_afterFf && data[i] == 0xD9) ends.Add(_position + i + 1);
            _afterFf = data[i] == 0xFF;
        }
        _position += data.Length;
        return ends;
    }
}
