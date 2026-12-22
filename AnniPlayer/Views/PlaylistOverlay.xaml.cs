
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AnniPlayer.Services;

namespace AnniPlayer.Views
{
    public sealed class PlaylistSummaryItem
    {
        public string Name { get; set; } = string.Empty;
        public string Display { get; set; } = string.Empty;
    }

    public class MergeItem
    {
        public string Name { get; set; } = string.Empty;
        public bool IsSelected { get; set; }
    }

    public class FileItem : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string SizeDisplay { get; set; } = string.Empty;
        public string TypeIcon { get; set; } = "\uE8B2";
        public bool IsMissing { get; set; }

        private BitmapSource? _thumbnail;
        public BitmapSource? Thumbnail
        {
            get => _thumbnail;
            private set
            {
                if (!ReferenceEquals(_thumbnail, value))
                {
                    _thumbnail = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
                }
            }
        }

        private CancellationTokenSource? _thumbCts;
        private bool _thumbLoaded;

        public static FileItem Create(string path)
        {
            bool isUrl = PlaylistManager.IsNetworkUrl(path);
            bool isMissing = false;
            string sizeDisplay;

            if (string.IsNullOrWhiteSpace(path))
            {
                sizeDisplay = string.Empty;
                isMissing = true;
            }
            else if (isUrl)
            {
                sizeDisplay = "URL";
            }
            else
            {
                bool exists = false;
                long length = 0;
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists)
                    {
                        exists = true;
                        length = fi.Length;
                    }
                }
                catch { }

