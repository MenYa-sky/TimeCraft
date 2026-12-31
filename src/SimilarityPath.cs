namespace TimeCraft;

internal sealed record SimilarityPath(TrackObservation[] Keys, int End, int Bridged, int Rejected)
{
    const double MinimumSpike = 1.75;
    const double StationaryRadius = .25;
    const double SmoothingLimit = .20;
    const double KeyTolerance = .25;

    internal static SimilarityPath Build(IReadOnlyList<TrackObservation> samples, double radius, CancellationToken ct, bool stars = false, HashSet<int>? excluded=null)
    {
        ct.ThrowIfCancellationRequested();
        if (!double.IsFinite(radius) || radius < 0)
            throw new ArgumentOutOfRangeException(nameof(radius));
        if (samples.Count == 0 || samples[0] is not { Dx: 0, Dy: 0, Confidence: 1, Scale: 1, Degrees: 0 })
            throw new ArgumentException("Tracking requires an origin observation.", nameof(samples));

        TrackObservation anchor = samples[0];
        int direction = samples.Count > 1 && samples[1].Frame < anchor.Frame ? -1 : 1;
        int previousFrame = anchor.Frame;
        for (int i = 1; i < samples.Count; i++)
        {
            if ((i & 127) == 0) ct.ThrowIfCancellationRequested();
            int frame = samples[i].Frame;
            if ((long)frame - previousFrame != direction)
                throw new ArgumentException("Tracking frames must be consecutive in one direction.", nameof(samples));
            previousFrame = frame;
        }

        var dense = new List<TrackObservation> { anchor };
        TrackObservation last = anchor;
        TrackObservation? before = null;
        int bridged = 0, rejected = 0;
        bool stationary = true;
        for (int i = 1; i < samples.Count && i - dense.Count <= StablePath.MaxGap; i++)
        {
            if ((i & 127) == 0) ct.ThrowIfCancellationRequested();
            TrackObservation sample = samples[i];
            if (!Usable(sample)) continue;
            sample = Unwrap(sample, last);
            if (IsSpike(samples, i, sample, last, before, radius))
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
            stationary &= Math.Abs(sample.Degrees) < 180 && ScreenError(sample, anchor, radius) <= StationaryRadius;
            before = last;
            last = sample;
        }

        ct.ThrowIfCancellationRequested();
        if (dense.Count == 1) return new([anchor], anchor.Frame, bridged, rejected);
        if (stationary)
        {
            // Suppress subpixel jitter while retaining the measured terminal pose.
            TrackObservation held = anchor with { Frame = last.Frame, Confidence = last.Confidence };
            TrackObservation[] keys = dense.Count == 2 || held == last
                ? [anchor, last]
                : [anchor, held with { Frame = dense[^2].Frame, Confidence = dense[^2].Confidence }, last];
            return new(keys, last.Frame, bridged, rejected);
        }

        TrackObservation[] smoothed = Smooth(dense, radius, ct);
        if (stars) smoothed = SmoothStars(smoothed, radius, ct);
        return new(Compress(smoothed, radius, ct), last.Frame, bridged, rejected);
    }

    static bool Usable(TrackObservation sample) => sample.Confidence > 0 && double.IsFinite(sample.Confidence)
        && double.IsFinite(sample.Dx) && double.IsFinite(sample.Dy)
        && sample.Scale > 0 && double.IsFinite(sample.Scale) && double.IsFinite(sample.Degrees);

    static TrackObservation Unwrap(TrackObservation sample, TrackObservation reference)
    {
        double turn = sample.Degrees - reference.Degrees;
        if (turn is >= -180 and <= 180) return sample;
        double offset = Math.IEEERemainder(sample.Degrees, 360) - Math.IEEERemainder(reference.Degrees, 360);
        return sample with { Degrees = reference.Degrees + Math.IEEERemainder(offset, 360) };
    }

    static int NextUsable(IReadOnlyList<TrackObservation> samples, int index)
    {
        int steps = Math.Min(StablePath.MaxGap + 1, samples.Count - index - 1);
        for (int step = 1; step <= steps; step++)
            if (Usable(samples[index + step])) return index + step;
        return -1;
    }

