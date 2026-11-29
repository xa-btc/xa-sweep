using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace XASweep.Control;

internal sealed class PrivateRendezvous : IDisposable
{
    private readonly string path;
    private readonly FileStream ownership;
    private string? exactContent;

    public PrivateRendezvous(string directory)
    {
        directory = System.IO.Path.GetFullPath(directory);
        RejectReparseAncestors(directory);
        Directory.CreateDirectory(directory);
        RejectReparseAncestors(directory);
        var identity = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No current Windows identity.");
        var security = new DirectorySecurity();
        security.SetOwner(identity);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(security);
        path = System.IO.Path.Combine(directory, "control.json");
        var lockPath = System.IO.Path.Combine(directory, "control.lock");
        RejectReparseAncestors(lockPath);
        ownership = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public void Publish(string content)
    {
        RejectReparseAncestors(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // The private parent ACL is inherited before any credential bytes are written.
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
            exactContent = content;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void Dispose()
    {
        try
        {
            RejectReparseAncestors(path);
            if (exactContent is not null) RemoveExactRendezvous();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { ownership.Dispose(); }
    }

    private void RemoveExactRendezvous()
    {
        // Acquire read + DELETE access while denying concurrent writes/replacements. Mark this
        // verified file handle for deletion, so a path replacement can never delete a new host's file.
        using var handle = CreateFileW(path, 0x80010000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) return;
        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length > 16384) return;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        if (!string.Equals(reader.ReadToEnd(), exactContent, StringComparison.Ordinal)) return;
        var disposition = new FileDisposition { DeleteFile = true };
        _ = SetFileInformationByHandle(handle, 4, ref disposition, (uint)Marshal.SizeOf<FileDisposition>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDisposition { [MarshalAs(UnmanagedType.Bool)] public bool DeleteFile; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref FileDisposition information, uint bufferSize);

    private static void RejectReparseAncestors(string path)
    {
        for (string? current = System.IO.Path.GetFullPath(path); current is not null; current = System.IO.Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Control files must not use reparse points.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
