using System.Numerics;
using System.Runtime.InteropServices;

namespace TimeCraft;

internal static partial class EditPixels
{
    const int Width = 3840;
    const int Height = 2160;
    const int PreviewScale = 3;
    const int PreviewWidth = Width / PreviewScale;
    const int PreviewHeight = Height / PreviewScale;
    const int LumaSamples = Width * Height;
    const int ChromaSamples = LumaSamples / 4;
    const int BlendOne = 1024;

    public static Frame Preview(Frame current, Frame? previous, BlendKind kind, double t,
        Subtitle? caption, bool fill, double opacity = 1, double previousOpacity = 1, CancellationToken ct = default, bool video = false)
    {
        var target = new byte[PreviewWidth * PreviewHeight * 4];
        bool fadeOut = previous != null && kind == BlendKind.Black && t < .5;
        Fit(fadeOut ? previous! : current, target, fill);
        double level = fadeOut ? previousOpacity : opacity;
        bool mix = video || previous != null || level != 1 || caption != null;
        if (mix) FilmTransfer.ToVideo(target, ct);
        if (level != 1) VideoMixer.FadePreview(target, level, ct);
        if (previous != null && kind == BlendKind.Black)
        {
            FadePreview(target, Weight(fadeOut ? 1 - t * 2 : t * 2 - 1));
        }
        else if (previous != null && kind is BlendKind.Dissolve or BlendKind.Wipe or BlendKind.PushLeft or BlendKind.WipeSoft)
        {
            var before = new byte[target.Length];
            Fit(previous, before, fill);
            FilmTransfer.ToVideo(before, ct);
            if (previousOpacity != 1) VideoMixer.FadePreview(before, previousOpacity, ct);
            if (kind is BlendKind.PushLeft or BlendKind.WipeSoft)
                VideoMixer.TransitionPreview(before, target, Transition(kind), t, ct);
            else if (kind == BlendKind.Dissolve)
                Mix<byte>(target, before, Weight(t));
            else
                Wipe<byte>(target, before, PreviewWidth * 4,
                    (int)Math.Round(PreviewWidth * Math.Clamp(t, 0, 1)) * 4);
        }

        if (caption != null && !string.IsNullOrWhiteSpace(caption.Text))
            OverlayPreview(target, Caption(caption).Preview.Cue(caption,null));

        if (mix && !video) FilmTransfer.ToScreen(target, ct);
        return current with { Bgra = target, Width = PreviewWidth, Height = PreviewHeight };
    }

    static VideoTransition Transition(BlendKind kind) =>
        kind == BlendKind.PushLeft ? VideoTransition.PushLeft : VideoTransition.WipeSoft;

    internal static void PreviewTitle(Frame current, Subtitle caption, int? frame=null) =>
        OverlayPreview(current.Bgra, Caption(caption).Preview.Cue(caption,frame));

    public static void Output(byte[] current, byte[]? previous, BlendKind kind, double t,
        Subtitle? caption, VideoSettings options, CancellationToken ct = default, int? frame=null)
    {
        if (current.Length != options.FrameBytes ||
            (previous != null && previous.Length != current.Length))
            throw new ArgumentException("剪辑合成的帧尺寸或像素格式异常。");

        if (previous != null && kind is BlendKind.PushLeft or BlendKind.WipeSoft)
        {
            VideoMixer.TransitionOutput(previous, current, Transition(kind), t, options, ct);
            if (caption == null) return;
            previous = null;
        }
        var mask = caption != null && !string.IsNullOrWhiteSpace(caption.Text)
            ? Caption(caption).Output.Cue(caption,frame) : null;
        if (options.Hevc)
        {
            // The Windows x64 target and the export stream both use little-endian samples.
            Yuv<ushort>(MemoryMarshal.Cast<byte, ushort>(current.AsSpan()),
                MemoryMarshal.Cast<byte, ushort>(previous.AsSpan()), kind, t, mask, 4);
        }
        else
        {
            Yuv<byte>(current, previous.AsSpan(), kind, t, mask, 1);
        }
    }

