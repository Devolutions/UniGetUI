using UniGetUI.Core.Data;

namespace UniGetUI.Core.IconEngine.Tests
{
    public sealed class IconCacheEngineTests : IDisposable
    {
        private readonly string _testRoot;
        private readonly TestHttpServer _server;
        private readonly string _uniGetUiIconUrl;
        private readonly string _elevenClockIconUrl;

        public IconCacheEngineTests()
        {
            _testRoot = Path.Combine(
                Path.GetTempPath(),
                nameof(IconCacheEngineTests),
                Guid.NewGuid().ToString("N")
            );
            CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");

            Dictionary<string, byte[]> icons = new(StringComparer.Ordinal)
            {
                ["/unigetui.png"] = File.ReadAllBytes(TestDataPath("unigetui.png")),
                ["/elevenclock.png"] = File.ReadAllBytes(TestDataPath("elevenclock.png")),
            };
            _server = new TestHttpServer(request =>
                icons.TryGetValue(request.Url?.AbsolutePath ?? "", out byte[]? body)
                    ? new TestHttpResponse(200, body, "image/png")
                    : new TestHttpResponse(404, [], "text/plain")
            );
            _uniGetUiIconUrl = _server.GetUri("unigetui.png").ToString();
            _elevenClockIconUrl = _server.GetUri("elevenclock.png").ToString();
        }

        public void Dispose()
        {
            _server.Dispose();
            CoreData.TEST_DataDirectoryOverride = null;
            if (Directory.Exists(_testRoot))
            {
                Directory.Delete(_testRoot, true);
            }
        }

        private static string TestDataPath(string fileName) =>
            Path.Combine(AppContext.BaseDirectory, "TestData", fileName);

        [Theory]
        [InlineData(@"..\..\..\evil")]
        [InlineData("../../evil")]
        [InlineData("..")]
        [InlineData("CON")]
        [InlineData("icon. ")]
        [InlineData("")]
        public static void GetIconCacheDirectory_StaysInsideTheIconCache(string packageId)
        {
            string root = Path.GetFullPath(CoreData.UniGetUICacheDirectory_Icons);
            string resolved = Path.GetFullPath(
                IconCacheEngine.GetIconCacheDirectory("TestManager", packageId)
            );

            Assert.StartsWith(root + Path.DirectorySeparatorChar, resolved, StringComparison.Ordinal);
            Assert.Equal(
                Path.Combine(root, "TestManager"),
                Path.GetDirectoryName(resolved)
            );
        }

        [Fact]
        public static void GetIconCacheDirectory_KeepsLossilySanitisedIdsApart()
        {
            string[] colliding = ["A/B", "AB", "CON", "_CON", "icon. ", "icon"];

            var directories = colliding
                .Select(id => IconCacheEngine.GetIconCacheDirectory("TestManager", id))
                .ToList();

            Assert.Equal(colliding.Length, directories.Distinct(StringComparer.Ordinal).Count());
        }

        [Fact]
        public void TestCacheEngineForSha256()
        {
            Uri ICON_1 = new Uri(_uniGetUiIconUrl);
            byte[] HASH_1 =
            [
                0xB7,
                0x41,
                0xC3,
                0x18,
                0xBF,
                0x2B,
                0x07,
                0xAA,
                0x92,
                0xB2,
                0x7A,
                0x1B,
                0x4D,
                0xC5,
                0xEE,
                0xC4,
                0xD1,
                0x9B,
                0x22,
                0xD4,
                0x0A,
                0x13,
                0x26,
                0xA7,
                0x45,
                0xA4,
                0xA7,
                0xF5,
                0x81,
                0x8E,
                0xAF,
                0xFF,
            ];
            Uri ICON_2 = new Uri(_elevenClockIconUrl);
            byte[] HASH_2 =
            [
                0x9E,
                0xB8,
                0x7A,
                0x5A,
                0x64,
                0xCA,
                0x6D,
                0x8D,
                0x0A,
                0x7B,
                0x98,
                0xC5,
                0x4F,
                0x6A,
                0x58,
                0x72,
                0xFD,
                0x94,
                0xC9,
                0xA6,
                0x82,
                0xB3,
                0x2B,
                0x90,
                0x70,
                0x66,
                0x66,
                0x1C,
                0xBF,
                0x81,
                0x97,
                0x97,
            ];

            string managerName = "TestManager";
            string packageId = "Package55";

            string extension = ICON_1.ToString().Split(".")[^1];
            string expectedFile = Path.Join(
                IconCacheEngine.GetIconCacheDirectory(managerName, packageId),
                $"icon.{extension}"
            );
            if (File.Exists(expectedFile))
            {
                File.Delete(expectedFile);
            }

            // Download a hashed icon
            CacheableIcon icon = new(ICON_1, HASH_1);
            string? path = IconCacheEngine.GetCacheOrDownloadIcon(icon, managerName, packageId, 0);
            Assert.NotNull(path);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));