    static bool IsSpike(IReadOnlyList<TrackObservation> samples, int index, TrackObservation sample,
        TrackObservation last, TrackObservation? before, double radius)
    {
        int nextIndex = NextUsable(samples, index);
        if (nextIndex < 0) return false;
        TrackObservation next = Unwrap(samples[nextIndex], last);
        double chordSpeed = ScreenError(last, next, radius) / Math.Abs((double)next.Frame - last.Frame);
        double tolerance = Math.Max(MinimumSpike, .2 * chordSpeed);
        if (ScreenError(sample, AtFrame(last, next, sample.Frame), radius) <= tolerance)
            return false;

        // Both legs must disagree with the motion immediately outside the candidate.
        if (Follows(last, before, sample, chordSpeed, tolerance, radius)) return false;
        int followingIndex = NextUsable(samples, nextIndex);
        TrackObservation? following = followingIndex >= 0 ? Unwrap(samples[followingIndex], next) : null;
        return !Follows(next, following, sample, chordSpeed, tolerance, radius);
    }

    static bool Follows(TrackObservation near, TrackObservation? far, TrackObservation sample,
        double chordSpeed, double tolerance, double radius)
    {
        double steps = Math.Abs((double)sample.Frame - near.Frame);
        if (far is { } reference)
            return ScreenError(sample, AtFrame(reference, near, sample.Frame), radius) <= tolerance * steps;
        return ScreenError(sample, near, radius) <= (chordSpeed + tolerance) * steps;
    }

    static TrackObservation AtFrame(TrackObservation a, TrackObservation b, int frame)
    {
        double t = (frame - (double)a.Frame) / (b.Frame - (double)a.Frame);
        return new(frame, Lerp(a.Dx, b.Dx, t), Lerp(a.Dy, b.Dy, t), 0,
            a.Scale == b.Scale ? a.Scale : Math.Exp(Lerp(Math.Log(a.Scale), Math.Log(b.Scale), t)),
            Lerp(a.Degrees, b.Degrees, t));
    }

    static double Lerp(double a, double b, double t) => a + (b - a) * t;

    // The difference between two scaled rotations is itself a scaled rotation.
    // On a disk, its largest displacement adds to the translation error.
    static double ScreenError(TrackObservation a, TrackObservation b, double radius)
    {
        double translation = double.Hypot(a.Dx - b.Dx, a.Dy - b.Dy);
        if (radius == 0) return translation;
        double halfTurn = (a.Degrees - b.Degrees) * (Math.PI / 360);
        double turn = 2 * Math.Sin(halfTurn) * Math.Sqrt(a.Scale) * Math.Sqrt(b.Scale);
        return translation + radius * double.Hypot(a.Scale - b.Scale, turn);
    }

    static TrackObservation[] Smooth(List<TrackObservation> dense, double radius, CancellationToken ct)
    {
        var smoothed = new TrackObservation[dense.Count];
        smoothed[0] = dense[0];
        smoothed[^1] = dense[^1];
        for (int i = 1; i < dense.Count - 1; i++)
        {
            if ((i & 127) == 0) ct.ThrowIfCancellationRequested();
            TrackObservation current = dense[i];
            TrackObservation previous = dense[i - 1], next = dense[i + 1];
            double log = Math.Log(current.Scale);
            double dx = (previous.Dx - current.Dx) + (next.Dx - current.Dx);
            double dy = (previous.Dy - current.Dy) + (next.Dy - current.Dy);
            double change = (Math.Log(previous.Scale) - log) + (Math.Log(next.Scale) - log);
            double turn = (previous.Degrees - current.Degrees) + (next.Degrees - current.Degrees);

            // Five binomial taps in the interior, three beside the fixed endpoints.
            if (i > 1 && i < dense.Count - 2)
            {
                TrackObservation left = dense[i - 2], right = dense[i + 2];
                dx += ((left.Dx - current.Dx) + (right.Dx - current.Dx)) * .25;
                dy += ((left.Dy - current.Dy) + (right.Dy - current.Dy)) * .25;
                change += ((Math.Log(left.Scale) - log) + (Math.Log(right.Scale) - log)) * .25;
                turn += ((left.Degrees - current.Degrees) + (right.Degrees - current.Degrees)) * .25;
            }
            dx *= .25;
            dy *= .25;
            change *= .25;
            turn *= .25;

            // Bound the correction using the maximum screen-space speed along it.
            double bound = double.Hypot(dx, dy) + radius * Math.Max(current.Scale, Math.Exp(log + change))
                * double.Hypot(change, turn * (Math.PI / 180));
            double weight = bound > SmoothingLimit ? SmoothingLimit / bound : 1;
            smoothed[i] = current with
            {
                Dx = current.Dx + dx * weight,
                Dy = current.Dy + dy * weight,
                Scale = change == 0 ? current.Scale : Math.Exp(log + change * weight),
                Degrees = current.Degrees + turn * weight
            };
        }
        return smoothed;
    }