    static void Fit(Frame source, byte[] target, bool fill)
    {
        var opaque = MemoryMarshal.Cast<byte, uint>(target.AsSpan());
        opaque.Fill(0xff000000u);
        var pixels = MemoryMarshal.Cast<byte, uint>(source.Bgra.AsSpan());
        if (source.Width == PreviewWidth && source.Height == PreviewHeight)
        {
            for (int i = 0; i < opaque.Length; i++) opaque[i] = pixels[i] | 0xff000000u;
            return;
        }

        double sx = PreviewWidth / (double)source.Width;
        double sy = PreviewHeight / (double)source.Height;
        double scale = fill ? Math.Max(sx, sy) : Math.Min(sx, sy);
        double left = (PreviewWidth - source.Width * scale) / 2;
        double top = (PreviewHeight - source.Height * scale) / 2;
        int firstX = Math.Max(0, (int)Math.Ceiling(left - .5));
        int lastX = Math.Min(PreviewWidth, (int)Math.Ceiling(PreviewWidth - left - .5));
        int firstY = Math.Max(0, (int)Math.Ceiling(top - .5));
        int lastY = Math.Min(PreviewHeight, (int)Math.Ceiling(PreviewHeight - top - .5));
        var columns = new (int First, int Next, int Weight)[Math.Max(0, lastX - firstX)];
        for (int x = firstX; x < lastX; x++)
        {
            double position = Math.Clamp((x + .5 - left) / scale - .5, 0, source.Width - 1);
            int first = (int)position;
            columns[x - firstX] = (first, Math.Min(first + 1, source.Width - 1), Weight(position - first));
        }

        for (int y = firstY; y < lastY; y++)
        {
            double position = Math.Clamp((y + .5 - top) / scale - .5, 0, source.Height - 1);
            int first = (int)position;
            int verticalWeight = Weight(position - first);
            var upper = pixels.Slice(first * source.Width, source.Width);
            var lower = pixels.Slice(Math.Min(first + 1, source.Height - 1) * source.Width, source.Width);
            var row = opaque.Slice(y * PreviewWidth + firstX, columns.Length);
            for (int x = 0; x < row.Length; x++)
            {
                var (a, b, horizontalWeight) = columns[x];
                uint u = MixRgb(upper[a], upper[b], horizontalWeight);
                uint l = MixRgb(lower[a], lower[b], horizontalWeight);
                row[x] = MixRgb(u, l, verticalWeight) | 0xff000000u;
            }
        }
    }

    static uint MixRgb(uint a, uint b, int weight)
    {
        // Two 16-bit lanes hold blue and red independently after reducing the weight to 8 bits.
        uint right = ((uint)weight + 2) >> 2;
        uint left = 256 - right;
        uint rb = (((a & 0xff00ffu) * left + (b & 0xff00ffu) * right + 0x800080u) >> 8) & 0xff00ffu;
        uint g = (((a & 0xff00u) * left + (b & 0xff00u) * right + 0x8000u) >> 8) & 0xff00u;
        return rb | g;
    }

    static void FadePreview(Span<byte> image, int weight)
    {
        for (int p = 0; p < image.Length; p += 4)
        {
            image[p] = (byte)Lerp(0, image[p], weight);
            image[p + 1] = (byte)Lerp(0, image[p + 1], weight);
            image[p + 2] = (byte)Lerp(0, image[p + 2], weight);
        }
    }

