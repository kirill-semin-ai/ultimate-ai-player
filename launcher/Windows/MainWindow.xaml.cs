using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using UltimateAiPlayer.App;
using UltimateAiPlayer.Browser;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.Windows;

public partial class MainWindow : Window
{
    private void RepairSetupClicked(object sender, RoutedEventArgs e)
    {
        var root = Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var setup = root is null ? "" : Path.Combine(root.FullName, "UltimateAIPlayer.Setup.exe");
        try
        {
            if (File.Exists(setup))
                Process.Start(new ProcessStartInfo(setup) { UseShellExecute = true });
            else
                WindowStatus.Text = "Скачайте графический установщик из последнего релиза GitHub и запустите его для восстановления.";
        }
        catch (Win32Exception)
        {
            WindowStatus.Text = "Windows не удалось открыть установщик. Запустите Ultimate AI Player Setup из меню «Пуск».";
        }
    }

    private static readonly Choice<VideoQuality>[] Qualities =
    [
        new(VideoQuality.Auto, "Авто — лучшее доступное"), new(VideoQuality.P480, "480p"), new(VideoQuality.P720, "720p"),
        new(VideoQuality.P1080, "1080p"), new(VideoQuality.P1440, "1440p"), new(VideoQuality.P2160, "2160p")
    ];

    private static readonly Choice<AiTargetResolution>[] AiTargets =
    [
        new(AiTargetResolution.Auto, "Авто — по монитору"), new(AiTargetResolution.FullHd, "Full HD — 1920×1080"),
        new(AiTargetResolution.Qhd, "QHD — 2560×1440"), new(AiTargetResolution.Uhd, "4K — 3840×2160"),
        new(AiTargetResolution.Maximum, "Максимальное качество"),
        new(AiTargetResolution.Adaptive, "Адаптивно — по производительности")
    ];

    private static readonly Choice<PlaybackMode>[] Modes =
    [
        new(PlaybackMode.Auto, "Автоматический"), new(PlaybackMode.Cinema, "Кино AI"),
        new(PlaybackMode.Anime, "Аниме AI"), new(PlaybackMode.Original, "Оригинал")
    ];

    private readonly PlayerApplication _app = new();
    private readonly LocalStateStore _store = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UltimateAIPlayer"));
    private readonly Dictionary<string, HistoryEntry> _recent = new(StringComparer.Ordinal);
    private BrowserInbox? _browserInbox;
    private LauncherState _state = LauncherState.Default;
    private Task _stateWork = Task.CompletedTask;
    private Task _playbackWork = Task.CompletedTask;
    private Task _diagnosticWork = Task.CompletedTask;
    private CancellationTokenSource? _playbackCancellation;
    private CancellationTokenSource? _diagnosticCancellation;
    private IReadOnlyList<DiagnosticItem> _diagnosticItems = [];
    private PlaybackFailure? _lastError;
    private PlaybackFailure? _playbackIssue;
    private bool _playbackIssueTerminal;
    private bool _ready;
    private bool _choosingMode;
    private bool _explicitMode;
    private bool _closing;
    private bool _canClose;

    public MainWindow()
    {
        InitializeComponent();
        QualityInput.ItemsSource = DefaultQualityInput.ItemsSource = Qualities;
        ModeInput.ItemsSource = DefaultModeInput.ItemsSource = Modes;
        AiTargetInput.ItemsSource = DefaultAiTargetInput.ItemsSource = AiTargets;
        InitializeQueueFields();
        InitializeHelp();
        Navigation.SelectionChanged += NavigationChanged;
        _ready = true;
        LoadSettingsFields();
        SetBusyButtons();
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        var restored = await ApplyStateAsync(_store.LoadForStartup);
        if (_closing)
            return;
        LoadSettingsFields();
        LoadQueue();
        if (restored is null)
        {
            Navigation.SelectedItem = DiagnosticsTab;
            DiagnosticsStatus.Text = "Не удалось прочитать сохранённые данные. Нажмите «Диагностика и восстановление».";
        }
        _browserInbox = new BrowserInbox(ReceiveBrowserLinkAsync);
        DisplayLastUpdateResult();
        _updateWork = CheckUpdatesAsync();
        if (restored is not null)
        {
            SourceInput.Focus();
            ShowWelcomeIfPending();
        }
    }

