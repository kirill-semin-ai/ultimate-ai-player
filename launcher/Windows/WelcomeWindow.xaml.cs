using System.Windows;

namespace UltimateAiPlayer.Windows;

internal enum WelcomeAction { Skip, Start, Help }

public partial class WelcomeWindow : Window
{
    internal WelcomeWindow(HelpWelcome content)
    {
        InitializeComponent();
        Title = WelcomeHeading.Text = content.Title;
        WelcomeDescription.Text = content.Description;
        WelcomeSteps.ItemsSource = content.Steps;
        WelcomeStart.Content = content.Start;
        WelcomeOpenHelp.Content = content.OpenHelp;
        WelcomeSkip.Content = content.Skip;
    }

    internal WelcomeAction Action { get; private set; }

    private void StartClicked(object sender, RoutedEventArgs e)
    {
        Action = WelcomeAction.Start;
        DialogResult = true;
    }

    private void HelpClicked(object sender, RoutedEventArgs e)
    {
        Action = WelcomeAction.Help;
        DialogResult = true;
    }
}
