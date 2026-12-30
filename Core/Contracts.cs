namespace Masaha.Core;

public readonly record struct FileKey(ulong Volume, ulong Low, ulong High);
public enum Issue { None, Denied, Missing, Io, Changed, Link, Mount, Reparse, Cloud, Unsupported, Conflict, Overflow, Offline }
public enum Quality { Measured, Estimated, Unavailable, Unsupported, Conflicting }

public readonly record struct Observation(string Path, bool IsDirectory, long? Logical = null,
    long? Allocated = null, FileKey? Key = null, uint Links = 0, DateTime? ModifiedUtc = null,
    Issue Issue = Issue.None, FileAttributes Attributes = 0)
{
    public long? DirectoryHint { get; init; }
}

public interface ISource
{
    IEnumerable<Observation> Read(string root, CancellationToken token);
}

public enum ScanMode { Standard, Smart }
public enum EngineKind { Standard, ParallelNtfs }
public enum ScanStage { Reading, Aggregating, Ready }
public enum FallbackReason { None, FileSystem, Device, Capability, Error, Scope, Access }

public readonly record struct Pulse(int Files, int Folders, int Issues, long? Logical,
    long? Counted, string Current, TimeSpan Elapsed)
{
    public ScanStage Stage { get; init; }
    public EngineKind Engine { get; init; }
    public FallbackReason Fallback { get; init; }
}

public sealed record Filter(string Name = "", string Path = "", string Extension = "",
    long? Min = null, long? Max = null, DateTime? FromUtc = null, DateTime? UntilUtc = null);
