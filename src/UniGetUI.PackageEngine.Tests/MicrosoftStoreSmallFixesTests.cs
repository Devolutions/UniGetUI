#if WINDOWS
using UniGetUI.PackageEngine.Managers.MicrosoftStoreManager;
using UniGetUI.PackageEngine.Managers.MicrosoftStoreManager.Internal;
using UniGetUI.PackageEngine.Managers.WinGet.ClientHelpers;

namespace UniGetUI.PackageEngine.Tests;

public sealed class MicrosoftStoreSmallFixesTests
{
    private static string[] Lines(string text) => text.Replace("\r\n", "\n").Split('\n');

    // Captured verbatim from `store search "wechat"` (store.exe 22610.1401.18.0, 80 columns).
    // Every wrap here is at a word boundary, including "Signal Messenger," which fills its
    // 17-cell column exactly before "LLC".
    private const string WeChatSearchOutput = """
        Searching for "wechat"…

        ── Search Results for "wechat" ─────────────────────────────────────────────────

        ┌────────────────────┬────────────────┬───────────────────┬────────────┬───────┐
        │ Name               │ Product ID     │ Publisher         │ Categories │ Price │
        ├────────────────────┼────────────────┼───────────────────┼────────────┼───────┤
        │ WeChat             │ XPFCKBRNFZQ62G │ Tencent WeChat    │ Social     │ Free  │
        │                    │                │ Limited           │            │       │
        │ Viber              │ XPFM5P5KDWF0JP │ Viber Media S.A   │ Social     │ Free  │
        │                    │                │ R.L.              │            │       │
        │ Telegram for       │ 9N97ZCKPD60Q   │ Unigram, Inc.     │ Social     │ Free  │
        │ Windows (Unigram)  │                │                   │            │       │
        │ TeamSpeak          │ XPDCJ80KGNRVSS │ TeamSpeak Systems │ Social     │ Free  │
        │                    │                │ GmbH              │            │       │
        │ Signal Private     │ XP89119P9F2PCQ │ Signal Messenger, │ Social     │ Free  │
        │ Messenger          │                │ LLC               │            │       │
        └────────────────────┴────────────────┴───────────────────┴────────────┴───────┘
        """;

    // Same table layout, with cells store.exe broke mid-word because the word is wider than
    // its column: the `Personaliza` / `tion` break reported live, and a Chinese publisher,
    // which has no spaces and is wrapped wherever the column ends (two cells per character).
    private const string MidWordSearchOutput = """
        ┌─────────────┬──────────────┬─────────────────┬─────────────┬───────┐
        │ Name        │ Product ID   │ Publisher       │ Categories  │ Price │
        ├─────────────┼──────────────┼─────────────────┼─────────────┼───────┤
        │ Dynamic     │ 9NBLGGH1ZBKW │ Christophe      │ Personaliza │ Free  │
        │ Theme       │              │ Lavalle         │ tion        │       │
        │ WeChat      │ 9NBLGGH1ZBK2 │ 腾讯科技（深圳  │ Social      │ Free  │
        │             │              │ ）有限公司      │             │       │
        └─────────────┴──────────────┴─────────────────┴─────────────┴───────┘
        """;

    [Fact]
    public void WrappedCellsKeepTheSpaceAtWordBoundaries()
    {
        var items = MicrosoftStoreOutput.ParseSearch(Lines(WeChatSearchOutput));

        Assert.Equal(
            [
                "Tencent WeChat Limited",
                "Viber Media S.A R.L.",
                "Unigram, Inc.",
                "TeamSpeak Systems GmbH",
                "Signal Messenger, LLC",
            ],
            items.Select(i => i.Publisher)
        );
        Assert.Contains(items, i => i.Name == "Telegram for Windows (Unigram)");
        Assert.Contains(items, i => i.Name == "Signal Private Messenger");
    }

    [Fact]
    public void CellsBrokenMidWordAreJoinedWithoutASpace()
    {
        var items = MicrosoftStoreOutput.ParseSearch(Lines(MidWordSearchOutput));

        Assert.Equal(2, items.Count);
        Assert.Equal("Dynamic Theme", items[0].Name);
        Assert.Equal("Christophe Lavalle", items[0].Publisher);
        Assert.Equal("Personalization", items[0].Categories);
        Assert.Equal("9NBLGGH1ZBK2", items[1].ProductId);
        Assert.Equal("腾讯科技（深圳）有限公司", items[1].Publisher);
    }

