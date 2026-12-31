using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Volna;

public partial class MainWindow : Window
{
    private readonly string file;
    private readonly string projectId;
    internal string EffectiveId => settings.AppId != "" ? settings.AppId : projectId;
    internal bool SharingEnabled => Sharing.IsChecked == true && EffectiveId != "";
    private readonly WindowsMusic music = new();
    private readonly DiscordBridge bridge;
    private readonly CancellationTokenSource stop = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private Task? worker;
    private CancellationTokenSource? chromeStop;
    private Song? chromeSong;
    private Snapshot lastWindows = Snapshot.Empty;
    private Forms.NotifyIcon? tray;
    private Settings settings;
    private Snapshot snapshot = Snapshot.Empty;
    private Source[] options = [];
    private Link link;
    private bool updating, polling, closing, done;
    private long nextRead;

    public MainWindow() : this(Settings.DefaultPath, "discord-ipc-", Settings.ProjectId) { }

    internal MainWindow(string settingsPath, string pipePrefix, string builtInId)
    {
        file = settingsPath;
        projectId = Settings.ValidId(builtInId) ? builtInId : "";
        settings = Settings.Load(file);
        // Settings written before shared IDs existed were never an explicit override.
        if (projectId != "" && !settings.UseCustomId) settings = settings with { AppId = "" };
        bridge = new DiscordBridge(s => Dispatcher.InvokeAsync(() =>
        {
            link = s;
            ShowStatus();
        }), pipePrefix);
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        Logo.Content = Application.LoadComponent(new Uri("/Volna;component/Logo.xaml", UriKind.Relative));
        FallbackCover.Content = Application.LoadComponent(new Uri("/Volna;component/Cover.xaml", UriKind.Relative));
        DrawWaves();
        RefreshSources();
        EditSettings(EffectiveId == "");
        ShowStatus();
    }

    private void DrawWaves()
    {
        for (int i = 0; i < 16; i++)
        {
            string d = FormattableString.Invariant(
                $"M0,{42 + i * 4} C85,{105 + i} 119,{-38 + i * 5} 228,{20 + i * 3}");
            Waves.Children.Add(new Path
            {
                Data = Geometry.Parse(d),
                Stroke = new LinearGradientBrush(Colors.Transparent, Color.FromArgb(46, 255, 164, 120), 0),
                StrokeThickness = 0.85
            });
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (worker != null) return;
        try
        {
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Открыть Волну", null, (_, _) => Restore());
            menu.Items.Add("Выключить показ", null, (_, _) => Enable(false));
            menu.Items.Add("Выход", null, (_, _) => Close());
            tray = new Forms.NotifyIcon
            {
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
                Text = "Волна • Музыка в Discord",
                ContextMenuStrip = menu,
                Visible = true
            };
            tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Restore(); };
        }
        catch { tray?.Dispose(); tray = null; }
        worker = Task.Run(bridge.RunAsync);
        if (ChromeLink.Installed) StartChrome();
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Tick();
    }

