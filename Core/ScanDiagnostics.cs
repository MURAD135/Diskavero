using System.Diagnostics;

namespace Masaha.Core;

/// <summary>Aggregate only. Native call times accumulate across workers, not wall time.</summary>
public sealed class ScanDiagnostics
{
    public int Workers { get; internal set; }
    public int BatchSize { get; internal set; }
    internal long locationChecks, locationTicks, bindings, groups, pending, direct, repeated, names, folderOpens, fileOpens, batches, queries, special, links, mismatch, failures, denied, unsupported;
    internal long idDifferences, attributeDifferences, timeDifferences, lengthDifferences;
    internal long bindingTicks;
    internal long openTicks, namedTicks, queryTicks, directoryTicks, treeTicks, accountTicks;
    public long NamedQueries => names;
    public long Opens => folderOpens + fileOpens;
    public long DirectoryBatches => batches;
    public long Rechecks => links + mismatch + failures;
    public long Special => special;
    public long MultiLink => links;
    public long MetadataMismatch => mismatch;
    public long NameFailures => failures;
    public long Queries => queries;
    private static double Ms(long ticks) => 1000d*ticks/Stopwatch.Frequency;
    public double OpenMs => Ms(openTicks);
    public double MetadataMs => Ms(queryTicks+namedTicks+bindingTicks+locationTicks);
    public double DiscoveryMs => Ms(directoryTicks);
    public double TreeMs => Ms(treeTicks-accountTicks);
    public double AccountMs => Ms(accountTicks);
    internal readonly struct Span(ScanDiagnostics d, Kind k) : IDisposable
    {
        readonly long start=Stopwatch.GetTimestamp();
        public void Dispose()
        {
            long elapsed=Stopwatch.GetTimestamp()-start;
            switch(k)
            {
                case Kind.Tree: d.treeTicks+=elapsed;break;
                case Kind.Account: d.accountTicks+=elapsed;break;
                case Kind.Directory: Interlocked.Increment(ref d.batches);Interlocked.Add(ref d.directoryTicks,elapsed);break;
                case Kind.Location: Interlocked.Increment(ref d.locationChecks);Interlocked.Add(ref d.locationTicks,elapsed);break;
                case Kind.Binding: d.bindings++; d.bindingTicks+=elapsed;break;
                case Kind.Name: Interlocked.Increment(ref d.names);Interlocked.Add(ref d.namedTicks,elapsed);break;
                case Kind.Query: Interlocked.Increment(ref d.queries);Interlocked.Add(ref d.queryTicks,elapsed);break;
                case Kind.Folder: Interlocked.Increment(ref d.folderOpens);Interlocked.Add(ref d.openTicks,elapsed);break;
                case Kind.File: Interlocked.Increment(ref d.fileOpens);Interlocked.Add(ref d.openTicks,elapsed);break;
            }
        }
    }
    internal enum Kind { Directory, Location, Binding, Name, Query, Folder, File, Tree, Account }
    internal Span Time(Kind k)=>new(this,k);
    public override string ToString() =>
        $"workers={Workers} batch={BatchSize} locations={locationChecks} locationMs={Ms(locationTicks):F2} groups={groups} queued={pending} direct={direct} bindings={bindings} reopened={repeated} directoryFetch={batches} folderOpens={folderOpens} fileOpens={fileOpens} queries={queries} names={names} special={special} rechecks={Rechecks} links={links} mismatch={mismatch} idDiff={idDifferences} attrDiff={attributeDifferences} timeDiff={timeDifferences} lengthDiff={lengthDifferences} failed={failures} denied={denied} unsupported={unsupported} openMs={OpenMs:F2} bindingMs={Ms(bindingTicks):F2} namedMs={Ms(namedTicks):F2} queryMs={Ms(queryTicks):F2} directoryMs={DiscoveryMs:F2} treeMs={TreeMs:F2} accountMs={AccountMs:F2}";
}