    static void Yuv<T>(Span<T> current, ReadOnlySpan<T> previous, BlendKind kind, double t,
        Coverage? caption, int depthScale) where T : unmanaged, IBinaryInteger<T>
    {
        var y = current[..LumaSamples];
        var u = current.Slice(LumaSamples, ChromaSamples);
        var v = current[(LumaSamples + ChromaSamples)..];
        int black = 16 * depthScale;
        int neutral = 128 * depthScale;

        if (!previous.IsEmpty)
        {
            switch (kind)
            {
                case BlendKind.Dissolve:
                    Mix(current, previous, Weight(t));
                    break;
                case BlendKind.Black:
                    var image = t < .5 ? previous : current;
                    int weight = Weight(t < .5 ? 1 - t * 2 : t * 2 - 1);
                    Fade(y, image[..LumaSamples], black, weight);
                    Fade(current[LumaSamples..], image[LumaSamples..], neutral, weight);
                    break;
                case BlendKind.Wipe:
                    int boundary = (int)Math.Round(Math.Clamp(t, 0, 1) * (Width / 2)) * 2;
                    Wipe(y, previous[..LumaSamples], Width, boundary);
                    Wipe(current[LumaSamples..], previous[LumaSamples..], Width / 2, boundary / 2);
                    break;
            }
        }

        if (caption != null)
            OverlayYuv(y, u, v, caption, black, 219 * depthScale, neutral);
    }

    static int Weight(double t) => (int)Math.Round(Math.Clamp(t, 0, 1) * BlendOne);

    static int Lerp(int a, int b, int weight) =>
        (a * (BlendOne - weight) + b * weight + BlendOne / 2) >> 10;

    static void Mix<T>(Span<T> target, ReadOnlySpan<T> source, int weight)
        where T : unmanaged, IBinaryInteger<T>
    {
        for (int i = 0; i < target.Length; i++)
            target[i] = T.CreateTruncating(Lerp(int.CreateTruncating(source[i]),
                int.CreateTruncating(target[i]), weight));
    }

    static void Fade<T>(Span<T> target, ReadOnlySpan<T> source, int black, int weight)
        where T : unmanaged, IBinaryInteger<T>
    {
        for (int i = 0; i < target.Length; i++)
            target[i] = T.CreateTruncating(Lerp(black, int.CreateTruncating(source[i]), weight));
    }

    static void Wipe<T>(Span<T> target, ReadOnlySpan<T> source, int stride, int boundary)
    {
        for (int p = boundary; p < target.Length; p += stride)
            source.Slice(p, stride - boundary).CopyTo(target[p..]);
    }

    // Each mask stores total opacity and text coverage. Ink lives in BT.709
    // full-range R'G'B' for previews and studio-range Y'CbCr for final output.
    sealed record Coverage(byte[] Pixels, int X, int Y, int Width, int Height)
    {
        internal int Color {get;init;}=0xffffff;
        internal int Strength {get;init;}=255;
        internal int B=>FilmTransfer.VideoCode((byte)(Color & 255));
        internal int G=>FilmTransfer.VideoCode((byte)((Color >> 8) & 255));
        internal int R=>FilmTransfer.VideoCode((byte)((Color >> 16) & 255));
        internal Coverage Cue(Subtitle item,int? time)=>this with
        {
            Color=item.Look.Rgb,Strength=time.HasValue?item.WeightAt(time.Value):255
        };
    }
    sealed record CaptionMasks(Coverage Output, Coverage Preview);
    static int Attenuate(int value,int strength)=>(value*strength+127)/255;

    static void OverlayPreview(Span<byte> target, Coverage coverage)
    {
        int strength=coverage.Strength;
        if(strength==0)return;
        Span<int> ink=stackalloc int[] {coverage.B,coverage.G,coverage.R};
        for (int y = 0; y < coverage.Height; y++)
        {
            int row = ((coverage.Y + y) * PreviewWidth + coverage.X) * 4;
            int maskRow = y * coverage.Width * 2;
            for (int x = 0; x < coverage.Width; x++)
            {
                int alpha = Attenuate(coverage.Pixels[maskRow + x * 2],strength);
                if (alpha == 0) continue;
                int p = row + x * 4;
                int text=Attenuate(coverage.Pixels[maskRow+x*2+1],strength);
                for (int c=0;c<3;c++)
                    target[p+c]=(byte)((target[p+c]*(255-alpha)+text*ink[c]+127)/255);
            }
        }
    }

