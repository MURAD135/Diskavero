using Masaha.IncrementalLab;
using static System.Buffers.Binary.BinaryPrimitives;


namespace Masaha.IncrementalChecks;
internal static partial class Program
{
    private static void Check(bool ok,string label) { if(!ok) throw new InvalidDataException(label); }
    public static void Main()
    {
        var old=new JournalState(2,3,0,0,3936);
        var now=old with{Next=4192};
        byte[] raw=new byte[4192];
        void Put(int at,int size,int id)
        {
            var r=raw.AsSpan(at,size);
            WriteInt32LittleEndian(r,size);r[4]=2;r[8]=(byte)id;r[16]=3;
            WriteInt64LittleEndian(r[24..],at);WriteUInt32LittleEndian(r[40..],0x80000002);
            r[52]=32;r[56]=(byte)(size==64?2:32);r[58]=60;
            for(int i=0;i<r[56];i+=2)r[60+i]=(byte)'g';
        }
        Put(3936,96,5);Put(4096,96,7);
        var wire=new byte[200];
        WriteInt64LittleEndian(wire,4192);
        raw.AsSpan(3936,96).CopyTo(wire.AsSpan(8));
        raw.AsSpan(4096,96).CopyTo(wire.AsSpan(104));
        var ok=Changes.Replay(old,now,wire,raw,default,out int gaps);
        Check(gaps==1 && ok.Count==2 && ok.Dirty(5) && ok.Dirty(7),"sealed-positive");
        int rejected=0;
        void No(Action run,string expected)
        {
            try{run();throw new InvalidDataException("false-accept");}
            catch(Rebuild e){Check(e.Message==expected,"unexpected-"+e.Message);rejected++;}
        }
        var page=WindowProof.Match(3936,4192,wire,raw,out _);
        No(()=>Changes.Parse(old,now,page,default,true),"padding");
        No(()=>Changes.Parse(old,now,new Page(3936,wire),default,true),"missing-record");
        void Test()=>Changes.Replay(old,now,wire,raw,default,out _);
        for(int i=4032;i<4096;i++){raw[i]=1;No(Test,"unproved-gap");raw[i]=0;}
        Put(4032,64,6);
        No(Test,"unproved-gap");
        raw.AsSpan(4032,64).Clear();
        raw[4140]^=1;No(Test,"raw-divergence");raw[4140]^=1;
        No(()=>WindowProof.Match(3936,4192,wire,raw.AsSpan(0,4191),out _),"evidence-bounds");
        No(()=>Changes.Replay(old,now with{Journal=9},wire,raw,default,out _),"different-journal");
        No(()=>Changes.Replay(old,now with{Volume=9},wire,raw,default,out _),"different-volume");
        No(()=>Changes.Replay(old,now with{First=4096},wire,raw,default,out _),"journal-gap");
        No(()=>WindowProof.Match(3936,4192,wire.AsSpan(0,104),raw,out _),"unproved-tail");
        No(()=>WindowProof.Match(3936,4192,wire.AsSpan(0,199),raw,out _),"evidence-length");
        Console.WriteLine($"windowTests=pass positive=1 negative={rejected} omittedValid64=rejected contaminated=64 liveSkipped=false");
    }
}
