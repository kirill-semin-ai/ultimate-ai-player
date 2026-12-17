using System.Windows;
using System.Windows.Controls;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Windows;

public partial class MainWindow
{
    private sealed record SourceRow(string Label, MediaSourceChoice Choice);
    private TaskCompletionSource<MediaSourceChoice>? _sourceChoice;
    private long _sourceInputVersion;
    private Uri? _playbackBrowserUri;

    private async Task<MediaSourceChoice> ChoosePlaybackSourceAsync(IReadOnlyList<MediaSourceChoice> choices,
        long inputVersion, bool hasSavedPosition, CancellationToken token)
    {
        if (_sourceInputVersion != inputVersion)
            CancelPlayback();
        token.ThrowIfCancellationRequested();

        var selection = new TaskCompletionSource<MediaSourceChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sourceChoice = selection;
        Navigation.SelectedItem = HomeTab;
        SourceChoiceInput.ItemsSource = choices.Select((choice, index) => new SourceRow(SourceLabel(choice, index), choice)).ToArray();
        SourceChoiceResumeHint.Visibility = hasSavedPosition ? Visibility.Visible : Visibility.Collapsed;
        SourceChoicePanel.Visibility = Visibility.Visible;
        WorkProgress.Visibility = Visibility.Collapsed;
        PlaybackStatus.Text = "Выберите источник для воспроизведения.";
        SourceChoiceInput.Focus();
        try
        {
            return await selection.Task.WaitAsync(token);
        }
        finally
        {
            _sourceChoice = null;
            SourceChoicePanel.Visibility = Visibility.Collapsed;
            SourceChoiceInput.ItemsSource = null;
            if (!token.IsCancellationRequested)
                WorkProgress.Visibility = Visibility.Visible;
        }
    }

    private static string SourceLabel(MediaSourceChoice choice, int index)
    {
        var host = new Uri(choice.Document).IdnHost;
        var resolutions = choice.Candidates.Select(candidate => candidate.Height).OfType<int>()
            .Distinct().OrderDescending().Select(height => $"{height}p").ToArray();
        var quality = resolutions.Length > 0 ? $" · {string.Join(", ", resolutions)}" : "";
        return $"Источник {index + 1} · {host}{quality}";
    }

    private void PlaybackSourceChanged(object sender, SelectionChangedEventArgs e) =>
        PlaySourceButton.IsEnabled = _sourceChoice is not null && SourceChoiceInput.SelectedItem is SourceRow;

    private void PlaySourceClicked(object sender, RoutedEventArgs e)
    {
        if (SourceChoiceInput.SelectedItem is SourceRow row)
            _sourceChoice?.TrySetResult(row.Choice);
    }
}
