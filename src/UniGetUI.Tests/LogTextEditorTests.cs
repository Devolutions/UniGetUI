using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using UniGetUI.Avalonia.ViewModels.Pages.LogPages;
using UniGetUI.Avalonia.Views.Controls;

namespace UniGetUI.Tests;

public sealed class LogTextEditorTests
{
    private readonly HeadlessUnitTestSession _session =
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(LogTextEditorTests).Assembly);

    // The failure dialog scrolls its output to the bottom on open: that must leave the lines before
    // the last one in view, since that is where a manager prints the reason it failed.
    [Fact]
    public Task ScrollingToTheBottomKeepsTheEndOfTheOutputInView() => _session.Dispatch(() =>
    {
        var window = new Window { Width = 600, Height = 200 };
        if (!window.Styles.OfType<StyleInclude>().Any())
        {
            window.Styles.Add(
                new StyleInclude(new Uri("avares://UniGetUI.Tests"))
                {
                    Source = new Uri("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml"),
                }
            );
        }

        const int LineCount = 100;
        var editor = new LogTextEditor { Height = 200, Width = 600 };
        window.Content = editor;
        window.Show();
        editor.SetLines(Enumerable.Range(1, LineCount).Select(i => new LogLineItem($"line {i}", Brushes.Gray)));
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        editor.ScrollToBottom();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        int firstVisibleLine = editor.TextArea.TextView
            .GetDocumentLineByVisualTop(editor.TextArea.TextView.ScrollOffset.Y)
            .LineNumber;
        Assert.True(editor.IsScrolledToBottom);
        Assert.True(
            firstVisibleLine >= 2 && firstVisibleLine <= LineCount - 5,
            $"First visible line={firstVisibleLine}, bounds={editor.Bounds}, "
                + $"extent={editor.ExtentHeight}, offset={editor.VerticalOffset}"
        );
        window.Close();
    }, CancellationToken.None);

    [Fact]
    public Task ScrollingToTheBottomReachesTheEndWhenLinesWrap() => _session.Dispatch(() =>
    {
        var window = new Window { Width = 600, Height = 200 };
        if (!window.Styles.OfType<StyleInclude>().Any())
        {
            window.Styles.Add(
                new StyleInclude(new Uri("avares://UniGetUI.Tests"))
                {
                    Source = new Uri("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml"),
                }
            );
        }

        const int LineCount = 40;
        var editor = new LogTextEditor { Height = 200, Width = 600 };
        window.Content = editor;
        window.Show();
        editor.SetLines(Enumerable.Range(1, LineCount).Select(i => new LogLineItem(
            i % 2 == 0 ? string.Concat(Enumerable.Repeat($"line {i} wraps across the view ", 8)) : $"line {i}",
            Brushes.Gray)));
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        editor.ScrollToBottom();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var view = editor.TextArea.TextView;
        double lastLineBottom = view.GetVisualTopByDocumentLine(LineCount)
            + view.GetOrConstructVisualLine(editor.Document.GetLineByNumber(LineCount)).Height;
        double viewBottom = view.VerticalOffset + editor.ViewportHeight;
        Assert.True(
            Math.Abs(lastLineBottom - viewBottom) <= 1.0,
            $"Last line bottom={lastLineBottom}, view bottom={viewBottom}, "
                + $"extent={editor.ExtentHeight}, viewport={editor.ViewportHeight}, offset={view.VerticalOffset}"
        );
        window.Close();
    }, CancellationToken.None);
}
