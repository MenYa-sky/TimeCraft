namespace TimeCraft;

internal static class MaskTransformCheck
{
    internal static void Check(Action<bool,string> check)
    {
        CheckPhoto(check);
        CheckTime(check);
    }

    static bool Near(double a,double b)=>Math.Abs(a-b)<.00001;
    static bool Rejects(Action action)
    {
        try{action();return false;}
        catch(InvalidDataException){return true;}
    }

    static void CheckPhoto(Action<bool,string> check)
    {
        var point=GradePoint.Neutral with{Angle=165,Ev=.3f,Feather=.35f,Opacity=.7f};
        var range=new PhotoSelection(.2f,.6f,.1f,new(.2f,.3f,.4f),.1f);
        var linear=new PhotoPart(1,1,point with{X=.45f,Y=.25f},0,[]);
        var brush=new PhotoPart(2,3,point,.04f,[.6f,.5f,.5f,.7f]);
        var edge=new PhotoPart(3,6,point,.08f,[.5f,.5f],range);
        var luma=new PhotoPart(3,4,point,0,[],range);
        var color=new PhotoPart(2,5,point,0,[],range);
        var tones=new float[ToneCurves.Count];
        var item=new PhotoAdjustment(2,2,point,tones,[linear,brush,edge,luma,color],"测试",true,true);
        var motion=new MaskTransform(.5,.5,.1,-.1,1.25,90);
        var transformed=motion.Photo(item,400,200);
        check(Near(transformed.Point.X,.6)&&Near(transformed.Point.Y,.4)&&
            Near(transformed.Point.RadiusX,.3)&&Near(transformed.Point.RadiusY,.375)&&Near(transformed.Point.Angle,-105),
            "single-photo radial geometry follows a clockwise similarity in pixel space");
        var parts=transformed.Parts!;
        check(Near(parts[0].Shape.X,.75625)&&Near(parts[0].Shape.Y,.275)&&
            Near(parts[0].Shape.RadiusY,.375)&&Near(parts[0].Shape.Angle,-105),
            "linear component follows the same pivot and transition-width scale");
        check(Near(parts[1].Radius,.05)&&Near(parts[1].Path[0],.6)&&Near(parts[1].Path[1],.65)&&
            Near(parts[1].Path[2],.475)&&Near(parts[1].Path[3],.4)&&
            Near(parts[2].Radius,.1)&&Near(parts[2].Path[0],.6)&&Near(parts[2].Path[1],.4)&&parts[2].Selection==range,
            "ordinary and edge-aware brush paths and radii transform together");
        check(parts.Select(p=>p.Op).SequenceEqual(item.Parts!.Select(p=>p.Op))&&
            parts[3].Selection==range&&parts[4].Selection==range&&parts[3].Mapping!=null&&parts[4].Mapping!=null&&
            item.Parts![3].Mapping==null&&item.Parts[4].Mapping==null,
            "component composition and range settings survive the transform");
        check(transformed is {Parent:2,Inverted:true,Hidden:true,Name:"测试"}&&
            transformed.Tones!.SequenceEqual(tones)&&transformed.Point.Ev==point.Ev&&
            transformed.Point.Feather==point.Feather&&transformed.Point.Opacity==point.Opacity&&
            item.Point==point&&brush.Path.AsSpan().SequenceEqual(new float[]{.6f,.5f,.5f,.7f}),
            "photo transform preserves grading, visibility, inversion and its source snapshot");
        var rangeOnly=item with{Kind=3,Parts=[luma]};
        check(motion.Photo(rangeOnly,400,200).Parts![0].Mapping!=null,
            "a range-only single-photo mask can be transformed");
        check(Rejects(()=>new MaskTransform(.5,.5,.6,0,1,0).Photo(item,400,200))&&
            Rejects(()=>new MaskTransform(.5,.5,0,0,10,0).Photo(item,400,200))&&
            Rejects(()=>new MaskTransform(.5,.5,0,0,double.NaN,0).Photo(item,400,200)),
            "invalid, unrepresentable and off-picture vector geometry is rejected");
        check(ReferenceEquals(new MaskTransform(.5,.5,0,0,1,360).Photo(item,400,200),item),
            "an equivalent identity preserves the single-photo snapshot");
    }

