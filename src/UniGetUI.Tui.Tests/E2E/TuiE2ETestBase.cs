using System.Reflection;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Threading;
using Consolonia.Core.Drawing.PixelBufferImplementation;
using Consolonia.NUnit;
using NUnit.Framework;
using UniGetUI.PackageEngine.Operations.History;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.Tui.FakeData;
using UniGetUI.Tui.Infrastructure;
using UniGetUI.Tui.Views;
using UniGetUI.Tui.Views.Dialogs;

namespace UniGetUI.Tui.Tests;

using Avalonia = global::Avalonia;

/// <summary>
/// Base for end-to-end tests: a real TUI instance per test rendered into an in-memory console and driven
/// only through keyboard input. Assertions read the rendered screen and, where an effect lives outside
/// the screen, the fake system state file.
/// </summary>
[NonParallelizable]
internal abstract class TuiE2ETestBase
{
    protected static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    private TuiTestHost? _host;

    protected UnitTestConsole UITest { get; private set; } = null!;

    [SetUp]
    public async Task SetUpApp()
    {
        UITest = new UnitTestConsole(new PixelBufferSize(160, 50));
        _host = new TuiTestHost(UITest, CreateAppBuilder);
        await _host.StartAsync();
    }

    [TearDown]
    public async Task TearDownApp()
    {
        if (_host is not null) await _host.StopAsync();
        _host = null;
    }

    protected virtual AppBuilder CreateAppBuilder() => TuiTestHost.CreateAppBuilder(UITest);

    internal static MainWindow Window
        => (MainWindow)((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!).MainWindow!;

    internal static FakeDataEnvironment Env => FakeDataEnvironment.Current!;

    protected static Task<T> OnUi<T>(Func<T> func) => Dispatcher.UIThread.InvokeAsync(func).GetTask();

    protected static Task OnUi(Action action) => Dispatcher.UIThread.InvokeAsync(action).GetTask();

    protected Task<string> ScreenAsync() => OnUi(() => UITest.PixelBuffer.PrintBuffer());

    /// <summary>Brings the app back to a known state: fresh fake system, no dialogs/operations, given page.</summary>
    protected async Task ResetAsync(string pageId)
    {
        ReleaseSlowOperations();
        await OnUi(() =>
        {
            TuiModal.CloseAll();
            TuiOperationRegistry.Reset();
        });
        await WaitUntilAsync(AbstractOperationQueueEmpty, "operation queue to drain");
        Env.ResetState();
        OperationHistoryStore.Clear();
        foreach (var (key, _) in UniGetUI.PackageEngine.Classes.Packages.Classes.IgnoredUpdatesDatabase.GetDatabase())
            UniGetUI.PackageEngine.Classes.Packages.Classes.IgnoredUpdatesDatabase.Remove(key);
        UpgradablePackagesLoader.Instance.IgnoredPackages.Clear();
        await OnUi(() =>
        {
            TuiBundleService.Clear();
            DiscoverablePackagesLoader.Instance.ClearPackages(emitFinishSignal: false);
        });
        await InstalledPackagesLoader.Instance.ReloadPackages();
        await UpgradablePackagesLoader.Instance.ReloadPackages();
        await OnUi(() =>
        {
            Window.ResetPages();
            Window.NavigateTo(pageId);
        });
        await UITest.WaitRendered();
    }

    private static bool AbstractOperationQueueEmpty() => UniGetUI.PackageOperations.AbstractOperation.OperationQueue.Count == 0;

    protected async Task WaitUntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? DefaultTimeout);
        while (DateTime.UtcNow < deadline)
        {
            if (await OnUi(condition)) return;
            await Task.Delay(100);
        }

