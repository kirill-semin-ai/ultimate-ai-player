using System.Windows;
using System.Windows.Controls;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Windows;

public partial class MainWindow
{
    private sealed record VideoRow(string Label, AdaptiveVideoOption? Option, int Tier = 0);
    private sealed record AudioRow(string Label, AdaptiveAudioOption? Option);
    private AdaptiveMediaCatalog? _adaptiveCatalog;
    private TaskCompletionSource<AdaptiveSelection>? _adaptiveChoice;

    private async Task<AdaptiveSelection> ChooseAdaptiveAsync(AdaptiveMediaCatalog catalog, VideoQuality preference,
        long inputVersion, CancellationToken token)
    {
        if (_sourceInputVersion != inputVersion)
            CancelPlayback();
        token.ThrowIfCancellationRequested();

        var selection = new TaskCompletionSource<AdaptiveSelection>(TaskCreationOptions.RunContinuationsAsynchronously);
        _adaptiveCatalog = catalog;
        _adaptiveChoice = selection;
        try
        {
            Navigation.SelectedItem = HomeTab;
            var rows = new List<VideoRow> { new("Автоматически", null) };
            var ordered = catalog.Video.Select(option => (Option: option, Tier: VideoQualityPolicy.ResolutionTier(option.Width, option.Height)))
                .OrderByDescending(entry => entry.Tier).ThenByDescending(entry => entry.Option.Bandwidth);
            foreach (var (option, tier) in ordered)
                rows.Add(new(VideoLabel(option, rows.Count), option, tier));
            AdaptiveQualityInput.ItemsSource = rows;
            AdaptiveQualityInput.SelectedItem = preference == VideoQuality.Auto ? rows[0] :
                rows.FirstOrDefault(row => row.Tier > 0 && row.Tier <= (int)preference) ?? rows[0];
            var format = catalog.Kind == AdaptiveManifestKind.Hls ? "HLS" : "DASH";
            AdaptiveChoiceTitle.Text = $"Параметры потока {format}";
            AdaptiveChoicePanel.Visibility = Visibility.Visible;
            WorkProgress.Visibility = Visibility.Collapsed;
            PlaybackStatus.Text = "Выберите качество и аудиодорожку.";
            AdaptiveQualityInput.Focus();
            return await selection.Task.WaitAsync(token);
        }
        finally
        {
            _adaptiveChoice = null;
            _adaptiveCatalog = null;
            AdaptiveChoicePanel.Visibility = Visibility.Collapsed;
            AdaptiveQualityInput.ItemsSource = null;
            AdaptiveAudioInput.ItemsSource = null;
            if (!token.IsCancellationRequested)
                WorkProgress.Visibility = Visibility.Visible;
        }
    }

    private static string VideoLabel(AdaptiveVideoOption option, int number)
    {
        var resolution = option is { Width: > 0, Height: > 0 } ? $"{option.Width}×{option.Height}" :
            option.Height is > 0 ? $"{option.Height}p" : $"Представление {number}";
        var bitrate = option.Bandwidth is > 0 ? $" · {option.Bandwidth.Value / 1000d:0.#} кбит/с" : "";
        var codecs = string.IsNullOrWhiteSpace(option.Codecs) ? "" : $" · {option.Codecs}";
        var range = option.VideoRange is "SDR" or "PQ" or "HLG" ? $" · {option.VideoRange}" : "";
        return resolution + bitrate + codecs + range;
    }

    private void AdaptiveQualityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_adaptiveCatalog is not { } catalog || AdaptiveQualityInput.SelectedItem is not VideoRow video)
            return;
        var prior = (AdaptiveAudioInput.SelectedItem as AudioRow)?.Option?.Id;
        var tracks = video.Option is { } option ? option.Audio : catalog.Video.SelectMany(item => item.Audio);
        var rows = new List<AudioRow> { new("Автоматически", null) };
        foreach (var track in tracks.DistinctBy(track => track.Id))
        {
            var language = string.IsNullOrWhiteSpace(track.Language) ? "" : $" · {track.Language}";
            var defaultLabel = track.IsDefault ? " · по умолчанию" : "";
            rows.Add(new($"{rows.Count}. {track.Name}{language}{defaultLabel}", track));
        }
        AdaptiveAudioInput.ItemsSource = rows;
        AdaptiveAudioInput.SelectedItem = rows.FirstOrDefault(row => row.Option?.Id == prior) ?? rows[0];
        AdaptiveAudioInput.IsEnabled = rows.Count > 1;
    }

    private void PlayAdaptiveClicked(object sender, RoutedEventArgs e)
    {
        if (AdaptiveQualityInput.SelectedItem is VideoRow video && AdaptiveAudioInput.SelectedItem is AudioRow audio)
            _adaptiveChoice?.TrySetResult(new(video.Option?.Id, audio.Option?.Id));
    }
}
