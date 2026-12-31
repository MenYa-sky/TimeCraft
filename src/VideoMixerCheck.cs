using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TimeCraft;

internal static class VideoMixerCheck
{
    internal static void Run(Action<bool, string> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        CheckFormat(new TestFrame(null), check);
        CheckFormat(new TestFrame(new VideoSettings(false, false)), check);
        CheckFormat(new TestFrame(new VideoSettings(true, false)), check);
    }

    static void CheckFormat(TestFrame test, Action<bool, string> check)
    {
        var bottom = new byte[test.Bytes];
        var top = new byte[test.Bytes];
        string format = test.Name;
        void Verify(bool passed, string detail) => check(passed, $"{format} {detail}");

        test.Fill(bottom, 32, 48, 200);
        test.Fill(top, 160, 208, 40);
        var sourceHash = SHA256.HashData(top);
        var full = new VideoPlacement(.5, .5, 1, 1);
        test.Place(bottom, top, full with { Opacity = 0 });
        Verify(test.IsAt(bottom, 32, 48, 200, 0, 0) && test.IsAt(bottom, 32, 48, 200, test.Width - 1, test.Height - 1),
            "零不透明度保留底层");
        test.Place(bottom, top, full with { Opacity = .5 });
        Verify(test.IsAt(bottom, 96, 128, 120, 0, 0) && test.IsAt(bottom, 96, 128, 120, test.Width - 1, test.Height - 1),
            "全画幅半透明叠加");
        test.Place(bottom, top, full);
        Verify(bottom.AsSpan().SequenceEqual(top) && SHA256.HashData(top).AsSpan().SequenceEqual(sourceHash),
            "全画幅覆盖与上层只读");

        sourceHash = SHA256.HashData(bottom);
        test.Fade(bottom, 1);
        Verify(SHA256.HashData(bottom).AsSpan().SequenceEqual(sourceHash), "淡变起始保持");
        test.Fade(bottom, .5);
        Verify(test.IsAt(bottom, test.Settings is null ? 80 : 88, test.Settings is null ? 104 : 168,
            test.Settings is null ? 20 : 84, 0, 0), "线性淡黑中点");
        test.Fade(bottom, 0);
        Verify(test.IsAt(bottom, test.Settings is null ? 0 : 16, test.Settings is null ? 0 : 128,
            test.Settings is null ? 0 : 128, test.Width - 1, test.Height - 1), "淡黑端点");

        for (int edge = 29; edge <= 30; edge++)
        {
            test.Fill(bottom, 32, 48, 200);
            test.Fill(top, 160, 208, 40);
            var place = new VideoPlacement(.25 + edge / (double)test.Width, .25 + edge / (double)test.Height, .5, 1);
            test.Place(bottom, top, place);
            int right = edge + test.Width / 2;
            int pastY = edge + test.Height / 2;
            Verify(test.Get(bottom, 0, edge - 1, edge) == test.Scale(32) &&
                test.Get(bottom, 0, edge, edge - 1) == test.Scale(32) &&
                test.Get(bottom, 0, edge, edge) == test.Scale(160) &&
                test.Get(bottom, 0, right - 1, pastY - 1) == test.Scale(160) &&
                test.Get(bottom, 0, right, pastY - 1) == test.Scale(32) &&
                test.Get(bottom, 0, right - 1, pastY) == test.Scale(32), $"画中画坐标边界 {edge}");

            if (test.Settings != null)
            {
                bool odd = edge % 2 != 0;
                Verify(test.Get(bottom, 1, edge / 2, edge / 2) == test.Scale(odd ? 88 : 208) &&
                    test.Get(bottom, 2, edge / 2, edge / 2) == test.Scale(odd ? 160 : 40) &&
                    test.Get(bottom, 1, right / 2, pastY / 2) == test.Scale(odd ? 88 : 48) &&
                    test.Get(bottom, 1, edge / 2 + 1, edge / 2 + 1) == test.Scale(208) &&
                    test.Get(bottom, 1, edge / 2 - 1, edge / 2) == test.Scale(48),
                    $"中心色度边界覆盖 {edge}");
            }
        }

        test.Fill(bottom, 32, 48, 200);
        test.Fill(top, 160, 208, 40);
        SetPatch(test, top, 0, 20, 20);
        if (test.Settings != null)
            SetPatch(test, top, 1, 11, 11);
        test.Place(bottom, top,
            new VideoPlacement(.25 + 29d / test.Width, .25 + 29d / test.Height, .5, 1));
        Verify(test.Get(bottom, 0, 39, 39) == test.Scale(92), "画中画双线性像素中心");
        if (test.Settings != null)
            Verify(test.Get(bottom, 1, 20, 20) == test.Scale(92), "画中画中心色度相位");

        test.Fill(bottom, 32, 48, 200);
        test.Fill(top, 160, 208, 40);
        test.Place(bottom, top, new VideoPlacement(0, 0, .5, .5));
        Verify(test.Get(bottom, 0, 0, 0) == test.Scale(96) &&
            test.Get(bottom, 0, test.Width / 4 - 1, test.Height / 4 - 1) == test.Scale(96) &&
            test.Get(bottom, 0, test.Width / 4, test.Height / 4 - 1) == test.Scale(32), "画幅裁边和透明度");
        test.Place(bottom, top, new VideoPlacement(2, -1, .5, 1));
        Verify(test.Get(bottom, 0, 0, 0) == test.Scale(96) &&
            test.Get(bottom, 0, test.Width - 1, test.Height - 1) == test.Scale(32), "完全离画保持底层");

        test.Fill(bottom, 32, 48, 200);
        test.Fill(top, 160, 208, 40);
        test.Set(bottom, 0, 3, 0, 70);
        test.Set(top, 0, 0, 0, 120);
        if (test.Settings != null)
        {
            test.Set(bottom, 1, test.Width / 2 - 1, 0, 224);
            test.Set(top, 1, 0, 0, 48);
            test.Set(top, 1, 1, 0, 80);
        }
        sourceHash = SHA256.HashData(bottom);
        test.Transition(bottom, top, VideoTransition.PushLeft, 3d / test.Width);
        Verify(test.Get(top, 0, 0, 0) == test.Scale(70) &&
            test.Get(top, 0, test.Width - 4, 0) == test.Scale(32) &&
            test.Get(top, 0, test.Width - 3, 0) == test.Scale(120) &&
            test.Get(top, 0, test.Width - 2, 0) == test.Scale(160) &&
            SHA256.HashData(bottom).AsSpan().SequenceEqual(sourceHash), "向左推奇数位移和上一帧只读");
        if (test.Settings != null)
            Verify(test.Get(top, 1, test.Width / 2 - 3, 0) == test.Scale(136) &&
                test.Get(top, 1, test.Width / 2 - 2, 0) == test.Scale(136) &&
                test.Get(top, 1, test.Width / 2 - 1, 0) == test.Scale(64), "奇数位移色度半采样与接缝");

        test.Fill(bottom, 32, 48, 200);
        test.Fill(top, 160, 208, 40);
        test.Transition(bottom, top, VideoTransition.PushLeft, .5);
        Verify(test.IsAt(top, 32, 48, 200, test.Width / 2 - 1, test.Height - 1) &&
            test.IsAt(top, 160, 208, 40, test.Width / 2, test.Height - 1), "向左推中点和偶数位移");

        foreach (var transition in new[] { VideoTransition.PushLeft, VideoTransition.WipeSoft })
        {
            test.Fill(top, 160, 208, 40);
            sourceHash = SHA256.HashData(top);
            test.Transition(bottom, top, transition, 1);
            bool incomingKept = sourceHash.AsSpan().SequenceEqual(SHA256.HashData(top));
            test.Transition(bottom, top, transition, 0);
            Verify(incomingKept && top.AsSpan().SequenceEqual(bottom), $"{transition} 首尾端点");
        }

        int center = test.Width / 2;
        int previous = test.Scale(32);
        bool grows = true;
        foreach (double progress in new[] { 0d, .48, .5, .52, 1d })
        {
            test.Fill(top, 160, 208, 40);
            test.Transition(bottom, top, VideoTransition.WipeSoft, progress);
            int sample = test.Get(top, 0, center, 0);
            grows &= progress == 0 ? sample == previous : sample > previous;
            previous = sample;
            if (progress != .5) continue;

            bool monotone = true;
            for (int x = 1; x < test.Width; x++)
                monotone &= test.Get(top, 0, x, 0) <= test.Get(top, 0, x - 1, 0);
            Verify(monotone && Math.Abs(sample - test.Scale(96)) <= 2 &&
                test.IsAt(top, 160, 208, 40, 0, 0) &&
                test.IsAt(top, 32, 48, 200, test.Width - 1, 0), "柔边划变空间渐变和方向");
            if (test.Settings != null)
                Verify(Math.Abs(test.Get(top, 1, center / 2, 0) - test.Scale(128)) <= 4 &&
                    Math.Abs(test.Get(top, 2, center / 2, 0) - test.Scale(120)) <= 4,
                    "柔边划变平均色度覆盖");
            Verify(test.HasValidSamples(top), "整帧采样位深、限幅或不透明度");
        }
        Verify(grows && previous == test.Scale(160), "柔边划变时间渐变");

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        sourceHash = SHA256.HashData(bottom);
        Verify(Throws<OperationCanceledException>(() => test.Place(bottom, top, full, canceled.Token)) &&
            Throws<OperationCanceledException>(() => test.Fade(bottom, 1, canceled.Token)) &&
            Throws<OperationCanceledException>(() =>
                test.Transition(top, bottom, VideoTransition.PushLeft, 1, canceled.Token)) &&
            SHA256.HashData(bottom).AsSpan().SequenceEqual(sourceHash), "预取消无写入");
        Verify(Throws<ArgumentException>(() => test.Place(bottom, new byte[1], full)) &&
            Throws<ArgumentException>(() => test.Place(bottom, bottom, full)) &&
            Throws<ArgumentOutOfRangeException>(() => test.Place(bottom, top, full with { Scale = 0 })) &&
            Throws<ArgumentOutOfRangeException>(() => test.Place(bottom, top, full with { X = double.NaN })) &&
            Throws<ArgumentOutOfRangeException>(() => test.Place(bottom, top, full with { Opacity = 1.01 })) &&
            Throws<ArgumentOutOfRangeException>(() => test.Fade(bottom, double.PositiveInfinity)) &&
            Throws<ArgumentOutOfRangeException>(() => test.Transition(top, bottom, (VideoTransition)7, .5)) &&
            Throws<ArgumentOutOfRangeException>(() => test.Transition(top, bottom, VideoTransition.WipeSoft, -.1)) &&
            SHA256.HashData(bottom).AsSpan().SequenceEqual(sourceHash), "非法参数无写入");
    }

