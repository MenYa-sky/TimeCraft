using Windows.Foundation;

namespace TimeCraft;

// Pointers and guides refer to the displayed frame. Member shape keys and
// brush coverage remain in their original coordinate systems.
internal static class MotionMember
{
    internal static GradePoint Display(GradeTrack track,int frame,bool smooth)
    {
        var shape=track.At(frame,smooth);
        if(track.Motion is not {} motion)return shape;
        var target=motion.At(frame,smooth);
        var (x,y)=motion.Map(frame,smooth).Project(shape.X,shape.Y);
        return shape with{X=(float)x,Y=(float)y,Angle=(float)Math.IEEERemainder(shape.Angle+target.Degrees,360),
            RadiusX=track.Kind==2?(float)(shape.RadiusX*target.Scale):shape.RadiusX,
            RadiusY=(float)(shape.RadiusY*target.Scale)};
    }

    internal static GradePoint Drag(GradeTrack track,int frame,bool smooth,Rect area,GradePoint start,
        int handle,Point down,Point position,bool shift)
    {
        var motion=track.Motion;
        if(motion!=null)
        {
            var inverse=motion.Map(frame,smooth).Inverse();
            Point Local(Point screen)
            {
                var (x,y)=inverse.Project((screen.X-area.X)/area.Width,(screen.Y-area.Y)/area.Height);
                return new(area.X+x*area.Width,area.Y+y*area.Height);
            }
            if(shift&&handle==PhotoHandles.Center)
            {
                position=Math.Abs(position.X-down.X)>=Math.Abs(position.Y-down.Y)?
                    new(position.X,down.Y):new(down.X,position.Y);
                shift=false;
            }
            down=Local(down);position=Local(position);
            if(!double.IsFinite(down.X+down.Y+position.X+position.Y))return start;
            if(handle<0&&!area.Contains(position))return track.At(frame,smooth);
        }
        if(handle<0)return start with{X=(float)Math.Clamp((position.X-area.X)/area.Width,0,1),
            Y=(float)Math.Clamp((position.Y-area.Y)/area.Height,0,1)};
        bool snap=motion!=null&&shift&&handle==PhotoHandles.Rotation;
        var point=PhotoHandles.Drag(area,track.Kind,start,handle,down,position,shift&&!snap);
        if(!snap||down.Equals(position))return point;
        double angle=motion!.At(frame,smooth).Degrees;
        double rounded=15*Math.Round((point.Angle+angle)/15,MidpointRounding.AwayFromZero);
        return point with{Angle=(float)Math.IEEERemainder(rounded-angle,360)};
    }

    internal static MaskTransform LocalChange(GroupMotion motion,int frame,bool smooth,MaskTransform change)
    {
        // Conjugating a similarity by the parent leaves the angle and
        // uniform scale intact. Transform just the pivot and translation.
        var inverse=motion.Map(frame,smooth).Inverse();
        var (x,y)=inverse.Project(change.X,change.Y);
        if(x is < -1e-5 or >1.00001||y is < -1e-5 or >1.00001)
            throw new InvalidDataException("变换中心在成员画幅之外");
        var end=inverse.Project(change.X+change.Dx,change.Y+change.Dy);
        return change with{X=Math.Clamp(x,0,1),Y=Math.Clamp(y,0,1),
            Dx=end.X-x,Dy=end.Y-y};
    }

    internal static TimeSelection Range(GradeTrack track,int frame,bool smooth,Frame source,PhotoSelection selection)
    {
        var key=TimeSelection.Range(source,track.Kind,selection) with{Inverted=track.MaskInvertedAt(frame,smooth)};
        if(track.Motion is not {} motion)return key;
        var inverse=motion.Map(frame,smooth).Inverse();
        // Keep the picked frame as the immutable source. Reapplying its group
        // pose produces an identity map, even for fractional translations.
        return inverse.IsIdentity?key:key.Mapped(inverse);
    }

    internal static TimeSelection Paint(GradeTrack track,int frame,bool smooth,Frame guide,PhotoPart stroke,EdgeSet? edge)
    {
        var key=track.MaskAt(frame,smooth);
        if(edge!=null&&!track.Masks!.ContainsKey(frame))
            key=edge.Retain(track,frame,smooth,key);
        var motion=track.Motion!;
        var pose=motion.Compose(key.Pose,frame,smooth);
        var inverse=pose.Inverse();
        // Evaluate edge-aware strokes on the visible photograph before
        // mapping only the new stroke into the immutable source grid.
        var brush=TimeSelection.Range(guide,3,new()).Paint(guide,stroke with{Op=1});
        var basis=key.SourceKey();
        int w=key.Width,h=key.Height;
        var data=new byte[w*h];
        var alpha=new byte[data.Length];brush.Read(alpha);
        var neutral=basis with{Inverted=false};
        neutral.Read(data);
        bool touched=false;
        void Apply(byte[] pixels,byte[] weights,int width,int height)
        {
            if(!inverse.IsIdentity)weights=inverse.Warp(weights,width,height,0,default);
            for(int i=0;i<pixels.Length;i++)
            {
                int a=weights[i];
                if(a==0)continue;
                touched=true;
                int value=key.Inverted?255-pixels[i]:pixels[i];
                value=stroke.Op==1?Math.Max(value,a):(value*(255-a)+127)/255;
                pixels[i]=(byte)(key.Inverted?255-value:value);
            }
        }
        Apply(data,alpha,w,h);
        var result=basis with{Packed=TimeSelection.Compress(data),Detail=null};
        if(basis.Detail is {} detail&&edge!=null)
        {
            var full=detail.Decode(edge.Width*edge.Height,edge.Project(basis,default));
            Apply(full,edge.Project(brush,default),edge.Width,edge.Height);
            result=result with{Detail=EdgePlane.Encode(full,edge.Project(result,default),true)};
        }
        if(!touched)throw new InvalidDataException("笔画未覆盖成员的有效画幅，请调整笔画位置或画笔范围");
        return key.Pose is {} prior?RasterRecipe.Render(result,prior,edge,default,allowEmpty:true):result;
    }
}
