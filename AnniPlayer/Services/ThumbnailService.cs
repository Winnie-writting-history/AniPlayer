using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AnniPlayer.Services
{
    public sealed class ThumbnailService
    {
        private static readonly Lazy<ThumbnailService> _instance = new(() => new ThumbnailService());
        public static ThumbnailService Instance => _instance.Value;

        private const int RequestWidth = 128;
        private const int RequestHeight = 128;
        private const int LargeRequestWidth = 480;
        private const int LargeRequestHeight = 480;
        private const int MaxCacheEntries = 200;
        private const int MaxLargeCacheEntries = 20;
        private const int WorkerCount = 2;

        private sealed class CacheEntry
        {
            public required string Key { get; init; }
            public BitmapSource? Bitmap { get; init; }
        }

        private sealed class WorkItem
        {
            public required string Path { get; init; }
            public required string CacheKey { get; init; }
            public bool IsLarge { get; init; }
            public CancellationToken Token { get; init; }
            public required TaskCompletionSource<BitmapSource?> Tcs { get; init; }
        }

        private readonly object _cacheLock = new();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cacheMap = new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<CacheEntry> _lruList = new();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _largeCacheMap = new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<CacheEntry> _largeLruList = new();

        private readonly ConcurrentQueue<WorkItem> _queue = new();
        private readonly SemaphoreSlim _signal = new(0);

        private ThumbnailService()
        {
            for (int i = 0; i < WorkerCount; i++)
            {
                var thread = new Thread(WorkerLoop)
                {
                    Name = $"ThumbnailWorker-{i + 1}",
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
        }

        public bool TryGetCached(string path, out BitmapSource? bitmap)
        {
            return TryGetCachedCore(path, isLarge: false, out bitmap);
        }

        public bool TryGetLargeCached(string path, out BitmapSource? bitmap)
        {
            return TryGetCachedCore(path, isLarge: true, out bitmap);
        }

        private bool TryGetCachedCore(string path, bool isLarge, out BitmapSource? bitmap)
        {
            bitmap = null;
            if (string.IsNullOrWhiteSpace(path)) return false;

            string key = NormalizeKey(path);
            lock (_cacheLock)
            {
                var map = isLarge ? _largeCacheMap : _cacheMap;
                var list = isLarge ? _largeLruList : _lruList;
                if (map.TryGetValue(key, out var node))
                {
                    list.Remove(node);
                    list.AddFirst(node);
                    bitmap = node.Value.Bitmap;
                    return true;
                }
            }
            return false;
        }

        public Task<BitmapSource?> GetThumbnailAsync(string path, CancellationToken cancellationToken)
        {
            return GetThumbnailCoreAsync(path, isLarge: false, cancellationToken);
        }

        public Task<BitmapSource?> GetLargeThumbnailAsync(string path, CancellationToken cancellationToken)
        {
            return GetThumbnailCoreAsync(path, isLarge: true, cancellationToken);
        }

        private Task<BitmapSource?> GetThumbnailCoreAsync(string path, bool isLarge, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested ||
                string.IsNullOrWhiteSpace(path) ||
                PlaylistManager.IsNetworkUrl(path) ||
                !File.Exists(path))
            {
                return Task.FromResult<BitmapSource?>(null);
            }

            if (TryGetCachedCore(path, isLarge, out var cached))
            {
                return Task.FromResult(cached);
            }

            var tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var item = new WorkItem
            {
                Path = path,
                CacheKey = NormalizeKey(path),
                IsLarge = isLarge,
                Token = cancellationToken,
                Tcs = tcs
            };

            _queue.Enqueue(item);
            _signal.Release();
            return tcs.Task;
        }

        public void ClearCache()
        {
            lock (_cacheLock)
            {
                _cacheMap.Clear();
                _lruList.Clear();
                _largeCacheMap.Clear();
                _largeLruList.Clear();
            }
        }

        private void WorkerLoop()
        {
            while (true)
            {
                _signal.Wait();
                if (!_queue.TryDequeue(out var item)) continue;

                try
                {
                    if (item.Token.IsCancellationRequested)
                    {
                        item.Tcs.TrySetResult(null);
                        continue;
                    }

                    if (TryGetCachedCore(item.Path, item.IsLarge, out var cached))
                    {
                        item.Tcs.TrySetResult(cached);
                        continue;
                    }

                    if (!File.Exists(item.Path))
                    {
                        item.Tcs.TrySetResult(null);
                        continue;
                    }

                    int maxW = item.IsLarge ? LargeRequestWidth : RequestWidth;
                    int maxH = item.IsLarge ? LargeRequestHeight : RequestHeight;
                    BitmapSource? bmp = ExtractShellThumbnail(item.Path, maxW, maxH);
                    PutCacheCore(item.CacheKey, bmp, item.IsLarge);
                    item.Tcs.TrySetResult(item.Token.IsCancellationRequested ? null : bmp);
                }
                catch
                {
                    item.Tcs.TrySetResult(null);
                }
            }
        }

        private void PutCacheCore(string key, BitmapSource? bitmap, bool isLarge)
        {
            lock (_cacheLock)
            {
                var map = isLarge ? _largeCacheMap : _cacheMap;
                var list = isLarge ? _largeLruList : _lruList;
                int limit = isLarge ? MaxLargeCacheEntries : MaxCacheEntries;

                if (map.TryGetValue(key, out var existing))
                {
                    list.Remove(existing);
                    map.Remove(key);
                }

                var node = new LinkedListNode<CacheEntry>(new CacheEntry
                {
                    Key = key,
                    Bitmap = bitmap
                });
                list.AddFirst(node);
                map[key] = node;

                while (list.Count > limit && list.Last != null)
                {
                    var last = list.Last;
                    list.RemoveLast();
                    map.Remove(last.Value.Key);
                }
            }
        }

        private static string NormalizeKey(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return path.Trim();
            }
        }

        private static BitmapSource? ExtractShellThumbnail(string filePath, int maxWidth, int maxHeight)
        {
            IShellItemImageFactory? factory = null;
            IntPtr hBitmap = IntPtr.Zero;

            try
            {
                Guid iid = typeof(IShellItemImageFactory).GUID;
                int hr = SHCreateItemFromParsingName(filePath, IntPtr.Zero, iid, out factory);
                if (hr != 0 || factory == null)
                {
                    return null;
                }

                var size = new SIZE { cx = maxWidth, cy = maxHeight };
                hr = factory.GetImage(size, SIIGBF.SIIGBF_THUMBNAILONLY | SIIGBF.SIIGBF_BIGGERSIZEOK, out hBitmap);
                if (hr != 0 || hBitmap == IntPtr.Zero)
                {
                    return null;
                }

                BitmapSource source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());

                if (source.PixelWidth > maxWidth || source.PixelHeight > maxHeight)
                {
                    double scale = Math.Min((double)maxWidth / source.PixelWidth, (double)maxHeight / source.PixelHeight);
                    source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
                }

                source.Freeze();
                return source;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hBitmap != IntPtr.Zero)
                {
                    DeleteObject(hBitmap);
                }
                if (factory != null)
                {
                    Marshal.ReleaseComObject(factory);
                }
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE
        {
            public int cx;
            public int cy;
        }

        [Flags]
        private enum SIIGBF
        {
            SIIGBF_RESIZETOFIT = 0x00,
            SIIGBF_BIGGERSIZEOK = 0x01,
            SIIGBF_MEMORYONLY = 0x02,
            SIIGBF_ICONONLY = 0x04,
            SIIGBF_THUMBNAILONLY = 0x08,
            SIIGBF_INCACHEONLY = 0x10
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
        private interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage([In] SIZE size, [In] SIIGBF flags, out IntPtr phbm);
        }
    }
}
