using System.Diagnostics;

namespace TimeCraft;

internal static class AudioCheck
{
    public static async Task RunAsync(string folder, Action<bool, string> check, CancellationToken ct)
    {
        string root = Path.Combine(folder, $"audio75-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "节拍 [A] & 100%.wav");
        WriteWave(path, 125, 15, 10);
        var track = Track(path, 20, 7, 95);
        var result = await AudioAnalysis.AnalyzeAsync(track, 0, 150, ct);
        var full = result.Beats(track, 0, 150);
        check(full.Select(beat => beat.SourceFrame).SequenceEqual(new[] { 10, 25, 40, 55, 70, 85, 100 }),
            "audio75: 120 BPM stereo pulses remain ordered and frame-accurate");
        check(result.BeatsPerMinute == 120 && result.IsCurrent(track), "audio75: tempo and file identity");
        var visible = result.Beats(track, 30, 68);
        check(visible.Select(beat => beat.TimelineFrame).SequenceEqual(new[] { 38, 53 }),
            "audio75: offset, trim and exclusive visible end");
        check(AudioAnalysis.TrySnapFrame(track, result, 60, 0, 150, 7, out int frame) && frame == 53 &&
            !AudioAnalysis.TrySnapFrame(track, result, 60, 0, 150, 6, out _),
            "audio75: bounded cursor snap");
        check(AudioAnalysis.TryAlignTrackToFrame(track, result, 40, 80, 150, out var aligned) &&
            (aligned with { Start = track.Start }) == track && aligned.Start == 47 &&
            result.Beats(aligned, 0, 150).Any(beat => beat.SourceFrame == 40 && beat.TimelineFrame == 80) &&
            !AudioAnalysis.TryAlignTrackToFrame(track, result, 40, 30, 150, out _) &&
            !AudioAnalysis.TryAlignTrackToFrame(track, result, 41, 80, 150, out _),
            "audio75: exact track shift preserves trim and rejects invalid results");

        var wave = result.Waveform(track, 23, 24, 1)[0];
        var silent = result.Waveform(track, 24, 25, 1)[0];
        var quiet = result.Waveform(track with { Gain = .5 }, 23, 24, 1)[0];
        check(wave is { StartFrame: 23, EndFrame: 24, Max: > .65, Min: < -.65 } &&
            silent.Max == 0 && silent.Min == 0 && Math.Abs(quiet.Max / wave.Max - .5) < 1e-6,
            "audio75: stereo peaks, intervening silence and base gain");
        var keyed = track with { Gain = 2, Keys = [new(0, 0), new(6, 1)] };
        double keyedPeak = result.Waveform(keyed, 23, 24, 1)[0].Max;
        check(keyedPeak > wave.Max * .5 && keyedPeak < wave.Max * .67,
            "audio75: keyed waveform follows the within-frame gain ramp");
        var muted = track with { Muted = true };
        check(result.Waveform(muted, 20, 100, 3).All(bucket => bucket is { Min: 0, Max: 0 }) &&
            result.Beats(muted, 0, 150).Length == 0 &&
            result.Beats(track with { Gain = 0 }, 0, 150).Length == 0,
            "audio75: muted and zero-gain content is excluded from beat snapping");
        var buckets = result.Waveform(track, 19, 50, 7);
        check(buckets.Length == 7 && buckets[0].StartFrame == 20 && buckets[^1].EndFrame == 50 &&
            buckets.Zip(buckets.Skip(1)).All(pair => pair.First.EndFrame == pair.Second.StartFrame) &&
            buckets.Max(bucket => bucket.Max) >= wave.Max,
            "audio75: reduction covers exact frames and keeps transient peaks");

        var subset = await AudioAnalysis.AnalyzeAsync(aligned, 60, 80, ct);
        check(subset.Covers(aligned, 60, 80) && (!result.Source.CanReuse || ReferenceEquals(result, subset)),
            "audio75: moving the track can reuse unchanged source analysis");
        var narrow = await AudioAnalysis.AnalyzeAsync(track with { Offset = 0, Length = 8 }, 20, 28, ct);
        check(narrow.Covers(track with { Offset = 0, Length = 8 }, 20, 28) && !narrow.Covers(track, 0, 150) &&
            narrow.Waveform(track, 0, 150, 100).Length == 1,
            "audio75: cache cannot claim analysis outside its decoded source range");

        string constant = Path.Combine(root, "steady.wav");
        WriteWave(constant, 120, 0, 0);
        var steady = Track(constant, 0, 0, 120);
        var steadyResult = await AudioAnalysis.AnalyzeAsync(steady, 0, 120, ct);
        check(steadyResult.Beats(steady, 0, 120).Length == 0 && steadyResult.BeatsPerMinute == null,
            "audio75: steady tone creates no repeated false beats");

        foreach (var format in new[] { ("flac", "flac"), ("m4a", "aac"), ("mp3", "libmp3lame") })
        {
            string converted = Path.Combine(root, $"converted.{format.Item1}");
            await Convert(path, converted, format.Item2, ct);
            int length = await SoundMix.Duration(converted, ct);
            var other = Track(converted, 0, 0, Math.Min(length, 120));
            var decoded = await AudioAnalysis.AnalyzeAsync(other, 0, 120, ct);
            var hits = decoded.Beats(other, 0, 120);
            check(hits.Length >= 6 && full.All(expected => hits.Any(actual =>
                Math.Abs(actual.SourceFrame - expected.SourceFrame) <= 1)),
                $"audio75: {format.Item1} decoding preserves pulse locations");
        }

        check(await Rejected<IOException>(() => AudioAnalysis.AnalyzeAsync(
            Track(path, 0, 120, 12), 0, 12, ct)),
            "audio75: truncated audio is detected");
        check(await Rejected<IOException>(() => AudioAnalysis.AnalyzeAsync(
            track with { Path = "https://invalid.example/音轨.wav" }, 0, 150, ct)),
            "audio75: nonlocal input rejected before decoding");

        string changed = Path.Combine(root, "replacement.wav");
        WriteWave(changed, 125, 18, 12);
        File.SetLastWriteTimeUtc(changed, new DateTime(track.Modified, DateTimeKind.Utc));
        File.Move(path, Path.Combine(root, "original.wav"));
        File.Move(changed, path);
        check(new FileInfo(path).Length == track.Size && File.GetLastWriteTimeUtc(path).Ticks == track.Modified &&
            !result.IsCurrent(track), "audio75: same-metadata file replacement invalidates old analysis");
        var refreshed = await AudioAnalysis.AnalyzeAsync(track, 0, 150, ct);
        check(!ReferenceEquals(result, refreshed) && refreshed.IsCurrent(track) &&
            refreshed.Beats(track, 0, 150).Any(beat => beat.SourceFrame == 12) &&
            refreshed.Beats(track, 0, 150).All(beat => beat.SourceFrame != 10),
            "audio75: fresh analysis reads the replacement and refuses old markers");
        check(AudioAnalysis.TrySnapFrame(track, refreshed, 34, 0, 150, 9, out int tie) && tie == 25,
            "audio75: equal distances choose the earlier beat");

        // Retain the file ID and restore the user-facing modification time.
        using (var changedInPlace = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            const int StereoFrameBytes = SoundMix.SamplesPerFrame * 2 * sizeof(short);
            changedInPlace.Position = 44L + 12 * StereoFrameBytes;
            changedInPlace.Write(new byte[StereoFrameBytes]);
        }
        File.SetLastWriteTimeUtc(path, new DateTime(track.Modified, DateTimeKind.Utc));
        var rewritten = await AudioAnalysis.AnalyzeAsync(track, 0, 150, ct);
        check(!refreshed.IsCurrent(track) && rewritten.IsCurrent(track) &&
            rewritten.Beats(track, 0, 150).All(beat => beat.SourceFrame != 12),
            "audio75: in-place edit invalidates analysis even after restoring the modification time");

        string longWave = Path.Combine(root, "cancellation.wav");
        WriteWave(longWave, SoundMix.FramesPerSecond * 55, 1, -1);
        var longTrack = Track(longWave, 0, 0, SoundMix.FramesPerSecond * 55);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(45));
        check(await Rejected<OperationCanceledException>(() =>
            AudioAnalysis.AnalyzeAsync(longTrack, 0, longTrack.Length, cancel.Token)),
            "audio75: decoding responds to cancellation");
        ct.ThrowIfCancellationRequested();
        var afterCancel = await AudioAnalysis.AnalyzeAsync(longTrack, 0, 8, ct);
        check(afterCancel.Covers(longTrack, 0, 8) && !afterCancel.Covers(longTrack, 0, longTrack.Length),
            "audio75: cancellation leaves no partial result in cache and releases decoder");
    }

