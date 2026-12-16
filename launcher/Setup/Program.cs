using UltimateAiPlayer.Core;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace UltimateAiPlayer.Setup;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        var app = new Application();
        app.Run(new SetupWindow());
    }
}

internal sealed class SetupWindow : Window
{
    private static readonly Brush BackgroundColor = BrushOf("#10131B");
    private static readonly Brush Panel = BrushOf("#191E2B");
    private static readonly Brush Ink = BrushOf("#F6F8FF");
    private static readonly Brush Soft = BrushOf("#BBC6DB");
    private static readonly Brush Accent = BrushOf("#64E1C0");
    private readonly Deployment deployment = new();
    private readonly TextBox folder = new();
    private readonly TextBlock heading = Text(32, Ink, bold: true);
    private readonly TextBlock intro = Text(15, Soft);
    private readonly TextBlock folderLabel = Text(14, Ink, bold: true);
    private readonly TextBlock summary = Text(14, Soft);
    private readonly TextBlock components = Text(13, Soft);
    private readonly TextBlock hardware = Text(13, Soft);
    private readonly TextBlock status = Text(14, Ink);
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 100, Height = 7, Foreground = Accent, Background = Panel };
    private readonly CheckBox ai = new() { Foreground = Ink, Margin = new Thickness(0, 12, 0, 0) };
    private readonly Button browse = MakeButton("Browse");
    private readonly Button install = MakeButton("Install");
    private readonly Button cancel = MakeButton("Cancel");
    private readonly Button launch = MakeButton("Launch");
    private readonly Button remove = MakeButton("Uninstall");
    private readonly Button confirmRemove = MakeButton("ConfirmUninstall");
    private readonly ComboBox language = new() { ItemsSource = new[] { "Русский", "English" }, MinWidth = 106 };
    private CancellationTokenSource? operation;
    private HardwareInfo? hardwareInfo;
    private string? ready;
    private bool attempted;
    private bool askingToRemove;
    private bool ru;

    public SetupWindow()
    {
        Title = "Ultimate AI Player";
        Width = 740;
        Height = 695;
        MinWidth = 610;
        MinHeight = 610;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = BackgroundColor;
        Foreground = Ink;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 14;
        UseLayoutRounding = true;
        folder.Text = deployment.MaintenanceRoot ?? Deployment.DefaultRoot;
        folder.IsReadOnly = deployment.MaintenanceRoot is not null;
        folder.MinHeight = 38;
        folder.Padding = new Thickness(12, 7, 8, 7);
        folder.VerticalContentAlignment = VerticalAlignment.Center;
        folder.Foreground = Ink;
        folder.Background = BackgroundColor;
        folder.BorderBrush = BrushOf("#596580");
        folder.CaretBrush = Accent;
        AutomationProperties.SetAutomationId(folder, "InstallFolder");
        AutomationProperties.SetAutomationId(language, "SetupLanguage");
        AutomationProperties.SetAutomationId(status, "SetupStatus");
        AutomationProperties.SetAutomationId(ai, "IncludeAI");

        var body = new StackPanel { Margin = new Thickness(33, 26, 33, 24) };
        var header = new DockPanel { LastChildFill = true };
        language.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(language, Dock.Right);
        header.Children.Add(language);
        var product = Text(16, Accent, bold: true);
        product.Text = "Ultimate AI Player  " + Deployment.Version;
        product.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(product);
        body.Children.Add(header);
        heading.Margin = new Thickness(0, 14, 0, 5);
        body.Children.Add(heading);
        intro.Margin = new Thickness(0, 0, 0, 17);
        body.Children.Add(intro);

        var card = new StackPanel();
        body.Children.Add(new Border
        {
            Background = Panel, CornerRadius = new CornerRadius(14), Padding = new Thickness(18), Child = card
        });
        card.Children.Add(folderLabel);
        var pathRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 8, 0, 9) };
        DockPanel.SetDock(browse, Dock.Right);
        browse.Margin = new Thickness(8, 0, 0, 0);
        browse.Visibility = folder.IsReadOnly ? Visibility.Collapsed : Visibility.Visible;
        pathRow.Children.Add(browse);
        pathRow.Children.Add(folder);
        card.Children.Add(pathRow);
        card.Children.Add(summary);
        card.Children.Add(components);
        card.Children.Add(ai);
        hardware.Margin = new Thickness(0, 10, 0, 0);
        card.Children.Add(hardware);

        progress.Margin = new Thickness(0, 19, 0, 10);
        body.Children.Add(progress);
        status.MinHeight = 38;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        body.Children.Add(status);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var button in new[] { remove, cancel, install, confirmRemove, launch })
        {
            button.Margin = new Thickness(8, 0, 0, 8);
            actions.Children.Add(button);
        }
        body.Children.Add(actions);
        install.Background = launch.Background = Accent;
        install.Foreground = launch.Foreground = BackgroundColor;
        install.IsDefault = true;
        launch.Visibility = cancel.Visibility = confirmRemove.Visibility = Visibility.Collapsed;
        remove.Visibility = deployment.CanRemove ? Visibility.Visible : Visibility.Collapsed;
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body };

        language.SelectionChanged += (_, _) => { ru = language.SelectedIndex == 0; Translate(); };
        folder.TextChanged += (_, _) => UpdatePlan();
        ai.Checked += (_, _) => UpdatePlan();
        ai.Unchecked += (_, _) => UpdatePlan();
        browse.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = L("Installation folder", "Папка установки") };
            if (dialog.ShowDialog(this) == true)
                folder.Text = dialog.FolderName;
        };
        install.Click += InstallAsync;
        cancel.Click += (_, _) =>
        {
            if (!askingToRemove)
            {
                operation?.Cancel();
                return;
            }
            askingToRemove = false;
            confirmRemove.Visibility = Visibility.Collapsed;
            SetBusy(false);
            status.Text = L("Removal cancelled.", "Удаление отменено.");
        };
        launch.Click += (_, _) => StartPlayer();
        remove.Click += (_, _) =>
        {
            askingToRemove = true;
            SetBusy(true);
            confirmRemove.Visibility = Visibility.Visible;
            status.Text = L("Remove the app and its shortcuts? Settings and history will be kept.",
                "Удалить приложение и ярлыки? Настройки и история сохранятся.");
            confirmRemove.Focus();
        };
        confirmRemove.Click += RemoveAsync;
        Closing += (_, args) =>
        {
            if (operation is not null) { args.Cancel = true; if (cancel.IsEnabled) operation.Cancel(); }
        };
        Closed += (_, _) => deployment.Dispose();
        language.SelectedIndex = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? 0 : 1;
        Loaded += async (_, _) =>
        {
            hardwareInfo = await Hardware.DetectAsync(CancellationToken.None, new System.Windows.Interop.WindowInteropHelper(this).Handle);
            if (!attempted && ai.IsChecked == false && hardwareInfo.Nvidia)
                ai.IsChecked = true;
            UpdatePlan();
        };
    }

    private string L(string english, string russian) => ru ? russian : english;

    private void Translate()
    {
        heading.Text = deployment.HasPayload ? L("Install Ultimate AI Player", "Установить Ultimate AI Player") :
            L("Repair or remove", "Восстановление и удаление");
        intro.Text = L("Set up the player and download the missing components for this Windows account.",
            "Установите плеер и скачайте недостающие компоненты для своей учётной записи Windows.");
        folderLabel.Text = L("Installation folder", "Папка установки");
        AutomationProperties.SetName(folder, folderLabel.Text);
        browse.Content = L("Browse…", "Обзор…");
        ai.Content = L("Download AI models for the portable player and run a short test",
            "Скачать AI-модели для переносного плеера и выполнить короткий тест");
        cancel.Content = L("Cancel", "Отмена");
        launch.Content = L("Open player", "Открыть плеер");
        remove.Content = L("Uninstall", "Удалить");
        confirmRemove.Content = L("Confirm uninstall", "Подтвердить удаление");
        install.Content = ready is not null ? L("Check again", "Проверить снова") :
            attempted ? L("Retry / resume", "Повторить / продолжить") :
            deployment.HasPayload ? L("Install", "Установить") : L("Repair components", "Восстановить компоненты");
        if (!attempted)
            status.Text = L("An internet connection is needed for missing components.", "Для загрузки недостающих компонентов нужен интернет.");
        UpdatePlan();
    }

    private void UpdatePlan()
    {
        if (operation is not null)
            return;
        try
        {
            var plan = deployment.Plan(ai.IsChecked == true);
            var bytes = deployment.Remaining(plan);
            var systemFree = Deployment.Free(UltimateAiPlayer.Core.ManagedSetup.Tools);
            summary.Text = L($"Download {Size(bytes)}  ·  Free space {Size(Deployment.Free(folder.Text))}  ·  Components drive {Size(systemFree)}",
                $"Загрузка {Size(bytes)}  ·  Свободно {Size(Deployment.Free(folder.Text))}  ·  Диск компонентов {Size(systemFree)}");
            components.Text = plan.Missing.Count == 0
                ? L("Required components found.", "Необходимые компоненты найдены.")
                : L("Missing components · ", "Недостающие компоненты · ") + string.Join(", ", plan.Missing.Select(asset => asset.Label));
            install.IsEnabled = true;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            summary.Text = L("Choose a local installation folder.", "Выберите папку установки на локальном диске.");
            components.Text = "";
            install.IsEnabled = false;
        }
        hardware.Text = hardwareInfo is null ? L("Checking hardware…", "Проверяем оборудование…") :
            L($"CPU {hardwareInfo.Cpu}  ·  RAM {hardwareInfo.Memory}  ·  Display {hardwareInfo.Display}\nGPU / driver {hardwareInfo.Gpu}",
              $"ЦП {hardwareInfo.Cpu}  ·  ОЗУ {hardwareInfo.Memory}  ·  Экран {hardwareInfo.Display}\nГрафика / драйвер {hardwareInfo.Gpu}");
    }

    private void SetBusy(bool busy)
    {
        folder.IsEnabled = browse.IsEnabled = ai.IsEnabled = language.IsEnabled = install.IsEnabled = remove.IsEnabled = !busy;
        cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        cancel.IsEnabled = busy;
        launch.Visibility = !busy && ready is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void InstallAsync(object sender, RoutedEventArgs args)
    {
        if (operation is not null)
            return;
        var installFolder = folder.Text;
        var includeAi = ai.IsChecked == true;
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        ready = null;
        attempted = true;
        SetBusy(true);
        progress.Value = 0;
        status.Text = L("Preparing setup…", "Подготавливаем установку…");
        AutomationProperties.SetHelpText(status, "");
        try
        {
            var reporter = new Progress<SetupProgress>(ShowProgress);
            var result = await Task.Run(() => deployment.InstallAsync(installFolder, includeAi, reporter, cancellation.Token));
            ready = result.Executable;
            progress.IsIndeterminate = false;
            progress.Value = 100;
            status.Text = !result.MaintenanceReady
                ? L("Ready. Close any other setup windows and retry to restore shortcuts and maintenance.",
                    "Готово. Закройте другие окна установщика и повторите запуск, чтобы восстановить ярлыки и обслуживание.")
                : result.FastEnough == true
                ? L($"Ready. CinemaBalanced passed the short test ({result.Fps:0.0} input fps).",
                    $"Готово. CinemaBalanced прошёл короткий тест ({result.Fps:0.0} входных кадров/с).")
                : includeAi && result.FastEnough == false
                ? L("Ready. The short AI check did not pass. Original is available for playback.",
                    "Готово. Короткая проверка AI не пройдена. Можно смотреть в режиме «Оригинал».")
                : L("Ready. Open the player to watch a file or a supported link.",
                    "Готово. Откройте плеер, чтобы посмотреть файл или видео по поддерживаемой ссылке.");
        }
        catch (OperationCanceledException)
        {
            status.Text = L("Cancelled. Retry to continue from the downloaded bytes.", "Отменено. Повторите попытку, чтобы продолжить загрузку.");
        }
        catch (SetupFailure error)
        {
            status.Text = ru ? error.Russian : error.Message;
            AutomationProperties.SetHelpText(status, error.Data["detail"] as string ?? error.Message);
        }
        catch (HttpRequestException error)
        {
            status.Text = L("Could not reach an official download server. Check your internet connection and retry.",
                "Нет соединения с официальным сервером. Проверьте интернет и повторите попытку.");
            AutomationProperties.SetHelpText(status, error.HttpRequestError.ToString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or
                                      Win32Exception or System.Runtime.InteropServices.COMException)
        {
            status.Text = L("Setup could not finish. Check disk space, folder permissions and close any running player.",
                "Установка прервана. Проверьте место на диске и доступ к папке, закройте плеер и повторите.");
            var reason = error.InnerException ?? error;
            AutomationProperties.SetHelpText(status, $"{reason.GetType().Name} (0x{reason.HResult:X8})");
        }
        finally
        {
            operation = null;
            progress.IsIndeterminate = false;
            SetBusy(false);
            Translate();
        }
    }

    private void ShowProgress(SetupProgress item)
    {
        if (operation is null)
            return;
        cancel.IsEnabled = item.Phase is not "commit";
        progress.IsIndeterminate = item.Total == 0;
        progress.Value = item.Total > 0 ? 100.0 * item.Received / item.Total : 0;
        status.Text = item.Phase switch
        {
            "verify" => L("Verifying installer SHA-256…", "Проверяем SHA-256 установочного пакета…"),
            "download" => L($"Downloading {item.Component}  ·  {Size(item.Received)} / {Size(item.Total)}",
                $"Загружаем {item.Component}  ·  {Size(item.Received)} / {Size(item.Total)}"),
            "extract" => L($"Installing {item.Component}…", $"Устанавливаем {item.Component}…"),
            "commit" => L("Applying the installation transaction…", "Сохраняем изменения установки…"),
            "benchmark" => L("Measuring CinemaBalanced with a local sample…", "Измеряем CinemaBalanced на локальном образце…"),
            _ => ""
        };
    }

    private async void RemoveAsync(object sender, RoutedEventArgs args)
    {
        if (!askingToRemove || operation is not null)
            return;
        askingToRemove = false;
        confirmRemove.Visibility = Visibility.Collapsed;
        using var removing = new CancellationTokenSource();
        operation = removing;
        attempted = true;
        SetBusy(true);
        cancel.IsEnabled = false;
        try
        {
            await Task.Run(deployment.UninstallAsync);
            ready = null;
            status.Text = L("Application removed. Your personal data is still available.",
                "Приложение удалено. Ваши данные сохранены.");
            remove.Visibility = Visibility.Collapsed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or System.Runtime.InteropServices.COMException)
        {
            status.Text = error is SetupFailure detail ? ru ? detail.Russian : detail.Message :
                L("Removal stopped. Close the player and check folder permissions.", "Удаление остановлено. Закройте плеер и проверьте доступ к папке.");
        }
        finally
        {
            operation = null;
            SetBusy(false);
        }
    }

    private void StartPlayer()
    {
        if (ready is null) return;
        try
        {
            Process.Start(new ProcessStartInfo(ready) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(ready)! });
            Close();
        }
        catch (Win32Exception)
        {
            status.Text = L("Windows could not open the player. Try the Start menu shortcut.",
                "Windows не удалось открыть плеер. Попробуйте ярлык в меню «Пуск».");
        }
    }

    private string Size(long bytes) => $"{bytes / 1048576.0:0.#} {(ru ? "МиБ" : "MiB")}";
    private static Brush BrushOf(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;

    private static TextBlock Text(int size, Brush color, bool bold = false) =>
        new() { FontSize = size, Foreground = color, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap };

    private static Button MakeButton(string id)
    {
        var button = new Button { MinWidth = 92, Padding = new Thickness(14, 8, 14, 8), MinHeight = 37,
            Background = BrushOf("#273146"), Foreground = Ink, BorderBrush = BrushOf("#596580") };
        AutomationProperties.SetAutomationId(button, id);
        return button;
    }
}
