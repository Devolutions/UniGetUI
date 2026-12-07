namespace UniGetUI.Core.Tools.Tests;

public class HardWrapUnwrapperTests
{
    [Fact]
    public void UnwrapsAParagraphHardWrappedAtAFixedWidth()
    {
        string description =
            "Die AusweisApp ist eine Software, die Sie auf Ihrem Smartphone, Computer oder Tablet installieren, um\n"
            + "IhrenPersonalausweis, Ihren elektronischen Aufenthaltstitel oder die eID-Karte auszulesen und sich so\n"
            + "digital auszuweisen. Darüber hinaus ermöglicht die AusweisApp den verschlüsselten Datenaustausch\n"
            + "zwischen Ausweis und Online-Dienst, bei dem Sie sich identifizieren möchten.";

        Assert.Equal(
            "Die AusweisApp ist eine Software, die Sie auf Ihrem Smartphone, Computer oder Tablet installieren, um "
                + "IhrenPersonalausweis, Ihren elektronischen Aufenthaltstitel oder die eID-Karte auszulesen und sich so "
                + "digital auszuweisen. Darüber hinaus ermöglicht die AusweisApp den verschlüsselten Datenaustausch "
                + "zwischen Ausweis und Online-Dienst, bei dem Sie sich identifizieren möchten.",
            HardWrapUnwrapper.Unwrap(description)
        );
    }

    [Fact]
    public void UnwrapsCrLfLines()
    {
        string text =
            "This package description was wrapped by an editor at a fixed column so that\r\n"
            + "it fits in a terminal window.";

        Assert.Equal(
            "This package description was wrapped by an editor at a fixed column so that it fits in a terminal window.",
            HardWrapUnwrapper.Unwrap(text)
        );
    }

    [Fact]
    public void KeepsHeadingsAndListItemsOfReleaseNotes()
    {
        string notes =
            "Anwender\n"
            + "- Visuelle Anpassungen und Optimierungen der grafischen Oberfläche.\n"
            + "- Optimierung einzelner Barrierefreiheitsfunktionen.\n"
            + "- Unterstützung der arm64-Architektur auf Windows.\n"
            + "- Behebung folgender Sicherheitslücken, die die Stabilität der Anwendung gefährden könnten: CVE-2026-89157, CVE-2026-89158, CVE-2026-89160, CVE-2026-89156, CVE-2026-89161, CVE-2026-89162, CVE-2026-105946, CVE-2026-114366, CVE-2026-114369, CVE-2026-116337.\n"
            + "Entwickler\n"
            + "- RSA-Signaturen mit PKCS#1 v1.5 in TLS werden weiterhin unterstützt.";

        Assert.Same(notes, HardWrapUnwrapper.Unwrap(notes));
    }

    [Fact]
    public void KeepsAHeadingThatFollowsTheLongestListItem()
    {
        string notes =
            "Added\n"
            + "- A setting to choose where downloaded installers are stored by default\n"
            + "Fixed\n"
            + "- A crash on startup";

        Assert.Same(notes, HardWrapUnwrapper.Unwrap(notes));
    }

    [Fact]
    public void KeepsLinesThatEndASentence()
    {
        string notes =
            "The release has been in the works for almost twelve months, covering bug fixes.\n"
            + "You can get the executables from GitHub or from our official repositories.";

        Assert.Same(notes, HardWrapUnwrapper.Unwrap(notes));
    }

    [Fact]
    public void KeepsTextWhoseLinesAreTooLongToBeHardWrapped()
    {
        string notes =
            "You can get the executables from GitHub or even better via our official repositories for Debian, Ubuntu and Fedora (new) and all latest versions are supported (Bookworm, Mantic Minotaur, Fedora 39), as well as the upcoming ones\n"
            + "Installation/update instructions, as well as even an easy one command way you find in the comprehensive instructions page, just select the way you would like to go for";

        Assert.Same(notes, HardWrapUnwrapper.Unwrap(notes));
    }

    [Fact]
    public void KeepsAShortLineFollowedByMoreText()
    {
        string text =
            "A tool that converts images between many common formats on the command line\n"
            + "Supports\n"
            + "PNG, JPEG and WebP images.";

        Assert.Same(text, HardWrapUnwrapper.Unwrap(text));
    }

