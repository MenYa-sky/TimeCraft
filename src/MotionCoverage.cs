namespace TimeCraft;

// A render window owns the decoded sources for its current mask endpoints.
// Pose and polarity change independently of these immutable planes.
internal sealed class MotionCoverage
{
    const int OriginalCacheLimit = 128_000_000;
    readonly record struct Source(TimeSelection? Selection, EdgePlane? Plane);
    readonly Dictionary<Source, byte[]> sources = new();

    internal void Retain(TimeCoverage.Endpoint[] endpoints, bool sameGrid)
    {
        if (!sameGrid)
        {
            sources.Clear();
            return;
        }
        if (sources.Count == 0)
            return;
        var active = endpoints.Where(e => e.Pose != null).Select(e => new Source(e.Selection, e.Plane)).ToHashSet();
        foreach (var source in sources.Keys.Where(source => !active.Contains(source)).ToArray())
            sources.Remove(source);
    }

    internal void Read(TimeCoverage.Endpoint endpoint, EdgeSet? edge, bool full, int w, int h,
        Span<byte> destination, CancellationToken ct)
    {
        var key = new Source(endpoint.Selection, endpoint.Plane);
        if (!sources.TryGetValue(key, out var source))
        {
            source = Decode(key, edge, full, w, h, ct);
            if (source.Length != destination.Length)
                throw new InvalidDataException("运动蒙版网格尺寸不一致");
            // Proxy planes are limited to the current pair per track. Keep a
            // smaller working set at native resolution to bound peak memory.
            if (!full || (long)(sources.Count + 1) * source.Length <= OriginalCacheLimit)
                sources.Add(key, source);
        }

        ct.ThrowIfCancellationRequested();
        var pose = endpoint.Pose!;
        var sampled = pose.IsIdentity ? source : pose.Warp(source, w, h, endpoint.Outside, ct);
        sampled.AsSpan().CopyTo(destination);
        if (endpoint.Inverted)
            for (int i = 0; i < destination.Length; i++)
                destination[i] = (byte)(255 - destination[i]);
    }

    static byte[] Decode(Source source, EdgeSet? edge, bool full, int w, int h, CancellationToken ct)
    {
        if (edge == null)
        {
            var coarse = new byte[w * h];
            (source.Selection! with { Inverted = false }).Read(coarse);
            return coarse;
        }

        // Reuse the neutral source across snapshots when a handle is dragged.
        // The parent-specific cached projection would clip before motion.
        if (!full)
        {
            if (source.Plane is {} correction)
                return correction.Proxy(edge, w, h, () => null);
            if (source.Selection is { Detail: {} detail } key)
                return detail.Proxy(edge, w, h, () => edge.Project(key, ct));
        }

        int size = edge.Width * edge.Height;
        byte[] original;
        if (source.Plane is {} plane)
            original = plane.Decode(size, null);
        else
        {
            var selection = source.Selection!;
            var projection = edge.Project(selection, ct);
            original = selection.Detail?.Decode(size, projection) ?? projection;
        }

        ct.ThrowIfCancellationRequested();
        // Both paths preserve coverage across the former parent boundary.
        // The renderer clips against the current parent after motion.
        return full ? original : edge.Reduce(original, w, h);
    }
}
