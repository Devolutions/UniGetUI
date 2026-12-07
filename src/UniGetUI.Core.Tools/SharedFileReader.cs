namespace UniGetUI.Core.Tools;

/// <summary>
/// Reads a file that another process replaces in place, such as the software catalog the
/// Devolutions Agent writes. The handle allows writes, deletes and renames, so a replacement is
/// not refused while UniGetUI reads, and a read that lands between the old file going and the new
/// one arriving is tried once more.
/// </summary>
public static class SharedFileReader
{
    internal static TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(100);

    public static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public static byte[] ReadAllBytes(string path) =>
        WithOneRetry(() =>
        {
            using var stream = Open(path);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        });

    public static string ReadAllText(string path) =>
        WithOneRetry(() =>
        {
            using var reader = new StreamReader(Open(path));
            return reader.ReadToEnd();
        });

    public static async Task<string> ReadAllTextAsync(string path)
    {
        try
        {
            return await ReadTextAsync(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            await Task.Delay(RetryDelay);
            return await ReadTextAsync(path);
        }
    }

    private static async Task<string> ReadTextAsync(string path)
    {
        using var reader = new StreamReader(Open(path));
        return await reader.ReadToEndAsync();
    }

    private static T WithOneRetry<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Thread.Sleep(RetryDelay);
            return read();
        }
    }
}