    // Sidereal motion is gradual. Average symmetric pairs across a wider
    // interval to reduce jitter from stars entering/leaving the inlier set.
    // A tight screen-space cap protects irregular capture intervals.
    static TrackObservation[] SmoothStars(TrackObservation[] path,double radius,CancellationToken ct)
    {
        var result=(TrackObservation[])path.Clone();
        for(int i=1;i<path.Length-1;i++)
        {
            if((i&127)==0)ct.ThrowIfCancellationRequested();
            int n=Math.Min(10,Math.Min(i,path.Length-1-i));
            var p=path[i];
            double x=0,y=0,angle=0,log=0;
            for(int j=1;j<=n;j++)
            {
                var l=path[i-j];var r=path[i+j];
                double weight=(n+1d-j)/((n+1)*(n+1));
                x+=weight*(l.Dx+r.Dx-2*p.Dx);
                y+=weight*(l.Dy+r.Dy-2*p.Dy);
                angle+=weight*(l.Degrees+r.Degrees-2*p.Degrees);
                log+=weight*Math.Log(l.Scale*r.Scale/(p.Scale*p.Scale));
            }
            double change=double.Hypot(x,y)+radius*p.Scale*Math.Exp(Math.Max(0,log))*double.Hypot(log,angle*Math.PI/180);
            double alpha=change>.45?.45/change:1;
            result[i]=p with{Dx=p.Dx+x*alpha,Dy=p.Dy+y*alpha,Scale=p.Scale*Math.Exp(log*alpha),Degrees=p.Degrees+angle*alpha};
        }
        return result;
    }

    static TrackObservation[] Compress(TrackObservation[] dense, double radius, CancellationToken ct)
    {
        var keys = new List<TrackObservation> { dense[0] };
        AddSegment(0, dense.Length - 1);
        return keys.ToArray();

        void AddSegment(int first, int last)
        {
            ct.ThrowIfCancellationRequested();
            TrackObservation a = dense[first], b = dense[last];
            if (last - first == 1 || Fits(first, last, a, b))
            {
                keys.Add(b);
                return;
            }

            // Balanced subdivisions bound the number of checks even for noisy paths.
            int middle = first + (last - first) / 2;
            AddSegment(first, middle);
            AddSegment(middle, last);
        }

        bool Fits(int first, int last, TrackObservation a, TrackObservation b)
        {
            // Group keys interpolate the shortest rotation, so keep the endpoints
            // inside a half-turn and reject a hidden revolution between them.
            if (Math.Abs(b.Degrees - a.Degrees) >= 180) return false;
            for (int i = first + 1; i < last; i++)
            {
                if ((i & 127) == 0) ct.ThrowIfCancellationRequested();
                TrackObservation measured = dense[i];
                TrackObservation predicted = AtFrame(a, b, measured.Frame);
                if (Math.Abs(predicted.Degrees - measured.Degrees) >= 180
                    || ScreenError(predicted, measured, radius) > KeyTolerance)
                    return false;
            }
            return true;
        }
    }
}
