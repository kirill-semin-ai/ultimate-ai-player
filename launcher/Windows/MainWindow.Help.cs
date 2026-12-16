using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace UltimateAiPlayer.Windows;

public partial class MainWindow
{
    private const string QuickStart = "quick-start";
    private HelpContent? _help;

    private void InitializeHelp()
    {
        var language = HelpPreferences.ReadLanguage();
        HelpLanguages.SelectedIndex = language == "ru" ? 0 : 1;
        RenderHelp(language);
        HelpLanguages.SelectionChanged += HelpLanguageChanged;
        DefaultModeInput.SelectionChanged += (_, _) => UpdateViewingModeTooltips();
        QueueModeInput.SelectionChanged += (_, _) => UpdateViewingModeTooltips();
    }

    private void HelpLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        var language = HelpLanguages.SelectedIndex == 0 ? "ru" : "en";
        RenderHelp(language);
        HelpPreferences.SetLanguage(language);
    }

    private void RenderHelp(string language)
    {
        var selected = (HelpCategories.SelectedItem as ListBoxItem)?.Tag as HelpCategory;
        _help = HelpContent.Load(language);
        HelpHeading.Text = _help.Title;
        HelpTab.Header = "_" + _help.Title;
        AutomationProperties.SetName(HelpTab, _help.Title);
        HelpLanguageLabel.Content = _help.LanguageLabel;
        AutomationProperties.SetName(HelpLanguages, _help.LanguageLabel);
        AutomationProperties.SetName(HelpCategories, _help.Title);
        HelpWelcomeButtonLabel.Text = _help.Welcome.Reopen;
        AutomationProperties.SetName(HelpShowWelcome, _help.Welcome.Reopen);
        HelpCategories.Items.Clear();
        ListBoxItem? restored = null;
        foreach (var category in _help.Categories)
        {
            var item = new ListBoxItem
            {
                Tag = category,
                Content = new TextBlock { Text = category.Title, TextWrapping = TextWrapping.Wrap }
            };
            AutomationProperties.SetAutomationId(item, "HelpCategory-" + category.Id);
            AutomationProperties.SetName(item, category.Title);
            HelpCategories.Items.Add(item);
            if (category.Id == selected?.Id)
                restored = item;
        }
        if (restored is not null)
            HelpCategories.SelectedItem = restored;
        else
            HelpCategories.SelectedIndex = 0;
        SetHelpTip(QualityInput, _help.Tooltips.SourceQuality);
        SetHelpTip(DefaultQualityInput, _help.Tooltips.SourceQuality);
        SetHelpTip(QueueQualityInput, _help.Tooltips.SourceQuality);
        SetHelpTip(AiTargetInput, _help.Tooltips.AiTarget);
        SetHelpTip(DefaultAiTargetInput, _help.Tooltips.AiTarget);
        SetHelpTip(ExpectedCaption, _help.Tooltips.Interpolation);
        SetHelpTip(ExpectedText, _help.Tooltips.Interpolation);
        SetHelpTip(ActualCaption, _help.Tooltips.Hdr);
        SetHelpTip(ActualText, _help.Tooltips.Hdr);
        SetHelpTip(DiagnoseButton, _help.Tooltips.Diagnostics);
        UpdateViewingModeTooltips();
    }

    private void UpdateViewingModeTooltips()
    {
        if (_help is null)
            return;
        foreach (var input in new[] { ModeInput, DefaultModeInput, QueueModeInput })
            SetHelpTip(input, input.SelectedValue is Core.PlaybackMode.Auto
                ? _help.Tooltips.Automatic : _help.Tooltips.ViewingMode);
    }

    private void SetHelpTip(FrameworkElement element, string text)
    {
        element.ToolTip = new ToolTip
        {
            MaxWidth = 340,
            Padding = new Thickness(10, 7, 10, 7),
            Background = (Brush)FindResource("Field"),
            BorderBrush = (Brush)FindResource("Stroke"),
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }
        };
        AutomationProperties.SetHelpText(element, text);
    }

    private void HelpCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_help is null || HelpCategories.SelectedItem is not ListBoxItem { Tag: HelpCategory category })
            return;
        HelpCategoryTitle.Text = category.Title;
        HelpSummary.Text = category.Summary;
        HelpSections.Children.Clear();
        for (var index = 0; index < category.Sections.Length; index++)
        {
            var section = category.Sections[index];
            HelpSections.Children.Add(new TextBlock
            {
                Text = section.Title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 15,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 14, 0, 4)
            });
            foreach (var paragraph in section.Paragraphs)
                HelpSections.Children.Add(HelpParagraph(paragraph));
            if (section.Details.Length == 0)
                continue;
            var details = new StackPanel();
            foreach (var entry in section.Details)
                details.Children.Add(HelpParagraph(entry));
            var expander = new Expander
            {
                Header = _help.DetailsLabel,
                Content = details,
                Style = (Style)HelpTab.FindResource("TechnicalDetailsStyle"),
                Margin = new Thickness(0, 3, 0, 0)
            };
            AutomationProperties.SetAutomationId(expander, $"HelpDetails-{index}");
            AutomationProperties.SetName(expander, $"{section.Title} — {_help.DetailsLabel}");
            HelpSections.Children.Add(expander);
        }
        HelpArticle.ScrollToTop();
    }

    private static TextBlock HelpParagraph(string value) => new()
    {
        Text = value,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 7)
    };

    private void OpenHelp()
    {
        Navigation.SelectedItem = HelpTab;
        HelpCategories.Focus();
    }

    private void ShowWelcomeIfPending()
    {
        if (HelpPreferences.TryConsumeWelcome())
            ShowWelcome();
    }

    private void HelpShowWelcomeClicked(object sender, RoutedEventArgs e) => ShowWelcome();

    private void ShowWelcome()
    {
        var dialog = new WelcomeWindow(_help!.Welcome) { Owner = this, MaxHeight = Math.Clamp(ActualHeight, 280, 600) };
        dialog.ShowDialog();
        switch (dialog.Action)
        {
            case WelcomeAction.Start:
                Navigation.SelectedItem = HomeTab;
                SourceInput.Focus();
                break;
            case WelcomeAction.Help:
                HelpCategories.SelectedItem = HelpCategories.Items.OfType<ListBoxItem>()
                    .First(item => item.Tag is HelpCategory { Id: QuickStart });
                OpenHelp();
                break;
        }
    }
}