    [Fact]
    public void UnwrapsEachParagraphOnItsOwnAndKeepsBlankLines()
    {
        string text =
            "The first paragraph of this description was wrapped by its author at a fixed\n"
            + "column of about eighty characters.\n"
            + "\n"
            + "The second paragraph was wrapped at the same column by the very same editor\n"
            + "and must stay a separate paragraph.";

        Assert.Equal(
            "The first paragraph of this description was wrapped by its author at a fixed column of about eighty characters.\n"
                + "\n"
                + "The second paragraph was wrapped at the same column by the very same editor and must stay a separate paragraph.",
            HardWrapUnwrapper.Unwrap(text)
        );
    }

    [Fact]
    public void UnwrapsAListItemContinuationIndentedUnderItsText()
    {
        string text =
            "- Fixed an issue where the package list would not refresh after an update was\n"
            + "  installed from the command line\n"
            + "- Fixed a crash";

        Assert.Equal(
            "- Fixed an issue where the package list would not refresh after an update was installed from the command line\n"
                + "- Fixed a crash",
            HardWrapUnwrapper.Unwrap(text)
        );
    }

    [Fact]
    public void KeepsAnIndentedLineUnderPlainText()
    {
        string text =
            "Run the following command after installing the package to finish the setup\n"
            + "    tool --init";

        Assert.Same(text, HardWrapUnwrapper.Unwrap(text));
    }

    [Fact]
    public void KeepsMarkdownStructure()
    {
        string text =
            "This package description uses markdown headings and tables in its content\n"
            + "## Features\n"
            + "| Column | Value |";

        Assert.Same(text, HardWrapUnwrapper.Unwrap(text));
    }

    [Fact]
    public void KeepsLinesThatEachHoldALinkOrInlineCode()
    {
        string notes =
            "##### Software\n"
            + "[Visual Studio 2022 release notes](https://docs.microsoft.com/en-us/visualstudio/releases/2022/release-notes)\n"
            + "[Visual Studio 2019 release notes](https://docs.microsoft.com/en-us/visualstudio/releases/2019/release-notes)\n"
            + "\n"
            + "`choco install Firefox --params \"/NoTaskbarShortcut /NoDesktopShortcut /NoAutoUpdate\"`\n"
            + "`choco install Firefox --params \"/l:en-GB /RemoveDistributionDir\"`";

        Assert.Same(notes, HardWrapUnwrapper.Unwrap(notes));
    }

    [Fact]
    public void KeepsAnInnerFenceInsideALongerFence()
    {
        string text =
            "````\n"
            + "```\n"
            + "choco install example --params \"/InstallDir:C:\\Tools\\Example /NoDesktopShortcut\"\n"
            + "choco install example --params \"/NoStartMenuShortcut\"\n"
            + "```\n"
            + "````";

        Assert.Same(text, HardWrapUnwrapper.Unwrap(text));
    }

    [Fact]
    public void KeepsLinesInsideAnIndentedCodeBlock()
    {
        string text =
            "    choco install example --params \"/InstallDir:C:\\Tools\\Example /NoDesktopShortcut\"\n"
            + "    choco install example --params \"/NoStartMenuShortcut\"";

        Assert.Same(text, HardWrapUnwrapper.Unwrap(text));
    }

    [Theory]
    [InlineData("  ")]
    [InlineData("\\")]
    public void KeepsAMarkdownHardBreak(string marker)
    {
        string text =
            "This package description was wrapped by an editor at a fixed column so that" + marker + "\r\n"
            + "it fits in a terminal window.";

        Assert.Same(text, HardWrapUnwrapper.Unwrap(text));
    }

    [Fact]
    public void KeepsLinesInsideAFencedCodeBlock()
    {
        string text =
            "```\n"
            + "choco install example --params \"/InstallDir:C:\\Tools\\Example /NoDesktopShortcut\"\n"
            + "choco install example --params \"/NoStartMenuShortcut\"\n"
            + "```";

        Assert.Same(text, HardWrapUnwrapper.Unwrap(text));
    }

    [Fact]
    public void KeepsSeparateNotesOfWhichOnlyOneIsLong()
    {
        string notes =
            "Display type values for custom types\n"
            + "Navigate to the corresponding keys in HKLM/HKCU/HKCR\n"
            + "Minor bug fixes";

        Assert.Same(notes, HardWrapUnwrapper.Unwrap(notes));
    }

