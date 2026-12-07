namespace UniGetUI.Core.Tools.Tests;

public sealed class SharedFileReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), nameof(SharedFileReaderTests), Guid.NewGuid().ToString("N"));

    public SharedFileReaderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void AnotherProcessCanReplaceTheFileWhileItIsOpen()
    {
        string path = Path.Combine(_root, "SoftwareCatalog.json");
        File.WriteAllText(path, "old");

        using (var reader = new StreamReader(SharedFileReader.Open(path)))
        {
            // The name is released at once, as a replacing rename releases it.
            File.Delete(path);
            File.WriteAllText(path, "new");
            Assert.Equal("old", reader.ReadToEnd());
        }

        Assert.Equal("new", SharedFileReader.ReadAllText(path));

        if (OperatingSystem.IsWindows())
        {
            // File.OpenRead does not share deletion, which is what blocked the replacement.
            using var blocking = File.OpenRead(path);
            Assert.Throws<IOException>(() => File.Delete(path));
        }
    }

    [Fact]
    public async Task AFileMissingMidReplaceIsReadOnceMore()
    {
        string path = Path.Combine(_root, "SoftwareCatalog.json");
        var previous = SharedFileReader.RetryDelay;
        SharedFileReader.RetryDelay = TimeSpan.FromSeconds(2);
        try
        {
            var arrival = Task.Run(async () =>
            {
                await Task.Delay(200);
                File.WriteAllText(path, "arrived");
            });

            Assert.Equal("arrived", await SharedFileReader.ReadAllTextAsync(path));
            await arrival;
            Assert.Equal("arrived"u8.ToArray(), SharedFileReader.ReadAllBytes(path));
        }
        finally
        {
            SharedFileReader.RetryDelay = previous;
        }
    }

    [Fact]
    public void AFileStillMissingAfterTheRetryIsReported()
    {
        var previous = SharedFileReader.RetryDelay;
        SharedFileReader.RetryDelay = TimeSpan.Zero;
        try
        {
            Assert.Throws<FileNotFoundException>(() => SharedFileReader.ReadAllBytes(Path.Combine(_root, "missing.json")));
        }
        finally
        {
            SharedFileReader.RetryDelay = previous;
        }
    }
}