    static byte[] Read(TimeSelection mask)
    {
        var plane=new byte[mask.Width*mask.Height];
        mask.Read(plane);
        return plane;
    }

    static byte[] Dot(int w,int h,int x,int y,byte value,byte background=0)
    {
        var map=new byte[w*h];
        if(background!=0)Array.Fill(map,background);
        map[y*w+x]=value;
        return map;
    }

    static void CheckTime(Action<bool,string> check)
    {
        const int w=8,h=4,fullW=16,fullH=8;
        var first=new TimeSelection(w,h,new(),false){Packed=TimeSelection.Compress(Dot(w,h,4,1,240))};
        var last=new TimeSelection(w,h,new(.2f,.8f,.3f,new(.4f,.5f,.6f),.2f),true){
            Packed=TimeSelection.Compress(Dot(w,h,3,1,180))};
        var firstFull=Dot(fullW,fullH,8,2,240);
        var edge=new EdgeSet(fullW,fullH,2,0,EdgePlane.Encode(Dot(fullW,fullH,3,3,0,255),null));
        var detail=EdgePlane.Encode(firstFull.ToArray(),edge.Project(first,default),true);
        first=first with{Detail=detail};
        var point=GradePoint.Neutral with{Ev=.4f,Opacity=.8f};
        var tones=new Dictionary<int,SortedList<int,float>>{{0,new(){{1,.2f}}}};
        var brush=GradeTrack.Create(1,3,1,point,0) with{
            Name="测试",Hidden=true,Tones=tones,Masks=new(){{1,first},{9,last}}};
        var keys=TimeKeys.Create("transform-check") with{Edge=edge,Grades=[brush]};
        var rotation=new MaskTransform(.5,.5,0,0,1,90);

        var rotated=rotation.Time(brush,keys,w,h,default);
        var masks=rotated.Masks!;
        check(Read(masks[1]).AsSpan().SequenceEqual(Dot(w,h,4,2,240))&&
            Read(masks[9]).AsSpan().SequenceEqual(Dot(w,h,4,1,75,255)),
            "rectangular raster geometry rotates around pixel centers before applying inversion");
        check(rotated.Id==brush.Id&&rotated.Parent==brush.Parent&&rotated.Hidden&&rotated.Name==brush.Name&&
            rotated.Tones![0][1]==tones[0][1]&&rotated.Keys.SequenceEqual(brush.Keys)&&
            masks.Keys.SequenceEqual(brush.Masks!.Keys)&&masks[9].Selection==last.Selection&&masks[9].Inverted&&
            Read(brush.Masks![1]).AsSpan().SequenceEqual(Dot(w,h,4,1,240))&&ReferenceEquals(keys.Edge,edge),
            "raster transforms preserve all key indices, settings, base grades, clipping and snapshots");
        var refined=masks[1].Detail!;
        check(refined.Retouched&&refined.Decode(fullW*fullH,edge.Project(masks[1],default)).AsSpan()
            .SequenceEqual(Dot(fullW,fullH,9,4,240))&&detail.Decode(fullW*fullH,edge.Project(first,default))
            .AsSpan().SequenceEqual(firstFull),
            "full-resolution detail is transformed and re-encoded against the moved proxy");

        var shift=new MaskTransform(.5,.5,.5/w,0,1,0);
        foreach(int kind in new int[]{4,5})
        {
            var range=shift.Time(brush with{Kind=kind},keys,w,h,default);
            var pixels=Read(range.Masks![9]);
            check(pixels[w+3]==165&&pixels[w+4]==165&&pixels.Count(v=>v!=255)==2&&range.Kind==kind,
                $"duration range kind {kind} resamples coverage with bilinear interpolation");
        }

        var floor=new byte[fullW*fullH];
        floor[2*fullW+8]=220;
        var repair=new GradientRepair(EdgePlane.Encode(floor,null,true),
            EdgePlane.Encode(Dot(fullW,fullH,3,2,55,255),null));
        var linear=GradeTrack.Create(2,1,1,point,0).Set(9,point with{Y=.65f,Angle=40}) with{Repair=repair};
        var translation=new MaskTransform(.5,.5,1.0/w,0,1,0);
        var adjusted=translation.Time(linear,keys,w,h,default);
        check(adjusted.Keys.Count==3&&Near(adjusted.Keys[0].X,.625)&&Near(adjusted.Keys[1].X,.625)&&
            Near(adjusted.Keys[9].X,.625)&&adjusted.Keys[0].Opacity==0&&adjusted.Keys[9].Angle==40,
            "every animated gradient key moves while its geometry and adjustments stay intact");
        var corrected=adjusted.Repair!;
        check(corrected.Floor.Retouched&&corrected.Floor.Decode(fullW*fullH,null).AsSpan()
            .SequenceEqual(Dot(fullW,fullH,10,2,220))&&corrected.Keep.Decode(fullW*fullH,null).AsSpan()
            .SequenceEqual(Dot(fullW,fullH,5,2,55,255)),
            "gradient correction floor and retention move with neutral fill outside the picture");
        var inverse=translation with{Dx=-translation.Dx};
        var back=inverse.Time(adjusted,keys,w,h,default);
        check(back.Repair==repair&&corrected.Basis==repair&&corrected.Pose!=null,
            "gradient addition and retention recover both source planes on inverse");
        var multi=brush;
        var tenth=translation with{Dx=.1/w};
        for(int i=0;i<10;i++)multi=tenth.Time(multi,keys,w,h,default);
        var once=translation.Time(brush,keys,w,h,default);
        check(multi.Masks![1].Detail!.Digest==once.Masks![1].Detail!.Digest&&
            multi.Masks.Keys.All(k=>Read(multi.Masks[k]).SequenceEqual(Read(once.Masks[k]))),
            "multi-key master, proxy and inverted range avoid per-edit resampling");
        var flip=multi.SetMask(1,multi.Masks[1] with{Inverted=true});
        var undoMotion=inverse.Time(flip,keys,w,h,default);
        check(undoMotion.Masks![1] is {Inverted:true,Basis:null,Pose:null}&&undoMotion.Masks[1].Detail==detail,
            "inversion retains the source and commutes with the inverse movement");
        var guide=new Frame(new byte[w*h*4],w,h,w,h,"",0);
        var painted=multi.Masks[1].Paint(guide,new(1,3,GradePoint.Neutral,.22f,[.3f,.4f,.3f,.6f]));
        var edited=multi.SetMask(1,painted);
        var movedEdit=inverse.Time(edited,keys,w,h,default);
        check(painted is {Basis:null,Pose:null,Detail:null}&&movedEdit.Masks![1].Basis==painted&&
            movedEdit.Masks[9].Basis==null&&Read(movedEdit.Masks[9]).SequenceEqual(Read(last)),
            "repainting one moved key starts a new basis and preserves its sibling source");
        var halfTurn=linear.Set(9,point with{Angle=180}) with{Repair=null};
        var angle=new MaskTransform(.5,.5,0,0,1,30).Time(halfTurn,keys,w,h,default);
        check(Math.Abs(angle.At(5,false).Angle-120)<.0001,
            "rotated gradient keeps the original direction when half-turn keys cross the angle seam");
        check(Rejects(()=>new MaskTransform(.5,.5,1,0,1,0).Time(brush,keys,w,h,default)),
            "a transform that removes a nonempty raster key is rejected");
        using var cancelled=new CancellationTokenSource();
        cancelled.Cancel();
        bool stopped=false;
        try{rotation.Time(brush,keys,w,h,cancelled.Token);}
        catch(OperationCanceledException){stopped=true;}
        check(stopped,"cancelled duration transforms do not publish any changed key");
    }
}
