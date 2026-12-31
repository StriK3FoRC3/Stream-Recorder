using Microsoft.Win32.SafeHandles;

namespace StreamRecorder.Repeats;

/// <summary>
/// Reads size and write time of a file from an open handle. Windows does not update the folder listing while a
/// writer has a file open.
/// </summary>
public static class RecordingFile
{
    public static (long Size, DateTime LastWriteUtc) Stamp(string path)
    {
        using SafeFileHandle file = Open(path);
        return (RandomAccess.GetLength(file), File.GetLastWriteTimeUtc(file));
    }

    /// <summary>
    /// Opens for reading. This handle lets others write, rename and delete the file. ffmpeg does not: while it reads a
    /// recording, others can write to it but not rename or delete it.
    /// </summary>
    internal static SafeFileHandle Open(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// True when the file changed less than <paramref name="minAge"/> ago, or its writer lets nobody read it.
    /// A write time more than that in the future is a wrong clock, not a new file: it would be skipped for ever.
    /// </summary>
    public static bool IsStillRecording(string path, TimeSpan minAge)
    {
        try
        {
            TimeSpan age = DateTime.UtcNow - Stamp(path).LastWriteUtc;
            return age < minAge && age > -minAge;
        }
        catch (IOException e) when (IsInUse(e))
        {
            return true;
        }
    }

    /// <summary>A sharing or lock violation.</summary>
    internal static bool IsInUse(IOException e) => (e.HResult & 0xFFFF) is 32 or 33;
}
