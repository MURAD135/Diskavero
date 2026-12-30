using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
namespace Diskavero.Qualification;

// Only for explicitly requested diagnostic runs. Never changes another process.
internal readonly record struct Reading(long Disk, long Physical, long Commit, long Working, long Private,
    int Handles, double SystemCpu, double JobCpu);
internal sealed class Budget : IDisposable
{
    internal const string Name=@"Global\Diskavero.Qualification.v1";
    readonly Mutex gate;
    readonly Process job;
    readonly Stopwatch clock=Stopwatch.StartNew();
    long previousMs;
    double lastProcess;
    ulong idle,kernel,user;
    int hot,seq;
    readonly bool endurance;
    bool closed,stopped;
    [StructLayout(LayoutKind.Sequential)]
    struct Performance {
        public uint Bytes;
        public nuint Total,Limit,Peak,AvailablePages,FreePages,Cache,KTotal,KPaged,KNonpaged,PageSize;
        public uint Handles,Processes,Threads;
    }
    [DllImport("psapi.dll")] static extern bool GetPerformanceInfo(out Performance info, uint size);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out ulong idle,out ulong kernel,out ulong user);
    private Budget(Mutex m,bool hour)
    {
        gate=m; endurance=hour; job=Process.GetCurrentProcess();
        lastProcess=job.TotalProcessorTime.TotalMilliseconds;
        if(!GetSystemTimes(out idle,out kernel,out user))throw new IOException();
    }
    internal static Budget? Acquire(bool hour=false)
    {
        var m=new Mutex(false,Name);
        bool held=false;
        try
        {
            try {held=m.WaitOne(0);}
            catch(AbandonedMutexException){held=true;Console.WriteLine("previous=abandoned");}
            if(held){
                var guard=new Budget(m,hour);
                if(guard.Check(true))return guard;
                guard.Dispose();return null;
            }
            Console.WriteLine("stop=busy");m.Dispose();return null;
        }
        catch{if(held)m.ReleaseMutex();m.Dispose();throw;}
    }
    internal static string? Evaluate(Reading r,bool hour,ref int hot)
    {
        if(r.Disk<10240)return "storage";
        if(r.Physical<8192)return "physical";
        if(r.Commit<8192)return "commit";
        if(r.Working>(hour?800:1024) || r.Private>(hour?800:1280))return "memory";
        if(r.Handles>2048)return "handles";
        if(!double.IsFinite(r.SystemCpu) || !double.IsFinite(r.JobCpu) ||
            r.SystemCpu<0 || r.JobCpu<0 || r.SystemCpu>100.01)return "counters";
        hot=r.SystemCpu>=95 || r.JobCpu>=50 ? hot+1 : 0;
        return hot>=3 ? "cpu" : null;
    }
    internal bool Check(bool force=false)
    {
        if(stopped||closed)return false;
        long now=clock.ElapsedMilliseconds;
        if(!force && now-previousMs<5000)return true;
        string? why=null;
        try{
            if(!GetPerformanceInfo(out var p,(uint)Marshal.SizeOf<Performance>()) || p.PageSize==0 ||
                p.Total>p.Limit || !GetSystemTimes(out var i,out var k,out var u))throw new IOException();
            long MiB(nuint count)=>checked((long)((ulong)count*(ulong)p.PageSize))>>20;
            var dt=checked((k-kernel)+(u-user));
            job.Refresh();double cpu=job.TotalProcessorTime.TotalMilliseconds;
            double load=seq==0 || dt==0?0:100d*checked(dt-(i-idle))/dt;
            double own=seq==0 || now<=previousMs?0:100d*(cpu-lastProcess)/((now-previousMs)*Environment.ProcessorCount);
            var r=new Reading(Math.Min(new DriveInfo("C").AvailableFreeSpace,
                new DriveInfo(Path.GetPathRoot(Environment.CurrentDirectory)!).AvailableFreeSpace)>>20,
                MiB(p.FreePages),MiB(p.Limit-p.Total),
                (job.WorkingSet64+1048575)>>20,(job.PrivateMemorySize64+1048575)>>20,job.HandleCount,load,own);
            (idle,kernel,user,previousMs,lastProcess)=(i,k,u,now,cpu);
            why=Evaluate(r,endurance,ref hot);
            Console.WriteLine(FormattableString.Invariant($"capacity={++seq} ms={now} diskMiB={r.Disk} physicalMiB={r.Physical} commitMiB={r.Commit} workingMiB={r.Working} privateMiB={r.Private} handles={r.Handles} systemPct={load:F2} jobPct={own:F2} hot={hot}"));
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or OverflowException or
            InvalidOperationException or System.ComponentModel.Win32Exception){why="counters";}
        if(why!=null)Console.WriteLine("stop="+why);
        Console.Out.Flush();
        stopped=why!=null;
        return !stopped;
    }
    public void Dispose()
    {
        if(closed)return;
        closed=true;
        job.Dispose();gate.ReleaseMutex();gate.Dispose();
    }
}