    static void SetPatch(TestFrame test, byte[] frame, int plane, int x, int y)
    {
        test.Set(frame, plane, x, y, 32);
        test.Set(frame, plane, x + 1, y, 72);
        test.Set(frame, plane, x, y + 1, 112);
        test.Set(frame, plane, x + 1, y + 1, 152);
    }

    static bool Throws<T>(Action call) where T : Exception
    {
        try { call(); }
        catch (T) { return true; }
        return false;
    }

    sealed record TestFrame(VideoSettings? Settings)
    {
        public int Width => Settings is null ? 1280 : 3840;
        public int Height => Settings is null ? 720 : 2160;
        public int Bytes => Settings?.FrameBytes ?? Width * Height * 4;
        public string Name => Settings is null ? "720p BGRA" : Settings.Hevc ? "4K 10 位" : "4K 8 位";

        public int Scale(int value) => Settings?.Hevc == true ? value * 4 : value;

        public void Place(byte[] bottom, byte[] top, VideoPlacement place, CancellationToken ct = default)
        {
            if (Settings is null) VideoMixer.Preview(bottom, top, place, ct);
            else VideoMixer.Output(bottom, top, place, Settings, ct);
        }

        public void Fade(byte[] frame, double opacity, CancellationToken ct = default)
        {
            if (Settings is null) VideoMixer.FadePreview(frame, opacity, ct);
            else VideoMixer.FadeOutput(frame, opacity, Settings, ct);
        }

