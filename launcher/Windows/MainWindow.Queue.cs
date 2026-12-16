using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using UltimateAiPlayer.Browser;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Windows;

public partial class MainWindow
{
    private PlaybackQueue _queue = PlaybackQueue.Empty(LauncherState.Default.Settings);
    private CancellationTokenSource? _queueCancellation;
    private Task _queueWork = Task.CompletedTask;
    private Guid? _activeQueueId;
    private bool _updatingQueue;
    private HistoryEntry? _continueHistory;
    private QueueEpisode? _continueEpisode;

    private void InitializeQueueFields()
    {
        _updatingQueue = true;
        QueueModeInput.ItemsSource = Modes;
        QueueQualityInput.ItemsSource = Qualities;
        _updatingQueue = false;
        ApplyQueueFields();
    }

    private void LoadQueue()
    {
        _queue = _state.Queue ?? PlaybackQueue.Empty(_state.Settings);
        ApplyQueueFields();
        RefreshQueue();
    }

    private void ApplyQueueFields()
    {
        _updatingQueue = true;
        QueueModeInput.SelectedValue = _queue.Mode;
        QueueQualityInput.SelectedValue = _queue.Quality;
        AutoNextInput.IsChecked = _queue.AutoAdvance;
        SkipWatchedInput.IsChecked = _queue.SkipWatched;
        _updatingQueue = false;
    }

    private void QueuePreferencesChanged(object sender, SelectionChangedEventArgs e) => ReadQueueFields();
    private void QueuePreferencesChecked(object sender, RoutedEventArgs e) => ReadQueueFields();

    private void ReadQueueFields()
    {
        if (!_ready || _updatingQueue || QueueModeInput.SelectedValue is not PlaybackMode mode ||
            QueueQualityInput.SelectedValue is not VideoQuality quality)
            return;
        _queue = _queue with
        {
            Mode = mode,
            Quality = quality,
            AutoAdvance = AutoNextInput.IsChecked == true,
            SkipWatched = SkipWatchedInput.IsChecked == true
        };
        SaveQueue();
        UpdateQueueButtons();
    }

    private void RefreshQueue(Guid? select = null)
    {
        var selected = select ?? (QueueList.SelectedItem as QueueEpisode)?.Id;
        QueueTitle.Text = _queue.Title ?? "Очередь и эпизоды";
        QueueList.ItemsSource = _queue.Episodes;
        QueueList.SelectedItem = _queue.Episodes.FirstOrDefault(item => item.Id == selected);
        if (_queue.Episodes.Count == 0)
            QueueStatus.Text = "Добавьте видео или ссылку на список.";
        UpdateQueueButtons();
        RefreshContinueCard();
    }

    private void SaveQueue()
    {
        var queue = _queue;
        _ = ApplyStateAsync(() => _store.SaveQueue(queue));
    }

    private void UpdateQueueButtons()
    {
        if (!_ready)
            return;
        var selected = QueueList.SelectedItem as QueueEpisode;
        var from = _activeQueueId ?? selected?.Id ?? _queue.ActiveId;
        var ready = !_closing && _diagnosticCancellation is null && _queueCancellation is null;
        QueueContinueButton.IsEnabled = ready && _queue.ResumeEpisode() is not null;
        QueuePlayButton.IsEnabled = ready && selected is not null;
        QueuePreviousButton.IsEnabled = ready && from is { } previous && _queue.Adjacent(previous, -1, skipWatched: false) is not null;
        QueueNextButton.IsEnabled = ready && from is { } next && _queue.Adjacent(next, 1, _queue.SkipWatched) is not null;
        QueueRemoveButton.IsEnabled = selected is not null && selected.Id != _activeQueueId;
        QueueUpButton.IsEnabled = selected is not null && _queue.Adjacent(selected.Id, -1, skipWatched: false) is not null;
        QueueDownButton.IsEnabled = selected is not null && _queue.Adjacent(selected.Id, 1, skipWatched: false) is not null;
        QueueAddButton.IsEnabled = QueueFilesButton.IsEnabled = ready;
        QueueCancelButton.IsEnabled = _queueCancellation is { IsCancellationRequested: false };
    }