    [Fact]
    public void LogoReadingDoesNotSkipTheNodeAfterTheStoreLogo()
    {
        // </Logo> is directly followed by </Properties>; skipping it used to leave the reader
        // believing it was still inside <Properties>, so the later depth-2 <Logo> was taken.
        const string manifest = """
            <?xml version="1.0" encoding="utf-8"?>
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Properties>
                <DisplayName>Sample</DisplayName>
                <Logo>Assets\StoreLogo.png</Logo>
              </Properties>
              <Extensions>
                <Logo>Assets\NotTheStoreLogo.png</Logo>
              </Extensions>
            </Package>
            """;

        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(manifest));
        IReadOnlyList<AppxLogoReference> references = AppxLogoPicker.ReadLogoReferences(stream);

        Assert.Equal([new AppxLogoReference(@"Assets\StoreLogo.png", AppxLogoKind.StoreLogo)], references);
    }

    [Fact]
    public void LogoPickerFollowsMrtQualifierFolders()
    {
        string root = Path.Combine(Path.GetTempPath(), nameof(MicrosoftStoreSmallFixesTests), Guid.NewGuid().ToString("N"));
        try
        {
            void Touch(string relative)
            {
                string path = Path.Combine(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, [1]);
            }

            File.WriteAllText(
                Path.Combine(Directory.CreateDirectory(root).FullName, "AppxManifest.xml"),
                """
                <?xml version="1.0" encoding="utf-8"?>
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                         xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
                  <Properties><Logo>Assets\StoreLogo.png</Logo></Properties>
                  <Applications><Application Id="App">
                    <uap:VisualElements Square44x44Logo="Assets\AppList.png" Square150x150Logo="Assets\MedTile.png" />
                  </Application></Applications>
                </Package>
                """
            );

            Touch(@"Assets\scale-100\StoreLogo.png");
            Touch(@"Assets\scale-100\MedTile.png");
            Touch(@"Assets\contrast-standard\scale-400\MedTile.png");
            Touch(@"Assets\contrast-high\scale-400\AppList.targetsize-256_altform-unplated.png");
            Touch(@"Assets\contrast-black_targetsize-256\AppList.png");
            Touch(@"Assets\NotAQualifier\AppList.targetsize-256_altform-unplated.png");

            // Folder qualifiers count: the 600px contrast-standard tile beats the 150px one,
            // and high-contrast or non-qualifier folders are never used.
            Assert.Equal(
                Path.Combine(root, "Assets", "contrast-standard", "scale-400", "MedTile.png"),
                AppxLogoPicker.FindBestLogo(root)
            );

            // Folder and file qualifiers combine, and an unplated variant wins.
            Touch(@"Assets\targetsize-256\AppList.altform-unplated.png");
            Assert.Equal(
                Path.Combine(root, "Assets", "targetsize-256", "AppList.altform-unplated.png"),
                AppxLogoPicker.FindBestLogo(root)
            );
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WinGetStoreIconPrefersLargeSquareLogoThenTileClosestTo300()
    {
        const string withLogo = """
            {"Images":[
              {"ImagePurpose":"Tile","Uri":"//store-images/tile-620","Width":620,"Height":620},
              {"ImagePurpose":"Logo","Uri":"//store-images/logo-1080x1920","Width":1080,"Height":1920},
              {"ImagePurpose":"Logo","Uri":"//store-images/logo-300","Width":300,"Height":300}
            ]}
            """;
        Assert.Equal("https://store-images/logo-300", WinGetIconsHelper.SelectMicrosoftStoreIconUri(withLogo, "X"));

        const string tilesOnly = """
            {"Images":[
              {"ImagePurpose":"Tile","Uri":"//store-images/tile-620","Width":620,"Height":620},
              {"ImagePurpose":"Tile","Uri":"//store-images/tile-310x150","Width":310,"Height":150},
              {"ImagePurpose":"Tile","Uri":"//store-images/tile-150","Width":150,"Height":150},
              {"ImagePurpose":"Logo","Uri":"//store-images/logo-100","Width":100,"Height":100}
            ]}
            """;
        // Ranking by max height used to pick the 620px tile; the policy picks the square
        // image in 100..512 closest to 300px.
        Assert.Equal("https://store-images/tile-150", WinGetIconsHelper.SelectMicrosoftStoreIconUri(tilesOnly, "X"));

        Assert.Null(WinGetIconsHelper.SelectMicrosoftStoreIconUri("""{"Images":[{"ImagePurpose":"Screenshot","Uri":"//a","Height":1}]}""", "X"));
    }
}
#endif
