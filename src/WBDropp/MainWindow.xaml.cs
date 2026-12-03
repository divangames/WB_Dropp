using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using WBDropp.Models;
using WBDropp.Services;

namespace WBDropp;

public partial class MainWindow : Window
{
    private readonly ImageClassifier _classifier = new();
    private readonly DropletRunner _dropletRunner = new();
    private readonly SiteCatalogDownloader _siteDownloader = new();
    private bool _catalogLoading;
    private IReadOnlyDictionary<string, SiteCatalogDownloader.CatalogProduct>? _catalog;
    private readonly ReportService _reportService = new();
    private readonly UpdateService _updateService = new();
    private readonly CancellationTokenSource _windowCancellation = new();
    private readonly List<ProcessingReportEntry> _reportEntries = [];
    private readonly Dictionary<string, ProcessingReportEntry> _reportsByPackPath = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _runCancellation;
    private bool _isScanning;
    private bool _isProcessing;
    private bool _sourceModeInitialized;
    private RadioButton? _lastPackMode;
    private string? _localCatalogPath;
    private bool _suppressSelectionEvents;
    private bool _isUpdateDownloading;
    private string? _outputPath;
    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WBDropp");
    private static readonly string DefaultDownloadFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "WB Dropp");
    private readonly FolderPreference _downloadFolder = new(Path.Combine(SettingsDirectory, "download-folder.txt"), DefaultDownloadFolder);
    private readonly FolderPreference _catalogFolder = new(Path.Combine(SettingsDirectory, "catalog-folder.txt"));
    private string _downloadPath = DefaultDownloadFolder;
    private string? _lastReportPath;
    private string? _activeActionText;
    private DownloadedAppUpdate? _downloadedUpdate;
    private DateTime? _sessionStartedAt;
    private TimeSpan _accumulatedWorkDuration;

    public ObservableCollection<ProductPack> Packs { get; } = [];
    private bool IsVideosOnly => IsSiteMode && VideosOnlyCheckBox?.IsChecked == true;
    private bool IsSiteMode => SiteSourceMode.IsChecked == true;
    private bool IsLocalMode => LocalSourceMode.IsChecked == true;
    private bool UseCatalogFallback => IsSiteMode && FallbackCheckBox.IsChecked == true;
    private bool IsArticleMode => IsSiteMode || IsLocalMode;
    private string ArticleSource => IsLocalMode ? "Локальный каталог" : "Сайт OutmaxShop";

    private bool IsFinalMode => FinalSourceMode.IsChecked == true;
    private readonly ObservableCollection<string> _finalInputs = [];
    private bool _closeAfterCheck;

    public MainWindow()
    {
        InitializeComponent();
        FinalInputList.ItemsSource = _finalInputs;
        VersionText.Text = _updateService.CurrentVersion.ToString(3);
        DataContext = this;
        Packs.CollectionChanged += Packs_CollectionChanged;
        DisplayDownloadFolder(_downloadFolder.Load() ?? DefaultDownloadFolder);
        if (_catalogFolder.Load(requireExistingFolder: false) is string savedCatalog) DisplayLocalCatalog(savedCatalog);
        _sourceModeInitialized = true;
        _lastPackMode = FoldersSourceMode;
        ApplySourceMode(clearState: false);
        RefreshPhotoshopStatus();
        RefreshControls();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (SystemParameters.ClientAreaAnimation)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            RootGrid.RenderTransform = new TranslateTransform(0, 8);
            WindowSurface.Opacity = 0;
            WindowSurface.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            ((TranslateTransform)RootGrid.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        }

        await CheckForUpdatesAsync();
    }

    private void RefreshPhotoshopStatus()
    {
        var running = Process.GetProcessesByName("Photoshop").Length > 0;
        PhotoshopDot.Fill = BrushFrom(running ? "#22C55E" : "#A3A3A3");
        PhotoshopStatusText.Text = running ? "Photoshop готов" : "Photoshop запустится сам";
    }

    private async void SourceMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_sourceModeInitialized || SitePanel is null) return;
        FinalPanel.Visibility = FinalResultPane.Visibility = IsFinalMode ? Visibility.Visible : Visibility.Collapsed;
        PacksPanel.Visibility = OptionsScroll.Visibility = IsFinalMode ? Visibility.Collapsed : Visibility.Visible;
        if (IsFinalMode) return;
        var modeChanged = _lastPackMode != sender;
        _lastPackMode = (RadioButton)sender;
        ApplySourceMode(modeChanged);
        if (IsSiteMode)
        {
            EnsureDownloadFolderAvailable();
            await RefreshCatalogAsync();
        }
    }

    private async void RetryCatalog_Click(object sender, RoutedEventArgs e) => await RefreshCatalogAsync(force: true);

    private async Task RefreshCatalogAsync(bool force = false)
    {
        if (_catalogLoading) return;
        _catalogLoading = true;
        var token = _windowCancellation.Token;
        CatalogMark.Tag = null;
        RetryCatalog.Visibility = Visibility.Collapsed;
        CatalogStatus.ToolTip = SiteCatalogDownloader.CatalogUrl;
        try
        {
            var saved = await _siteDownloader.ReadCacheAsync(token).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested) return;
                _catalog = saved?.Products;
                CatalogMark.Tag = saved?.IsFresh == true && !force ? "Success" : null;
                CatalogStatus.Text = saved != null && saved.IsFresh && !force
                    ? $"Проверен {saved.CheckedAt.LocalDateTime:dd.MM HH:mm}"
                    : saved != null ? "Проверяем обновления…" : "Загружаем каталог…";
                RefreshControls();
            });
            if (!force && saved?.IsFresh == true) return;
            var latest = await _siteDownloader.RefreshAsync(saved, token).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested) return;
                _catalog = latest.Products;
                CatalogMark.Tag = "Success";
                CatalogStatus.Text = $"Проверен {latest.CheckedAt.LocalDateTime:dd.MM HH:mm}";
            });
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                CatalogStatus.Text = _catalog == null ? "Каталог недоступен" : "Сохранённая копия";
                CatalogMark.Tag = "Error";
                CatalogStatus.ToolTip = ex.Message;
                AppLogger.Error("Не удалось обновить каталог OutmaxShop", ex);
            });
        }
        finally
        {
            await Dispatcher.InvokeAsync(() =>
            {
                _catalogLoading = false;
                if (token.IsCancellationRequested) return;
                RetryCatalog.Visibility = Visibility.Visible;
                RefreshControls();
            });
        }
    }

    private void ApplySourceMode(bool clearState)
    {
        if (clearState && !_isProcessing)
        {
            Packs.Clear();
            _reportEntries.Clear();
            _reportsByPackPath.Clear();
            _lastReportPath = null;
            ResetRunTiming();
            RunNotice.Visibility = Visibility.Collapsed;
            OpenReportButton.Visibility = Visibility.Collapsed;
        }

        SitePanel.Visibility = IsArticleMode ? Visibility.Visible : Visibility.Collapsed;
        DropZone.Visibility = IsArticleMode ? Visibility.Collapsed : Visibility.Visible;
        AddFolderButton.Visibility = IsArticleMode ? Visibility.Collapsed : Visibility.Visible;
        OnlineCatalogHeader.Visibility = IsSiteMode ? Visibility.Visible : Visibility.Collapsed;
        FallbackCheckBox.Visibility = OnlineCatalogHeader.Visibility;
        UpdateCatalogSelector();
        IncludeVideosCheckBox.Visibility = VideosOnlyCheckBox.Visibility = OnlineCatalogHeader.Visibility;
        SiteWorkflowHint.Text = IsLocalMode ? "Паки скопируются со всем содержимым. Затем можно выбрать паки для кадрирования."
            : "Сначала скачайте паки, затем отметьте нужные для Photoshop.";
        DestinationLabel.Text = IsLocalMode ? "КУДА КОПИРОВАТЬ" : "ПАПКА ЗАГРУЗКИ";
        SourceTitleText.Text = IsLocalMode ? "Товары из каталога" : IsSiteMode ? "Товары с сайта" : "Паки товаров";
        DownloadOnlyCheckBox.Visibility = IsArticleMode ? Visibility.Visible : Visibility.Collapsed;
        UpdateDownloadOnlyPresentation();
        RefreshControls();
    }

    private void UpdateCatalogSelector()
    {
        LocalCatalogHeader.Visibility = IsLocalMode || UseCatalogFallback ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FallbackChanged(object sender, RoutedEventArgs e)
    {
        if (!_sourceModeInitialized) return;
        UpdateCatalogSelector();
        RefreshControls();
    }

    private void DownloadOnly_Checked(object sender, RoutedEventArgs e)
    {
        if (ResultOptionsPanel is null) return;
        UpdateDownloadOnlyPresentation();
        RefreshControls();
    }

    private void UpdateDownloadOnlyPresentation()
    {
        if (ResultOptionsPanel is null) return;
        var downloadOnly = IsVideosOnly || (IsArticleMode && DownloadOnlyCheckBox.IsChecked == true);
        DownloadHintText.Text = IsVideosOnly ? "Ролики сохранятся в папки артикулов. Если есть папка с суффиксом _legacy, ролик попадёт в неё."
            : "Фотографии сохранятся по артикулам без запуска Photoshop и изменения файлов.";
        PhotoshopHint.Visibility = SiteWorkflowHint.Visibility = IsVideosOnly ? Visibility.Collapsed : Visibility.Visible;
        ResultOptionsPanel.Visibility = downloadOnly ? Visibility.Collapsed : Visibility.Visible;
        OutputFolderPanel.Visibility = downloadOnly
            ? Visibility.Collapsed
            : FolderMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RoutingPanel.Visibility = downloadOnly ? Visibility.Collapsed : Visibility.Visible;
        DownloadOnlyHint.Visibility = downloadOnly ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Packs_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (ProductPack pack in e.OldItems) pack.PropertyChanged -= Pack_PropertyChanged;
        if (e.NewItems is not null)
            foreach (ProductPack pack in e.NewItems) pack.PropertyChanged += Pack_PropertyChanged;
        if (DownloadOnlyCheckBox is not null) UpdateDownloadOnlyPresentation();
        RefreshControls();
    }

    private void Pack_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProductPack.IsSelected) && !_suppressSelectionEvents) RefreshControls();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_isProcessing || _isScanning) return;
        var select = SelectAllCheckBox.IsChecked == true;
        _suppressSelectionEvents = true;
        foreach (var pack in Packs) pack.IsSelected = select;
        _suppressSelectionEvents = false;
        RefreshControls();
    }

    private void FinalFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Добавить изображения для проверки",
            Filter = $"Фотографии|{FinalImageCheck.Filter}" };
        if (dialog.ShowDialog(this) == true) QueueFinalInputs(dialog.FileNames);
    }

    private void FinalFolders_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Multiselect = true, Title = "Добавить папки для проверки" };
        if (dialog.ShowDialog(this) == true) QueueFinalInputs(dialog.FolderNames);
    }

    private void QueueFinalInputs(string[] paths)
    {
        if (!IsFinalMode || _isProcessing || _isScanning) return;
        var known = _finalInputs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previousCount = _finalInputs.Count;
        foreach (var path in paths)
        {
            if (!Directory.Exists(path) && !(File.Exists(path) && FinalImageCheck.IsSupportedFile(path))) continue;
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (known.Add(fullPath)) _finalInputs.Add(fullPath);
        }
        if (_finalInputs.Count == previousCount) return;

        if (previousCount == 0)
        {
            FinalFolderList.ItemsSource = null;
            ResetFinalResults();
        }
        UpdateFinalSelection();
    }

    private void RemoveFinalInput_Click(object sender, RoutedEventArgs e)
    {
        if (_isProcessing || sender is not FrameworkElement { Tag: string path }) return;
        _finalInputs.Remove(path);
        UpdateFinalSelection();
    }

    private void UpdateFinalSelection()
    {
        bool hasInputs = _finalInputs.Count > 0;
        FinalInputList.Visibility = hasInputs ? Visibility.Visible : Visibility.Collapsed;
        FinalFolderList.Visibility = hasInputs ? Visibility.Collapsed : Visibility.Visible;
        StartCheck.IsEnabled = hasInputs;
        FinalStatus.Text = hasInputs ? $"В очереди: {_finalInputs.Count}" : "Ожидание файлов";
    }

    private void StopCheck_Click(object sender, RoutedEventArgs e)
    {
        _runCancellation?.Cancel();
        StopCheck.IsEnabled = false;
    }

    private void SetFinalCounts(int correct, int replaced, int errors)
    {
        FinalCorrectCount.Text = correct.ToString();
        FinalReplacedCount.Text = replaced.ToString();
        FinalFailedCount.Text = errors.ToString();
        FinalCorrectMark.Tag = correct > 0 ? "Success" : null;
        FinalReplacedMark.Tag = replaced > 0 ? "Success" : null;
        FinalErrorMark.Tag = errors > 0 ? "Error" : correct > 0 || replaced > 0 ? "Success" : null;
    }

    private void ResetFinalResults()
    {
        SetResultFolders(OpenCheckedFolder, null);
        FinalErrorPanel.Visibility = Visibility.Collapsed;
        FinalErrorPanel.IsExpanded = false;
        FinalErrors.ItemsSource = null;
        CheckOverallBar.Visibility = Visibility.Collapsed;
        CheckOverallBar.Value = 0;
        FinalOverallMark.Tag = null;
        SetFinalCounts(0, 0, 0);
    }

    private async void StartCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_isProcessing || _isScanning || !IsFinalMode || _finalInputs.Count == 0) return;
        using var cancellation = new CancellationTokenSource();
        _runCancellation = cancellation;
        _isProcessing = true;
        var paths = _finalInputs.ToArray();
        _finalInputs.Clear();
        UpdateFinalSelection();
        FinalDropZone.IsEnabled = false;
        StartCheck.Visibility = Visibility.Collapsed;
        ResetFinalResults();
        var rows = new ObservableCollection<FinalFolderProgress>();
        FinalFolderList.ItemsSource = rows;
        StopCheck.Visibility = Visibility.Visible;
        StopCheck.IsEnabled = true;
        FinalStatus.Text = "Поиск изображений…";
        RefreshControls();
        var check = new FinalImageCheck();
        int total = 0, finished = 0, activeIndex = -1;
        string state = "Готово";
        try
        {
            var discovery = new Progress<int>(found =>
            {
                if (_runCancellation == cancellation && rows.Count == 0)
                    FinalStatus.Text = $"Поиск изображений… Найдено: {found}.";
            });
            var groups = await Task.Run(() => check.FindFiles(paths, discovery, cancellation.Token));
            foreach (var group in groups.OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
                rows.Add(new FinalFolderProgress(group.Key, group.Value.Count));
            total = rows.Sum(row => row.Total);
            CheckOverallBar.Maximum = Math.Max(1, total);
            CheckOverallBar.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
            FinalStatus.Text = $"Папок: {rows.Count}   ·   Проверено: 0 / {total}";
            for (int i = 0; i < rows.Count; i++)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                int index = i;
                activeIndex = i;
                var row = rows[i];
                int priorCorrect = check.Correct, priorReplaced = check.Replaced, priorErrors = check.Errors.Count;
                var progress = new Progress<FinalFolderProgress>(update =>
                {
                    if (_runCancellation != cancellation || activeIndex != index) return;
                    rows[index] = update;
                    SetFinalCounts(priorCorrect + update.Correct, priorReplaced + update.Replaced, priorErrors + update.Failed);
                    CheckOverallBar.Value = finished + update.Done;
                    FinalStatus.Text = $"Папка {index + 1} из {rows.Count}   ·   Проверено: {finished + update.Done} / {total}";
                });
                await Task.Run(() => check.RunFolder(row, groups[row.Folder], progress, cancellation.Token));
                rows[i] = check.LastFolder!;
                SetFinalCounts(check.Correct, check.Replaced, check.Errors.Count);
                finished += rows[i].Done;
                CheckOverallBar.Value = finished;
                activeIndex = -1;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { state = "Остановлено"; }
        catch (Exception ex) { state = "Прервано"; check.Errors.Add(ex.Message); }
        finally
        {
            _runCancellation = null;
            _isProcessing = false;
            if (activeIndex >= 0 && check.LastFolder is {} last && last.Folder == rows[activeIndex].Folder)
            {
                rows[activeIndex] = last with { Status = state };
                finished += last.Done;
            }
            if (state != "Готово")
                for (int i = 0; i < rows.Count; i++)
                    if (rows[i].Status == "В очереди") rows[i] = rows[i] with { Status = "Не проверено" };
            CheckOverallBar.Value = finished;
            FinalDropZone.IsEnabled = true;
            StartCheck.Visibility = Visibility.Visible;
            StopCheck.Visibility = Visibility.Collapsed;
            SetFinalCounts(check.Correct, check.Replaced, check.Errors.Count);
            FinalOverallMark.Tag = check.Errors.Count > 0 ? "Error" : state == "Готово" && finished > 0 ? "Success" : null;
            if (state == "Готово" && check.Errors.Count > 0) state = "Есть ошибки";
            SetResultFolders(OpenCheckedFolder, rows.Where(row => row.Done > 0).Select(row => row.Folder));
            FinalErrors.ItemsSource = check.Errors;
            FinalErrorPanel.Header = $"Подробности ошибок ({check.Errors.Count})";
            FinalErrorPanel.Visibility = check.Errors.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            FinalStatus.Text = state == "Готово" && total == 0 && check.Errors.Count == 0
                ? "В выбранных файлах и папках нет поддерживаемых изображений."
                : $"{state} · Проверено: {finished} / {total}";
            RefreshControls();
            if (_closeAfterCheck) Close();
        }
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Выберите папку с фотографиями", Multiselect = true };
        if (dialog.ShowDialog(this) == true) await AddFoldersAsync(dialog.FolderNames, "Папка");
    }

    private void ImportArticles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Импорт артикулов",
            Multiselect = true,
            Filter = "Списки артикулов (*.txt;*.doc;*.docx)|*.txt;*.doc;*.docx|Все файлы (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) == true) ImportArticleFiles(dialog.FileNames);
    }

    private void DisplayDownloadFolder(string path)
    {
        _downloadPath = path;
        DownloadPathText.Text = path;
        DownloadPathText.ToolTip = path;
    }

    private void EnsureDownloadFolderAvailable()
    {
        if (string.Equals(_downloadPath, DefaultDownloadFolder, StringComparison.OrdinalIgnoreCase)
            || Directory.Exists(_downloadPath)) return;
        DisplayDownloadFolder(DefaultDownloadFolder);
        _downloadFolder.Save(_downloadPath);
    }

    private void ChooseCatalog_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Каталог с папками артикулов", InitialDirectory = Directory.Exists(_localCatalogPath) ? _localCatalogPath : null };
        if (dialog.ShowDialog(this) == true) SetLocalCatalog(dialog.FolderName);
    }

    private void SetLocalCatalog(string path)
    {
        DisplayLocalCatalog(path);
        if (!_catalogFolder.Save(path))
            ShowNotice("Папка выбрана для текущего запуска. Не удалось сохранить путь на следующий раз.", false);
        RefreshControls();
    }

    private void DisplayLocalCatalog(string path)
    {
        _localCatalogPath = path;
        LocalPathText.Text = path;
        LocalPathText.ToolTip = path;
    }

    private void ChooseDownload_Click(object sender, RoutedEventArgs e)
    {
        if (IsSiteMode) EnsureDownloadFolderAvailable();
        var dialog = new OpenFolderDialog
        {
            Title = IsLocalMode ? "Куда скопировать папки артикулов" : "Папка для скачанных фотографий",
            Multiselect = false,
            InitialDirectory = Directory.Exists(_downloadPath) ? _downloadPath : null
        };
        if (dialog.ShowDialog(this) != true) return;
        DisplayDownloadFolder(dialog.FolderName);
        _downloadFolder.Save(_downloadPath);
        RefreshControls();
    }

    private void ArticlesInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (ArticlesPlaceholder is null) return;
        ArticlesPlaceholder.Visibility = string.IsNullOrWhiteSpace(ArticlesInput.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        RefreshControls();
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        SetDropZoneActive(false);
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var dropped = (string[]?)e.Data.GetData(DataFormats.FileDrop) ?? [];

        if (_isScanning || _isProcessing) return;
        if (IsFinalMode)
        {
            QueueFinalInputs(dropped);
            return;
        }
        if (IsArticleMode)
        {
            if (Packs.Count > 0) return;
            if (IsLocalMode && dropped.FirstOrDefault(Directory.Exists) is string directory) SetLocalCatalog(directory);
            if (dropped.Any(File.Exists)) ImportArticleFiles(dropped.Where(File.Exists));
            return;
        }

        var folders = dropped
            .Select(path => Directory.Exists(path) ? path : File.Exists(path) ? Path.GetDirectoryName(path) : null)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase);
        await AddFoldersAsync(folders, "Папка");
    }

    private void Window_DragEnter(object sender, DragEventArgs e)
    {
        if (_isProcessing || _isScanning || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
        }
        else if (IsArticleMode)
        {
            var files = (string[]?)e.Data.GetData(DataFormats.FileDrop) ?? [];
            e.Effects = Packs.Count == 0 && files.Any(path => ArticleParser.IsSupportedFile(path) || (IsLocalMode && Directory.Exists(path)))
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        }
        else
        {
            e.Effects = DragDropEffects.Copy;
            SetDropZoneActive(true);
        }
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e) => SetDropZoneActive(false);

    private void SetDropZoneActive(bool active)
    {
        if (IsArticleMode) return;
        var zone = IsFinalMode ? FinalDropZone : DropZone;
        zone.BorderBrush = BrushFrom(active ? "#EA580C" : "#D6D3D1");
        zone.Background = BrushFrom(active ? "#FFF7ED" : "#FBFBFA");
    }

    private void ImportArticleFiles(IEnumerable<string> paths)
    {
        try
        {
            var files = paths.Where(ArticleParser.IsSupportedFile).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (files.Count == 0)
            {
                ShowNotice("Поддерживаются файлы .txt, .doc и .docx со списком артикулов.", false);
                return;
            }

            var current = ArticleParser.Parse(ArticlesInput.Text);
            var imported = ArticleParser.ParseFiles(files);
            var merged = current.Concat(imported).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            ArticlesInput.Text = string.Join(Environment.NewLine, merged);
            ShowNotice($"Импортировано артикулов: {imported.Count}. Всего уникальных: {merged.Count}.", true, showReport: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Ошибка импорта артикулов", ex);
            ShowNotice($"Не удалось прочитать список артикулов: {ex.Message}", false);
        }
    }

    private async Task AddFoldersAsync(IEnumerable<string> paths, string source)
    {
        if (_isProcessing) return;
        var normalized = paths
            .Select(Path.GetFullPath)
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => Packs.All(pack => !string.Equals(pack.SourcePath, path, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (normalized.Count == 0) return;

        _isScanning = true;
        RunNotice.Visibility = Visibility.Collapsed;
        RefreshControls();

        foreach (var path in normalized)
        {
            var pack = new ProductPack(path);
            Packs.Add(pack);
            RefreshControls();

            try
            {
                var scan = await Task.Run(() => ScanFolder(path, _windowCancellation.Token), _windowCancellation.Token);
                pack.Photos.AddRange(scan.Photos);
                pack.NotifyScanComplete();
                RegisterPackReport(pack, source, scanErrors: scan.Errors);
                AppLogger.Info($"Пак просканирован: {path}; фото={pack.TotalCount}; крупняк={pack.CloseUpCount}; пропуск={pack.UnsupportedCount}");
            }
            catch (OperationCanceledException)
            {
                pack.Status = "Сканирование отменено";
            }
            catch (Exception ex)
            {
                pack.HasError = true;
                pack.Status = "Ошибка сканирования";
                RegisterScanError(pack, source, ex.Message);
                AppLogger.Error($"Ошибка сканирования {path}", ex);
            }
        }

        _isScanning = false;
        RefreshControls();
    }

    private ScanResult ScanFolder(string root, CancellationToken cancellationToken)
    {
        var files = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(path => ImageClassifier.IsImageFile(path));
        return ScanFiles(root, files, cancellationToken);
    }

    private ScanResult ScanFiles(string root, IEnumerable<string> files, CancellationToken cancellationToken)
    {
        var result = new List<PhotoItem>();
        var errors = new List<string>();
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                result.Add(_classifier.Classify(file, Path.GetRelativePath(root, file)));
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(file)} — {ex.Message}");
                AppLogger.Error($"Не удалось прочитать изображение {file}", ex);
            }
        }
        return new ScanResult(result, errors);
    }

    private void RegisterPackReport(
        ProductPack pack,
        string source,
        SiteDownloadResult? site = null,
        IReadOnlyList<string>? scanErrors = null)
    {
        if (_reportsByPackPath.TryGetValue(pack.SourcePath, out var previous)) _reportEntries.Remove(previous);

        var unsupported = pack.Photos
            .Where(photo => photo.Format == PhotoFormat.Unsupported)
            .GroupBy(photo => $"{photo.Width}×{photo.Height}")
            .Select(group => $"{group.Key} — {group.Count()} фото")
            .ToList();
        var reasonParts = new List<string>();
        if (unsupported.Count > 0)
            reasonParts.Add("Неподдерживаемые размеры: " + string.Join(", ", unsupported));
        if (site?.DownloadErrors.Count > 0)
            reasonParts.AddRange(site.DownloadErrors);
        if (scanErrors?.Count > 0)
            reasonParts.Add("Не удалось прочитать: " + string.Join("; ", scanErrors));

        var entry = new ProcessingReportEntry
        {
            Source = source,
            Article = site?.Article ?? ExtractArticle(pack.Name),
            ProductName = site?.ProductName ?? string.Empty,
            FolderPath = pack.SourcePath,
            DownloadStatus = site is null
                ? "Не требуется"
                : site.FolderCopied ? "Скопировано" : site.DownloadErrors.Count == 0 ? "✅ Скачано полностью" : "❌ Скачано частично",
            CatalogImages = site?.CatalogImageCount ?? 0,
            DownloadedImages = site?.DownloadedImageCount ?? 0,
            DownloadedVideos = site?.DownloadedVideos ?? 0,
            ExistingVideos = site?.ExistingVideos ?? 0,
            RequestedVideos = site?.RequestedVideos ?? 0,
            DownloadErrors = site?.FailedImageCount ?? 0,
            ScanErrors = scanErrors?.Count ?? 0,
            InputImages = pack.TotalCount + (scanErrors?.Count ?? 0),
            ReadyImages = pack.ReadyCount,
            CloseUpImages = pack.CloseUpCount,
            UnsupportedImages = pack.UnsupportedCount,
            Formats = BuildFormatSummary(pack),
            Status = pack.ReadyCount > 0 ? "Ожидает обработки" : "Пропущено",
            Reason = pack.ReadyCount > 0
                ? string.Join("; ", reasonParts)
                : reasonParts.Count > 0
                    ? "Нет фото 1400×1050 или 1000×750. " + string.Join("; ", reasonParts)
                    : "В папке нет поддерживаемых изображений."
        };
        _reportEntries.Add(entry);
        _reportsByPackPath[pack.SourcePath] = entry;
        pack.HasError = entry.HasInputErrors;
        if (site is not null && !pack.HasError && pack.ReadyCount > 0) pack.IsComplete = true;
        if (pack.HasError) pack.Status = "Есть ошибки загрузки или чтения";
    }

    private void RegisterMediaResult(SiteDownloadResult result)
    {
        _reportEntries.Add(new ProcessingReportEntry
        {
            Source = result.FromLocalCatalog ? "Локальный каталог" : ArticleSource,
            ArticleNotFound = result.ArticleNotFound,
            Article = result.Article,
            ProductName = result.ProductName,
            FolderPath = result.FolderPath ?? "Папка не создана",
            DownloadStatus = IsVideosOnly ? "Только видео" : result.FromLocalCatalog ? "Не скопировано" : "❌ Не скачано",
            CatalogImages = result.CatalogImageCount,
            DownloadedImages = result.DownloadedImageCount,
            DownloadedVideos = result.DownloadedVideos,
            ExistingVideos = result.ExistingVideos,
            RequestedVideos = result.RequestedVideos,
            DownloadErrors = result.FailedImageCount,
            Status = !result.HasFolder ? "Пропущено" : result.FailureReason != null ? "Частично готово" : result.FolderCopied ? "Скопировано" : "Скачано",
            Reason = result.FailureReason ?? string.Empty,
            Formats = "Нет изображений"
        });
    }

    private void RegisterScanError(ProductPack pack, string source, string reason)
    {
        var entry = new ProcessingReportEntry
        {
            Source = source,
            Article = ExtractArticle(pack.Name),
            FolderPath = pack.SourcePath,
            Status = "Ошибка",
            Reason = "Не удалось просканировать папку: " + reason
        };
        _reportEntries.Add(entry);
        _reportsByPackPath[pack.SourcePath] = entry;
    }

    private void RemovePack_Click(object sender, RoutedEventArgs e)
    {
        if (_isProcessing || sender is not FrameworkElement { Tag: ProductPack pack }) return;
        Packs.Remove(pack);
        if (_reportsByPackPath.Remove(pack.SourcePath, out var report)) _reportEntries.Remove(report);
        RefreshControls();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_isProcessing) return;
        Packs.Clear();
        if (IsArticleMode) ArticlesInput.Clear();
        _reportEntries.Clear();
        _reportsByPackPath.Clear();
        _lastReportPath = null;
        ResetRunTiming();
        RunNotice.Visibility = Visibility.Collapsed;
        OpenReportButton.Visibility = Visibility.Collapsed;
        OverallProgress.Visibility = Visibility.Collapsed;
        OverallProgress.Value = 0;
        UpdateDownloadOnlyPresentation();
        RefreshControls();
    }

    private void OutputMode_Checked(object sender, RoutedEventArgs e)
    {
        if (OutputFolderPanel is null) return;
        UpdateDownloadOnlyPresentation();
        RefreshControls();
    }

    private void ChooseOutput_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Папка для готовых фотографий", Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        _outputPath = dialog.FolderName;
        OutputPathText.Text = _outputPath;
        OutputPathText.ToolTip = _outputPath;
        RefreshControls();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_isProcessing || _isScanning) return;

        if (IsSiteMode) EnsureDownloadFolderAvailable();
        var downloadRoot = _downloadPath;
        var isImportStage = IsArticleMode && Packs.Count == 0;
        var catalog = _catalog;
        var localCatalog = _localCatalogPath;
        if (isImportStage && IsSiteMode && catalog is null) return;
        if (isImportStage && (IsLocalMode || UseCatalogFallback) && localCatalog is null)
        {
            ShowNotice("Выберите каталог для поиска артикулов.", false);
            return;
        }
        var articles = isImportStage ? ArticleParser.Parse(ArticlesInput.Text) : [];
        if (isImportStage && articles.Count == 0)
        {
            ShowNotice("Введите хотя бы один артикул или импортируйте список.", false);
            return;
        }

        if (!isImportStage)
        {
            try
            {
                _dropletRunner.ValidateDroplets();
                ValidateOutputSelection();
            }
            catch (Exception ex)
            {
                ShowNotice(ex.Message, false);
                return;
            }
        }

        _isProcessing = true;
        _runCancellation = new CancellationTokenSource();
        _lastReportPath = null;
        RunNotice.Visibility = Visibility.Collapsed;
        OpenReportButton.Visibility = Visibility.Collapsed;
        OverallProgress.Visibility = Visibility.Visible;
        OverallProgress.Value = 0;
        _activeActionText = IsVideosOnly ? "Загружаем видео…" : isImportStage ? (IsLocalMode ? "Ищем папки артикулов…" : "Загружаем фотографии…") : "Готовим Photoshop…";
        RefreshControls();

        var completed = 0;
        var failed = 0;
        var cancellationToken = _runCancellation.Token;
        var reportDirectory = GetReportDirectory();
        _sessionStartedAt ??= DateTime.Now;
        var operationTimer = Stopwatch.StartNew();
        var runFinalized = false;
        var downloadOnly = isImportStage && DownloadOnlyCheckBox.IsChecked == true;

        try
        {
            if (isImportStage)
            {
                Packs.Clear();
                _reportEntries.Clear();
                _reportsByPackPath.Clear();

                bool copying = IsLocalMode;
                var progress = new Progress<SiteDownloadProgress>(value =>
                {
                    _activeActionText = value.TotalArticles == 0
                        ? "Загружаем каталог…"
                        : $"{(copying ? "Копируем" : "Скачиваем")} · {value.CompletedArticles}/{value.TotalArticles}";
                    OverallProgress.Value = value.TotalArticles == 0
                        ? 0
                        : value.CompletedArticles * 100.0 / value.TotalArticles;
                    RefreshControls();
                });

                bool includeVideos = IsSiteMode && IncludeVideosCheckBox.IsChecked == true;
                var media = IsVideosOnly ? MediaSelection.Videos :
                    includeVideos ? MediaSelection.PhotosAndVideos : MediaSelection.Photos;
                var results = IsLocalMode
                    ? await Task.Run(() => LocalCatalogImporter.Copy(articles, localCatalog!, downloadRoot, progress, cancellationToken), cancellationToken)
                    : await SiteCatalogDownloader.DownloadAsync(articles, downloadRoot, progress, cancellationToken, catalog!, media);
                var fallbackRan = UseCatalogFallback && results.Any(result => result.ArticleNotFound);
                if (fallbackRan)
                {
                    copying = true;
                    OverallProgress.Value = 0;
                    _activeActionText = "Ищем ненайденные артикулы в каталоге…";
                    RefreshControls();
                    var online = results;
                    var videosOnly = IsVideosOnly;
                    results = await Task.Run(() => LocalCatalogImporter.ResolveMissing(
                        online, localCatalog!, downloadRoot, progress, cancellationToken, videosOnly), cancellationToken);
                }
                var onlineResults = results.Where(result => !result.FromLocalCatalog).ToList();
                var copiedPacks = results.Count(result => result.FolderCopied);
                var localSummary = fallbackRan ? $" Из каталога скопировано паков: {copiedPacks}." : string.Empty;
                string[] resultFolders = results.Any(result => result.HasFolder) ? [downloadRoot] : [];
                if (IsVideosOnly)
                {
                    var videoIssues = results.Where(r => r.FailureReason != null)
                        .Select(r => $"{r.Article}: {r.FailureReason}").ToList();
                    var summary = $"Скачано видео: {onlineResults.Sum(r => r.DownloadedVideos)}. Уже в папке: {results.Sum(r => r.ExistingVideos)}. Папок с видео: {results.Count(r => r.HasFolder)}." + localSummary;
                    if (videoIssues.Count > 0) summary += "\n" + string.Join("\n", videoIssues);
                    OverallProgress.Value = 100;
                    if (fallbackRan || results.Any(result => result.ArticleNotFound))
                    {
                        foreach (var result in results) RegisterMediaResult(result);
                        _lastReportPath = SaveReport(reportDirectory, true, operationTimer.Elapsed).TextPath;
                    }
                    ShowNotice(summary, videoIssues.Count == 0, showReport: _lastReportPath != null, folders: resultFolders);
                    runFinalized = true;
                    return;
                }
                var videoSummary = includeVideos
                    ? $" Видео скачано: {onlineResults.Sum(r => r.DownloadedVideos)}, уже в папке: {results.Sum(r => r.ExistingVideos)} из {onlineResults.Sum(r => r.RequestedVideos)}." : string.Empty;
                foreach (var result in results)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!result.HasFolder)
                    {
                        RegisterMediaResult(result);
                        continue;
                    }

                    var pack = new ProductPack(result.FolderPath!);
                    Packs.Add(pack);
                    var scan = await Task.Run(
                        () => ScanFiles(result.FolderPath!, result.DownloadedPaths, cancellationToken),
                        cancellationToken);
                    pack.Photos.AddRange(scan.Photos);
                    pack.NotifyScanComplete();
                    RegisterPackReport(pack, result.FromLocalCatalog ? "Локальный каталог" : ArticleSource, result, scan.Errors);
                }

                _accumulatedWorkDuration += operationTimer.Elapsed;
                operationTimer.Restart();
                OverallProgress.Value = 100;

                if (downloadOnly)
                {
                    MarkDownloadOnlyComplete();
                    var reports = SaveReport(reportDirectory, true, _accumulatedWorkDuration);
                    _lastReportPath = reports.TextPath;
                    runFinalized = true;
                    var skipped = _reportEntries.Count(entry => entry.Status is "Пропущено" or "Ошибка");
                    var partial = _reportEntries.Count(entry => entry.Status == "Частично готово");
                    ShowNotice(
                        $"Выгрузка завершена: артикулов {Packs.Count}, фотографий {Packs.Sum(pack => pack.TotalCount)}." + localSummary + videoSummary +
                        (skipped > 0 ? $" Пропущено: {skipped}." : string.Empty) +
                        (partial > 0 ? $" С ошибками: {partial}." : string.Empty) +
                        "\n📝 Отчёт для менеджера готов.",
                        skipped == 0 && partial == 0,
                        showReport: true, folders: resultFolders);
                    return;
                }

                if (Packs.Count == 0)
                {
                    var reports = SaveReport(reportDirectory, false, _accumulatedWorkDuration);
                    _lastReportPath = reports.TextPath;
                    runFinalized = true;
                    ShowNotice("Не найдено ни одного пака для обработки. Причины записаны в отчёте.", false, showReport: true);
                    return;
                }

                var downloadIssues = results.Count(result => !result.HasFolder || result.FailureReason != null || _reportsByPackPath.GetValueOrDefault(result.FolderPath!)?.ScanErrors > 0);
                if (downloadIssues > 0 || fallbackRan)
                    _lastReportPath = SaveReport(reportDirectory, false, _accumulatedWorkDuration).TextPath;
                ShowNotice(
                    $"{(IsLocalMode ? "Скопировано" : "Скачано")} паков: {(IsLocalMode ? copiedPacks : onlineResults.Count(item => item.HasFolder))}." + localSummary + " Отметьте нужные галочками и запустите кадрирование." + videoSummary +
                    (downloadIssues > 0 ? $" Артикулов с ошибками: {downloadIssues}." : string.Empty),
                    downloadIssues == 0, showReport: _lastReportPath != null, folders: resultFolders);
                return;
            }

            (completed, failed) = await ProcessPacksAsync(0, cancellationToken);
            var workDuration = _accumulatedWorkDuration + operationTimer.Elapsed;
            var finishedReports = SaveReport(reportDirectory, false, workDuration);
            _lastReportPath = finishedReports.TextPath;
            runFinalized = true;

            var issues = _reportEntries.Count(entry => entry.Status is not "Готово" and not "Скачано" and not "Не выбрано");
            var message = failed == 0 && issues == 0
                ? $"Готово: обработано {completed} фото.\n📝 Отчёт для менеджера сохранён рядом с результатом."
                : $"Готово: обработано {completed}, позиций с замечаниями: {issues}, ошибок Photoshop: {failed}.\n📝 Причины записаны в отчёте для менеджера.";
            var processedFolders = _reportEntries.Where(entry => entry.ProcessedImages > 0 && entry.Status != "Не выбрано")
                .Select(entry => ReplaceMode.IsChecked == true ? entry.FolderPath
                    : Path.Combine(_outputPath!, SanitizeDirectoryName(Path.GetFileName(entry.FolderPath))));
            ShowNotice(message, failed == 0 && issues == 0, showReport: true, folders: processedFolders);
        }
        catch (OperationCanceledException)
        {
            if (IsVideosOnly)
            {
                runFinalized = true;
                ShowNotice("Загрузка видео остановлена. Готовые ролики сохранены.", null, folders: [downloadRoot]);
                return;
            }
            foreach (var entry in _reportEntries.Where(entry => entry.Status == "Ожидает обработки"))
            {
                entry.Status = "Остановлено";
                entry.Reason = AppendReason(entry.Reason, "Обработка остановлена пользователем.");
            }
            var workDuration = _accumulatedWorkDuration + operationTimer.Elapsed;
            var reports = SaveReport(reportDirectory, downloadOnly, workDuration);
            _lastReportPath = reports.TextPath;
            runFinalized = true;
            ShowNotice($"Остановлено. Успешно обработано {completed} фото.\n📝 Отчёт сохранён.", null, showReport: true, folders: isImportStage ? [downloadRoot] : null);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Ошибка выполнения", ex);
            if (IsVideosOnly)
            {
                runFinalized = true;
                ShowNotice($"Ошибка загрузки видео: {ex.Message}", false);
                return;
            }
            if (_reportEntries.Count == 0)
            {
                _reportEntries.Add(new ProcessingReportEntry
                {
                    Source = IsArticleMode ? ArticleSource : "Папки",
                    Status = "Ошибка",
                    Reason = ex.Message
                });
            }
            try
            {
                var workDuration = _accumulatedWorkDuration + operationTimer.Elapsed;
                var reports = SaveReport(reportDirectory, downloadOnly, workDuration);
                _lastReportPath = reports.TextPath;
                runFinalized = true;
            }
            catch (Exception reportException)
            {
                AppLogger.Error("Не удалось сохранить отчёт", reportException);
            }
            ShowNotice($"Не удалось завершить обработку: {ex.Message}", false, showReport: _lastReportPath is not null);
        }
        finally
        {
            _isProcessing = false;
            _activeActionText = null;
            _runCancellation?.Dispose();
            _runCancellation = null;
            if (runFinalized) ResetRunTiming();
            RefreshPhotoshopStatus();
            RefreshControls();
        }
    }

    private void MarkDownloadOnlyComplete()
    {
        foreach (var pack in Packs)
        {
            if (!_reportsByPackPath.TryGetValue(pack.SourcePath, out var report)) continue;
            var status = report.Source == "Локальный каталог" ? "Скопировано" : "Скачано";
            pack.Status = $"{status} · {pack.TotalCount} фото";
            pack.Progress = 100;
            pack.IsComplete = true;
            pack.HasError = report.HasInputErrors;
            if (pack.HasError) pack.Status = "Выгрузка с ошибками";
            report.Status = pack.HasError ? "Частично готово" : status;
            report.ProcessedImages = 0;
            report.ProcessingErrors = 0;
            if (!pack.HasError) report.Reason = string.Empty;
        }
    }

    private ReportFiles SaveReport(string directory, bool downloadOnly, TimeSpan workDuration) =>
        _reportService.Save(
            _reportEntries,
            directory,
            new ReportRunSummary(
                _sessionStartedAt ?? DateTime.Now,
                DateTime.Now,
                workDuration,
                downloadOnly));

    private void ResetRunTiming()
    {
        _sessionStartedAt = null;
        _accumulatedWorkDuration = TimeSpan.Zero;
    }

    private async Task<(int Completed, int Failed)> ProcessPacksAsync(double progressOffset, CancellationToken cancellationToken)
    {
        var selectedPacks = Packs.Where(pack => pack.IsSelected).ToList();
        foreach (var skippedPack in Packs.Where(pack => !pack.IsSelected))
        {
            skippedPack.IsComplete = false;
            skippedPack.HasError = false;
            skippedPack.Status = "Не выбран";
            if (_reportsByPackPath.TryGetValue(skippedPack.SourcePath, out var skippedReport))
            {
                skippedReport.Status = "Не выбрано";
                skippedReport.Reason = AppendReason(skippedReport.Reason, "Папка снята с обработки пользователем.");
            }
        }

        var processable = selectedPacks.SelectMany(pack => pack.Photos).Count(photo => photo.Droplet is not null);
        var progressSpan = 100 - progressOffset;
        var completed = 0;
        var failed = 0;

        foreach (var pack in selectedPacks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ready = pack.Photos.Where(photo => photo.Droplet is not null).ToList();
            var report = _reportsByPackPath.GetValueOrDefault(pack.SourcePath);
            if (ready.Count == 0)
            {
                pack.HasError = true;
                pack.Status = "Пропущен · нет подходящих фото";
                pack.Progress = 100;
                if (report is not null) report.Status = "Пропущено";
                continue;
            }

            var packCompleted = 0;
            var packFailed = 0;
            pack.IsComplete = false;
            pack.HasError = false;

            foreach (var photo in ready)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var number = packCompleted + packFailed + 1;
                pack.Status = $"{Path.GetFileName(photo.SourcePath)} · {number}/{ready.Count}";
                _activeActionText = $"Photoshop · {completed + failed + 1}/{processable}";
                RefreshControls();
                var targetPath = PrepareTargetPath(pack, photo);

                try
                {
                    AppLogger.Info($"Старт: {targetPath}; droplet={photo.Droplet}; foreground={photo.ForegroundRatio:F3}; edge={photo.EdgeTouchScore:F3}");
                    await _dropletRunner.ProcessAsync(targetPath, photo.Droplet!.Value, cancellationToken);
                    packCompleted++;
                    completed++;
                    AppLogger.Info($"Готово: {targetPath}");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    packFailed++;
                    failed++;
                    if (report is not null)
                        report.Reason = AppendReason(report.Reason, $"{Path.GetFileName(photo.SourcePath)}: {ex.Message}");
                    AppLogger.Error($"Ошибка обработки {targetPath}", ex);
                }

                pack.Progress = (packCompleted + packFailed) * 100.0 / ready.Count;
                OverallProgress.Value = processable == 0
                    ? 100
                    : progressOffset + (completed + failed) * progressSpan / processable;
            }

            pack.IsComplete = packFailed == 0;
            pack.HasError = packFailed > 0 || pack.UnsupportedCount > 0 || report?.HasInputErrors == true;
            pack.Status = packFailed == 0
                ? pack.UnsupportedCount == 0 ? $"Готово · {packCompleted}" : $"Готово · {packCompleted}, пропуск · {pack.UnsupportedCount}"
                : $"Готово · {packCompleted}, ошибок · {packFailed}";

            if (report?.HasInputErrors == true) pack.Status += " · ошибки загрузки или чтения";

            if (report is not null)
            {
                report.ProcessedImages = packCompleted;
                report.ProcessingErrors = packFailed;
                report.Status = packFailed > 0
                    ? "Ошибка"
                    : pack.HasError ? "Частично готово" : "Готово";
            }
        }

        OverallProgress.Value = 100;
        return (completed, failed);
    }

    private string PrepareTargetPath(ProductPack pack, PhotoItem photo)
    {
        if (ReplaceMode.IsChecked == true) return photo.SourcePath;
        var packDestination = Path.Combine(_outputPath!, SanitizeDirectoryName(pack.Name));
        var destination = Path.Combine(packDestination, photo.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(photo.SourcePath, destination, true);
        return destination;
    }

    private void ValidateOutputSelection()
    {
        if (FolderMode.IsChecked != true) return;
        if (string.IsNullOrWhiteSpace(_outputPath))
            throw new InvalidOperationException("Выберите папку для сохранения.");

        var outputRoot = Path.GetFullPath(_outputPath);
        foreach (var pack in Packs.Where(pack => pack.IsSelected))
        {
            var sourceRoot = Path.GetFullPath(pack.SourcePath);
            var packDestination = Path.Combine(outputRoot, SanitizeDirectoryName(pack.Name));
            if (IsSameOrChild(outputRoot, sourceRoot) ||
                string.Equals(packDestination.TrimEnd('\\'), sourceRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Папка сохранения пересекается с исходным паком «{pack.Name}». Выберите другую папку.");
        }
    }

    private string GetReportDirectory()
    {
        if (IsArticleMode && Packs.Count == 0) return Path.Combine(_downloadPath, "Отчёты WB Dropp");
        if (FolderMode.IsChecked == true && !string.IsNullOrWhiteSpace(_outputPath))
            return Path.Combine(_outputPath, "Отчёты WB Dropp");
        if (IsArticleMode) return Path.Combine(_downloadPath, "Отчёты WB Dropp");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "WB Dropp", "Отчёты");
    }

    private static bool IsSameOrChild(string candidate, string parent)
    {
        candidate = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        parent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return candidate.StartsWith(parent, StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeDirectoryName(string name)
    {
        foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        return name;
    }

    private static string BuildFormatSummary(ProductPack pack)
    {
        var parts = new List<string>();
        if (pack.ModernCount > 0) parts.Add($"1400×1050: {pack.ModernCount}");
        if (pack.LegacyCount > 0) parts.Add($"1000×750: {pack.LegacyCount}");
        if (pack.UnsupportedCount > 0) parts.Add($"другие размеры: {pack.UnsupportedCount}");
        return parts.Count == 0 ? "Нет изображений" : string.Join(", ", parts);
    }

    private static string ExtractArticle(string folderName) =>
        ArticleParser.Parse(folderName).FirstOrDefault() ?? folderName;

    private static string AppendReason(string current, string addition) =>
        string.IsNullOrWhiteSpace(current) ? addition : current + "; " + addition;

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        CancelButton.Content = "Останавливаем…";
        _runCancellation?.Cancel();
    }

    private static void SetResultFolders(Button button, IEnumerable<string>? folders)
    {
        var paths = folders?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
        button.Tag = paths;
        button.Visibility = paths.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenResultFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string[] paths } button || paths.Length == 0) return;
        if (paths.Length == 1)
        {
            OpenResultFolder(paths[0]);
            return;
        }

        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var path in paths)
        {
            var item = new MenuItem { Header = new TextBlock { Text = path, MaxWidth = 520, TextWrapping = TextWrapping.Wrap } };
            item.Click += (_, _) => OpenResultFolder(path);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void OpenResultFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"Папка недоступна: {path}");
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true, Verb = "open" });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, ex.Message, "Не удалось открыть папку", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CopyMissing_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, ReportService.MissingArticles(_reportEntries)));
            CopyMissingButton.Content = "Список скопирован";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, "Буфер обмена занят. Повторите копирование или откройте отчёт.");
        }
    }

    private void OpenReport_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastReportPath) || !File.Exists(_lastReportPath)) return;
        Process.Start(new ProcessStartInfo { FileName = _lastReportPath, UseShellExecute = true });
    }

    private void ShowNotice(string message, bool? success, bool showReport = false, IEnumerable<string>? folders = null)
    {
        var missing = ReportService.MissingArticles(_reportEntries);
        CopyMissingButton.Visibility = showReport && missing.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CopyMissingButton.Content = $"Скопировать ненайденные · {missing.Length}";
        SetResultFolders(OpenRunFolder, folders);
        RunNoticeText.Text = message;
        RunNoticeMark.Tag = success switch { true => "Success", false => "Error", null => null };
        RunNoticeText.Foreground = BrushFrom(success switch { true => "#166534", false => "#991B1B", null => "#525252" });
        RunNotice.Background = BrushFrom(success switch { true => "#F0FDF4", false => "#FEF2F2", null => "#F4F4F2" });
        OpenReportButton.Visibility = showReport && _lastReportPath is not null ? Visibility.Visible : Visibility.Collapsed;
        RunNotice.Visibility = Visibility.Visible;

        if (!SystemParameters.ClientAreaAnimation) return;
        RunNotice.Opacity = 0;
        RunNotice.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private void RefreshControls()
    {
        if (StartButton is null) return;
        var selectedPacks = Packs.Where(pack => pack.IsSelected).ToList();
        var selectedReady = selectedPacks.Sum(pack => pack.ReadyCount);
        var closeUps = selectedPacks.Sum(pack => pack.CloseUpCount);
        var unsupported = selectedPacks.Sum(pack => pack.UnsupportedCount);
        var articles = IsArticleMode ? ArticleParser.Parse(ArticlesInput.Text).Count : 0;
        var importStage = IsArticleMode && Packs.Count == 0;
        var downloadOnly = importStage && DownloadOnlyCheckBox.IsChecked == true;
        var completedDownloadOnly = IsArticleMode && Packs.Count > 0 && DownloadOnlyCheckBox.IsChecked == true;

        EmptyState.Visibility = Packs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = (Packs.Count > 0 || (IsArticleMode && articles > 0)) && !_isProcessing && !_isScanning;
        AddFolderButton.IsEnabled = !_isProcessing && !_isScanning;
        ArticlesInput.IsEnabled = !_isProcessing && Packs.Count == 0;
        VideosOnlyCheckBox.IsEnabled = !_isProcessing && Packs.Count == 0;
        IncludeVideosCheckBox.IsEnabled = !IsVideosOnly && !_isProcessing && Packs.Count == 0;
        DownloadOnlyCheckBox.IsEnabled = !IsVideosOnly && !_isProcessing && Packs.Count == 0;
        SitePanel.IsEnabled = !_isProcessing;
        FoldersSourceMode.IsEnabled = !_isProcessing && !_isScanning;
        FinalSourceMode.IsEnabled = !_isProcessing && !_isScanning;
        FallbackCheckBox.IsEnabled = LocalCatalogHeader.IsEnabled = !_isProcessing && Packs.Count == 0;
        LocalSourceMode.IsEnabled = SiteSourceMode.IsEnabled = !_isProcessing && !_isScanning;
        ReplaceMode.IsEnabled = !_isProcessing;
        FolderMode.IsEnabled = !_isProcessing;
        OutputFolderPanel.IsEnabled = !_isProcessing;
        PackList.IsEnabled = !_isProcessing && !_isScanning && !completedDownloadOnly;
        SelectAllCheckBox.Visibility = Packs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectAllCheckBox.IsEnabled = !_isProcessing && !_isScanning && !completedDownloadOnly;
        _suppressSelectionEvents = true;
        SelectAllCheckBox.IsChecked = Packs.Count > 0 && selectedPacks.Count == Packs.Count;
        SelectAllCheckBox.Content = $"Все паки · {selectedPacks.Count}/{Packs.Count}";
        _suppressSelectionEvents = false;
        UpdateButton.IsEnabled = _downloadedUpdate is not null && !_isProcessing && !_isScanning && !_isUpdateDownloading;

        var catalogReady = (!IsSiteMode || _catalog != null) &&
            (!(IsLocalMode || UseCatalogFallback) || _localCatalogPath != null);
        var hasSource = !completedDownloadOnly && (importStage ? articles > 0 && catalogReady : selectedReady > 0);
        var outputReady = importStage || FolderMode.IsChecked != true || !string.IsNullOrWhiteSpace(_outputPath);
        StartButton.IsEnabled = hasSource && !_isScanning && !_isProcessing &&
                                outputReady;
        CancelButton.Visibility = _isProcessing ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = _isProcessing;
        if (_isProcessing) CancelButton.Content = IsLocalMode && importStage ? "Остановить копирование" : IsVideosOnly ? "Остановить загрузку" : "Остановить после текущего фото";

        StartButton.Content = _isProcessing
            ? _activeActionText ?? "Выполняется…"
            : _isScanning
                ? "Анализируем фотографии…"
                : importStage
                    ? articles > 0
                        ? IsLocalMode ? $"Скопировать паки · {articles}" : IsVideosOnly ? $"Скачать видео · {articles}" : downloadOnly ? $"Выгрузить · {articles}" : $"Скачать паки · {articles}"
                        : "Введите артикулы"
                    : completedDownloadOnly
                        ? "Выгрузка завершена"
                        : selectedReady > 0 ? $"Обработать {selectedReady} фото" : "Выберите паки";

        SummaryText.Text = IsArticleMode
            ? Packs.Count == 0
                ? articles == 0 ? "Введите или импортируйте артикулы" : $"Артикулов в очереди: {articles}"
                : $"Выбрано: {selectedPacks.Count}/{Packs.Count}   •   к обработке: {selectedReady}   •   крупняк: {closeUps}" +
                  (unsupported > 0 ? $"   •   пропуск: {unsupported}" : string.Empty)
            : Packs.Count == 0
                ? "Добавьте папки с фотографиями"
                : $"Выбрано: {selectedPacks.Count}/{Packs.Count}   •   к обработке: {selectedReady}   •   крупняк: {closeUps}" +
                  (unsupported > 0 ? $"   •   пропуск: {unsupported}" : string.Empty);
    }

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            var update = await _updateService.CheckAsync(_windowCancellation.Token);
            if (update is null) return;

            _isUpdateDownloading = true;
            UpdateButton.Visibility = Visibility.Visible;
            UpdateButton.IsEnabled = false;
            UpdateButton.Content = $"Скачиваем v{update.Version.ToString(3)} · 0%";

            var progress = new Progress<int>(percent =>
            {
                UpdateButton.Content = $"Скачиваем v{update.Version.ToString(3)} · {percent}%";
            });
            _downloadedUpdate = await _updateService.DownloadAsync(update, progress, _windowCancellation.Token);
            UpdateButton.Content = $"Установить v{update.Version.ToString(3)}";
            UpdateButton.ToolTip = "Обновление уже скачано и готово к установке";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            UpdateButton.Visibility = Visibility.Collapsed;
            AppLogger.Error("Не удалось проверить или скачать обновление", ex);
        }
        finally
        {
            _isUpdateDownloading = false;
            RefreshControls();
        }
    }

    private void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadedUpdate is null || _isProcessing || _isScanning) return;
        var version = _downloadedUpdate.Release.Version.ToString(3);
        var answer = MessageBox.Show(this,
            $"Обновление {version} уже скачано. Установить его сейчас?\n\nWB Dropp закроется, заменит файлы и запустится снова.",
            "Обновление WB Dropp",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            _updateService.InstallAndRestart(_downloadedUpdate);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Не удалось запустить установку обновления", ex);
            ShowNotice($"Не удалось установить обновление: {ex.Message}", false);
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) ToggleMaximize();
        else if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isProcessing)
        {
            var answer = MessageBox.Show(this,
                IsFinalMode ? "Остановить итоговую проверку и закрыть WB Dropp?" : "Сейчас идёт загрузка или обработка Photoshop. Закрыть WB Dropp и остановить очередь?",
                "WB Dropp", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _runCancellation?.Cancel();
            if (IsFinalMode)
            {
                _closeAfterCheck = true;
                e.Cancel = true;
                return;
            }
        }
        _windowCancellation.Cancel();
    }

    private static SolidColorBrush BrushFrom(string color) =>
        new((Color)ColorConverter.ConvertFromString(color));

    private sealed record ScanResult(List<PhotoItem> Photos, List<string> Errors);
}
