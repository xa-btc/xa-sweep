using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace XASweep.Core;

public static class PathSafety
{
    public const FileAttributes ExcludedAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    public static string Root(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!System.IO.Path.IsPathFullyQualified(path)) throw new IOException("Choose an absolute local project folder.");
        var full = System.IO.Path.GetFullPath(path).TrimEnd(System.IO.Path.DirectorySeparatorChar);
        if (full.Length < 4 || full.StartsWith("\\\\", StringComparison.Ordinal) || new DriveInfo(System.IO.Path.GetPathRoot(full)!).DriveType == DriveType.Network || !Directory.Exists(full))
            throw new IOException("Select a local project folder, not a drive root or network share.");
        NoLinks(full);
        return full;
    }

    public static void Inside(string root, string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        if (!full.StartsWith(root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Path is outside the selected folder.");
        NoLinks(full);
    }

    public static void NoLinks(string path)
    {
        for (var current = System.IO.Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = System.IO.Path.GetDirectoryName(current))
        {
            var attributes = File.GetAttributes(current);
            if ((attributes & ExcludedAttributes) != 0)
                throw new IOException("Links, junctions, cloud placeholders and devices are excluded: " + current);
        }
    }

    public static FileStream OpenRead(string path, bool allowDelete = false)
    {
        NoLinks(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, allowDelete ? FileShare.Read | FileShare.Delete : FileShare.Read);
        try
        {
            if (OperatingSystem.IsWindows() && (!GetFileInformationByHandle(stream.SafeFileHandle, out var info) || info.NumberOfLinks != 1 || ((FileAttributes)info.Attributes & ExcludedAttributes) != 0))
                throw new IOException("Cannot verify a single physical file; hard links are excluded: " + path);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, AccessTime, WriteTime;
        public uint Volume, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}
