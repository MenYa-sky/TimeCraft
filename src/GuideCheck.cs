using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void CheckGuideMath(Action<bool,string> check)
    {
        CheckGuideSamples(check);
        RidgeGuide.Check(check);
        FacadeGuide.Check(check);
        const int w=80,h=42;
        byte[] Run(BrushGuide kind,float r,float g,float b,int strength=75)
        {
            var patch=new GuidePatch(w,h,true);
            for(int i=0;i<w*h;i++)
            {
                if(i%w is >=30 and <50)patch.Set(i,r,g,b);
                else patch.Set(i,70,70,70);
            }
            return patch.Connected(Enumerable.Repeat((byte)255,w*h).ToArray(),20,10,kind,strength,default);
        }
        int center=10*w+40;
        check(Run(BrushGuide.Luminance,130,52,70)[center]==255&&Run(BrushGuide.Color,130,52,70)[center]==0,
            "equal luma, different color");
        check(Run(BrushGuide.Color,140,140,140)[center]==255&&Run(BrushGuide.Luminance,140,140,140)[center]==0,
            "equal chroma, different brightness");
        var blocked=Run(BrushGuide.Combined,190,110,100);
        check(blocked[center-15]==255&&blocked[center+20]==0,"same color behind wall remains disconnected");
        check(Run(BrushGuide.Building,89,89,89)[center]==0&&Run(BrushGuide.Building,89,89,89,10)[center]>0,
            "coherent low contrast outline and adjustable protection");
        // A diagonal roof, a one-pixel aerial and a sky gap.
        var roof=new GuidePatch(w,h,true);
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            float v=y>=10+x/5||x==19&&y>3?58:148;
            roof.Set(y*w+x,v,v,v);
        }
        var building=roof.Connected(Enumerable.Repeat((byte)255,w*h).ToArray(),12,30,BrushGuide.Building,75,default);
        check(building[7*w+19]==255&&building[7*w+20]==0&&building[23*w+70]==0&&building[24*w+70]==255,
            "sloped roof and one-pixel antenna");
        // Same scene in very low contrast. The old matte misses the aerial
        // and contains an isolated false sky region inside the building.
        var dusk=new GuidePatch(w,h,true);
        var target=new byte[w*h];
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            bool inside=y>=18||x==19&&y>=4;
            float v=inside?38:54;
            int i=y*w+x;
            dusk.Set(i,v,v,v);
            if(y>=18&&!(x>=27&&x<38&&y>=24&&y<34))target[i]=255;
        }
        var side=dusk.Connected(Enumerable.Repeat((byte)255,w*h).ToArray(),16,27,BrushGuide.Building,75,default,target);
        check(side[5*w+19]>0&&side[5*w+20]==0&&side[30*w+32]==255&&
            Enumerable.Range(0,w).All(x=>side[2*w+x]==0),"dusk exterior, thin antenna and enclosed glass");
        var stamp=new GuideStamp(2,2,2,1,[255,128],false);
        var a=new byte[16];var ceiling=Enumerable.Repeat((byte)160,16).ToArray();
        stamp.Apply(a,4,4,1,ceiling,default);
        check(a[10]==160&&a[11]==80&&a.Sum(v=>(int)v)==240,"gradient ceiling and feather");
        var ground=new byte[]{70,110};var sky=new byte[]{185,145};
        new GuideStamp(0,0,2,1,[136,170],true).Apply(ground,2,1,1,null,default);
        new GuideStamp(0,0,2,1,[136,170],false).Apply(sky,2,1,2,null,default);
        check(ground[0]+sky[0]==255&&ground[1]+sky[1]==255,"complementary structural brush polarity");
    }

    static void CheckGuideSamples(Action<bool,string> check)
    {
        const int w=40,h=32;
        var current=new TimeClip("","guide",w,h,1,0,1,1,new int[w],["test"],new StackInput[1]);
        var rgb=new float[3*w*h];
        var rgba=new byte[8*w*h];
        var encoded=MemoryMarshal.Cast<byte,ushort>(rgba);
        for(int i=0;i<w*h;i++)
        for(int c=0;c<3;c++)
        {
            int code=(i%w<20?35:214)+c*12;
            encoded[4*i+c]=(ushort)(257*code);
            rgb[3*i+c]=MathF.Pow((code/255f+.055f)/1.055f,2.4f);
        }
        var pinned=GCHandle.Alloc(rgb,GCHandleType.Pinned);
        ProofSource raw;
        try{raw=ProofSource.FromFrame(current,0,w,h,pinned.AddrOfPinnedObject(),null,default);}
        finally{pinned.Free();}
        var tiff=ProofSource.FromFrame(current,0,w,h,0,rgba,default);
        float[] Read(ProofSource source)=>source.ReadGuide(17,4,8,6,false,default).Luma;
        check(Read(raw).Zip(Read(tiff)).All(p=>Math.Abs(p.First-p.Second)<.001f)&&
            Math.Abs(Read(raw)[0]-(.2126f*35+.7152f*47+.0722f*59))<.001f,"neutral RGB32F and RGBA16 sample agreement");
        var stroke=new RepairStroke(1,8,25,[new(17.5,16.5),new(28.5,16.5)]);
        var blank=new byte[w*h];
        RepairStroke Guided(ProofSource source,int budget,CancellationToken ct)=>
            GuideStamp.Prepare(source,w,h,5,blank,stroke,BrushGuide.Combined,75,budget,ct);
        var frozen=Guided(tiff,GuideStamp.DraftLimit,default);
        var other=Guided(raw,GuideStamp.DraftLimit,default);
        var mask=new byte[w*h];frozen.Apply(mask,w,h,default);
        check(frozen.Stamp!.Weights.SequenceEqual(other.Stamp!.Weights)&&mask[16*w+19]==255&&
            mask[16*w+20]==0&&mask[16*w+27]==0,"neutral guided footprints and real edge stop");
        var painted=GradientRepair.Paint(null,w,h,[frozen],default);
        check(painted.Floor.Decode(w*h,null).SequenceEqual(mask),"guided gradient retains frozen footprint");
        bool canceled=false,limited=false;
        try{Guided(raw,0,default);}catch(InvalidDataException){limited=true;}
        try{Guided(raw,1_000,new CancellationToken(true));}catch(OperationCanceledException){canceled=true;}
        check(canceled&&limited&&blank.All(v=>v==0),"guide budget and cancellation preserve inputs");
    }

    async Task CheckGuidedDraft(bool day,byte[] before,int w,int h,StreamWriter log,Action<bool,string> check)
    {
        var source=proofSource!;
        string tag=day?"day":"night";
        var kind=day?BrushGuide.Windows:BrushGuide.Ridge;
        RepairMode.SelectedIndex=1;
        RepairGuide.SelectedIndex=(int)kind;
        RepairStroke stroke=day?new(1,30,15,[new(5434.5,1967.5),new(5492.5,1961.5)]):
            new(2,44,15,[new(1830.5,4540.5),new(1960.5,4565.5),new(2130.5,4565.5)]);
        RepairRadius.Value=stroke.Radius;RepairFeather.Value=stroke.Feather;
        check(ActiveGuide==kind&&RepairMode.SelectedIndex+1==stroke.Mode&&RepairMode.IsEnabled!=day,
            "structural mode and target");
        await Task.Delay(100);
        await Snapshot($"guide-{tag}-before.png");
        var timer=Stopwatch.StartNew();
        await ShowRepair(stroke,ActiveGuide);
        var draft=proofAlpha!;
        check(repairStrokes.Count==1&&repairStrokes[0].Stamp!=null,$"guided draft {timer.ElapsedMilliseconds}ms "+ProofStatus.Text);
        await Snapshot($"guide-{tag}-draft.png");
        var plain=before.ToArray();
        stroke.Apply(plain,w,h,default);
        var original=new byte[w*h];
        (stroke with{Mode=1}).Apply(original,w,h,default);
        int changed=0,escaped=0,open=0,plainOpen=0;
        for(int i=0;i<draft.Length;i++)
        {
            if(draft[i]!=before[i]){changed++;if(original[i]==0)escaped++;}
            int y=i/w;
            if((day?y<1938:y<4510)&&original[i]!=0)
            {
                if(plain[i]!=before[i])plainOpen++;
                if(draft[i]!=before[i])open++;
            }
        }
        int Residual(byte[] a)
        {
            int sum=0;
            for(int x=day?5436:2042;x<=(day?5490:2126);x++)
            for(int y=day?1959:4564;y<=(day?1969:4566);y++)
                sum+=day?255-a[y*w+x]:a[y*w+x];
            return sum;
        }
        var previous=before.ToArray();
        var older=stroke with{Mode=day?4:3};
        older.Apply(previous,w,h,default);
        log.WriteLine($"sky weight sum original {Residual(before)}, old tool same footprint {Residual(previous)}, guided {Residual(draft)}");
        check(changed>0&&escaped==0&&plainOpen>0&&open==0,$"changed {changed}, outside brush {escaped}, open area plain {plainOpen}, guided {open}");
        check(Residual(draft)<Residual(previous),"target strip improvement over unguided cleanup");
        await ShowRepair(null);
        check(proofAlpha==before&&repairStrokes.Count==0&&RepairStrokeRedo.IsEnabled,"guided undo");
        RepairStrokeRedoClick(RepairStrokeRedo,new Microsoft.UI.Xaml.RoutedEventArgs());await proofTask;
        check(pendingRedo.Count==0&&proofAlpha!.SequenceEqual(draft),"guided redo exact");
        await ShowRepair(null);
        if(day)
        {
            RepairGuide.SelectedIndex=(int)BrushGuide.Building;
            RepairStroke wall=new(1,42,10,[new(5502.5,1980.5),new(5502.5,2075.5)]);
            RepairRadius.Value=wall.Radius;RepairFeather.Value=wall.Feather;
            await ShowRepair(wall,ActiveGuide);
            var facade=proofAlpha!;
            int inside=0,sky=0;
            for(int y=1984;y<2040;y++)
            for(int x=5480;x<5540;x++)
            {
                int i=y*w+x;
                if(facade[i]==before[i])continue;
                if(x>=5534)sky++;
                if(x<=5511)inside++;
            }
            await Snapshot("guide-day-building.png");
            check(inside>0&&sky==0,$"wall snap interior {inside}, outside {sky} "+ProofStatus.Text);
            await ShowRepair(null);
            RepairGuide.SelectedIndex=(int)kind;
            RepairRadius.Value=stroke.Radius;RepairFeather.Value=stroke.Feather;
        }
        await ShowRepair(stroke,ActiveGuide);
        check(pendingRedo.Count==0&&proofAlpha!.SequenceEqual(draft),"new stroke clears redo and repeats deterministically");
    }
}
