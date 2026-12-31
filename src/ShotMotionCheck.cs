using System.Runtime.InteropServices;
using System.Text.Json;

namespace TimeCraft;

internal static class ShotMotionCheck
{
    internal static void Run(Action<bool,string> check)
    {
        var neutral=new ShotMotion();
        check(neutral.Valid && neutral.Count(0)==0 && Sources(neutral,10,14).SequenceEqual([10,11,12,13]),
            "空区间及默认速度保持原片逐帧对应");
        check(Sources(new(50),10,14).SequenceEqual([10,10,11,11,12,12,13,13]),
            "半速只重复原帧并保留首尾");
        check(Sources(new(400),10,19).SequenceEqual([10,14,18]),
            "四倍速只取已有帧并保留首尾");
        check(Sources(new(150,true),10,14).SequenceEqual(Sources(new(150),10,14).Reverse()),
            "中点舍入相等时倒放仍使用同一组源帧");
        check(Sources(new(800),10,14).SequenceEqual([10]) && Sources(new(800,true),10,14).SequenceEqual([13]),
            "压到单帧时取得对应播放方向的起始帧");
        check(new ShotMotion(25).Count(9)==36 && Sources(new(25,true),17,18).SequenceEqual([17,17,17,17]),
            "最慢速度与单张来源的扩展");
        var fastest=new ShotMotion(800);
        check(fastest.Source(0,int.MaxValue,fastest.Count(int.MaxValue)-1)==int.MaxValue-1 &&
            !new ShotMotion(25).ValidFor(int.MaxValue), "超长输入的帧号不溢出且拒绝无法表示的时长");
        var flash=new[] { false,false,true,false,false,false,false,false,true };
        var slowFlash=Sources(new(50,true),0,flash.Length).Select(i=>flash[i]).ToArray();
        check(slowFlash.Take(2).All(v=>v) && slowFlash.Count(v=>v)==4 &&
            Sources(new(400),0,flash.Length).Select(i=>flash[i]).SequenceEqual([false,false,true]),
            "瞬时亮点跟随抽取的原帧，变速不会在帧间合成信号");

        var preview=Gradient(9,7);
        var master=Gradient16(27,21);
        var beforePreview=(byte[])preview.Bgra.Clone();
        var beforeMaster=(byte[])master.Rgb16.Clone();
        check(ReferenceEquals(neutral.Apply(preview,0,1,default),preview) &&
            ReferenceEquals(neutral.Apply(master,0,1,default),master), "默认运镜复用像素缓冲");
        var corner=new ShotMotion(Zoom0:2,Zoom1:2,X0:0,Y0:0,X1:1,Y1:1);
        var first=corner.Apply(preview,0,5,default);
        var last=corner.Apply(preview,4,5,default);
        check(first.Bgra.AsSpan(0,4).SequenceEqual(preview.Bgra.AsSpan(0,4)) &&
            last.Bgra.AsSpan(last.Bgra.Length-4).SequenceEqual(preview.Bgra.AsSpan(preview.Bgra.Length-4)),
            "左上及右下关键帧贴边且不引入边框像素");
        check((first.Width,first.Height,first.OriginalWidth,first.OriginalHeight,first.Kind,first.Millis)==
            (preview.Width,preview.Height,preview.OriginalWidth,preview.OriginalHeight,preview.Kind,preview.Millis),
            "取景保留预览尺寸和来源信息");
        var ease=corner with { X0=.25,X1=.75,Y0=.5,Y1=.5 };
        var linear=ease with { Smooth=false };
        check(ease.Apply(preview,0,5,default).Bgra.SequenceEqual(linear.Apply(preview,0,5,default).Bgra) &&
            ease.Apply(preview,4,5,default).Bgra.SequenceEqual(linear.Apply(preview,4,5,default).Bgra) &&
            ease.Apply(preview,1,5,default).Bgra[4*(3*9+4)+2]<linear.Apply(preview,1,5,default).Bgra[4*(3*9+4)+2],
            "缓入缓出与线性使用同一首尾，四分之一处的取景不同");

        var zoom=new ShotMotion(Zoom0:2.5,Zoom1:2.5);
        var small=zoom.Apply(preview,0,1,default);
        var large=zoom.Apply(master,0,1,default);
        var rgb=MemoryMarshal.Cast<byte,ushort>(large.Rgb16);
        int maxError=0;
        for (int y=0;y<small.Height;y++)
            for (int x=0;x<small.Width;x++)
                for (int c=0;c<3;c++)
                {
                    int p=4*(y*small.Width+x)+2-c;
                    int m=3*((3*y+1)*large.Width+3*x+1)+c;
                    maxError=Math.Max(maxError,Math.Abs(small.Bgra[p]-(int)Math.Round(rgb[m]/257d)));
                }
        check(maxError<=1 && (large.Width,large.Height)==(master.Width,master.Height) &&
            rgb[0]>255, "代理 BGRA 与原画 RGB16 归一化取景一致");
        check(preview.Bgra.SequenceEqual(beforePreview) && master.Rgb16.SequenceEqual(beforeMaster) &&
            !ReferenceEquals(small.Bgra,preview.Bgra) && !ReferenceEquals(large.Rgb16,master.Rgb16),
            "预览与原画重采样不修改或别名输入像素");

        int maxZoom=(int)ShotMotion.MaxZoom;
        var extreme=new ShotMotion(Zoom0:maxZoom,Zoom1:maxZoom,X0:0,Y0:1);
        byte[] tiny16=[123,200,171,176,5,0];
        byte[] tiny8=[33,71,85,144];
        var oneMaster=new MasterImage(1,1,tiny16);
        var onePreview=new Frame(tiny8,1,1,1,1,"合成",0);
        check(extreme.Apply(oneMaster,0,1,default).Rgb16.SequenceEqual(tiny16) &&
            extreme.Apply(onePreview,0,1,default).Bgra.SequenceEqual(tiny8),
            "单像素、最大变焦、透明度与 16 位低位精度");

        var star=new Frame(new byte[17*13*4],17,13,17,13,"合成",0);
        star.Bgra[4*(6*17+8)]=221;
        var expanded=zoom.Apply(star,0,1,default);
        check(expanded.Bgra.Max()==221 && expanded.Bgra.Count(v=>v>0)>1 &&
            expanded.Bgra.AsSpan(0,4*17).IndexOfAnyExcept((byte)0)<0 &&
            expanded.Bgra.AsSpan(expanded.Bgra.Length-4*17).IndexOfAnyExcept((byte)0)<0,
            "高反差点扩展保持峰值且远离亮点的边缘不增亮");
        var striped=Gradient(21,73);
        var across=corner.Apply(striped,2,5,default);
        check(across.Bgra[(31*21+10)*4+1]<across.Bgra[(32*21+10)*4+1] &&
            across.Bgra[(63*21+10)*4+1]<across.Bgra[(64*21+10)*4+1],
            "并行分区的相邻行保持同一连续梯度");

        const int origin=3, raw=23;
        var whole=new ShotMotion(175,true,1.2,4.2,.35,.8,.95,.1);
        int total=whole.Count(raw);
        var left=whole.Slice(raw,0,5);
        var right=whole.Slice(raw,5,total);
        var nested=right.Slice(raw,2,6).Slice(raw,1,3);
        check(Sources(left,origin,origin+raw).Concat(Sources(right,origin,origin+raw))
            .SequenceEqual(Sources(whole,origin,origin+raw)) &&
            Sources(nested,origin,origin+raw).SequenceEqual(Sources(whole,origin,origin+raw).Skip(8).Take(2)),
            "变速倒放后多次切分保留原抽帧相位");
        check(Enumerable.Range(0,nested.Count(raw)).All(i=>
            nested.Apply(preview,i,nested.Count(raw),default).Bgra
                .SequenceEqual(whole.Apply(preview,8+i,total,default).Bgra) &&
            nested.Apply(master,i,nested.Count(raw),default).Rgb16
                .SequenceEqual(whole.Apply(master,8+i,total,default).Rgb16)),
            "反序嵌套切分保留两种画质的运镜进度");
        var compact=nested.Compact(origin,origin+raw);
        int compactCount=compact.Motion.Count(compact.End-compact.Start);
        int[] selected=Sources(nested,origin,origin+raw);
        check(compact.Motion.WindowTotal==0 && compact.Motion.Reverse &&
            compact.Start==selected.Min() && compact.End==selected.Max()+1 &&
            whole.Compact(origin,origin+raw)==(origin,origin+raw,whole),
            "改速前以实际首尾帧重定切段的原片范围并保留完整选区");
        check(compact.Motion.Apply(preview,0,compactCount,default).Bgra
                .SequenceEqual(nested.Apply(preview,0,nested.Count(raw),default).Bgra) &&
            compact.Motion.Apply(master,compactCount-1,compactCount,default).Rgb16
                .SequenceEqual(nested.Apply(master,nested.Count(raw)-1,nested.Count(raw),default).Rgb16),
            "改速前重定切段保留首尾运镜位置");
        var repeated=new ShotMotion(25,true).Slice(3,0,2).Compact(8,11);
        check(repeated.Start==10 && repeated.End==11 && repeated.Motion.WindowTotal==0,
            "切段的重复原帧可重定为单张原片");
        var reopened=JsonSerializer.Deserialize<ShotMotion>(JsonSerializer.Serialize(nested));
        check(reopened==nested && reopened.ValidFor(raw) &&
            !JsonSerializer.Serialize(neutral).Contains("Window"), "切分区间可持久化且默认省略");

        check(!new ShotMotion(0).Valid && !new ShotMotion(801).Valid &&
            !new ShotMotion(Zoom0:double.NaN).Valid && !new ShotMotion(Zoom1:double.PositiveInfinity).Valid &&
            !new ShotMotion(X0:-.01).Valid && !new ShotMotion(Y1:1.01).Valid &&
            !new ShotMotion { WindowEnd=3 }.Valid && !nested.ValidFor(raw+3) && !neutral.ValidFor(-1),
            "拒绝越界速度、非法关键帧及损坏的切分窗口");
        check(Throws<InvalidDataException>(()=>nested.Count(raw+3)) &&
            Throws<InvalidDataException>(()=>nested.Apply(preview,0,total,default)) &&
            Throws<ArgumentOutOfRangeException>(()=>whole.Source(origin,origin+raw,total)) &&
            Throws<ArgumentOutOfRangeException>(()=>whole.Source(-1,origin+raw,0)) &&
            Throws<ArgumentOutOfRangeException>(()=>whole.Slice(raw,2,2)),
            "拒绝不匹配的切分时长、源范围和局部索引");
        check(Throws<InvalidDataException>(()=>zoom.Apply(preview with { Bgra=[] },0,1,default)) &&
            Throws<InvalidDataException>(()=>zoom.Apply(master with { Width=int.MaxValue, Height=int.MaxValue },0,1,default)),
            "像素缓冲错误与极端非法尺寸在分配前被拒绝");
        var stop=new CancellationToken(true);
        check(Throws<OperationCanceledException>(()=>neutral.Apply(preview,0,1,stop)) &&
            Throws<OperationCanceledException>(()=>zoom.Apply(master,0,1,stop)), "两种像素入口均遵守取消");
    }