    private async Task<bool> OpenPlaylistAsync(string source, CancellationToken cancellationToken, RecoveryBudget recoveryBudget)
    {
        if (BrowserWire.Validate(source) is null)
            return false;
        var playlist = await _app.InspectPlaylistAsync(source, _state.Settings, cancellationToken, recoveryBudget);
        if (playlist is null)
            return false;
        var accepted = ImportPlaylist(playlist);
        PlaybackStatus.Text = accepted ? "Список открыт в очереди" : "Добавление списка отменено";
        return true;
    }

    private bool ImportPlaylist(PlaylistInfo playlist)
    {
        var entries = playlist.Episodes.Select(episode => new QueueEpisode(Guid.NewGuid(), episode.Source,
            PrivateInputs.DisplayTitle(episode.Title, episode.Source), episode.Series, episode.SeasonNumber,
            episode.EpisodeNumber, PlaybackQueue.SafeDuration(episode.DurationSeconds))).ToArray();
        if (entries.Length == 0)
        {
            QueueStatus.Text = "В списке нет доступных эпизодов. Добавьте ссылки вручную или откройте страницу в браузере.";
            return false;
        }
        var replace = _queue.Episodes.Count == 0;
        if (!replace && _activeQueueId is null)
        {
            var answer = MessageBox.Show(this,
                "Заменить текущую очередь? Нажмите «Нет», чтобы добавить эпизоды в конец.",
                "Добавление списка", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer == MessageBoxResult.Cancel)
                return false;
            replace = answer == MessageBoxResult.Yes;
        }
        AddEpisodes(entries, replace ? playlist.Title : null, replace, playlist.Truncated);
        Navigation.SelectedItem = QueueTab;
        return true;
    }

    private void AddEpisodes(IReadOnlyList<QueueEpisode> entries, string? title = null, bool replace = false, bool truncated = false)
    {
        var previous = _queue.Episodes.GroupBy(item => SourceKey(item.Source)).ToDictionary(group => group.Key, group => group.First());
        var items = replace ? [] : _queue.Episodes.ToList();
        var seen = items.Select(item => SourceKey(item.Source)).ToHashSet(StringComparer.Ordinal);
        var count = 0;
        foreach (var proposed in entries)
        {
            var source = SourceKey(proposed.Source);
            if (items.Count >= PlaybackQueue.Limit || !seen.Add(source))
                continue;
            items.Add(previous.TryGetValue(source, out var remembered) ? proposed with
            {
                Id = remembered.Id,
                PositionSeconds = remembered.PositionSeconds,
                Watched = remembered.Watched,
                DurationSeconds = proposed.DurationSeconds ?? remembered.DurationSeconds
            } : proposed);
            count++;
        }
        if (replace)
            _queue = _queue with { Mode = ModeInput.SelectedValue is PlaybackMode mode ? mode : _state.Settings.Mode,
                Quality = QualityInput.SelectedValue is VideoQuality quality ? quality : _state.Settings.Quality };
        _queue = _queue with
        {
            Episodes = items,
            Title = replace ? DiagnosticPrivacy.SafeText(title, "Список выпусков") : _queue.Title,
            ActiveId = items.Exists(item => item.Id == _queue.ActiveId) ? _queue.ActiveId : null
        };
        ApplyQueueFields();
        var limited = truncated || items.Count == PlaybackQueue.Limit;
        var sessionOnly = items.Any(item => PrivateInputs.DurableSource(item.Source) is null);
        QueueStatus.Text = count > 0 ? $"Добавлено: {count}." : "Новых эпизодов нет.";
        if (limited)
            QueueStatus.Text += " Размер списка ограничен.";
        if (sessionOnly)
            QueueStatus.Text += " Ссылки без безопасного постоянного адреса доступны до закрытия приложения.";
        RefreshQueue(items.LastOrDefault()?.Id);
        SaveQueue();
    }

    private static string SourceKey(string source) => PrivateInputs.DurableSource(source) ?? source;

    private void QueueAddClicked(object sender, RoutedEventArgs e) => _queueWork = AddQueueInputAsync();