    private void NavigationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == Navigation && Navigation.SelectedItem == UpdatesTab)
            DisplayLastUpdateResult();
    }

    private async void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_canClose)
            return;
        e.Cancel = true;
        if (_closing)
            return;

        _closing = true;
        _playbackCancellation?.Cancel();
        _diagnosticCancellation?.Cancel();
        _queueCancellation?.Cancel();
        _updateCancellation?.Cancel();
        await Task.WhenAll(_playbackWork, _diagnosticWork, _queueWork, _updateWork);
        await _stateWork;
        if (!_handedPreparedUpdate)
            DiscardPreparedUpdate();
        if (_browserInbox is { } inbox)
            await inbox.DisposeAsync();
        await Dispatcher.Yield(DispatcherPriority.Background);
        _canClose = true;
        Close();
    }

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F1)
        {
            OpenHelp();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _playbackCancellation is not null)
        {
            if (Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true })
                return;
            CancelPlayback();
            e.Handled = true;
        }
    }

    private void SourceChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready)
            return;
        _sourceInputVersion++;
        if (_sourceChoice is not null || _adaptiveChoice is not null)
            CancelPlayback();
        if (!_explicitMode)
            ChooseModeForSource();
        SetBusyButtons();
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && !_choosingMode)
            _explicitMode = true;
        UpdateViewingModeTooltips();
    }

    private void ChooseModeForSource()
    {
        var site = PrivateInputs.Site(SourceInput.Text.Trim());
        var mode = _state.RememberModes && site is not null && _state.SiteModes.TryGetValue(site, out var remembered)
            ? remembered : _state.Settings.Mode;
        _choosingMode = true;
        ModeInput.SelectedValue = mode;
        _choosingMode = false;
    }

    private void PasteClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            SetSource(Clipboard.GetText());
        }
        catch (ExternalException)
        {
            WindowStatus.Text = "Буфер обмена временно недоступен.";
        }
    }

    private void SelectFileClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выбор видеофайла",
            Filter = "Видео|*.mp4;*.mkv;*.webm;*.avi;*.mov;*.m4v;*.ts;*.m2ts;*.wmv;*.mpg;*.mpeg|Все файлы|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            SetSource(dialog.FileName);
    }

    private void SourceDragOver(object sender, DragEventArgs e)
    {
        e.Effects = IsSingleDroppedFile(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void SourceDrop(object sender, DragEventArgs e)
    {
        if (IsSingleDroppedFile(e) && e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] paths)
            SetSource(paths[0]);
        e.Handled = true;
    }

    private static bool IsSingleDroppedFile(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] { Length: 1 };

    private void SetSource(string source)
    {
        source = source.Trim();
        if (source.Length is 0 or > 8192 || source.Any(char.IsControl))
        {
            WindowStatus.Text = "Нужна одна ссылка или путь к одному видеофайлу.";
            return;
        }
        SourceInput.Text = source;
        SourceInput.CaretIndex = SourceInput.Text.Length;
        WindowStatus.Text = "";
    }

    private void WatchClicked(object sender, RoutedEventArgs e)
    {
        if (Navigation.SelectedItem == HomeTab)
            _playbackWork = PlayAsync(0);
    }

    private void WatchAdaptiveClicked(object sender, RoutedEventArgs e)
    {
        if (Navigation.SelectedItem == HomeTab)
            _playbackWork = PlayAsync(0, chooseStream: true);
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => CancelPlayback();

    private void CancelPlayback()
    {
        if (_playbackCancellation is not { IsCancellationRequested: false } cancellation)
            return;
        cancellation.Cancel();
        PlaybackStatus.Text = "Остановка…";
        SetBusyButtons();
    }

    private void OpenBrowserClicked(object sender, RoutedEventArgs e) =>
        OpenBrowser(PlayerApplication.BrowserUri(SourceInput.Text));

    private void OpenIssueBrowserClicked(object sender, RoutedEventArgs e) => OpenBrowser(_playbackBrowserUri);

    private void OpenBrowser(Uri? uri)
    {
        if (uri is null)
            return;
        try
        {
            using var browser = Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            WindowStatus.Text = "Не удалось открыть браузер по умолчанию.";
        }
    }

    private Task<bool> ReceiveBrowserLinkAsync(string source, CancellationToken cancellationToken) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (_closing)
                return false;
            _explicitMode = false;
            Navigation.SelectedItem = HomeTab;
            SetSource(source);
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
            SourceInput.Focus();
            WindowStatus.Text = _playbackCancellation is null
                ? "Ссылка из браузера. Выберите режим и нажмите «Смотреть»."
                : "Ссылка из браузера готова к запуску после текущего видео.";
            return true;
        }, DispatcherPriority.Normal, cancellationToken).Task;

    private void RetryOriginalClicked(object sender, RoutedEventArgs e)
    {
        ModeInput.SelectedValue = PlaybackMode.Original;
        var sameSource = _retrySource == SourceInput.Text.Trim();
        _playbackWork = PlayAsync(sameSource ? _retryPosition : 0, chooseStream: sameSource && _retryChooseStream);
    }

    private void CopyIssueClicked(object sender, RoutedEventArgs e)
    {
        var issue = sender == CopyPlaybackIssueButton ? _playbackIssue : _lastError;
        if (issue is null)
            return;
        try
        {
            Clipboard.SetText(DiagnosticPrivacy.CopyText(issue));
            WindowStatus.Text = "Сведения об ошибке скопированы.";
        }
        catch (ExternalException)
        {
            WindowStatus.Text = "Буфер обмена временно недоступен. Сведения можно сохранить из раздела «Диагностика».";
        }
    }

    private async Task PlayAsync(double resumeSeconds, QueueEpisode? episode = null, bool chooseStream = false)
    {
        var source = episode?.Source ?? SourceInput.Text.Trim();
        if (source.Length == 0 || _playbackCancellation is not null || _diagnosticCancellation is not null || _closing)
            return;
        _playbackBrowserUri = PlayerApplication.BrowserUri(source);
        if (source.Any(char.IsControl))
        {
            ShowPlaybackIssue(ResolveFailure(new ResolveException(ResolveError.InvalidInput,
                "Нужна одна ссылка или путь к одному видеофайлу.")), terminal: true);
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _playbackCancellation = cancellation;
        _componentRepairAttempted = false;
        _retrySource = null;
        PlaybackVisit? activeVisit = null;
        var recoveryBudget = new RecoveryBudget();
        SetBusyButtons();
        PreparePlaybackDisplay(source);
        try
        {
            if (episode is null && resumeSeconds == 0 && await WithComponentRepairAsync(
                () => OpenPlaylistAsync(source, cancellation.Token, recoveryBudget), _state.Settings, cancellation))
                return;

            do
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var settings = _state.Settings with
                {
                    Mode = episode is not null ? _queue.Mode : ModeInput.SelectedValue is PlaybackMode mode ? mode : _state.Settings.Mode,
                    MeasureOutputFps = MeasureOutputFpsInput.IsChecked == true,
                    AiTarget = AiTargetInput.SelectedValue is AiTargetResolution target ? target : _state.Settings.AiTarget,
                    Quality = episode is not null ? _queue.Quality : QualityInput.SelectedValue is VideoQuality quality ? quality : _state.Settings.Quality
                };
                if (episode is not null)
                    ActivateQueueEpisode(episode);
                var visit = new PlaybackVisit(source, resumeSeconds, episode is null && _explicitMode, settings.Mode, episode);
                activeVisit = visit;
                var ended = await WithComponentRepairAsync(
                    () => PlayOneAsync(settings, visit, cancellation, recoveryBudget, chooseStream), settings, cancellation);
                episode = episode is not null && !cancellation.IsCancellationRequested
                    ? _queue.AfterCompletion(episode.Id, ended == PlaybackEndKind.NaturalEnd)
                    : null;
                if (episode is not null)
                {
                    if (SourceInput.Text.Trim() == source)
                        SetSource(episode.Source);
                    source = episode.Source;
                    recoveryBudget = new RecoveryBudget();
                    resumeSeconds = episode.PositionSeconds;
                    PreparePlaybackDisplay(source);
                }
            } while (episode is not null);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            PlaybackStatus.Text = "Остановлено";
        }
        catch (PlaybackFailureException error)
        {
            ShowPlaybackIssue(error.Failure, terminal: true);
        }
        catch (ResolveException error)
        {
            ShowPlaybackIssue(ResolveFailure(error), terminal: true);
        }
        catch (Exception error)
        {
            ShowPlaybackIssue(UnexpectedFailure(error, "Воспроизведение"), terminal: true);
        }
        finally
        {
            if (_playbackIssueTerminal)
            {
                _retrySource = source;
                _retryPosition = activeVisit?.Position ?? resumeSeconds;
                _retryEpisode = episode;
                _retryChooseStream = chooseStream;
            }
            _playbackCancellation = null;
            _activeQueueId = null;
            _explicitMode = false;
            WorkProgress.Visibility = Visibility.Collapsed;
            SetBusyButtons();
        }
    }

    private void PreparePlaybackDisplay(string source)
    {
        _playbackBrowserUri = PlayerApplication.BrowserUri(source);
        WindowStatus.Text = "";
        PlaybackStatus.Text = "Анализ источника…";
        _playbackIssue = null;
        _playbackIssueTerminal = false;
        PlaybackIssue.Visibility = Visibility.Collapsed;
        PlaybackTitleText.Text = "";
        PlaybackTitleText.Visibility = Visibility.Collapsed;
        RenderingDetailsPanel.Visibility = Visibility.Collapsed;
        RenderingDetailsText.Text = "";
        SelectedQualityText.Text = ActualText.Text = ExpectedText.Text = "—";
        CancelButton.Content = "Отменить анализ";
        WorkProgress.Visibility = Visibility.Visible;
    }

    private async Task<PlaybackEndKind> PlayOneAsync(PlayerSettings settings, PlaybackVisit visit, CancellationTokenSource cancellation,
        RecoveryBudget recoveryBudget, bool chooseStream)
    {
        var progress = new PlaybackProgress(Dispatcher, update => OnPlaybackUpdate(cancellation, visit, update));
        _trackController = new PlaybackController();
        var inputVersion = _sourceInputVersion;
        var hasSavedPosition = visit.Position > 0;
        try
        {
            var result = await _app.PlayAsync(new PlaybackRequest(visit.Source, settings, visit.Position), progress,
                cancellation.Token, _trackController, recoveryBudget,
                (choices, token) => Dispatcher.InvokeAsync(() => ChoosePlaybackSourceAsync(choices, inputVersion, hasSavedPosition, token),
                    DispatcherPriority.Normal, token).Task.Unwrap(),
                (catalog, token) => Dispatcher.InvokeAsync(() => ChooseAdaptiveAsync(catalog, settings.Quality, chooseStream, inputVersion, token),
                    DispatcherPriority.Normal, token).Task.Unwrap());
            await Dispatcher.Yield(DispatcherPriority.Background);
            visit.Duration = PlaybackQueue.SafeDuration(result.DurationSeconds) ?? visit.Duration;
            visit.Completed = result.Kind == PlaybackEndKind.NaturalEnd && !cancellation.IsCancellationRequested;
            visit.Position = visit.Completed ? 0 : LocalStateStore.ClampPosition(result.PositionSeconds);
            if (cancellation.IsCancellationRequested)
                PlaybackStatus.Text = "Остановлено";
            else if (visit.Started)
                PlaybackStatus.Text = visit.Completed ? "Воспроизведение завершено" : "Воспроизведение остановлено";
            else
                ShowPlaybackIssue(new PlaybackFailure("PLAYBACK_NOT_STARTED", "Запуск плеера", nameof(InvalidOperationException),
                    "Плеер закрылся до начала воспроизведения.",
                    "Проверьте установленный mpv-AnimeJaNai в разделе «Диагностика» и повторите запуск."), terminal: true);
            return visit.Started && !cancellation.IsCancellationRequested ? result.Kind : PlaybackEndKind.Stopped;
        }
        finally
        {
            SavePosition(visit, force: true);
            _trackController = null;
            ShowTracks([]);
        }
    }

    private void OnPlaybackUpdate(CancellationTokenSource cancellation, PlaybackVisit visit, PlaybackUpdate update)
    {
        if (!ReferenceEquals(_playbackCancellation, cancellation) || cancellation.IsCancellationRequested)
            return;

        PlaybackStatus.Text = DiagnosticPrivacy.SafeText(update.Status, "Воспроизведение");
        if (visit.Started)
            WorkProgress.Visibility = update.Started || update.Notice is not null ? Visibility.Collapsed : Visibility.Visible;
        if (update.Notice is { } notice)
            ShowPlaybackIssue(notice, terminal: false);
        if (update.SelectedQuality is { } selected)
            SelectedQualityText.Text = DiagnosticPrivacy.SafeText(selected, "—");
        if (update.Actual is { } actual)
        {
            ActualText.Text = DiagnosticPrivacy.SafeText(actual, "—");
            RenderingDetailsText.Text = update.RenderingDetails is { } details
                ? string.Join(Environment.NewLine, details.Split('\n').Select(line => DiagnosticPrivacy.SafeText(line, "—")))
                : "";
            RenderingDetailsPanel.Visibility = RenderingDetailsText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (update.Expected is { } expected)
            ExpectedText.Text = DiagnosticPrivacy.SafeText(expected, "—");
        if (update.Tracks is not null)
            ShowTracks(update.Tracks);
        if (PlaybackQueue.SafeDuration(update.DurationSeconds) is { } duration)
            visit.Duration = duration;
        if (update.PositionSeconds is { } seconds && double.IsFinite(seconds))
            visit.Position = LocalStateStore.ClampPosition(seconds);
        if (update.Title is { Length: > 0 } title)
        {
            visit.Title = PrivateInputs.DisplayTitle(title, visit.Source);
            PlaybackTitleText.Text = visit.Title;
            PlaybackTitleText.Visibility = Visibility.Visible;
        }

        if (update.Started && !visit.Started)
        {
            visit.Started = true;
            WorkProgress.Visibility = Visibility.Collapsed;
            CancelButton.Content = "Остановить";
            BeginVisit(visit);
        }

        SavePosition(visit, force: false);
    }

    private void BeginVisit(PlaybackVisit visit)
    {
        if (_state.RememberModes && visit.RememberChoice && PrivateInputs.Site(visit.Source) is { } site)
            _ = ApplyStateAsync(() => _store.RememberMode(site, visit.Mode));

        if (!_state.Settings.HistoryEnabled)
            return;

        visit.PlayedAt = DateTimeOffset.UtcNow;
        visit.SavedPosition = visit.Position;
        var key = visit.DurableSource ?? visit.Source;
        _recent[key] = new HistoryEntry(key, visit.Title, visit.Position, visit.PlayedAt.Value, visit.Duration, visit.EpisodeLabel);
        while (_recent.Count > LocalStateStore.HistoryLimit)
            _recent.Remove(_recent.MinBy(item => item.Value.PlayedAt).Key);
        RefreshHistory();
        if (visit.DurableSource is { } durable)
        {
            var lastPosition = visit.Position;
            var playedAt = visit.PlayedAt.Value;
            var initialDuration = visit.Duration;
            var title = visit.Title;
            _ = ApplyStateAsync(() => _store.AddHistory(durable, lastPosition, playedAt, title, initialDuration, visit.EpisodeLabel));
        }
    }

    private void SavePosition(PlaybackVisit visit, bool force)
    {
        if (!visit.Started)
            return;
        var difference = Math.Abs(visit.SavedPosition - visit.Position);
        if (!visit.Completed && difference < (force ? 1 : 15) && (!force || visit.SavedDuration == visit.Duration))
            return;
        var position = visit.Position;
        visit.SavedPosition = position;
        visit.SavedDuration = visit.Duration;
        if (visit.QueueId is { } queueId)
            RecordQueueProgress(queueId, position, visit.Duration, visit.Completed);
        if (visit.PlayedAt is not { } playedAt || !_state.Settings.HistoryEnabled)
            return;
        var key = visit.DurableSource ?? visit.Source;
        if (!_recent.TryGetValue(key, out var history) || history.PlayedAt != playedAt)
            return;
        _recent[key] = history with { PositionSeconds = position, Title = visit.Title, DurationSeconds = visit.Duration };
        RefreshHistory();
        if (visit.DurableSource is { } durable)
        {
            var duration = visit.Duration;
            _ = ApplyStateAsync(() => _store.UpdatePosition(durable, position, playedAt, duration));
        }
    }

    private void ShowPlaybackIssue(PlaybackFailure failure, bool terminal)
    {
        var issue = DiagnosticPrivacy.Clean(failure);
        _playbackIssue = _lastError = issue;
        _playbackIssueTerminal = terminal;
        if (terminal)
            PlaybackStatus.Text = issue.Detail;
        IssueIdentity.Text = $"{issue.Code} · {issue.Stage}";
        IssueDetail.Text = issue.Detail;
        IssueDetail.Visibility = terminal ? Visibility.Collapsed : Visibility.Visible;
        var publishedPlan = terminal && Uri.TryCreate(SourceInput.Text.Trim(), UriKind.Absolute, out var input) &&
            PlayerApplication.IsPublishedMediaSourceUri(input);
        IssueRecommendation.Text = publishedPlan
            ? $"{issue.Recommendation} Для просмотра в браузере вернитесь на страницу с исходным видео."
            : issue.Recommendation;
        PlaybackIssue.Visibility = Visibility.Visible;
        IssueBrowserButton.Visibility = terminal && _playbackBrowserUri is not null &&
            (issue.Code.StartsWith("RESOLVE_", StringComparison.Ordinal) ||
             issue.Code is "MPV_NO_FORMATS" or "MPV_MEDIA_ERROR" or "MPV_MEDIA_TIMEOUT")
            ? Visibility.Visible : Visibility.Collapsed;
        PlaybackProxyButton.Visibility = IsProxyFailure(issue) ? Visibility.Visible : Visibility.Collapsed;
        UpdateOriginalRetry();
        RefreshDiagnostics();
    }

    private static PlaybackFailure ResolveFailure(ResolveException error, string stage = "source.resolution") =>
        RecoveryEngine.ToFailure(error, stage);

    private static PlaybackFailure UnexpectedFailure(Exception error, string stage) =>
        new("UNEXPECTED_ERROR", stage, error.GetType().Name,
            $"Неожиданная ошибка. Тип исключения: {error.GetType().Name}.",
            "Проверьте компоненты в разделе «Диагностика» и скопируйте сведения об ошибке.");

    private void SetBusyButtons()
    {
        var busy = _playbackCancellation is not null || _diagnosticCancellation is not null || _queueCancellation is not null;
        MeasureOutputFpsInput.IsEnabled = _playbackCancellation is null && !_closing;
        WatchButton.IsEnabled = !busy && !_closing && !string.IsNullOrWhiteSpace(SourceInput.Text);
        var webSource = Uri.TryCreate(SourceInput.Text.Trim(), UriKind.Absolute, out var uri) &&
            (uri.Scheme is "http" or "https") && !PlayerApplication.IsPublishedMediaSourceUri(uri);
        WatchAdaptiveButton.Visibility = webSource ? Visibility.Visible : Visibility.Collapsed;
        WatchAdaptiveButton.IsEnabled = WatchButton.IsEnabled && webSource;
        CancelButton.IsEnabled = _playbackCancellation is { IsCancellationRequested: false };
        OpenBrowserButton.IsEnabled = PlayerApplication.BrowserUri(SourceInput.Text.Trim()) is not null;
        CancelDiagnosticsButton.IsEnabled = _diagnosticCancellation is { IsCancellationRequested: false };
        RecoverPlaybackButton.IsEnabled = OpenMaintenanceButton.IsEnabled = !busy && !_closing;
        RetryAfterDiagnosticsButton.Visibility = _retrySource is not null && _retrySource == SourceInput.Text.Trim() ?
            Visibility.Visible : Visibility.Collapsed;
        RetryAfterDiagnosticsButton.IsEnabled = !busy && !_closing;
        DiagnoseButton.IsEnabled = UpdateButton.IsEnabled = RestoreYtDlpButton.IsEnabled = !busy && !_closing;
        UpdateOriginalRetry();
        UpdateHistoryButtons();
        UpdateQueueButtons();
        UpdateUpdateButtons();
    }

    private void UpdateOriginalRetry()
    {
        RetryOriginalButton.Visibility = _playbackIssueTerminal && _playbackIssue is { } issue &&
            issue.Code.StartsWith("AI_", StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
        RetryOriginalButton.IsEnabled = WatchButton.IsEnabled;
    }

    private void RefreshHistory()
    {
        var selection = (HistoryList.SelectedItem as HistoryEntry)?.Source;
        var items = _recent.Values.Concat(_state.History)
            .OrderByDescending(item => item.PlayedAt)
            .DistinctBy(item => item.Source)
            .Take(LocalStateStore.HistoryLimit)
            .ToArray();
        HistoryList.ItemsSource = items;
        HistoryList.SelectedItem = items.FirstOrDefault(item => item.Source == selection);
        HistoryHint.Text = !_state.Settings.HistoryEnabled ? "Запись новых событий отключена." :
            items.Length == 0 ? "Пока нет просмотренных видео." :
            _recent.Values.Any(item => PrivateInputs.DurableSource(item.Source) is null)
                ? "Часть сетевых ссылок доступна только до закрытия приложения." : "";
        UpdateContinueCard(items);
        UpdateHistoryButtons();
    }

    private void UpdateHistoryButtons()
    {
        var hasSelection = HistoryList.SelectedItem is HistoryEntry;
        ResumeButton.IsEnabled = hasSelection && _playbackCancellation is null && _diagnosticCancellation is null && !_closing;
        RestartHistoryButton.IsEnabled = ResumeButton.IsEnabled;
        ContinueRecentButton.IsEnabled = RestartRecentButton.IsEnabled =
            _playbackCancellation is null && _diagnosticCancellation is null && !_closing;
        RemoveButton.IsEnabled = hasSelection;
        ClearButton.IsEnabled = HistoryList.Items.Count > 0;
    }

    private void HistorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready)
            UpdateHistoryButtons();
    }

    private void ResumeClicked(object sender, RoutedEventArgs e) => ResumeSelected();

    private void RestartHistoryClicked(object sender, RoutedEventArgs e) => ResumeSelected(restart: true);

    private void HistoryDoubleClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(HistoryList, source) is ListBoxItem)
            ResumeSelected();
    }

    private void ResumeSelected(bool restart = false)
    {
        if (!ResumeButton.IsEnabled || HistoryList.SelectedItem is not HistoryEntry entry)
            return;
        OpenHistoryEntry(entry, restart);
    }

    private async void RemoveClicked(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is not HistoryEntry entry)
            return;
        if (PrivateInputs.DurableSource(entry.Source) is not null
            && await ApplyStateAsync(() => _store.RemoveHistory(entry.Source)) is null)
            return;
        _recent.Remove(entry.Source);
        RefreshHistory();
    }

    private async void ClearClicked(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Удалить все записи истории просмотра?", "Очистка истории",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        if (await ApplyStateAsync(_store.ClearHistory) is not null)
        {
            _recent.Clear();
            RefreshHistory();
        }
    }

    private void BrowsePlayerClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Папка установленного mpv-AnimeJaNai" };
        if (IsPlayerPath(PlayerRootInput.Text))
            dialog.InitialDirectory = PlayerRootInput.Text;
        if (dialog.ShowDialog(this) == true)
            PlayerRootInput.Text = dialog.FolderName;
    }

    private void ProxyModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready)
            ProxyInput.IsEnabled = ProxyModeInput.SelectedIndex == 1;
    }

    private void LoadSettingsFields()
    {
        PlayerRootInput.Text = _state.Settings.PlayerRoot;
        RememberModesInput.IsChecked = _state.RememberModes;
        HistoryEnabledInput.IsChecked = _state.Settings.HistoryEnabled;
        AiTargetInput.SelectedValue = DefaultAiTargetInput.SelectedValue = _state.Settings.AiTarget;
        DefaultModeInput.SelectedValue = _state.Settings.Mode;
        DefaultQualityInput.SelectedValue = QualityInput.SelectedValue = _state.Settings.Quality;
        ProxyModeInput.SelectedIndex = _state.Settings.Proxy is null ? 0 : 1;
        ProxyInput.Text = _state.Settings.Proxy ?? "";
        AudioLanguageInput.Text = _state.Settings.PreferredAudioLanguage ?? "";
        SubtitleLanguageInput.Text = _state.Settings.PreferredSubtitleLanguage ?? "";
        PreferredSubtitlesInput.IsChecked = _state.Settings.SubtitlesEnabled;
        ChooseModeForSource();
        RefreshHistory();
    }

    private async void SaveSettingsClicked(object sender, RoutedEventArgs e)
    {
        var root = PlayerRootInput.Text.Trim();
        if (!IsPlayerPath(root))
        {
            WindowStatus.Text = "Укажите полный путь к локальной папке mpv-AnimeJaNai.";
            return;
        }
        string? proxy = null;
        if (ProxyModeInput.SelectedIndex == 1 && !PrivateInputs.TryProxy(ProxyInput.Text, out proxy))
        {
            WindowStatus.Text = "Укажите адрес HTTP-прокси без логина, пароля и дополнительных параметров.";
            return;
        }
        if (!TryLanguage(AudioLanguageInput.Text, out var audioLanguage) ||
            !TryLanguage(SubtitleLanguageInput.Text, out var subtitleLanguage))
        {
            WindowStatus.Text = "Укажите код языка, например ru или en, либо оставьте поле пустым.";
            return;
        }

        var settings = new PlayerSettings(root,
            DefaultModeInput.SelectedValue is PlaybackMode mode ? mode : PlaybackMode.Auto,
            DefaultQualityInput.SelectedValue is VideoQuality quality ? quality : VideoQuality.Auto,
            HistoryEnabledInput.IsChecked == true, proxy, audioLanguage, subtitleLanguage, PreferredSubtitlesInput.IsChecked,
            DefaultAiTargetInput.SelectedValue is AiTargetResolution target ? target : AiTargetResolution.Maximum);
        var rememberModes = RememberModesInput.IsChecked == true;
        SaveSettingsButton.IsEnabled = false;
        try
        {
            if (await ApplyStateAsync(() => _store.SaveSettings(settings, rememberModes)) is not null)
            {
                AiTargetInput.SelectedValue = settings.AiTarget;
                QualityInput.SelectedValue = settings.Quality;
                if (!_explicitMode)
                    ChooseModeForSource();
                WindowStatus.Text = "Настройки сохранены.";
            }
        }
        finally
        {
            SaveSettingsButton.IsEnabled = true;
        }
    }

    private static bool IsPlayerPath(string path) => Path.IsPathFullyQualified(path) &&
        !path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith("//", StringComparison.Ordinal) &&
        !path.Any(char.IsControl);

    private Task<LauncherState?> ApplyStateAsync(Func<LauncherState> operation)
    {
        var next = ReadOrWriteStateAsync(_stateWork, operation);
        _stateWork = next;
        return next;
    }

    private async Task<LauncherState?> ReadOrWriteStateAsync(Task previous, Func<LauncherState> operation)
    {
        await previous.ConfigureAwait(false);
        try
        {
            var state = await Task.Run(operation).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                _state = state;
                RefreshHistory();
            });
            return state;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            await Dispatcher.InvokeAsync(() => WindowStatus.Text = "Не удалось прочитать или сохранить локальные данные. Откройте «Диагностика и восстановление».");
            return null;
        }
    }

    private void DiagnoseClicked(object sender, RoutedEventArgs e) => _diagnosticWork = RunDiagnosticsAsync(DependencyAction.Check);

    private void UpdateClicked(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this,
                "Скачать обновление yt-dlp из официального источника, проверить целостность и сохранить предыдущую версию?",
                "Обновление yt-dlp", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            _diagnosticWork = RunDiagnosticsAsync(DependencyAction.Update);
    }

    private void RestoreYtDlpClicked(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Восстановить предыдущую версию yt-dlp из резервной копии?",
                "Откат yt-dlp", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            _diagnosticWork = RunDiagnosticsAsync(DependencyAction.Restore);
    }

    private async Task RunDiagnosticsAsync(DependencyAction action)
    {
        if (_diagnosticCancellation is not null || _playbackCancellation is not null || _closing)
            return;

        using var cancellation = new CancellationTokenSource();
        _diagnosticCancellation = cancellation;
        SetBusyButtons();
        var settings = _state.Settings;
        _diagnosticItems = [];
        RefreshDiagnostics();
        DiagnosticsStatus.Text = action switch
        {
            DependencyAction.Update => "Проверка и обновление yt-dlp…",
            DependencyAction.Restore => "Восстановление предыдущей версии yt-dlp…",
            _ => "Проверка компонентов…"
        };
        try
        {
            if (action == DependencyAction.Check)
            {
                await DiagnoseAndRepairAsync(cancellation);
                return;
            }
            if (action == DependencyAction.Update)
                await _app.UpdateYtDlpAsync(settings, cancellation.Token);
            if (action == DependencyAction.Restore)
                await _app.RollbackYtDlpAsync(cancellation.Token);
            _diagnosticItems = await _app.DiagnoseAsync(settings, cancellation.Token);
            DiagnosticsStatus.Text = action switch
            {
                DependencyAction.Update => "Обновление yt-dlp завершено.",
                DependencyAction.Restore => "Предыдущая версия yt-dlp восстановлена.",
                _ => "Проверка завершена."
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            DiagnosticsStatus.Text = "Проверка отменена.";
        }
        catch (ResolveException error)
        {
            _lastError = DiagnosticPrivacy.Clean(ResolveFailure(error, "Диагностика компонентов"));
            DiagnosticsStatus.Text = _lastError.Detail;
        }
        catch (PlaybackFailureException error)
        {
            _lastError = DiagnosticPrivacy.Clean(error.Failure);
            DiagnosticsStatus.Text = _lastError.Detail;
        }
        catch (Exception error)
        {
            _lastError = DiagnosticPrivacy.Clean(UnexpectedFailure(error, "Диагностика компонентов"));
            DiagnosticsStatus.Text = _lastError.Detail;
        }
        finally
        {
            _diagnosticCancellation = null;
            RefreshDiagnostics();
            SetBusyButtons();
        }
    }

    private void RefreshDiagnostics()
    {
        DiagnosticList.ItemsSource = DiagnosticPrivacy.Items(_diagnosticItems, _lastError);
        ExportButton.IsEnabled = DiagnosticList.Items.Count > 0;
        CopyLastIssueButton.IsEnabled = _lastError is not null;
        DiagnosticProxyButton.Visibility = IsProxyFailure(_lastError) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ExportClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Экспорт обезличенного отчёта",
            FileName = "ultimate-ai-diagnostics.json",
            Filter = "Отчёт JSON|*.json",
            DefaultExt = ".json",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            await File.WriteAllTextAsync(dialog.FileName, DiagnosticPrivacy.Report(_diagnosticItems, _lastError));
            DiagnosticsStatus.Text = "Обезличенный отчёт сохранён.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DiagnosticsStatus.Text = "Не удалось сохранить отчёт.";
        }
    }

    private enum DependencyAction { Check, Update, Restore }

    private sealed class PlaybackProgress(Dispatcher dispatcher, Action<PlaybackUpdate> update) : IProgress<PlaybackUpdate>
    {
        public void Report(PlaybackUpdate value) =>
            dispatcher.InvokeAsync(() => update(value), DispatcherPriority.Normal);
    }

    private sealed record Choice<T>(T Value, string Label);

    private sealed class PlaybackVisit(string source, double initialPosition, bool rememberChoice, PlaybackMode mode, QueueEpisode? episode)
    {
        public string Source { get; } = source;
        public string? DurableSource { get; } = PrivateInputs.DurableSource(source);
        public bool RememberChoice { get; } = rememberChoice;
        public PlaybackMode Mode { get; } = mode;
        public Guid? QueueId { get; } = episode?.Id;
        public string? EpisodeLabel { get; } = QueueEpisode.EpisodeLabel(episode?.Series, episode?.SeasonNumber, episode?.EpisodeNumber);
        public string Title { get; set; } = episode?.Title ?? PrivateInputs.DisplayTitle(null, source);
        public double Position { get; set; } = initialPosition;
        public double SavedPosition { get; set; }
        public double? Duration { get; set; } = episode?.DurationSeconds;
        public double? SavedDuration { get; set; }
        public DateTimeOffset? PlayedAt { get; set; }
        public bool Started { get; set; }
        public bool Completed { get; set; }
    }
}
