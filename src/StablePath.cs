namespace TimeCraft;

internal readonly record struct TrackObservation(int Frame, double Dx, double Dy, double Confidence, double Scale = 1, double Degrees = 0);

internal sealed record StablePath(TrackObservation[] Keys, int End, int Bridged, int Rejected)
{
    internal const int MaxGap = 3;

    const double MinimumSpike = 1.75;
    const double StationaryRadius = .25;
    const double SmoothingLimit = .20;
    const double KeyTolerance = .25;

    internal static StablePath Build(IReadOnlyList<TrackObservation> samples, CancellationToken ct, HashSet<int>? excluded=null)
    {
        ct.ThrowIfCancellationRequested();
        if (samples.Count == 0 || samples[0] is not { Dx: 0, Dy: 0, Confidence: 1 })
            throw new ArgumentException("Tracking requires an origin observation.", nameof(samples));

        TrackObservation anchor = samples[0];
        int direction = samples.Count > 1 && samples[1].Frame < anchor.Frame ? -1 : 1;
        for (int i = 1; i < samples.Count; i++)
        {
            if ((i & 127) == 0) ct.ThrowIfCancellationRequested();
            if ((long)samples[i].Frame - samples[i - 1].Frame != direction)
                throw new ArgumentException("Tracking frames must be consecutive in one direction.", nameof(samples));
        }

        var dense = new List<TrackObservation> { anchor };
        TrackObservation? before = null;
        TrackObservation last = anchor;
        int bridged = 0, rejected = 0;
        bool stationary = true;
        for (int i = 1; i < samples.Count && i - dense.Count <= MaxGap; i++)
        {
            if ((i & 127) == 0) ct.ThrowIfCancellationRequested();
            TrackObservation sample = samples[i];
            if (!Usable(sample)) continue;
            if (IsSpike(samples, i, sample, last, before))
            {
                excluded?.Add(sample.Frame);
                rejected++;
                continue;
            }

            int gap = i - dense.Count;
            for (int step = 1; step <= gap; step++)
                dense.Add(AtFrame(last, sample, last.Frame + step * direction));
            bridged += gap;
            dense.Add(sample);
            stationary &= Distance(sample.Dx, sample.Dy) <= StationaryRadius;
            before = last;
            last = sample;
        }

        ct.ThrowIfCancellationRequested();
        if (dense.Count == 1) return new([anchor], anchor.Frame, bridged, rejected);
        if (stationary)
            return new([anchor, last with { Dx = 0, Dy = 0 }], last.Frame, bridged, rejected);

        Smooth(dense, ct);
        return new(Compress(dense, ct), last.Frame, bridged, rejected);
    }

    static bool Usable(TrackObservation sample) => sample.Confidence > 0 && double.IsFinite(sample.Confidence)
        && double.IsFinite(sample.Dx) && double.IsFinite(sample.Dy);

    static int NextUsable(IReadOnlyList<TrackObservation> samples, int index)
    {
        int steps = Math.Min(MaxGap + 1, samples.Count - index - 1);
        for (int step = 1; step <= steps; step++)
            if (Usable(samples[index + step])) return index + step;
        return -1;
    }

    static bool IsSpike(IReadOnlyList<TrackObservation> samples, int index, TrackObservation sample,
        TrackObservation last, TrackObservation? before)
    {
        int nextIndex = NextUsable(samples, index);
        if (nextIndex < 0) return false;
        TrackObservation next = samples[nextIndex];
        double chordSpeed = Distance(last, next) / Math.Abs((double)next.Frame - last.Frame);
        double tolerance = Math.Max(MinimumSpike, .2 * chordSpeed);
        if (Distance(sample, AtFrame(last, next, sample.Frame)) <= tolerance)
            return false;

        // Both legs must disagree with the motion immediately outside the candidate.
        if (Follows(last, before, sample, chordSpeed, tolerance)) return false;
        int followingIndex = NextUsable(samples, nextIndex);
        TrackObservation? following = followingIndex >= 0 ? samples[followingIndex] : null;
        return !Follows(next, following, sample, chordSpeed, tolerance);
    }

    static bool Follows(TrackObservation near, TrackObservation? far, TrackObservation sample,
        double chordSpeed, double tolerance)
    {
        double steps = Math.Abs((double)sample.Frame - near.Frame);
        if (far is { } reference)
            return Distance(sample, AtFrame(reference, near, sample.Frame)) <= tolerance * steps;
        return Distance(sample, near) <= (chordSpeed + tolerance) * steps;
    }

    static TrackObservation AtFrame(TrackObservation a, TrackObservation b, int frame)
    {
        double t = (frame - (double)a.Frame) / (b.Frame - (double)a.Frame);
        return new(frame, a.Dx + (b.Dx - a.Dx) * t, a.Dy + (b.Dy - a.Dy) * t, 0);
    }

    static double Distance(TrackObservation a, TrackObservation b) => Distance(a.Dx - b.Dx, a.Dy - b.Dy);
    static double Distance(double x, double y) => Math.Sqrt(x * x + y * y);

    static void Smooth(List<TrackObservation> dense, CancellationToken ct)
    {
        TrackObservation previous = dense[0];
        for (int i = 1; i < dense.Count - 1; i++)
        {
            if ((i & 127) == 0) ct.ThrowIfCancellationRequested();
            TrackObservation current = dense[i], next = dense[i + 1];
            double dx = ((previous.Dx - current.Dx) + (next.Dx - current.Dx)) * .25;
            double dy = ((previous.Dy - current.Dy) + (next.Dy - current.Dy)) * .25;
            double length = Distance(dx, dy);
            double scale = length > SmoothingLimit ? SmoothingLimit / length : 1;
            dense[i] = current with { Dx = current.Dx + dx * scale, Dy = current.Dy + dy * scale };
            previous = current;
        }
    }

    static TrackObservation[] Compress(List<TrackObservation> dense, CancellationToken ct)
    {
        var keys = new List<TrackObservation> { dense[0] };
        int start = 0;
        double minX = double.NegativeInfinity, maxX = double.PositiveInfinity;
        double minY = double.NegativeInfinity, maxY = double.PositiveInfinity;
        for (int i = 1; i < dense.Count; i++)
        {
            if ((i & 127) == 0) ct.ThrowIfCancellationRequested();
            double dt = i - start;
            double x = dense[i].Dx - dense[start].Dx, y = dense[i].Dy - dense[start].Dy;

            // Every intermediate sample limits the slopes an exact endpoint can use.
            if (x / dt < minX || x / dt > maxX || y / dt < minY || y / dt > maxY)
            {
                start = i - 1;
                keys.Add(dense[start]);
                dt = 1;
                x = dense[i].Dx - dense[start].Dx;
                y = dense[i].Dy - dense[start].Dy;
                minX = minY = double.NegativeInfinity;
                maxX = maxY = double.PositiveInfinity;
            }

            minX = Math.Max(minX, (x - KeyTolerance) / dt);
            maxX = Math.Min(maxX, (x + KeyTolerance) / dt);
            minY = Math.Max(minY, (y - KeyTolerance) / dt);
            maxY = Math.Min(maxY, (y + KeyTolerance) / dt);
        }

        ct.ThrowIfCancellationRequested();
        keys.Add(dense[^1]);
        return keys.ToArray();
    }
}