    private async Task AddQueueInputAsync()
    {
        if (_queueCancellation is not null || _closing)
            return;
        var source = QueueInput.Text.Trim();
        if (source.Length == 0)
            source = SourceInput.Text.Trim();
        var remote = BrowserWire.Validate(source);
        if (remote is null && (PrivateInputs.DurableSource(source) is null || !File.Exists(source)))
        {
            QueueStatus.Text = "Введите ссылку HTTP/HTTPS или выберите локальный видеофайл.";
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _queueCancellation = cancellation;
        QueueStatus.Text = "Проверка источника…";
        UpdateQueueButtons();
        try
        {
            var playlist = remote is not null ? await _app.InspectPlaylistAsync(remote, _state.Settings, cancellation.Token) : null;
            if (playlist is not null)
                ImportPlaylist(playlist);
            else
                AddEpisodes([new QueueEpisode(Guid.NewGuid(), remote ?? source, PrivateInputs.DisplayTitle(null, remote ?? source))]);
            QueueInput.Clear();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            QueueStatus.Text = "Анализ отменён.";
        }
        catch (ResolveException error)
        {
            QueueStatus.Text = DiagnosticPrivacy.SafeText(error.Message, "Не удалось получить список.") +
                " Можно добавить эпизоды вручную или открыть исходную страницу.";
        }
        catch (Exception)
        {
            QueueStatus.Text = "Не удалось получить список. Можно добавить эпизоды вручную.";
        }
        finally
        {
            _queueCancellation = null;
            SetBusyButtons();
        }
    }

    private void QueueCancelClicked(object sender, RoutedEventArgs e)
    {
        _queueCancellation?.Cancel();
        UpdateQueueButtons();
    }

    private void QueueFilesClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Добавить видео в очередь", Multiselect = true, CheckFileExists = true };
        if (dialog.ShowDialog(this) == true)
        {
            var local = dialog.FileNames.Where(source => PrivateInputs.DurableSource(source) is not null)
                .Select(source => new QueueEpisode(Guid.NewGuid(), source, Path.GetFileName(source))).ToArray();
            if (local.Length == 0)
                QueueStatus.Text = "Для этого действия выберите видеофайлы на локальном диске.";
            else
                AddEpisodes(local);
        }
    }

    private void QueueSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateQueueButtons();

