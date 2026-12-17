using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Interop;
using UltimateAiPlayer.App;
using UltimateAiPlayer.Core;
using UltimateAiPlayer.Maintenance;

namespace UltimateAiPlayer.Windows;

public partial class MainWindow
{
    private bool _componentRepairAttempted;
    private string? _retrySource;
    private double _retryPosition;
    private QueueEpisode? _retryEpisode;
    private bool _retryChooseStream;

    private void RecoverPlaybackClicked(object sender, RoutedEventArgs e)
    {
        Navigation.SelectedItem = DiagnosticsTab;
        _diagnosticWork = RunDiagnosticsAsync(DependencyAction.Check);
    }

    private void CancelDiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        _diagnosticCancellation?.Cancel();
        SetBusyButtons();
    }

    private static bool IsProxyFailure(PlaybackFailure? issue) =>
        issue?.Code is "RESOLVE_SYSTEMPROXY" or "RESOLVE_MANUALPROXY" or
            "RESOLVE_DNSNOTFOUND" or "RESOLVE_DNSTIMEOUT" or "RESOLVE_DNSTEMPORARY" or
            "COMPONENT_REPAIR_PROXY" or "AI_COMPONENT_REPAIR_PROXY";

    private void OpenProxySettingsClicked(object sender, RoutedEventArgs e)
    {
        Navigation.SelectedItem = SettingsTab;
        ProxyModeInput.Focus();
        ProxyModeInput.BringIntoView();
    }

    private void RetryAfterDiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        if (_retrySource is null || SourceInput.Text.Trim() != _retrySource)
            return;
        Navigation.SelectedItem = HomeTab;
        _playbackWork = PlayAsync(_retryPosition, _retryEpisode, _retryChooseStream);
    }

    // One repair per explicit playback request, shared by playlist inspection,
    // episode starts and queue advancement. The network engine owns network retries.
    private async Task<T> WithComponentRepairAsync<T>(Func<Task<T>> play, PlayerSettings settings,
        CancellationTokenSource cancellation)
    {
        try { return await play(); }
        catch (Exception error) when (!_componentRepairAttempted && RequiresComponents(error))
        {
            cancellation.Token.ThrowIfCancellationRequested();
            _componentRepairAttempted = true;
            var cause = error is PlaybackFailureException playerError ? playerError.Failure : ResolveFailure((ResolveException)error);
            PlaybackStatus.Text = "Проверяем компоненты для воспроизведения…";
            CancelButton.Content = "Отменить восстановление";
            var progress = new Progress<string>(message =>
            {
                if (ReferenceEquals(_playbackCancellation, cancellation) && !cancellation.IsCancellationRequested)
                    PlaybackStatus.Text = DiagnosticPrivacy.SafeText(message, "Проверяем компоненты…");
            });
            var aiFailure = cause.Code == "AI_MANAGED_COMPONENTS";
            ComponentRepairResult repair;
            try { repair = await RepairComponentsAsync(settings, aiFailure, progress, cancellation.Token); }
            catch (PlaybackFailureException repairError) when (aiFailure)
            {
                // Keep the exact repair action (proxy, access, integrity, etc.) and
                // let the user explicitly retry this video in Original mode.
                throw new PlaybackFailureException(repairError.Failure with { Code = "AI_" + repairError.Failure.Code });
            }
            cancellation.Token.ThrowIfCancellationRequested();
            if (!repair.Changed)
                throw new PlaybackFailureException(cause with { Recommendation = repair.Detail + " " + cause.Recommendation });
        }
        PlaybackStatus.Text = "Повторяем воспроизведение после восстановления компонентов…";
        return await play();
    }

    private static bool RequiresComponents(Exception error) =>
        error is ResolveException { Reason: ResolveError.MissingDependency } ||
        error is PlaybackFailureException { Failure.Code: "RESOLVE_MISSINGDEPENDENCY" or "MPV_COMPONENTS" or "MPV_VERSION" or "MPV_START_FAILED" or "AI_MANAGED_COMPONENTS" };

    private static async Task<ComponentRepairResult> RepairComponentsAsync(PlayerSettings settings, bool includeAi,
        IProgress<string> progress, CancellationToken token)
    {
        try
        {
            return await ComponentMaintenance.RepairAsync(settings, includeAi, progress, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (ComponentRepairException error)
        {
            throw new PlaybackFailureException(new($"COMPONENT_REPAIR_{error.Reason.ToString().ToUpperInvariant()}",
                "components.repair", nameof(ComponentRepairException), error.Detail, error.Recommendation));
        }
        catch (Exception error)
        {
            var detail = error switch
            {
                UnauthorizedAccessException => "Нет доступа к папке управляемого компонента.",
                InvalidDataException => "Проверка целостности компонента не прошла.",
                HttpRequestException { StatusCode: { } status } => $"Сервер компонентов вернул HTTP {(int)status}.",
                HttpRequestException => "Не удалось подключиться к официальному серверу компонентов.",
                OperationCanceledException or TimeoutException => "Истекло время ожидания восстановления.",
                IOException => "Не удалось проверить или заменить файл управляемого компонента.",
                _ => "Не удалось завершить восстановление компонентов."
            };
            throw new PlaybackFailureException(new("COMPONENT_REPAIR_FAILED", "components.repair",
                error.GetType().Name, detail, "Проверьте соединение, свободное место и доступ к файлам. Повторите диагностику."));
        }
    }

    private async Task DiagnoseAndRepairAsync(CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var rows = new List<DiagnosticItem>();
        var source = SourceInput.Text.Trim();
        var monitor = PhysicalDisplay.ForWindow(new WindowInteropHelper(this).Handle);
        void AddRows(IEnumerable<DiagnosticItem> items)
        {
            rows.AddRange(items);
            _diagnosticItems = rows.ToArray();
            RefreshDiagnostics();
        }
        DiagnosticsStatus.Text = "Проверяем конфигурацию…";
        await _stateWork;
        string configuration;
        try { configuration = await Task.Run(() => _store.RepairConfiguration(token), token); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new PlaybackFailureException(new("CONFIGURATION_REPAIR_FAILED", "settings.repair",
                error.GetType().Name, "Не удалось безопасно восстановить файлы настроек.",
                "Закройте другие экземпляры плеера и повторите проверку под своей учётной записью Windows."));
        }
        if (await ApplyStateAsync(_store.Load) is null)
            throw new InvalidDataException("Не удалось прочитать конфигурацию после проверки.");
        token.ThrowIfCancellationRequested();
        LoadSettingsFields();
        // Reloading the queue would discard intentionally session-only episode URLs.
        // Resynchronize a durable-only queue from the checked configuration.
        if (!_queue.Episodes.Any(episode => PrivateInputs.DurableSource(episode.Source) is null))
            LoadQueue();
        AddRows([new("Конфигурация", configuration)]);
        var settings = _state.Settings;
        DiagnosticsStatus.Text = "Проверяем компоненты…";
        var progress = new Progress<string>(message =>
        {
            if (ReferenceEquals(_diagnosticCancellation, cancellation) && !token.IsCancellationRequested)
                DiagnosticsStatus.Text = DiagnosticPrivacy.SafeText(message, "Проверяем компоненты…");
        });
        var repair = await RepairComponentsAsync(settings, true, progress, token);
        AddRows([new("Обслуживание компонентов", repair.Detail)]);
        token.ThrowIfCancellationRequested();
        DiagnosticsStatus.Text = "Проверяем подключение и установленные компоненты…";
        AddRows(await Task.Run(() => _app.DiagnoseAsync(settings, token), token));
        string? sourceFailure = null;
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            DiagnosticsStatus.Text = "Проверяем видеосервер выбранной ссылки…";
            try { AddRows([await _app.CheckSourceAsync(source, settings, token)]); }
            catch (ResolveException error)
            {
                _lastError = DiagnosticPrivacy.Clean(RecoveryEngine.ToFailure(error, "source.diagnostics"));
                sourceFailure = _lastError.Detail;
                AddRows([new("Выбранный видеосервер", sourceFailure)]);
            }
        }
        token.ThrowIfCancellationRequested();
        DiagnosticsStatus.Text = "Проверяем видеокарту и доступность AI-обработки…";
        AddRows(await Task.Run(() => HardwareDiagnostics.DiagnoseAsync(settings.PlayerRoot, monitor, token), token));
        DiagnosticsStatus.Text = sourceFailure ?? "Проверка завершена. Результаты обслуживания, проверки оборудования и сети приведены ниже.";
    }
}
