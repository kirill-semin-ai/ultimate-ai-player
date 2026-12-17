using System.Windows;
using System.Windows.Controls;
using UltimateAiPlayer.App;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Windows;

public partial class MainWindow
{
    private PlaybackController? _trackController;
    private IReadOnlyList<PlaybackTrack> _tracks = [];
    private bool _settingTrackSelection;
    private long _audioTrackSelection;
    private long _subtitleTrackSelection;

    private void ShowTracks(IReadOnlyList<PlaybackTrack> tracks)
    {
        if (_tracks.SequenceEqual(tracks))
            return;
        _tracks = tracks;
        _settingTrackSelection = true;
        try
        {
            var audio = tracks.Where(track => track.Kind == PlaybackTrackKind.Audio).Select(TrackChoice.For).ToArray();
            var subtitles = tracks.Where(track => track.Kind == PlaybackTrackKind.Subtitle).Select(TrackChoice.For).ToArray();
            AudioTrackInput.ItemsSource = audio;
            AudioTrackInput.SelectedItem = audio.FirstOrDefault(item => item.Selected);
            AudioTrackInput.IsEnabled = audio.Length != 0;
            TrackChoice none = new(null, "Без субтитров", null, !subtitles.Any(item => item.Selected));
            SubtitleTrackInput.ItemsSource = new[] { none }.Concat(subtitles).ToArray();
            SubtitleTrackInput.SelectedItem = subtitles.FirstOrDefault(item => item.Selected) ?? none;
            SubtitleTrackInput.IsEnabled = subtitles.Length != 0;
            TrackControls.Visibility = tracks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        finally { _settingTrackSelection = false; }
    }

    private async void AudioTrackChanged(object sender, SelectionChangedEventArgs e) =>
        await ChooseTrackAsync(PlaybackTrackKind.Audio, AudioTrackInput.SelectedItem as TrackChoice);

    private async void SubtitleTrackChanged(object sender, SelectionChangedEventArgs e) =>
        await ChooseTrackAsync(PlaybackTrackKind.Subtitle, SubtitleTrackInput.SelectedItem as TrackChoice);

    private async Task ChooseTrackAsync(PlaybackTrackKind kind, TrackChoice? choice)
    {
        if (_settingTrackSelection || choice is null || _trackController is not { } controller ||
            _playbackCancellation is not { IsCancellationRequested: false } cancellation)
            return;
        var audio = kind == PlaybackTrackKind.Audio;
        var selection = audio ? ++_audioTrackSelection : ++_subtitleTrackSelection;
        bool IsCurrent() => ReferenceEquals(controller, _trackController) &&
            selection == (audio ? _audioTrackSelection : _subtitleTrackSelection);
        try
        {
            var accepted = choice is { Deferred: true, Id: int id }
                ? await controller.SelectDeferredSubtitleAsync(id, cancellation.Token)
                : await controller.SelectTrackAsync(kind, choice.Id, cancellation.Token);
            if (!IsCurrent())
                return;
            if (!accepted)
            {
                WindowStatus.Text = "Дорожка уже недоступна. Выберите другую.";
                var current = _tracks;
                _tracks = [];
                ShowTracks(current);
                return;
            }
            // Record only a preference the active player actually accepted.
            TryLanguage(choice.Language, out var language);
            if (await ApplyStateAsync(() => _store.SetTrackPreference(kind, language, choice.Id is not null)) is not null)
            {
                AudioLanguageInput.Text = _state.Settings.PreferredAudioLanguage ?? "";
                SubtitleLanguageInput.Text = _state.Settings.PreferredSubtitleLanguage ?? "";
                PreferredSubtitlesInput.IsChecked = _state.Settings.SubtitlesEnabled;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private static bool TryLanguage(string? text, out string? language)
    {
        language = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        var tag = text.Trim().ToLowerInvariant().Replace('_', '-');
        var parts = tag.Split('-');
        if (tag.Length > 20 || parts[0].Length is not (2 or 3) || !parts[0].All(char.IsAsciiLetter) ||
            parts.Skip(1).Any(part => part.Length is < 1 or > 8 || !part.All(char.IsAsciiLetterOrDigit)))
            return false;
        language = tag;
        return true;
    }

    private sealed record TrackChoice(int? Id, string Label, string? Language, bool Selected, bool Deferred = false)
    {
        public static TrackChoice For(PlaybackTrack track)
        {
            var type = track.Kind == PlaybackTrackKind.Audio ? "Аудио" : "Субтитры";
            var title = DiagnosticPrivacy.SafeText(track.Title, $"{type} {track.Id}");
            var label = track.Language is { Length: > 0 } language ? $"{title} · {language}" : title;
            return new TrackChoice(track.Id, label, track.Language, track.Selected, track.Deferred);
        }
    }
}