    private async void Tick()
    {
        if (closing) return;
        if (IsVisible) UpdateTime();
        if (polling || Environment.TickCount64 < nextRead) return;
        polling = true;
        var id = settings.SourceId;
        nextRead = Environment.TickCount64 + 1250;
        try
        {
            var result = await Task.Run(() => music.ReadAsync(id == Source.SoundCloud ? "" : id, stop.Token));
            if (!closing && id == settings.SourceId)
            {
                lastWindows = result;
                RefreshPlayback();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { polling = false; }
    }

    private void RefreshPlayback() =>
        Render(ChromeLink.Combine(lastWindows, chromeSong, settings.SourceId, DateTimeOffset.UtcNow, chromeStop != null));

    private void StartChrome()
    {
        if (chromeStop != null) return;
        chromeStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var token = chromeStop.Token;
        _ = Task.Run(() => ChromeLink.ListenAsync(ChromeLink.Pipe, song => Dispatcher.InvokeAsync(() =>
        {
            if (closing || token.IsCancellationRequested) return;
            chromeSong = song;
            RefreshPlayback();
        }), token));
    }

    private void ToggleChromeSetup(object sender, RoutedEventArgs args)
    {
        bool show = ChromePanel.Visibility != Visibility.Visible;
        ChromePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ChromeSetup.Content = show ? "Свернуть инструкцию" : "SoundCloud в Chrome";
        CopyPath.Visibility = Detach.Visibility = ChromeLink.Installed ? Visibility.Visible : Visibility.Collapsed;
        if (show) ChromePanel.BringIntoView();
    }

    private void PrepareChrome(object sender, RoutedEventArgs args)
    {
        Enable(false);
        try
        {
            ChromeLink.Install();
            StartChrome();
            CopyPath.Visibility = Detach.Visibility = Visibility.Visible;
            Players.SelectedItem = options.First(s => s.Id == Source.SoundCloud);
            Process.Start(new ProcessStartInfo(ChromeLink.Folder) { UseShellExecute = true });
        }
        catch { Warn("Не удалось подготовить расширение. Проверь доступ к папке Волны в LocalAppData."); }
    }

    private void CopyChromeFolder(object sender, RoutedEventArgs args)
    {
        try { Clipboard.SetText(ChromeLink.Folder); CopyPath.Content = "Путь скопирован"; }
        catch { Warn("Папка расширения — %LOCALAPPDATA%\\Volna\\Chrome"); }
    }

    private void DetachChrome(object sender, RoutedEventArgs args)
    {
        Enable(false);
        chromeStop?.Cancel();
        chromeStop?.Dispose();
        chromeStop = null;
        chromeSong = null;
        RefreshPlayback();
        try
        {
            ChromeLink.Uninstall();
            CopyPath.Visibility = Detach.Visibility = Visibility.Collapsed;
            Warn("Связь отключена. Расширение можно удалить в chrome://extensions.");
        }
        catch { Warn("Отключи расширение на странице chrome://extensions."); }
    }

    internal void Render(Snapshot result)
    {
        snapshot = result;
        RefreshSources();
        var song = snapshot.Song;
        bool paused = song?.State == Playback.Paused;
        bool strict = settings.SourceId == Source.SoundCloud;
        MusicLabel.Text = song == null ? "Предпросмотр" : paused ? "На паузе" :
            song.IsSoundCloud ? "Слушает SoundCloud" : "Сейчас играет";
        BrowserNote.Text = song?.SourceId == Source.SoundCloud
            ? song.ArtworkUrl != null ? "Chrome подключён · есть ссылка на обложку" : "Chrome подключён · нет ссылки на обложку"
            : strict ? "Жду данные плеера SoundCloud." : "Браузер может передавать названия видео.";
        SongTitle.Text = song == null ? (snapshot.Failed ? "Нет данных" : "Включи музыку")
            : song.Title == "" ? "Без названия" : song.Title;
        SongArtist.Text = song == null ? (snapshot.Failed ? "Проверяю медиасессии Windows…" :
            settings.SourceId == "" ? "Например, в SoundCloud" : "Источник • " + Source.Label(settings.SourceId))
            : song.Artist == "" ? "Исполнитель не указан" : song.Artist;
        SongTitle.ToolTip = SongTitle.Text;
        SongArtist.ToolTip = SongArtist.Text;
        Player.Text = song == null ? "" : song.IsSoundCloud ? "Предпросмотр" : Source.Label(song.SourceId);
        Artwork.ImageSource = song?.Cover;
        FallbackCover.Visibility = song?.Cover == null ? Visibility.Visible : Visibility.Hidden;
        UpdateTime();
        Submit();
    }

    private void UpdateTime()
    {
        var song = snapshot.Song;
        var duration = song?.Duration ?? 0;
        double pos = song?.At(DateTimeOffset.UtcNow) ?? 0;
        Elapsed.Text = duration > 0 ? Format(pos) : "––:––";
        Total.Text = duration > 0 ? Format(duration) : "––:––";
        ProgressFill.Width = duration > 0 ? ProgressLine.ActualWidth * pos / duration : 0;
    }

    private static string Format(double sec) => TimeSpan.FromSeconds(sec).ToString(
        sec < 3600 ? @"mm\:ss" : sec < 86400 ? @"h\:mm\:ss" : @"d\.hh\:mm\:ss", CultureInfo.InvariantCulture);

    private void RefreshSources()
    {
        if (Players.IsDropDownOpen) return;
        var list = new List<Source> { new("", "Автоматически"), new(Source.SoundCloud, "Только SoundCloud") };
        list.AddRange(snapshot.Sources.Where(s => s.Id != Source.SoundCloud));
        if (!list.Any(s => s.Id == settings.SourceId))
            list.Add(new(settings.SourceId, Source.Label(settings.SourceId) + " • неактивен"));
        if (options.SequenceEqual(list) && (Players.SelectedItem as Source)?.Id == settings.SourceId) return;
        updating = true;
        options = list.ToArray();
        Players.ItemsSource = options;
        Players.SelectedItem = options.First(s => s.Id == settings.SourceId);
        updating = false;
    }

    private void SourceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || Players.SelectedItem is not Source selected || selected.Id == settings.SourceId) return;
        if (settings.SourceId == Source.SoundCloud && SharingEnabled) Enable(false);
        settings = settings with { SourceId = selected.Id };
        Persist();
        lastWindows = new(snapshot.Sources, null);
        RefreshPlayback();
        nextRead = 0;
        Tick();
    }

    private void ShareClick(object sender, RoutedEventArgs args) => Enable(Sharing.IsChecked == true);

    private void Enable(bool value)
    {
        if (value && ConnectionPanel.Visibility == Visibility.Visible)
        {
            Sharing.IsChecked = false;
            AppId.Focus();
            Warn(EffectiveId == "" ? "Для показа нужен Application ID с портала Discord."
                : "Сначала сохрани настройки или нажми «Отмена».");
            return;
        }
        Sharing.IsChecked = value;
        link = value ? Link.Connecting : Link.Off;
        Submit();
    }

    private void Submit()
    {
        if (!closing)
            bridge.Update(SharingEnabled ? EffectiveId : "", snapshot.Song);
        ShowStatus();
    }

