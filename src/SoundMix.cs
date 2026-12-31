using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace TimeCraft;

internal sealed class SoundMix : IDisposable
{
    internal const int FramesPerSecond = 30;
    internal const int SampleRate = 48000;
    internal const int SamplesPerFrame = SampleRate / FramesPerSecond;
    internal const string Stereo = "aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo";
    internal const string SampleClock = "asettb=1/48000,asetpts=N";
    static readonly ConcurrentDictionary<string, (AudioSource Source, int Frames)> durations =
        new(StringComparer.OrdinalIgnoreCase);
    readonly List<PreviewTrack> players = [];
    bool disposed;

    public Action<string>? Error { get; set; }

    static string Number(double value) => value.ToString("G17", CultureInfo.InvariantCulture);
    internal static string Samples(long frames) => (frames * SamplesPerFrame).ToString(CultureInfo.InvariantCulture);
    static TimeSpan Time(long frames) => TimeSpan.FromTicks(frames * TimeSpan.TicksPerSecond / FramesPerSecond);

    static (string Format, string Mime) AudioType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".wav" => ("wav", "audio/wav"),
        ".mp3" => ("mp3", "audio/mpeg"),
        ".m4a" => ("mov", "audio/mp4"),
        ".flac" => ("flac", "audio/flac"),
        _ => throw new IOException("配乐仅支持 WAV、MP3、M4A 和 FLAC。")
    };

    static FileInfo LocalFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] is not ('\\' or '/') || path.AsSpan(2).Contains(':'))
            throw new IOException("请选择本地驱动器中的绝对音频路径。");
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full)!;
        if (new DriveInfo(root).DriveType == DriveType.Network)
            throw new IOException("配乐文件必须位于本地驱动器。");
        _ = AudioType(full);
        // Reject filesystem redirects before following a path component.
        string current = root;
        foreach (string part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("请使用配乐文件的本地实际路径。");
        }
        var file = new FileInfo(full);
        if (!file.Exists)
            throw new IOException($"找不到配乐文件：{file.Name}");
        return file;
    }

    internal static FileInfo CheckTrack(MusicTrack track)
    {
        var file = LocalFile(track.Path);
        if (file.Length != track.Size || file.LastWriteTimeUtc.Ticks != track.Modified)
            throw new IOException($"配乐文件已变更，请重新导入：{file.Name}");
        return file;
    }

    internal static void CheckSettings(MusicTrack track)
    {
        static bool ValidGain(double gain) => double.IsFinite(gain) && gain is >= 0 and <= 2;
        if (track.Start < 0 || track.Offset < 0 || track.Length < 1 || !ValidGain(track.Gain) ||
            track.Keys is null || track.Keys.Length > 32)
            throw new IOException($"配乐设置超出范围：{Path.GetFileName(track.Path)}");
        int previous = -1;
        foreach (var key in track.Keys)
        {
            if (key.Frame <= previous || key.Frame >= track.Length || !ValidGain(key.Gain))
                throw new IOException($"配乐音量关键帧不合法：{Path.GetFileName(track.Path)}");
            previous = key.Frame;
        }
    }

    internal static void AddInput(ICollection<string> args, string path)
    {
        string format = AudioType(path).Format;
        foreach (string arg in new[] { "-protocol_whitelist", "file", "-f", format })
            args.Add(arg);
        if (format == "mov")
        {
            args.Add("-enable_drefs");
            args.Add("0");
            args.Add("-use_absolute_path");
            args.Add("0");
        }
        args.Add("-i");
        args.Add(path);
    }

    public static Task<int> Duration(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Duration(LocalFile(path), ct);
    }

    static async Task<int> Duration(FileInfo file, CancellationToken ct)
    {
        long size = file.Length;
        long modified = file.LastWriteTimeUtc.Ticks;
        using var fileLock = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        var identity = AudioSource.Read(file.FullName, fileLock);
        if (identity.Size != size || identity.Modified != modified)
            throw new IOException($"配乐已变化：{file.Name}");
        if (identity.CanReuse && durations.TryGetValue(file.FullName, out var cached) && cached.Source == identity)
            return cached.Frames;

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
            "-stats_period", "3600", "-progress", "pipe:1" })
            start.ArgumentList.Add(arg);
        AddInput(start.ArgumentList, file.FullName);
        foreach (string arg in new[] { "-map", "0:a:0", "-af", Stereo + "," + SampleClock,
            "-c:a", "pcm_f32le", "-f", "null", "-" })
            start.ArgumentList.Add(arg);

        using var group = new RenderGroup();
        using var process = Process.Start(start) ?? throw new IOException("无法启动配乐检查。");
        try { group.Attach(process); }
        catch when (!process.HasExited) { process.Kill(true); throw; }
        catch when (process.HasExited) { }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var stop = timeout.Token.Register(group.Dispose);
        var progress = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        string output = await progress.ConfigureAwait(false);
        string detail = (await errors.ConfigureAwait(false)).Trim();
        ct.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested)
            throw new TimeoutException($"检查配乐时长超时：{file.Name}");
        if (process.ExitCode != 0)
            throw new IOException($"无法读取配乐：{file.Name}。{detail}");

        long microseconds = 0;
        foreach (string line in output.Split('\n'))
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out long us))
                microseconds = Math.Max(microseconds, us);
        // FFmpeg rounds progress timestamps to microseconds. Recover the sample
        // count before flooring so complete video frames always remain usable.
        double frames = Math.Floor(Math.Round(microseconds * (SampleRate / 1_000_000.0)) / SamplesPerFrame);
        if (frames is < 1 or > int.MaxValue)
            throw new IOException($"配乐没有可用的完整帧或时长超出范围：{file.Name}");
        file.Refresh();
        if (!file.Exists || file.Length != size || file.LastWriteTimeUtc.Ticks != modified)
            throw new IOException($"配乐在读取期间变更，请重新导入：{file.Name}");
        if (durations.Count >= 64)
            durations.Clear();
        if (identity != AudioSource.Read(file.FullName, fileLock))
            throw new IOException($"配乐在读取期间变更：{file.Name}");
        if (identity.CanReuse) durations[file.FullName] = (identity, (int)frames);
        return (int)frames;
    }

    public static double Level(MusicTrack track, int local)
    {
        var keys = track.Keys;
        if (keys.Length == 0)
            return track.Gain;
        if (local <= keys[0].Frame)
            return keys[0].Gain;
        for (int i = 1; i < keys.Length; i++)
        {
            var right = keys[i];
            if (local > right.Frame)
                continue;
            var left = keys[i - 1];
            double fraction = (double)(local - left.Frame) / (right.Frame - left.Frame);
            return left.Gain + fraction * (right.Gain - left.Gain);
        }
        return keys[^1].Gain;
    }

    static string GainFilter(MusicTrack track)
    {
        var keys = track.Keys;
        if (keys.Length < 2)
            return "volume=" + Number(Level(track, 0));

        // Each interval contributes its signed gain change, limited to that
        // interval. n is the zero-based sample after trimming the source.
        var expression = new StringBuilder(Number(keys[0].Gain));
        for (int i = 1; i < keys.Length; i++)
        {
            double delta = keys[i].Gain - keys[i - 1].Gain;
            if (delta == 0)
                continue;
            expression.Append(delta < 0 ? '-' : '+').Append(Number(Math.Abs(delta)))
                .Append("*clip((n-").Append(Samples(keys[i - 1].Frame)).Append(")/")
                .Append(Samples(keys[i].Frame - keys[i - 1].Frame)).Append(",0,1)");
        }
        return $"aeval='val(ch)*({expression})':c=stereo";
    }

    public static bool AddInputs(ProcessStartInfo start, MusicTrack[] tracks, int total, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (tracks.Length > 8 || (tracks.Length > 0 && total < 1))
            throw new IOException("配乐轨道数量或视频时长超出范围。");
        var args = new List<string>();
        var graph = new StringBuilder();
        var mixInputs = new StringBuilder();
        int input = 0;
        foreach (var track in tracks)
        {
            CheckSettings(track);
            ct.ThrowIfCancellationRequested();
            var file = CheckTrack(track);
            int available = Duration(file, ct).GetAwaiter().GetResult();
            if ((long)track.Offset + track.Length > available)
                throw new IOException($"配乐片段超出文件时长：{file.Name}");
            if (track.Muted || track.Start >= total)
                continue;
            int length = Math.Min(track.Length, total - track.Start);
            if (Level(track, 0) == 0 && Level(track, length) == 0 &&
                !track.Keys.Any(key => key.Frame < length && key.Gain > 0))
                continue;

            AddInput(args, file.FullName);
            input++;
            string index = input.ToString(CultureInfo.InvariantCulture);
            string label = $"[music{index}]";
            graph.Append($"[{index}:a:0]{Stereo},atrim=start_sample={Samples(track.Offset)}:")
                .Append($"end_sample={Samples((long)track.Offset + length)},{SampleClock},{GainFilter(track)}");
            if (track.Start > 0)
                graph.Append($",adelay={Samples(track.Start)}S:all=1");
            graph.Append(label).Append(';');
            mixInputs.Append(label);
        }
        if (input == 0)
            return false;

        string totalSamples = Samples(total);
        string count = input.ToString(CultureInfo.InvariantCulture);
        graph.Append(mixInputs).Append($"amix=inputs={count}:normalize=0:dropout_transition=0,")
            .Append("alimiter=limit=0.95:level=0:latency=1,")
            .Append($"apad=whole_len={totalSamples},atrim=end_sample={totalSamples},{SampleClock},aformat=sample_fmts=fltp:channel_layouts=stereo[mix]");
        args.Add("-filter_complex");
        args.Add(graph.ToString());
        // Leave space for the caller's output options and path under the
        // Windows CreateProcess limit of 32767 UTF-16 characters.
        static long ArgumentSize(string arg) => (long)arg.Length + arg.Count(ch => ch is '"' or '\\') + 3;
        long commandLength = ArgumentSize(start.FileName) + start.ArgumentList.Sum(ArgumentSize) + args.Sum(ArgumentSize);
        if (commandLength > 30_000)
            throw new IOException("配乐编码命令超出 Windows 长度限制，请缩短配乐路径或减少音量关键帧。");
        ct.ThrowIfCancellationRequested();
        foreach (string arg in args)
            start.ArgumentList.Add(arg);
        return true;
    }

    public void Prepare(MusicTrack[] tracks, int start)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Clear();
        if (tracks.Length > 8)
            throw new IOException("配乐轨道最多支持 8 条。");
        foreach (var track in tracks)
        {
            if (track.Muted || (long)track.Start + track.Length <= start)
                continue;
            try
            {
                CheckSettings(track);
                var file = CheckTrack(track);
                players.Add(new PreviewTrack(track, file, AudioType(file.FullName).Mime,
                    message => Error?.Invoke(message)));
            }
            catch (Exception ex)
            {
                Error?.Invoke($"无法预览配乐 {Path.GetFileName(track.Path)}：{ex.Message}");
            }
        }
    }

    public void Pause()
    {
        if (!disposed)
            foreach (var player in players)
                player.Pause();
    }

    public void Sync(int position)
    {
        if (disposed)
            return;
        double gainSum = 0;
        foreach (var player in players)
            gainSum += player.GainAt(position);
        double scale = 1 / Math.Max(1, gainSum);
        foreach (var player in players)
            player.Sync(position, scale);
    }

    void Clear()
    {
        foreach (var player in players)
            player.Dispose();
        players.Clear();
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        Clear();
    }

    sealed class PreviewTrack : IDisposable
    {
        readonly MusicTrack track;
        readonly Action<string> error;
        readonly string name;
        readonly MediaPlayer player;
        readonly FileStream file;
        IRandomAccessStream? stream;
        MediaSource? source;
        volatile bool opened;
        int stopped;
        int failed;
        bool running;

        public PreviewTrack(MusicTrack track, FileInfo info, string mime, Action<string> error)
        {
            this.track = track;
            this.error = error;
            name = info.Name;
            player = new MediaPlayer();
            try
            {
                player.AutoPlay = false;
                player.Volume = 0;
                player.CommandManager.IsEnabled = false;
                file = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                stream = file.AsRandomAccessStream();
                source = MediaSource.CreateFromStream(stream, mime);
                player.MediaOpened += Opened;
                player.MediaFailed += Failed;
                player.Source = source;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        void Opened(MediaPlayer sender, object args) => opened = true;

        void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => MarkFailed(args.ErrorMessage);

        void MarkFailed(string message)
        {
            if (Volatile.Read(ref stopped) == 0 && Interlocked.Exchange(ref failed, 1) == 0)
                error($"无法预览配乐 {name}：{message}");
        }

        bool InRange(int position) => position >= track.Start && (long)position - track.Start < track.Length;

        public double GainAt(int position) => opened && Volatile.Read(ref failed) == 0 && InRange(position)
            ? Level(track, position - track.Start) : 0;

        public void Pause()
        {
            if (!running) return;
            running = false;
            try { player.Volume = 0; player.Pause(); }
            catch (Exception ex) { MarkFailed(ex.Message); }
        }

        public void Sync(int position, double scale)
        {
            try
            {
                if (!InRange(position) || Volatile.Read(ref failed) != 0)
                {
                    Pause();
                    return;
                }
                if (!opened)
                    return;

                int local = position - track.Start;
                var session = player.PlaybackSession;
                var target = Time((long)track.Offset + local);
                var drift = session.Position - target;
                if (session.CanSeek && (!running || drift.Duration() > TimeSpan.FromMilliseconds(120)))
                    session.Position = target;
                player.Volume = Math.Clamp(Level(track, local) * scale, 0, 1);
                if (!running)
                {
                    player.Play();
                    running = true;
                }
            }
            catch (Exception ex)
            {
                MarkFailed(ex.Message);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref stopped, 1) != 0)
                return;
            player.MediaOpened -= Opened;
            player.MediaFailed -= Failed;
            try { player.Dispose(); }
            finally
            {
                try { source?.Dispose(); }
                finally
                {
                    try { stream?.Dispose(); }
                    finally { file?.Dispose(); }
                }
            }
        }
    }
}