    [Fact]
    public void UnwrapsListItemsWithAHangingIndent()
    {
        string notes =
            " + Added an HDR-to-SDR tone mapper setting, in Settings and in the context\n"
            + "     menu of HDR images. It is used to show HDR images on SDR displays, and\n"
            + "     when saving or copying HDR images and screen captures as SDR.\n"
            + "    * Default:        The image's range mapped to that of SDR (as before).\n"
            + " + Added playback of animated images: APNG, GIF, WebP and AVIF.";

        Assert.Equal(
            " + Added an HDR-to-SDR tone mapper setting, in Settings and in the context menu of HDR images. It is used to show HDR images on SDR displays, and when saving or copying HDR images and screen captures as SDR.\n"
                + "    * Default:        The image's range mapped to that of SDR (as before).\n"
                + " + Added playback of animated images: APNG, GIF, WebP and AVIF.",
            HardWrapUnwrapper.Unwrap(notes)
        );
    }

    [Fact]
    public void UnwrapsStarListItemContinuations()
    {
        string notes =
            "* Fixed an issue where the package list would not refresh after an update was\n"
            + "  installed from the command line\n"
            + "* Fixed a crash";

        Assert.Equal(
            "* Fixed an issue where the package list would not refresh after an update was installed from the command line\n"
                + "* Fixed a crash",
            HardWrapUnwrapper.Unwrap(notes)
        );
    }

    [Fact]
    public void ToleratesAHandWrappedLineInAWrappedParagraph()
    {
        string description =
            "worktrunk (wt) is a Git worktree manager designed for trunk-based development workflows.\n"
            + "It simplifies creating, switching between, and managing Git worktrees, making it easy to\n"
            + "work on multiple features or branches simultaneously without the overhead of stashing\n"
            + "or switching branches in a single working directory.";

        Assert.Equal(
            "worktrunk (wt) is a Git worktree manager designed for trunk-based development workflows.\n"
                + "It simplifies creating, switching between, and managing Git worktrees, making it easy to "
                + "work on multiple features or branches simultaneously without the overhead of stashing "
                + "or switching branches in a single working directory.",
            HardWrapUnwrapper.Unwrap(description)
        );
    }

    [Fact]
    public void KeepsAnUnderlinedHeading()
    {
        string notes =
            "Release notes for version 26.11.26 of the editor and the command line tools\n"
            + "==========================================================================\n"
            + "Fixed a crash on startup.";

        Assert.Same(notes, HardWrapUnwrapper.Unwrap(notes));
    }

    [Fact]
    public void JoinsChineseLinesWithoutASpace()
    {
        string description =
            "这是一个用于管理软件包的图形界面工具，它可以帮助用户在同一个窗口中搜索、安装、更新和卸载来自多个包管理器的软件包，并且\n"
            + "支持批量操作和自动更新。";

        Assert.Equal(
            "这是一个用于管理软件包的图形界面工具，它可以帮助用户在同一个窗口中搜索、安装、更新和卸载来自多个包管理器的软件包，并且支持批量操作和自动更新。",
            HardWrapUnwrapper.Unwrap(description)
        );
    }

    [Fact]
    public void JoinsAWordSplitAtItsHyphenWithoutASpace()
    {
        string description =
            "Edit, retouch and organise your photo library with layers, masks and non-\n"
            + "destructive adjustments, then share the results straight from the app.";

        Assert.Equal(
            "Edit, retouch and organise your photo library with layers, masks and non-destructive adjustments, then share the results straight from the app.",
            HardWrapUnwrapper.Unwrap(description)
        );
    }

    [Fact]
    public void KeepsTwoIndependentLines()
    {
        string description =
            "A cross-platform tool for managing your dotfiles across machines\n"
            + "Written in Rust";

        Assert.Same(description, HardWrapUnwrapper.Unwrap(description));
    }

    [Fact]
    public void UnwrapsATwoLineParagraphThatContinuesItsSentence()
    {
        string description =
            "Sparrow is a modern desktop Bitcoin wallet application supporting most hardware wallets and built\n"
            + "on common standards such as PSBT, with an emphasis on transparency and usability.";

        Assert.Equal(
            "Sparrow is a modern desktop Bitcoin wallet application supporting most hardware wallets and built "
                + "on common standards such as PSBT, with an emphasis on transparency and usability.",
            HardWrapUnwrapper.Unwrap(description)
        );
    }

    [Fact]
    public void ToleratesNearMissesOnlyInAParagraphThatIsWrapped()
    {
        string notes =
            "- Fixed the installer so it no longer asks for elevation when the package\n"
            + "  is installed for the current user only\n"
            + "- Changed the default update check interval to every six hours\n"
            + "  Refreshes now honour the metered connection setting on laptops\n"
            + "  Logs are kept for thirty days";

        Assert.Equal(
            "- Fixed the installer so it no longer asks for elevation when the package is installed for the current user only\n"
                + "- Changed the default update check interval to every six hours\n"
                + "  Refreshes now honour the metered connection setting on laptops\n"
                + "  Logs are kept for thirty days",
            HardWrapUnwrapper.Unwrap(notes)
        );
    }

