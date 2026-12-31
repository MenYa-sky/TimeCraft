using System.Text.Json;

namespace TimeCraft;

internal static class MaskEngineCheck
{
    internal static void Check(Action<bool,string> check)
    {
        const int w=32,h=24;
        var origin=new StackOrigin([],[],Enumerable.Repeat(12,w).ToArray(),0,[],[]);
        var clip=new TimeClip("","mask-engine",w,h,1,0,1,1,origin.Boundary,["a","b","c"],new StackInput[3],null,origin);
        var empty=TimeKeys.Create(clip.Id);
        var input=new Frame(Enumerable.Repeat((byte)90,w*h*4).ToArray(),w,h,w,h,"",0);
        byte[] original=Enumerable.Repeat((byte)90,w*h*8).ToArray();
        var point=GradePoint.Neutral with{Ev=.7f};
        var radial=GradeTrack.Create(0,2,0,point,0)
            .Set(2,point.Copy() with{X=.65f,Ev=.4f})
            .SetTone(20,0,.5f).SetTone(21,2,.7f);
        var coverage=Enumerable.Repeat((byte)220,w*h).ToArray();
        var selection=new TimeSelection(w,h,new()){Packed=TimeSelection.Compress(coverage)};
        var brush=GradeTrack.Create(0,3,0,point,0) with{Masks=new(){{0,selection},{2,selection with{Inverted=true}}}};
        byte[] sky=Enumerable.Range(0,w*h).Select(i=>(byte)(i/w<12?255:0)).ToArray();
        var edge=new EdgeSet(w,h,0,0,EdgePlane.Encode(sky,null));
        var floor=EdgePlane.Encode(new byte[w*h],null);
        var keep=EdgePlane.Encode(Enumerable.Repeat((byte)255,w*h).ToArray(),null);
        var repaired=radial with{Repair=new(floor,keep)};
        var fine=brush.SetMask(0,selection with{Detail=EdgePlane.Encode((byte[])coverage.Clone(),coverage)});

        AssertRender(empty,radial with{Tones=null},6);
        AssertRender(empty,radial,8);
        AssertRender(empty,brush,9);
        AssertRender(empty with{Edge=edge},fine,10);
        AssertRender(empty with{Edge=edge},repaired,11);

        var named=radial with{Name="夜空",Hidden=true};
        var copy=named.Duplicate("  夜空副本  ");
        check(copy.Id!=named.Id&&copy.Name=="夜空副本"&&copy.Hidden&&copy.Keys.Keys.SequenceEqual(named.Keys.Keys)&&
            copy.At(1,true).Curves.SequenceEqual(named.At(1,true).Curves)&&copy.At(1,true).Hsl.SequenceEqual(named.At(1,true).Hsl)&&
            copy.ToneValues(1,true).SequenceEqual(named.ToneValues(1,true)),"mask copy keeps all adjustment keys");
        copy.Keys[0].Curves[1]=.1f;
        copy.Keys[0].Hsl[1]=.25f;
        copy.Tones![20][0]=.1f;
        check(named.Keys[0].Curves[1]==.25f&&named.Keys[0].Hsl[1]==0&&named.Tones![20][0]==.5f,
            "mask copy owns mutable adjustment values");
        var selectedCopy=fine.Duplicate("画笔副本");
        var originalMask=fine.Masks![0];
        var copyMask=selectedCopy.Masks![0];
        check(copyMask.Packed.SequenceEqual(originalMask.Packed)&&copyMask.Detail==originalMask.Detail&&
            selectedCopy.Masks[2].Inverted&&selectedCopy.Masks.Keys.SequenceEqual(fine.Masks.Keys)&&
            repaired.Duplicate("渐变副本").Repair==repaired.Repair,"mask copy keeps selection and original correction keys");
        copyMask.Packed[0]^=1;
        selectedCopy.Masks.Remove(2);
        check(copyMask.Packed[0]!=originalMask.Packed[0]&&fine.Masks.Count==2,"mask copy owns selection keys and packed coverage");

        check(Reject(empty.WithGrades([named with{Name=""}]))&&
            Reject(empty.WithGrades([named with{Name=new string('天',41)}]))&&
            Reject(empty.WithGrades([named with{Name="前\u0001后"}]))&&
            Reject(empty.WithGrades([named with{Name=" 多余空格 "}]))&&Reject(empty.WithGrades([named with{Kind=0}])),
            "validate mask names and restrict mask metadata to local tracks");
        check(Reject(empty with{Version=TimeKeys.MaskMetadataVersion})&&
            Reject(empty.WithGrades([named]),stored:true),"mask metadata requires v12 on disk");
        var prior=RoundTrip(empty.WithGrades([brush]));
        check(prior.Version==9&&prior.Grades![0].Name==null&&!prior.Grades[0].Hidden,"legacy recipe defaults to unnamed and visible");

        void AssertRender(TimeKeys basis,GradeTrack track,int version)
        {
            const int frame=1;
            // The second track exercises selection indices and the coverage
            // pair order when the first track is hidden.
            var second=GradeTrack.Create(0,2,0,GradePoint.Neutral with{X=.2f,Ev=-.15f},0);
            var enabled=basis.WithGrades([track,second]);
            var hidden=enabled.WithGrades([track with{Name="测试蒙版",Hidden=true},second]);
            var reduced=basis.WithGrades([second]);
            var output=clip.Apply(input,hidden,frame);
            var disabled=new MasterRender(clip,hidden,0,3).Grade(frame,w,h,0,original);
            var neutral=new MasterRender(clip,reduced,0,3).Grade(frame,w,h,0,original);
            check(output.Bgra.SequenceEqual(clip.Apply(input,reduced,frame).Bgra)&&
                disabled.Rgb16.SequenceEqual(neutral.Rgb16)&&
                !output.Bgra.SequenceEqual(clip.Apply(input,enabled,frame).Bgra)&&
                !disabled.Rgb16.SequenceEqual(new MasterRender(clip,enabled,0,3).Grade(frame,w,h,0,original).Rgb16),
                $"show and hide affect proxy and original grade v{version}");

            var hiddenOverlay=clip.Apply(input,hidden,frame,5);
            var neutralGrade=track with{
                Keys=new(track.Keys.ToDictionary(k=>k.Key,k=>k.Value with{Ev=0})),Tones=null};
            check(hiddenOverlay.Bgra.SequenceEqual(clip.Apply(input,basis.WithGrades([neutralGrade,second]),frame,5).Bgra)&&
                !hiddenOverlay.Bgra.SequenceEqual(output.Bgra)&&
                ProofMask.Render(clip,enabled,frame,5,w,h,default).SequenceEqual(ProofMask.Render(clip,hidden,frame,5,w,h,default))&&
                clip.Apply(input,hidden,frame,6).Bgra.SequenceEqual(clip.Apply(input,reduced,frame,5).Bgra),
                $"hidden track retains its editable selection and overlay order v{version}");

            var loaded=RoundTrip(hidden);
            check(hidden.ForStorage().Version==TimeKeys.MaskMetadataVersion&&loaded.Version==version&&
                loaded.Grades![0].Id==track.Id&&loaded.Grades[0].Hidden&&loaded.Grades[0].Name=="测试蒙版"&&
                clip.Apply(input,loaded,frame).Bgra.SequenceEqual(output.Bgra),
                $"mask metadata v12 round trip with render version {version}");
        }

        TimeKeys RoundTrip(TimeKeys recipe)=>TimeKeys.ValidateStored(
            JsonSerializer.Deserialize<TimeKeys>(JsonSerializer.SerializeToUtf8Bytes(recipe.ForStorage())),clip);

        bool Reject(TimeKeys recipe,bool stored=false)
        {
            try
            {
                _=stored?TimeKeys.ValidateStored(recipe,clip):TimeKeys.Validate(recipe,clip);
                return false;
            }
            catch(InvalidDataException){return true;}
        }
    }
}
