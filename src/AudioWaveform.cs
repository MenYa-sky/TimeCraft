using System.Runtime.InteropServices;

namespace TimeCraft;

internal readonly record struct AudioWaveBucket(int StartFrame, int EndFrame, double Min, double Max);
internal readonly record struct AudioBeat(int SourceFrame, int TimelineFrame, float Strength);

internal readonly record struct AudioFrameWindow(int TimelineStart, int TimelineEnd, int SourceStart)
{
    public int Count => TimelineEnd - TimelineStart;
    public int SourceEnd => SourceStart + Count;

    public static AudioFrameWindow Intersect(MusicTrack track, int start, int end)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        int first = Math.Max(track.Start, start);
        long last = Math.Min((long)track.Start + track.Length, end);
        if (first >= last)
            return default;
        int source = checked(track.Offset + (first - track.Start));
        _ = checked(source + ((int)last - first));
        return new(first, (int)last, source);
    }
}

internal sealed class AudioAnalysisResult(AudioSource source, int sourceStart, AudioWaveFrame[] frames,
    DetectedBeat[] beats, double? beatsPerMinute)
{
    internal AudioSource Source => source;
    internal int SourceStart => sourceStart;
    internal int SourceEnd => sourceStart + frames.Length;

    // Approximate tempo of the analysed source interval.
    public double? BeatsPerMinute => beatsPerMinute;

    internal bool Matches(MusicTrack track) => track.Size == source.Size && track.Modified == source.Modified &&
        string.Equals(Path.GetFullPath(track.Path), source.Path, StringComparison.Ordinal);

    public bool Covers(MusicTrack track, int visibleStart, int visibleEnd)
    {
        if (!Matches(track))
            return false;
        var window = AudioFrameWindow.Intersect(track, visibleStart, visibleEnd);
        return window.Count == 0 || window.SourceStart >= SourceStart && window.SourceEnd <= SourceEnd;
    }

    public bool IsCurrent(MusicTrack track)
    {
        try
        {
            if (!Matches(track))
                return false;
            using var current = AudioSource.Open(track, out var observed);
            return source == observed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    AudioFrameWindow Available(MusicTrack track, int start, int end)
    {
        if (!Matches(track))
            return default;
        var range = AudioFrameWindow.Intersect(track, start, end);
        int first = Math.Max(range.SourceStart, SourceStart);
        int last = Math.Min(range.SourceEnd, SourceEnd);
        return first < last
            ? new(range.TimelineStart + (first - range.SourceStart),
                range.TimelineStart + (last - range.SourceStart), first)
            : default;
    }

    public AudioWaveBucket[] Waveform(MusicTrack track, int visibleStart, int visibleEnd, int maxColumns)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxColumns);
        var range = Available(track, visibleStart, visibleEnd);
        if (range.Count == 0)
            return [];
        int count = Math.Min(range.Count, Math.Min(maxColumns, 4096));
        var buckets = new AudioWaveBucket[count];
        int first = 0;
        for (int column = 0; column < count; column++)
        {
            int last = (int)((long)(column + 1) * range.Count / count);
            double min = 0, max = 0;
            if (!track.Muted)
            {
                for (int i = first; i < last; i++)
                {
                    var wave = frames[range.SourceStart + i - SourceStart];
                    int local = range.TimelineStart + i - track.Start;
                    double gain = SoundMix.Level(track, local);
                    double slope = (SoundMix.Level(track, local + 1) - gain) / SoundMix.SamplesPerFrame;
                    min = Math.Min(min, wave.Min * (gain + slope * wave.MinAt));
                    max = Math.Max(max, wave.Max * (gain + slope * wave.MaxAt));
                }
            }
            buckets[column] = new(range.TimelineStart + first, range.TimelineStart + last, min, max);
            first = last;
        }
        return buckets;
    }

    internal static bool Audible(MusicTrack track, int local) => !track.Muted &&
        (SoundMix.Level(track, local) > 0 || SoundMix.Level(track, local + 1) > 0);

    int FirstBeat(int sourceFrame)
    {
        int first = 0, end = beats.Length;
        while (first < end)
        {
            int mid = first + (end - first) / 2;
            if (beats[mid].Frame < sourceFrame)
                first = mid + 1;
            else
                end = mid;
        }
        return first;
    }

    internal bool HasBeat(int sourceFrame)
    {
        int index = FirstBeat(sourceFrame);
        return index < beats.Length && beats[index].Frame == sourceFrame;
    }

    public AudioBeat[] Beats(MusicTrack track, int visibleStart, int visibleEnd)
    {
        var range = Available(track, visibleStart, visibleEnd);
        if (range.Count == 0 || track.Muted)
            return [];
        var result = new List<AudioBeat>();
        for (int i = FirstBeat(range.SourceStart); i < beats.Length && beats[i].Frame < range.SourceEnd; i++)
        {
            var beat = beats[i];
            if (Audible(track, beat.Frame - track.Offset))
                result.Add(new(beat.Frame, range.TimelineStart + (beat.Frame - range.SourceStart), beat.Strength));
        }
        return result.ToArray();
    }
}