        public void Transition(byte[] before, byte[] current, VideoTransition transition,
            double progress, CancellationToken ct = default)
        {
            if (Settings is null) VideoMixer.TransitionPreview(before, current, transition, progress, ct);
            else VideoMixer.TransitionOutput(before, current, transition, progress, Settings, ct);
        }

        public void Fill(byte[] frame, int a, int b, int c)
        {
            int luma = Width * Height;
            if (Settings is null)
                MemoryMarshal.Cast<byte, uint>(frame.AsSpan()).Fill(0xff000000u | (uint)(c << 16 | b << 8 | a));
            else if (Settings.Hevc)
            {
                var samples = MemoryMarshal.Cast<byte, ushort>(frame.AsSpan());
                samples[..luma].Fill((ushort)Scale(a));
                samples.Slice(luma, luma / 4).Fill((ushort)Scale(b));
                samples[(luma + luma / 4)..].Fill((ushort)Scale(c));
            }
            else
            {
                frame.AsSpan(0, luma).Fill((byte)a);
                frame.AsSpan(luma, luma / 4).Fill((byte)b);
                frame.AsSpan(luma + luma / 4).Fill((byte)c);
            }
        }

        int Index(int plane, int x, int y) => Settings is null ? (y * Width + x) * 4 + plane :
            plane == 0 ? y * Width + x : Width * Height + (plane - 1) * (Width * Height / 4) + y * (Width / 2) + x;