    static int[] Sources(ShotMotion motion, int start, int end)=>
        Enumerable.Range(0,motion.Count(end-start)).Select(i=>motion.Source(start,end,i)).ToArray();

    static bool Throws<T>(Action action) where T:Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    static double Level(int channel, double x, double y)=>channel switch
    {
        0=>20+7*x+5*y,
        1=>20+x+2*y,
        _=>30+2*x+2*y
    };

    static Frame Gradient(int width, int height)
    {
        var pixels=new byte[width*height*4];
        for (int y=0;y<height;y++)
            for (int x=0;x<width;x++)
            {
                int p=(y*width+x)*4;
                for (int c=0;c<3;c++) pixels[p+c]=(byte)Math.Min(255,Level(2-c,x,y));
                pixels[p+3]=200;
            }
        return new(pixels,width,height,width*3,height*3,"合成",23);
    }

    static MasterImage Gradient16(int width, int height)
    {
        var pixels=new byte[width*height*6];
        var values=MemoryMarshal.Cast<byte,ushort>(pixels);
        for (int y=0;y<height;y++)
            for (int x=0;x<width;x++)
                for (int c=0;c<3;c++)
                    values[(y*width+x)*3+c]=(ushort)Math.Round(257*Level(c,(x-1)/3d,(y-1)/3d));
        return new(width,height,pixels);
    }
}