    static void OverlayYuv<T>(Span<T> luma, Span<T> u, Span<T> v, Coverage coverage,
        int black, int range, int neutral) where T : unmanaged, IBinaryInteger<T>
    {
        int strength=coverage.Strength;
        if(strength==0)return;
        var (yInk,uInk,vInk)=Ink(coverage,range/219);
        var pixels = coverage.Pixels;
        int stride = coverage.Width * 2;
        for (int y = 0; y < coverage.Height; y += 2)
        {
            int row=(coverage.Y+y)*Width+coverage.X;
            int chromaRow=(coverage.Y+y)/2*(Width/2)+coverage.X/2;
            int maskRow=y*stride;
            for (int x=0;x<coverage.Width;x+=2)
            {
                int p=maskRow+x*2;
                int a=Attenuate(pixels[p],strength),b=Attenuate(pixels[p+2],strength);
                int c=Attenuate(pixels[p+stride],strength),d=Attenuate(pixels[p+stride+2],strength);
                int alpha=a+b+c+d;
                if(alpha==0)continue;
                int ta=Attenuate(pixels[p+1],strength),tb=Attenuate(pixels[p+3],strength);
                int tc=Attenuate(pixels[p+stride+1],strength),td=Attenuate(pixels[p+stride+3],strength);
                OverlayLuma(ref luma[row+x],a,ta,black,yInk);
                OverlayLuma(ref luma[row+x+1],b,tb,black,yInk);
                OverlayLuma(ref luma[row+Width+x],c,tc,black,yInk);
                OverlayLuma(ref luma[row+Width+x+1],d,td,black,yInk);
                int chroma=chromaRow+x/2;
                int rest=1020-alpha, ink=neutral*alpha+510, text=ta+tb+tc+td;
                u[chroma]=T.CreateTruncating((int.CreateTruncating(u[chroma])*rest+ink+uInk*text)/1020);
                v[chroma]=T.CreateTruncating((int.CreateTruncating(v[chroma])*rest+ink+vInk*text)/1020);
            }
        }
    }

