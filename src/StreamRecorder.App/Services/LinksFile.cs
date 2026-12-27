using System.IO;
using StreamRecorder.Core;

namespace StreamRecorder.App.Services;

/// <summary>Reads a links file for the import. Problems come back as <see cref="UserInputException"/> with a text for the user.</summary>
public static class LinksFile
{
    private const long MaxBytes = 1024 * 1024;

    public static async Task<string> ReadAsync(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxBytes) throw new UserInputException("This file is larger than 1 MB.");
            return await File.ReadAllTextAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UserInputException("The file could not be read: " + ex.Message);
        }
    }
}
