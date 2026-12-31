namespace TimeCraft;

internal readonly record struct DetectedBeat(int Frame, float Strength);

internal static class BeatDetector
{
    // A peak in positive band energy can locate a hit without assuming a fixed tempo.
    public static DetectedBeat[] Find(AudioFrameSlice[] frames, int decodeStart, int visibleStart,
        CancellationToken ct, int visibleEnd = int.MaxValue)
    {
        if (frames.Length < 2)
            return [];
        var novelty = new float[frames.Length];
        var previous = frames[0];
        var rises = new float[frames.Length];
        for (int i = 1; i < frames.Length; i++)
        {
            if ((i & 1023) == 0)
                ct.ThrowIfCancellationRequested();
            var sample = frames[i];
            float increase = .5f * Rise(sample.Low, previous.Low) + .3f * Rise(sample.Mid, previous.Mid) +
                .2f * Rise(sample.High, previous.High);
            // Finite history keeps each peak identical for overlapping decode windows.
            float floor = 0;
            for (int j = Math.Max(1, i - 24); j < i; j++)
                floor += .08f * (rises[j] - floor);
            novelty[i] = increase - (.06f + 1.8f * floor);
            rises[i] = Math.Min(increase, .6f);
            previous = sample;
        }

        var result = new List<DetectedBeat>();
        const int MinGap = SoundMix.FramesPerSecond / 6;
        for (int i = 1; i < novelty.Length; i++)
        {
            if ((i & 1023) == 0)
                ct.ThrowIfCancellationRequested();
            int frame = decodeStart + i;
            float score = novelty[i];
            if (frame < visibleStart || frame >= visibleEnd || score <= 0) continue;
            bool peak = true;
            for (int j = Math.Max(1, i - MinGap + 1); j < Math.Min(novelty.Length, i + MinGap); j++)
                if (novelty[j] > score || j < i && novelty[j] == score) { peak = false; break; }
            if (peak) result.Add(new(frame, score / (.5f + score)));
        }
        return result.ToArray();
    }

    static float Rise(float current, float previous) => Math.Max(0, current - previous);

    public static double? EstimateTempo(DetectedBeat[] beats, CancellationToken ct)
    {
        const int Shortest = 8, Longest = 36;
        if (beats.Length < 4)
            return null;
        Span<int> intervals = stackalloc int[Longest + 2];
        intervals.Clear();
        for (int i = 1; i < beats.Length; i++)
        {
            if ((i & 1023) == 0)
                ct.ThrowIfCancellationRequested();
            int gap = beats[i].Frame - beats[i - 1].Frame;
            if (gap is >= Shortest and <= Longest)
                intervals[gap]++;
        }

        int best = Shortest, support = 0;
        for (int period = Shortest; period <= Longest; period++)
        {
            int nearby = intervals[period - 1] + intervals[period] + intervals[period + 1];
            if (nearby > support || nearby == support && intervals[period] > intervals[best])
            {
                best = period;
                support = nearby;
            }
        }
        if (support < 3 || support < (beats.Length - 1) * .6)
            return null;

        int frames = (best - 1) * intervals[best - 1] + best * intervals[best] +
            (best + 1) * intervals[best + 1];
        return Math.Round((double)(60 * SoundMix.FramesPerSecond) * support / frames, 1);
    }
}