            File.SetLastWriteTime(path, DateTime.Now.AddMinutes(-5));
            DateTime oldModificationDate = File.GetLastWriteTime(path);

            // Test the same icon, modification date shouldn't change
            icon = new CacheableIcon(ICON_1, HASH_1);
            path = IconCacheEngine.GetCacheOrDownloadIcon(icon, managerName, packageId, 0);
            Assert.NotNull(path);
            DateTime newModificationDate = File.GetLastWriteTime(path);

            Assert.Equal(oldModificationDate, newModificationDate);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));

            // Attempt to retrieve a different icon. The modification date SHOULD have changed
            icon = new CacheableIcon(ICON_2, HASH_2);
            path = IconCacheEngine.GetCacheOrDownloadIcon(icon, managerName, packageId, 0);
            Assert.NotNull(path);
            DateTime newIconModificationDate = File.GetLastWriteTime(path);

            Assert.NotEqual(oldModificationDate, newIconModificationDate);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));

            // Give an invalid hash: The icon should not be cached not returned
            icon = new CacheableIcon(ICON_2, HASH_1);
            path = IconCacheEngine.GetCacheOrDownloadIcon(icon, managerName, packageId, 0);
            Assert.Null(path);
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void TestCacheEngineForPackageVersion()
        {
            Uri URI = new Uri(_uniGetUiIconUrl);
            string VERSION = "v3.01";
            string MANAGER_NAME = "TestManager";
            string PACKAGE_ID = "Package2";

            string extension = URI.ToString().Split(".")[^1];
            string expectedFile = Path.Join(
                IconCacheEngine.GetIconCacheDirectory(MANAGER_NAME, PACKAGE_ID),
                $"icon.{extension}"
            );
            if (File.Exists(expectedFile))
            {
                File.Delete(expectedFile);
            }

            // Download an icon through version verification
            CacheableIcon icon = new(URI, VERSION);
            string? path = IconCacheEngine.GetCacheOrDownloadIcon(
                icon,
                MANAGER_NAME,
                PACKAGE_ID,
                0
            );
            Assert.NotNull(path);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));

            File.SetLastWriteTime(path, DateTime.Now.AddMinutes(-5));
            DateTime oldModificationDate = File.GetLastWriteTime(path);

            // Test the same version, the icon should not get touched
            icon = new CacheableIcon(URI, VERSION);
            path = IconCacheEngine.GetCacheOrDownloadIcon(icon, MANAGER_NAME, PACKAGE_ID, 0);
            Assert.NotNull(path);
            DateTime newModificationDate = File.GetLastWriteTime(path);

            Assert.Equal(oldModificationDate, newModificationDate);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));

            // Test a new version, the icon should be downloaded again
            icon = new CacheableIcon(URI, VERSION + "-beta0");
            path = IconCacheEngine.GetCacheOrDownloadIcon(icon, MANAGER_NAME, PACKAGE_ID, 0);
            Assert.NotNull(path);
            DateTime newNewModificationDate = File.GetLastWriteTime(path);

            Assert.Equal(oldModificationDate, newNewModificationDate);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));
        }

        [Fact]
        public void TestCacheEngineForIconUri()
        {
            Uri URI_1 = new Uri(_uniGetUiIconUrl);
            Uri URI_2 = new Uri(_elevenClockIconUrl);
            string managerName = "TestManager";
            string packageId = "Package12";

            string extension = URI_1.ToString().Split(".")[^1];
            string expectedFile = Path.Join(
                IconCacheEngine.GetIconCacheDirectory(managerName, packageId),
                $"icon.{extension}"
            );
            if (File.Exists(expectedFile))
            {
                File.Delete(expectedFile);
            }

            // Download an icon through URI verification
            CacheableIcon icon = new(URI_1);
            string? path = IconCacheEngine.GetCacheOrDownloadIcon(icon, managerName, packageId, 0);
            Assert.NotNull(path);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));

            File.SetLastWriteTime(path, DateTime.Now.AddMinutes(-5));
            DateTime oldModificationDate = File.GetLastWriteTime(path);

            // Test the same URI, the icon should not get touched
            icon = new CacheableIcon(URI_1);
            path = IconCacheEngine.GetCacheOrDownloadIcon(icon, managerName, packageId, 0);
            Assert.NotNull(path);
            DateTime newModificationDate = File.GetLastWriteTime(path);

            Assert.Equal(oldModificationDate, newModificationDate);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));

            // Test a new URI, the icon should be downloaded again
            icon = new CacheableIcon(URI_2);
            path = IconCacheEngine.GetCacheOrDownloadIcon(icon, managerName, packageId, 0);
            Assert.NotNull(path);
            DateTime newNewModificationDate = File.GetLastWriteTime(path);

            Assert.NotEqual(oldModificationDate, newNewModificationDate);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));
        }

        [Fact]
        public void TestCacheEngineForPackageSize()
        {
            Uri ICON_1 = new Uri(_uniGetUiIconUrl);
            int ICON_1_SIZE = 19788;
            Uri ICON_2 = new Uri(_elevenClockIconUrl);
            int ICON_2_SIZE = 19747;
            string managerName = "TestManager";
            string packageId = "Package3";

            // Clear any cache for reproducible data
            string extension = ICON_1.ToString().Split(".")[^1];
            string expectedFile = Path.Join(
                IconCacheEngine.GetIconCacheDirectory(managerName, packageId),
                $"icon.{extension}"
            );
            if (File.Exists(expectedFile))
            {
                File.Delete(expectedFile);
            }

            // Cache an icon
            CacheableIcon icon = new(ICON_1, ICON_1_SIZE);
            string? path = IconCacheEngine.GetCacheOrDownloadIcon(icon, managerName, packageId, 0);
            Assert.NotNull(path);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));

            File.SetLastWriteTime(path, DateTime.Now.AddMinutes(-5));
            DateTime oldModificationDate = File.GetLastWriteTime(path);

            // Attempt to retrieve the same icon again.
            icon = new CacheableIcon(ICON_1, ICON_1_SIZE);
            path = IconCacheEngine.GetCacheOrDownloadIcon(icon, managerName, packageId, 0);
            Assert.NotNull(path);
            DateTime newModificationDate = File.GetLastWriteTime(path);

            // The modification date shouldn't have changed
            Assert.Equal(oldModificationDate, newModificationDate);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));

            // Attempt to retrieve a different icon. The modification date SHOULD have changed
            icon = new CacheableIcon(ICON_2, ICON_2_SIZE);
            path = IconCacheEngine.GetCacheOrDownloadIcon(icon, managerName, packageId, 0);
            Assert.NotNull(path);
            DateTime newIconModificationDate = File.GetLastWriteTime(path);

            Assert.NotEqual(oldModificationDate, newIconModificationDate);
            Assert.Equal(expectedFile, path);
            Assert.True(File.Exists(path));

            // Give an invalid size: The icon should not be cached not returned
            icon = new CacheableIcon(ICON_1, ICON_1_SIZE + 1);
            path = IconCacheEngine.GetCacheOrDownloadIcon(icon, managerName, packageId, 0);
            Assert.Null(path);
            Assert.False(File.Exists(path));
        }
    }
}
