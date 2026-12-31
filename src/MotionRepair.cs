namespace TimeCraft;

internal sealed record MotionRepair(TimeClip Clip, TimeKeys Recipe, int Index, int Overlay)
{
    internal (MotionRepair Current, byte[] Display) Preview(int w, int h, RepairStroke[] strokes, CancellationToken ct)
    {
        var edge = MaskRepair.Basis(Clip, Recipe, Index, w, h, ct);
        var tracks = Recipe.Grades!.ToArray();
        int slot = Overlay - 5;
        var track = tracks[slot];
        if (track.Masks is {} masks)
        {
            var (left, right, mix) = track.MaskPair(Index, Recipe.Smooth);
            var updatedLeft = PaintSelection(edge, track, left, Index, Recipe.Smooth, strokes, ct, sourceOnly: true);
            var updatedRight = mix == 0 || ReferenceEquals(left, right) ? updatedLeft :
                PaintSelection(edge, track, right, Index, Recipe.Smooth, strokes, ct, sourceOnly: true);
            var updated = new SortedList<int, TimeSelection>();
            foreach (var (frame, key) in masks)
                updated.Add(frame, ReferenceEquals(key, left) ? updatedLeft :
                    mix != 0 && ReferenceEquals(key, right) ? updatedRight : key);
            tracks[slot] = track with { Masks = updated };
        }
        else
            tracks[slot] = track with { Repair = PaintGradient(edge, track, Index, Recipe.Smooth, strokes, ct, sourceOnly: true) };
        var next = (Recipe with { Edge = edge }).WithGrades(tracks);
        return (this with { Recipe = next }, ProofMask.Render(Clip, next, Index, Overlay, w, h, ct));
    }

    // Match TimeCoverage: the prior raster pose maps the immutable source to
    // group space, then the current group pose maps it to the inspected frame.
    static RasterPose Placement(GradeTrack track, RasterPose? prior, int frame, bool smooth)
    {
        var motion = track.Motion!;
        return motion.Compose(prior,frame,smooth);
    }

    internal static TimeSelection PaintSelection(EdgeSet edge, GradeTrack track, TimeSelection key,
        int frame, bool smooth, RepairStroke[] strokes, CancellationToken ct, bool sourceOnly = false)
    {
        var basis = key.Basis ?? key;
        var coarse = edge.Project(basis, ct);
        var full = basis.Detail?.Decode(coarse.Length, coarse) ?? coarse.ToArray();
        if (key.Inverted) Invert(full);
        var placement = Placement(track, key.Pose, frame, smooth);
        foreach (var stroke in strokes)
            stroke.Apply(full, edge.Width, edge.Height, ct, pose: placement);
        if (key.Inverted) Invert(full);

        var edited = basis with { Inverted = key.Inverted, Selection = key.Selection,
            Detail = EdgePlane.Encode(full, coarse, true) };
        // The proof renderer reads the basis and composed pose directly.
        // Only the committed recipe needs a derived, static representation.
        if (key.Pose is not {} prior) return edited;
        return sourceOnly ? key with { Basis = edited } :
            RasterRecipe.Render(edited, prior, edge, ct, allowEmpty: true);
    }

    internal static GradientRepair PaintGradient(EdgeSet edge, GradeTrack track, int frame, bool smooth,
        RepairStroke[] strokes, CancellationToken ct, bool sourceOnly = false)
    {
        var repair = track.Repair;
        var placement = Placement(track, repair?.Pose, frame, smooth);
        var edited = GradientRepair.Paint(repair?.Basis ?? repair, edge.Width, edge.Height, strokes, ct, placement);
        if (repair?.Pose is not {} prior) return edited;
        return sourceOnly ? repair with { Basis = edited } :
            RasterRecipe.Render(edited, prior, edge, ct, allowEmpty: true);
    }

    static void Invert(byte[] data)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)(255 - data[i]);
    }

    // Guides are sampled from the current original. Pull their frozen coverage
    // into the basis by rows so a zoomed-out position needs no large stamp copy.
    internal static void ApplyGuide(GuideStamp stamp, byte[] plane, int w, int h, int mode,
        byte[]? ceiling, RasterPose pose, CancellationToken ct)
    {
        if (mode is not (1 or 2) || stamp.Width < 1 || stamp.Height < 1 || stamp.X < 0 || stamp.Y < 0 ||
            stamp.X > w - stamp.Width || stamp.Y > h - stamp.Height ||
            stamp.Weights.Length != (long)stamp.Width * stamp.Height)
            throw new InvalidDataException("原片引导笔画尺寸无效");

        var inverse = pose.Inverse();
        double l = (stamp.X - .5) / w, r = (stamp.X + stamp.Width + .5) / w;
        double t = (stamp.Y - .5) / h, b = (stamp.Y + stamp.Height + .5) / h;
        var corners = new[] { inverse.Project(l,t), inverse.Project(r,t), inverse.Project(l,b), inverse.Project(r,b) };
        int x0 = (int)Math.Clamp(Math.Ceiling(corners.Min(p => p.X) * w - .5), 0, w);
        int x1 = (int)Math.Clamp(Math.Floor(corners.Max(p => p.X) * w - .5) + 1, 0, w);
        int y0 = (int)Math.Clamp(Math.Ceiling(corners.Min(p => p.Y) * h - .5), 0, h);
        int y1 = (int)Math.Clamp(Math.Floor(corners.Max(p => p.Y) * h - .5) + 1, 0, h);
        // A straight edge can become an arc under lens correction.
        if(pose.Perspective){x0=y0=0;x1=w;y1=h;}
        if (x0 >= x1 || y0 >= y1) return;

        var weights = new byte[x1 - x0];
        var row = new GuideStamp(x0, y0, weights.Length, 1, weights, stamp.Reverse);
        for (int y = y0; y < y1; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (int x = x0; x < x1; x++)
            {
                var p = pose.Project((x + .5) / w, (y + .5) / h);
                weights[x - x0] = Sample(p.X * w - stamp.X - .5, p.Y * h - stamp.Y - .5);
            }
            (row with { Y = y }).Apply(plane, w, h, mode, ceiling, ct);
        }

        byte Sample(double x, double y)
        {
            if (!(x > -1 && y > -1 && x < stamp.Width && y < stamp.Height)) return 0;
            int i = (int)Math.Floor(x), j = (int)Math.Floor(y);
            double tx = x - i, ty = y - j;
            double first = Lookup(i, j) * (1 - tx) + Lookup(i + 1, j) * tx;
            double second = Lookup(i, j + 1) * (1 - tx) + Lookup(i + 1, j + 1) * tx;
            return (byte)(first * (1 - ty) + second * ty + .5);
        }

        byte Lookup(int x, int y) => (uint)x < (uint)stamp.Width && (uint)y < (uint)stamp.Height ?
            stamp.Weights[y * stamp.Width + x] : (byte)0;
    }
}
