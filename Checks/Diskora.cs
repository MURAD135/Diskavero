using System.Text.Json;
using Masaha.Core;

namespace Masaha.Checks;
internal static partial class Program
{
    private static void DiskoraAccounting()
    {
        var a=Sample("owned",low:1);
        var s=Fake(a,a with {Path=Path.Combine(runRoot,"alias")},
            Sample("high") with {Key=new FileKey(7,1,1)},
            Sample("different-volume") with {Key=new FileKey(8,1,0)},
            Sample("offline",6000,null,5) with {Issue=Issue.Cloud},
            Sample("denied",null,null,6) with {Issue=Issue.Denied},
            Sample("changed",400,4096,7) with {Issue=Issue.Changed},
            new Observation(Path.Combine(runRoot,"closed"),true,Issue:Issue.Denied));
        Verify(s.Root.Counted==24 && s.Measured==4 && s.Aliases==1 && s.Coverage.AliasAllocation==8,"split index includes volume and high half");
        Verify(s.Coverage.Unmeasured==3 && s.Files==s.Measured+s.Coverage.Unmeasured && s.Root.Partial,"coverage conserved");
        Verify(s.Coverage[Issue.Denied].Files==1 && s.Coverage[Issue.Denied].Folders==1 &&
            s.Coverage[Issue.Denied].KnownLengths==0 && s.Coverage[Issue.Cloud].Logical==6000 &&
            s.Coverage[Issue.Changed].Allocated==4096 && s.Coverage.MeasuredLogical==16,"known is not attributed");
        var hints=Fake(Sample("zero",123,null,9) with {Issue=Issue.Cloud,DirectoryHint=0},
            Sample("positive",456,null,8) with {Issue=Issue.Cloud,DirectoryHint=4096},
            Sample("missing",null,null,10) with {Issue=Issue.Cloud});
        Verify(hints.Coverage.CloudPositiveHints==1 && hints.Coverage.CloudZeroHints==1 &&
            hints.Coverage.Unmeasured==3 && hints.Root.Counted==null && hints.Root.Allocated==null &&
            hints.Root.Logical==579,"directory hints never establish hydration or allocation");
        var late=Fake(a with {Links=2},Sample("late",null,null,1) with {Issue=Issue.Changed,Links=2});
        Verify(late.Measured==0 && late.Root.Counted==null && late.Coverage.Unmeasured==2 &&
            late.Coverage[Issue.Conflict].Files==1 && late.Coverage[Issue.Changed].Files==1,"changed alias invalidates owner");
        var max=Fake(Sample("one",long.MaxValue,null,1) with {Issue=Issue.Cloud},Sample("two",2,null,2) with {Issue=Issue.Cloud});
        Verify(max.Coverage[Issue.Cloud].Logical==(Int128)long.MaxValue+2 && max.Root.Logical==null && max.Root.Partial,"no overflow in evidence");
    }
    private static void EngineRouting()
    {
        var root=Folder("routes");
        Put(root,"a",3);Put(root,"b",8193);
        var standard=new Scanner(ScanRequest.Standard).Scan(root);
        foreach(var request in Enum.GetValues<ScanRequest>())
        {
            var result=new Scanner(request).Scan(root);
            Verify(result.Requested==request && result.LabUnavailable==(request is ScanRequest.Incremental or ScanRequest.Mft),"route disclosure");
            Verify(!result.Root.Partial && result.Measured==2 && result.Root.Counted==standard.Root.Counted &&
                result.Root.Logical==8196 && Integrity.FullKey(result)==Integrity.FullKey(standard),"route rescan parity");
        }
    }
    private static void ReconcileDelta()
    {
        const long delta=17179869184L;
        var uncertain=Sample("pending",delta,delta,2);
        var stable=Sample("stable");
        var before=Fake(stable,uncertain with {Issue=Issue.Changed});
        var after=Fake(stable,uncertain);
        Verify(after.Root.Counted-before.Root.Counted==delta && after.Root.Logical==before.Root.Logical &&
            before.Coverage.Unmeasured==1 && before.Root.Partial,"coverage only changes attributed subtotal");
        var grown=Fake(stable with {Logical=4+delta,Allocated=8+delta});
        Verify(grown.Root.Counted-Fake(stable).Root.Counted==delta && !grown.Root.Partial,"real change can produce same numeric difference");
        var duplicated=Fake(uncertain,uncertain with {Path=stable.Path});
        Verify(duplicated.Root.Allocated-duplicated.Root.Counted==delta && duplicated.Aliases==1,"different contracts same delta");
        Console.WriteLine("syntheticDelta=17179869184 alternativeCauses=3");
    }
    private static void ExportIdentity()
    {
        string dir=Folder("identity");
        var s=Fake(Sample("private-marker",6,null,1) with {Issue=Issue.Cloud});
        var dest=Path.Join(dir,"sample.json");
        Report.Write(dest,s,true,true);
        using var doc=JsonDocument.Parse(File.ReadAllBytes(dest));
        var r=doc.RootElement;
        Verify(r.GetProperty("schema").GetInt32()==2 && r.GetProperty("application").GetString()=="Diskavero" &&
            r.GetProperty("informationalVersion").GetString()=="0.5.2-alpha" &&
            r.GetProperty("developer").GetString()=="Murad Adnan Khayoon" &&
            r.GetProperty("unmeasuredFiles").GetInt32()==1 &&
            r.GetProperty("coverageByReason")[0].GetProperty("reason").GetString()=="Cloud" &&
            r.GetProperty("coverageByReason")[0].GetProperty("knownAllocatedBytes").ValueKind==JsonValueKind.Null &&
            r.GetProperty("coverageByReason")[0].GetProperty("knownLogicalBytes").GetString()=="6" &&
            !r.GetRawText().Contains("private-marker"),"JSON identity and privacy");
        var csv=Path.Join(dir,"sample.csv");Report.Write(csv,s,true,false);
        Verify(File.ReadAllText(csv).Contains("Diskavero,Murad Adnan Khayoon,© 2026 Murad Adnan Khayoon") &&
            !File.ReadAllText(csv).Contains("private-marker"),"CSV identity and privacy");
    }
}