                if (exists)
                {
                    sizeDisplay = FormatSize(length);
                }
                else
                {
                    isMissing = true;
                    string missingLabel = I18nService.Instance["LibraryFileMissing"];
                    sizeDisplay = string.IsNullOrEmpty(missingLabel) || missingLabel.StartsWith("[") ? "--" : missingLabel;
                }
            }

            var item = new FileItem
            {
                Name = string.IsNullOrWhiteSpace(path) ? string.Empty : System.IO.Path.GetFileName(path),
                Path = path,
                SizeDisplay = sizeDisplay,
                TypeIcon = GetMediaTypeIcon(path),
                IsMissing = isMissing
            };

            if (!isMissing && !isUrl && ThumbnailService.Instance.TryGetCached(path, out var cached))
            {
                item._thumbnail = cached;
                item._thumbLoaded = true;
            }

            return item;
        }

        public void BeginThumbnailLoad(CancellationToken listToken, Dispatcher dispatcher)
        {
            if (_thumbLoaded || IsMissing || string.IsNullOrWhiteSpace(Path) || PlaylistManager.IsNetworkUrl(Path))
            {
                return;
            }

            if (ThumbnailService.Instance.TryGetCached(Path, out var cached))
            {
                Thumbnail = cached;
                _thumbLoaded = true;
                return;
            }

            CancelThumbnailLoad();

            var cts = CancellationTokenSource.CreateLinkedTokenSource(listToken);
            _thumbCts = cts;
            var token = cts.Token;
            _ = LoadThumbnailInternalAsync(cts, token, dispatcher);
        }

        public void CancelThumbnailLoad()
        {
            var cts = Interlocked.Exchange(ref _thumbCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
        }

        private async Task LoadThumbnailInternalAsync(CancellationTokenSource cts, CancellationToken token, Dispatcher dispatcher)
        {
            try
            {
                await Task.Delay(80, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                var bmp = await ThumbnailService.Instance.GetThumbnailAsync(Path, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                await dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    Thumbnail = bmp;
                    _thumbLoaded = true;
                }, DispatcherPriority.Background);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                Interlocked.CompareExchange(ref _thumbCts, null, cts);
                cts.Dispose();
            }
        }

        public static string GetMediaTypeIcon(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "\uE8B2";
            if (PlaylistManager.IsNetworkUrl(path))
            {
                return "\uE774"; // Globe
            }
            if (PlaylistManager.IsAudioFile(path))
            {
                return "\uEC4F"; // Music Note
            }
            if (PlaylistManager.IsImageFile(path))
            {
                return "\uEB9F"; // Photo/Picture
            }
            // Default: Video
            return "\uE8B2"; // Video
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 0) return string.Empty;
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{(bytes / 1024.0):0.#} KB";
            if (bytes < 1024 * 1024 * 1024) return $"{(bytes / (1024.0 * 1024.0)):0.#} MB";
            return $"{(bytes / (1024.0 * 1024.0 * 1024.0)):0.##} GB";
        }

        public static string GetSizeString(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            if (PlaylistManager.IsNetworkUrl(path)) return "URL";
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists)
                {
                    return FormatSize(fi.Length);
                }
            }
            catch { }
            string missingLabel = I18nService.Instance["LibraryFileMissing"];
            return string.IsNullOrEmpty(missingLabel) || missingLabel.StartsWith("[") ? "--" : missingLabel;
        }
    }

    public partial class PlaylistOverlay : System.Windows.Controls.UserControl
    {
        public event EventHandler? CloseRequested;
        public event EventHandler<string>? PlayRequested;
        public event EventHandler<IReadOnlyList<string>>? PlayMultipleRequested;
        public event Action<string, string>? PlaySpecificFileRequested;

        public bool IsEditingOrMerging => viewEdit.Visibility == Visibility.Visible || viewMerge.Visibility == Visibility.Visible;

        private ObservableCollection<string> _editFiles = new ObservableCollection<string>();
        private string _editingPlaylistName = string.Empty;
        private bool _isNewPlaylist = false;
        private ObservableCollection<MergeItem> _mergeItems = new ObservableCollection<MergeItem>();
        private ObservableCollection<MergeItem> _pickImportItems = new ObservableCollection<MergeItem>();
        private CancellationTokenSource _playlistThumbCts = new();
        private CancellationTokenSource? _hoverPreviewCts;
        private string _currentLibrarySortField = string.Empty;
        private bool _librarySortAscending = true;

        public PlaylistOverlay()
        {
            InitializeComponent();
            this.Loaded += PlaylistOverlay_Loaded;
            this.KeyDown += PlaylistOverlay_KeyDown;
            lbEditFiles.ItemsSource = _editFiles;
            lbMergePlaylists.ItemsSource = _mergeItems;
            lbPickPlaylists.ItemsSource = _pickImportItems;
        }

        private void PlaylistOverlay_Loaded(object sender, RoutedEventArgs e)
        {
            ResetAndRefresh();
        }

        public void ResetAndRefresh()
        {
            CancelAllPendingThumbnails();
            _currentLibrarySortField = string.Empty;
            _librarySortAscending = true;
            UpdateSortButtonsUI();
            _isNewPlaylist = false;
            _editingPlaylistName = string.Empty;
            _editFiles.Clear();
            _mergeItems.Clear();
            _pickImportItems.Clear();
            if (overlayPickPlaylists != null) overlayPickPlaylists.Visibility = Visibility.Collapsed;
            this.Focusable = true;
            this.Focus();
            SwitchToView("Selection");
            RefreshPlaylists();
        }

        private void PlaylistOverlay_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                if (viewEdit.Visibility == Visibility.Visible)
                {
                    if (overlayPickPlaylists != null && overlayPickPlaylists.Visibility == Visibility.Visible)
                    {
                        overlayPickPlaylists.Visibility = Visibility.Collapsed;
                        _pickImportItems.Clear();
                        e.Handled = true;
                        return;
                    }
                    _isNewPlaylist = false;
                    _editingPlaylistName = string.Empty;
                    _editFiles.Clear();
                    SwitchToView("Selection");
                    e.Handled = true;
                }
                else if (viewMerge.Visibility == Visibility.Visible)
                {
                    _mergeItems.Clear();
                    SwitchToView("Selection");
                    e.Handled = true;
                }
                else
                {
                    CloseRequested?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        private void SwitchToView(string viewName)
        {
            viewSelection.Visibility = Visibility.Collapsed;
            viewEdit.Visibility = Visibility.Collapsed;
            viewMerge.Visibility = Visibility.Collapsed;
            txtTitle.Text = I18nService.Instance["LibraryTitle"];

            if (viewName == "Selection")
            {
                viewSelection.Visibility = Visibility.Visible;
                lbPlaylists.Focus();
            }
            else if (viewName == "Edit")
            {
                viewEdit.Visibility = Visibility.Visible;
                txtTitle.Text = _isNewPlaylist 
                    ? I18nService.Instance["LibraryTitleNew"] 
                    : I18nService.Instance["LibraryTitleEdit"];
                txtEditName.Focus();
                txtEditName.SelectAll();
            }
            else if (viewName == "Merge")
            {
                viewMerge.Visibility = Visibility.Visible;
                txtTitle.Text = I18nService.Instance["LibraryTitleMerge"];
                txtMergeName.Focus();
                txtMergeName.SelectAll();
            }
        }

        private void RefreshPlaylists()
        {
            RefreshPlaylistsPreserveSelection(null);
        }

        private void RefreshPlaylistsPreserveSelection(string? targetSelected = null)
        {
            string? selected = targetSelected ?? (lbPlaylists.SelectedValue as string);
            var playlistItems = new List<PlaylistSummaryItem>();
            foreach (var key in PlaylistManager.Instance.SavedPlaylists.Keys.OrderBy(k => k))
            {
                var count = PlaylistManager.Instance.SavedPlaylists[key].Count;
                string countFmt = I18nService.Instance["LibraryVideosCount"];
                if (string.IsNullOrEmpty(countFmt) || countFmt.StartsWith("[")) countFmt = "({0} 个媒体文件)";
                playlistItems.Add(new PlaylistSummaryItem { Name = key, Display = $"{key} ({string.Format(countFmt, count)})" });
            }
            lbPlaylists.DisplayMemberPath = "Display";
            lbPlaylists.SelectedValuePath = "Name";
            lbPlaylists.ItemsSource = playlistItems;
            
            if (!string.IsNullOrEmpty(selected) && PlaylistManager.Instance.SavedPlaylists.ContainsKey(selected))
            {
                lbPlaylists.SelectedValue = selected;
            }
            else if (playlistItems.Count > 0)
            {
                lbPlaylists.SelectedIndex = 0;
            }
            else
            {
                lbFiles.ItemsSource = null;
                txtSelectedPlaylist.Text = I18nService.Instance["LibraryNoSelection"];
            }
            UpdateSelectionFooterState();
        }

        private List<string> GetSelectedPlaylistNames()
        {
            return lbPlaylists.SelectedItems
                .OfType<PlaylistSummaryItem>()
                .Select(x => x.Name)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();
        }

        private static void SetActionButtonEnabled(System.Windows.Controls.Button? btn, bool enabled)
        {
            if (btn == null) return;
            btn.IsEnabled = enabled;
            btn.Opacity = enabled ? 1.0 : 0.35;
        }

        private void UpdateSelectionFooterState()
        {
            int selCount = GetSelectedPlaylistNames().Count;
            bool allowSingleActions = selCount < 2;

            SetActionButtonEnabled(btnLoad, selCount >= 1);
            SetActionButtonEnabled(btnDelete, selCount >= 1);
            SetActionButtonEnabled(btnClearAll, PlaylistManager.Instance.SavedPlaylists.Count > 0);

            SetActionButtonEnabled(btnNew, allowSingleActions);
            SetActionButtonEnabled(btnEditMode, allowSingleActions);
            SetActionButtonEnabled(btnMergeMode, allowSingleActions);
            SetActionButtonEnabled(btnImport, allowSingleActions);
            SetActionButtonEnabled(btnExport, allowSingleActions);

            SetActionButtonEnabled(btnSortName, selCount == 1);
            SetActionButtonEnabled(btnSortDate, selCount == 1);
            SetActionButtonEnabled(btnCleanInvalid, allowSingleActions);
        }

        private void LbPlaylists_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            _currentLibrarySortField = string.Empty;
            _librarySortAscending = true;
            UpdateSortButtonsUI();
            UpdateSelectionFooterState();
            RefreshSelectedPlaylistFiles();
        }

        private void UpdateSortButtonsUI()
        {
            string nameBase = I18nService.Instance["LibraryBtnSortName"];
            if (string.IsNullOrEmpty(nameBase) || nameBase.StartsWith("[")) nameBase = "Name";
            string dateBase = I18nService.Instance["LibraryBtnSortDate"];
            if (string.IsNullOrEmpty(dateBase) || dateBase.StartsWith("[")) dateBase = "Date";

            string arrow = _librarySortAscending ? " ↑" : " ↓";

            if (btnSortName != null)
            {
                bool active = _currentLibrarySortField == "name";
                btnSortName.Content = active ? (nameBase + arrow) : nameBase;
                btnSortName.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, active ? "ThemeAccentBrush" : "ThemeTextBrush");
                btnSortName.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, active ? "ThemeAccentBrush" : "ThemeBorderBrush");
            }

            if (btnSortDate != null)
            {
                bool active = _currentLibrarySortField == "date";
                btnSortDate.Content = active ? (dateBase + arrow) : dateBase;
                btnSortDate.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, active ? "ThemeAccentBrush" : "ThemeTextBrush");
                btnSortDate.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, active ? "ThemeAccentBrush" : "ThemeBorderBrush");
            }
        }

        private void BtnSortByName_Click(object sender, RoutedEventArgs e)
        {
            if (lbPlaylists.SelectedValue is not string playlistName) return;
            if (!PlaylistManager.Instance.SavedPlaylists.TryGetValue(playlistName, out var files) || files.Count <= 1) return;

            if (_currentLibrarySortField == "name")
            {
                _librarySortAscending = !_librarySortAscending;
            }
            else
            {
                _currentLibrarySortField = "name";
                _librarySortAscending = true;
            }

            var ordered = _librarySortAscending
                ? files.OrderBy(p => Path.GetFileName(p) ?? p, StringComparer.OrdinalIgnoreCase).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList()
                : files.OrderByDescending(p => Path.GetFileName(p) ?? p, StringComparer.OrdinalIgnoreCase).ThenByDescending(p => p, StringComparer.OrdinalIgnoreCase).ToList();

            files.Clear();
            files.AddRange(ordered);
            PlaylistManager.Instance.SaveLibrary();

            UpdateSortButtonsUI();
            RefreshSelectedPlaylistFiles();
        }

        private async void BtnSortByDate_Click(object sender, RoutedEventArgs e)
        {
            if (lbPlaylists.SelectedValue is not string playlistName) return;
            if (!PlaylistManager.Instance.SavedPlaylists.TryGetValue(playlistName, out var files) || files.Count <= 1) return;

            if (_currentLibrarySortField == "date")
            {
                _librarySortAscending = !_librarySortAscending;
            }
            else
            {
                _currentLibrarySortField = "date";
                _librarySortAscending = true;
            }

            bool asc = _librarySortAscending;
            var snapshot = files.ToList();
            if (btnSortName != null) btnSortName.IsEnabled = false;
            if (btnSortDate != null) btnSortDate.IsEnabled = false;

            try
            {
                var ordered = await Task.Run(() =>
                {
                    var stamped = snapshot.Select(p =>
                    {
                        DateTime dt = DateTime.MinValue;
                        if (!string.IsNullOrWhiteSpace(p) && !PlaylistManager.IsNetworkUrl(p))
                        {
                            try
                            {
                                if (File.Exists(p)) dt = File.GetLastWriteTimeUtc(p);
                            }
                            catch { }
                        }
                        return (Path: p, Date: dt, Name: Path.GetFileName(p) ?? p);
                    }).ToList();

                    return asc
                        ? stamped.OrderBy(x => x.Date).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(x => x.Path).ToList()
                        : stamped.OrderByDescending(x => x.Date).ThenByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(x => x.Path).ToList();
                });

                if (PlaylistManager.Instance.SavedPlaylists.TryGetValue(playlistName, out var liveFiles))
                {
                    liveFiles.Clear();
                    liveFiles.AddRange(ordered);
                    PlaylistManager.Instance.SaveLibrary();
                }

                UpdateSortButtonsUI();
                if (string.Equals(lbPlaylists.SelectedValue as string, playlistName, StringComparison.Ordinal))
                {
                    RefreshSelectedPlaylistFiles();
                }
            }
            finally
            {
                if (btnSortName != null) btnSortName.IsEnabled = true;
                if (btnSortDate != null) btnSortDate.IsEnabled = true;
            }
        }

        private void CancelAllPendingThumbnails()
        {
            HideThumbPreview();
            var newCts = new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _playlistThumbCts, newCts);
            try { oldCts.Cancel(); } catch { }
            oldCts.Dispose();
        }

        private void HideThumbPreview()
        {
            var cts = Interlocked.Exchange(ref _hoverPreviewCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
            popupThumbPreview.IsOpen = false;
            imgThumbPreview.Source = null;
        }

        private void ThumbHost_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is FileItem item &&
                !item.IsMissing && !string.IsNullOrWhiteSpace(item.Path) && !PlaylistManager.IsNetworkUrl(item.Path))
            {
                HideThumbPreview();
                var cts = CancellationTokenSource.CreateLinkedTokenSource(_playlistThumbCts.Token);
                _hoverPreviewCts = cts;
                _ = ShowThumbPreviewAfterDelayAsync(fe, item.Path, cts, cts.Token);
            }
        }

        private void ThumbHost_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            HideThumbPreview();
        }

        private async Task ShowThumbPreviewAfterDelayAsync(FrameworkElement anchor, string path, CancellationTokenSource cts, CancellationToken token)
        {
            try
            {
                await Task.Delay(300, token);
                if (token.IsCancellationRequested || !anchor.IsLoaded || !anchor.IsMouseOver) return;

                var largeBmp = await ThumbnailService.Instance.GetLargeThumbnailAsync(path, token);
                if (token.IsCancellationRequested || largeBmp == null || !anchor.IsLoaded || !anchor.IsMouseOver) return;

                imgThumbPreview.Source = largeBmp;
                popupThumbPreview.PlacementTarget = anchor;
                popupThumbPreview.IsOpen = true;
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                Interlocked.CompareExchange(ref _hoverPreviewCts, null, cts);
                cts.Dispose();
            }
        }

        private void ThumbHost_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is FileItem item)
            {
                item.BeginThumbnailLoad(_playlistThumbCts.Token, Dispatcher);
            }
        }

        private void ThumbHost_Unloaded(object sender, RoutedEventArgs e)
        {
            if (ReferenceEquals(popupThumbPreview.PlacementTarget, sender))
            {
                HideThumbPreview();
            }
            if (sender is FrameworkElement fe && fe.DataContext is FileItem item)
            {
                item.CancelThumbnailLoad();
            }
        }

        private void ThumbHost_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (ReferenceEquals(popupThumbPreview.PlacementTarget, sender))
            {
                HideThumbPreview();
            }
            if (e.OldValue is FileItem oldItem)
            {
                oldItem.CancelThumbnailLoad();
            }
            if (sender is FrameworkElement fe && fe.IsLoaded && e.NewValue is FileItem newItem)
            {
                newItem.BeginThumbnailLoad(_playlistThumbCts.Token, Dispatcher);
            }
        }

        private void RefreshSelectedPlaylistFiles()
        {
            CancelAllPendingThumbnails();

            var selectedNames = GetSelectedPlaylistNames();
            if (selectedNames.Count >= 2)
            {
                int totalFiles = selectedNames.Sum(n => PlaylistManager.Instance.SavedPlaylists.TryGetValue(n, out var l) ? l.Count : 0);
                lbFiles.ItemsSource = null;
                txtSelectedPlaylist.Text = string.Format(I18nService.Instance["LibraryMultiSelectedHeader"], selectedNames.Count, totalFiles);
                return;
            }

            if (selectedNames.Count == 1)
            {
                string name = selectedNames[0];
                txtSelectedPlaylist.Text = name;
                if (PlaylistManager.Instance.SavedPlaylists.TryGetValue(name, out var files))
                {
                    lbFiles.ItemsSource = files.Select(FileItem.Create).ToList();
                }
                else
                {
                    lbFiles.ItemsSource = null;
                }
            }
            else
            {
                lbFiles.ItemsSource = null;
                txtSelectedPlaylist.Text = I18nService.Instance["LibraryNoSelection"];
            }
        }

        private void BtnRemoveFileFromPlaylist_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is System.Windows.Controls.Button btn && btn.Tag is FileItem fileItem && lbPlaylists.SelectedValue is string playlistName)
            {
                RemoveFileFromCurrentPlaylist(playlistName, fileItem);
            }
        }

        private void LbFiles_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Delete && lbFiles.SelectedItem is FileItem fileItem && lbPlaylists.SelectedValue is string playlistName)
            {
                RemoveFileFromCurrentPlaylist(playlistName, fileItem);
                e.Handled = true;
            }
        }

        private void RemoveFileFromCurrentPlaylist(string playlistName, FileItem fileItem)
        {
            if (PlaylistManager.Instance.SavedPlaylists.TryGetValue(playlistName, out var files))
            {
                if (files.Remove(fileItem.Path))
                {
                    PlaylistManager.Instance.SaveLibrary();

                    if (lbFiles.ItemsSource is List<FileItem> currentList)
                    {
                        int oldIdx = lbFiles.SelectedIndex;
                        currentList.Remove(fileItem);
                        lbFiles.ItemsSource = null;
                        lbFiles.ItemsSource = currentList;
                        if (currentList.Count > 0)
                        {
                            lbFiles.SelectedIndex = Math.Clamp(oldIdx, 0, currentList.Count - 1);
                        }
                    }

                    RefreshPlaylistsPreserveSelection(playlistName);
                }
            }
        }

        private void LbPlaylists_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (lbPlaylists.SelectedValue is string name)
            {
                PlayRequested?.Invoke(this, name);
                CloseRequested?.Invoke(this, EventArgs.Empty);
            }
        }

        private void LbPlaylists_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Delete)
            {
                var selected = GetSelectedPlaylistNames();
                if (selected.Count >= 2)
                {
                    e.Handled = true;
                    ConfirmAndDeletePlaylists(selected);
                }
                else if (selected.Count == 1)
                {
                    e.Handled = true;
                    ConfirmAndDeletePlaylist(selected[0]);
                }
            }
        }

        private void LbFiles_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (lbPlaylists.SelectedValue is string playlistName && lbFiles.SelectedItem is FileItem item)
            {
                PlaySpecificFileRequested?.Invoke(playlistName, item.Path);
                CloseRequested?.Invoke(this, EventArgs.Empty);
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            CancelAllPendingThumbnails();
            _currentLibrarySortField = string.Empty;
            _librarySortAscending = true;
            UpdateSortButtonsUI();
            _isNewPlaylist = false;
            _editingPlaylistName = string.Empty;
            _editFiles.Clear();
            _mergeItems.Clear();
            _pickImportItems.Clear();
            if (overlayPickPlaylists != null) overlayPickPlaylists.Visibility = Visibility.Collapsed;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }

        private void BtnLoad_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedPlaylistNames();
            if (selected.Count >= 2)
            {
                PlayMultipleRequested?.Invoke(this, selected);
                CloseRequested?.Invoke(this, EventArgs.Empty);
            }
            else if (selected.Count == 1)
            {
                PlayRequested?.Invoke(this, selected[0]);
                CloseRequested?.Invoke(this, EventArgs.Empty);
            }
        }

        private void BtnNew_Click(object sender, RoutedEventArgs e)
        {
            _isNewPlaylist = true;
            _editingPlaylistName = string.Empty;
            string defaultName = "Playlist_" + DateTime.Now.ToString("MMdd_HHmmss");
            txtEditName.Text = defaultName;
            _editFiles.Clear();
            SwitchToView("Edit");
        }

        private void BtnImport_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var ofd = new Microsoft.Win32.OpenFileDialog
                {
                    Title = I18nService.Instance["LibraryBtnImport"],
                    Filter = I18nService.Instance["LibraryImportFilter"],
                    Multiselect = true
                };

                if (ofd.ShowDialog() == true && ofd.FileNames.Length > 0)
                {
                    int totalPlaylists = 0;
                    int totalItems = 0;

                    foreach (var file in ofd.FileNames)
                    {
                        var (playlistsAdded, itemsAdded) = PlaylistManager.Instance.ImportPlaylists(file);
                        totalPlaylists += playlistsAdded;
                        totalItems += itemsAdded;
                    }

                    if (totalPlaylists > 0)
                    {
                        RefreshPlaylists();
                        string msg = string.Format(I18nService.Instance["LibraryImportSuccess"], totalPlaylists, totalItems);
                        System.Windows.MessageBox.Show(msg, I18nService.Instance["LibraryTitle"], MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        System.Windows.MessageBox.Show(string.Format(I18nService.Instance["LibraryImportFailed"], "No valid playlist items found."), I18nService.Instance["LibraryTitle"], MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(string.Format(I18nService.Instance["LibraryImportFailed"], ex.Message), I18nService.Instance["LibraryTitle"], MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnExport_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (PlaylistManager.Instance.SavedPlaylists.Count == 0)
                {
                    System.Windows.MessageBox.Show(I18nService.Instance["LibraryExportNoPlaylists"], I18nService.Instance["LibraryTitle"], MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                string? selectedPlaylist = lbPlaylists.SelectedValue as string;

                var sfd = new Microsoft.Win32.SaveFileDialog
                {
                    Title = I18nService.Instance["LibraryBtnExport"],
                    Filter = I18nService.Instance["LibraryExportFilter"]
                };

                if (!string.IsNullOrEmpty(selectedPlaylist))
                {
                    sfd.FileName = $"{selectedPlaylist}.m3u8";
                }
                else
                {
                    sfd.FileName = $"AniPlayer_Library_Backup_{DateTime.Now:yyyyMMdd}.json";
                }

                if (sfd.ShowDialog() == true && !string.IsNullOrEmpty(sfd.FileName))
                {
                    PlaylistManager.Instance.ExportPlaylists(sfd.FileName, selectedPlaylist);
                    string msg = string.Format(I18nService.Instance["LibraryExportSuccess"], sfd.FileName);
                    System.Windows.MessageBox.Show(msg, I18nService.Instance["LibraryTitle"], MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(string.Format(I18nService.Instance["LibraryExportFailed"], ex.Message), I18nService.Instance["LibraryTitle"], MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnDelete_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedPlaylistNames();
            if (selected.Count >= 2)
            {
                ConfirmAndDeletePlaylists(selected);
            }
            else if (selected.Count == 1)
            {
                ConfirmAndDeletePlaylist(selected[0]);
            }
        }

        private void ConfirmAndDeletePlaylists(IReadOnlyList<string> names)
        {
            string title = I18nService.Instance["LibraryDeleteConfirmTitle"];
            string template = I18nService.Instance["LibraryDeleteMultiConfirmMsg"];
            string message = string.Format(template, names.Count);

            var result = System.Windows.MessageBox.Show(
                message,
                title,
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);

            if (result == System.Windows.MessageBoxResult.Yes)
            {
                PlaylistManager.Instance.DeletePlaylists(names);
                RefreshPlaylists();
                if (lbPlaylists.Items.Count == 0)
                {
                    lbFiles.ItemsSource = null;
                    txtSelectedPlaylist.Text = I18nService.Instance["LibraryNoSelection"];
                }
            }
        }

        private void ConfirmAndDeletePlaylist(string name)
        {
            string title = I18nService.Instance["LibraryDeleteConfirmTitle"];
            string template = I18nService.Instance["LibraryDeleteConfirmMsg"];
            string message = string.Format(template, name);

            var result = System.Windows.MessageBox.Show(
                message, 
                title, 
                System.Windows.MessageBoxButton.YesNo, 
                System.Windows.MessageBoxImage.Warning);

            if (result == System.Windows.MessageBoxResult.Yes)
            {
                PlaylistManager.Instance.DeletePlaylist(name);
                RefreshPlaylists();
                if (lbPlaylists.Items.Count == 0)
                {
                    lbFiles.ItemsSource = null;
                    txtSelectedPlaylist.Text = I18nService.Instance["LibraryNoSelection"];
                }
            }
        }

        // --- EDIT MODE ---

        private void BtnEditMode_Click(object sender, RoutedEventArgs e)
        {
            if (lbPlaylists.SelectedValue is string name)
            {
                _isNewPlaylist = false;
                _editingPlaylistName = name;
                txtEditName.Text = name;
                _editFiles.Clear();
                if (PlaylistManager.Instance.SavedPlaylists.TryGetValue(name, out var files))
                {
                    foreach (var f in files) _editFiles.Add(f);
                }
                SwitchToView("Edit");
            }
        }

        private void BtnCancelEdit_Click(object sender, RoutedEventArgs e)
        {
            _isNewPlaylist = false;
            _editingPlaylistName = string.Empty;
            _editFiles.Clear();
            SwitchToView("Selection");
        }

        private void BtnSaveEdit_Click(object sender, RoutedEventArgs e)
        {
            string newName = txtEditName.Text.Trim();
            if (string.IsNullOrEmpty(newName))
            {
                bool isEn = I18nService.Instance.CurrentLanguage == "en-US";
                System.Windows.MessageBox.Show(
                    isEn ? "Playlist name cannot be empty." : "播放列表名称不能为空。",
                    isEn ? "Warning" : "提示",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (_isNewPlaylist)
            {
                if (PlaylistManager.Instance.SavedPlaylists.ContainsKey(newName))
                {
                    bool isEn = I18nService.Instance.CurrentLanguage == "en-US";
                    var result = System.Windows.MessageBox.Show(
                        isEn ? $"A playlist named \"{newName}\" already exists. Overwrite it?" : $"已存在名为「{newName}」的播放列表，是否覆盖？",
                        isEn ? "Confirm Overwrite" : "确认覆盖",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    if (result != MessageBoxResult.Yes)
                    {
                        return;
                    }
                }

                PlaylistManager.Instance.SavedPlaylists[newName] = new List<string>(_editFiles);
                PlaylistManager.Instance.SaveLibrary();
                _isNewPlaylist = false;
                _editingPlaylistName = string.Empty;
                _editFiles.Clear();

                SwitchToView("Selection");
                RefreshPlaylistsPreserveSelection(newName);
            }
            else
            {
                if (_editingPlaylistName != newName)
                {
                    if (PlaylistManager.Instance.SavedPlaylists.ContainsKey(newName))
                    {
                        bool isEn = I18nService.Instance.CurrentLanguage == "en-US";
                        var result = System.Windows.MessageBox.Show(
                            isEn ? $"A playlist named \"{newName}\" already exists. Overwrite it?" : $"已存在名为「{newName}」的播放列表，是否覆盖？",
                            isEn ? "Confirm Overwrite" : "确认覆盖",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Question);
                        if (result != MessageBoxResult.Yes)
                        {
                            return;
                        }
                    }

                    PlaylistManager.Instance.DeletePlaylist(_editingPlaylistName);
                }

                PlaylistManager.Instance.SavedPlaylists[newName] = new List<string>(_editFiles);
                PlaylistManager.Instance.SaveLibrary();
                _isNewPlaylist = false;
                _editingPlaylistName = string.Empty;
                _editFiles.Clear();

                SwitchToView("Selection");
                RefreshPlaylistsPreserveSelection(newName);
            }
        }

        private void LbEditFiles_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Delete && lbEditFiles.SelectedItem is string file)
            {
                _editFiles.Remove(file);
                e.Handled = true;
            }
        }

        private void BtnRemoveVideo_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn && btn.Tag is string file)
            {
                _editFiles.Remove(file);
            }
        }

        private void BtnAddVideo_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Multiselect = true,
                Filter = "视频文件|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.flv;*.rmvb;*.webm;*.ts|所有文件|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                foreach (var f in dlg.FileNames)
                {
                    if (!_editFiles.Contains(f))
                        _editFiles.Add(f);
                }
            }
        }

        private void BtnAddFolder_Click(object sender, RoutedEventArgs e)
        {
            var folderDlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择要添加的文件夹",
                Multiselect = true
            };
            if (folderDlg.ShowDialog() == true && folderDlg.FolderNames.Length > 0)
            {
                foreach (var folder in folderDlg.FolderNames)
                {
                    AddFolderToEditFiles(folder);
                }
            }
        }

        private void BtnImportFromPlaylist_Click(object sender, RoutedEventArgs e)
        {
            _pickImportItems.Clear();
            foreach (var key in PlaylistManager.Instance.SavedPlaylists.Keys.OrderBy(k => k))
            {
                if (!_isNewPlaylist && string.Equals(key, _editingPlaylistName, StringComparison.Ordinal))
                    continue;
                _pickImportItems.Add(new MergeItem { Name = key, IsSelected = false });
            }

            if (_pickImportItems.Count == 0)
            {
                System.Windows.MessageBox.Show(
                    I18nService.Instance["LibraryImportFromPlaylistNone"],
                    I18nService.Instance["LibraryTitle"],
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            overlayPickPlaylists.Visibility = Visibility.Visible;
        }

        private void BtnCancelPickImport_Click(object sender, RoutedEventArgs e)
        {
            overlayPickPlaylists.Visibility = Visibility.Collapsed;
            _pickImportItems.Clear();
        }

        private void BtnConfirmPickImport_Click(object sender, RoutedEventArgs e)
        {
            var selectedNames = _pickImportItems.Where(x => x.IsSelected).Select(x => x.Name).ToList();
            overlayPickPlaylists.Visibility = Visibility.Collapsed;
            _pickImportItems.Clear();
            if (selectedNames.Count == 0) return;

            var existingSet = new HashSet<string>(_editFiles, StringComparer.OrdinalIgnoreCase);
            int addedCount = 0;
            int skippedDuplicates = 0;

            foreach (var name in selectedNames)
            {
                if (!PlaylistManager.Instance.SavedPlaylists.TryGetValue(name, out var files)) continue;
                foreach (var f in files)
                {
                    if (string.IsNullOrWhiteSpace(f)) continue;
                    if (existingSet.Add(f))
                    {
                        _editFiles.Add(f);
                        addedCount++;
                    }
                    else
                    {
                        skippedDuplicates++;
                    }
                }
            }

            string msg = string.Format(I18nService.Instance["LibraryImportFromPlaylistDone"], addedCount, skippedDuplicates);
            System.Windows.MessageBox.Show(msg, I18nService.Instance["LibraryTitle"], MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private System.Windows.Point _dragEditStartPoint;
        private string? _draggedEditFile;
        private bool _isDraggingEditFile = false;

        private void LbEditFiles_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (FindVisualParent<System.Windows.Controls.Button>((DependencyObject)e.OriginalSource) != null) return;

            _dragEditStartPoint = e.GetPosition(null);
            var item = FindVisualParent<ListBoxItem>((DependencyObject)e.OriginalSource);
            if (item != null && item.DataContext is string filePath)
            {
                _draggedEditFile = filePath;
            }
            else
            {
                _draggedEditFile = null;
            }
        }

        private void LbEditFiles_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed && _draggedEditFile != null && !_isDraggingEditFile)
            {
                System.Windows.Point currentPos = e.GetPosition(null);
                System.Windows.Vector diff = _dragEditStartPoint - currentPos;
                if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
                    Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
                {
                    _isDraggingEditFile = true;
                    try
                    {
                        var data = new System.Windows.DataObject("AnniEditFileItem", _draggedEditFile);
                        System.Windows.DragDrop.DoDragDrop(lbEditFiles, data, System.Windows.DragDropEffects.Move);
                    }
                    finally
                    {
                        _isDraggingEditFile = false;
                        _draggedEditFile = null;
                    }
                }
            }
        }

        private void LbEditFiles_DragOver(object sender, System.Windows.DragEventArgs e)
        {
            if (e.Data.GetDataPresent("AnniEditFileItem"))
            {
                e.Effects = System.Windows.DragDropEffects.Move;
                e.Handled = true;
            }
            else if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            {
                e.Effects = System.Windows.DragDropEffects.Copy;
                e.Handled = true;
            }
        }

        private void EditFiles_Drop(object sender, System.Windows.DragEventArgs e)
        {
            if (e.Data.GetDataPresent("AnniEditFileItem"))
            {
                if (e.Data.GetData("AnniEditFileItem") is string dragged)
                {
                    int oldIndex = _editFiles.IndexOf(dragged);
                    if (oldIndex >= 0)
                    {
                        var targetItem = FindVisualParent<ListBoxItem>((DependencyObject)e.OriginalSource);
                        int newIndex;
                        if (targetItem != null && targetItem.DataContext is string target)
                        {
                            newIndex = _editFiles.IndexOf(target);
                            if (newIndex < 0) newIndex = _editFiles.Count - 1;
                        }
                        else
                        {
                            newIndex = _editFiles.Count - 1;
                        }

                        if (oldIndex != newIndex && newIndex >= 0 && newIndex < _editFiles.Count)
                        {
                            _editFiles.Move(oldIndex, newIndex);
                            lbEditFiles.SelectedIndex = newIndex;
                        }
                    }
                }
                e.Handled = true;
                return;
            }

            if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            {
                if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] paths && paths.Length > 0)
                {
                    foreach (var path in paths)
                    {
                        if (Directory.Exists(path))
                        {
                            AddFolderToEditFiles(path);
                        }
                        else if (File.Exists(path) && PlaylistManager.IsSupportedFile(path))
                        {
                            if (!_editFiles.Contains(path))
                                _editFiles.Add(path);
                        }
                    }
                }
            }
        }

        private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
        {
            while (child != null)
            {
                if (child is T parent) return parent;
                child = System.Windows.Media.VisualTreeHelper.GetParent(child);
            }
            return null;
        }

        private void AddFolderToEditFiles(string folderPath)
        {
            if (!Directory.Exists(folderPath)) return;
            try
            {
                var videoFiles = Directory.GetFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                                          .Where(PlaylistManager.IsVideoFile)
                                          .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                                          .ToList();

                if (videoFiles.Count > 0)
                {
                    foreach (var f in videoFiles)
                    {
                        if (!_editFiles.Contains(f))
                            _editFiles.Add(f);
                    }
                }
                else
                {
                    var imageFiles = Directory.GetFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                                              .Where(PlaylistManager.IsImageFile)
                                              .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                                              .ToList();
                    var audioFiles = Directory.GetFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                                              .Where(PlaylistManager.IsAudioFile)
                                              .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                                              .ToList();

                    if (imageFiles.Count > 0)
                    {
                        foreach (var f in imageFiles)
                        {
                            if (!_editFiles.Contains(f))
                                _editFiles.Add(f);
                        }
                    }
                    else if (audioFiles.Count > 0)
                    {
                        foreach (var f in audioFiles)
                        {
                            if (!_editFiles.Contains(f))
                                _editFiles.Add(f);
                        }
                    }
                }
            }
            catch { }
        }

        // --- MERGE MODE ---

        private void BtnMergeMode_Click(object sender, RoutedEventArgs e)
        {
            txtMergeName.Text = "Merged_" + DateTime.Now.ToString("MMdd_HHmmss");
            _mergeItems.Clear();
            foreach (var key in PlaylistManager.Instance.SavedPlaylists.Keys.OrderBy(k => k))
            {
                _mergeItems.Add(new MergeItem { Name = key, IsSelected = false });
            }
            SwitchToView("Merge");
        }

        private void BtnCancelMerge_Click(object sender, RoutedEventArgs e)
        {
            _mergeItems.Clear();
            SwitchToView("Selection");
        }

        private void BtnConfirmMerge_Click(object sender, RoutedEventArgs e)
        {
            string newName = txtMergeName.Text.Trim();
            if (string.IsNullOrEmpty(newName)) return;

            var selectedPlaylists = _mergeItems.Where(x => x.IsSelected).Select(x => x.Name).ToList();
            if (selectedPlaylists.Count == 0) return;

            HashSet<string> combinedFiles = new HashSet<string>();
            foreach (var pName in selectedPlaylists)
            {
                if (PlaylistManager.Instance.SavedPlaylists.TryGetValue(pName, out var files))
                {
                    foreach (var f in files) combinedFiles.Add(f);
                }
            }

            if (combinedFiles.Count > 0)
            {
                if (PlaylistManager.Instance.SavedPlaylists.ContainsKey(newName))
                {
                    bool isEn = I18nService.Instance.CurrentLanguage == "en-US";
                    var result = System.Windows.MessageBox.Show(
                        isEn ? $"A playlist named \"{newName}\" already exists. Overwrite it?" : $"已存在名为「{newName}」的播放列表，是否覆盖？",
                        isEn ? "Confirm Overwrite" : "确认覆盖",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    if (result != MessageBoxResult.Yes)
                    {
                        return;
                    }
                }

                PlaylistManager.Instance.SavedPlaylists[newName] = combinedFiles.ToList();
                PlaylistManager.Instance.SaveLibrary();
                _mergeItems.Clear();
                SwitchToView("Selection");
                RefreshPlaylistsPreserveSelection(newName);
            }
        }

        private void BtnClearAll_Click(object sender, RoutedEventArgs e)
        {
            bool isEn = Services.I18nService.Instance.CurrentLanguage == "en-US";
            string message = isEn 
                ? "Are you sure you want to clear all saved playlists and library records? This action cannot be undone."
                : "是否确认清空所有播放列表和媒体库记录？该操作无法撤销。";
            string title = isEn ? "Confirm Clear All" : "确认清空";

            var result = System.Windows.MessageBox.Show(message, title, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
            if (result == System.Windows.MessageBoxResult.Yes)
            {
                PlaylistManager.Instance.ClearAllLibrary();
                RefreshPlaylists();
                lbFiles.Items.Clear();
                txtSelectedPlaylist.Text = Services.I18nService.Instance["LibraryNoSelection"];
            }
        }

        private async void BtnCleanInvalid_Click(object sender, RoutedEventArgs e)
        {
            if (PlaylistManager.Instance.SavedPlaylists.Count == 0)
            {
                System.Windows.MessageBox.Show(
                    I18nService.Instance["LibraryCleanInvalidNoPlaylists"],
                    I18nService.Instance["LibraryCleanInvalidConfirmTitle"],
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            string? selectedPlaylist = lbPlaylists.SelectedValue as string;
            btnCleanInvalid.IsEnabled = false;
            try
            {
                var snapshot = PlaylistManager.Instance.SavedPlaylists
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToList());

                var invalidByPlaylist = await Task.Run(() => PlaylistManager.FindInvalidLibraryEntries(snapshot));
                if (invalidByPlaylist.Count == 0)
                {
                    System.Windows.MessageBox.Show(
                        I18nService.Instance["LibraryCleanInvalidNoneFound"],
                        I18nService.Instance["LibraryCleanInvalidConfirmTitle"],
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return;
                }

                int totalMissing = 0;
                int selectedMissing = 0;
                foreach (var kvp in invalidByPlaylist)
                {
                    int countInList = snapshot[kvp.Key].Count(entry => kvp.Value.Contains(entry ?? string.Empty));
                    totalMissing += countInList;
                    if (!string.IsNullOrEmpty(selectedPlaylist) && string.Equals(kvp.Key, selectedPlaylist, StringComparison.Ordinal))
                    {
                        selectedMissing = countInList;
                    }
                }

                string confirmMsg;
                if (!string.IsNullOrEmpty(selectedPlaylist) && invalidByPlaylist.Count == 1 && selectedMissing == totalMissing)
                {
                    confirmMsg = string.Format(
                        I18nService.Instance["LibraryCleanInvalidConfirmSingle"],
                        selectedPlaylist,
                        selectedMissing);
                }
                else if (!string.IsNullOrEmpty(selectedPlaylist) && selectedMissing > 0)
                {
                    confirmMsg = string.Format(
                        I18nService.Instance["LibraryCleanInvalidConfirmAllWithSelected"],
                        totalMissing,
                        invalidByPlaylist.Count,
                        selectedPlaylist,
                        selectedMissing);
                }
                else
                {
                    confirmMsg = string.Format(
                        I18nService.Instance["LibraryCleanInvalidConfirmAll"],
                        totalMissing,
                        invalidByPlaylist.Count);
                }

                var confirm = System.Windows.MessageBox.Show(
                    confirmMsg,
                    I18nService.Instance["LibraryCleanInvalidConfirmTitle"],
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (confirm != MessageBoxResult.Yes) return;

                var (removedCount, updatedPlaylists) = PlaylistManager.Instance.RemoveInvalidEntriesByMap(invalidByPlaylist);
                RefreshPlaylistsPreserveSelection(selectedPlaylist);
                RefreshSelectedPlaylistFiles();

                System.Windows.MessageBox.Show(
                    string.Format(I18nService.Instance["LibraryCleanInvalidSuccess"], removedCount, updatedPlaylists),
                    I18nService.Instance["LibraryCleanInvalidConfirmTitle"],
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            finally
            {
                btnCleanInvalid.IsEnabled = true;
            }
        }

        private async void BtnCleanInvalidEdit_Click(object sender, RoutedEventArgs e)
        {
            if (_editFiles.Count == 0)
            {
                System.Windows.MessageBox.Show(
                    I18nService.Instance["LibraryCleanInvalidNoneFound"],
                    I18nService.Instance["LibraryCleanInvalidConfirmTitle"],
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            btnCleanInvalidEdit.IsEnabled = false;
            try
            {
                var snapshot = _editFiles.ToList();
                var invalidSet = await Task.Run(() =>
                {
                    var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var entry in snapshot)
                    {
                        if (!PlaylistManager.IsMediaEntryValid(entry))
                        {
                            set.Add(entry ?? string.Empty);
                        }
                    }
                    return set;
                });

                if (invalidSet.Count == 0)
                {
                    System.Windows.MessageBox.Show(
                        I18nService.Instance["LibraryCleanInvalidNoneFound"],
                        I18nService.Instance["LibraryCleanInvalidConfirmTitle"],
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return;
                }

                int removed = 0;
                for (int i = _editFiles.Count - 1; i >= 0; i--)
                {
                    if (invalidSet.Contains(_editFiles[i] ?? string.Empty))
                    {
                        _editFiles.RemoveAt(i);
                        removed++;
                    }
                }

                System.Windows.MessageBox.Show(
                    string.Format(I18nService.Instance["LibraryCleanInvalidEditSuccess"], removed),
                    I18nService.Instance["LibraryCleanInvalidConfirmTitle"],
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            finally
            {
                btnCleanInvalidEdit.IsEnabled = true;
            }
        }
    }
}

