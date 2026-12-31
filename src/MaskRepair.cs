using System.Text.Json;

namespace TimeCraft;

// max(floor, retention * animated shape) preserves both the original geometry
// interpolation and the order of overlapping add/erase strokes.
internal sealed record GradientRepair(EdgePlane Floor,EdgePlane Keep)
{
    // Only the storage representation pairs Mapping with the original planes.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RasterPose? Mapping {get;init;}
    internal GradientRepair? Basis {get;init;}
    internal RasterPose? Pose {get;init;}
    internal static GradientRepair Paint(GradientRepair? old,int w,int h,RepairStroke[] strokes,CancellationToken ct,
        RasterPose? pose=null)
    {
        var a=old?.Floor.Decode(w*h,null)??new byte[w*h];
        byte[] b;
        if(old==null){b=new byte[w*h];Array.Fill(b,(byte)255);}
        else b=old.Keep.Decode(w*h,null);
        foreach(var stroke in strokes)
        {
            if(stroke.Mode is not (1 or 2))throw new InvalidOperationException("渐变只支持添加和擦除");
            stroke.Apply(a,w,h,ct,pose:pose);
            if(stroke.Mode==2)stroke.Apply(b,w,h,ct,pose:pose);
        }
        return new(EdgePlane.Encode(a,null),EdgePlane.Encode(b,null));
    }
}

internal static class MaskRepair
{
    internal static bool Gradient(TimeKeys recipe,int overlay)=>overlay is 2 or 4||
        overlay>=5&&recipe.Grades![overlay-5].Kind is 1 or 2;

    // Upgrade an unrefined clip from its actual master matte, without running
    // automatic segmentation on a new reference or sampling the JPEG proxy.
    internal static EdgeSet Basis(TimeClip clip,TimeKeys recipe,int index,int w,int h,CancellationToken ct)
    {
        if(recipe.Edge!=null)return recipe.Edge;
        var sky=ProofMask.Render(clip,recipe,index,1,w,h,ct);
        return new(w,h,clip.Source?.Raw==true?(Math.Max(w,h)+1279)/1280:0,index,EdgePlane.Encode(sky,null));
    }

    internal static TimeKeys Apply(TimeClip clip,TimeKeys recipe,int index,int overlay,int w,int h,
        RepairStroke[] strokes,Action<string> report,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tracks=recipe.Grades?.ToArray()??[];
        if(strokes.Length is <1 or >128||overlay<1||overlay>4+tracks.Length||
            overlay>=5&&tracks[overlay-5].Kind==0)throw new InvalidDataException("请选择要修正的蒙版");
        var edge=Basis(clip,recipe,index,w,h,ct);
        if(edge.Width!=w||edge.Height!=h)throw new InvalidDataException("蒙版与原片尺寸不符");
        edge.CheckBudget(tracks);
        int n=w*h;
        static void Invert(byte[] data)
        {
            for(int i=0;i<data.Length;i++)data[i]=(byte)(255-data[i]);
        }
        if(overlay is 1 or 3)
        {
            var data=edge.Sky.Decode(n,null);
            if(overlay==3)Invert(data);
            foreach(var stroke in strokes)stroke.Apply(data,w,h,ct);
            if(overlay==3)Invert(data);
            edge=edge with{Sky=EdgePlane.Encode(data,null,true)};
        }
        else if(Gradient(recipe,overlay))
        {
            var old=overlay switch{2=>edge.Upper,4=>edge.Lower,_=>tracks[overlay-5].Repair};
            var fix=overlay>=5&&tracks[overlay-5].Motion!=null?
                MotionRepair.PaintGradient(edge,tracks[overlay-5],index,recipe.Smooth,strokes,ct):
                GradientRepair.Paint(old,w,h,strokes,ct);
            if(overlay==2)edge=edge with{Upper=fix};
            else if(overlay==4)edge=edge with{Lower=fix};
            else tracks[overlay-5]=tracks[overlay-5] with{Repair=fix};
        }
        else
        {
            var track=tracks[overlay-5];
            var masks=track.Masks!;
            int count=tracks.Sum(t=>t.Id==track.Id?masks.Count:t.Masks?.Values.Count(m=>m.Detail!=null)??0);
            if(count>32)throw new InvalidDataException("整段修正超过 32 个原片选区键，请减少选区键");
            var updated=new SortedList<int,TimeSelection>();
            foreach(var (frame,m) in masks)
            {
                ct.ThrowIfCancellationRequested();
                report($"修正选区关键帧   {updated.Count+1} / {masks.Count}");
                if(track.Motion!=null)
                {
                    updated.Add(frame,MotionRepair.PaintSelection(edge,track,m,index,recipe.Smooth,strokes,ct));
                    continue;
                }
                var coarse=edge.Project(m,ct);
                var full=m.Detail?.Decode(n,coarse)??coarse.ToArray();
                // Paint visible polarity before the fixed parent clips it.
                if(m.Inverted)Invert(full);
                foreach(var stroke in strokes)stroke.Apply(full,w,h,ct);
                if(m.Inverted)Invert(full);
                updated.Add(frame,m with{Basis=null,Pose=null,Detail=EdgePlane.Encode(full,coarse,true)});
            }
            tracks[overlay-5]=track with{Masks=updated};
        }
        ct.ThrowIfCancellationRequested();
        report("检查整段原片及代理蒙版…");
        var result=(recipe with{Edge=edge}).WithGrades(tracks);
        edge.Validate(clip,result);
        ct.ThrowIfCancellationRequested();
        if(JsonSerializer.SerializeToUtf8Bytes(result.ForStorage()).Length>TimeKeys.EdgeLimit)
            throw new InvalidDataException("修正结果超过 112 MB 配方上限，请减少选区关键帧");
        return result;
    }
}