    private void ShowStatus()
    {
        bool on = SharingEnabled;
        var song = snapshot.Song;
        var (label, color, message) = (!on, EffectiveId, link) switch
        {
            (true, "", _) => ("Нужен ID", "Accent", "Укажи Application ID один раз и включи показ."),
            (true, _, _) => ("Показ выключен", "Dim", "Пока трек виден только здесь."),
            (_, _, Link.Missing) => ("Нет Discord", "Accent", "Запусти Discord для Windows. Подключусь автоматически."),
            (_, _, Link.Rejected) => ("Запрос отклонён", "Accent", "Проверь Application ID и вход в Discord. Повторю попытку."),
            (_, _, Link.Error) => ("Нет связи", "Accent", "Проверь настольный Discord. Повторю попытку."),
            (_, _, Link.Sent) when song?.CanShare == true =>
                ("Подключено", "Green", "Discord принял трек. Видимость зависит от настроек."),
            (_, _, Link.Ready or Link.Sent) when snapshot.Failed =>
                ("Подключено", "Green", "Windows не вернула данные. Показ приостановлен."),
            (_, _, Link.Ready or Link.Sent) when song?.State == Playback.Paused =>
                ("Подключено", "Green", "На паузе. Показ возобновится вместе с музыкой."),
            (_, _, Link.Ready or Link.Sent) when song?.Title == "" =>
                ("Подключено", "Green", "Плеер не передал название. Статус скрыт."),
            (_, _, Link.Ready or Link.Sent) =>
                ("Подключено", "Green", song == null ? "Статус скрыт до начала воспроизведения." : "Обновляю статус…"),
            _ => ("Подключение…", "Accent", "Ищу настольный Discord…")
        };
        StateDot.Fill = (Brush)FindResource(color);
        StateText.Text = label;
        Explanation.Text = message;
        if (tray != null) tray.Text = "Волна • " + label;
    }

    private void EditSettings(bool edit)
    {
        ConnectionPanel.Visibility = edit ? Visibility.Visible : Visibility.Collapsed;
        Options.Visibility = FooterLine.Visibility = edit ? Visibility.Collapsed : Visibility.Visible;
        Notice.HorizontalAlignment = edit ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        EditorActions.Visibility = EffectiveId == "" ? Visibility.Collapsed : Visibility.Visible;
        SetupHeading.Text = EffectiveId == "" ? "Разовая настройка" : "Свой Application ID";
        Forget.Visibility = settings.AppId == "" ? Visibility.Collapsed : Visibility.Visible;
        Forget.Content = projectId == "" ? "Удалить сохранённый ID" : "Вернуть общий ID";
        Warning.Visibility = Visibility.Collapsed;
        AppId.Text = edit ? settings.AppId : "";
    }

    private void EditClick(object sender, RoutedEventArgs e)
    {
        Enable(false);
        EditSettings(true);
        AppId.Focus();
        AppId.SelectAll();
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        string id = AppId.Text.Trim();
        if (!Settings.ValidId(id))
        {
            Warn("Проверь Application ID. В нём должно быть от 17 до 20 цифр.");
            AppId.Focus();
            return;
        }
        ChangeId(id);
    }

    private void PasteClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string value = Clipboard.GetText().Trim();
            if (!Settings.ValidId(value))
            {
                Warn("Скопируй цифры из поля Application ID на портале Discord.");
                return;
            }
            Warning.Visibility = Visibility.Collapsed;
            AppId.Text = value;
            Save.Focus();
        }
        catch { Warn("Вставь Application ID в поле вручную."); }
    }

    private void CancelClick(object sender, RoutedEventArgs e) => EditSettings(false);
    private void ForgetClick(object sender, RoutedEventArgs e) => ChangeId("");

    private void ChangeId(string id)
    {
        Enable(false);
        settings = settings with { AppId = id, UseCustomId = id != "" && projectId != "" };
        EditSettings(EffectiveId == "");
        Persist();
        ShowStatus();
    }

    private void IdKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; SaveClick(sender, e); }
        if (e.Key == Key.Escape && EffectiveId != "") EditSettings(false);
    }

    private void Persist()
    {
        try { settings.Save(file); Warning.Visibility = Visibility.Collapsed; }
        catch { Warn("Не удалось записать настройки. Они действуют до выхода."); }
    }

    private void Warn(string message)
    {
        Warning.Text = message;
        Warning.Visibility = Visibility.Visible;
    }

    private void OpenPortal(object sender, RoutedEventArgs e)
    {
        const string url = "https://discord.com/developers/applications";
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { Warn("Открой в браузере " + url); }
    }

    private void DragTitle(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && tray != null) Hide();
    }

    private void HideClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void ExitClick(object sender, RoutedEventArgs e) => Close();
    internal void Restore()
    {
        if (closing) return;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (done) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        timer.Stop();
        stop.Cancel();
        chromeStop?.Dispose();
        Hide();
        tray?.ContextMenuStrip?.Dispose();
        tray?.Dispose();
        tray = null;
        bridge.Finish();
        await Task.Yield();
        if (worker != null) await Task.WhenAny(worker, Task.Delay(3500));
        done = true;
        Close();
    }
}