        public int Get(byte[] frame, int plane, int x, int y)
        {
            int index = Index(plane, x, y);
            return Settings?.Hevc == true ? MemoryMarshal.Cast<byte, ushort>(frame.AsSpan())[index] : frame[index];
        }

        public void Set(byte[] frame, int plane, int x, int y, int value)
        {
            int index = Index(plane, x, y);
            if (Settings?.Hevc == true)
                MemoryMarshal.Cast<byte, ushort>(frame.AsSpan())[index] = (ushort)Scale(value);
            else
                frame[index] = (byte)value;
        }

        public bool IsAt(byte[] frame, int a, int b, int c, int x, int y)
        {
            if (Get(frame, 0, x, y) != Scale(a)) return false;
            if (Settings != null) { x /= 2; y /= 2; }
            return Get(frame, 1, x, y) == Scale(b) && Get(frame, 2, x, y) == Scale(c);
        }

        public bool HasValidSamples(byte[] frame)
        {
            if (Settings is null)
            {
                for (int i = 3; i < frame.Length; i += 4)
                    if (frame[i] != 255) return false;
                return true;
            }

            int luma = Width * Height;
            if (Settings.Hevc)
            {
                var pixels = MemoryMarshal.Cast<byte, ushort>(frame.AsSpan());
                return InRange<ushort>(pixels[..luma], 64, 940) && InRange<ushort>(pixels[luma..], 64, 960);
            }
            return InRange<byte>(frame.AsSpan(0, luma), 16, 235) && InRange<byte>(frame.AsSpan(luma), 16, 240);
        }

        static bool InRange<T>(ReadOnlySpan<T> samples, int min, int max) where T : System.Numerics.IBinaryInteger<T>
        {
            foreach (var sample in samples)
            {
                int value = int.CreateTruncating(sample);
                if (value < min || value > max) return false;
            }
            return true;
        }
    }
}
