using System.Runtime.InteropServices;

namespace StreamRecorder.Engine;

/// <summary>Moves a file to the Windows Recycle Bin (spec 9.4 "Delete file").</summary>
internal static class RecycleBin
{
    private const uint FoDelete = 0x3;
    // ALLOWUNDO: to the bin instead of gone. WANTNUKEWARNING: when the file cannot go to the bin
    // (drive without a bin, file too big for it) Windows asks before deleting for good; No aborts.
    // The rest: no other dialogs.
    internal const ushort UndoSilently = 0x0040 | 0x4000 | 0x0010 | 0x0004 | 0x0400;   // ALLOWUNDO | WANTNUKEWARNING | NOCONFIRMATION | SILENT | NOERRORUI

    /// <summary>False when the file does not exist, Windows refused or the user said no to a permanent delete.</summary>
    public static bool Move(string path)
    {
        var full = Path.GetFullPath(path);   // a relative path would be deleted for good
        if (!File.Exists(full)) return false;

        var operation = new FileOperation
        {
            Function = FoDelete,
            From = full + "\0",   // the list ends with a second null; the marshaller adds the first
            Flags = UndoSilently,
        };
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

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref FileOperation operation);
}
