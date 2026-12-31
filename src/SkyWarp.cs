namespace TimeCraft;

// Pre maps the unanimated mask to the reference exposure. Post carries
// adjustments made on the group after the measured star motion.
internal sealed record SkyWarp(SkyMap Map,double K,double Aspect,SkyMap Pre,SkyMap Post)
{
    internal static SkyWarp Plain(SkyMap map)=>new(map,0,1,SkyMap.Identity,SkyMap.Identity);
    internal bool Valid=>K is >=-2.6 and <=0&&(K==0||Aspect is >=.5 and <=3)&&
        Map.Valid&&Map.Inverse().Valid&&Pre.Valid&&Post.Valid&&Pre.G==0&&Pre.H==0&&Post.G==0&&Post.H==0;
    internal (double X,double Y) Project(double x,double y)
    {
        var p=Pre.Project(x,y);
        var q=SkyLens.Project(Map,p.X,p.Y,K,Aspect);
        return Post.Project(q.X,q.Y);
    }
    internal SkyWarp Inverse()=>new(Map.Inverse(),K,Aspect,Post.Inverse(),Pre.Inverse());
    internal SkyWarp Then(SkyMap m)=>this with{Post=Post.Then(m)};
    internal SkyMap Flat=>Pre.Then(Map).Then(Post);
    internal float[] Floats()=>K==0?Flat.Floats():[..Map.Floats(),(float)K,(float)Aspect,..Pre.Floats(),..Post.Floats()];

    internal static SkyWarp? Blend(SkyWarp? a,SkyWarp? b,double t)
    {
        if(a==b)return a;
        // A neutral endpoint has the same optical calibration.
        a??=new(SkyMap.Identity,b!.K,b.Aspect,SkyMap.Identity,SkyMap.Identity);
        b??=new(SkyMap.Identity,a.K,a.Aspect,SkyMap.Identity,SkyMap.Identity);
        return new(SkyMap.Mix(a.Map,b.Map,t),a.K+(b.K-a.K)*t,a.Aspect+(b.Aspect-a.Aspect)*t,
            SkyMap.Mix(a.Pre,b.Pre,t),SkyMap.Mix(a.Post,b.Post,t));
    }
    internal GroupPose Pose(GroupMotion group)
    {
        double x=group.PivotX,y=group.PivotY,aspect=(double)group.Width/group.Height;
        var p=Project(x,y);
        const double d=1e-6;
        var r=Project(x+d,y);var s=Project(x,y+d);
        double a=(r.X-p.X+s.Y-p.Y)/(2*d);
        double b=((r.Y-p.Y)/aspect-(s.X-p.X)*aspect)/(2*d);
        var pose=new GroupPose(p.X,p.Y,double.Hypot(a,b),Math.Atan2(b,a)*180/Math.PI);
        if(!pose.Valid)throw new InvalidDataException("投影后组中心或缩放超出范围");
        return pose with{Warp=Then(group.Affine(pose).Inverse())};
    }
}