    // Merge both text masks per luma sample. Blending a second title into an
    // already subsampled chroma block would tint its untouched neighbours.
    readonly record struct TextInk(int Y,int Cb,int Cr);
    static TextInk Ink(Coverage c,int scale)
    {
        double l=.2126*c.R+.7152*c.G+.0722*c.B;
        return new((int)Math.Round(l*219*scale/255),
            (int)Math.Round((c.B-l)*224*scale/(255*1.8556)),
            (int)Math.Round((c.R-l)*224*scale/(255*1.5748)));
    }
    internal static void OutputTitles(byte[] image,Subtitle? lower,Subtitle? upper,VideoSettings settings,int time,CancellationToken ct)
    {
        if(lower==null||upper==null)
        {
            if((lower??upper) is {} one)Output(image,null,BlendKind.Cut,1,one,settings,ct,time);
            return;
        }
        ct.ThrowIfCancellationRequested();
        if(image.Length!=settings.FrameBytes)throw new InvalidDataException("标题画幅无效");
        var a=Caption(lower).Output.Cue(lower,time);
        var b=Caption(upper).Output.Cue(upper,time);
        if(settings.Hevc)OverlayBoth<ushort>(MemoryMarshal.Cast<byte,ushort>(image.AsSpan()),a,b,4,ct);
        else OverlayBoth<byte>(image,a,b,1,ct);
    }
    static (int Alpha,int Text) Sample(Coverage c,int x,int y)
    {
        int col=x-c.X,row=y-c.Y;
        if((uint)col>=(uint)c.Width||(uint)row>=(uint)c.Height)return (0,0);
        int index=(row*c.Width+col)*2;
        return(Attenuate(c.Pixels[index],c.Strength),Attenuate(c.Pixels[index+1],c.Strength));
    }
    static void OverlayBoth<T>(Span<T> image,Coverage bottom,Coverage top,int scale,CancellationToken ct) where T:unmanaged,IBinaryInteger<T>
    {
        var lo=Ink(bottom,scale);var hi=Ink(top,scale);
        const int unit=255*255,area=4*unit;
        int left=Math.Min(bottom.X,top.X),right=Math.Max(bottom.X+bottom.Width,top.X+top.Width);
        int low=Math.Min(bottom.Y,top.Y),high=Math.Max(bottom.Y+bottom.Height,top.Y+top.Height);
        for(int y=low;y<high;y+=2)
        {
            ct.ThrowIfCancellationRequested();
            if((uint)(y-bottom.Y)>=(uint)bottom.Height&&(uint)(y-top.Y)>=(uint)top.Height)continue;
            for(int x=left;x<right;x+=2)
            {
                int alpha=0,inkLo=0,inkHi=0;
                for(int j=0;j<4;j++)
                {
                    int xx=x+(j&1),yy=y+(j>>1);
                    var (a,m)=Sample(bottom,xx,yy);
                    var (b,n)=Sample(top,xx,yy);
                    if(a+b==0)continue;
                    int bg=(255-a)*(255-b),first=m*(255-b),last=n*255;
                    int index=yy*Width+xx;
                    image[index]=T.CreateTruncating((int.CreateTruncating(image[index])*bg+
                        16*scale*(unit-bg)+first*lo.Y+last*hi.Y+unit/2)/unit);
                    alpha+=unit-bg;inkLo+=first;inkHi+=last;
                }
                if(alpha==0)continue;
                int p=LumaSamples+(y/2)*(Width/2)+x/2;
                int baseValue=128*scale*alpha+area/2;
                image[p]=T.CreateTruncating((int.CreateTruncating(image[p])*(area-alpha)+baseValue+inkLo*lo.Cb+inkHi*hi.Cb)/area);
                p+=ChromaSamples;
                image[p]=T.CreateTruncating((int.CreateTruncating(image[p])*(area-alpha)+baseValue+inkLo*lo.Cr+inkHi*hi.Cr)/area);
            }
        }
    }

    static void OverlayLuma<T>(ref T sample, int alpha, int white, int black, int range)
        where T : unmanaged, IBinaryInteger<T>
    {
        if (alpha != 0)
            sample = T.CreateTruncating((int.CreateTruncating(sample) * (255 - alpha)
                + black * alpha + range * white + 127) / 255);
    }

    const int MaxCacheEntries = 8;
    const int MaxCacheBytes = 24 * 1024 * 1024;
    static readonly LinkedList<((string Text, int Size, int Position, CaptionStyle Look) Key, CaptionMasks Masks)> captions = new();
    static int captionBytes;

    static CaptionMasks Caption(Subtitle caption)
    {
        var key = (caption.Text, caption.Size, caption.Position, Look:caption.Look with{Rgb=0xffffff,Fade=0});
        lock (captions)
        {
            for (var node = captions.First; node != null; node = node.Next)
            {
                if (node.Value.Key != key) continue;
                captions.Remove(node);
                captions.AddFirst(node);
                return node.Value.Masks;
            }

            var output = Rasterize(key.Text, key.Size, key.Position,key.Look);
            var masks = new CaptionMasks(output, Downsample(output));
            int bytes = Bytes(masks);
            if (bytes <= MaxCacheBytes)
            {
                while (captions.Count >= MaxCacheEntries || captionBytes + bytes > MaxCacheBytes)
                {
                    captionBytes -= Bytes(captions.Last!.Value.Masks);
                    captions.RemoveLast();
                }
                captions.AddFirst((key, masks));
                captionBytes += bytes;
            }
            return masks;
        }
    }

    static int Bytes(CaptionMasks masks) => masks.Output.Pixels.Length + masks.Preview.Pixels.Length;