    static async Task<bool> Rejected<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return true; }
        return false;
    }

    static MusicTrack Track(string path, int start, int offset, int length)
    {
        var info = new FileInfo(path);
        return new(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks, start, offset, length, 1, false, []);
    }

    internal static void WriteWave(string path, int frames, int period, int phase)
    {
        using var writer = new BinaryWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write));
        const short Channels = 2;
        const int SampleBytes = Channels * sizeof(short);
        int samples = frames * SoundMix.SamplesPerFrame;
        writer.Write("RIFF"u8);
        writer.Write(36 + samples * SampleBytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(Channels);
        writer.Write(SoundMix.SampleRate);
        writer.Write(SoundMix.SampleRate * SampleBytes);
        writer.Write((short)SampleBytes);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples * SampleBytes);
        if (phase < 0)
        {
            writer.BaseStream.SetLength(44L + samples * SampleBytes);
            return;
        }
        for (int i = 0; i < samples; i++)
        {
            int frame = i / SoundMix.SamplesPerFrame;
            double seconds = (double)(i % SoundMix.SamplesPerFrame) / SoundMix.SampleRate;
            double envelope = period == 0 ? .7 : frame >= phase && (frame - phase) % period == 0
                ? .86 * Math.Exp(-11 * seconds)
                : 0;
            short signal = (short)(short.MaxValue * envelope * Math.Sin(2 * Math.PI * 240 * seconds));
            writer.Write(signal);
            writer.Write((short)-signal);
        }
    }

    static async Task Convert(string input, string output, string codec, CancellationToken ct)
    {
        var start = new ProcessStartInfo(VideoExport.Encoder)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        start.Environment.Remove("FFREPORT");
        foreach (string option in new[] { "-v", "error", "-nostdin", "-n" })
            start.ArgumentList.Add(option);
        SoundMix.AddInput(start.ArgumentList, input);
        foreach (string option in new[] { "-map", "0:a:0", "-c:a", codec, output })
            start.ArgumentList.Add(option);
        using var group = new RenderGroup();
        using var process = Process.Start(start) ?? throw new IOException("无法启动音频测试编码。");
        try { group.Attach(process); }
        catch when (!process.HasExited) { process.Kill(true); throw; }
        catch when (process.HasExited) { }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var stop = timeout.Token.Register(group.Dispose);
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string detail = await errors;
        timeout.Token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new IOException($"音频测试编码失败：{detail}");
    }
}