    private async void QueueDoubleClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(QueueList, source) is ListBoxItem)
            await StartQueueEpisodeAsync(QueueList.SelectedItem as QueueEpisode);
    }

    private async void QueueContinueClicked(object sender, RoutedEventArgs e) => await StartQueueEpisodeAsync(_queue.ResumeEpisode());
    private async void QueuePlayClicked(object sender, RoutedEventArgs e) => await StartQueueEpisodeAsync(QueueList.SelectedItem as QueueEpisode);
    private async void QueuePreviousClicked(object sender, RoutedEventArgs e) => await StartQueueEpisodeAsync(AdjacentEpisode(-1));
    private async void QueueNextClicked(object sender, RoutedEventArgs e) => await StartQueueEpisodeAsync(AdjacentEpisode(1));

    private QueueEpisode? AdjacentEpisode(int direction) =>
        (_activeQueueId ?? (QueueList.SelectedItem as QueueEpisode)?.Id ?? _queue.ActiveId) is { } from
            ? _queue.Adjacent(from, direction, direction > 0 && _queue.SkipWatched) : null;

    private async Task StartQueueEpisodeAsync(QueueEpisode? episode, bool restart = false)
    {
        if (episode is null || _closing || _diagnosticCancellation is not null)
            return;
        if (_playbackCancellation is not null)
        {
            if (MessageBox.Show(this, "Остановить текущее видео и открыть выбранное?", "Переключение эпизода",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            CancelPlayback();
            await _playbackWork;
            if (_closing || _playbackCancellation is not null)
                return;
        }
        if (restart || episode.Watched)
        {
            episode = episode with { PositionSeconds = 0, Watched = false };
            _queue = _queue with { Episodes = _queue.Episodes.Select(item => item.Id == episode.Id ? episode : item).ToList() };
        }
        _explicitMode = false;
        Navigation.SelectedItem = HomeTab;
        SetSource(episode.Source);
        _playbackWork = PlayAsync(episode.PositionSeconds, episode);
    }

    private void ActivateQueueEpisode(QueueEpisode episode)
    {
        _activeQueueId = episode.Id;
        _queue = _queue with { ActiveId = episode.Id };
        QueueStatus.Text = $"Текущий эпизод · {episode.Title}";
        RefreshQueue(episode.Id);
        SaveQueue();
    }

    private void RecordQueueProgress(Guid id, double position, double? duration, bool naturalEnd)
    {
        _queue = _queue.Update(id, position, duration, naturalEnd);
        RefreshQueue();
        SaveQueue();
    }

    private void QueueUpClicked(object sender, RoutedEventArgs e) => MoveEpisode(-1);
    private void QueueDownClicked(object sender, RoutedEventArgs e) => MoveEpisode(1);

    private void MoveEpisode(int step)
    {
        if (QueueList.SelectedItem is not QueueEpisode episode)
            return;
        _queue = _queue.Move(episode.Id, step);
        RefreshQueue(episode.Id);
        SaveQueue();
    }

    private void QueueRemoveClicked(object sender, RoutedEventArgs e)
    {
        if (QueueList.SelectedItem is not QueueEpisode episode || episode.Id == _activeQueueId)
            return;
        var entries = _queue.Episodes.Where(item => item.Id != episode.Id).ToList();
        _queue = _queue with { Episodes = entries, ActiveId = _queue.ActiveId == episode.Id ? null : _queue.ActiveId,
            Title = entries.Count == 0 ? null : _queue.Title };
        RefreshQueue();
        SaveQueue();
    }

    private void RefreshContinueCard() => UpdateContinueCard(HistoryList.Items.OfType<HistoryEntry>());

    private void UpdateContinueCard(IEnumerable<HistoryEntry> history)
    {
        _continueHistory = _state.Settings.HistoryEnabled ? history.FirstOrDefault(item => item.PositionSeconds >= 1) : null;
        _continueEpisode = null;
        if (_state.Settings.HistoryEnabled && _queue.ActiveId is not null)
        {
            var queueCandidate = _queue.ResumeEpisode();
            if (_continueHistory is null || (queueCandidate is not null && SourceKey(queueCandidate.Source) == _continueHistory.Source))
                _continueEpisode = queueCandidate;
        }
        if (_continueHistory is null && _continueEpisode is null)
        {
            ContinueCard.Visibility = Visibility.Collapsed;
            return;
        }
        var position = _continueEpisode?.PositionSeconds ?? _continueHistory?.PositionSeconds ?? 0;
        var duration = _continueEpisode?.DurationSeconds ?? _continueHistory?.DurationSeconds;
        ContinueCard.Visibility = Visibility.Visible;
        ContinueTitle.Text = _continueEpisode?.Title ?? _continueHistory?.Title ?? "";
        var episode = _continueEpisode?.Description ?? _continueHistory?.Episode;
        ContinueDetail.Text = string.Join(" · ", new[] { episode, position >= 1 && _continueEpisode is null
            ? $"С {QueueEpisode.Clock(position)}" : null }.Where(value => !string.IsNullOrEmpty(value)));
        ContinueProgress.Visibility = duration is > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (duration is > 0)
            ContinueProgress.Value = Math.Clamp(100 * position / duration.Value, 0, 100);
    }

    private async void ContinueRecentClicked(object sender, RoutedEventArgs e) => await OpenContinueAsync(restart: false);
    private async void RestartRecentClicked(object sender, RoutedEventArgs e) => await OpenContinueAsync(restart: true);

    private async Task OpenContinueAsync(bool restart)
    {
        if (_continueEpisode is { } episode)
            await StartQueueEpisodeAsync(episode, restart);
        else if (_continueHistory is { } history)
            OpenHistoryEntry(history, restart);
    }

    private void OpenHistoryEntry(HistoryEntry entry, bool restart)
    {
        _explicitMode = false;
        Navigation.SelectedItem = HomeTab;
        SetSource(entry.Source);
        ChooseModeForSource();
        _playbackWork = PlayAsync(restart ? 0 : entry.PositionSeconds);
    }
}