    static Coverage Downsample(Coverage source)
    {
        int width = source.Width / PreviewScale, height = source.Height / PreviewScale;
        var pixels = new byte[width * height * 2];
        int stride = source.Width * 2;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int p = y * PreviewScale * stride + x * PreviewScale * 2;
            int opacity = 0, white = 0;
            for (int dy = 0; dy < PreviewScale; dy++)
            for (int dx = 0; dx < PreviewScale; dx++)
            {
                int sample = p + dy * stride + dx * 2;
                opacity += source.Pixels[sample];
                white += source.Pixels[sample + 1];
            }
            int i = (y * width + x) * 2;
            pixels[i] = (byte)((opacity + 4) / 9);
            pixels[i + 1] = (byte)((white + 4) / 9);
        }
        return new Coverage(pixels, source.X / PreviewScale, source.Y / PreviewScale, width, height);
    }

    const int Alignment = 6;
    const int CaptionWidth = 3456;
    const int VerticalMargin = 132;
    const uint TextFlags = 0x1 | 0x10 | 0x800 | 0x2000; // CENTER | WORDBREAK | NOPREFIX | EDITCONTROL
    const uint MeasureText = 0x400; // CALCRECT
    const uint Blackness = 0x42;

    static Coverage Rasterize(string text, int requestedSize, int position,CaptionStyle look)
    {
        var dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new IOException("无法建立字幕绘制表面。");
        IntPtr font = IntPtr.Zero, bitmap = IntPtr.Zero;
        IntPtr initialFont = IntPtr.Zero;
        try
        {
            int size = Math.Clamp(requestedSize, 44, 260);
            int padding;
            int height;
            while (true)
            {
                font = CreateFontW(-size, 0, 0, 0, look.Bold?800:600, 0, 0, 0,
                    1, 0, 0, 4, 0, look.Font);
                if (font == IntPtr.Zero) throw new IOException("无法创建字幕字体。");
                var oldFont = SelectObject(dc, font);
                if (oldFont == IntPtr.Zero) throw new IOException("无法选择字幕字体。");
                if (initialFont == IntPtr.Zero) initialFont = oldFont;

                padding = AlignUp(Math.Max(look.Outline+2,Math.Max(6, size / 10)));
                var bounds = new Rect(0, 0, CaptionWidth - padding * 2, 0);
                DrawTextW(dc, text, text.Length, ref bounds, TextFlags | MeasureText);
                height = AlignUp(bounds.Bottom + padding * 2);
                if ((height <= Height - 2 * VerticalMargin && bounds.Right <= CaptionWidth - padding * 2)
                    || size <= 16)
                    break;

                SelectObject(dc, initialFont);
                DeleteObject(font);
                font = IntPtr.Zero;
                size = Math.Max(16, size * 4 / 5);
            }
            height = Math.Min(height, Height - 2 * VerticalMargin);

            var info = new DibHeader
            {
                Size = (uint)Marshal.SizeOf<DibHeader>(), Width = CaptionWidth, Height = -height,
                Planes = 1, BitCount = 32
            };
            bitmap = CreateDIBSection(dc, ref info, 0, out var bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero || SelectObject(dc, bitmap) == IntPtr.Zero)
                throw new IOException("无法建立字幕像素缓冲区。");

            SetBkMode(dc, 1); // TRANSPARENT
            SetTextColor(dc, 0xffffff);
            int stroke = look.Outline < 0 ? Math.Max(2, size / 19) : look.Outline;
            int diagonal = Math.Max(1, (int)Math.Round(stroke * .707));
            (int X, int Y)[] outline =
            [
                (-stroke, 0), (stroke, 0), (0, -stroke), (0, stroke),
                (-diagonal, -diagonal), (diagonal, -diagonal), (-diagonal, diagonal), (diagonal, diagonal)
            ];
            ClearCaption(dc, height);
            if(stroke>0)
            {
                // A wide outline must also include intermediate offsets.
                for(int step=1;step<look.Outline;step+=2)
                    foreach(var (dx,dy) in outline)
                        DrawCaption(dc,text,padding,height,(int)Math.Round(dx*(double)step/stroke),(int)Math.Round(dy*(double)step/stroke));
                foreach (var (dx, dy) in outline) DrawCaption(dc, text, padding, height, dx, dy);
            }
            GdiFlush();

            var row = new byte[CaptionWidth * 4];
            var coverage = new byte[CaptionWidth * height * 2];
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(bits, y * row.Length), row, 0, row.Length);
                for (int x = 0; x < CaptionWidth; x++)
                    coverage[(y * CaptionWidth + x) * 2] = row[x * 4];
            }

            ClearCaption(dc, height);
            DrawCaption(dc, text, padding, height, 0, 0);
            GdiFlush();
            int firstX = CaptionWidth, lastX = 0;
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(bits, y * row.Length), row, 0, row.Length);
                for (int x = 0; x < CaptionWidth; x++)
                {
                    int i = (y * CaptionWidth + x) * 2;
                    byte white = row[x * 4];
                    int alpha = white + (coverage[i] * (255 - white) + 127) / 255;
                    if (alpha == 0) continue;
                    coverage[i] = (byte)alpha;
                    coverage[i + 1] = white;
                    firstX = Math.Min(firstX, x);
                    lastX = Math.Max(lastX, x + 1);
                }
            }

            if (lastX <= firstX) return new Coverage([], 0, 0, 0, 0);
            int surround=look.Backdrop>0?padding:0;
            firstX = Math.Max(0,firstX-surround) / Alignment * Alignment;
            lastX = AlignUp(Math.Min(CaptionWidth,lastX+surround));
            int width = lastX - firstX;
            int top = position switch
            {
                1 => (Height - height) / 2 / Alignment * Alignment,
                2 => VerticalMargin,
                _ => Height - VerticalMargin - height
            };
            var cropped = new byte[width * height * 2];
            for (int y = 0; y < height; y++)
                coverage.AsSpan((y * CaptionWidth + firstX) * 2, width * 2)
                    .CopyTo(cropped.AsSpan(y * width * 2));
            if(look.Backdrop>0)
                for(int i=0;i<cropped.Length;i+=2)
                    cropped[i]=(byte)(cropped[i]+((255-cropped[i])*look.Backdrop+50)/100);
            return new Coverage(cropped, (Width - CaptionWidth) / 2 + firstX, top, width, height);
        }
        finally
        {
            DeleteDC(dc);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (font != IntPtr.Zero) DeleteObject(font);
        }
    }

    static int AlignUp(int value) => (value + Alignment - 1) / Alignment * Alignment;

    static void ClearCaption(IntPtr dc, int height)
    {
        if (!PatBlt(dc, 0, 0, CaptionWidth, height, Blackness))
            throw new IOException("无法清空字幕绘制表面。");
    }

    static void DrawCaption(IntPtr dc, string text, int padding, int height, int dx, int dy)
    {
        var bounds = new Rect(padding + dx, padding + dy,
            CaptionWidth - padding + dx, height - padding + dy);
        DrawTextW(dc, text, text.Length, ref bounds, TextFlags);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Rect(int left, int top, int right, int bottom)
    {
        public int Left = left, Top = top, Right = right, Bottom = bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DibHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageBytes;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [DllImport("gdi32.dll", ExactSpelling = true)]
    static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFontW(int height, int width, int angle, int orientation, int weight,
        uint italic, uint underline, uint strikeout, uint charset, uint outputPrecision,
        uint clipPrecision, uint quality, uint pitchAndFamily, string face);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    static extern IntPtr CreateDIBSection(IntPtr dc, ref DibHeader info, uint usage,
        out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    static extern int SetBkMode(IntPtr dc, int mode);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    static extern uint SetTextColor(IntPtr dc, uint rgb);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    static extern bool PatBlt(IntPtr dc, int x, int y, int width, int height, uint rop);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    static extern bool GdiFlush();

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern int DrawTextW(IntPtr dc, string text, int length, ref Rect rect, uint flags);
}
