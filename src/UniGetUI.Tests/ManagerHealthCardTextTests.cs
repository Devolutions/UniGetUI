using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using UniGetUI.Avalonia.ViewModels.Pages;
using UniGetUI.Avalonia.Views.Pages;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.Tests;

public sealed class ManagerHealthCardTextTests
{
    private const string ShowMore = "Show more";
    private const string ShowLess = "Show less";

    private readonly HeadlessUnitTestSession _session =
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(ManagerHealthCardTextTests).Assembly);

    [Fact]
    public Task ExpandingAndCollapsingALaterReasonFromTheKeyboardKeepsItsLinkFocused() => _session.Dispatch(() =>
    {
        var (window, text) = Show();

        text.Focus(NavigationMethod.Tab);
        Press(window, Key.Tab);
        Assert.Equal(ShowMore, text.SelectedText);
        Assert.DoesNotContain("updates line 5", text.FullPlainText);

        Press(window, Key.Enter);
        Assert.Contains("updates line 5", text.FullPlainText);
        Assert.Equal(ShowLess, text.SelectedText);

        Press(window, Key.Enter);
        Assert.DoesNotContain("updates line 5", text.FullPlainText);
        Assert.Equal(ShowMore, text.SelectedText);

        Press(window, Key.Tab, RawInputModifiers.Shift);
        Assert.Equal(ShowMore, text.SelectedText);
        Assert.Contains("installed line 5", ExpandWithEnter(window, text));
        window.Close();
    }, CancellationToken.None);

    private static string ExpandWithEnter(Window window, ManagerHealthCardText text)
    {
        Press(window, Key.Enter);
        Assert.Equal(ShowLess, text.SelectedText);
        return text.FullPlainText;
    }

    private static void Press(Window window, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, PhysicalKey.None, null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static (Window Window, ManagerHealthCardText Text) Show()
    {
        if (!Application.Current!.Styles.OfType<FluentTheme>().Any())
            Application.Current.Styles.Add(new FluentTheme());

        var record = new ManagerHealthRecord();
        record.Installed.LastSuccessUtc = DateTime.UtcNow;
        record.Installed.LastFailureUtc = DateTime.UtcNow;
        record.Installed.LastFailureReason = LongReason("installed");
        record.Updates.LastSuccessUtc = DateTime.UtcNow;
        record.Updates.LastFailureUtc = DateTime.UtcNow;
        record.Updates.LastFailureReason = LongReason("updates");
        var report = new ManagerHealthReport
        {
            Manager = new NullPackageManager(),
            State = ManagerHealthState.Failing,
            Record = record,
        };

        var text = new ManagerHealthCardText
        {
            DataContext = new ManagerHealthRowViewModel(report, null!),
            VerticalAlignment = VerticalAlignment.Top,
        };
        var window = new Window { Width = 1000, Height = 600, Content = text };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return (window, text);
    }

    private static string LongReason(string name) =>
        string.Join(Environment.NewLine, Enumerable.Range(1, 5).Select(line => $"{name} line {line}"));
}
