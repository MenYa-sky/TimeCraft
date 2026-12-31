using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TimeCraft;

internal static class AudioAnalysis
{
    public const int MaxWindowFrames = 60 * 60 * SoundMix.FramesPerSecond;
    const int CachedFrames = 2 * MaxWindowFrames;
    const int CachedRanges = 8;
    const int LeadingContext = 34, TrailingContext = 4;
    static readonly SemaphoreSlim decoders = new(2);
    static readonly LinkedList<AudioAnalysisResult> cache = new();

    public static Task<AudioAnalysisResult> AnalyzeAsync(MusicTrack track, int visibleStart,
        int visibleEnd, CancellationToken ct) =>
        Task.Run(() => Analyze(track, visibleStart, visibleEnd, ct), ct);

    static async Task<AudioAnalysisResult> Analyze(MusicTrack track, int visibleStart, int visibleEnd,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SoundMix.CheckSettings(track);
        var window = AudioFrameWindow.Intersect(track, visibleStart, visibleEnd);
        if (window.Count > MaxWindowFrames)
            throw new IOException("单次配乐分析最多覆盖一小时，请缩小时间线范围。");

        await decoders.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var input = AudioSource.Open(track, out var source);
            ct.ThrowIfCancellationRequested();
            if (window.Count == 0)
                return new(source, 0, [], [], null);

            if (source.CanReuse && FindCached(source, window.SourceStart, window.SourceEnd) is { } ready)
                return ready;

            int decodeStart = Math.Max(0, window.SourceStart - LeadingContext);
            var slices = await Decode(source.Path, decodeStart, window.SourceEnd, ct).ConfigureAwait(false);
            var beats = BeatDetector.Find(slices, decodeStart, window.SourceStart, ct, window.SourceEnd);
            var frames = new AudioWaveFrame[window.Count];
            for (int i = 0; i < frames.Length; i++)
                frames[i] = slices[window.SourceStart - decodeStart + i].Wave;
            var result = new AudioAnalysisResult(source, window.SourceStart, frames, beats,
                BeatDetector.EstimateTempo(beats, ct));

            // Check the open file and the path again before retaining a result.
            using var current = AudioSource.Open(track, out var observed);
            if (observed != source || AudioSource.Read(source.Path, input) != source)
                throw new IOException($"配乐在分析期间变更，请重新导入：{Path.GetFileName(source.Path)}");
            ct.ThrowIfCancellationRequested();
            if (source.CanReuse)
                Store(result);
            return result;
        }
        finally
        {
            decoders.Release();
        }
    }

    static AudioAnalysisResult? FindCached(AudioSource source, int start, int end)
    {
        lock (cache)
        {
            for (var node = cache.First; node != null; node = node.Next)
            {
                var item = node.Value;
                if (item.Source != source || item.SourceStart > start || item.SourceEnd < end)
                    continue;
                cache.Remove(node);
                cache.AddFirst(node);
                return item;
            }
        }
        return null;
    }

    static void Store(AudioAnalysisResult result)
    {
        lock (cache)
        {
            cache.AddFirst(result);
            int retained = cache.Sum(item => item.SourceEnd - item.SourceStart);
            while (cache.Count > CachedRanges || retained > CachedFrames)
            {
                var oldest = cache.Last!.Value;
                retained -= oldest.SourceEnd - oldest.SourceStart;
                cache.RemoveLast();
            }
        }
    }

    static async Task<AudioFrameSlice[]> Decode(string path, int first, int end, CancellationToken ct)
    {
        var start = new ProcessStartInfo(VideoExport.Encoder)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment.Remove("FFREPORT");
        foreach (string arg in new[] { "-hide_banner", "-nostdin", "-nostats", "-v", "error", "-xerror",
            "-filter_threads", "1", "-threads", "1" })
            start.ArgumentList.Add(arg);
        SoundMix.AddInput(start.ArgumentList, path);
        int through = (int)Math.Min(int.MaxValue, (long)end + TrailingContext);
        string trim = $"atrim=start_sample={SoundMix.Samples(first)}:end_sample={SoundMix.Samples(through)}";
        foreach (string arg in new[] { "-map", "0:a:0", "-af", $"{SoundMix.Stereo},{trim},{SoundMix.SampleClock}",
            "-c:a", "pcm_f32le", "-f", "f32le", "pipe:1" })
            start.ArgumentList.Add(arg);

        using var group = new RenderGroup();
        using var process = Process.Start(start) ?? throw new IOException("无法启动配乐分析。");
        try { group.Attach(process); }
        catch when (!process.HasExited) { process.Kill(true); throw; }
        catch when (process.HasExited) { }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var stop = timeout.Token.Register(group.Dispose);
        var errors = ReadErrors(process.StandardError);
        try
        {
            var frames = new AudioFrameSlice[through - first];
            bool complete = await AudioPcm.Read(process.StandardOutput.BaseStream, frames, timeout.Token, end - first)
                .ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string detail = await errors.ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new IOException($"无法分析配乐：{Path.GetFileName(path)}。{detail}");
            if (!complete)
                throw new IOException($"配乐解码范围与剪辑帧数不一致：{Path.GetFileName(path)}。");
            return frames;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"分析配乐超时：{Path.GetFileName(path)}");
        }
        finally
        {
            group.Dispose();
            await process.WaitForExitAsync().ConfigureAwait(false);
            await errors.ConfigureAwait(false);
        }
    }

    static async Task<string> ReadErrors(StreamReader reader)
    {
        var detail = new StringBuilder();
        var buffer = new char[1024];
        int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            detail.Append(buffer, 0, Math.Min(count, 4096 - detail.Length));
        return detail.ToString().Trim();
    }

    public static bool TrySnapFrame(MusicTrack track, AudioAnalysisResult analysis, int cursor,
        int visibleStart, int visibleEnd, int radiusFrames, out int frame)
    {
        frame = cursor;
        if (radiusFrames < 0 || cursor < visibleStart || cursor >= visibleEnd)
            return false;
        int first = (int)Math.Max(visibleStart, (long)cursor - radiusFrames);
        int end = (int)Math.Min(visibleEnd, (long)cursor + radiusFrames + 1);
        var beats = analysis.Beats(track, first, end);
        long distance = (long)radiusFrames + 1;
        foreach (var beat in beats)
        {
            long candidate = Math.Abs((long)beat.TimelineFrame - cursor);
            if (candidate >= distance)
                continue;
            frame = beat.TimelineFrame;
            distance = candidate;
        }
        return distance <= radiusFrames;
    }

    public static bool TryAlignTrackToFrame(MusicTrack track, AudioAnalysisResult analysis, int sourceBeatFrame,
        int cursor, int totalFrames, out MusicTrack aligned)
    {
        aligned = track;
        long local = (long)sourceBeatFrame - track.Offset;
        if (!analysis.Matches(track) || cursor < 0 || cursor >= totalFrames ||
            local < 0 || local >= track.Length || (long)track.Start + local >= totalFrames ||
            !analysis.HasBeat(sourceBeatFrame) || !AudioAnalysisResult.Audible(track, (int)local))
            return false;
        long start = cursor - local;
        if (start < 0 || start + track.Length > int.MaxValue)
            return false;
        aligned = track with { Start = (int)start };
        return true;
    }
}

