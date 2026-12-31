using System.Text.Json;
using System.Text.Json.Nodes;

namespace TimeCraft;

internal sealed partial record TrackingArchive
{
    internal static void Check(Action<bool, string> check)
    {
        const int width = 800, height = 600, count = 16, start = 2, end = 12, anchor = 7, gap = 9;
        const int selectedFirst = 5, selectedLast = 10, showing = 8;
        const string sequence = "synthetic-tracking-sequence";

        foreach (TargetMode mode in Enum.GetValues<TargetMode>())
        {
            bool wide = mode == TargetMode.Wide;
            bool translation = mode == TargetMode.Translation;
            var original = new GroupMotion(.46, .41, width, height, new());
            if (!translation)
                original = original.Set(0, new(.47, .40, 1.08, -4))
                    .Set(count - 1, new(.48, .42, 1.08, -2)).WithEase(0, MotionEase.SlowEnd);

            var box = new TargetBox(200, 110, wide ? 320 : translation ? 120 : 220, translation ? 70 : 160);
            var points = translation ? [] : Enumerable.Range(0, 24)
                .Select(i => (box.X + 5.25 + i % 6 * 12, box.Y + 7.5 + i / 6 * 13)).ToArray();
            int[] sampleFrames = [start, anchor, end];
            var samples = sampleFrames.Select(f => new TrackObservation(f, wide ? 0 : (f - anchor) * .25, 0, 1)).ToArray();
            var track = new TargetTrack(anchor, box, width, height, original, !translation, samples, 1, 1, 1, 13)
            {
                Mode = mode, Points = points, Excluded = [gap], Lens = wide ? -.8 : 0, Recovered = wide ? 1 : 0
            };

            SkyMap Map(int frame) => SkyMap.Identity with { C = (frame - anchor) * .25 / width, G = (frame - anchor) * .00001 };
            if (wide)
            {
                var initial = original.At(anchor, track.Smooth);
                var pre = original.Placement(initial).Flat;
                GroupPose Pose(int frame) => new SkyWarp(Map(frame), track.Lens, (double)width / height, pre, SkyMap.Identity)
                    .Pose(original);
                var path = original with
                {
                    Keys = new() { [start] = Pose(start), [anchor] = Pose(anchor), [end] = Pose(end) },
                    Eases = null
                };
                var pose = path.At(6, false);
                path = path.Set(6, pose with { X = pose.X + .15 / width }).WithEase(6, MotionEase.Linear);
                track = track with { WideKeys = path, Refined = path };
            }
            else if (!translation)
            {
                var automatic = track.Automatic();
                var pose = automatic.At(6, track.Smooth);
                track = track with { Refined = automatic.Set(6, pose with { X = pose.X + .15 / width }) };
            }

            for (int frame = start; frame <= end + 1; frame++)
            {
                if (frame == anchor) continue;
                if (wide)
                {
                    if (frame != gap) track.Fits[frame] = new(Map(frame), 22, 6, .25);
                }
                else
                    track.Matches[frame] = new((frame - anchor) * .25, 0, 1, 0, .91, translation ? 1 : 20, .15);
            }
            var fixes = new Dictionary<int, (double X, double Y)> { [showing] = (.55, -.25), [end] = (0, 0) };
            var applied = track.Compose(fixes);
            var quality = TrackingQuality.Evaluate(track, applied);
            var archive = Capture(track, fixes, quality, selectedFirst, selectedLast, showing, count, sequence);

            foreach (var options in new[] { new JsonSerializerOptions(), new JsonSerializerOptions { RespectRequiredConstructorParameters = true } })
            {
                var json = JsonSerializer.Serialize(archive, options);
                var parsed = JsonSerializer.Deserialize<TrackingArchive>(json, options)!;
                var restored = parsed.Restore(applied, count, sequence);
                var restoredTrack = restored.Track;
                check(restoredTrack.Mode == mode && restoredTrack.Anchor == anchor && restoredTrack.Box == box &&
                    restoredTrack.Width == width && restoredTrack.Height == height && restoredTrack.Smooth == track.Smooth &&
                    restoredTrack.Original.Same(original) && restoredTrack.Partial && restoredTrack.Samples.SequenceEqual(track.Samples) &&
                    restoredTrack.Bridged == track.Bridged && restoredTrack.Rejected == track.Rejected &&
                    restoredTrack.Recovered == track.Recovered && restoredTrack.Lens == track.Lens &&
                    restoredTrack.Points.SequenceEqual(track.Points) && restoredTrack.Matches.SequenceEqual(track.Matches) &&
                    restoredTrack.Fits.SequenceEqual(track.Fits) && restoredTrack.Excluded.SetEquals(track.Excluded) &&
                    EqualsMotion(restoredTrack.WideKeys, track.WideKeys) && EqualsMotion(restoredTrack.Refined, track.Refined),
                    $"{mode} 存档往返保留参考、原始观测和修正轨迹");
                check(restoredTrack.Compose(restored.Fixes).Same(applied) &&
                    restored.First == selectedFirst && restored.Last == selectedLast && restored.Showing == showing &&
                    restored.Fixes.SequenceEqual(fixes) && restored.Quality.SequenceEqual(quality) &&
                    restored.Quality[gap - start] is { Warning: true, Reason: "异常匹配已剔除" },
                    $"{mode} 存档往返保留人工锚点、复核区间、当前帧和预警");

                restoredTrack.Excluded.Clear();
                restoredTrack.Samples[0] = default;
                restoredTrack.Matches.Clear();
                restoredTrack.Fits.Clear();
                if (restoredTrack.Points.Length > 0) restoredTrack.Points[0] = default;
                restored.Fixes.Clear();
                restored.Quality[0] = new(start, 0, true, "改动");
                check(JsonSerializer.Serialize(parsed, options) == json,
                    $"{mode} 复核编辑不修改已保存的快照");

                var missing = JsonNode.Parse(json)!.AsObject();
                missing.Remove(nameof(TrackingArchive.Anchor));
                check(RejectsJson(missing.ToJsonString(), options), $"{mode} 拒绝缺少参考帧的 JSON");
            }

            bool Rejects(TrackingArchive value, GroupMotion motion, int frames, string identity)
            {
                try { value.Restore(motion, frames, identity); }
                catch (InvalidDataException) { return true; }
                return false;
            }
            bool Bad(TrackingArchive value) => Rejects(value, applied, count, sequence);
            check(Rejects(archive, applied, count + 1, sequence) && Rejects(archive, applied, count, sequence + "-edited") &&
                Rejects(archive, applied.Set(showing, applied.At(showing, track.Smooth) with { X = .52 }), count, sequence) &&
                Bad(archive with { Width = width + 1 }) && Bad(archive with { Original = null! }),
                $"{mode} 拒绝序列、已应用运动或参考画幅错配");
            var corrupted = quality.Select(q => q.Frame == gap ? q with { Warning = false } : q).ToArray();
            check(Bad(archive with { Samples = [.. samples.Reverse()] }) &&
                Bad(archive with { First = end + 1 }) && Bad(archive with { Showing = count }) &&
                Bad(archive with { Excluded = [gap, gap] }) &&
                Bad(archive with { Fixes = new() { [anchor] = new(0, 0) } }) &&
                Bad(archive with { Fixes = new() { [showing] = new(double.NaN, 0) } }) &&
                Bad(archive with { Quality = corrupted }),
                $"{mode} 拒绝无序采样、错误复核帧、无效锚点和预警冲突");

            string frozen = JsonSerializer.Serialize(archive);
            track.Samples[0] = default;
            track.Excluded.Clear();
            track.Fits.Clear();
            track.Matches.Clear();
            if (track.Points.Length > 0) track.Points[0] = default;
            fixes.Clear();
            quality[0] = new(start, 0, true, "改动");
            check(JsonSerializer.Serialize(archive) == frozen, $"{mode} 捕获快照后原会话可继续编辑");
        }

        static bool EqualsMotion(GroupMotion? a, GroupMotion? b) => a == null ? b == null : a.Same(b);

        static bool RejectsJson(string json, JsonSerializerOptions options)
        {
            try { JsonSerializer.Deserialize<TrackingArchive>(json, options); }
            catch (JsonException) { return true; }
            return false;
        }
    }
}
