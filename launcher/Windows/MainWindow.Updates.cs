using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using UltimateAiPlayer.Updates;

namespace UltimateAiPlayer.Windows;

public partial class MainWindow
{
    private readonly UpdateService _updates = new();
    private UpdateCatalog? _updateCatalog;
    private AvailableUpdate? _availableUpdate;
    private PreparedUpdate? _preparedUpdate;
    private CancellationTokenSource? _updateCancellation;
    private Task _updateWork = Task.CompletedTask;
    private bool _updateWorkerStarted;
    private bool _handedPreparedUpdate;

    private async Task CheckUpdatesAsync()
    {
        await RunUpdateAsync("Проверка обновлений…", async token =>
        {
            _updateCatalog = await _updates.CheckAsync(token);
            ShowSelectedChannel();
        });
    }

    private void CheckUpdateClicked(object sender, RoutedEventArgs e) => _updateWork = CheckUpdatesAsync();

    private void UpdateChannelChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready)
            return;
        ShowSelectedChannel();
        UpdateUpdateButtons();
    }

    private void ShowSelectedChannel()
    {
        var testChannel = TestChannelInput.IsChecked == true;
        var release = testChannel ? _updateCatalog?.LatestTest : _updateCatalog?.LatestStable;
        var notice = testChannel ? _updateCatalog?.TestStatus : _updateCatalog?.StableStatus;
        _availableUpdate = release is not null && _updates.IsNewer(release) ? release : null;
        UpdateNotes.Text = release is not null ? CleanUpdateNotes(release.Notes) : "";
        DisplayUpdateVersions();
        UpdateStatus.Text = _updateCatalog is null ? "Нажмите «Проверить обновления»." :
            _availableUpdate is null ? notice ?? "Более новых выпусков в выбранном канале нет." :
            _updates.CanVerify ? "Обновление доступно. Выберите скачивание." :
            "Обновление найдено. Установка в приложении доступна после настройки ключа подписи релизов.";
        if (_availableUpdate is not null && notice is not null)
            UpdateStatus.Text += "\n" + notice;
    }

    private void DownloadUpdateClicked(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is not { } update)
            return;
        _updateWork = RunUpdateAsync("Скачивание и проверка подписи…", async token =>
        {
            var progress = new TransferProgress(Dispatcher, value => ShowTransfer(value, token));
            _preparedUpdate = await _updates.DownloadAsync(update, progress, token);
            UpdateStatus.Text = $"Версия {_preparedUpdate.Version} прошла проверку и готова к установке.";
        });
    }

    private void LocalUpdateClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите ZIP с подписанным файлом .release.json рядом",
            Filter = "ZIP-пакет (*.zip)|*.zip",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
            return;
        _updateWork = RunUpdateAsync("Проверка локального ZIP и подписи…", async token =>
        {
            _preparedUpdate = await _updates.VerifyLocalAsync(dialog.FileName, token);
            UpdateStatus.Text = $"Версия {_preparedUpdate.Version} прошла проверку и готова к установке.";
        });
    }

    private void CancelUpdateClicked(object sender, RoutedEventArgs e)
    {
        if (_updateCancellation is { } cancellation)
            cancellation.Cancel();
        else if (_preparedUpdate is not null)
        {
            DiscardPreparedUpdate();
            UpdateStatus.Text = "Подготовка обновления отменена.";
        }
        UpdateUpdateButtons();
    }

    private void DisplayUpdateVersions()
    {
        UpdateVersions.Text = $"Текущая версия {_updates.CurrentVersion}" +
            (_updateCatalog?.LatestStable is { } stable ? $"\nПоследняя стабильная версия {stable.Version}" : "") +
            (TestChannelInput.IsChecked == true && _updateCatalog?.LatestTest is { } test
                ? $"\nПоследняя тестовая версия {test.Version}" : "");
    }

    private void DisplayLastUpdateResult()
    {
        var status = DiagnosticPrivacy.SafeText(_updates.LastUpdateStatus, "");
        UpdateLastOutcome.Text = status;
        UpdateLastOutcome.Visibility = status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DiscardPreparedUpdate()
    {
        if (_preparedUpdate is not { } prepared)
            return;
        _preparedUpdate = null;
        _updates.Discard(prepared);
    }

    private async Task RunUpdateAsync(string status, Func<CancellationToken, Task> operation)
    {
        if (_updateCancellation is not null || _closing || _updateWorkerStarted)
            return;
        using var cancellation = new CancellationTokenSource();
        _updateCancellation = cancellation;
        DisplayUpdateVersions();
        UpdateStatus.Text = status;
        UpdateTransferText.Text = "";
        UpdateProgressBar.Visibility = Visibility.Collapsed;
        UpdateUpdateButtons();
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            UpdateStatus.Text = "Операция отменена.";
        }
        catch (UpdateException error)
        {
            UpdateStatus.Text = DiagnosticPrivacy.SafeText(error.Message, "Не удалось проверить или подготовить обновление.");
        }
        catch (Exception)
        {
            UpdateStatus.Text = "Не удалось проверить или подготовить обновление.";
        }
        finally
        {
            _updateCancellation = null;
            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateTransferText.Text = "";
            UpdateUpdateButtons();
        }
    }

    private void ShowTransfer(UpdateProgress progress, CancellationToken token)
    {
        if (_updateCancellation?.Token != token || token.IsCancellationRequested)
            return;
        UpdateProgressBar.Visibility = Visibility.Visible;
        UpdateProgressBar.IsIndeterminate = progress.Total <= 0;
        if (progress.Total > 0)
            UpdateProgressBar.Value = Math.Clamp(100.0 * progress.Received / progress.Total, 0, 100);
        var received = (progress.Received / 1048576.0).ToString("0.0", CultureInfo.CurrentCulture);
        var total = (progress.Total / 1048576.0).ToString("0.0", CultureInfo.CurrentCulture);
        UpdateTransferText.Text = progress.Total > 0 ? $"Получено {received} из {total} МБ" : $"Получено {received} МБ";
    }

    private void InstallUpdateClicked(object sender, RoutedEventArgs e)
    {
        if (_preparedUpdate is { } package)
            ConfirmUpdate($"Установить версию {package.Version} и перезапустить приложение?",
                () => _updates.StartInstall(package), usesPrepared: true);
    }

    private void RollbackUpdateClicked(object sender, RoutedEventArgs e) =>
        ConfirmUpdate("Вернуть предыдущую установленную версию и перезапустить приложение?", _updates.StartRollback);

    private void ConfirmUpdate(string question, Action start, bool usesPrepared = false)
    {
        if (_playbackCancellation is not null || _updateCancellation is not null ||
            _queueCancellation is not null || _diagnosticCancellation is not null || _closing || _updateWorkerStarted)
            return;
        if (MessageBox.Show(this, question, "Обновление Ultimate AI Player",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            start();
            _updateWorkerStarted = true;
            _handedPreparedUpdate = usesPrepared;
            Close();
        }
        catch (UpdateException error)
        {
            UpdateStatus.Text = DiagnosticPrivacy.SafeText(error.Message, "Не удалось запустить обновление.");
        }
        catch (Exception)
        {
            UpdateStatus.Text = "Не удалось запустить обновление.";
        }
    }

    private void UpdateUpdateButtons()
    {
        if (!_ready)
            return;
        var idle = !_closing && !_updateWorkerStarted && _updateCancellation is null;
        var canRestart = idle && _playbackCancellation is null && _queueCancellation is null && _diagnosticCancellation is null;
        CheckUpdateButton.IsEnabled = TestChannelInput.IsEnabled = idle;
        CancelUpdateButton.IsEnabled = _updateCancellation is { IsCancellationRequested: false } ||
            idle && _preparedUpdate is not null;
        DownloadUpdateButton.IsEnabled = idle && _updates.CanVerify && _availableUpdate is not null && _preparedUpdate is null;
        LocalUpdateButton.IsEnabled = idle && _updates.CanVerify && _preparedUpdate is null;
        LocalUpdateButton.ToolTip = !_updates.CanVerify ? "Требуется ключ подписи релизов." : null;
        InstallUpdateButton.IsEnabled = canRestart && _preparedUpdate is not null;
        RollbackUpdateButton.IsEnabled = canRestart && _updates.CanRollback;
        InstallUpdateButton.ToolTip = !canRestart ? "Дождитесь завершения текущего воспроизведения или анализа." : null;
    }

    private static string CleanUpdateNotes(string text) =>
        string.Join(Environment.NewLine, text.Split('\n').Take(80).Select(line => DiagnosticPrivacy.SafeText(line, "")));

    private sealed class TransferProgress(Dispatcher dispatcher, Action<UpdateProgress> report) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value) => dispatcher.InvokeAsync(() => report(value), DispatcherPriority.Background);
    }
}
