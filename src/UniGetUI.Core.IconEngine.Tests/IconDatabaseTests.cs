using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;

namespace UniGetUI.Core.IconEngine.Tests
{
    public sealed class IconDatabaseTests : IDisposable
    {
        private readonly IconDatabase iconStore = new();
        private readonly string _testRoot;
        private readonly TestHttpServer _server;

        public IconDatabaseTests()
        {
            _testRoot = Path.Combine(
                Path.GetTempPath(),
                nameof(IconDatabaseTests),
                Guid.NewGuid().ToString("N")
            );
            CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
            Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
            Settings.ResetSettings();

            byte[] database = File.ReadAllBytes(
                Path.Combine(AppContext.BaseDirectory, "TestData", "screenshot-database-v2.json")
            );
            _server = new TestHttpServer(request =>
                request.Url?.AbsolutePath == "/screenshot-database-v2.json"
                    ? new TestHttpResponse(200, database, "application/json")
                    : new TestHttpResponse(404, [], "text/plain")
            );
            Settings.SetValue(
                Settings.K.IconDataBaseURL,
                _server.GetUri("screenshot-database-v2.json").ToString()
            );
        }

        public void Dispose()
        {
            Settings.ResetSettings();
            _server.Dispose();
            CoreData.TEST_DataDirectoryOverride = null;
            if (Directory.Exists(_testRoot))
            {
                Directory.Delete(_testRoot, true);
            }
        }

        [Fact]
        public async Task LoadIconsAndScreenshotsDatabaseTest()
        {
            // Serializable is implicitly tested when calling the method
            // LoadIconAndScreenshotsDatabase()

            await iconStore.LoadIconAndScreenshotsDatabaseAsync();

            IconDatabase.IconCount iconCount = iconStore.GetIconCount();
            Assert.NotEqual(0, iconCount.PackagesWithIconCount);
            Assert.NotEqual(0, iconCount.PackagesWithScreenshotCount);
            Assert.NotEqual(0, iconCount.TotalScreenshotCount);
        }

        [Fact]
        public async Task TestGetExistingIconAndImagesAsync()
        {
            await iconStore.LoadIconAndScreenshotsDatabaseAsync();

            string? icon = iconStore.GetIconUrlForId("__test_entry_DO_NOT_EDIT_PLEASE");
            Assert.Equal("https://this.is.a.test/url/used_for/automated_unit_testing.png", icon);

            string[] screenshots = iconStore.GetScreenshotsUrlForId(
                "__test_entry_DO_NOT_EDIT_PLEASE"
            );
            Assert.Equal(3, screenshots.Length);
            Assert.Equal("https://image_number.com/1.png", screenshots[0]);
            Assert.Equal("https://image_number.com/2.png", screenshots[1]);
            Assert.Equal("https://image_number.com/3.png", screenshots[2]);
        }

        [Fact]
        public async Task TestGetNonExistingIconAndImagesAsync()
        {
            await iconStore.LoadIconAndScreenshotsDatabaseAsync();

            string? nonexistent_icon = iconStore.GetIconUrlForId(
                "__test_entry_THIS_ICON_DOES_NOT_EXTST"
            );
            Assert.Null(nonexistent_icon);

            string[] nonexistent_screenshots = iconStore.GetScreenshotsUrlForId(
                "__test_entry_THIS_ICON_DOES_NOT_EXTST"
            );
            Assert.Empty(nonexistent_screenshots);
        }

        [Fact]
        public void TestCachedDatabaseFreshness()
        {
            string path = Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllText(path, "{}");
                DateTime now = DateTime.UtcNow;

                File.SetLastWriteTimeUtc(path, now.AddHours(-23));
                Assert.True(IconDatabase.IsCachedDatabaseFresh(path, now));

                File.SetLastWriteTimeUtc(path, now.AddHours(-25));
                Assert.False(IconDatabase.IsCachedDatabaseFresh(path, now));
            }
            finally
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }
}
