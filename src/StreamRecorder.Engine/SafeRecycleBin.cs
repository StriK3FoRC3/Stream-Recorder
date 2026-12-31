using System.ComponentModel;
using System.Runtime.InteropServices;

namespace StreamRecorder.Engine;

/// <param name="Moved">The file is in the Recycle Bin. When false the file is still where it was.</param>
/// <param name="Reason">Why the file could not be moved. Null when it was.</param>
internal sealed record RecycleOutcome(bool Moved, string? Reason = null);

/// <summary>A file as it is now. Two paths with the same volume and number are one file.</summary>
internal readonly record struct FileMark(uint Volume, ulong Number, long Size, long Written)
{
    public bool IsSameFile(FileMark other) => Volume == other.Volume && Number == other.Number;
}

/// <summary>Puts a file into the Recycle Bin. It never deletes a file for good: whatever goes wrong, the file stays.</summary>
internal interface IRecycleBin
{
    RecycleOutcome MoveToBin(string path);
}

/// <summary>
/// Moves a file to the Recycle Bin without any dialog and without ever losing it.
/// <para>
/// The trap: when a file does not fit in the bin, or the bin is switched off for that drive ("Don't move files to the Recycle Bin"),
/// Windows asks "delete for good?". With the confirmations off (which is needed for "no dialog") the same call deletes the file for good, and there is no
/// API flag that says "refuse instead". The bin settings live in the registry per drive and change between Windows versions, so they are not a safe thing to read.
/// </para>
/// <para>
/// So the file is held by a second name (an NTFS hard link) while the shell call runs. After the call the link count tells what happened:
/// the bin moves the file by renaming it on the same drive, so its new name in the bin and our link are two names of one file (count 2).
/// A permanent delete leaves only our link (count 1): the file is then put back under its old name. A drive without hard links (not NTFS) is refused
/// before anything is touched, and so is a drive that has no bin (removable and network drives).
/// </para>
/// </summary>
internal sealed class SafeRecycleBin : IRecycleBin
{
    /// <summary>The second name of the file while it is moved.</summary>
    public const string KeepSuffix = ".trash-keep.tmp";

    private const uint FoDelete = 0x3;
    // ALLOWUNDO (to the bin) | NOCONFIRMATION | SILENT | NOERRORUI | NOCONFIRMMKDIR: no dialog of any kind.
    private const ushort NoDialog = 0x0040 | 0x0010 | 0x0004 | 0x0400 | 0x0200;

    private readonly Func<string, bool> _shellDelete;

    public SafeRecycleBin() : this(ShellDelete) { }

    /// <param name="shellDelete">Tests only: stands in for the shell call. Returns true when the call reported success.</param>
    internal SafeRecycleBin(Func<string, bool> shellDelete) => _shellDelete = shellDelete;

    public RecycleOutcome MoveToBin(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);   // a relative path would be a different file once the shell resolves it
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new RecycleOutcome(false, "the path is not valid");
        }

        if (!File.Exists(full)) return new RecycleOutcome(false, "the file is missing");
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return new RecycleOutcome(false, "the file is not on a local drive");
        try
        {
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || new DriveInfo(root).DriveType != DriveType.Fixed)
                return new RecycleOutcome(false, "this drive has no Recycle Bin");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return new RecycleOutcome(false, "the drive cannot be checked");
        }

        var keep = full + KeepSuffix;
        if (File.Exists(keep)) return new RecycleOutcome(false, "an earlier safety link is still there");
        var namesBefore = LinkCount(full);   // a file that has other names already must not fool the count below
        if (namesBefore == 0) return new RecycleOutcome(false, "the file cannot be read");
        if (!CreateHardLink(keep, full, IntPtr.Zero)) return new RecycleOutcome(false, "the drive cannot hold a safety link");

        bool called;
        try
        {
            called = _shellDelete(full);
        }
        catch (Exception ex) when (ex is Win32Exception or COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            called = false;
        }

        var gone = !File.Exists(full);
        if (called && gone && LinkCount(keep) > namesBefore)
        {
            TryDelete(keep);   // the bin has the file: our second name is not needed any more
            return new RecycleOutcome(true);
        }

        if (!gone)
        {
            TryDelete(keep);   // the shell refused: nothing happened to the file
            return new RecycleOutcome(false, "Windows did not move it");
        }

        // The file name is gone and the bin does not have it: it was deleted for good. The second name still holds the data: give the file back.
        try
        {
            File.Move(keep, full);
            return new RecycleOutcome(false, "the Recycle Bin cannot take it");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RecycleOutcome(false, $"the Recycle Bin cannot take it; the file was kept as {Path.GetFileName(keep)}");
        }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>How many names the file has. 0 when it cannot be read.</summary>
    internal static uint LinkCount(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(handle.DangerousGetHandle(), out var info) ? info.NumberOfLinks : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Which file the path leads to, with its size and write time. Null when it is not there or cannot be read.</summary>
    internal static FileMark? Mark(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandle(handle.DangerousGetHandle(), out var info)) return null;
            return new FileMark(info.VolumeSerialNumber, (ulong)info.FileIndexHigh << 32 | info.FileIndexLow, (long)info.FileSizeHigh << 32 | info.FileSizeLow,
                (long)info.LastWriteTime.dwHighDateTime << 32 | (uint)info.LastWriteTime.dwLowDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool ShellDelete(string full)
    {
        var operation = new FileOperation { Function = FoDelete, From = full + "\0", Flags = NoDialog };   // the list ends with a second null; the marshaller adds the first
        return SHFileOperation(ref operation) == 0 && !operation.AnyOperationsAborted;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOperation
    {
        public IntPtr Window;
        public uint Function;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool AnyOperationsAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref FileOperation operation);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(IntPtr file, out ByHandleFileInformation information);
}
