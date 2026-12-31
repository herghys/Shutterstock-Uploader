using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ShutterstockUploader.Models;
using ShutterstockUploader.Services;

namespace ShutterstockUploader;

public partial class MainWindow : Window
{
    private readonly ConfigService _configService;
    private readonly EncryptedCredentialStore _credentialStore;
    private readonly DatabaseService _databaseService;
    private readonly LocalScannerService _scannerService;
    private readonly FtpsService _ftpsService;
    private readonly LocalSyncServer _syncServer;

    private AppConfig _config;
    private FtpCredentials? _credentials;

    private readonly List<MediaItem> _allItems = [];
    private ObservableCollection<MediaItem> _filteredItems = [];
    private readonly ObservableCollection<RemoteFtpItem> _remoteItems = [];
    private readonly ObservableCollection<PortfolioItemRow> _portfolioItems = [];
    private Dictionary<string, PortfolioItemRow> _portfolioMap = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, int> _latestTabCounts = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<FilterOption> _allCategoryOptions = [];
    private readonly List<FilterOption> _allTagOptions = [];
    private readonly ObservableCollection<FilterOption> _typeFilterOptions = [];
    private readonly ObservableCollection<FilterOption> _stateFilterOptions = [];
    private readonly ObservableCollection<FilterOption> _visibleCategoryOptions = [];
    private readonly ObservableCollection<FilterOption> _visibleTagOptions = [];
    private readonly ObservableCollection<RemoteTreeNode> _remoteTreeRoots = [];
    private bool _filterDefaultsApplied;
    private bool _filterCommitRequested;
    private Dictionary<string, bool?> _snapTypes = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, bool?> _snapStates = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, bool?> _snapCats = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, bool?> _snapTags = new(StringComparer.OrdinalIgnoreCase);
    private bool _snapCatAll;
    private bool _snapTagAll;

    private sealed class RemoteTreeNode
    {
        public required string Name { get; init; }
        public required string FullPath { get; init; }
        public bool IsPlaceholder { get; init; }
        public bool IsLoaded { get; set; }
        public bool IsExpanded { get; set; }
        public ObservableCollection<RemoteTreeNode> Children { get; } = [];
    }

    private sealed class FilterOption
    {
        public required string Name { get; init; }
        public int Count { get; init; }
        public bool IsSelected { get; set; }
        /// <summary>false = off, true = include, null = exclude (NOT)</summary>
        public bool? FilterState { get; set; } = false;
        public string CountDisplay => $"({Count})";
    }
    private HashSet<string> _remoteFileNames = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, UploadedRecord> _uploadedMap = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _uploadCts;
    private CancellationTokenSource? _previewCts;
    private MediaItem? _previewItem;
    private bool _isUploading;
    private string _currentRemoteDir = "/";