// Preview each stroke on the bracketing endpoints before interpolation. For
// gradients the displayed weight already includes its parent and opacity.
internal sealed record RepairDraft(byte[] A,byte[]? B,float Mix,byte[]? Parent,bool Gradient)
{
    internal MotionRepair? Motion {get;init;}
    internal static RepairDraft Begin(TimeClip clip,TimeKeys recipe,int index,int overlay,int w,int h,
        byte[] visible,CancellationToken ct)
    {
        if(overlay is 1 or 3)return new(visible,null,0,null,false);
        var track=overlay>=5?recipe.Grades![overlay-5]:null;
        if(track?.Motion!=null)
            return new(visible,null,0,null,MaskRepair.Gradient(recipe,overlay)){Motion=new(clip,recipe,index,overlay)};
        int parent=track?.Parent??(overlay==2?1:2);
        var limit=parent==0?null:ProofMask.Render(clip,recipe,index,parent==1?1:3,w,h,ct);
        if(track?.Masks!=null)
        {
            var edge=MaskRepair.Basis(clip,recipe,index,w,h,ct);
            var (left,right,t)=track.MaskPair(index,recipe.Smooth);
            byte[] Read(TimeSelection m)
            {
                var plane=new byte[w*h];
                edge.Read(m,plane,true,parent);
                return plane;
            }
            return new(Read(left),t==0?null:Read(right),t,limit,false);
        }
        float opacity=track?.OpacityAt(index,recipe.Smooth)??1;
        if(limit==null){limit=new byte[w*h];Array.Fill(limit,(byte)255);}
        var ridge=track==null?clip.Origin:null;
        if(opacity!=1||ridge is {Feather:>0})
        {
            for(int y=0;y<h;y++)
            {
                ct.ThrowIfCancellationRequested();
                for(int x=0;x<w;x++)
                {
                    float f=opacity;
                    if(ridge is {Feather:>0})
                    {
                        float d=Math.Min(1,Math.Abs(ridge.Boundary[x]-y-.5f)/ridge.Feather);
                        f*=d*d*(3-2*d);
                    }
                    int i=y*w+x;
                    limit[i]=(byte)MathF.Round(limit[i]*f);
                }
            }
        }
        return new(visible,null,0,limit,true);
    }

    internal (RepairDraft Current,byte[] Display) Preview(int w,int h,RepairStroke[] strokes,CancellationToken ct)
    {
        if(Motion is {} motion)
        {
            var (updated,display)=motion.Preview(w,h,strokes,ct);
            return (this with{Motion=updated},display);
        }
        var a=A.ToArray();
        var b=B?.ToArray();
        foreach(var stroke in strokes)
        {
            stroke.Apply(a,w,h,ct,Gradient?Parent:null);
            if(b!=null)stroke.Apply(b,w,h,ct);
        }
        var current=this with{A=a,B=b};
        if(!Gradient&&(b!=null||Parent!=null))
        {
            var visible=GC.AllocateUninitializedArray<byte>(a.Length);
            for(int i=0;i<a.Length;i++)
            {
                float v=b==null?a[i]:a[i]+(b[i]-a[i])*Mix;
                visible[i]=(byte)MathF.Round(Parent==null?v:v*Parent[i]/255);
            }
            a=visible;
        }
        ct.ThrowIfCancellationRequested();
        return (current,a);
    }
}
