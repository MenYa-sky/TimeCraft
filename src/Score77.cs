namespace TimeCraft;

public sealed partial class MainWindow
{
    // Original, deterministic stems for the acceptance project. No downloaded
    // media or external sample bank is needed. Times are 30 fps timeline frames.
    static MusicTrack[] Score77(string root)
    {
        const int hz=48000,count=Total77*(hz/30);
        var stems=new MusicTrack[2];
        for(int track=0;track<2;track++)
        {
            double[] left=new double[count],right=new double[count];
            void Voice(int start,int end,int note,double gain,double pan)
            {
                double w=2*Math.PI*440*Math.Pow(2,(note-69)/12d)/hz;
                double a=Math.Sqrt(.5-.5*pan),b=Math.Sqrt(.5+.5*pan);
                int first=start*(hz/30),last=end*(hz/30);
                for(int k=first;k<Math.Min(count,last);k++)
                {
                    double t=(k-first)/(double)hz,u=(last-k)/(double)hz,phase=w*(k-first);
                    double attack=track==0 ? .65:.012;
                    double window=Math.Sin(.5*Math.PI*Math.Min(1,t/attack))*Math.Sin(.5*Math.PI*Math.Min(1,u/(track==0?1.15:.31)));
                    // A gently beating string bed underneath soft struck notes.
                    double value=track==0
                        ? .54*Math.Sin(phase)+.35*Math.Sin(phase*1.0021)+.11*Math.Sin(phase*2.0003)
                        :Math.Exp(-1.68*t)*(.78*Math.Sin(phase)+.15*Math.Exp(-2*t)*Math.Sin(2.003*phase)+
                            .07*Math.Exp(-3*t)*Math.Sin(3.99*phase));
                    left[k]+=a*gain*window*value;
                    right[k]+=b*gain*window*value;
                }
            }
            void Chord(int first,int last,params int[] notes)
            {
                for(int n=0;n<notes.Length;n++)Voice(first,last,notes[n],n==0 ? .165:.089,(n%2==0?-1:1)*(.13+.12*n));
            }
            int[] accents;
            if(track==0)
            {
                Chord(0,90,38,45,53,64);Chord(57,154,34,41,53,60);
                Chord(114,217,41,48,57,64);Chord(184,276,36,43,52,62);
                Chord(244,333,34,41,53,57);Chord(295,360,41,48,57,60,67);
                accents=[0,57,114,184,244,295];
            }
            else
            {
                (int Frame,int Midi,double Strength)[] motif=[
                    (12,69,.22),(36,76,.14),(60,72,.19),(72,69,.135),(96,65,.16),
                    (117,67,.14),(129,72,.265),(153,76,.20),(165,77,.125),(189,72,.18),
                    (201,67,.135),(225,64,.185),(237,65,.115),(249,69,.17),
                    (273,72,.185),(297,69,.205),(309,67,.135),(321,65,.185)];
                for(int n=0;n<motif.Length;n++)
                {
                    var (at,note,g)=motif[n];
                    double p=.43*Math.Sin(n*1.73);
                    Voice(at,at+83,note,g,p);
                    Voice(at+8,at+84,note,.14*g,-p);
                    Voice(at+16,at+85,note,.052*g,p);
                }
                accents=motif.Select(m=>m.Frame).ToArray();
            }
            string file=Path.Combine(root,(track==0?"弦乐铺底":"余音琴声")+"-"+Guid.NewGuid().ToString("N")[..8]+".wav");
            const int bytes=count*4;
            using(var writer=new BinaryWriter(new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None)))
            {
                writer.Write("RIFF"u8);writer.Write(36+bytes);writer.Write("WAVEfmt "u8);writer.Write(16);
                writer.Write((short)1);writer.Write((short)2);writer.Write(hz);writer.Write(4*hz);
                writer.Write((short)4);writer.Write((short)16);writer.Write("data"u8);writer.Write(bytes);
                static short Pcm(double value)=>checked((short)Math.Round(value*32767));
                for(int k=0;k<count;k++){writer.Write(Pcm(left[k]));writer.Write(Pcm(right[k]));}
            }
            var info=new FileInfo(file);
            VolumeKey[] volume=track==0?[new(0,0),new(22,.76),new(110,.72),new(135,.89),new(299,.79),new(359,0)]
                :[new(0,0),new(10,.92),new(98,.84),new(129,1),new(284,.88),new(329,.72),new(359,0)];
            stems[track]=new(file,info.Length,info.LastWriteTimeUtc.Ticks,0,0,Total77,1,false,volume,new(accents,[]));
        }
        return stems;
    }
}
