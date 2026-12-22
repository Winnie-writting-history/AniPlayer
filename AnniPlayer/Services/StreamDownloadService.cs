using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AnniPlayer.Services
{
    public class StreamDownloadProgress
    {
        public string Url { get; set; } = "";
        public string TargetFilePath { get; set; } = "";
        public long ReceivedBytes { get; set; }
        public long TotalBytes { get; set; }
        public double Percent { get; set; }
        public double SpeedBytesPerSec { get; set; }
        public bool IsHls { get; set; }
        public int CompletedSegments { get; set; }
        public int TotalSegments { get; set; }
    }

    public class StreamDownloadMeta
    {
        public int Version { get; set; } = 1;
        public string Url { get; set; } = "";
        public string Mode { get; set; } = "direct";
        public string TargetFileName { get; set; } = "";
        public long TotalBytes { get; set; } = -1;
        public long DownloadedBytes { get; set; } = 0;
        public string ETag { get; set; } = "";
        public string LastModified { get; set; } = "";
        public long TailHashOffset { get; set; } = -1;
        public int TailHashLength { get; set; } = 0;
        public string TailSha256 { get; set; } = "";
        public int CompletedSegments { get; set; } = 0;
        public bool InitSegmentCompleted { get; set; } = false;
        public int TotalSegments { get; set; } = 0;
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    }

    public class StreamDownloadService
    {
        private const long DirectResumeOverlapBytes = 2 * 1024 * 1024;
        private const int TailHashSampleBytes = 64 * 1024;
        private const long CheckpointIntervalBytes = 32 * 1024 * 1024;
        private const double CheckpointIntervalSeconds = 10.0;
        private const double MinCheckpointGapSeconds = 3.0;
        private const int FileWriteBufferBytes = 256 * 1024;

        private sealed class HlsKeyInfo
        {
            public string Method { get; set; } = "NONE";
            public string KeyUri { get; set; } = "";
            public byte[]? ExplicitIv { get; set; }
        }

        private sealed class HlsSegmentInfo
        {
            public string Url { get; set; } = "";
            public long SequenceNumber { get; set; }
            public HlsKeyInfo? Key { get; set; }
        }

        static StreamDownloadService()
        {
            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            }
            catch { }
        }

        private static string UnescapeUrlTextSmart(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return raw;
            var bytes = new List<byte>(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '%' && i + 2 < raw.Length)
                {
                    int hi = HexVal(raw[i + 1]);
                    int lo = HexVal(raw[i + 2]);
                    if (hi >= 0 && lo >= 0)
                    {
                        bytes.Add((byte)((hi << 4) | lo));
                        i += 2;
                        continue;
                    }
                }

                if (c <= 0x7F)
                {
                    bytes.Add((byte)c);
                }
                else
                {
                    bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(c.ToString()));
                }
            }

            byte[] rawBytes = bytes.ToArray();
            try
            {
                return new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(rawBytes);
            }
            catch (System.Text.DecoderFallbackException)
            {
                try
                {
                    return System.Text.Encoding.GetEncoding(54936).GetString(rawBytes); // GB18030 (superset of GBK)
                }
                catch
                {
                    try
                    {
                        return System.Text.Encoding.GetEncoding(936).GetString(rawBytes); // GBK
                    }
                    catch
                    {
                        return Uri.UnescapeDataString(raw);
                    }
                }
            }
        }

        private static int HexVal(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private static HlsKeyInfo? ParseExtXKey(string line, Uri uriBase)
        {
            var methodMatch = Regex.Match(line, @"METHOD=([^,\s]+)", RegexOptions.IgnoreCase);
            string method = methodMatch.Success ? methodMatch.Groups[1].Value.Trim().ToUpperInvariant() : "NONE";
            if (method == "NONE")
            {
                return null;
            }
            if (method != "AES-128")
            {
                throw new NotSupportedException($"Unsupported HLS encryption method: {method}");
            }

            var uriMatch = Regex.Match(line, @"URI=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            if (!uriMatch.Success)
            {
                throw new InvalidDataException("HLS #EXT-X-KEY AES-128 tag is missing URI.");
            }

            string resolvedKeyUri = new Uri(uriBase, uriMatch.Groups[1].Value.Trim()).ToString();
            byte[]? explicitIv = null;

            var ivMatch = Regex.Match(line, @"IV=0[xX]([0-9a-fA-F]+)", RegexOptions.IgnoreCase);
            if (ivMatch.Success)
            {
                string hex = ivMatch.Groups[1].Value;
                if (hex.Length < 32)
                {
                    hex = hex.PadLeft(32, '0');
                }
                else if (hex.Length > 32)
                {
                    hex = hex.Substring(hex.Length - 32);
                }
                explicitIv = Convert.FromHexString(hex);
            }

            return new HlsKeyInfo
            {
                Method = method,
                KeyUri = resolvedKeyUri,
                ExplicitIv = explicitIv
            };
        }

        private static byte[] BuildSequenceIv(long sequenceNumber)
        {
            byte[] iv = new byte[16];
            ulong seq = unchecked((ulong)sequenceNumber);
            for (int i = 15; i >= 8; i--)
            {
                iv[i] = (byte)(seq & 0xFF);
                seq >>= 8;
            }
            return iv;
        }

        private static byte[] DecryptAes128Cbc(byte[] cipherData, byte[] key, byte[] iv)
        {
            if (cipherData.Length == 0) return cipherData;
            using var aes = Aes.Create();
            aes.Key = key;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            try
            {
                using var decryptor = aes.CreateDecryptor();
                return decryptor.TransformFinalBlock(cipherData, 0, cipherData.Length);
            }
            catch (CryptographicException) when (cipherData.Length % 16 == 0)
            {
                aes.Padding = PaddingMode.None;
                using var decryptor = aes.CreateDecryptor();
                return decryptor.TransformFinalBlock(cipherData, 0, cipherData.Length);
            }
        }

        private sealed class DownloadSession
        {
            public required CancellationTokenSource Cts;
            public Task? Task;
            public volatile bool DeletePartialOnCancel;
        }

        private static readonly Lazy<StreamDownloadService> _instance = new(() => new StreamDownloadService());
        public static StreamDownloadService Instance => _instance.Value;

        private static readonly JsonSerializerOptions _metaJsonOptions = new()
        {
            WriteIndented = true
        };

        private readonly HttpClient _httpClient;
        private DownloadSession? _activeSession;
        private readonly object _lock = new();

        public bool IsDownloading { get; private set; } = false;
        public string CurrentUrl { get; private set; } = "";
        public string CurrentSavePath { get; private set; } = "";

        public event Action<StreamDownloadProgress>? ProgressChanged;
        public event Action<string>? Started;
        public event Action<string, double>? Resumed;
        public event Action<string>? Completed;
        public event Action<string>? Failed;

        private StreamDownloadService()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10,
                AutomaticDecompression = System.Net.DecompressionMethods.None
            };

            _httpClient = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 AniPlayer/1.0");
        }

        public string GetDefaultSaveDirectory()
        {
            string cfgDir = SettingsService.Instance.Config.NetworkStreamSaveDir;
            if (!string.IsNullOrWhiteSpace(cfgDir) && Directory.Exists(cfgDir))
            {
                return cfgDir;
            }

            string defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "AniPlayer", "Streams");
            try
            {
                Directory.CreateDirectory(defaultDir);
            }
            catch { }
            return defaultDir;
        }

        public static string GenerateSafeFileName(string url, string? title = null)
        {
            string name = "";
            // 1. Check title if provided and not a URL
            if (!string.IsNullOrWhiteSpace(title) && !title.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !title.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                name = title.Trim();
            }

            // 2. Parse from URL query or path
            if (string.IsNullOrWhiteSpace(name))
            {
                try
                {
                    var uri = new Uri(url);
                    // Check URL query parameters: title, name, filename, video_title
                    string query = uri.Query;
                    if (!string.IsNullOrWhiteSpace(query))
                    {
                        var match = Regex.Match(query, @"(?:[?&])(?:title|name|filename|video_title)=([^&]+)", RegexOptions.IgnoreCase);
                        if (match.Success)
                        {
                            name = UnescapeUrlTextSmart(match.Groups[1].Value);
                        }
                    }

                    // Extract from URL absolute path
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        string lastSeg = UnescapeUrlTextSmart(Path.GetFileName(uri.AbsolutePath));
                        if (!string.IsNullOrWhiteSpace(lastSeg))
                        {
                            // If it's a generic m3u8 playlist name, check the preceding directory segment
                            if (lastSeg.Equals("master.m3u8", StringComparison.OrdinalIgnoreCase) ||
                                lastSeg.Equals("index.m3u8", StringComparison.OrdinalIgnoreCase) ||
                                lastSeg.Equals("playlist.m3u8", StringComparison.OrdinalIgnoreCase) ||
                                lastSeg.Equals("live.m3u8", StringComparison.OrdinalIgnoreCase))
                            {
                                var segments = uri.Segments.Select(s => UnescapeUrlTextSmart(s.Trim('/', '\\'))).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
                                if (segments.Length >= 2)
                                {
                                    string prev = segments[segments.Length - 2];
                                    if (!prev.Equals("hls", StringComparison.OrdinalIgnoreCase) && !prev.Equals("live", StringComparison.OrdinalIgnoreCase))
                                    {
                                        name = prev;
                                    }
                                }
                            }
                            else
                            {
                                name = Path.GetFileNameWithoutExtension(lastSeg);
                            }
                        }
                    }
                }
                catch { }
            }

            // 3. Clean invalid Windows filename characters
            if (!string.IsNullOrWhiteSpace(name))
            {
                foreach (char c in Path.GetInvalidFileNameChars())
                {
                    name = name.Replace(c, '_');
                }
                name = name.Trim(' ', '.', '_');
            }

            // 4. Strip any existing media extension to avoid double extensions (e.g. .mp4.mp4)
            if (!string.IsNullOrWhiteSpace(name))
            {
                string existingExt = Path.GetExtension(name);
                if (!string.IsNullOrEmpty(existingExt) && existingExt.Length <= 6)
                {
                    name = Path.GetFileNameWithoutExtension(name).Trim(' ', '.', '_');
                }
            }

            // 5. Fallback if empty or invalid
            if (string.IsNullOrWhiteSpace(name))
            {
                name = $"Stream_{DateTime.Now:yyyyMMdd_HHmmss}";
            }

            if (name.Length > 80) name = name.Substring(0, 80);
            return name;
        }

        public void StartDownload(string url, string? saveDirectory = null, string? customTitle = null)
        {
            if (string.IsNullOrWhiteSpace(url)) return;

            // Stop any active download cleanly and flush its partial checkpoint before starting the next one
            StopDownload(deletePartialFiles: false, waitTimeoutMs: 1500);

            string targetFile;
            bool isHls;
            bool isMpd;
            bool isResumeCandidate;
            DownloadSession session;
            CancellationToken token;

            lock (_lock)
            {
                string saveDir = !string.IsNullOrWhiteSpace(saveDirectory) && Directory.Exists(saveDirectory)
                    ? saveDirectory
                    : GetDefaultSaveDirectory();

                try
                {
                    Directory.CreateDirectory(saveDir);
                }
                catch { }

                string baseName = GenerateSafeFileName(url, customTitle);
                isHls = url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
                isMpd = url.Contains(".mpd", StringComparison.OrdinalIgnoreCase);
                string mode = isHls ? "hls" : (isMpd ? "mpd" : "direct");
                string ext = (isHls || isMpd) ? ".mp4" : GetExtensionFromUrl(url);

                string? resumableTarget = FindResumableTargetFile(saveDir, url, mode, $"{baseName}{ext}");
                if (!string.IsNullOrEmpty(resumableTarget))
                {
                    targetFile = resumableTarget;
                    isResumeCandidate = true;
                }
                else
                {
                    targetFile = Path.Combine(saveDir, $"{baseName}{ext}");
                    int counter = 1;
                    while (File.Exists(targetFile) || File.Exists(GetPartFilePath(targetFile)))
                    {
                        targetFile = Path.Combine(saveDir, $"{baseName} ({counter++}){ext}");
                    }
                    isResumeCandidate = false;
                }

                CurrentUrl = url;
                CurrentSavePath = targetFile;
                IsDownloading = true;

                session = new DownloadSession
                {
                    Cts = new CancellationTokenSource(),
                    DeletePartialOnCancel = false
                };
                _activeSession = session;
                token = session.Cts.Token;

                session.Task = Task.Run(async () =>
                {
                    try
                    {
                        if (isHls)
                        {
                            await DownloadHlsAsync(url, targetFile, announceStartOrResume: isResumeCandidate, token);
                        }
                        else if (isMpd)
                        {
                            await DownloadMpdAsync(url, targetFile, announceStartOrResume: isResumeCandidate, token);
                        }
                        else
                        {
                            await DownloadDirectStreamAsync(url, targetFile, announceStartOrResume: isResumeCandidate, token);
                        }

                        bool isCurrentDownload = CompleteDownload(session);
                        if (isCurrentDownload && !token.IsCancellationRequested && File.Exists(targetFile))
                        {
                            Completed?.Invoke(targetFile);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Preserve .anni_part and .meta.json on exit/stop; only delete if explicitly requested.
                        if (session.DeletePartialOnCancel)
                        {
                            CleanupPartFile(targetFile);
                        }
                        CompleteDownload(session);
                    }
                    catch (Exception ex)
                    {
                        // Preserve .anni_part and .meta.json on transient errors so the next run can resume.
                        if (CompleteDownload(session))
                        {
                            Failed?.Invoke(ex.Message);
                        }
                    }
                    finally
                    {
                        session.Cts.Dispose();
                    }
                });
            }

            // Invoke Started outside _lock to prevent lock-inversion deadlocks with UI subscribers
            if (!isResumeCandidate)
            {
                Started?.Invoke(targetFile);
            }
        }

        public void StopDownload(bool deletePartialFiles = false, int waitTimeoutMs = 1500)
        {
            Task? taskToWait = null;
            lock (_lock)
            {
                if (_activeSession != null)
                {
                    _activeSession.DeletePartialOnCancel = deletePartialFiles;
                    taskToWait = _activeSession.Task;
                    try
                    {
                        _activeSession.Cts.Cancel();
                    }
                    catch { }
                    _activeSession = null;
                }
                IsDownloading = false;
            }

            if (taskToWait != null && waitTimeoutMs > 0)
            {
                try
                {
                    taskToWait.Wait(waitTimeoutMs);
                }
                catch { }
            }
        }

        private bool CompleteDownload(DownloadSession session)
        {
            lock (_lock)
            {
                // A cancelled older worker must not clear the state of a newer download.
                if (!ReferenceEquals(_activeSession, session)) return false;
                _activeSession = null;
                IsDownloading = false;
                return true;
            }
        }

        private static CancellationTokenSource CreateRequestTimeoutCts(CancellationToken outerCt, int timeoutSeconds = 30)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            return cts;
        }

        private static string GetExtensionFromUrl(string url)
        {
            try
            {
                var uri = new Uri(url);
                string ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(ext) && ext.Length <= 5)
                {
                    return ext;
                }
            }
            catch { }
            return ".mp4";
        }

        private static string GetPartFilePath(string targetFile) => $"{targetFile}.anni_part";

        private static string GetMetaFilePath(string targetFile) => $"{targetFile}.anni_part.meta.json";

        private static string NormalizeUrlWithoutQuery(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            try
            {
                var uri = new Uri(url);
                return $"{uri.Scheme.ToLowerInvariant()}://{uri.Authority.ToLowerInvariant()}{uri.AbsolutePath}";
            }
            catch
            {
                int qIdx = url.IndexOf('?');
                return qIdx >= 0 ? url.Substring(0, qIdx) : url;
            }
        }

        private static string? FindResumableTargetFile(string saveDir, string url, string mode, string candidateFileName)
        {
            const string metaSuffix = ".anni_part.meta.json";
            try
            {
                if (!Directory.Exists(saveDir)) return null;

                // Priority 1: exact URL match among all sidecar metadata files in saveDir
                foreach (string metaPath in Directory.EnumerateFiles(saveDir, $"*{metaSuffix}"))
                {
                    string fileName = Path.GetFileName(metaPath);
                    if (!fileName.EndsWith(metaSuffix, StringComparison.OrdinalIgnoreCase)) continue;

                    string targetFile = Path.Combine(saveDir, fileName.Substring(0, fileName.Length - metaSuffix.Length));
                    string partFile = GetPartFilePath(targetFile);
                    if (File.Exists(targetFile) || !File.Exists(partFile)) continue;

                    var meta = TryLoadMeta(metaPath);
                    if (meta == null || !string.Equals(meta.Mode, mode, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(meta.Url, url, StringComparison.OrdinalIgnoreCase))
                    {
                        return targetFile;
                    }
                }

                // Priority 2: same target filename + same URL path (handles refreshed query tokens on signed URLs)
                string candidateTarget = Path.Combine(saveDir, candidateFileName);
                string candidatePart = GetPartFilePath(candidateTarget);
                string candidateMeta = GetMetaFilePath(candidateTarget);
                if (!File.Exists(candidateTarget) && File.Exists(candidatePart) && File.Exists(candidateMeta))
                {
                    var meta = TryLoadMeta(candidateMeta);
                    if (meta != null &&
                        string.Equals(meta.Mode, mode, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(meta.Url) &&
                        string.Equals(NormalizeUrlWithoutQuery(meta.Url), NormalizeUrlWithoutQuery(url), StringComparison.OrdinalIgnoreCase))
                    {
                        return candidateTarget;
                    }
                }
            }
            catch { }

            return null;
        }

        private static StreamDownloadMeta? TryLoadMeta(string metaPath)
        {
            try
            {
                if (!File.Exists(metaPath)) return null;
                string json = File.ReadAllText(metaPath, System.Text.Encoding.UTF8);
                return JsonSerializer.Deserialize<StreamDownloadMeta>(json);
            }
            catch
            {
                return null;
            }
        }

        private static void SaveMetaAtomic(string metaPath, StreamDownloadMeta meta)
        {
            string tmpPath = $"{metaPath}.tmp";
            try
            {
                meta.UpdatedUtc = DateTime.UtcNow;
                string json = JsonSerializer.Serialize(meta, _metaJsonOptions);
                File.WriteAllText(tmpPath, json, System.Text.Encoding.UTF8);
                File.Move(tmpPath, metaPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath)) File.Delete(tmpPath);
                }
                catch { }
            }
        }

        private static string ComputeRangeSha256(FileStream fs, long offset, int length)
        {
            long savedPos = fs.Position;
            try
            {
                fs.Seek(offset, SeekOrigin.Begin);
                byte[] buf = new byte[length];
                int totalRead = 0;
                while (totalRead < length)
                {
                    int n = fs.Read(buf, totalRead, length - totalRead);
                    if (n <= 0) break;
                    totalRead += n;
                }
                byte[] hash = SHA256.HashData(buf.AsSpan(0, totalRead));
                return Convert.ToHexString(hash).ToLowerInvariant();
            }
            finally
            {
                fs.Seek(savedPos, SeekOrigin.Begin);
            }
        }

        private static void UpdateMetaTailHash(FileStream fs, long validLength, StreamDownloadMeta meta)
        {
            meta.DownloadedBytes = Math.Max(0, validLength);
            if (validLength > 0)
            {
                int sampleLen = (int)Math.Min(TailHashSampleBytes, validLength);
                long sampleOffset = validLength - sampleLen;
                meta.TailHashOffset = sampleOffset;
                meta.TailHashLength = sampleLen;
                meta.TailSha256 = ComputeRangeSha256(fs, sampleOffset, sampleLen);
            }
            else
            {
                meta.TailHashOffset = -1;
                meta.TailHashLength = 0;
                meta.TailSha256 = "";
            }
            meta.UpdatedUtc = DateTime.UtcNow;
        }

        private static bool VerifyLocalTailHash(string partFile, long validLength, StreamDownloadMeta meta)
        {
            if (string.IsNullOrEmpty(meta.TailSha256) || meta.TailHashOffset < 0 || meta.TailHashLength <= 0)
            {
                return true;
            }
            if (meta.TailHashOffset + meta.TailHashLength > validLength)
            {
                return false;
            }
            try
            {
                using var fs = new FileStream(partFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (meta.TailHashOffset + meta.TailHashLength > fs.Length) return false;
                string actual = ComputeRangeSha256(fs, meta.TailHashOffset, meta.TailHashLength);
                return string.Equals(actual, meta.TailSha256, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void FinalizePartFile(string targetFile)
        {
            string partFile = GetPartFilePath(targetFile);
            string metaPath = GetMetaFilePath(targetFile);
            string tmpMetaPath = $"{metaPath}.tmp";
            if (File.Exists(partFile))
            {
                File.Move(partFile, targetFile, overwrite: true);
            }
            try
            {
                if (File.Exists(metaPath)) File.Delete(metaPath);
                if (File.Exists(tmpMetaPath)) File.Delete(tmpMetaPath);
            }
            catch { }
        }

        private static void CleanupPartFile(string targetFile)
        {
            string partFile = GetPartFilePath(targetFile);
            string metaPath = GetMetaFilePath(targetFile);
            string tmpMetaPath = $"{metaPath}.tmp";
            try
            {
                if (File.Exists(partFile)) File.Delete(partFile);
                if (File.Exists(metaPath)) File.Delete(metaPath);
                if (File.Exists(tmpMetaPath)) File.Delete(tmpMetaPath);
            }
            catch { }
        }

        private static bool ByteArraysEqual(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        {
            return a.SequenceEqual(b);
        }

        private async Task<byte[]> GetByteArrayWithTimeoutAsync(string url, CancellationToken ct, int timeoutSeconds = 30)
        {
            using var reqCts = CreateRequestTimeoutCts(ct, timeoutSeconds);
            using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseContentRead, reqCts.Token);
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync(reqCts.Token);
        }

        private async Task<string> GetStringWithTimeoutAsync(string url, CancellationToken ct, int timeoutSeconds = 30)
        {
            using var reqCts = CreateRequestTimeoutCts(ct, timeoutSeconds);
            using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseContentRead, reqCts.Token);
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync(reqCts.Token);
        }

        private async Task DownloadDirectStreamAsync(string url, string targetFile, bool announceStartOrResume, CancellationToken ct)
        {
            string partFile = GetPartFilePath(targetFile);
            string metaPath = GetMetaFilePath(targetFile);

            StreamDownloadMeta? existingMeta = File.Exists(partFile) ? TryLoadMeta(metaPath) : null;
            long safeLocalBytes = 0;
            if (existingMeta != null &&
                string.Equals(existingMeta.Mode, "direct", StringComparison.OrdinalIgnoreCase) &&
                existingMeta.DownloadedBytes > 0)
            {
                long diskLen = new FileInfo(partFile).Length;
                safeLocalBytes = Math.Min(existingMeta.DownloadedBytes, diskLen);
                if (!VerifyLocalTailHash(partFile, safeLocalBytes, existingMeta))
                {
                    safeLocalBytes = 0;
                }
            }

            HttpResponseMessage? activeResponse = null;
            long startWriteOffset = 0;
            long totalBytes = -1;
            bool isResuming = false;
            byte[]? preReadPrefix = null;
            int preReadPrefixLen = 0;
            StreamDownloadMeta meta;

            try
            {
                if (safeLocalBytes > 0 && existingMeta != null)
                {
                    long overlapBytes = Math.Min(DirectResumeOverlapBytes, safeLocalBytes);
                    long resumeOffset = safeLocalBytes - overlapBytes;

                    using var rangeReq = new HttpRequestMessage(HttpMethod.Get, url);
                    rangeReq.Headers.Range = new RangeHeaderValue(resumeOffset, null);

                    HttpResponseMessage rangeResp;
                    using (var headerCts = CreateRequestTimeoutCts(ct, 30))
                    {
                        rangeResp = await _httpClient.SendAsync(rangeReq, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
                    }

                    if (rangeResp.StatusCode == HttpStatusCode.PartialContent)
                    {
                        long remoteTotal = rangeResp.Content.Headers.ContentRange?.Length ?? -1;
                        long contentLen = rangeResp.Content.Headers.ContentLength ?? -1;
                        if (remoteTotal <= 0 && contentLen > 0)
                        {
                            remoteTotal = resumeOffset + contentLen;
                        }
                        string respEtag = rangeResp.Headers.ETag?.Tag ?? "";
                        string respLastMod = rangeResp.Content.Headers.LastModified?.ToString("R") ?? "";

                        bool totalMatches = existingMeta.TotalBytes <= 0 || remoteTotal <= 0 || existingMeta.TotalBytes == remoteTotal;
                        bool etagMatches = string.IsNullOrEmpty(existingMeta.ETag) || string.IsNullOrEmpty(respEtag) ||
                                           string.Equals(existingMeta.ETag, respEtag, StringComparison.Ordinal);

                        if (totalMatches && etagMatches)
                        {
                            // Compare the leading slice of the overlap window against local disk before committing to resume
                            int verifyLen = (int)Math.Min(TailHashSampleBytes, overlapBytes);
                            byte[] expectedPrefix = new byte[verifyLen];
                            int localRead = 0;
                            using (var localCheckFs = new FileStream(partFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            {
                                localCheckFs.Seek(resumeOffset, SeekOrigin.Begin);
                                while (localRead < verifyLen)
                                {
                                    int n = localCheckFs.Read(expectedPrefix, localRead, verifyLen - localRead);
                                    if (n <= 0) break;
                                    localRead += n;
                                }
                            }

                            var respStream = await rangeResp.Content.ReadAsStreamAsync(ct);
                            byte[] actualPrefix = new byte[localRead];
                            int remoteRead = 0;
                            while (remoteRead < localRead)
                            {
                                int n = await respStream.ReadAsync(actualPrefix.AsMemory(remoteRead, localRead - remoteRead), ct);
                                if (n <= 0) break;
                                remoteRead += n;
                            }

                            if (remoteRead == localRead && ByteArraysEqual(expectedPrefix.AsSpan(0, localRead), actualPrefix.AsSpan(0, remoteRead)))
                            {
                                activeResponse = rangeResp;
                                startWriteOffset = resumeOffset;
                                totalBytes = remoteTotal > 0 ? remoteTotal : existingMeta.TotalBytes;
                                isResuming = true;
                                preReadPrefix = actualPrefix;
                                preReadPrefixLen = remoteRead;
                                meta = existingMeta;
                                meta.Url = url;
                                meta.TotalBytes = totalBytes;
                                if (!string.IsNullOrEmpty(respEtag)) meta.ETag = respEtag;
                                if (!string.IsNullOrEmpty(respLastMod)) meta.LastModified = respLastMod;
                            }
                            else
                            {
                                rangeResp.Dispose();
                                meta = new StreamDownloadMeta();
                            }
                        }
                        else
                        {
                            rangeResp.Dispose();
                            meta = new StreamDownloadMeta();
                        }
                    }
                    else if (rangeResp.StatusCode == HttpStatusCode.OK)
                    {
                        // Server does not support Range; stream fresh from byte 0 using this response
                        activeResponse = rangeResp;
                        startWriteOffset = 0;
                        totalBytes = rangeResp.Content.Headers.ContentLength ?? -1;
                        isResuming = false;
                        meta = new StreamDownloadMeta
                        {
                            Url = url,
                            Mode = "direct",
                            TargetFileName = Path.GetFileName(targetFile),
                            TotalBytes = totalBytes,
                            ETag = rangeResp.Headers.ETag?.Tag ?? "",
                            LastModified = rangeResp.Content.Headers.LastModified?.ToString("R") ?? ""
                        };
                    }
                    else if (rangeResp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        rangeResp.Dispose();
                        if (existingMeta.TotalBytes > 0 && safeLocalBytes >= existingMeta.TotalBytes &&
                            VerifyLocalTailHash(partFile, existingMeta.TotalBytes, existingMeta))
                        {
                            using (var truncateFs = new FileStream(partFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                            {
                                truncateFs.SetLength(existingMeta.TotalBytes);
                                truncateFs.Flush(flushToDisk: true);
                            }
                            FinalizePartFile(targetFile);
                            return;
                        }
                        meta = new StreamDownloadMeta();
                    }
                    else
                    {
                        rangeResp.Dispose();
                        meta = new StreamDownloadMeta();
                    }
                }
                else
                {
                    meta = new StreamDownloadMeta();
                }

                if (activeResponse == null)
                {
                    using (var headerCts = CreateRequestTimeoutCts(ct, 30))
                    {
                        activeResponse = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
                    }
                    activeResponse.EnsureSuccessStatusCode();

                    startWriteOffset = 0;
                    totalBytes = activeResponse.Content.Headers.ContentLength ?? -1;
                    isResuming = false;
                    meta = new StreamDownloadMeta
                    {
                        Url = url,
                        Mode = "direct",
                        TargetFileName = Path.GetFileName(targetFile),
                        TotalBytes = totalBytes,
                        ETag = activeResponse.Headers.ETag?.Tag ?? "",
                        LastModified = activeResponse.Content.Headers.LastModified?.ToString("R") ?? ""
                    };
                }

                if (isResuming)
                {
                    double resumePct = totalBytes > 0 ? (double)safeLocalBytes / totalBytes * 100.0 : 0.0;
                    Resumed?.Invoke(targetFile, resumePct);
                }
                else if (announceStartOrResume)
                {
                    Started?.Invoke(targetFile);
                }

                long currentOffset = startWriteOffset;
                bool completed = false;
                var fileMode = isResuming ? FileMode.Open : FileMode.Create;

                using (var destination = new FileStream(partFile, fileMode, FileAccess.ReadWrite, FileShare.ReadWrite, FileWriteBufferBytes, useAsync: true))
                {
                    try
                    {
                        if (isResuming)
                        {
                            destination.Seek(startWriteOffset, SeekOrigin.Begin);
                            if (preReadPrefix != null && preReadPrefixLen > 0)
                            {
                                await destination.WriteAsync(preReadPrefix.AsMemory(0, preReadPrefixLen), ct);
                                currentOffset += preReadPrefixLen;
                            }
                        }

                        using var stream = await activeResponse.Content.ReadAsStreamAsync(ct);
                        byte[] buffer = new byte[64 * 1024];
                        int bytesRead;

                        var speedWatch = System.Diagnostics.Stopwatch.StartNew();
                        long lastSpeedBytes = currentOffset;
                        long lastCheckpointBytes = currentOffset;
                        double currentSpeed = 0;
                        var lastProgressTime = DateTime.UtcNow;
                        var lastCheckpointTime = DateTime.UtcNow;

                        while ((bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                        {
                            await destination.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                            currentOffset += bytesRead;

                            var now = DateTime.UtcNow;
                            if ((now - lastProgressTime).TotalMilliseconds >= 300)
                            {
                                double elapsedSec = speedWatch.Elapsed.TotalSeconds;
                                if (elapsedSec > 0.1)
                                {
                                    currentSpeed = (currentOffset - lastSpeedBytes) / elapsedSec;
                                    lastSpeedBytes = currentOffset;
                                    speedWatch.Restart();
                                }

                                lastProgressTime = now;
                                double percent = totalBytes > 0 ? (double)currentOffset / totalBytes * 100.0 : 0.0;

                                ProgressChanged?.Invoke(new StreamDownloadProgress
                                {
                                    Url = url,
                                    TargetFilePath = targetFile,
                                    ReceivedBytes = currentOffset,
                                    TotalBytes = totalBytes,
                                    Percent = percent,
                                    SpeedBytesPerSec = currentSpeed,
                                    IsHls = false
                                });
                            }

                            if ((now - lastCheckpointTime).TotalSeconds >= CheckpointIntervalSeconds ||
                                (currentOffset - lastCheckpointBytes >= CheckpointIntervalBytes &&
                                 (now - lastCheckpointTime).TotalSeconds >= MinCheckpointGapSeconds))
                            {
                                await destination.FlushAsync(ct);
                                UpdateMetaTailHash(destination, currentOffset, meta);
                                SaveMetaAtomic(metaPath, meta);
                                lastCheckpointBytes = currentOffset;
                                lastCheckpointTime = now;
                            }
                        }

                        await destination.FlushAsync(ct);
                        if (totalBytes > 0 && currentOffset < totalBytes)
                        {
                            throw new IOException($"Incomplete direct stream: received {currentOffset} of {totalBytes} bytes.");
                        }

                        completed = true;
                    }
                    finally
                    {
                        if (!completed && currentOffset > 0)
                        {
                            try
                            {
                                destination.Flush(flushToDisk: true);
                                destination.SetLength(currentOffset);
                                UpdateMetaTailHash(destination, currentOffset, meta);
                                SaveMetaAtomic(metaPath, meta);
                            }
                            catch { }
                        }
                    }
                }

                FinalizePartFile(targetFile);
            }
            finally
            {
                activeResponse?.Dispose();
            }
        }

        private async Task DownloadHlsAsync(string m3u8Url, string targetFile, bool announceStartOrResume, CancellationToken ct)
        {
            string partFile = GetPartFilePath(targetFile);
            string metaPath = GetMetaFilePath(targetFile);

            // 1. Fetch main m3u8
            string m3u8Content = await GetStringWithTimeoutAsync(m3u8Url, ct, 30);
            var uriBase = new Uri(m3u8Url);

            // Handle Master Playlist: parse all variants and select the BEST (highest resolution & bandwidth)
            if (m3u8Content.Contains("#EXT-X-STREAM-INF"))
            {
                string[] lines = m3u8Content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                string bestSubUrl = "";
                long maxBandwidth = -1;
                long maxPixels = -1;

                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase) && i + 1 < lines.Length)
                    {
                        string subPath = lines[i + 1].Trim();
                        if (string.IsNullOrEmpty(subPath) || subPath.StartsWith("#")) continue;

                        long bw = 0;
                        var bwMatch = Regex.Match(line, @"(?:AVERAGE-BANDWIDTH|BANDWIDTH)=(\d+)", RegexOptions.IgnoreCase);
                        if (bwMatch.Success && long.TryParse(bwMatch.Groups[1].Value, out long parsedBw))
                        {
                            bw = parsedBw;
                        }

                        long pixels = 0;
                        var resMatch = Regex.Match(line, @"RESOLUTION=(\d+)x(\d+)", RegexOptions.IgnoreCase);
                        if (resMatch.Success &&
                            long.TryParse(resMatch.Groups[1].Value, out long w) &&
                            long.TryParse(resMatch.Groups[2].Value, out long h))
                        {
                            pixels = w * h;
                        }

                        // Determine if audio-only stream
                        bool isAudioOnly = line.IndexOf("RESOLUTION=", StringComparison.OrdinalIgnoreCase) < 0 &&
                                           line.IndexOf("avc", StringComparison.OrdinalIgnoreCase) < 0 &&
                                           line.IndexOf("hvc", StringComparison.OrdinalIgnoreCase) < 0 &&
                                           line.IndexOf("hev", StringComparison.OrdinalIgnoreCase) < 0 &&
                                           line.IndexOf("av1", StringComparison.OrdinalIgnoreCase) < 0 &&
                                           line.IndexOf("vp9", StringComparison.OrdinalIgnoreCase) < 0;

                        // Evaluation score: pixels first, then bandwidth
                        bool isBetter = false;
                        if (string.IsNullOrEmpty(bestSubUrl))
                        {
                            isBetter = true;
                        }
                        else if (!isAudioOnly && maxPixels <= 0 && pixels > 0)
                        {
                            isBetter = true;
                        }
                        else if (pixels > maxPixels)
                        {
                            isBetter = true;
                        }
                        else if (pixels == maxPixels && bw > maxBandwidth)
                        {
                            isBetter = true;
                        }
                        else if (maxPixels <= 0 && bw > maxBandwidth && !isAudioOnly)
                        {
                            isBetter = true;
                        }

                        if (isBetter)
                        {
                            maxBandwidth = bw;
                            maxPixels = pixels;
                            bestSubUrl = new Uri(uriBase, subPath).ToString();
                        }
                    }
                }

                if (!string.IsNullOrEmpty(bestSubUrl))
                {
                    m3u8Url = bestSubUrl;
                    uriBase = new Uri(m3u8Url);
                    m3u8Content = await GetStringWithTimeoutAsync(m3u8Url, ct, 30);
                }
            }

            // 2. Parse segments from media playlist, #EXT-X-MEDIA-SEQUENCE, #EXT-X-KEY (AES-128), and optional #EXT-X-MAP
            var segmentLines = m3u8Content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var segments = new List<HlsSegmentInfo>();
            string? initUrl = null;
            HlsKeyInfo? initKey = null;
            HlsKeyInfo? activeKey = null;
            long mediaSequence = 0;

            foreach (var line in segmentLines)
            {
                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;

                if (trimmed.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
                {
                    var seqMatch = Regex.Match(trimmed, @"#EXT-X-MEDIA-SEQUENCE:\s*(\d+)", RegexOptions.IgnoreCase);
                    if (seqMatch.Success && long.TryParse(seqMatch.Groups[1].Value, out long parsedSeq))
                    {
                        mediaSequence = parsedSeq;
                    }
                    continue;
                }

                if (trimmed.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
                {
                    activeKey = ParseExtXKey(trimmed, uriBase);
                    continue;
                }

                if (trimmed.StartsWith("#EXT-X-MAP", StringComparison.OrdinalIgnoreCase))
                {
                    var mapMatch = Regex.Match(trimmed, @"URI=[""']?([^""'\s>]+)[""']?", RegexOptions.IgnoreCase);
                    if (mapMatch.Success)
                    {
                        initUrl = new Uri(uriBase, mapMatch.Groups[1].Value).ToString();
                        initKey = activeKey;
                    }
                    continue;
                }

                if (trimmed.StartsWith("#")) continue;

                var segUri = new Uri(uriBase, trimmed);
                segments.Add(new HlsSegmentInfo
                {
                    Url = segUri.ToString(),
                    SequenceNumber = mediaSequence + segments.Count,
                    Key = activeKey
                });
            }

            if (segments.Count == 0)
            {
                throw new Exception("HLS Playlist contains no readable media segments.");
            }

            int totalSegments = segments.Count + (initUrl != null ? 1 : 0);
            StreamDownloadMeta? existingMeta = File.Exists(partFile) ? TryLoadMeta(metaPath) : null;
            bool canResume = existingMeta != null &&
                             string.Equals(existingMeta.Mode, "hls", StringComparison.OrdinalIgnoreCase) &&
                             existingMeta.DownloadedBytes > 0 &&
                             existingMeta.CompletedSegments >= 0 &&
                             existingMeta.CompletedSegments < segments.Count &&
                             (string.IsNullOrEmpty(initUrl) || existingMeta.InitSegmentCompleted) &&
                             existingMeta.DownloadedBytes <= new FileInfo(partFile).Length &&
                             VerifyLocalTailHash(partFile, existingMeta.DownloadedBytes, existingMeta);

            int startSeg = canResume ? existingMeta!.CompletedSegments : 0;
            long totalBytesReceived = canResume ? existingMeta!.DownloadedBytes : 0;
            bool completed = false;
            var meta = canResume
                ? existingMeta!
                : new StreamDownloadMeta
                {
                    Url = m3u8Url,
                    Mode = "hls",
                    TargetFileName = Path.GetFileName(targetFile),
                    TotalBytes = -1,
                    DownloadedBytes = 0,
                    CompletedSegments = 0,
                    InitSegmentCompleted = string.IsNullOrEmpty(initUrl),
                    TotalSegments = segments.Count
                };
            meta.Url = m3u8Url;
            meta.TotalSegments = segments.Count;

            if (canResume)
            {
                double resumePct = (double)((initUrl != null ? 1 : 0) + startSeg) / totalSegments * 100.0;
                Resumed?.Invoke(targetFile, resumePct);
            }
            else if (announceStartOrResume)
            {
                Started?.Invoke(targetFile);
            }

            var keyCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            async Task<byte[]> GetKeyBytesAsync(HlsKeyInfo keyInfo)
            {
                if (keyCache.TryGetValue(keyInfo.KeyUri, out byte[]? cached))
                {
                    return cached;
                }
                byte[] keyBytes = await GetByteArrayWithTimeoutAsync(keyInfo.KeyUri, ct, 30);
                if (keyBytes.Length != 16)
                {
                    throw new InvalidDataException($"Invalid HLS AES-128 key length: {keyBytes.Length} bytes (expected 16).");
                }
                keyCache[keyInfo.KeyUri] = keyBytes;
                return keyBytes;
            }

            var fileMode = canResume ? FileMode.Open : FileMode.Create;
            using (var destination = new FileStream(partFile, fileMode, FileAccess.ReadWrite, FileShare.ReadWrite, FileWriteBufferBytes, useAsync: true))
            {
                try
                {
                    if (canResume)
                    {
                        destination.SetLength(totalBytesReceived);
                        destination.Seek(totalBytesReceived, SeekOrigin.Begin);
                    }

                    var speedWatch = System.Diagnostics.Stopwatch.StartNew();
                    long lastBytes = totalBytesReceived;
                    double currentSpeed = 0;
                    var lastCheckpointTime = DateTime.UtcNow;

                    // Download initialization segment if present (e.g. fMP4)
                    if (!canResume && !string.IsNullOrEmpty(initUrl))
                    {
                        ct.ThrowIfCancellationRequested();
                        byte[] initData = await GetByteArrayWithTimeoutAsync(initUrl, ct, 30);
                        if (initKey != null)
                        {
                            byte[] keyBytes = await GetKeyBytesAsync(initKey);
                            byte[] iv = initKey.ExplicitIv ?? BuildSequenceIv(mediaSequence);
                            initData = DecryptAes128Cbc(initData, keyBytes, iv);
                        }
                        await destination.WriteAsync(initData, 0, initData.Length, ct);
                        totalBytesReceived += initData.Length;
                        meta.InitSegmentCompleted = true;
                        await destination.FlushAsync(ct);
                        UpdateMetaTailHash(destination, totalBytesReceived, meta);
                        SaveMetaAtomic(metaPath, meta);
                        lastCheckpointTime = DateTime.UtcNow;
                    }

                    for (int i = startSeg; i < segments.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();

                        var seg = segments[i];
                        byte[] segData = await GetByteArrayWithTimeoutAsync(seg.Url, ct, 30);
                        if (seg.Key != null)
                        {
                            byte[] keyBytes = await GetKeyBytesAsync(seg.Key);
                            byte[] iv = seg.Key.ExplicitIv ?? BuildSequenceIv(seg.SequenceNumber);
                            segData = DecryptAes128Cbc(segData, keyBytes, iv);
                        }

                        await destination.WriteAsync(segData, 0, segData.Length, ct);
                        totalBytesReceived += segData.Length;
                        meta.CompletedSegments = i + 1;

                        double elapsedSec = speedWatch.Elapsed.TotalSeconds;
                        if (elapsedSec > 0.2)
                        {
                            currentSpeed = (totalBytesReceived - lastBytes) / elapsedSec;
                            lastBytes = totalBytesReceived;
                            speedWatch.Restart();
                        }

                        var now = DateTime.UtcNow;
                        if ((now - lastCheckpointTime).TotalSeconds >= CheckpointIntervalSeconds || i == segments.Count - 1)
                        {
                            await destination.FlushAsync(ct);
                            UpdateMetaTailHash(destination, totalBytesReceived, meta);
                            SaveMetaAtomic(metaPath, meta);
                            lastCheckpointTime = now;
                        }

                        int completedCount = (initUrl != null ? 1 : 0) + i + 1;
                        double percent = (double)completedCount / totalSegments * 100.0;
                        ProgressChanged?.Invoke(new StreamDownloadProgress
                        {
                            Url = m3u8Url,
                            TargetFilePath = targetFile,
                            ReceivedBytes = totalBytesReceived,
                            TotalBytes = -1,
                            Percent = percent,
                            SpeedBytesPerSec = currentSpeed,
                            IsHls = true,
                            CompletedSegments = i + 1,
                            TotalSegments = totalSegments
                        });
                    }

                    await destination.FlushAsync(ct);
                    completed = true;
                }
                finally
                {
                    if (!completed && totalBytesReceived > 0)
                    {
                        try
                        {
                            destination.Flush(flushToDisk: true);
                            destination.SetLength(totalBytesReceived);
                            UpdateMetaTailHash(destination, totalBytesReceived, meta);
                            SaveMetaAtomic(metaPath, meta);
                        }
                        catch { }
                    }
                }
            }

            FinalizePartFile(targetFile);
        }

        private static double ParseIso8601Duration(string isoDuration)
        {
            if (string.IsNullOrWhiteSpace(isoDuration)) return 0;
            try
            {
                return System.Xml.XmlConvert.ToTimeSpan(isoDuration).TotalSeconds;
            }
            catch
            {
                double totalSec = 0;
                var mHours = Regex.Match(isoDuration, @"(\d+(?:\.\d+)?)H", RegexOptions.IgnoreCase);
                var mMins = Regex.Match(isoDuration, @"(\d+(?:\.\d+)?)M", RegexOptions.IgnoreCase);
                var mSecs = Regex.Match(isoDuration, @"(\d+(?:\.\d+)?)S", RegexOptions.IgnoreCase);
                if (mHours.Success && double.TryParse(mHours.Groups[1].Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double h)) totalSec += h * 3600;
                if (mMins.Success && double.TryParse(mMins.Groups[1].Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double m)) totalSec += m * 60;
                if (mSecs.Success && double.TryParse(mSecs.Groups[1].Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double s)) totalSec += s;
                return totalSec;
            }
        }

        private async Task DownloadMpdAsync(string mpdUrl, string targetFile, bool announceStartOrResume, CancellationToken ct)
        {
            string partFile = GetPartFilePath(targetFile);
            string metaPath = GetMetaFilePath(targetFile);
            string mpdContent = await GetStringWithTimeoutAsync(mpdUrl, ct, 30);
            var uriBase = new Uri(mpdUrl);

            var xmlDoc = new System.Xml.XmlDocument();
            xmlDoc.LoadXml(mpdContent);

            // Check BaseURL inside MPD
            var baseNode = xmlDoc.SelectSingleNode("//*[local-name()='BaseURL']");
            if (baseNode != null && !string.IsNullOrWhiteSpace(baseNode.InnerText))
            {
                uriBase = new Uri(uriBase, baseNode.InnerText.Trim());
            }

            double totalDuration = 0;
            var mpdRoot = xmlDoc.DocumentElement;
            if (mpdRoot != null)
            {
                string durAttr = mpdRoot.GetAttribute("mediaPresentationDuration");
                if (!string.IsNullOrEmpty(durAttr))
                {
                    totalDuration = ParseIso8601Duration(durAttr);
                }
            }

            // Find Video AdaptationSet
            var adaptSets = xmlDoc.SelectNodes("//*[local-name()='AdaptationSet']");
            System.Xml.XmlNode? videoAdapt = null;
            if (adaptSets != null)
            {
                foreach (System.Xml.XmlNode adapt in adaptSets)
                {
                    string mime = adapt.Attributes?["mimeType"]?.Value ?? "";
                    string contentType = adapt.Attributes?["contentType"]?.Value ?? "";
                    if (mime.Contains("video", StringComparison.OrdinalIgnoreCase) ||
                        contentType.Contains("video", StringComparison.OrdinalIgnoreCase))
                    {
                        videoAdapt = adapt;
                        break;
                    }
                }
                if (videoAdapt == null && adaptSets.Count > 0)
                {
                    videoAdapt = adaptSets[0];
                }
            }

            if (videoAdapt == null)
            {
                throw new Exception("MPD Manifest contains no video adaptation set.");
            }

            // Pick best Representation (highest bandwidth / resolution)
            var reps = videoAdapt.SelectNodes(".//*[local-name()='Representation']");
            System.Xml.XmlNode? bestRep = null;
            long maxBandwidth = -1;

            if (reps != null)
            {
                foreach (System.Xml.XmlNode rep in reps)
                {
                    string bwStr = rep.Attributes?["bandwidth"]?.Value ?? "0";
                    if (long.TryParse(bwStr, out long bw) && bw > maxBandwidth)
                    {
                        maxBandwidth = bw;
                        bestRep = rep;
                    }
                }
                if (bestRep == null && reps.Count > 0) bestRep = reps[0];
            }

            string repId = bestRep?.Attributes?["id"]?.Value ?? "";

            // Find SegmentTemplate
            var segTemplate = bestRep?.SelectSingleNode(".//*[local-name()='SegmentTemplate']") 
                           ?? videoAdapt.SelectSingleNode(".//*[local-name()='SegmentTemplate']")
                           ?? xmlDoc.SelectSingleNode("//*[local-name()='SegmentTemplate']");

            var segmentUrls = new List<string>();
            string? initUrl = null;

            if (segTemplate != null)
            {
                string initPattern = segTemplate.Attributes?["initialization"]?.Value ?? "";
                string mediaPattern = segTemplate.Attributes?["media"]?.Value ?? "";
                long timescale = long.TryParse(segTemplate.Attributes?["timescale"]?.Value, out long ts) && ts > 0 ? ts : 1;
                double segDuration = double.TryParse(segTemplate.Attributes?["duration"]?.Value, out double d) ? d / timescale : 0;
                long startNumber = long.TryParse(segTemplate.Attributes?["startNumber"]?.Value, out long sn) ? sn : 1;

                if (!string.IsNullOrEmpty(initPattern))
                {
                    string initRel = initPattern.Replace("$RepresentationID$", repId);
                    initUrl = new Uri(uriBase, initRel).ToString();
                }

                // Check if SegmentTimeline exists
                var timeline = segTemplate.SelectSingleNode(".//*[local-name()='SegmentTimeline']");
                if (timeline != null)
                {
                    var sNodes = timeline.SelectNodes(".//*[local-name()='S']");
                    long currentTime = 0;
                    if (sNodes != null)
                    {
                        foreach (System.Xml.XmlNode sNode in sNodes)
                        {
                            string tStr = sNode.Attributes?["t"]?.Value ?? "";
                            string dStr = sNode.Attributes?["d"]?.Value ?? "0";
                            string rStr = sNode.Attributes?["r"]?.Value ?? "0";

                            if (long.TryParse(tStr, out long tVal)) currentTime = tVal;
                            long dVal = long.TryParse(dStr, out long dv) ? dv : 0;
                            long rVal = long.TryParse(rStr, out long rv) ? rv : 0;

                            for (long r = 0; r <= rVal; r++)
                            {
                                string segRel = mediaPattern
                                    .Replace("$RepresentationID$", repId)
                                    .Replace("$Time$", currentTime.ToString())
                                    .Replace("$Number$", startNumber.ToString());
                                segmentUrls.Add(new Uri(uriBase, segRel).ToString());
                                currentTime += dVal;
                                startNumber++;
                            }
                        }
                    }
                }
                else if (segDuration > 0 && totalDuration > 0)
                {
                    int totalSegs = (int)Math.Ceiling(totalDuration / segDuration);
                    for (long i = 0; i < totalSegs; i++)
                    {
                        long segNum = startNumber + i;
                        string segRel = mediaPattern
                            .Replace("$RepresentationID$", repId)
                            .Replace("$Number$", segNum.ToString());
                        segmentUrls.Add(new Uri(uriBase, segRel).ToString());
                    }
                }
            }
            else
            {
                // Check SegmentList
                var segList = bestRep?.SelectSingleNode(".//*[local-name()='SegmentList']")
                           ?? videoAdapt.SelectSingleNode(".//*[local-name()='SegmentList']");
                if (segList != null)
                {
                    var initNode = segList.SelectSingleNode(".//*[local-name()='Initialization']");
                    string initSource = initNode?.Attributes?["sourceURL"]?.Value ?? "";
                    if (!string.IsNullOrEmpty(initSource))
                    {
                        initUrl = new Uri(uriBase, initSource).ToString();
                    }
                    var segUrls = segList.SelectNodes(".//*[local-name()='SegmentURL']");
                    if (segUrls != null)
                    {
                        foreach (System.Xml.XmlNode sUrl in segUrls)
                        {
                            string media = sUrl.Attributes?["media"]?.Value ?? "";
                            if (!string.IsNullOrEmpty(media))
                            {
                                segmentUrls.Add(new Uri(uriBase, media).ToString());
                            }
                        }
                    }
                }
            }

            if (segmentUrls.Count == 0 && string.IsNullOrEmpty(initUrl))
            {
                throw new Exception("MPD Manifest contains no downloadable video segments.");
            }

            int totalItems = (initUrl != null ? 1 : 0) + segmentUrls.Count;
            StreamDownloadMeta? existingMeta = File.Exists(partFile) ? TryLoadMeta(metaPath) : null;
            bool canResume = existingMeta != null &&
                             string.Equals(existingMeta.Mode, "mpd", StringComparison.OrdinalIgnoreCase) &&
                             existingMeta.DownloadedBytes > 0 &&
                             existingMeta.CompletedSegments >= 0 &&
                             existingMeta.CompletedSegments < segmentUrls.Count &&
                             (string.IsNullOrEmpty(initUrl) || existingMeta.InitSegmentCompleted) &&
                             existingMeta.DownloadedBytes <= new FileInfo(partFile).Length &&
                             VerifyLocalTailHash(partFile, existingMeta.DownloadedBytes, existingMeta);

            int startSeg = canResume ? existingMeta!.CompletedSegments : 0;
            int completedItems = (canResume && !string.IsNullOrEmpty(initUrl) ? 1 : 0) + startSeg;
            long totalBytesReceived = canResume ? existingMeta!.DownloadedBytes : 0;
            bool completed = false;
            var meta = canResume
                ? existingMeta!
                : new StreamDownloadMeta
                {
                    Url = mpdUrl,
                    Mode = "mpd",
                    TargetFileName = Path.GetFileName(targetFile),
                    TotalBytes = -1,
                    DownloadedBytes = 0,
                    CompletedSegments = 0,
                    InitSegmentCompleted = string.IsNullOrEmpty(initUrl),
                    TotalSegments = segmentUrls.Count
                };
            meta.Url = mpdUrl;
            meta.TotalSegments = segmentUrls.Count;

            if (canResume)
            {
                double resumePct = totalItems > 0 ? (double)completedItems / totalItems * 100.0 : 0.0;
                Resumed?.Invoke(targetFile, resumePct);
            }
            else if (announceStartOrResume)
            {
                Started?.Invoke(targetFile);
            }

            var fileMode = canResume ? FileMode.Open : FileMode.Create;
            using (var destination = new FileStream(partFile, fileMode, FileAccess.ReadWrite, FileShare.ReadWrite, FileWriteBufferBytes, useAsync: true))
            {
                try
                {
                    if (canResume)
                    {
                        destination.SetLength(totalBytesReceived);
                        destination.Seek(totalBytesReceived, SeekOrigin.Begin);
                    }

                    var speedWatch = System.Diagnostics.Stopwatch.StartNew();
                    long lastBytes = totalBytesReceived;
                    double currentSpeed = 0;
                    var lastCheckpointTime = DateTime.UtcNow;

                    // 1. Download initialization segment if present
                    if (!canResume && !string.IsNullOrEmpty(initUrl))
                    {
                        ct.ThrowIfCancellationRequested();
                        byte[] initData = await GetByteArrayWithTimeoutAsync(initUrl, ct, 30);
                        await destination.WriteAsync(initData, 0, initData.Length, ct);
                        totalBytesReceived += initData.Length;
                        meta.InitSegmentCompleted = true;
                        completedItems++;
                        await destination.FlushAsync(ct);
                        UpdateMetaTailHash(destination, totalBytesReceived, meta);
                        SaveMetaAtomic(metaPath, meta);
                        lastCheckpointTime = DateTime.UtcNow;
                    }

                    // 2. Download remaining media segments
                    for (int i = startSeg; i < segmentUrls.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        string segUrl = segmentUrls[i];
                        byte[] segData = await GetByteArrayWithTimeoutAsync(segUrl, ct, 30);
                        await destination.WriteAsync(segData, 0, segData.Length, ct);
                        totalBytesReceived += segData.Length;
                        meta.CompletedSegments = i + 1;
                        completedItems++;

                        double elapsedSec = speedWatch.Elapsed.TotalSeconds;
                        if (elapsedSec > 0.2)
                        {
                            currentSpeed = (totalBytesReceived - lastBytes) / elapsedSec;
                            lastBytes = totalBytesReceived;
                            speedWatch.Restart();
                        }

                        var now = DateTime.UtcNow;
                        if ((now - lastCheckpointTime).TotalSeconds >= CheckpointIntervalSeconds || i == segmentUrls.Count - 1)
                        {
                            await destination.FlushAsync(ct);
                            UpdateMetaTailHash(destination, totalBytesReceived, meta);
                            SaveMetaAtomic(metaPath, meta);
                            lastCheckpointTime = now;
                        }

                        double percent = (double)completedItems / totalItems * 100.0;
                        ProgressChanged?.Invoke(new StreamDownloadProgress
                        {
                            Url = mpdUrl,
                            TargetFilePath = targetFile,
                            ReceivedBytes = totalBytesReceived,
                            TotalBytes = -1,
                            Percent = percent,
                            SpeedBytesPerSec = currentSpeed,
                            IsHls = true,
                            CompletedSegments = completedItems,
                            TotalSegments = totalItems
                        });
                    }

                    await destination.FlushAsync(ct);
                    completed = true;
                }
                finally
                {
                    if (!completed && totalBytesReceived > 0)
                    {
                        try
                        {
                            destination.Flush(flushToDisk: true);
                            destination.SetLength(totalBytesReceived);
                            UpdateMetaTailHash(destination, totalBytesReceived, meta);
                            SaveMetaAtomic(metaPath, meta);
                        }
                        catch { }
                    }
                }
            }

            FinalizePartFile(targetFile);
        }
    }
}
