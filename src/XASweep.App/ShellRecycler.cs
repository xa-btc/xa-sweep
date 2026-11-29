using XASweep.Core;

namespace XASweep.App;

/// <summary>Native file operations are disabled in the read-only desktop toolkit.</summary>
public sealed class ShellRecycler : IRecycler
{
    public void Recycle(string path) => throw new NotSupportedException("XA Sweep is read-only. Recycling and deletion are disabled.");
}
