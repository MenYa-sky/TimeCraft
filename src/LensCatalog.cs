using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace TimeCraft;

internal sealed record LensMetadata(string Maker,string Camera,string Lens,double Focal,double Aperture,int Equivalent)
{
    internal static readonly LensMetadata Empty=new("","","",0,0,0);
    internal string Summary=>string.Join("  ·  ",new[]{Camera,Lens,Focal>0?$"{Focal:0.##} mm":"",
        Aperture>0?$"f/{Aperture:0.##}":""}.Where(s=>s.Length>0));
    internal bool Matches(LensMetadata other)=>Maker.Equals(other.Maker,StringComparison.OrdinalIgnoreCase)&&
        Camera.Equals(other.Camera,StringComparison.OrdinalIgnoreCase)&&
        Lens.Equals(other.Lens,StringComparison.OrdinalIgnoreCase)&&Math.Abs(Focal-other.Focal)<.01&&
        Math.Abs(Aperture-other.Aperture)<.01&&Equivalent==other.Equivalent;
}

internal sealed record LensEntry(string Name,string Model,string[] Mounts,double Crop,double Aspect,XElement Calibration)
{
    public string Label=>$"{Name}   ·   {Mounts[0]}   ×{Crop:0.##}";
    public override string ToString()=>Label;
    internal string SearchKey {get;}=LensCatalog.Key(Name+" "+string.Join(" ",Mounts));
    static double Number(XElement e,string name,double fallback=0)=>
        e.Attribute(name) is {} attr?double.Parse(attr.Value,NumberStyles.Float,CultureInfo.InvariantCulture):fallback;
    static LensPolynomial? Distortion(XElement row)
    {
        double a=Number(row,"a"),b=Number(row,"b"),c=Number(row,"c"),k=Number(row,"k1");
        return row.Attribute("model")?.Value switch{
            "ptlens"=>new(1-a-b-c,c,b,a,0),
            "poly3"=>new(1-k,0,k,0,0),
            "poly5"=>new(1,0,k,0,Number(row,"k2")),_=>null};
    }
    static LensColor? Color(XElement row)
    {
        LensPolynomial Channel(string ch)=>new(Number(row,"v"+ch,1),Number(row,"c"+ch),Number(row,"b"+ch),0,0);
        return row.Attribute("model")?.Value switch{
            "poly3"=>new(Channel("r"),Channel("b")),
            "linear"=>new(new(Number(row,"kr",1),0,0,0,0),new(Number(row,"kb",1),0,0,0,0)),
            _=>null};
    }
    // Interpolate only inside the measured interval. No nearest-lens or
    // out-of-range extrapolation. Allow small EXIF rounding differences.
    static T? At<T>(IEnumerable<(double X,T? Value)> rows,double x,Func<T,T,double,T> mix) where T:class
    {
        if(!(x>0))return null;
        var data=rows.Where(r=>r.Value!=null&&r.X>0&&double.IsFinite(r.X)).OrderBy(r=>r.X).ToArray();
        if(data.Length==0)return null;
        var closest=data.MinBy(r=>Math.Abs(r.X-x));
        if(Math.Abs(x-closest.X)<=x*.005)return closest.Value;
        int i=Array.FindIndex(data,r=>r.X>x);
        if(i<=0)return null;
        var a=data[i-1];var b=data[i];
        return mix(a.Value!,b.Value!,(x-a.X)/(b.X-a.X));
    }
    static LensLight Blend(LensLight a,LensLight b,double t)=>new(
        a.K1+(b.K1-a.K1)*t,a.K2+(b.K2-a.K2)*t,a.K3+(b.K3-a.K3)*t);
    internal LensProfile? Resolve(double focal,double aperture,double cameraCrop)
    {
        if(!(cameraCrop>0)||Crop/cameraCrop>1.06)return null;
        var shape=At(Calibration.Elements("distortion").Select(r=>(Number(r,"focal"),Distortion(r))),
            focal,LensPolynomial.Mix);
        var color=At(Calibration.Elements("tca").Select(r=>(Number(r,"focal"),Color(r))),
            focal,(a,b,t)=>new(LensPolynomial.Mix(a.Red,b.Red,t),LensPolynomial.Mix(a.Blue,b.Blue,t)));
        // Use the far-focus calibration for landscapes and the night sky.
        var rows=Calibration.Elements("vignetting").Where(r=>(string?)r.Attribute("model")=="pa")
            .GroupBy(r=>Number(r,"focal"));
        LensLight? Light(IEnumerable<XElement> group)=>At(group.GroupBy(r=>Number(r,"aperture")).Select(g=>{
            var r=g.MaxBy(e=>Number(e,"distance"))!;
            return (g.Key,(LensLight?)new LensLight(Number(r,"k1"),Number(r,"k2"),Number(r,"k3")));
        }),aperture,Blend);
        var light=At(rows.Select(g=>(g.Key,Light(g))),focal,Blend);
        double scale=Crop/cameraCrop,radius=scale*Math.Sqrt(1+Aspect*Aspect);
        if(shape?.Safe(radius,false)==false)shape=null;
        if(color!=null&&(!color.Red.Safe(radius,true)||!color.Blue.Safe(radius,true)))color=null;
        if(light?.Safe(scale)==false)light=null;
        var result=new LensProfile(Name,Mounts[0],focal,aperture,cameraCrop,Crop,Aspect,shape,color,light);
        return result.Valid?result:null;
    }
}

