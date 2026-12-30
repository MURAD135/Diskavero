using Masaha.Core;

// The only paths used here belong to this freshly generated NTFS test. No host data.
internal static class ScopeTest
{
    private sealed class BeforeTransfer(string first, string later, string outside, int workers) : ISource
    {
        internal bool Moved;
        internal bool MarkerObserved;

        public IEnumerable<Observation> Read(string root, CancellationToken token)
        {
            // Exercise the provider directly, including prefetch, independently of machine policy.
            var source = new WindowsSource(workers, 192, 16);
            foreach (var item in source.Read(root, token))
            {
                if (item.Path == first && !Moved)
                {
                    Directory.Move(later, outside);
                    Directory.CreateDirectory(Path.Combine(outside, "child", Marker));
                    Directory.CreateDirectory(later);
                    Moved = true;
                }
                if (item.Path.Contains(Marker, StringComparison.Ordinal)) MarkerObserved = true;
                yield return item;
            }
        }
    }

    private const string Marker = "outside-only-after-move";

    internal static void Run()
    {
        WindowsSource.RequireDirectoryIdentity(1,true);
        foreach(var pair in new (ulong? Volume,bool Id)[]{(null,true),(1,false),(null,false)})
        {
            try
            {
                WindowsSource.RequireDirectoryIdentity(pair.Volume,pair.Id);
                throw new InvalidDataException("unbound directory admitted");
            }
            catch(BatchFailure error) when(error.Reason==FallbackReason.Capability) { }
        }
        Console.WriteLine("PASS missing directory identities require full Standard fallback");
        Relocate(false);
        Relocate(true);
        Relocate(false,4,false,false,6);
        Relocate(true,4,false,false,6);
        int failures=0;
        foreach(int workers in new[]{1,2})
            foreach(bool ancestor in new[]{false,true})
                try { Relocate(true,workers,true,ancestor); }
                catch(InvalidDataException) { failures++; }
        foreach(int workers in new[]{1,4})
            foreach(bool active in new[]{false,true})
                Relocate(active,workers,compact:true);
        if(failures!=0)throw new InvalidDataException($"uncontained={failures}");
    }
    private static void Relocate(bool active,int workers=2,bool single=false,bool ancestor=false,int extra=0,bool compact=false)
    {
        var cwd = new DirectoryInfo(Environment.CurrentDirectory);
        if (!OperatingSystem.IsWindows() || cwd.FullName.StartsWith(@"\\") ||
            new DriveInfo(cwd.Root.FullName) is not { DriveType: DriveType.Fixed, DriveFormat: "NTFS", AvailableFreeSpace: > 134217728 })
            throw new InvalidDataException("requires local test volume");
        for (var p = cwd; p != null; p = p.Parent)
            if ((p.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | (FileAttributes)0x440000)) != 0)
                throw new InvalidDataException("unsafe ancestor");
        var job = Path.Combine(cwd.FullName, "scope-" + Guid.NewGuid().ToString("N"));
        if (Path.Exists(job)) throw new InvalidDataException("existing job");
        var root = Path.Combine(job, "selected");
        var first = Directory.CreateDirectory(Path.Combine(root, "group", "A")).FullName;
        var later = single ? first : Directory.CreateDirectory(Path.Combine(root, "group", "B")).FullName;
        for(int j=0;j<extra;j++) Directory.CreateDirectory(Path.Combine(root,"group","more-"+j));
        if(active) later=first;
        Directory.CreateDirectory(Path.Combine(later, "child"));
        var outside = Path.Combine(job, "moved");
        var trigger=first;
        if(ancestor)
        {
            trigger=Path.Combine(later,"a.bin");
            using var sample=new FileStream(trigger,FileMode.CreateNew);
            sample.WriteByte(1);
        }
        if(compact) root=Path.Combine(root,"group");
        var test = new BeforeTransfer(trigger, later, outside, workers);
        var result = compact ? new Scanner(new WindowsSource(workers,192,16)).Scan(root,progress:p=>{
            if(p.Current.Contains(Marker,StringComparison.Ordinal))test.MarkerObserved=true;
            if(p.Current!=first || test.Moved)return;
            Directory.Move(later,outside);
            Directory.CreateDirectory(Path.Combine(outside,"child",Marker));
            Directory.CreateDirectory(later);
            test.Moved=true;
        }) : new Scanner(test).Scan(root);
        bool node = result.Nodes.Any(n => n.Path.Contains(Marker, StringComparison.Ordinal));
        bool leaked = false;
        foreach (bool json in new[] { true, false })
        {
            string destination = Path.Combine(job, json ? "report.json" : "report.csv");
            Report.Write(destination, result, false, json);
            leaked |= File.ReadAllText(destination).Contains(Marker, StringComparison.Ordinal);
        }
        Console.WriteLine($"scopeTest compact={compact} extra={extra} workers={workers} single={single} ancestor={ancestor} active={active} moved={test.Moved} providerMarker={test.MarkerObserved} nodeMarker={node} exportMarker={leaked} partial={result.Root.Partial} issues={result.Issues}");
        if (!test.Moved || !Directory.Exists(Path.Combine(outside, "child", Marker)) ||
            test.MarkerObserved || node || leaked || !result.Root.Partial || result.Issues == 0)
            throw new InvalidDataException("prefetched sibling moved beyond selected scope");
    }
}