        NUnit.Framework.Assert.Fail($"Timed out waiting for {what}.\n{await ScreenAsync()}");
    }

    /// <summary>Waits until every text is visible on screen.</summary>
    protected async Task WaitForTextAsync(params string[] texts)
    {
        var deadline = DateTime.UtcNow + DefaultTimeout;
        string screen = "";
        while (DateTime.UtcNow < deadline)
        {
            await UITest.WaitRendered();
            screen = await ScreenAsync();
            if (texts.All(t => screen.Contains(t, StringComparison.Ordinal))) return;
            await Task.Delay(150);
        }

        NUnit.Framework.Assert.Fail($"Timed out waiting for [{string.Join(", ", texts.Where(t => !screen.Contains(t, StringComparison.Ordinal)))}] on screen:\n{screen}");
    }

    protected async Task WaitForNoTextAsync(params string[] texts)
    {
        var deadline = DateTime.UtcNow + DefaultTimeout;
        string screen = "";
        while (DateTime.UtcNow < deadline)
        {
            await UITest.WaitRendered();
            screen = await ScreenAsync();
            if (!texts.Any(t => screen.Contains(t, StringComparison.Ordinal))) return;
            await Task.Delay(150);
        }

        NUnit.Framework.Assert.Fail($"Timed out waiting for [{string.Join(", ", texts)}] to disappear from screen:\n{screen}");
    }

    protected Task Key(Key key, RawModifiers modifiers = RawModifiers.None)
        => UITest.KeyInput(key, (Avalonia.Input.RawInputModifiers)modifiers);

    // Consolonia renders at 30 fps. UnitTestConsole.WaitRendered waits for two composition
    // commits, so every key press and typed character in a test cost about 130 ms.
    // Avalonia 12 reference assemblies hide the render timer, so it is reached by reflection.
    // The timer reads its interval on every tick, so it can be changed once the app runs.
    private static readonly Type RenderTimerType =
        typeof(AvaloniaObject).Assembly.GetType("Avalonia.Rendering.IRenderTimer")
        ?? throw new InvalidOperationException("Could not find Avalonia's render timer.");

    [SetUp]
    public void UseFastRenderLoop()
    {
        object locator = typeof(AvaloniaLocator).GetProperty("Current", BindingFlags.Static | BindingFlags.Public)?.GetValue(null)
                         ?? throw new InvalidOperationException("Could not find Avalonia's service locator.");
        object? timer = locator.GetType().GetMethod("GetService", [typeof(Type)])?.Invoke(locator, [RenderTimerType]);
        if (timer is null) return;
        FieldInfo interval = timer.GetType().GetField("_timeBetweenTicks", BindingFlags.Instance | BindingFlags.NonPublic)
                             ?? throw new InvalidOperationException($"Could not find the tick interval of {timer.GetType()}.");
        interval.SetValue(timer, TimeSpan.FromMilliseconds(2));
    }

    // UnitTestConsole.StringInput sleeps 2 x 50 ms per character, which made typing a path cost
    // seconds. Each character is sent the way KeyInput sends a key: press, release, render.
    private static readonly FieldInfo KeyEventField =
        typeof(UnitTestConsole).GetField(nameof(UnitTestConsole.KeyEvent), BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Could not find UnitTestConsole.KeyEvent.");

    protected async Task Type(string text)
    {
        var keyEvent = (Action<Key, char, Avalonia.Input.RawInputModifiers, bool, ulong, bool>?)KeyEventField.GetValue(UITest);
        foreach (char c in text)
        {
            ulong timestamp = (ulong)Environment.TickCount64;
            keyEvent?.Invoke(Avalonia.Input.Key.None, c, Avalonia.Input.RawInputModifiers.None, true, timestamp, true);
            await Task.Yield();
            keyEvent?.Invoke(Avalonia.Input.Key.None, c, Avalonia.Input.RawInputModifiers.None, false, timestamp + 1, true);
            await Task.Yield();
            await UITest.WaitRendered();
        }
    }

    /// <summary>Puts keyboard focus back on the page's main control (what Esc does from a field).</summary>
    protected async Task EnterPage()
    {
        await OnUi(Window.FocusContent);
        await UITest.WaitRendered();
    }

    protected static FakeState State => FakeStateStore.Read(Env.StatePath);

    protected static string? InstalledVersion(string manager, string id)
        => State.Installed.FirstOrDefault(p => p.Manager == manager && p.Id == id)?.Version;

    protected static long OperationsStarted => TuiOperationRegistry.StartedCount;

    protected async Task WaitForOperationsToFinishAsync(long startedBefore, int expected = 1)
    {
        await WaitUntilAsync(() => TuiOperationRegistry.StartedCount >= startedBefore + expected,
            $"{expected} operation(s) to start", TimeSpan.FromSeconds(20));
        await WaitForNoActiveOperationsAsync();
    }

    protected async Task WaitForNoActiveOperationsAsync()
    {
        await WaitUntilAsync(() => TuiOperationRegistry.ActiveCount == 0, "operations to finish", TimeSpan.FromSeconds(40));
        await UITest.WaitRendered();
    }

    protected static void HoldSlowOperations()
        => File.WriteAllText(FakePackageManagerProcess.SlowHoldPath(Env.StatePath), "");

    protected static void ReleaseSlowOperations()
    {
        string hold = FakePackageManagerProcess.SlowHoldPath(Env.StatePath);
        if (File.Exists(hold)) File.Delete(hold);
    }

    /// <summary>A text description of the focused control (its content / text), for keyboard navigation.</summary>
    protected static Task<string> FocusedTextAsync() => OnUi(() =>
    {
        var focused = Avalonia.Controls.TopLevel.GetTopLevel(Window)?.FocusManager?.GetFocusedElement();
        return focused switch
        {
            Avalonia.Controls.ContentControl c => c.Content?.ToString() ?? "",
            Avalonia.Controls.TextBox t => "textbox:" + (t.Text ?? ""),
            null => "",
            _ => focused.GetType().Name,
        };
    });

    /// <summary>Presses <paramref name="key"/> until the focused control's text contains <paramref name="label"/>.</summary>
    protected async Task FocusFieldAsync(string label, Key key = Avalonia.Input.Key.Down, int max = 80)
    {
        for (int i = 0; i < max; i++)
        {
            if ((await FocusedTextAsync()).Contains(label, StringComparison.Ordinal)) return;
            await Key(key);
        }

        // Not found in that direction: sweep back the other way (Up/Down only; Tab already cycles).
        Key opposite = key switch { Avalonia.Input.Key.Up => Avalonia.Input.Key.Down, Avalonia.Input.Key.Down => Avalonia.Input.Key.Up, _ => key };
        for (int i = 0; i < max && opposite != key; i++)
        {
            if ((await FocusedTextAsync()).Contains(label, StringComparison.Ordinal)) return;
            await Key(opposite);
        }

        NUnit.Framework.Assert.Fail($"Could not move focus to \"{label}\" (focused: {await FocusedTextAsync()}).\n{await ScreenAsync()}");
    }

    /// <summary>Tabs to the dialog button labelled <paramref name="label"/> and presses Enter.</summary>
    protected async Task PressButtonAsync(string label)
    {
        await FocusFieldAsync(label, Avalonia.Input.Key.Tab, 60);
        await Key(Avalonia.Input.Key.Enter);
    }

    /// <summary>In the open menu, moves to the item starting with <paramref name="label"/> and runs it.</summary>
    protected async Task RunMenuItemAsync(string label)
    {
        await WaitUntilAsync(() => Window.SelectedMenuActionLabel is not null, "an open menu");
        for (int i = 0; i < 40; i++)
        {
            if ((await OnUi(() => Window.SelectedMenuActionLabel))?.StartsWith(label, StringComparison.Ordinal) == true)
            {
                await Key(Avalonia.Input.Key.Enter);
                return;
            }

            await Key(Avalonia.Input.Key.Down);
        }

        NUnit.Framework.Assert.Fail($"No menu item starting with \"{label}\".\n{await ScreenAsync()}");
    }

    /// <summary>In an open choice list, moves to the entry starting with <paramref name="label"/> and picks it.</summary>
    protected async Task ChooseAsync(string label)
    {
        await WaitUntilAsync(() => TuiModal.Top is ChoiceDialog, "a choice list");
        await WaitForDialogAsync(await OnUi(() => TuiModal.Top!.Title));
        for (int i = 0; i < 80; i++)
        {
            string selected = await OnUi(() => (TuiModal.Top as ChoiceDialog)?.SelectedLabel ?? "");
            if (selected.StartsWith(label, StringComparison.Ordinal))
            {
                await Key(Avalonia.Input.Key.Enter);
                return;
            }

            await Key(Avalonia.Input.Key.Down);
        }

        NUnit.Framework.Assert.Fail($"No choice starting with \"{label}\".\n{await ScreenAsync()}");
    }

    /// <summary>Replaces the text of the focused text box (Ctrl+A then typing, like a user).</summary>
    protected async Task ReplaceTextAsync(string text)
    {
        await Key(Avalonia.Input.Key.A, RawModifiers.Control);
        await Key(Avalonia.Input.Key.Back);
        await Type(text);
    }

    protected async Task WaitForDialogAsync(string title)
    {
        await WaitUntilAsync(() => TuiModal.Top?.Title.Contains(title, StringComparison.Ordinal) == true, $"dialog \"{title}\"");
        await WaitUntilAsync(() => Avalonia.Controls.TopLevel.GetTopLevel(Window)?.FocusManager?.GetFocusedElement() is Avalonia.Visual v
                                   && Avalonia.VisualTree.VisualExtensions.IsVisualAncestorOf(TuiModal.Top!, v), $"focus inside \"{title}\"");
        await UITest.WaitRendered();
    }

    protected Task WaitForNoDialogAsync() => WaitUntilAsync(() => !TuiModal.IsOpen, "dialogs to close");

    /// <summary>Filters the current package page to <paramref name="query"/> and moves focus into the list.</summary>
    protected async Task FilterPackagesAsync(string query)
    {
        await Key(Avalonia.Input.Key.F, RawModifiers.Control);
        await ReplaceTextAsync(query);
        await Key(Avalonia.Input.Key.Enter);
        await UITest.WaitRendered();
    }

    [Flags]
    protected enum RawModifiers
    {
        None = 0,
        Alt = 1,
        Control = 2,
        Shift = 4,
    }
}