internal readonly record struct AudioWaveFrame(float Min, float Max, short MinAt, short MaxAt);
internal readonly record struct AudioFrameSlice(AudioWaveFrame Wave, float Low, float Mid, float High);

internal static class AudioPcm
{
    const int Channels = 2;
    const int BytesPerFrame = SoundMix.SamplesPerFrame * Channels * sizeof(float);

    public static async Task<bool> Read(Stream input, AudioFrameSlice[] frames, CancellationToken ct, int? required = null)
    {
        const int FramesPerRead = 6;
        var buffer = new byte[FramesPerRead * BytesPerFrame];
        var analyser = new Analyser();
        for (int start = 0; start < frames.Length; start += FramesPerRead)
        {
            int count = Math.Min(FramesPerRead, frames.Length - start);
            int length = count * BytesPerFrame;
            int bytes = await input.ReadAtLeastAsync(buffer.AsMemory(0, length), length, false, ct)
                .ConfigureAwait(false);
            // The last four frames are right context for peak selection. Only
            // there may EOF precede the requested end of the decoded signal.
            if (bytes != length)
            {
                if (start + bytes / BytesPerFrame < (required ?? frames.Length)) return false;
                count = bytes / BytesPerFrame;
            }
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                frames[start + i] = analyser.Scan(buffer.AsSpan(i * BytesPerFrame, BytesPerFrame));
            }
        }
        if (await input.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
            throw new IOException("配乐解码输出超出请求范围。");
        return true;
    }

    sealed class Analyser
    {
        double leftBass, rightBass, leftBody, rightBody;

        public AudioFrameSlice Scan(ReadOnlySpan<byte> bytes)
        {
            float min = 0, max = 0;
            short minAt = 0, maxAt = 0;
            double low = 0, mid = 0, high = 0;
            var samples = MemoryMarshal.Cast<byte, float>(bytes);
            for (short i = 0; i < SoundMix.SamplesPerFrame; i++)
            {
                float left = samples[i * Channels], right = samples[i * Channels + 1];
                if (!float.IsFinite(left) || !float.IsFinite(right))
                    throw new IOException("配乐含无效采样值。");
                float bottom = Math.Min(left, right), top = Math.Max(left, right);
                if (bottom < min) { min = bottom; minAt = i; }
                if (top > max) { max = top; maxAt = i; }

                // Keep each channel's energy, including when stereo phases oppose.
                leftBass += .02 * (left - leftBass);
                rightBass += .02 * (right - rightBass);
                leftBody += .20 * (left - leftBody);
                rightBody += .20 * (right - rightBody);
                low += Power(leftBass, rightBass);
                mid += Power(leftBody - leftBass, rightBody - rightBass);
                high += Power(left - leftBody, right - rightBody);
            }
            return new(new(min, max, minAt, maxAt), Energy(low), Energy(mid), Energy(high));
        }

        static double Power(double left, double right) => left * left + right * right;
        static float Energy(double sum) =>
            (float)Math.Log(1 + 32 * Math.Sqrt(sum / (SoundMix.SamplesPerFrame * Channels)));
    }
}
