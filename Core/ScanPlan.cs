using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Masaha.EngineChecks")]
[assembly: InternalsVisibleTo("Masaha.Checks")]
namespace Masaha.Core;

// The desktop never opens a volume device. Both modes anchor metadata
// requests to the same parent handles and use a single accounting reducer.
internal readonly record struct ScanPlan(int Workers, FallbackReason Reason)
{
    internal EngineKind Engine => Workers>1 ? EngineKind.ParallelNtfs : EngineKind.Standard;

    internal static ScanPlan Select(ScanMode mode,string path)
    {
        if(mode==ScanMode.Standard) return new(1,FallbackReason.None);
        if(!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || path.Length<3 ||
           !char.IsAsciiLetter(path[0]) || path[1]!=':' || path[2]!='\\') return new(1,FallbackReason.Scope);
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,26100)) return new(1,FallbackReason.Capability);
        try
        {
            var drive=new DriveInfo(path[..3]);
            if(drive.DriveType!=DriveType.Fixed) return new(1,FallbackReason.Device);
            return Decide(drive.DriveFormat,Environment.ProcessorCount);
        }
        catch(UnauthorizedAccessException) { return new(1,FallbackReason.Access); }
        catch(Exception ex) when(ex is IOException or ArgumentException or NotSupportedException)
        { return new(1,FallbackReason.Error); }
    }

    internal static ScanPlan Decide(string format,int cpus) =>
        !format.Equals("NTFS",StringComparison.OrdinalIgnoreCase) ? new(1,FallbackReason.FileSystem) :
        cpus<2 ? new(1,FallbackReason.Capability) : new(Math.Min(4,cpus),FallbackReason.None);
}

internal sealed class BatchFailure(Exception cause,FallbackReason reason=FallbackReason.Error)
    : Exception("Metadata worker unavailable",cause)
{
    public FallbackReason Reason { get; }=reason;
}
