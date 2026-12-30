using System.Diagnostics;
using Masaha.Core;

namespace Masaha.IncrementalLab;

internal enum Operation { Standard, Build, Incremental }
internal sealed record Outcome(Snapshot Data, Operation Mode, string Reason, int Events = 0,
    int Rechecked = 0, int Reused = 0, bool Saved = false, int AuditOpens = 0)
{
    internal double FeedMs, MergeMs, AuditMs, ReduceMs, SealMs;
}

internal static partial class Runner
{
    private sealed class Source(IndexData data) : ISource
    {
        public IEnumerable<Observation> Read(string root, CancellationToken token)
        {
            foreach (var row in data.Rows)
            {
                token.ThrowIfCancellationRequested();
                yield return row.Observe(root, data.State.Volume);
            }
        }
    }

    internal static bool Valid(JournalState state) => state.Complete && state.Journal != 0 &&
        state.Volume != 0 && state.First >= 0 && state.LowestValid >= 0 && state.Next >= state.First &&
        state.Next >= state.LowestValid;

    // One synchronous caller per vault. A failed, cancelled or ambiguous update never returns
    // the previous index as a current scan. Only a bounded disposable guest can open the native transport.
    internal static Outcome Run(TestScope scope, IChangeFeed feed, Vault index, CancellationToken token = default, int auditWorkers=4,Action? beforeAuditBatch=null)
    {
        Outcome Full(string reason) => new(new Scanner().Scan(scope.Root, token), Operation.Standard, reason);
        if (!index.Enabled) return Full("disabled");
        string failure;
        try
        {
            token.ThrowIfCancellationRequested();
            var watch=Stopwatch.StartNew();
            var header = feed.Poll();
            if (!Valid(header)) throw new Rebuild("journal-invalid");
            var prior = index.Load();
            if(prior!=null && (prior.State.Volume!=header.Volume || prior.State.Journal!=header.Journal ||
                prior.State.Next<header.First || prior.State.Next<header.LowestValid || prior.State.Next>header.Next))
                throw new Rebuild(prior.State.Volume!=header.Volume?"different-volume":
                    prior.State.Journal!=header.Journal?"different-journal":"journal-gap");
            var changes = prior == null ? new Changes() :
                Changes.Parse(prior.State, header, feed.Read(prior.State.Next), token,feed is BinaryFeed);
            double sourceMs=watch.Elapsed.TotalMilliseconds;
            var data = Native.Read(scope, header, prior, changes, token, out int opened);
            if (prior != null) changes.Verify(prior, data);
            // Directory stamps alone cannot prove current access, allocation or link count.
            // Pay for an independent handle audit while journal completeness remains unqualified.
            double merged=watch.Elapsed.TotalMilliseconds;
            var check = Native.Read(scope, header, null, new Changes(), token, out int extra,auditWorkers,beforeAuditBatch);
            if (extra != data.Rows.Count(r=>!r.Directory) || check.RootId!=data.RootId ||
                check.RootChanged != data.RootChanged || !data.Rows.SequenceEqual(check.Rows))
                throw new Rebuild("tree-changed");
            double audited=watch.Elapsed.TotalMilliseconds;
            var result = new Scanner(new Source(data)).Scan(scope.Root, token);
            token.ThrowIfCancellationRequested();
            if (result.Cancelled || result.Root.Partial || result.Issues != 0 || result.Files != result.Measured)
                throw new Rebuild("partial-reduction");
            if (feed.Poll() != header) throw new Rebuild("journal-moving");
            double reduced=watch.Elapsed.TotalMilliseconds;
            bool saved = index.Save(data);
            token.ThrowIfCancellationRequested();
            if (feed.Poll() != header) throw new Rebuild("journal-moving");
            return new Outcome(result, prior == null ? Operation.Build : Operation.Incremental,
                saved ? "verified" : "not-stored", changes.Count, opened, result.Files - opened, saved, extra)
            {
                FeedMs=sourceMs,MergeMs=merged-sourceMs,AuditMs=audited-merged,
                ReduceMs=reduced-audited,SealMs=watch.Elapsed.TotalMilliseconds-reduced
            };
        }
        catch (Rebuild error) { failure = error.Message; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { failure = "cancelled"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            OverflowException or NotSupportedException or System.Security.Cryptography.CryptographicException)
        {
            failure = "unavailable";
        }
        try { index.Invalidate(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Security.Cryptography.CryptographicException) { failure = "cache-unavailable"; }
        return Full(failure);
    }
}
