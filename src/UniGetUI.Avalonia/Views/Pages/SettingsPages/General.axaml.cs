using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages;
using UniGetUI.Avalonia.Views.Controls;
using UniGetUI.Core.Data;
using UniGetUI.Core.Language;
using UniGetUI.Core.Tools;
using CoreSettings = global::UniGetUI.Core.SettingsEngine.Settings;

namespace UniGetUI.Avalonia.Views.Pages.SettingsPages;

public sealed partial class General : UserControl, ISettingsPage
{
    public bool CanGoBack => true;
    public string ShortTitle => CoreTools.Translate("General preferences");

    public event EventHandler? RestartRequired;
    public event EventHandler<Type>? NavigationRequested;

    public General()
    {
        DataContext = new GeneralViewModel();
        InitializeComponent();

        var vm = (GeneralViewModel)DataContext;
        vm.RestartRequired += (s, e) => RestartRequired?.Invoke(s, e);
        vm.NavigationRequested += (s, t) => NavigationRequested?.Invoke(s, t);

        // Populate language selector (complex dynamic content)
        var langDict = new Dictionary<string, string>(LanguageData.LanguageReference.AsEnumerable());
        foreach (string key in langDict.Keys.ToList())
        {
            if (key != "en" && LanguageData.TranslationPercentages.TryGetValue(key, out var pct))
                langDict[key] = langDict[key] + " (" + pct + ")";
        }
        // The "System language" entry is shown in the OS language (the language it actually
        // resolves to), not in the currently-selected app language. AutoTranslated keeps the
        // string discoverable by the translation tooling.
        string systemLanguageLabel = CoreTools.TranslateInSystemLanguage(CoreTools.AutoTranslated("System language"));
        foreach (var entry in langDict)
            LanguageSelector.AddItem(
                entry.Key == "default" ? systemLanguageLabel : entry.Value,
                entry.Key, false);
        LanguageSelector.SettingName = CoreSettings.K.PreferredLanguage;
        LanguageSelector.Text = CoreTools.Translate("UniGetUI display language:");
        LanguageSelector.ShowAddedItems();
        LanguageSelector.ValueChanged += (s, e) => RestartRequired?.Invoke(s, e);
        LanguageSelector.Description = BuildTranslatorDescription();

        GeneralUpdaterCard.InfoText = BuildInstalledVersionText();
        GeneralUpdaterCard.Click += (_, _) =>
            _ = AvaloniaAutoUpdater.CheckAndInstallUpdatesAsync(autoLaunch: false, manualCheck: true);
        bool backgroundInstallNeedsElevation = AvaloniaAutoUpdater.BackgroundInstallNeedsElevation();
        InstallUpdatesWhenIdleCard.IsVisible = OperatingSystem.IsWindows();
        if (backgroundInstallNeedsElevation)
            InstallUpdatesWhenIdleCard.WarningText = CoreTools.Translate("UniGetUI can only install its updates in the background when it is installed for the current user, or while it runs as administrator.");
        InstallUpdatesWhenIdleCard.IsEnabled = GeneralUpdaterCard.Checked && !backgroundInstallNeedsElevation;
        GeneralUpdaterCard.StateChanged += (_, _) =>
        {
            InstallUpdatesWhenIdleCard.IsEnabled = GeneralUpdaterCard.Checked && !backgroundInstallNeedsElevation;
            if (GeneralUpdaterCard.Checked)
            {
                _ = AvaloniaAutoUpdater.CheckAndInstallUpdatesAsync(autoLaunch: false, manualCheck: false);
            }
        };
        EnableUniGetUIBetaCard.StateChanged += (_, _) =>
        {
            AvaloniaAutoUpdater.CancelObsoletePendingUpdateForChannelChange();
            if (!CoreSettings.Get(CoreSettings.K.DisableAutoUpdateWingetUI))
            {
                _ = AvaloniaAutoUpdater.CheckAndInstallUpdatesAsync(autoLaunch: false, manualCheck: false);
            }
        };
    }

    private static string BuildInstalledVersionText()
    {
        string text = CoreTools.Translate("Installed version: {0}", CoreData.VersionName);
        // Only release builds are stamped with a date (see scripts/set-version.ps1)
        if (DateTime.TryParseExact(CoreData.BuildDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime buildDate))
            text += " · " + CoreTools.Translate("Build date: {0}", buildDate.ToShortDateString());
        return text;
    }

    private static StackPanel BuildTranslatorDescription()
    {
        var label = new TextBlock
        {
            Text = CoreTools.Translate("Is your language missing or incomplete?"),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.8,
        };

        var link = new HyperlinkText
        {
            Text = CoreTools.Translate("Become a translator"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        link.Bind(TextBlock.ForegroundProperty, link.GetResourceObservable("AccentTextFillColorPrimaryBrush"));
        link.Activated += (_, _) =>
            CoreTools.Launch("https://github.com/Devolutions/UniGetUI/blob/main/TRANSLATION.md");

        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(label);
        panel.Children.Add(link);
        return panel;
    }
}
