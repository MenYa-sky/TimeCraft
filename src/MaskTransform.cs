namespace TimeCraft;

// Coordinates are relative to the image. Rotation and scale act in pixel space.
internal readonly record struct MaskTransform(double X,double Y,double Dx,double Dy,double Scale,double Degrees)
{
    internal PhotoAdjustment Photo(PhotoAdjustment item,int width,int height)
    {
        var map=new Geometry(this,width,height);
        if(item.Kind is <1 or >3||item.Kind==3&&item.Parts is not {Length:>0})
            throw new InvalidOperationException("请选择带有蒙版组件的局部调色");
        if(map.Identity)return item;

        var point=item.Kind is 1 or 2?map.Shape(item.Point,item.Kind):item.Point;
        PhotoPart[]? parts=null;
        if(item.Parts is {} original)
        {
            parts=new PhotoPart[original.Length];
            for(int i=0;i<parts.Length;i++)
            {
                var part=original[i];
                if(!part.Valid)throw new InvalidDataException("蒙版组件参数无效");
                parts[i]=part.Kind switch
                {
                    1 or 2=>part with{Shape=map.Shape(part.Shape,part.Kind)},
                    3 or 6=>map.Brush(part),
                    4 or 5=>part with{Mapping=(part.Mapping??new RangeMap()).Then(this,width,height)},
                    _=>throw new InvalidDataException("蒙版组件类型无效")
                };
            }
        }
        return item with{Point=point,Parts=parts};
    }

    internal GradeTrack Time(GradeTrack track,TimeKeys keys,int width,int height,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var map=new Geometry(this,width,height);
        if(track.Kind is <1 or >5||track.Keys.Count==0)
            throw new InvalidOperationException("请选择局部蒙版");
        if(map.Identity)return track;

        var edge=keys.Edge;
        if(track.Kind is 1 or 2)
        {
            var points=new SortedList<int,GradePoint>(track.Keys.Count);
            GradePoint? previous=null;
            foreach(var (frame,point) in track.Keys)
            {
                ct.ThrowIfCancellationRequested();
                var next=map.Shape(point,track.Kind);
                if(previous!=null)
                    next=PreserveTurn(previous,point,points.Values[^1],next);
                points.Add(frame,next);
                previous=point;
            }
            return track with{Keys=points,Repair=track.Repair is {} repair?
                RasterRecipe.Render(repair,(repair.Pose??RasterPose.Identity).Then(this,width,height),edge,ct,allowEmpty:track.Motion!=null):null};
        }

        if(track.Masks is not {Count:>0} masks)
            throw new InvalidDataException("缺少精细蒙版关键帧");
        int w=masks.Values[0].Width,h=masks.Values[0].Height;
        if(w is <1 or >1280||h is <1 or >1280)
            throw new InvalidDataException("蒙版网格尺寸无效");
        var updated=new SortedList<int,TimeSelection>(masks.Count);
        foreach(var (frame,selection) in masks)
        {
            ct.ThrowIfCancellationRequested();
            if(selection.Width!=w||selection.Height!=h)
                throw new InvalidDataException("蒙版关键帧网格不一致");
            var pose=(selection.Pose??RasterPose.Identity).Then(this,width,height);
            updated.Add(frame,RasterRecipe.Render(selection,pose,edge,ct,allowEmpty:track.Motion!=null));
        }
        ct.ThrowIfCancellationRequested();
        return track with{Masks=updated};
    }

    static GradePoint PreserveTurn(GradePoint oldLeft,GradePoint oldRight,GradePoint newLeft,GradePoint newRight)
    {
        static float Delta(float left,float right)
        {
            float delta=right-left;
            return delta>180?delta-360:delta< -180?delta+360:delta;
        }

        float before=Delta(oldLeft.Angle,oldRight.Angle),after=Delta(newLeft.Angle,newRight.Angle);
        if(Math.Abs(before)<179.99f||Math.Sign(before)==Math.Sign(after))return newRight;

        // The existing interpolator uses the signed difference to break a
        // half-turn tie. Leave room for float rounding on the original arc.
        double turn=Math.CopySign(Math.Min(Math.Abs(before),179.99995),before);
        return newRight with{Angle=(float)Math.IEEERemainder(newLeft.Angle+turn,360)};
    }

    readonly struct Geometry
    {
        readonly MaskTransform transform;
        readonly double aspect,angle,cos,sin;

        internal Geometry(MaskTransform transform,int width,int height)
        {
            if(width<1||height<1||transform.X is not (>=0 and <=1)||transform.Y is not (>=0 and <=1)||
                !double.IsFinite(transform.Dx)||!double.IsFinite(transform.Dy)||!double.IsFinite(transform.Degrees)||
                !double.IsFinite(transform.Scale)||transform.Scale<=0||!double.IsFinite(1/transform.Scale))
                throw new InvalidDataException("蒙版变换参数或图像尺寸无效");
            this.transform=transform;
            aspect=(double)width/height;
            angle=Math.IEEERemainder(transform.Degrees,360);
            (sin,cos)=Math.SinCos(angle*Math.PI/180);
        }

        internal bool Identity=>transform.Dx==0&&transform.Dy==0&&transform.Scale==1&&angle==0;

        (float X,float Y) Point(float x,float y)
        {
            double dx=x-transform.X,dy=y-transform.Y;
            double nextX=transform.X+transform.Dx+transform.Scale*(cos*dx-sin*dy/aspect);
            double nextY=transform.Y+transform.Dy+transform.Scale*(sin*dx*aspect+cos*dy);
            const double roundoff=1e-12;
            if(nextX is not (>=-roundoff and <=1+roundoff)||nextY is not (>=-roundoff and <=1+roundoff))
                throw new InvalidDataException("变换会使渐变中心或画笔路径越出画面，请减小移动或缩放幅度");
            return ((float)Math.Clamp(nextX,0,1),(float)Math.Clamp(nextY,0,1));
        }

        internal GradePoint Shape(GradePoint point,int kind)
        {
            var (x,y)=Point(point.X,point.Y);
            var next=point with{
                X=x,Y=y,
                RadiusX=kind==2?(float)(point.RadiusX*transform.Scale):point.RadiusX,
                RadiusY=(float)(point.RadiusY*transform.Scale),
                Angle=(float)Math.IEEERemainder(point.Angle+angle,360)
            };
            if(!next.Valid)throw new InvalidDataException("变换后的渐变尺寸超出范围，请减小缩放幅度");
            return next;
        }

        internal PhotoPart Brush(PhotoPart part)
        {
            float radius=(float)(part.Radius*transform.Scale);
            if(radius is not (>=.0001f and <=.5f))
                throw new InvalidDataException("变换后的画笔半径超出范围，请减小缩放幅度");
            var path=new float[part.Path.Length];
            for(int i=0;i<path.Length;i+=2)
                (path[i],path[i+1])=Point(part.Path[i],part.Path[i+1]);
            return part with{Radius=radius,Path=path};
        }
    }
}