    private static readonly HashSet<string> PreviewableImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp"
    };

    public MainWindow()
        : this(new ConfigService(), null, null, new FtpsService(), null, null)
    {
    }

    public MainWindow(
        ConfigService configService,
        EncryptedCredentialStore? credentialStore,
        DatabaseService? databaseService,
        FtpsService ftpsService,
        AppConfig? config,
        FtpCredentials? credentials)
    {
        InitializeComponent();

        _configService = configService;
        _credentialStore = credentialStore ?? new EncryptedCredentialStore(_configService.AppDataFolder);
        _databaseService = databaseService ?? new DatabaseService(_configService.AppDataFolder);
        _scannerService = new LocalScannerService();
        _ftpsService = ftpsService;
        _syncServer = new LocalSyncServer(_databaseService, _configService.AppDataFolder);
        _syncServer.SyncReceived += OnUserscriptSyncReceived;

        _config = config ?? _configService.Load();
        _credentials = credentials ?? _credentialStore.Load();

        LocalFilesGrid.ItemsSource = _filteredItems;
        RemoteFilesGrid.ItemsSource = _remoteItems;
        PortfolioGrid.ItemsSource = _portfolioItems;
        TypeFilterList.ItemsSource = _typeFilterOptions;
        StateFilterList.ItemsSource = _stateFilterOptions;
        CategoryFilterList.ItemsSource = _visibleCategoryOptions;
        TagFilterList.ItemsSource = _visibleTagOptions;
        RemoteDirTree.ItemsSource = _remoteTreeRoots;
        InitRemoteTreeRoot();
    }

    private void InitRemoteTreeRoot()
    {
        _remoteTreeRoots.Clear();
        var root = new RemoteTreeNode { Name = "/ (root)", FullPath = "/" };
        root.Children.Add(new RemoteTreeNode { Name = "Loading…", FullPath = string.Empty, IsPlaceholder = true });
        _remoteTreeRoots.Add(root);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // Enable native horizontal touchpad swipe & tilt-wheel (WM_MOUSEHWHEEL) + Shift+Wheel
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(WindowMessageHook);
        PreviewMouseWheel += MainWindow_PreviewMouseWheel;

        await _databaseService.InitializeAsync();
        _syncServer.Start();
        await RefreshPortfolioFromDbAsync();
        UpdateHeaderInfo();

        if (_config.AutoScanOnStartup)
        {
            await AutoSyncOnStartupAsync();
        }
    }

    private async Task AutoSyncOnStartupAsync()
    {
        try
        {
            _config.EnsureAllFoldersExist();

            // 1. Silently import uploaded history from Uploaded folder & Metadata CSV/Excel files into SQLite
            var folderRecords = await Task.Run(() => _scannerService.ReadUploadedFolder(_config.ResolvedUploadedPath));
            var metaUploaded = await Task.Run(() => _scannerService.ReadAllUploadedFromMetadata(_config));
            var combined = folderRecords.Concat(metaUploaded).ToList();
            if (combined.Count > 0)
                await _databaseService.BulkInsertIfMissingAsync(combined);

            // 2. Scan all local folders & merge CSV/Excel metadata + portfolio states
            await ScanAndReconcileAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Auto-sync error: {ex.Message}";
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.RemoveHook(WindowMessageHook);
        PreviewMouseWheel -= MainWindow_PreviewMouseWheel;

        _syncServer.SyncReceived -= OnUserscriptSyncReceived;
        _syncServer.Dispose();
    }

    private const int WM_MOUSEHWHEEL = 0x020E;

    private IntPtr WindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEHWHEEL)
        {
            var delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            var sv = FindScrollViewerUnderMouse();
            if (sv is not null && sv.ScrollableWidth > 0)
            {
                sv.ScrollToHorizontalOffset(sv.HorizontalOffset + delta * 0.5);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void MainWindow_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            return;

        var sv = FindScrollViewerUnderMouse();
        if (sv is not null && sv.ScrollableWidth > 0)
        {
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta * 0.5);
            e.Handled = true;
        }
    }

    private ScrollViewer? FindScrollViewerUnderMouse()
    {
        var element = Mouse.DirectlyOver as DependencyObject;
        while (element is not null)
        {
            if (element is ScrollViewer sv && sv.ScrollableWidth > 0)
                return sv;
            element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }
        return null;
    }

    private void OnUserscriptSyncReceived(PortfolioSyncPayload payload, int upserted, DateTime syncedAtUtc)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            await RefreshPortfolioFromDbAsync();
            ApplyPortfolioToLocalItems();
            var moved = _config.AutoMoveByStatus ? await AutoMoveItemsByPortalStateAsync() : 0;
            if (moved > 0)
            {
                await ScanAndReconcileAsync();
                StatusText.Text = $"Userscript synced {upserted} item(s) and moved {moved} file(s).";
            }
            else
            {
                RebuildFilterOptions();
                ApplyFilter();
                UpdateStats();
                StatusText.Text = $"Userscript synced {upserted} item(s) from '{payload.Tab}' tab at {syncedAtUtc.ToLocalTime():HH:mm:ss}.";
            }
            UpdateHeaderInfo();
        });
    }

    private Task<int> AutoMoveItemsByPortalStateAsync()
    {
        var moved = 0;
        foreach (var item in _allItems.ToList())
        {
            if (item.Category is "Scrap" or "Flagged" or "Unprocessed")
                continue;

            var targetFolder = _config.GetTargetFolderForState(item.State);
            if (!string.IsNullOrWhiteSpace(targetFolder) && TryMoveFileToFolder(item.FullPath, targetFolder, out _))
                moved++;
        }

        return Task.FromResult(moved);
    }

    private async void SyncFoldersByState_Click(object sender, RoutedEventArgs e)
    {
        var toMove = new List<(MediaItem Item, string TargetDir)>();
        foreach (var item in _allItems)
        {
            var targetFolder = _config.GetTargetFolderForState(item.State);
            if (string.IsNullOrWhiteSpace(targetFolder) || !File.Exists(item.FullPath))
                continue;

            var srcDir = Path.GetFullPath(Path.GetDirectoryName(item.FullPath) ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar);
            var dstDir = Path.GetFullPath(targetFolder).TrimEnd(Path.DirectorySeparatorChar);
            if (!srcDir.Equals(dstDir, StringComparison.OrdinalIgnoreCase))
                toMove.Add((item, dstDir));
        }

        if (toMove.Count == 0)
        {
            StatusText.Text = "All files are already in their designated state folders.";
            return;
        }

        var summary = string.Join("\n", toMove
            .GroupBy(x => x.Item.StateDisplay)
            .OrderBy(g => g.Key)
            .Select(g => $"• {g.Key}: {g.Count()} file(s) → {Path.GetFileName(g.First().TargetDir)}\\"));

        var confirm = MessageBox.Show(this,
            $"Move {toMove.Count} file(s) to their designated state folders?\n\n{summary}",
            "Sync Folders by State",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        var moved = 0;
        var skipped = 0;
        foreach (var (item, targetDir) in toMove)
        {
            if (TryMoveFileToFolder(item.FullPath, targetDir, out _))
                moved++;
            else
                skipped++;
        }

        await ScanAndReconcileAsync();
        StatusText.Text = skipped == 0
            ? $"Synced folders: moved {moved} file(s) to their state folders."
            : $"Synced folders: moved {moved} file(s), skipped {skipped} (already existed).";
    }

    private static bool TryMoveFileToFolder(string sourcePath, string targetFolder, out string? destinationPath)
    {
        destinationPath = null;
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetFolder))
            return false;
        if (!File.Exists(sourcePath))
            return false;

        try
        {
            var srcDir = Path.GetFullPath(Path.GetDirectoryName(sourcePath) ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar);
            var dstDir = Path.GetFullPath(targetFolder).TrimEnd(Path.DirectorySeparatorChar);
            if (srcDir.Equals(dstDir, StringComparison.OrdinalIgnoreCase))
                return false; // Already in target folder

            Directory.CreateDirectory(dstDir);
            var dest = Path.Combine(dstDir, Path.GetFileName(sourcePath));
            if (File.Exists(dest))
                return false; // Never overwrite an existing file silently

            File.Move(sourcePath, dest);
            destinationPath = dest;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task RefreshPortfolioFromDbAsync()
    {
        var items = await _databaseService.GetPortfolioItemsAsync();
        _latestTabCounts = await _databaseService.GetLatestTabCountsAsync();

        var localPathMap = _allItems
            .GroupBy(i => i.FileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().FullPath, StringComparer.OrdinalIgnoreCase);

        _portfolioItems.Clear();
        _portfolioMap = new Dictionary<string, PortfolioItemRow>(StringComparer.OrdinalIgnoreCase);

        // Prefer API records (with ShutterstockId) over ID-less rows for the same filename
        var ordered = items
            .OrderByDescending(r => !string.IsNullOrWhiteSpace(r.ShutterstockId))
            .ThenByDescending(r => r.LastSeenUtc)
            .ToList();

        foreach (var row in ordered)
        {
            // Skip truncated DOM rows without an ID when we already have an API row with full filename
            if (string.IsNullOrWhiteSpace(row.ShutterstockId) &&
                (row.FileName.Contains("...") || row.FileName.Contains('…')))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(row.FileName) && _portfolioMap.ContainsKey(row.FileName))
                continue;

            if (!string.IsNullOrWhiteSpace(row.FileName) && localPathMap.TryGetValue(row.FileName, out var localPath))
            {
                row.MatchedLocally = true;
                row.LocalPath = localPath;
            }

            _portfolioItems.Add(row);

            if (!string.IsNullOrWhiteSpace(row.FileName))
                _portfolioMap[row.FileName] = row;
        }
    }

    private void DataGrid_LoadingRow(object sender, DataGridRowEventArgs e)
    {
        e.Row.Header = (e.Row.GetIndex() + 1).ToString();
    }

    private void ApplyPortfolioToLocalItems()
    {
        foreach (var item in _allItems)
        {
            var pRow = FindPortfolioMatch(item.FileName);
            if (pRow is not null)
            {
                item.PortalStatus = pRow.StateLabel;
                item.RejectionReason = pRow.RejectionReason;
            }
            item.State = ResolveWorkflowState(item, pRow);
        }
    }

    private static WorkflowState ResolveWorkflowState(MediaItem item, PortfolioItemRow? portalRow)
    {
        // 1. Explicit SQLite / portal state always wins over folder name
        if (portalRow is not null)
        {
            var ts = (portalRow.TabState ?? string.Empty).ToLowerInvariant();
            var st = (portalRow.StatusText ?? string.Empty).ToLowerInvariant();

            if (ts == "rejected" || st.Contains("reject") || st.Contains("declin"))
                return WorkflowState.Rejected;
            if (st.Contains("data licensing"))
                return WorkflowState.DataLicensingOnly;
            if (ts is "accepted" or "catalog" || st.Contains("accept") || st.Contains("approv") || st.Contains("live"))
                return WorkflowState.Accepted;
            if (st.Contains("resubmitted"))
                return WorkflowState.Resubmitted;
                if (ts == "on_hold" || st.Contains("on hold"))
                return WorkflowState.OnHold;
            if (ts == "correction" || st == "returned" || st.Contains("correction needed"))
                return WorkflowState.CorrectionNeeded;
            if (ts == "pending" || st.Contains("pending") || st.Contains("in review"))
                return WorkflowState.PendingReview;
            if (st.Contains("ready to submit") || st.Contains("ready_to_submit"))
                return WorkflowState.ReadyToSubmit;
            if (st.Contains("needs attention") || st.Contains("needs_attention") || ts == "not_submitted")
                return WorkflowState.NeedsAttention;
        }

        // 2. Folder fallback only when no explicit state exists
        var parentDir = Path.GetDirectoryName(item.FullPath) ?? string.Empty;
        if (parentDir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(seg => seg.Equals("OnHold", StringComparison.OrdinalIgnoreCase) || seg.Equals("On Hold", StringComparison.OrdinalIgnoreCase)))
            return WorkflowState.OnHold;
        if (item.Category.Equals("Scrap", StringComparison.OrdinalIgnoreCase))
            return WorkflowState.Scrap;
        if (item.Category.Equals("Flagged", StringComparison.OrdinalIgnoreCase))
            return WorkflowState.Flagged;
        if (item.Category.Equals("Rejected", StringComparison.OrdinalIgnoreCase))
            return WorkflowState.Rejected;
        if (item.Category.Equals("DataLicensing", StringComparison.OrdinalIgnoreCase))
            return WorkflowState.DataLicensingOnly;
        if (item.Category.Equals("Correction", StringComparison.OrdinalIgnoreCase))
            return WorkflowState.CorrectionNeeded;
        if (item.Category.Equals("Accepted", StringComparison.OrdinalIgnoreCase))
            return WorkflowState.Accepted;
        if (item.Category.Equals("Pending", StringComparison.OrdinalIgnoreCase))
            return WorkflowState.PendingReview;

        // 3. Uploaded items split cleanly by metadata completeness
        if (item.IsAlreadyUploaded)
            return item.HasCompleteMetadata ? WorkflowState.ReadyToSubmit : WorkflowState.NeedsAttention;

        return WorkflowState.Draft;
    }

    private PortfolioItemRow? FindPortfolioMatch(string localFileName)
    {
        if (_portfolioMap.TryGetValue(localFileName, out var exact))
            return exact;

        // Fallback: match truncated portal names like "pink-caladiu...rden-sky.jpg"
        // or correction-history names like "4280223099 - Editorial_in...ing-sign.jpg"
        foreach (var row in _portfolioItems)
        {
            if (string.IsNullOrWhiteSpace(row.FileName))
                continue;

            var candidate = row.FileName;
            var dashIdx = candidate.IndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx > 0 && candidate[..dashIdx].All(char.IsDigit))
                candidate = candidate[(dashIdx + 3)..].Trim();

            if (localFileName.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                return row;

            var normalized = candidate.Replace('…', '.');
            var ellipsisIdx = normalized.IndexOf("...", StringComparison.Ordinal);
            if (ellipsisIdx <= 0)
                continue;

            var prefix = normalized[..ellipsisIdx];
            var suffix = normalized[(ellipsisIdx + 3)..];
            if (prefix.Length >= 4 && suffix.Length >= 4 &&
                localFileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                localFileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return row;
            }
        }

        return null;
    }

    private void UpdateHeaderInfo()
    {
        var hasCreds = _credentials?.HasCredentials == true;
        LoginDot.Fill = hasCreds
            ? new SolidColorBrush(Color.FromRgb(16, 185, 129))
            : new SolidColorBrush(Color.FromRgb(156, 163, 175));

        ConnectionStatusText.Text = hasCreds ? "FTPS ready" : "Not signed in";
        ConnectionStatusText.ToolTip = hasCreds
            ? $"Saved login: {_credentials!.Username} @ {_credentials.Host}\nBase folder: {_config.BaseFolder}"
            : "Open Settings to configure your Shutterstock login.";

        SyncDot.Fill = _syncServer.IsRunning
            ? new SolidColorBrush(Color.FromRgb(16, 185, 129))
            : new SolidColorBrush(Color.FromRgb(156, 163, 175));
        BrowserSyncBtn.ToolTip = _syncServer.IsRunning
            ? $"Browser sync ready (127.0.0.1:47821)\nSynced items: {_portfolioItems.Count}\nClick to copy userscript or import JSON."
            : "Browser sync listener offline.";

        UpdateStats();
    }

    private async Task ScanAndReconcileAsync()
    {
        StatusText.Text = "Scanning folders…";
        try
        {
            _config.EnsureAllFoldersExist();
            _uploadedMap = await _databaseService.GetAllUploadedMapAsync();
            var scanned = await Task.Run(() => _scannerService.ScanMediaFolders(_config));

            // Also read Uploaded folder & CSV in memory (without mutating SQLite unless user clicks Sync Uploaded)
            var folderRecords = await Task.Run(() => _scannerService.ReadUploadedFolder(_config.ResolvedUploadedPath));
            var csvRecords = await Task.Run(() => _scannerService.ReadAllUploadedFromMetadata(_config));
            var metadataMap = await Task.Run(() => _scannerService.ReadMetadataFromCsvs(_config));
            var metadataOverrides = await _databaseService.GetAllMetadataOverridesAsync();

            // SQLite user edits take precedence over CSV/Excel metadata
            foreach (var kv in metadataOverrides)
                metadataMap[kv.Key] = new MediaMetadata(kv.Key, kv.Value.Description, kv.Value.Categories, kv.Value.Tags);

            var folderMap = folderRecords.ToDictionary(r => r.FileName, StringComparer.OrdinalIgnoreCase);
            var csvMap = csvRecords.ToDictionary(r => r.FileName, StringComparer.OrdinalIgnoreCase);

            _allItems.Clear();
            foreach (var item in scanned)
            {
                if (metadataMap.TryGetValue(item.FileName, out var meta))
                {
                    item.Description = meta.Description;
                    item.MetadataCategories = meta.Categories;
                    item.Tags = meta.Tags;
                }

                if (_uploadedMap.TryGetValue(item.FileName, out var dbRec))
                {
                    item.Status = UploadStatus.Uploaded;
                    item.UploadedSource = string.IsNullOrWhiteSpace(dbRec.Source) ? "DB" : dbRec.Source;
                    item.UploadedAt = dbRec.UploadedAtUtc;
                    item.Progress = 100;
                }
                else if (folderMap.TryGetValue(item.FileName, out var fRec))
                {
                    item.Status = UploadStatus.Uploaded;
                    item.UploadedSource = "Folder";
                    item.UploadedAt = fRec.UploadedAtUtc;
                    item.Progress = 100;
                }
                else if (csvMap.TryGetValue(item.FileName, out var cRec))
                {
                    item.Status = UploadStatus.Uploaded;
                    item.UploadedSource = "CSV";
                    item.UploadedAt = cRec.UploadedAtUtc;
                    item.Progress = 100;
                }

                item.ExistsOnRemoteFtps = _remoteFileNames.Contains(item.FileName);
                var pRow = FindPortfolioMatch(item.FileName);
                if (pRow is not null)
                {
                    item.PortalStatus = pRow.StateLabel;
                    item.RejectionReason = pRow.RejectionReason;
                }
                item.State = ResolveWorkflowState(item, pRow);
                _allItems.Add(item);
            }

            // Include files physically inside the Uploaded folder that are no longer in Commercial/Editorial
            var existingNames = _allItems.Select(i => i.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var fRec in folderRecords)
            {
                if (existingNames.Contains(fRec.FileName))
                    continue;

                var fullPath = fRec.Notes;
                if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
                    continue;

                var fi = new FileInfo(fullPath);
                var uploadedItem = new MediaItem
                {
                    FileName = fi.Name,
                    FullPath = fi.FullName,
                    Category = string.IsNullOrWhiteSpace(fRec.Category) ? "Commercial" : fRec.Category,
                    FileSizeBytes = fi.Length,
                    LastModified = fi.LastWriteTime,
                    Extension = fi.Extension.ToLowerInvariant(),
                    Status = UploadStatus.Uploaded,
                    UploadedSource = "Folder",
                    UploadedAt = fRec.UploadedAtUtc,
                    Progress = 100
                };
                if (metadataMap.TryGetValue(uploadedItem.FileName, out var uMeta))
                {
                    uploadedItem.Description = uMeta.Description;
                    uploadedItem.MetadataCategories = uMeta.Categories;
                    uploadedItem.Tags = uMeta.Tags;
                }
                var uPortal = FindPortfolioMatch(uploadedItem.FileName);
                if (uPortal is not null)
                {
                    uploadedItem.PortalStatus = uPortal.StateLabel;
                    uploadedItem.RejectionReason = uPortal.RejectionReason;
                }
                uploadedItem.State = ResolveWorkflowState(uploadedItem, uPortal);
                _allItems.Add(uploadedItem);
                existingNames.Add(uploadedItem.FileName);
            }

            await RefreshPortfolioFromDbAsync();
            RebuildFilterOptions();
            ApplyFilter();
            UpdateStats();
            UpdateSelectedSummary();

            var commExists = Directory.Exists(_config.ResolvedCommercialPath);
            var editExists = Directory.Exists(_config.ResolvedEditorialPath);
            if (!commExists || !editExists)
            {
                StatusText.Text = $"Loaded {_allItems.Count} files. Note: check missing folder(s) in Settings.";
            }
            else
            {
                StatusText.Text = $"Loaded {_allItems.Count} local files.";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Scan error: {ex.Message}";
        }
    }

    private void ApplyFilter()
    {
        if (TabPortfolio.IsChecked == true)
        {
            LocalFilesGrid.Visibility = Visibility.Collapsed;
            RemoteExplorerPanel.Visibility = Visibility.Collapsed;
            PortfolioGrid.Visibility = Visibility.Visible;
            return;
        }

        LocalFilesGrid.Visibility = Visibility.Visible;
        RemoteExplorerPanel.Visibility = Visibility.Collapsed;
        PortfolioGrid.Visibility = Visibility.Collapsed;

        var includeTypes = _typeFilterOptions.Where(o => o.FilterState == true).Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excludeTypes = _typeFilterOptions.Where(o => o.FilterState is null).Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var includeStates = _stateFilterOptions.Where(o => o.FilterState == true).Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excludeStates = _stateFilterOptions.Where(o => o.FilterState is null).Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var query = SearchBox.Text?.Trim() ?? string.Empty;

        var includeCats = _allCategoryOptions.Where(o => o.FilterState == true).Select(o => o.Name).ToList();
        var excludeCats = _allCategoryOptions.Where(o => o.FilterState is null).Select(o => o.Name).ToList();
        var includeTags = _allTagOptions.Where(o => o.FilterState == true).Select(o => o.Name).ToList();
        var excludeTags = _allTagOptions.Where(o => o.FilterState is null).Select(o => o.Name).ToList();
        var catMatchAll = CatAllRadio.IsChecked == true;
        var tagMatchAll = TagAllRadio.IsChecked == true;

        var nextFiltered = new List<MediaItem>(_allItems.Count);
        foreach (var item in _allItems)
        {
            if (includeTypes.Count > 0 && !includeTypes.Contains(item.Category))
                continue;
            if (excludeTypes.Count > 0 && excludeTypes.Contains(item.Category))
                continue;

            if (includeStates.Count > 0 && !includeStates.Contains(item.StateDisplay))
                continue;
            if (excludeStates.Count > 0 && excludeStates.Contains(item.StateDisplay))
                continue;

            if (includeCats.Count > 0)
            {
                var catMatch = catMatchAll
                    ? includeCats.All(c => item.MetadataCategories.Contains(c, StringComparer.OrdinalIgnoreCase))
                    : includeCats.Any(c => item.MetadataCategories.Contains(c, StringComparer.OrdinalIgnoreCase));
                if (!catMatch)
                    continue;
            }

            if (excludeCats.Count > 0 &&
                excludeCats.Any(c => item.MetadataCategories.Contains(c, StringComparer.OrdinalIgnoreCase)))
                continue;

            if (includeTags.Count > 0)
            {
                var tagMatch = tagMatchAll
                    ? includeTags.All(t => item.Tags.Contains(t, StringComparer.OrdinalIgnoreCase))
                    : includeTags.Any(t => item.Tags.Contains(t, StringComparer.OrdinalIgnoreCase));
                if (!tagMatch)
                    continue;
            }

            if (excludeTags.Count > 0 &&
                excludeTags.Any(t => item.Tags.Contains(t, StringComparer.OrdinalIgnoreCase)))
                continue;

            if (!string.IsNullOrEmpty(query))
            {
                var matches =
                    item.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.MetadataCategories.Any(c => c.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    item.Tags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase));
                if (!matches)
                    continue;
            }

            nextFiltered.Add(item);
        }

        // Only swap the collection when membership/order actually changes (single layout pass, zero blinking)
        var unchanged = nextFiltered.Count == _filteredItems.Count &&
                        !nextFiltered.Where((t, idx) => !ReferenceEquals(t, _filteredItems[idx])).Any();
        if (!unchanged)
        {
            var prevSelected = LocalFilesGrid.SelectedItem as MediaItem;
            _filteredItems = new ObservableCollection<MediaItem>(nextFiltered);
            LocalFilesGrid.ItemsSource = _filteredItems;
            if (prevSelected is not null && nextFiltered.Contains(prevSelected))
                LocalFilesGrid.SelectedItem = prevSelected;
        }

        UpdateFilterButtonBadge(
            includeTypes.Count + excludeTypes.Count +
            includeStates.Count + excludeStates.Count +
            includeCats.Count + excludeCats.Count +
            includeTags.Count + excludeTags.Count);
    }

    private void RebuildFilterOptions()
    {
        var prevTypeStates = _typeFilterOptions.Where(o => o.FilterState != false).ToDictionary(o => o.Name, o => o.FilterState, StringComparer.OrdinalIgnoreCase);
        var prevStateStates = _stateFilterOptions.Where(o => o.FilterState != false).ToDictionary(o => o.Name, o => o.FilterState, StringComparer.OrdinalIgnoreCase);
        var prevCatStates = _allCategoryOptions.Where(o => o.FilterState != false).ToDictionary(o => o.Name, o => o.FilterState, StringComparer.OrdinalIgnoreCase);
        var prevTagStates = _allTagOptions.Where(o => o.FilterState != false).ToDictionary(o => o.Name, o => o.FilterState, StringComparer.OrdinalIgnoreCase);

        _typeFilterOptions.Clear();
        foreach (var typeName in new[] { "Unprocessed", "Commercial", "Editorial" })
        {
            _typeFilterOptions.Add(new FilterOption
            {
                Name = typeName,
                Count = _allItems.Count(i => i.Category.Equals(typeName, StringComparison.OrdinalIgnoreCase)),
                FilterState = prevTypeStates.TryGetValue(typeName, out var st) ? st : false
            });
        }

        _stateFilterOptions.Clear();
        var stateDefs = new (string Label, Func<MediaItem, bool> Pred)[]
        {
            ("Draft", i => i.State == WorkflowState.Draft),
            ("On hold", i => i.State == WorkflowState.OnHold),
            ("Needs attention", i => i.State == WorkflowState.NeedsAttention),
            ("Ready to submit", i => i.State == WorkflowState.ReadyToSubmit),
            ("Pending review", i => i.State == WorkflowState.PendingReview),
            ("Correction needed", i => i.State == WorkflowState.CorrectionNeeded),
            ("Resubmitted", i => i.State == WorkflowState.Resubmitted),
            ("Accepted", i => i.State == WorkflowState.Accepted),
            ("Data licensing only", i => i.State == WorkflowState.DataLicensingOnly),
            ("Rejected", i => i.State == WorkflowState.Rejected),
            ("Scrap", i => i.State == WorkflowState.Scrap),
            ("Flagged", i => i.State == WorkflowState.Flagged)
        };
        foreach (var (label, pred) in stateDefs)
        {
            var defaultState = !_filterDefaultsApplied && label == "On hold"
                ? (bool?)null // Hide "On hold" by default on startup
                : false;

            _stateFilterOptions.Add(new FilterOption
            {
                Name = label,
                Count = _allItems.Count(pred),
                FilterState = prevStateStates.TryGetValue(label, out var st) ? st : defaultState
            });
        }
        _filterDefaultsApplied = true;

        var catCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tagCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in _allItems)
        {
            foreach (var c in item.MetadataCategories)
                catCounts[c] = catCounts.GetValueOrDefault(c) + 1;
            foreach (var t in item.Tags)
                tagCounts[t] = tagCounts.GetValueOrDefault(t) + 1;
        }

        _allCategoryOptions.Clear();
        foreach (var kv in catCounts.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            _allCategoryOptions.Add(new FilterOption
            {
                Name = kv.Key,
                Count = kv.Value,
                FilterState = prevCatStates.TryGetValue(kv.Key, out var st) ? st : false
            });
        }

        _allTagOptions.Clear();
        foreach (var kv in tagCounts.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            _allTagOptions.Add(new FilterOption
            {
                Name = kv.Key,
                Count = kv.Value,
                FilterState = prevTagStates.TryGetValue(kv.Key, out var st) ? st : false
            });
        }

        _visibleCategoryOptions.Clear();
        foreach (var c in _allCategoryOptions)
            _visibleCategoryOptions.Add(c);

        RefreshVisibleTags();
    }

    private void RefreshVisibleTags()
    {
        var q = TagSearchBox.Text?.Trim() ?? string.Empty;
        _visibleTagOptions.Clear();
        foreach (var t in _allTagOptions)
        {
            if (string.IsNullOrEmpty(q) || t.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || t.FilterState != false)
                _visibleTagOptions.Add(t);
        }
    }

    private void UpdateFilterButtonBadge(int activeCount)
    {
        var incCats = _allCategoryOptions.Count(o => o.FilterState == true);
        var excCats = _allCategoryOptions.Count(o => o.FilterState is null);
        var incTags = _allTagOptions.Count(o => o.FilterState == true);
        var excTags = _allTagOptions.Count(o => o.FilterState is null);
        var catMode = CatAllRadio.IsChecked == true ? "ALL" : "ANY";
        var tagMode = TagAllRadio.IsChecked == true ? "ALL" : "ANY";
        FilterBtn.Content = activeCount > 0 ? $"Filter ({activeCount})" : "Filter";
        FilterSummaryText.Text = activeCount > 0
            ? $"Cats: +{incCats}({catMode}) -{excCats} · Tags: +{incTags}({tagMode}) -{excTags}"
            : "Click once = Include · twice = Exclude (NOT)";
    }

    private void FilterButton_Click(object sender, RoutedEventArgs e)
    {
        if (!FilterPopup.IsOpen)
        {
            SnapshotFilterState();
            _filterCommitRequested = false;
            UpdateFilterSummaryPreview();
        }

        FilterPopup.CustomPopupPlacementCallback = (popupSize, targetSize, _) =>
        [
            // Align popup top-right corner flush with Filter button bottom-right corner
            new System.Windows.Controls.Primitives.CustomPopupPlacement(
                new Point(targetSize.Width - popupSize.Width, targetSize.Height + 4),
                System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal)
        ];
        FilterPopup.IsOpen = !FilterPopup.IsOpen;
    }

    private void SnapshotFilterState()
    {
        _snapTypes = _typeFilterOptions.ToDictionary(o => o.Name, o => o.FilterState, StringComparer.OrdinalIgnoreCase);
        _snapStates = _stateFilterOptions.ToDictionary(o => o.Name, o => o.FilterState, StringComparer.OrdinalIgnoreCase);
        _snapCats = _allCategoryOptions.ToDictionary(o => o.Name, o => o.FilterState, StringComparer.OrdinalIgnoreCase);
        _snapTags = _allTagOptions.ToDictionary(o => o.Name, o => o.FilterState, StringComparer.OrdinalIgnoreCase);
        _snapCatAll = CatAllRadio.IsChecked == true;
        _snapTagAll = TagAllRadio.IsChecked == true;
    }

    private void RestoreFilterSnapshot()
    {
        foreach (var o in _typeFilterOptions)
            o.FilterState = _snapTypes.TryGetValue(o.Name, out var s) ? s : false;
        foreach (var o in _stateFilterOptions)
            o.FilterState = _snapStates.TryGetValue(o.Name, out var s) ? s : false;
        foreach (var o in _allCategoryOptions)
            o.FilterState = _snapCats.TryGetValue(o.Name, out var s) ? s : false;
        foreach (var o in _allTagOptions)
            o.FilterState = _snapTags.TryGetValue(o.Name, out var s) ? s : false;

        CatAllRadio.IsChecked = _snapCatAll;
        CatAnyRadio.IsChecked = !_snapCatAll;
        TagAllRadio.IsChecked = _snapTagAll;
        TagAnyRadio.IsChecked = !_snapTagAll;

        TypeFilterList.Items.Refresh();
        StateFilterList.Items.Refresh();
        CategoryFilterList.Items.Refresh();
        TagFilterList.Items.Refresh();
    }

    private void UpdateFilterSummaryPreview()
    {
        var incCats = _allCategoryOptions.Count(o => o.FilterState == true);
        var excCats = _allCategoryOptions.Count(o => o.FilterState is null);
        var incTags = _allTagOptions.Count(o => o.FilterState == true);
        var excTags = _allTagOptions.Count(o => o.FilterState is null);
        var active =
            _typeFilterOptions.Count(o => o.FilterState != false) +
            _stateFilterOptions.Count(o => o.FilterState != false) +
            incCats + excCats + incTags + excTags;
        var catMode = CatAllRadio.IsChecked == true ? "ALL" : "ANY";
        var tagMode = TagAllRadio.IsChecked == true ? "ALL" : "ANY";
        FilterSummaryText.Text = active > 0
            ? $"Cats: +{incCats}({catMode}) -{excCats} · Tags: +{incTags}({tagMode}) -{excTags} (click Done to apply)"
            : "Click once = Include · twice = Exclude (NOT)";
    }

    private async void CloseFilterPopup_Click(object sender, RoutedEventArgs e)
    {
        _filterCommitRequested = true;
        FilterPopup.IsOpen = false;

        FilterLoadingOverlay.Visibility = Visibility.Visible;
        try
        {
            // Yield so the loading overlay paints immediately before swapping the DataGrid
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
            ApplyFilter();
        }
        finally
        {
            FilterLoadingOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void CancelFilterPopup_Click(object sender, RoutedEventArgs e)
    {
        _filterCommitRequested = false;
        FilterPopup.IsOpen = false;
    }

    private void FilterPopup_Closed(object sender, EventArgs e)
    {
        if (!_filterCommitRequested)
            RestoreFilterSnapshot();
        _filterCommitRequested = false;
    }

    private void FilterCheckBox_Click(object sender, RoutedEventArgs e)
    {
        // Defer applying filter until Done is clicked so toggling feels instant
        UpdateFilterSummaryPreview();
    }

    private void FilterOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateFilterSummaryPreview();
    }

    private void TagSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshVisibleTags();
    }

    private void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in _typeFilterOptions) t.FilterState = false;
        foreach (var s in _stateFilterOptions) s.FilterState = false;
        foreach (var c in _allCategoryOptions) c.FilterState = false;
        foreach (var t in _allTagOptions) t.FilterState = false;
        TagSearchBox.Text = string.Empty;
        TypeFilterList.Items.Refresh();
        StateFilterList.Items.Refresh();
        CategoryFilterList.Items.Refresh();
        RefreshVisibleTags();
        TagFilterList.Items.Refresh();
        UpdateFilterSummaryPreview();
    }

    private void UpdateStats()
    {
        var commReady = _allItems.Count(i => i.Category == "Commercial" && i.State == WorkflowState.Draft);
        var editReady = _allItems.Count(i => i.Category == "Editorial" && i.State == WorkflowState.Draft);
        var needsAttention = _allItems.Count(i => i.State == WorkflowState.NeedsAttention);
        var readyToSubmit = _allItems.Count(i => i.State == WorkflowState.ReadyToSubmit);
        var pending = _allItems.Count(i => i.State is WorkflowState.PendingReview or WorkflowState.Resubmitted);
        var correction = _allItems.Count(i => i.State == WorkflowState.CorrectionNeeded);
        var accepted = _allItems.Count(i => i.State == WorkflowState.Accepted);
        var dataLic = _allItems.Count(i => i.State == WorkflowState.DataLicensingOnly);
        var rejected = _allItems.Count(i => i.State == WorkflowState.Rejected);

        InlineCountsText.Text = $"{commReady} commercial  ·  {editReady} editorial  ·  {needsAttention} needs attention  ·  {readyToSubmit} ready  ·  {pending} pending  ·  {correction} correction  ·  {accepted} accepted  ·  {dataLic} data lic  ·  {rejected} rejected";
        InlineCountsText.ToolTip = $"Total local files: {_allItems.Count}\nOn remote FTPS: {_remoteItems.Count}\nSynced portfolio items: {_portfolioItems.Count}";
    }

    private void UpdateSelectedSummary()
    {
        var selected = _allItems.Where(i => i.IsSelected).ToList();
        var totalSize = selected.Sum(i => i.FileSizeBytes);
        SelectedSummaryText.Text = selected.Count == 0
            ? "0 selected"
            : $"{selected.Count} selected ({MediaItem.FormatBytes(totalSize)})";
    }

    private async void ScanFolders_Click(object sender, RoutedEventArgs e)
    {
        await ScanAndReconcileAsync();
    }

    private async void SyncUploaded_Click(object sender, RoutedEventArgs e)
    {
        SyncUploadedBtn.IsEnabled = false;
        StatusText.Text = "Syncing already-uploaded files into SQLite...";
        try
        {
            var folderRecords = await Task.Run(() => _scannerService.ReadUploadedFolder(_config.ResolvedUploadedPath));
            var csvRecords = await Task.Run(() => _scannerService.ReadAllUploadedFromMetadata(_config));

            var combined = folderRecords.Concat(csvRecords).ToList();
            var inserted = await _databaseService.BulkInsertIfMissingAsync(combined);

            await ScanAndReconcileAsync();
            StatusText.Text = $"Synced {combined.Count} records from Uploaded folder/CSV ({inserted} newly added to SQLite).";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Sync error: {ex.Message}";
        }
        finally
        {
            SyncUploadedBtn.IsEnabled = true;
        }
    }

    private async void CheckRemoteFtps_Click(object sender, RoutedEventArgs e)
    {
        var startDir = _credentials?.RemoteDirectory ?? "/";
        LocalFilesGrid.Visibility = Visibility.Collapsed;
        PortfolioGrid.Visibility = Visibility.Collapsed;
        RemoteExplorerPanel.Visibility = Visibility.Visible;
        await NavigateRemoteAsync(startDir);
    }

    private async Task NavigateRemoteAsync(string remoteDir)
    {
        if (_credentials?.HasCredentials != true)
        {
            MessageBox.Show(this, "Please configure and save your Shutterstock FTPS credentials in Settings first.",
                "FTPS Credentials Required", MessageBoxButton.OK, MessageBoxImage.Information);
            Settings_Click(this, new RoutedEventArgs());
            return;
        }

        var targetDir = FtpsService.NormalizeRemoteDir(remoteDir);
        SetRemoteExplorerBusy(true);
        StatusText.Text = $"Listing {_credentials.Host}{targetDir}…";

        try
        {
            var remoteList = await _ftpsService.ListRemoteItemsAsync(_credentials, targetDir);
            var localNameSet = _allItems.Select(i => i.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);

            _currentRemoteDir = targetDir;
            RemotePathBox.Text = targetDir;

            _remoteItems.Clear();
            _remoteFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var r in remoteList)
            {
                r.MatchedLocally = !r.IsDirectory && localNameSet.Contains(r.Name);
                _remoteItems.Add(r);
                if (!r.IsDirectory)
                    _remoteFileNames.Add(r.Name);
            }

            foreach (var item in _allItems)
                item.ExistsOnRemoteFtps = _remoteFileNames.Contains(item.FileName);

            SyncRemoteTreeBranch(targetDir, remoteList.Where(r => r.IsDirectory).ToList());
            SidebarStatusText.Text = targetDir;

            UpdateStats();
            var folderCount = remoteList.Count(r => r.IsDirectory);
            var fileCount = remoteList.Count(r => !r.IsDirectory);
            StatusText.Text = $"{targetDir}: {folderCount} folder(s), {fileCount} file(s).";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"FTPS listing failed: {ex.Message}";
            MessageBox.Show(this, $"Could not list remote FTPS directory:\n\n{ex.Message}",
                "FTPS Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetRemoteExplorerBusy(false);
        }
    }

    private void SetRemoteExplorerBusy(bool busy)
    {
        CheckRemoteBtn.IsEnabled = !busy;
        RemoteUpBtn.IsEnabled = !busy;
        RemoteRefreshBtn.IsEnabled = !busy;
        RemoteNewFolderBtn.IsEnabled = !busy;
        RemoteDownloadBtn.IsEnabled = !busy;
        RemoteRenameBtn.IsEnabled = !busy;
        RemoteDeleteBtn.IsEnabled = !busy;
    }

    private async void RemoteUp_Click(object sender, RoutedEventArgs e)
    {
        var parent = FtpsService.GetParentRemoteDir(_currentRemoteDir);
        await NavigateRemoteAsync(parent);
    }

    private async void RemoteRefresh_Click(object sender, RoutedEventArgs e)
    {
        await NavigateRemoteAsync(_currentRemoteDir);
    }

    private async void RemoteGo_Click(object sender, RoutedEventArgs e)
    {
        await NavigateRemoteAsync(RemotePathBox.Text);
    }

    private async void RemotePathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await NavigateRemoteAsync(RemotePathBox.Text);
        }
    }

    private async void RemoteFilesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        await OpenOrDownloadSelectedRemoteAsync();
    }

    private async void RemoteOpenOrDownload_Click(object sender, RoutedEventArgs e)
    {
        await OpenOrDownloadSelectedRemoteAsync();
    }

    private async Task OpenOrDownloadSelectedRemoteAsync()
    {
        if (RemoteFilesGrid.SelectedItem is not RemoteFtpItem selected)
            return;

        if (selected.IsDirectory)
            await NavigateRemoteAsync(selected.FullPath);
        else
            await DownloadSelectedRemoteAsync(selected);
    }

    private async void RemoteDownload_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteFilesGrid.SelectedItem is not RemoteFtpItem selected || selected.IsDirectory)
        {
            MessageBox.Show(this, "Select a remote file to download.", "Download", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await DownloadSelectedRemoteAsync(selected);
    }

    private async Task DownloadSelectedRemoteAsync(RemoteFtpItem selected)
    {
        if (_credentials?.HasCredentials != true) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save Remote File",
            FileName = selected.Name,
            InitialDirectory = Directory.Exists(_config.BaseFolder) ? _config.BaseFolder : null
        };
        if (dialog.ShowDialog(this) != true)
            return;

        SetRemoteExplorerBusy(true);
        StatusText.Text = $"Downloading {selected.Name}…";
        try
        {
            await _ftpsService.DownloadFileAsync(_credentials, selected.FullPath, dialog.FileName);
            StatusText.Text = $"Downloaded {selected.Name} to {dialog.FileName}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Download failed: {ex.Message}";
            MessageBox.Show(this, $"Could not download file:\n\n{ex.Message}", "Download Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetRemoteExplorerBusy(false);
        }
    }

    private async void RemoteNewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_credentials?.HasCredentials != true) return;

        var name = PromptForText("New Remote Folder", "Folder name:", string.Empty);
        if (string.IsNullOrWhiteSpace(name))
            return;

        var newPath = FtpsService.CombineRemotePath(_currentRemoteDir, name.Trim());
        SetRemoteExplorerBusy(true);
        try
        {
            await _ftpsService.CreateDirectoryAsync(_credentials, newPath);
            StatusText.Text = $"Created folder {newPath}.";
            await NavigateRemoteAsync(_currentRemoteDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not create folder:\n\n{ex.Message}", "FTPS Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetRemoteExplorerBusy(false);
        }
    }

    private async void RemoteRename_Click(object sender, RoutedEventArgs e)
    {
        if (_credentials?.HasCredentials != true) return;
        if (RemoteFilesGrid.SelectedItem is not RemoteFtpItem selected) return;

        var newName = PromptForText("Rename Remote Item", "New name:", selected.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == selected.Name)
            return;

        var newPath = FtpsService.CombineRemotePath(_currentRemoteDir, newName.Trim());
        SetRemoteExplorerBusy(true);
        try
        {
            await _ftpsService.RenameItemAsync(_credentials, selected.FullPath, newPath);
            StatusText.Text = $"Renamed {selected.Name} to {newName.Trim()}.";
            await NavigateRemoteAsync(_currentRemoteDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not rename item:\n\n{ex.Message}", "FTPS Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetRemoteExplorerBusy(false);
        }
    }

    private async void RemoteDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_credentials?.HasCredentials != true) return;
        if (RemoteFilesGrid.SelectedItem is not RemoteFtpItem selected) return;

        var kind = selected.IsDirectory ? "folder" : "file";
        var confirm = MessageBox.Show(this,
            $"Delete remote {kind} '{selected.Name}'?",
            "Confirm Delete",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        SetRemoteExplorerBusy(true);
        try
        {
            await _ftpsService.DeleteItemAsync(_credentials, selected.FullPath, selected.IsDirectory);
            StatusText.Text = $"Deleted {selected.FullPath}.";
            await NavigateRemoteAsync(_currentRemoteDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not delete {kind}:\n\n{ex.Message}", "FTPS Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetRemoteExplorerBusy(false);
        }
    }

    private string? PromptForText(string title, string label, string defaultValue)
    {
        var win = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(240, 240, 240)),
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 12
        };

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6) });
        var tb = new TextBox { Text = defaultValue, Padding = new Thickness(4, 3, 4, 3) };
        root.Children.Add(tb);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var ok = new Button { Content = "OK", Width = 72, Height = 25, IsDefault = true, Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "Cancel", Width = 72, Height = 25, IsCancel = true };
        ok.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);

        win.Content = root;
        tb.Focus();
        tb.SelectAll();

        return win.ShowDialog() == true ? tb.Text : null;
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var settings = new SettingsWindow(
            _config,
            _credentials,
            _configService,
            _credentialStore,
            _databaseService,
            _ftpsService)
        {
            Owner = this
        };

        if (settings.ShowDialog() == true)
        {
            _config = settings.UpdatedConfig;
            _credentials = settings.UpdatedCredentials;
            UpdateHeaderInfo();
            _ = ScanAndReconcileAsync();
        }
    }

    private void RunWizard_Click(object sender, RoutedEventArgs e)
    {
        var wizard = new SetupWizardWindow(_config, _credentials, _configService, _credentialStore, _ftpsService)
        {
            Owner = this
        };
        if (wizard.ShowDialog() == true)
        {
            _config = wizard.SavedConfig;
            _credentials = wizard.SavedCredentials;
            UpdateHeaderInfo();
            _ = ScanAndReconcileAsync();
        }
    }

    private async void OpenBrowserSync_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new BrowserSyncWindow(_syncServer, _databaseService, _latestTabCounts, _portfolioItems.Count)
        {
            Owner = this
        };
        dialog.ShowDialog();
        if (dialog.ImportedData)
        {
            await RefreshPortfolioFromDbAsync();
            ApplyPortfolioToLocalItems();
            UpdateHeaderInfo();
            StatusText.Text = $"Portfolio refreshed ({_portfolioItems.Count} item(s)).";
        }
    }

    private void ToggleDetailsMenu_Click(object sender, RoutedEventArgs e)
    {
        DetailsToggleBtn.IsChecked = !(DetailsToggleBtn.IsChecked == true);
    }

    private void ToggleSidebarMenu_Click(object sender, RoutedEventArgs e)
    {
        SidebarToggleBtn.IsChecked = !(SidebarToggleBtn.IsChecked == true);
    }

    private void SidebarToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        var show = SidebarToggleBtn.IsChecked == true;
        RemoteSidebar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SidebarSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SidebarCol.MinWidth = show ? 150 : 0;
        SidebarCol.Width = show ? new GridLength(210) : new GridLength(0);
        SidebarSplitterCol.Width = show ? new GridLength(1) : new GridLength(0);
    }

    private async void SidebarRefresh_Click(object sender, RoutedEventArgs e)
    {
        InitRemoteTreeRoot();
        LocalFilesGrid.Visibility = Visibility.Collapsed;
        PortfolioGrid.Visibility = Visibility.Collapsed;
        RemoteExplorerPanel.Visibility = Visibility.Visible;
        await NavigateRemoteAsync("/");
    }

    private async void RemoteDirTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!IsLoaded) return;
        if (e.NewValue is not RemoteTreeNode node || node.IsPlaceholder || string.IsNullOrWhiteSpace(node.FullPath))
            return;

        LocalFilesGrid.Visibility = Visibility.Collapsed;
        PortfolioGrid.Visibility = Visibility.Collapsed;
        RemoteExplorerPanel.Visibility = Visibility.Visible;
        await NavigateRemoteAsync(node.FullPath);
    }

    private async void RemoteDirTreeItem_Expanded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeViewItem tvi || tvi.DataContext is not RemoteTreeNode node)
            return;
        if (node.IsPlaceholder || node.IsLoaded)
            return;

        if (_credentials?.HasCredentials != true)
        {
            node.Children.Clear();
            node.Children.Add(new RemoteTreeNode { Name = "(not signed in)", FullPath = string.Empty, IsPlaceholder = true });
            SidebarStatusText.Text = "Configure FTPS login in Settings";
            return;
        }

        try
        {
            SidebarStatusText.Text = $"Loading {node.FullPath}…";
            var items = await _ftpsService.ListRemoteItemsAsync(_credentials, node.FullPath);
            var subFolders = items.Where(i => i.IsDirectory).ToList();
            SyncRemoteTreeBranch(node.FullPath, subFolders);

            // Keep the center Remote FTPS grid in sync if we just loaded root and the grid is empty
            if (_remoteItems.Count == 0 && node.FullPath == "/")
            {
                var localNameSet = _allItems.Select(i => i.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                _currentRemoteDir = "/";
                RemotePathBox.Text = "/";
                _remoteItems.Clear();
                _remoteFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in items)
                {
                    r.MatchedLocally = !r.IsDirectory && localNameSet.Contains(r.Name);
                    _remoteItems.Add(r);
                    if (!r.IsDirectory)
                        _remoteFileNames.Add(r.Name);
                }
                foreach (var item in _allItems)
                    item.ExistsOnRemoteFtps = _remoteFileNames.Contains(item.FileName);
                UpdateStats();
            }

            SidebarStatusText.Text = subFolders.Count == 0
                ? $"{node.FullPath} ({items.Count} files, no subfolders)"
                : $"{node.FullPath} ({subFolders.Count} folders)";
        }
        catch (Exception ex)
        {
            node.Children.Clear();
            node.Children.Add(new RemoteTreeNode { Name = "(failed to load)", FullPath = string.Empty, IsPlaceholder = true });
            SidebarStatusText.Text = $"Error: {ex.Message}";
        }
    }

    private void SyncRemoteTreeBranch(string dirPath, List<RemoteFtpItem> subFolders)
    {
        var node = FindTreeNode(_remoteTreeRoots, dirPath);
        if (node is null)
            return;

        node.IsLoaded = true;
        node.Children.Clear();
        if (subFolders.Count == 0)
        {
            node.Children.Add(new RemoteTreeNode { Name = "(no subfolders)", FullPath = string.Empty, IsPlaceholder = true });
            return;
        }

        foreach (var folder in subFolders)
        {
            var child = new RemoteTreeNode
            {
                Name = folder.Name,
                FullPath = folder.FullPath
            };
            child.Children.Add(new RemoteTreeNode { Name = "Loading…", FullPath = string.Empty, IsPlaceholder = true });
            node.Children.Add(child);
        }
    }

    private async void PortfolioGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PortfolioGrid.SelectedItem is not PortfolioItemRow row)
            return;

        if (!string.IsNullOrWhiteSpace(row.LocalPath))
        {
            var localItem = _allItems.FirstOrDefault(i => i.FullPath.Equals(row.LocalPath, StringComparison.OrdinalIgnoreCase));
            if (localItem is not null)
            {
                await LoadPreviewAsync(localItem);
                return;
            }
        }

        _previewItem = null;
        PreviewImage.Source = null;
        PreviewPlaceholderText.Text = "Portal item\n(no local file matched)";
        PreviewPlaceholderText.Visibility = Visibility.Visible;
        PreviewFileNameText.Text = row.FileName;
        ShowFullImageBtn.IsEnabled = false;
        RevealFileBtn.IsEnabled = false;
        DetailTypeText.Text = row.MediaType;
        DetailCategoryText.Text = "Portfolio";
        DetailSizeText.Text = "—";
        DetailDimensionsText.Text = "—";
        DetailModifiedText.Text = "—";
        DetailStatusText.Text = row.StateLabel;
        DetailUploadedAtText.Text = "—";
        DetailRemoteText.Text = "—";
        DetailPortalText.Text = row.StateLabel;
        DetailReasonText.Text = string.IsNullOrWhiteSpace(row.RejectionReason) ? "—" : row.RejectionReason;
        DetailLocationText.Text = "—";
        SetMetadataEditorState(null, string.Empty, string.Empty, string.Empty, isEditable: false);
    }

    private void RemoteFilesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RemoteFilesGrid.SelectedItem is not RemoteFtpItem remote)
            return;

        _previewItem = null;
        PreviewImage.Source = null;
        PreviewPlaceholderText.Text = remote.IsDirectory ? "Remote folder" : "Remote FTPS file\n(download to preview)";
        PreviewPlaceholderText.Visibility = Visibility.Visible;
        PreviewFileNameText.Text = remote.Name;
        ShowFullImageBtn.IsEnabled = false;
        RevealFileBtn.IsEnabled = false;

        DetailTypeText.Text = remote.TypeDisplay;
        DetailCategoryText.Text = "Remote FTPS";
        DetailSizeText.Text = remote.SizeDisplay;
        DetailDimensionsText.Text = "—";
        DetailModifiedText.Text = remote.ModifiedDisplay;
        DetailStatusText.Text = remote.LocalMatchDisplay;
        DetailUploadedAtText.Text = "—";
        DetailRemoteText.Text = "Yes";
        DetailPortalText.Text = "—";
        DetailReasonText.Text = "—";
        DetailLocationText.Text = remote.FullPath;
        SetMetadataEditorState(null, string.Empty, string.Empty, string.Empty, isEditable: false);
    }

    private static RemoteTreeNode? FindTreeNode(IEnumerable<RemoteTreeNode> nodes, string fullPath)
    {
        var target = FtpsService.NormalizeRemoteDir(fullPath);
        foreach (var n in nodes)
        {
            if (!n.IsPlaceholder && FtpsService.NormalizeRemoteDir(n.FullPath).Equals(target, StringComparison.OrdinalIgnoreCase))
                return n;

            var found = FindTreeNode(n.Children, target);
            if (found is not null)
                return found;
        }
        return null;
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void FilterTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyFilter();
    }

    private void HideUploaded_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyFilter();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyFilter();
    }

    private void SelectReady_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredItems)
        {
            var isUploadable = item.Category is "Commercial" or "Editorial";
            item.IsSelected = isUploadable && item.State == WorkflowState.Draft && !item.ExistsOnRemoteFtps;
        }
        UpdateSelectedSummary();
    }

    private void SelectAllBtn_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredItems)
            item.IsSelected = true;
        SelectAllHeaderCheck.IsChecked = _filteredItems.Count > 0;
        UpdateSelectedSummary();
    }

    private void SelectAllHeader_Click(object sender, RoutedEventArgs e)
    {
        var checkAll = SelectAllHeaderCheck.IsChecked == true;
        foreach (var item in _filteredItems)
            item.IsSelected = checkAll;
        UpdateSelectedSummary();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _allItems)
            item.IsSelected = false;
        SelectAllHeaderCheck.IsChecked = false;
        UpdateSelectedSummary();
    }

    private void RowCheckBox_Click(object sender, RoutedEventArgs e)
    {
        UpdateSelectedSummary();
    }

    private async void ImportCsvAndProcess_Click(object sender, RoutedEventArgs e)
    {
        var defaultDir = Directory.Exists(_config.ResolvedMetadataPath)
            ? _config.ResolvedMetadataPath
            : (Directory.Exists(_config.BaseFolder) ? _config.BaseFolder : null);

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import CSV / Excel (Auto-Process Metadata, Rename & Sort)",
            Filter = "CSV or Excel (*.csv;*.xlsx)|*.csv;*.xlsx|CSV files (*.csv)|*.csv|Excel files (*.xlsx)|*.xlsx|All files (*.*)|*.*",
            InitialDirectory = defaultDir
        };
        if (dialog.ShowDialog(this) != true)
            return;

        var csvPath = dialog.FileName;
        var rows = await Task.Run(() => _scannerService.ReadUnprocessedRows(csvPath));
        if (rows.Count == 0)
        {
            MessageBox.Show(this, "No processable rows found in the file.", "Process Unprocessed.csv",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var renameCount = 0;
        var toCommercial = 0;
        var toEditorial = 0;
        var unmatched = 0;

        var localByName = _allItems
            .GroupBy(i => i.FileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var r in rows)
        {
            if (!localByName.TryGetValue(r.OriginalFileName, out var item))
            {
                if (!localByName.TryGetValue(r.TargetFileName, out item))
                {
                    unmatched++;
                    continue;
                }
            }

            if (!item.FileName.Equals(r.TargetFileName, StringComparison.OrdinalIgnoreCase))
                renameCount++;
            if (r.TargetType == "Commercial") toCommercial++;
            else if (r.TargetType == "Editorial") toEditorial++;
        }

        var confirm = MessageBox.Show(this,
            $"Process {rows.Count} row(s) from {Path.GetFileName(csvPath)}?\n\n" +
            $"• Renames queued: {renameCount}\n" +
            $"• Move to Commercial: {toCommercial}\n" +
            $"• Move to Editorial: {toEditorial}\n" +
            $"• Not found locally: {unmatched}\n\n" +
            "Metadata (Description, Categories, Tags) will be saved to SQLite.",
            "Process Unprocessed.csv",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        _config.EnsureAllFoldersExist();

        var processed = 0;
        var renamed = 0;
        var moved = 0;
        var skipped = 0;

        foreach (var r in rows)
        {
            // Always save metadata override keyed by the final TargetFileName
            await _databaseService.UpsertMetadataOverrideAsync(r.TargetFileName, r.Description, r.Categories, r.Tags);

            if (!localByName.TryGetValue(r.OriginalFileName, out var item) &&
                !localByName.TryGetValue(r.TargetFileName, out item))
                continue;

            var currentPath = item.FullPath;
            var currentDir = Path.GetDirectoryName(currentPath) ?? string.Empty;

            // 1. Rename file if Original != Target
            if (!item.FileName.Equals(r.TargetFileName, StringComparison.OrdinalIgnoreCase) && File.Exists(currentPath))
            {
                var renamedPath = Path.Combine(currentDir, r.TargetFileName);
                if (!File.Exists(renamedPath))
                {
                    File.Move(currentPath, renamedPath);
                    await _databaseService.RenameFileAsync(item.FileName, r.TargetFileName);
                    currentPath = renamedPath;
                    renamed++;
                }
                else
                {
                    skipped++;
                }
            }

            // 2. Move into Commercial\ or Editorial\ folder
            var targetFolder = r.TargetType == "Editorial"
                ? _config.ResolvedEditorialPath
                : r.TargetType == "Commercial"
                    ? _config.ResolvedCommercialPath
                    : string.Empty;

            if (!string.IsNullOrWhiteSpace(targetFolder))
            {
                if (TryMoveFileToFolder(currentPath, targetFolder, out _))
                {
                    await _databaseService.UpdateUploadedCategoryAsync(r.TargetFileName, r.TargetType);
                    moved++;
                }
            }

            processed++;
        }

        await ScanAndReconcileAsync();
        StatusText.Text = $"Processed {processed} item(s) from {Path.GetFileName(csvPath)}: {renamed} renamed, {moved} moved, {skipped} skipped.";
    }

    private async void ImportMetadataCsv_Click(object sender, RoutedEventArgs e)
    {
        var defaultDir = Directory.Exists(_config.ResolvedMetadataPath)
            ? _config.ResolvedMetadataPath
            : (Directory.Exists(_config.BaseFolder) ? _config.BaseFolder : null);

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import Metadata CSV / Excel (Auto-Assign)",
            Filter = "CSV or Excel (*.csv;*.xlsx)|*.csv;*.xlsx|CSV files (*.csv)|*.csv|Excel files (*.xlsx)|*.xlsx|All files (*.*)|*.*",
            InitialDirectory = defaultDir
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var importedMap = await Task.Run(() => _scannerService.ReadMetadataFromSingleFile(dialog.FileName));
            if (importedMap.Count == 0)
            {
                MessageBox.Show(this, "No metadata rows found in the selected file.\nExpected columns: Filename, Description, Keywords/Tags, Categories.",
                    "Import Metadata", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var assigned = 0;
            var localMap = _allItems
                .GroupBy(i => i.FileName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (var (fileName, meta) in importedMap)
            {
                // Save to SQLite overrides so auto-assigned metadata persists across restarts
                await _databaseService.UpsertMetadataOverrideAsync(fileName, meta.Description, meta.Categories, meta.Tags);

                if (localMap.TryGetValue(fileName, out var matches))
                {
                    foreach (var item in matches)
                    {
                        item.Description = meta.Description;
                        item.MetadataCategories = meta.Categories;
                        item.Tags = meta.Tags;
                        assigned++;
                    }
                }
            }

            RebuildFilterOptions();
            ApplyFilter();
            UpdateStats();
            if (_previewItem is not null && importedMap.TryGetValue(_previewItem.FileName, out var pm))
            {
                SetMetadataEditorState(
                    _previewItem,
                    pm.Description,
                    string.Join(", ", pm.Categories),
                    string.Join(", ", pm.Tags),
                    _previewItem.IsMetadataEditable);
            }

            StatusText.Text = $"Imported {importedMap.Count} metadata row(s) from {Path.GetFileName(dialog.FileName)} ({assigned} matched locally).";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Import failed:\n\n{ex.Message}", "Import Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ExportMetadataCsv_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "Check or select one or more files to export metadata CSV.",
                "Export CSV", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var defaultDir = Directory.Exists(_config.ResolvedMetadataPath)
            ? _config.ResolvedMetadataPath
            : (Directory.Exists(_config.BaseFolder) ? _config.BaseFolder : null);

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Shutterstock Metadata CSV",
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
            FileName = $"shutterstock_export_{DateTime.Now:yyyyMMdd_HHmm}.csv",
            InitialDirectory = defaultDir
        };
        if (dialog.ShowDialog(this) != true)
            return;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Filename,Description,Keywords,Categories,Editorial,Mature content,Illustration");

        foreach (var item in targets)
        {
            var isEditorial = item.Category.Equals("Editorial", StringComparison.OrdinalIgnoreCase) ? "yes" : "no";
            var keywords = string.Join(", ", item.Tags);
            var validCats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Abstract", "Animals/Wildlife", "Arts", "Backgrounds/Textures",
                "Beauty/Fashion", "Buildings/Landmarks", "Business/Finance",
                "Celebrities", "Education", "Food and drink", "Healthcare/Medical",
                "Holidays", "Industrial", "Interiors", "Miscellaneous", "Nature",
                "Objects", "Parks/Outdoor", "People", "Religion", "Science",
                "Signs/Symbols", "Sports/Recreation", "Technology", "Transportation",
                "Vintage"
            };
            var canonicalMap = validCats.ToDictionary(c => c, c => c, StringComparer.OrdinalIgnoreCase);

            var cleanCats = item.MetadataCategories
                .Select(c => canonicalMap.TryGetValue(c.Trim(), out var canonical) ? canonical : null)
                .Where(c => c is not null)
                .Distinct(StringComparer.Ordinal)
                .Take(2)
                .ToList();
            var categories = string.Join(",", cleanCats);

            sb.Append(CsvEscape(item.FileName)).Append(',')
              .Append(CsvEscape(item.Description)).Append(',')
              .Append(CsvEscape(keywords)).Append(',')
              .Append(CsvEscape(categories)).Append(',')
              .Append(isEditorial).Append(',')
              .Append("no").Append(',')
              .Append("no")
              .AppendLine();
        }

        await File.WriteAllTextAsync(dialog.FileName, sb.ToString(), new System.Text.UTF8Encoding(false));
        StatusText.Text = $"Exported metadata CSV for {targets.Count} file(s) → {Path.GetFileName(dialog.FileName)}";
    }

    private static string CsvEscape(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (value.Contains(',') || value.Contains('"') || value.Contains('\r') || value.Contains('\n'))
            return $"\"{value.Replace("\"", "\"\"")}\"";
        return value;
    }

    private async void SwitchToCommercial_Click(object sender, RoutedEventArgs e)
    {
        await SwitchContentTypeAsync("Commercial");
    }

    private async void SwitchToEditorial_Click(object sender, RoutedEventArgs e)
    {
        await SwitchContentTypeAsync("Editorial");
    }

    private async Task SwitchContentTypeAsync(string targetType)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        if (targets.Count == 0) return;

        var targetFolder = targetType == "Editorial"
            ? _config.ResolvedEditorialPath
            : _config.ResolvedCommercialPath;

        var moved = 0;
        foreach (var item in targets)
        {
            if (item.Category.Equals(targetType, StringComparison.OrdinalIgnoreCase))
                continue;

            if (TryMoveFileToFolder(item.FullPath, targetFolder, out _))
            {
                await _databaseService.UpdateUploadedCategoryAsync(item.FileName, targetType);
                moved++;
            }
            item.IsSelected = false;
        }

        if (moved > 0)
        {
            await ScanAndReconcileAsync();
            StatusText.Text = $"Switched {moved} file(s) to {targetType}.";
        }
        else
        {
            StatusText.Text = $"No files needed switching to {targetType}.";
        }
    }

    private async void MarkUploaded_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
        {
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        }
        if (targets.Count == 0) return;

        var now = DateTime.UtcNow;
        var moved = 0;
        foreach (var item in targets)
        {
            await _databaseService.UpsertUploadedAsync(new UploadedRecord(
                FileName: item.FileName,
                Category: item.Category,
                FileSizeBytes: item.FileSizeBytes,
                RemotePath: string.Empty,
                Source: "Manual",
                UploadedAtUtc: now,
                Notes: "Marked manually"));

            item.Status = UploadStatus.Uploaded;
            item.UploadedSource = "Manual";
            item.UploadedAt = now;
            item.Progress = 100;
            item.State = item.HasCompleteMetadata ? WorkflowState.ReadyToSubmit : WorkflowState.NeedsAttention;
            item.IsSelected = false;

            if (_config.AutoMoveByStatus && TryMoveFileToFolder(item.FullPath, _config.ResolvedUploadedPath, out _))
                moved++;
        }

        if (moved > 0)
            await ScanAndReconcileAsync();
        else
        {
            ApplyFilter();
            UpdateStats();
            UpdateSelectedSummary();
        }
        StatusText.Text = moved > 0
            ? $"Marked {targets.Count} file(s) as uploaded and moved {moved} to Uploaded folder."
            : $"Marked {targets.Count} file(s) as uploaded in SQLite.";
    }

    private async void MarkOnHold_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        if (targets.Count == 0) return;

        var moved = 0;
        foreach (var item in targets)
        {
            await _databaseService.UpsertPortfolioStateAsync(item.FileName, "on_hold", "On hold");
            item.PortalStatus = "On hold";
            item.State = WorkflowState.OnHold;
            item.IsSelected = false;

            if (_config.AutoMoveByStatus && item.Category is "Commercial" or "Editorial")
            {
                var baseDir = item.Category == "Editorial" ? _config.ResolvedEditorialPath : _config.ResolvedCommercialPath;
                var onHoldDir = Path.Combine(baseDir, "OnHold");
                if (TryMoveFileToFolder(item.FullPath, onHoldDir, out _))
                    moved++;
            }
        }

        await RefreshPortfolioFromDbAsync();
        if (moved > 0)
            await ScanAndReconcileAsync();
        else
        {
            RebuildFilterOptions();
            ApplyFilter();
            UpdateStats();
            UpdateSelectedSummary();
        }
        StatusText.Text = moved > 0
            ? $"Marked {targets.Count} file(s) as On hold and moved {moved} to OnHold folder."
            : $"Marked {targets.Count} file(s) as On hold.";
    }

    private async void MarkNeedsAttention_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        if (targets.Count == 0) return;

        foreach (var item in targets)
        {
            await _databaseService.UpsertPortfolioStateAsync(item.FileName, "not_submitted", "Needs attention");
            item.PortalStatus = "Needs attention";
            item.State = WorkflowState.NeedsAttention;
            item.IsSelected = false;
        }

        await RefreshPortfolioFromDbAsync();
        ApplyFilter();
        UpdateStats();
        UpdateSelectedSummary();
        StatusText.Text = $"Marked {targets.Count} file(s) as Needs attention.";
    }

    private async void MarkReadyToSubmit_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        if (targets.Count == 0) return;

        foreach (var item in targets)
        {
            await _databaseService.UpsertPortfolioStateAsync(item.FileName, "not_submitted", "Ready to submit");
            item.PortalStatus = "Ready to submit";
            item.State = WorkflowState.ReadyToSubmit;
            item.IsSelected = false;
        }

        await RefreshPortfolioFromDbAsync();
        ApplyFilter();
        UpdateStats();
        UpdateSelectedSummary();
        StatusText.Text = $"Marked {targets.Count} file(s) as Ready to submit.";
    }

    private async void MarkCorrectionNeeded_Click(object sender, RoutedEventArgs e)
    {
        await MarkSimpleWorkflowStateAsync("correction", "Correction needed", WorkflowState.CorrectionNeeded, "Correction needed");
    }

    private async void MarkResubmitted_Click(object sender, RoutedEventArgs e)
    {
        await MarkSimpleWorkflowStateAsync("pending", "Resubmitted", WorkflowState.Resubmitted, "Resubmitted");
    }

    private async void MarkDataLicensing_Click(object sender, RoutedEventArgs e)
    {
        await MarkSimpleWorkflowStateAsync("accepted", "Data licensing only", WorkflowState.DataLicensingOnly, "Data licensing only");
    }

    private async Task MarkSimpleWorkflowStateAsync(string tabState, string statusText, WorkflowState wfState, string label)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        if (targets.Count == 0) return;

        foreach (var item in targets)
        {
            await _databaseService.UpsertPortfolioStateAsync(item.FileName, tabState, statusText);
            item.PortalStatus = label;
            item.State = wfState;
            item.IsSelected = false;
        }

        await RefreshPortfolioFromDbAsync();
        RebuildFilterOptions();
        ApplyFilter();
        UpdateStats();
        UpdateSelectedSummary();
        StatusText.Text = $"Marked {targets.Count} file(s) as {label}.";
    }

    private async void MarkPending_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        if (targets.Count == 0) return;

        var moved = 0;
        foreach (var item in targets)
        {
            await _databaseService.UpsertPortfolioStateAsync(item.FileName, "pending", "Pending");
            item.PortalStatus = "Pending";
            item.State = WorkflowState.PendingReview;
            item.IsSelected = false;

            if (_config.AutoMoveByStatus && TryMoveFileToFolder(item.FullPath, _config.ResolvedPendingPath, out _))
                moved++;
        }

        await RefreshPortfolioFromDbAsync();
        if (moved > 0)
            await ScanAndReconcileAsync();
        else
        {
            ApplyFilter();
            UpdateStats();
            UpdateSelectedSummary();
        }
        StatusText.Text = moved > 0
            ? $"Marked {targets.Count} file(s) as pending review and moved {moved} to Pending folder."
            : $"Marked {targets.Count} file(s) as pending review.";
    }

    private async void MarkAccepted_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        if (targets.Count == 0) return;

        var moved = 0;
        foreach (var item in targets)
        {
            await _databaseService.UpsertPortfolioStateAsync(item.FileName, "accepted", "Accepted");
            item.PortalStatus = "Accepted";
            item.State = WorkflowState.Accepted;
            item.IsSelected = false;

            if (_config.AutoMoveByStatus && TryMoveFileToFolder(item.FullPath, _config.ResolvedAcceptedPath, out _))
                moved++;
        }

        await RefreshPortfolioFromDbAsync();
        if (moved > 0)
            await ScanAndReconcileAsync();
        else
        {
            ApplyFilter();
            UpdateStats();
            UpdateSelectedSummary();
        }
        StatusText.Text = moved > 0
            ? $"Marked {targets.Count} file(s) as accepted and moved {moved} to Accepted folder."
            : $"Marked {targets.Count} file(s) as accepted.";
    }

    private async void MarkRejected_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        if (targets.Count == 0) return;

        var reason = PromptForText("Mark as Rejected", "Optional rejection reason:", string.Empty) ?? string.Empty;
        var moved = 0;

        foreach (var item in targets)
        {
            await _databaseService.UpsertPortfolioStateAsync(item.FileName, "rejected", "Rejected", reason.Trim());
            item.PortalStatus = "Rejected";
            item.State = WorkflowState.Rejected;
            if (!string.IsNullOrWhiteSpace(reason))
                item.RejectionReason = reason.Trim();
            item.IsSelected = false;

            if (_config.AutoMoveByStatus && TryMoveFileToFolder(item.FullPath, _config.ResolvedRejectedPath, out _))
                moved++;
        }

        await RefreshPortfolioFromDbAsync();
        if (moved > 0)
            await ScanAndReconcileAsync();
        else
        {
            ApplyFilter();
            UpdateStats();
            UpdateSelectedSummary();
        }
        StatusText.Text = moved > 0
            ? $"Marked {targets.Count} file(s) as rejected and moved {moved} to Rejected folder."
            : $"Marked {targets.Count} file(s) as rejected.";
    }

    private async void RemoveLocalRecord_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        if (targets.Count == 0) return;

        var confirm = MessageBox.Show(this,
            $"Remove SQLite tracking (uploaded & portfolio status) for {targets.Count} file(s)?\nThe local image files on disk will NOT be deleted.",
            "Remove from Database", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        foreach (var item in targets)
        {
            await _databaseService.RemoveUploadedAsync(item.FileName);
            await _databaseService.DeletePortfolioItemAsync(string.Empty, item.FileName);
            item.Status = UploadStatus.Ready;
            item.UploadedSource = string.Empty;
            item.UploadedAt = null;
            item.PortalStatus = string.Empty;
            item.RejectionReason = string.Empty;
            item.State = ResolveWorkflowState(item, null);
            item.IsSelected = false;
        }

        await RefreshPortfolioFromDbAsync();
        RebuildFilterOptions();
        ApplyFilter();
        UpdateStats();
        UpdateSelectedSummary();
        StatusText.Text = $"Removed SQLite records for {targets.Count} file(s).";
    }

    private async void RemovePortfolioItem_Click(object sender, RoutedEventArgs e)
    {
        if (PortfolioGrid.SelectedItem is not PortfolioItemRow row)
            return;

        var confirm = MessageBox.Show(this,
            $"Remove '{row.FileName}' from Portfolio database?",
            "Remove from Portfolio", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        await _databaseService.DeletePortfolioItemAsync(row.ShutterstockId, row.FileName);
        await RefreshPortfolioFromDbAsync();
        ApplyPortfolioToLocalItems();
        RebuildFilterOptions();
        ApplyFilter();
        UpdateStats();
        StatusText.Text = $"Removed '{row.FileName}' from Portfolio database.";
    }

    private async void UnmarkUploaded_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allItems.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
        {
            targets = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
        }
        if (targets.Count == 0) return;

        foreach (var item in targets)
        {
            await _databaseService.RemoveUploadedAsync(item.FileName);
            item.Status = UploadStatus.Ready;
            item.UploadedSource = string.Empty;
            item.UploadedAt = null;
            item.Progress = 0;
            item.IsSelected = false;
        }

        ApplyFilter();
        UpdateStats();
        UpdateSelectedSummary();
        StatusText.Text = $"Removed {targets.Count} file(s) from SQLite uploaded records.";
    }

    private async void UploadSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_isUploading) return;

        var queue = _allItems.Where(i => i.IsSelected).ToList();
        if (queue.Count == 0)
        {
            MessageBox.Show(this, "Check one or more files to upload.", "Nothing Selected",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_credentials?.HasCredentials != true)
        {
            MessageBox.Show(this, "Please configure and save your Shutterstock FTPS login in Settings first.",
                "FTPS Credentials Required", MessageBoxButton.OK, MessageBoxImage.Information);
            Settings_Click(sender, e);
            return;
        }

        var alreadyCount = queue.Count(i => i.IsAlreadyUploaded);
        if (alreadyCount > 0)
        {
            var confirm = MessageBox.Show(this,
                $"{alreadyCount} selected file(s) are already marked as uploaded.\nDo you still want to upload all {queue.Count} selected file(s)?",
                "Already Uploaded Warning", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        _isUploading = true;
        _uploadCts = new CancellationTokenSource();
        SetUploadUiState(true);
        OverallProgressBar.Value = 0;

        var completed = 0;
        var failed = 0;
        var totalBytes = queue.Sum(q => q.FileSizeBytes);
        long completedBytes = 0;

        try
        {
            for (var i = 0; i < queue.Count; i++)
            {
                _uploadCts.Token.ThrowIfCancellationRequested();

                var item = queue[i];
                item.Status = UploadStatus.Uploading;
                item.ErrorMessage = string.Empty;
                item.Progress = 0;
                UploadCurrentFileText.Text = $"Uploading {i + 1}/{queue.Count}  ·  {item.FileName}";
                UploadBytesText.Text = $"{MediaItem.FormatBytes(completedBytes)} / {MediaItem.FormatBytes(totalBytes)}";
                UploadPercentText.Text = totalBytes > 0 ? $"{(completedBytes * 100.0 / totalBytes):0}%" : $"{(i * 100.0 / queue.Count):0}%";
                StatusText.Text = $"Uploading {i + 1}/{queue.Count}: {item.FileName}";

                var baseBytes = completedBytes;
                var fileProgress = new Progress<double>(pct =>
                {
                    item.Progress = pct;
                    var currentFileBytes = (long)(item.FileSizeBytes * (pct / 100.0));
                    var uploadedSoFar = Math.Min(totalBytes, baseBytes + currentFileBytes);
                    var overall = totalBytes > 0
                        ? (uploadedSoFar * 100.0 / totalBytes)
                        : (((i + pct / 100.0) / queue.Count) * 100.0);

                    OverallProgressBar.Value = overall;
                    UploadPercentText.Text = $"{overall:0}%";
                    UploadBytesText.Text = $"{MediaItem.FormatBytes(uploadedSoFar)} / {MediaItem.FormatBytes(totalBytes)}  ({pct:0}% this file)";
                });

                try
                {
                    var remotePath = await _ftpsService.UploadFileAsync(
                        _credentials,
                        item.FullPath,
                        item.FileName,
                        fileProgress,
                        _uploadCts.Token);

                    completedBytes += item.FileSizeBytes;

                    var now = DateTime.UtcNow;
                    await _databaseService.UpsertUploadedAsync(new UploadedRecord(
                        FileName: item.FileName,
                        Category: item.Category,
                        FileSizeBytes: item.FileSizeBytes,
                        RemotePath: remotePath,
                        Source: "FTPS",
                        UploadedAtUtc: now,
                        Notes: $"Uploaded to {_credentials.Host}"));
                    await _databaseService.LogEventAsync(item.FileName, item.Category, "Uploaded", remotePath);

                    item.Status = UploadStatus.Uploaded;
                    item.UploadedSource = "FTPS";
                    item.UploadedAt = now;
                    item.Progress = 100;
                    item.State = item.HasCompleteMetadata ? WorkflowState.ReadyToSubmit : WorkflowState.NeedsAttention;
                    item.ExistsOnRemoteFtps = true;
                    item.IsSelected = false;
                    _remoteFileNames.Add(item.FileName);
                    completed++;

                    if (_config.MoveToUploadedAfterUpload && !string.IsNullOrWhiteSpace(_config.ResolvedUploadedPath))
                    {
                        TryMoveFileToFolder(item.FullPath, _config.ResolvedUploadedPath, out _);
                    }
                }
                catch (OperationCanceledException)
                {
                    item.Status = UploadStatus.Ready;
                    item.Progress = 0;
                    throw;
                }
                catch (Exception ex)
                {
                    item.Status = UploadStatus.Failed;
                    item.ErrorMessage = ex.Message;
                    item.Progress = 0;
                    failed++;
                    await _databaseService.LogEventAsync(item.FileName, item.Category, "Failed", ex.Message);
                }
            }

            OverallProgressBar.Value = 100;
            StatusText.Text = failed == 0
                ? $"Finished uploading {completed} file(s) successfully."
                : $"Completed: {completed} uploaded, {failed} failed. Hover red status badges for details.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = $"Upload cancelled after {completed} completed file(s).";
        }
        finally
        {
            _uploadCts?.Dispose();
            _uploadCts = null;
            _isUploading = false;
            SetUploadUiState(false);

            if (_config.MoveToUploadedAfterUpload && completed > 0)
                await ScanAndReconcileAsync();
            else
            {
                ApplyFilter();
                UpdateStats();
                UpdateSelectedSummary();
            }
        }
    }

    private void CancelUpload_Click(object sender, RoutedEventArgs e)
    {
        _uploadCts?.Cancel();
        CancelUploadBtn.IsEnabled = false;
        StatusText.Text = "Cancelling after current transfer...";
    }

    private void SetUploadUiState(bool uploading)
    {
        UploadBtn.IsEnabled = !uploading;
        CancelUploadBtn.IsEnabled = uploading;
        CancelUploadBtn.Visibility = uploading ? Visibility.Visible : Visibility.Collapsed;
        OverallProgressBar.Visibility = uploading ? Visibility.Visible : Visibility.Collapsed;
        IdleStatusPanel.Visibility = uploading ? Visibility.Collapsed : Visibility.Visible;
        UploadProgressPanel.Visibility = uploading ? Visibility.Visible : Visibility.Collapsed;
        ScanBtn.IsEnabled = !uploading;
        SyncUploadedBtn.IsEnabled = !uploading;
        CheckRemoteBtn.IsEnabled = !uploading;
        SettingsBtn.IsEnabled = !uploading;
        MarkUploadedBtn.IsEnabled = !uploading;
        UnmarkBtn.IsEnabled = !uploading;
    }

    private void DetailsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        var show = DetailsToggleBtn.IsChecked == true;
        PreviewPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PreviewSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SplitterCol.Width = show ? new GridLength(1) : new GridLength(0);
        PreviewCol.MinWidth = show ? 250 : 0;
        PreviewCol.Width = show ? new GridLength(320) : new GridLength(0);
    }

    private async void LocalFilesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LocalFilesGrid.SelectedItem is MediaItem selected)
        {
            await LoadPreviewAsync(selected);
            return;
        }

        // Keep current preview & metadata editor intact while the user is clicking/editing inside the Details pane
        if (PreviewPane.IsKeyboardFocusWithin && _previewItem is not null)
            return;

        await LoadPreviewAsync(null);
    }

    private void LocalFilesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LocalFilesGrid.SelectedItem is MediaItem item)
            OpenFullImageViewer(item);
    }

    private void PreviewImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_previewItem is not null)
            OpenFullImageViewer(_previewItem);
    }

    private void ShowFullImage_Click(object sender, RoutedEventArgs e)
    {
        if (_previewItem is not null)
            OpenFullImageViewer(_previewItem);
    }

    private void RevealFile_Click(object sender, RoutedEventArgs e)
    {
        if (_previewItem is null || !File.Exists(_previewItem.FullPath))
            return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_previewItem.FullPath}\"") { UseShellExecute = true });
    }

    private async void LocalFilesGrid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            var selectedRows = LocalFilesGrid.SelectedItems.OfType<MediaItem>().ToList();
            if (selectedRows.Count == 0)
                return;

            var targetValue = selectedRows.Any(i => !i.IsSelected);
            foreach (var row in selectedRows)
                row.IsSelected = targetValue;

            UpdateSelectedSummary();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F2 && LocalFilesGrid.SelectedItem is MediaItem item)
        {
            e.Handled = true;
            await RenameLocalFileAsync(item);
        }
    }

    private async void RenameLocalFile_Click(object sender, RoutedEventArgs e)
    {
        if (LocalFilesGrid.SelectedItem is MediaItem item)
            await RenameLocalFileAsync(item);
    }

    private async Task RenameLocalFileAsync(MediaItem item)
    {
        if (!File.Exists(item.FullPath))
        {
            MessageBox.Show(this, "File no longer exists on disk.", "Rename", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var input = PromptForText("Rename File", "New filename:", item.FileName);
        if (string.IsNullOrWhiteSpace(input))
            return;

        var newName = input.Trim();
        if (string.IsNullOrWhiteSpace(Path.GetExtension(newName)))
            newName += item.Extension;

        if (newName.Equals(item.FileName, StringComparison.Ordinal))
            return;

        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            MessageBox.Show(this, "Filename contains invalid characters.", "Rename", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dir = Path.GetDirectoryName(item.FullPath);
        if (string.IsNullOrEmpty(dir))
            return;

        var newPath = Path.Combine(dir, newName);
        if (File.Exists(newPath))
        {
            MessageBox.Show(this, $"A file named '{newName}' already exists in this folder.", "Rename", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            File.Move(item.FullPath, newPath);
            await _databaseService.RenameFileAsync(item.FileName, newName);
            await RefreshPortfolioFromDbAsync();
            await ScanAndReconcileAsync();
            StatusText.Text = $"Renamed '{item.FileName}' → '{newName}'.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not rename file:\n\n{ex.Message}", "Rename Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SetMetadataEditorState(MediaItem? item, string description, string categories, string tags, bool isEditable)
    {
        DetailDescriptionBox.Text = description;
        DetailMetaCategoriesBox.Text = categories;
        DetailTagsBox.Text = tags;

        DetailDescriptionBox.IsReadOnly = !isEditable;
        DetailMetaCategoriesBox.IsReadOnly = !isEditable;
        DetailTagsBox.IsReadOnly = !isEditable;

        var bg = isEditable ? Brushes.White : new SolidColorBrush(Color.FromRgb(243, 244, 246));
        DetailDescriptionBox.Background = bg;
        DetailMetaCategoriesBox.Background = bg;
        DetailTagsBox.Background = bg;

        SaveMetadataBtn.IsEnabled = isEditable && item is not null;
        CopyDescriptionBtn.IsEnabled = !string.IsNullOrWhiteSpace(description);
        CopyCategoriesBtn.IsEnabled = !string.IsNullOrWhiteSpace(categories);
        CopyTagsBtn.IsEnabled = !string.IsNullOrWhiteSpace(tags);

        MetadataLockText.Text = item is null
            ? string.Empty
            : isEditable
                ? "Editable"
                : $"Read-only ({item.StateDisplay})";
    }

    private async void SaveMetadata_Click(object sender, RoutedEventArgs e)
    {
        if (_previewItem is null || !_previewItem.IsMetadataEditable)
            return;

        var validCats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Abstract", "Animals/Wildlife", "Arts", "Backgrounds/Textures",
            "Beauty/Fashion", "Buildings/Landmarks", "Business/Finance",
            "Celebrities", "Education", "Food and drink", "Healthcare/Medical",
            "Holidays", "Industrial", "Interiors", "Miscellaneous", "Nature",
            "Objects", "Parks/Outdoor", "People", "Religion", "Science",
            "Signs/Symbols", "Sports/Recreation", "Technology", "Transportation",
            "Vintage"
        };
        var canonicalMap = validCats.ToDictionary(c => c, c => c, StringComparer.OrdinalIgnoreCase);

        var desc = DetailDescriptionBox.Text.Trim();
        var rawCats = DetailMetaCategoriesBox.Text
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var invalidCats = rawCats.Where(c => !canonicalMap.ContainsKey(c)).ToList();
        if (invalidCats.Count > 0)
        {
            MessageBox.Show(this,
                $"Unknown Shutterstock category: {string.Join(", ", invalidCats)}\nPlease use valid Shutterstock categories (max 2).",
                "Invalid Category", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var cleanCats = rawCats.Select(c => canonicalMap[c]).Distinct(StringComparer.Ordinal).Take(2).ToList();
        var tags = DetailTagsBox.Text
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        await _databaseService.UpsertMetadataOverrideAsync(_previewItem.FileName, desc, cleanCats, tags);

        _previewItem.Description = desc;
        _previewItem.MetadataCategories = cleanCats;
        _previewItem.Tags = tags;

        if (_previewItem.IsAlreadyUploaded && _previewItem.State is WorkflowState.NeedsAttention or WorkflowState.ReadyToSubmit)
        {
            var pRow = FindPortfolioMatch(_previewItem.FileName);
            if (pRow is null)
                _previewItem.State = _previewItem.HasCompleteMetadata ? WorkflowState.ReadyToSubmit : WorkflowState.NeedsAttention;
        }

        SetMetadataEditorState(
            _previewItem,
            desc,
            string.Join(", ", cleanCats),
            string.Join(", ", tags),
            _previewItem.IsMetadataEditable);

        var keepItem = _previewItem;
        RebuildFilterOptions();
        ApplyFilter();
        UpdateStats();

        if (keepItem is not null && _filteredItems.Contains(keepItem))
        {
            LocalFilesGrid.SelectedItem = keepItem;
            LocalFilesGrid.ScrollIntoView(keepItem);
        }

        StatusText.Text = $"Saved metadata for '{keepItem?.FileName}' ({cleanCats.Count} categories, {tags.Count} tags).";
    }

    private void CopyFileName_Click(object sender, RoutedEventArgs e)
    {
        var text = PreviewFileNameText.Text.Trim();
        if (string.IsNullOrEmpty(text) || text == "No file selected")
            return;
        Clipboard.SetText(text);
        StatusText.Text = $"Copied filename: {text}";
    }

    private void CopyDescription_Click(object sender, RoutedEventArgs e)
    {
        var text = DetailDescriptionBox.Text.Trim();
        if (string.IsNullOrEmpty(text))
            return;
        Clipboard.SetText(text);
        StatusText.Text = "Copied description to clipboard.";
    }

    private void CopyCategories_Click(object sender, RoutedEventArgs e)
    {
        if (_previewItem is null || _previewItem.MetadataCategories.Count == 0)
            return;
        var text = string.Join(", ", _previewItem.MetadataCategories);
        Clipboard.SetText(text);
        StatusText.Text = $"Copied categories: {text}";
    }

    private void CopyTags_Click(object sender, RoutedEventArgs e)
    {
        if (_previewItem is null || _previewItem.Tags.Count == 0)
            return;
        var text = string.Join(", ", _previewItem.Tags);
        Clipboard.SetText(text);
        StatusText.Text = $"Copied {_previewItem.Tags.Count} tag(s) to clipboard.";
    }

    private void OpenFullImageViewer(MediaItem item)
    {
        var list = _filteredItems.ToList();
        var idx = list.IndexOf(item);
        if (idx < 0)
        {
            list = [item];
            idx = 0;
        }

        var viewer = new FullImageWindow(list, idx)
        {
            Owner = this
        };
        viewer.ShowDialog();
    }

    private async Task LoadPreviewAsync(MediaItem? item)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        var ct = _previewCts.Token;

        _previewItem = item;

        if (item is null)
        {
            PreviewImage.Source = null;
            PreviewPlaceholderText.Text = "Select a file to preview";
            PreviewPlaceholderText.Visibility = Visibility.Visible;
            PreviewFileNameText.Text = "No file selected";
        CopyFileNameBtn.IsEnabled = false;
            ShowFullImageBtn.IsEnabled = false;
            RevealFileBtn.IsEnabled = false;
            DetailTypeText.Text = "—";
            DetailCategoryText.Text = "—";
            DetailSizeText.Text = "—";
            DetailDimensionsText.Text = "—";
            DetailModifiedText.Text = "—";
            DetailStatusText.Text = "—";
            DetailUploadedAtText.Text = "—";
            DetailRemoteText.Text = "—";
            DetailPortalText.Text = "—";
            DetailReasonText.Text = "—";
            DetailLocationText.Text = "—";
            SetMetadataEditorState(null, string.Empty, string.Empty, string.Empty, isEditable: false);
            return;
        }

        PreviewFileNameText.Text = item.FileName;
        CopyFileNameBtn.IsEnabled = !string.IsNullOrWhiteSpace(item.FileName);
        ShowFullImageBtn.IsEnabled = true;
        RevealFileBtn.IsEnabled = File.Exists(item.FullPath);

        DetailTypeText.Text = $"{item.Extension.TrimStart('.').ToUpperInvariant()} File";
        DetailCategoryText.Text = item.Category;
        DetailSizeText.Text = item.FileSizeDisplay;
        DetailDimensionsText.Text = "Loading...";
        DetailModifiedText.Text = item.LastModifiedDisplay;
        DetailStatusText.Text = item.StatusLabel;
        DetailUploadedAtText.Text = item.UploadedAtDisplay;
        DetailRemoteText.Text = item.RemoteBadge;
        DetailPortalText.Text = item.PortalBadge;
        DetailReasonText.Text = string.IsNullOrWhiteSpace(item.RejectionReason) ? "—" : item.RejectionReason;
        DetailLocationText.Text = Path.GetDirectoryName(item.FullPath) ?? item.FullPath;
        SetMetadataEditorState(
            item,
            item.Description,
            string.Join(", ", item.MetadataCategories),
            string.Join(", ", item.Tags),
            item.IsMetadataEditable);

        if (!File.Exists(item.FullPath) || !PreviewableImageExtensions.Contains(item.Extension))
        {
            PreviewImage.Source = null;
            PreviewPlaceholderText.Text = File.Exists(item.FullPath)
                ? $"No inline preview for {item.Extension.ToUpperInvariant()} files"
                : "File not found on disk";
            PreviewPlaceholderText.Visibility = Visibility.Visible;
            DetailDimensionsText.Text = "—";
            return;
        }

        PreviewPlaceholderText.Text = "Loading preview...";
        PreviewPlaceholderText.Visibility = Visibility.Visible;

        try
        {
            var result = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();

                // Read true pixel dimensions from frame header without decoding the whole 30MB bitmap
                int origW = 0, origH = 0;
                using (var fs = new FileStream(item.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                    if (decoder.Frames.Count > 0)
                    {
                        origW = decoder.Frames[0].PixelWidth;
                        origH = decoder.Frames[0].PixelHeight;
                    }
                }

                ct.ThrowIfCancellationRequested();

                // Fast thumbnail decode for the preview pane
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.DecodePixelWidth = 640;
                bmp.UriSource = new Uri(item.FullPath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();

                return (bmp, origW, origH);
            }, ct);

            if (ct.IsCancellationRequested || _previewItem != item)
                return;

            PreviewImage.Source = result.bmp;
            PreviewPlaceholderText.Visibility = Visibility.Collapsed;

            if (result.origW > 0 && result.origH > 0)
            {
                var mp = (result.origW * (double)result.origH) / 1_000_000.0;
                DetailDimensionsText.Text = $"{result.origW} × {result.origH} ({mp:0.0} MP)";
            }
            else
            {
                DetailDimensionsText.Text = "—";
            }
        }
        catch (OperationCanceledException)
        {
            // User selected another row quickly
        }
        catch
        {
            if (_previewItem == item)
            {
                PreviewImage.Source = null;
                PreviewPlaceholderText.Text = "Could not load image preview";
                PreviewPlaceholderText.Visibility = Visibility.Visible;
                DetailDimensionsText.Text = "—";
            }
        }
    }
}