    [Fact]
    public void ToleratesANearMissThatContinuesItsSentenceInAWrappedList()
    {
        string notes =
            " + Library: Added support for the EA app, itch.io, Ubisoft Connect and\n"
            + "     version 2 of the Epic Games Launcher.\n"
            + " + Added a Local Install Manager to install, reinstall and remove local copies\n"
            + "     of Special K.";

        Assert.Equal(
            " + Library: Added support for the EA app, itch.io, Ubisoft Connect and version 2 of the Epic Games Launcher.\n"
                + " + Added a Local Install Manager to install, reinstall and remove local copies of Special K.",
            HardWrapUnwrapper.Unwrap(notes)
        );
    }

    [Fact]
    public void JoinsChineseLinesWithoutASpaceBeforeASupplementaryCharacter()
    {
        string supplementary = char.ConvertFromUtf32(0x20000);
        string description =
            "这是一个用于管理软件包的图形界面工具，它可以帮助用户在同一个窗口中搜索、安装、更新和卸载来自多个包管理器的软件包，并且\n"
            + supplementary + "支持批量操作和自动更新。";

        Assert.Equal(
            "这是一个用于管理软件包的图形界面工具，它可以帮助用户在同一个窗口中搜索、安装、更新和卸载来自多个包管理器的软件包，并且"
                + supplementary + "支持批量操作和自动更新。",
            HardWrapUnwrapper.Unwrap(description)
        );
    }

    [Fact]
    public void UnwrapsTextAfterAnUnclosedCodeFence()
    {
        string text =
            "```\n"
            + "\n"
            + "This description was wrapped by its author at a fixed column so that\n"
            + "the next word never fitted on the line.";

        Assert.Equal(
            "```\n"
                + "\n"
                + "This description was wrapped by its author at a fixed column so that the next word never fitted on the line.",
            HardWrapUnwrapper.Unwrap(text)
        );
    }

    [Fact]
    public void KeepsAColonTerminatedHeadingBeforeAList()
    {
        string text =
            "This package description was wrapped by an editor at a fixed column so that\n"
            + "it can be displayed in a terminal window without breaking the layout\n"
            + "Features:\n"
            + "- Batch operations";

        Assert.Equal(
            "This package description was wrapped by an editor at a fixed column so that "
                + "it can be displayed in a terminal window without breaking the layout\n"
                + "Features:\n"
                + "- Batch operations",
            HardWrapUnwrapper.Unwrap(text)
        );
    }

    [Fact]
    public void JoinsTheEndOfASentenceThatIntroducesAList()
    {
        string text =
            "This package description was wrapped by an editor at a fixed column and lists\n"
            + "the following:\n"
            + "- Batch operations";

        Assert.Equal(
            "This package description was wrapped by an editor at a fixed column and lists the following:\n"
                + "- Batch operations",
            HardWrapUnwrapper.Unwrap(text)
        );
    }

    [Theory]
    [InlineData(
        "Setting | Default value and description\n"
            + "--- | ---\n"
            + "background-update-interval | six hours between checks\n"
            + "allow-metered-connections | disabled by default"
    )]
    [InlineData(
        "| Setting | Default value and description |\n"
            + "| :--- | ---: |\n"
            + "| background-update-interval | six hours between checks |\n"
            + "| allow-metered-connections | disabled by default |"
    )]
    public void KeepsTheRowsOfATable(string table)
    {
        Assert.Equal(table, HardWrapUnwrapper.Unwrap(table));
    }

    [Theory]
    [InlineData("\"Restart the application to finish.\"")]
    [InlineData("(restart the application to finish.)")]
    [InlineData("“Restart the application to finish.”")]
    public void KeepsABreakAfterASentenceEndingInAClosingQuoteOrBracket(string ending)
    {
        string text =
            "The setup guide ends with the message " + ending + "\n"
            + "Troubleshooting instructions are available in the documentation for this release.\n"
            + "Updates require a restart.";

        Assert.Equal(text, HardWrapUnwrapper.Unwrap(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("A single line")]
    public void ReturnsTextWithoutLineBreaksUnchanged(string? text)
    {
        Assert.Same(text, HardWrapUnwrapper.Unwrap(text));
    }
}
