using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;

namespace Masaha.Desktop;

public partial class Workspace
{
    internal bool Qualification { get; set; }
    internal bool QualificationStarted { get; private set; }
    private static string Fixture => Path.Combine(Environment.CurrentDirectory,"viewlab-input-v1");
    internal static bool CanQualify()
    {
        if(!Console.IsOutputRedirected || Environment.GetEnvironmentVariable("DISKAVERO_FIXTURE")!="viewlab-input-v1" ||
            !Environment.CurrentDirectory.EndsWith(@"\work\orbit\view",StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(Fixture) || Fixture[1]!=':') return false;
        try
        {
            var drive=new DriveInfo(Fixture[..3]);
            if(drive.DriveType!=DriveType.Fixed || drive.DriveFormat!="NTFS" || drive.AvailableFreeSpace<(10L<<30)) return false;
            string part=Fixture[..3];
            foreach(string segment in Fixture[3..].Split('\\'))
            {
                part=Path.Join(part,segment);
                if((File.GetAttributes(part)&(FileAttributes.ReparsePoint|FileAttributes.Offline|(FileAttributes)0x440000))!=0)return false;
            }
            return true;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){return false;}
    }

    // Internal package qualification only. Fixed fixture, no file output, user input or desktop automation.
    internal async Task Qualify(Window host,string flag)
    {
        QualificationStarted=true;
        using var budget=Diskavero.Qualification.Budget.Acquire(true);
        if(budget==null){Application.Current.Shutdown(4);return;}
        CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
        if(flag=="--qualify-identity")
        {
            await InspectIdentity(host);
            return;
        }
        using var p=Process.GetCurrentProcess();
        var clock=Stopwatch.StartNew();
        var start=DateTime.UtcNow;
        var last=start;
        double maxGap=0,maxCancel=0;
        int warm=0;
        int seconds=flag=="--qualify-hour" ? 3600 : flag=="--qualify-six" ? 21600 : 0;
        int steps=seconds==0 ? 5 : seconds/30+1;
        void Log(string line){ Console.WriteLine(line);Console.Out.Flush(); }
        async Task WaitForView()
        {
            long t=Stopwatch.GetTimestamp();
            while(running!=null || preparingFirstPage)
            {
                if(disposed || Stopwatch.GetElapsedTime(t).TotalSeconds>10) throw new TimeoutException();
                if(!budget.Check())
                {
                    if(running!=null)Cancel(CancelScan,new RoutedEventArgs());
                    throw new InvalidOperationException();
                }
                await Task.Delay(10);
            }
            UpdateLayout();
        }
        try
        {
            Log($"rendered=true utc={start:O} seconds={seconds} steps={steps}");
            Target.Text=Fixture;
            Smart.IsChecked=true;
            for(int i=0;i<steps;i++)
            {
                var cpu=p.TotalProcessorTime;
                double wait=(seconds==0?i*2:i*30)-clock.Elapsed.TotalSeconds;
                while(true)
                {
                    if(!budget.Check()){Application.Current.Shutdown(4);return;}
                    var left=(seconds==0?i*2:i*30)-clock.Elapsed.TotalSeconds;
                    if(left<=0)break;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(5,left))+TimeSpan.FromMilliseconds(5));
                }
                var now=DateTime.UtcNow;
                var idle=p.TotalProcessorTime-cpu;
                maxGap=Math.Max(maxGap,(now-last).TotalSeconds);
                last=now;
                if(!CanQualify() || disposed || maxGap>35 || Target.Text!=Fixture)throw new InvalidOperationException();
                Begin(Analyze,new RoutedEventArgs());
                var t=Stopwatch.GetTimestamp();
                Cancel(CancelScan,new RoutedEventArgs());
                await WaitForView();
                var cancel=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                maxCancel=Math.Max(maxCancel,cancel);
                if(snapshot is not {Cancelled:true,Root.Partial:true,Files:<384} || cancel>2000)
                    throw new InvalidDataException("cancel");
                t=Stopwatch.GetTimestamp();
                Begin(Rescan,new RoutedEventArgs());
                await WaitForView();
                double ready=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                if(snapshot is not {Cancelled:false,Root.Partial:false,Files:384,Folders:12,Measured:384,
                    Root.Logical:2528832,Root.Counted:3420160} || firstRows==null)throw new InvalidDataException("rescan");
                p.Refresh();
                if(i==2)warm=p.HandleCount;
                Log($"cycle={i+1} utc={now:O} elapsed={clock.Elapsed.TotalSeconds:F3} cancelMs={cancel:F2} readyMs={ready:F2} workingMiB={p.WorkingSet64/1048576d:F2} privateMiB={p.PrivateMemorySize64/1048576d:F2} idleSec={Math.Max(0,wait):F2} idleCpuMs={idle.TotalMilliseconds:F2} handles={p.HandleCount} engine={snapshot.Engine}");
                if(p.PeakWorkingSet64>800L*1048576)throw new InvalidOperationException();
            }
            double wall=(DateTime.UtcNow-start).TotalSeconds;
            bool pass=clock.Elapsed.TotalSeconds>=seconds && wall>=seconds && Math.Abs(clock.Elapsed.TotalSeconds-wall)<5 &&
                maxGap<=35 && warm>0 && p.HandleCount<=warm+8;
            Log($"wall={wall:F3} maxGap={maxGap:F2} cancelMax={maxCancel:F2} peakMiB={p.PeakWorkingSet64/1048576d:F2} handles={warm}->{p.HandleCount} pass={pass}");
            Begin(Rescan,new RoutedEventArgs());
            bool active=running!=null;
            host.Close();
            Log($"activeClose={active} disposed={disposed}");
            Environment.ExitCode=pass && active && disposed?0:2;
        }
        catch(Exception ex)
        {
            Log($"failed={ex.GetType().Name} check={(ex is InvalidDataException?ex.Message:"guard")} elapsed={clock.Elapsed.TotalSeconds:F2}");
            Application.Current.Shutdown(2);
        }
    }
}