internal readonly record struct AudioSource(string Path, long Size, long Modified,
    long ChangeTime, ulong Volume, ulong IdLow, ulong IdHigh)
{
    // If a volume cannot report a stable identity, analyse without sharing its results.
    public bool CanReuse => ChangeTime > 0 && (IdLow != 0 || IdHigh != 0);

    [StructLayout(LayoutKind.Sequential)]
    struct FileTimes
    {
        public long Created, Accessed, Written, Changed;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileId
    {
        public ulong Volume, Low, High;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    static extern bool GetTimes(SafeFileHandle file, int infoClass, out FileTimes data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    static extern bool GetId(SafeFileHandle file, int infoClass, out FileId data, uint size);

    public static FileStream Open(MusicTrack track, out AudioSource source)
    {
        var info = SoundMix.CheckTrack(track);
        var file = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            source = Read(info.FullName, file);
            if (source.Size != track.Size || source.Modified != track.Modified)
                throw new IOException($"配乐文件已变更，请重新导入：{info.Name}");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public static AudioSource Read(string path, FileStream file)
    {
        const int FileBasicInfo = 0;
        const int FileIdInfo = 18;
        var handle = file.SafeFileHandle;
        bool timed = GetTimes(handle, FileBasicInfo, out var times, (uint)Marshal.SizeOf<FileTimes>());
        bool identified = GetId(handle, FileIdInfo, out var id, (uint)Marshal.SizeOf<FileId>());
        return new(path, file.Length, File.GetLastWriteTimeUtc(handle).Ticks, timed ? times.Changed : 0,
            identified ? id.Volume : 0, identified ? id.Low : 0, identified ? id.High : 0);
    }
}