internal sealed class LensCatalog
{
    static readonly Lazy<LensCatalog> installed=new(()=>Load(Path.Combine(AppContext.BaseDirectory,"engine","share","lensfun")));
    internal static LensCatalog Installed=>installed.Value;
    readonly List<(string Maker,string Camera,string Mount,double Crop)> cameras=[];
    internal readonly List<LensEntry> Lenses=[];
    internal static string Key(string value)=>string.Concat(value.Where(char.IsLetterOrDigit)).ToUpperInvariant();
    static double Scalar(string? text,double fallback=0)=>double.TryParse(text,NumberStyles.Float,
        CultureInfo.InvariantCulture,out var n)?n:fallback;
    internal static LensCatalog Load(string path)
    {
        var result=new LensCatalog();
        if(Directory.Exists(path))
        {
            foreach(var file in Directory.EnumerateFiles(path,"*.xml").Order())
            {
                try{result.Add(file);}
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or XmlException or InvalidDataException){}
            }
        }
        return result;
    }
    internal static LensCatalog Import(string path)
    {
        var result=new LensCatalog();
        result.Add(path);
        if(result.Lenses.Count==0)throw new InvalidDataException("此文件没有可用的直线投影镜头标定");
        return result;
    }
    void Add(string path)
    {
        using var file=File.OpenRead(path);
        if(file.Length>8_000_000)throw new InvalidDataException("镜头配置文件超过 8 MB");
        using var reader=XmlReader.Create(file,new XmlReaderSettings{XmlResolver=null,DtdProcessing=DtdProcessing.Prohibit,
            MaxCharactersInDocument=8_000_000,IgnoreComments=true});
        var root=XElement.Load(reader);
        if(root.Name!="lensdatabase"||(string?)root.Attribute("version")!="1")
            throw new InvalidDataException("请选择 Lensfun v1 XML 镜头库");
        static string Field(XElement e,string name)=>e.Elements(name).FirstOrDefault(v=>v.Attribute("lang")==null)?.Value.Trim()??"";
        foreach(var item in root.Elements("camera"))
        {
            var camera=Key(Field(item,"model"));
            string mount=Field(item,"mount");
            double crop=Scalar(Field(item,"cropfactor"));
            if(camera.Length>0&&mount.Length>0&&crop is >=.1 and <=30)
                cameras.Add((Key(Field(item,"maker")),camera,mount,crop));
        }
        foreach(var item in root.Elements("lens"))
        {
            string model=Field(item,"model"),maker=Field(item,"maker");
            if(model.Length==0||Field(item,"type") is not ("" or "rectilinear")||item.Element("center")!=null||
                item.Element("calibration") is not {} calibration)continue;
            string name=model.StartsWith(maker+" ",StringComparison.OrdinalIgnoreCase)?model:(maker+" "+model).Trim();
            string[] mounts=item.Elements("mount").Select(x=>x.Value.Trim()).Where(s=>s.Length>0).ToArray();
            double crop=Scalar(Field(item,"cropfactor"));
            string aspect=Field(item,"aspect-ratio");
            double ratio=aspect.Split(':') is [var x,var y]?Scalar(x)/Scalar(y):Scalar(aspect,1.5);
            if(name.Length>220||name.Any(char.IsControl)||mounts.Length==0||crop is not (>=.1 and <=30)||
                ratio is not (>=1 and <=2.5))continue;
            Lenses.Add(new(name,model,mounts,crop,ratio,calibration));
            if(Lenses.Count>4000)throw new InvalidDataException("单次镜头库条目过多");
        }
    }
    internal (string Mount,double Crop) Sensor(LensMetadata meta)
    {
        string body=Key(meta.Camera),maker=Key(meta.Maker);
        var matches=cameras.Where(c=>c.Camera==body&&(maker.Length==0||c.Maker==maker||
            maker.StartsWith(c.Maker,StringComparison.Ordinal)||c.Maker.StartsWith(maker,StringComparison.Ordinal)))
            .Select(c=>(c.Mount,c.Crop)).Distinct().ToArray();
        if(matches.Length!=1)return ("",0);
        var result=matches[0];
        // A full-frame camera can be recording in a smaller DX crop mode.
        if(meta.Focal>0&&meta.Equivalent>0)
        {
            double ratio=meta.Equivalent/meta.Focal;
            if(ratio>result.Crop*1.12&&ratio<=30)result.Crop=ratio;
        }
        return result;
    }
    internal LensEntry? Match(LensMetadata meta)
    {
        var (mount,crop)=Sensor(meta);
        string lens=Key(meta.Lens);
        if(lens.Length==0||mount.Length==0||!(meta.Focal>0))return null;
        var hits=Lenses.Where(l=>l.Mounts.Contains(mount,StringComparer.OrdinalIgnoreCase)&&
            l.Crop/crop<=1.06&&(Key(l.Model)==lens||Key(l.Name)==lens))
            .OrderBy(l=>Math.Abs(l.Crop-crop)).ToArray();
        if(hits.Length==0||hits.Length>1&&Math.Abs(hits[0].Crop-crop)==Math.Abs(hits[1].Crop-crop))return null;
        return hits[0];
    }
}
