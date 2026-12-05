using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AnniPlayer.Services;

namespace AnniPlayer.Models
{
    public class PlaylistItem : INotifyPropertyChanged
    {
        private string _filePath = "";
        private string _title = "";
        private bool _isPlaying = false;
        private DateTime _addedTime = DateTime.Now;
        private bool _isMissing = false;
        private BitmapSource? _thumbnail;
        private CancellationTokenSource? _thumbCts;
        private bool _thumbLoaded = false;

        public string FilePath
        {
            get => _filePath;
            set { _filePath = value; OnPropertyChanged(); OnPropertyChanged(nameof(TypeIcon)); }
        }

        public string Title
        {
            get => _title;
            set { _title = value; OnPropertyChanged(); }
        }

        public DateTime AddedTime
        {
            get => _addedTime;
            set { _addedTime = value; OnPropertyChanged(); }
        }

        [JsonIgnore]
        public bool IsPlaying
        {
            get => _isPlaying;
            set { _isPlaying = value; OnPropertyChanged(); }
        }

        [JsonIgnore]
        public string TypeIcon
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_filePath)) return "\uE8B2";
                if (PlaylistManager.IsNetworkUrl(_filePath)) return "\uE774";
                if (PlaylistManager.IsAudioFile(_filePath)) return "\uEC4F";
                if (PlaylistManager.IsImageFile(_filePath)) return "\uEB9F";
                return "\uE8B2";
            }
        }

        [JsonIgnore]
        public bool IsMissing
        {
            get => _isMissing;
            set
            {
                if (_isMissing != value)
                {
                    _isMissing = value;
                    OnPropertyChanged();
                }
            }
        }

        [JsonIgnore]
        public BitmapSource? Thumbnail
        {
            get => _thumbnail;
            private set
            {
                if (!ReferenceEquals(_thumbnail, value))
                {
                    _thumbnail = value;
                    OnPropertyChanged();
                }
            }
        }

        public PlaylistItem() { }

        public PlaylistItem(string path)
        {
            FilePath = path;
            Title = Path.GetFileName(path);
            AddedTime = DateTime.Now;
        }

        public void BeginThumbnailLoad(CancellationToken drawerToken, Dispatcher dispatcher)
        {
            if (_thumbLoaded || string.IsNullOrWhiteSpace(FilePath) || PlaylistManager.IsNetworkUrl(FilePath))
            {
                return;
            }

            if (ThumbnailService.Instance.TryGetCached(FilePath, out var cached))
            {
                IsMissing = false;
                Thumbnail = cached;
                _thumbLoaded = true;
                return;
            }

            CancelThumbnailLoad();

            var cts = CancellationTokenSource.CreateLinkedTokenSource(drawerToken);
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

                bool exists = File.Exists(FilePath);
                if (!exists)
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        IsMissing = true;
                        Thumbnail = null;
                        _thumbLoaded = true;
                    }, DispatcherPriority.Background);
                    return;
                }

                var bmp = await ThumbnailService.Instance.GetThumbnailAsync(FilePath, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                await dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    IsMissing = false;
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

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
