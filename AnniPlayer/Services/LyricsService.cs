using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnniPlayer.Services
{
    public class LyricLine
    {
        public TimeSpan Time { get; set; }
        public string Text { get; set; } = string.Empty;
    }

    public class LyricsService
    {
        private static readonly Lazy<LyricsService> _instance = new(() => new LyricsService());
        public static LyricsService Instance => _instance.Value;

        public List<LyricLine> CurrentLyrics { get; private set; } = new();
        public string CurrentLoadedFile { get; private set; } = string.Empty;
        public bool HasSynchronizedLyrics { get; private set; }
        public string CurrentLyricsSource { get; private set; } = string.Empty;

        static LyricsService()
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            }
            catch { }
        }

        private LyricsService() { }

        private sealed record LyricCandidate(
            int Priority,
            bool IsSynced,
            int LanguageScore,
            int LineCount,
            string Source,
            List<LyricLine> Lines);

        public void LoadLyricsForAudio(string audioPath, string? mpvMetadata = null, string? preferredLanguage = null)
        {
            CurrentLyrics.Clear();
            HasSynchronizedLyrics = false;
            CurrentLyricsSource = string.Empty;
            CurrentLoadedFile = audioPath ?? string.Empty;
            if (string.IsNullOrEmpty(audioPath)) return;

            string uiLang = (preferredLanguage ?? string.Empty).Trim().ToLowerInvariant();
            bool preferZh = string.IsNullOrEmpty(uiLang) || uiLang.StartsWith("zh");
            var candidates = new List<LyricCandidate>();

            try
            {
                if (File.Exists(audioPath))
                {
                    CollectExternalCandidates(audioPath, preferZh, candidates);
                    CollectEmbeddedCandidatesFromFile(audioPath, preferZh, candidates);
                }

                if (!string.IsNullOrWhiteSpace(mpvMetadata))
                {
                    CollectMpvMetadataCandidates(mpvMetadata, preferZh, candidates);
                }

                if (candidates.Count > 0)
                {
                    var best = candidates
                        .Where(c => c.Lines.Count > 0)
                        .OrderByDescending(c => c.IsSynced)
                        .ThenByDescending(c => c.Priority)
                        .ThenByDescending(c => c.LanguageScore)
                        .ThenByDescending(c => c.LineCount)
                        .FirstOrDefault();

                    if (best != null)
                    {
                        CurrentLyrics = best.Lines;
                        HasSynchronizedLyrics = best.IsSynced;
                        CurrentLyricsSource = best.Source;
                    }
                }
            }
            catch { }
        }

        // Supports [mm:ss.xx], [mm:ss:xx], [hh:mm:ss.xx], [mm:ss]
        private static readonly Regex LrcTimestampRegex = new(@"\[(?:(\d{1,2}):)?(\d{1,3}):(\d{1,2})(?:[\.:](\d{1,3}))?\]", RegexOptions.Compiled);
        private static readonly Regex LrcOffsetRegex = new(@"^\[\s*offset\s*:\s*([+-]?\d+)\s*\]$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ElrcWordTagRegex = new(@"<\d{1,2}:\d{1,3}(?:[\.:]\d{1,3})?>", RegexOptions.Compiled);

        private static bool HasLrcTimestamps(string content)
        {
            return !string.IsNullOrWhiteSpace(content) && LrcTimestampRegex.IsMatch(content);
        }

        public void ParseLrcContent(string content)
        {
            var (lines, isSynced) = ParseLrcLines(content);
            CurrentLyrics = lines;
            HasSynchronizedLyrics = isSynced;
            CurrentLyricsSource = "Manual";
        }

        private static (List<LyricLine> Lines, bool IsSynced) ParseLrcLines(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return (new List<LyricLine>(), false);

            try
            {
                var rawLines = content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                int offsetMs = 0;
                foreach (var raw in rawLines)
                {
                    string trimmed = raw.Trim();
                    var offMatch = LrcOffsetRegex.Match(trimmed);
                    if (offMatch.Success && int.TryParse(offMatch.Groups[1].Value, out int parsedOffset))
                    {
                        offsetMs = parsedOffset;
                        break;
                    }
                }

                var parsedTimed = new List<LyricLine>();
                foreach (var raw in rawLines)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;

                    var matches = LrcTimestampRegex.Matches(raw);
                    if (matches.Count == 0) continue;

                    var lastMatch = matches[matches.Count - 1];
                    string text = raw.Substring(lastMatch.Index + lastMatch.Length);
                    text = ElrcWordTagRegex.Replace(text, "");
                    text = Regex.Replace(text, @"\s{2,}", " ").Trim();
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    foreach (Match m in matches)
                    {
                        TimeSpan ts;
                        if (m.Groups[1].Success)
                        {
                            // Distinguishes [hh:mm:ss.xxx] from legacy [mm:ss:cc] without '.'
                            bool hasDot = m.Value.Contains('.');
                            if (hasDot)
                            {
                                int hrs = int.Parse(m.Groups[1].Value);
                                int mins = int.Parse(m.Groups[2].Value);
                                int secs = int.Parse(m.Groups[3].Value);
                                int ms = ParseFractionMs(m.Groups[4].Value);
                                ts = new TimeSpan(0, hrs, mins, secs, ms);
                            }
                            else if (!m.Groups[4].Success)
                            {
                                int mins = int.Parse(m.Groups[1].Value);
                                int secs = int.Parse(m.Groups[2].Value);
                                int ms = ParseFractionMs(m.Groups[3].Value);
                                ts = new TimeSpan(0, 0, mins, secs, ms);
                            }
                            else
                            {
                                int hrs = int.Parse(m.Groups[1].Value);
                                int mins = int.Parse(m.Groups[2].Value);
                                int secs = int.Parse(m.Groups[3].Value);
                                int ms = ParseFractionMs(m.Groups[4].Value);
                                ts = new TimeSpan(0, hrs, mins, secs, ms);
                            }
                        }
                        else
                        {
                            int mins = int.Parse(m.Groups[2].Value);
                            int secs = int.Parse(m.Groups[3].Value);
                            int ms = m.Groups[4].Success ? ParseFractionMs(m.Groups[4].Value) : 0;
                            ts = new TimeSpan(0, 0, mins, secs, ms);
                        }

                        if (offsetMs != 0)
                        {
                            ts -= TimeSpan.FromMilliseconds(offsetMs);
                            if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
                        }

                        parsedTimed.Add(new LyricLine { Time = ts, Text = text });
                    }
                }

                if (parsedTimed.Count > 0)
                {
                    return (MergeSimultaneousLyrics(parsedTimed), true);
                }

                var plainLines = rawLines
                    .Select(l => ElrcWordTagRegex.Replace(l, "").Trim())
                    .Where(l => !string.IsNullOrWhiteSpace(l) && !(l.StartsWith("[") && l.EndsWith("]")))
                    .Select((l, idx) => new LyricLine { Time = TimeSpan.FromSeconds(idx * 4), Text = l })
                    .ToList();

                return (plainLines, false);
            }
            catch
            {
                return (new List<LyricLine>(), false);
            }
        }

        private static int ParseFractionMs(string frac)
        {
            if (string.IsNullOrEmpty(frac) || !int.TryParse(frac, out int val)) return 0;
            if (frac.Length == 1) return val * 100;
            if (frac.Length == 2) return val * 10;
            if (frac.Length == 3) return val;
            return int.Parse(frac.Substring(0, 3));
        }

        private static List<LyricLine> MergeSimultaneousLyrics(List<LyricLine> lines)
        {
            var ordered = lines.OrderBy(l => l.Time).ToList();
            var merged = new List<LyricLine>(ordered.Count);

            foreach (var item in ordered)
            {
                if (merged.Count > 0 && Math.Abs((item.Time - merged[^1].Time).TotalMilliseconds) <= 20)
                {
                    if (!string.Equals(merged[^1].Text, item.Text, StringComparison.Ordinal))
                    {
                        merged[^1].Text = merged[^1].Text + "  ·  " + item.Text;
                    }
                }
                else
                {
                    merged.Add(new LyricLine { Time = item.Time, Text = item.Text });
                }
            }

            return merged;
        }

        private static void CollectExternalCandidates(string audioPath, bool preferZh, List<LyricCandidate> candidates)
        {
            string dir = Path.GetDirectoryName(audioPath) ?? "";
            string nameWithoutExt = Path.GetFileNameWithoutExtension(audioPath);

            var externalFiles = new (string Ext, string LangTag, int ZhOrder, int EnOrder)[]
            {
                (".lrc", "", 102, 102),
                (".chs.lrc", "zh", 101, 98),
                (".zh.lrc", "zh", 101, 98),
                (".zh-cn.lrc", "zh", 101, 98),
                (".cht.lrc", "zh", 100, 97),
                (".zh-tw.lrc", "zh", 100, 97),
                (".eng.lrc", "en", 98, 101),
                (".en.lrc", "en", 98, 101),
                (".txt", "", 20, 20)
            };

            foreach (var spec in externalFiles)
            {
                string candidatePath = Path.Combine(dir, nameWithoutExt + spec.Ext);
                if (!File.Exists(candidatePath)) continue;

                string text = ReadTextFileWithEncodingFallback(candidatePath);
                var (lines, isSynced) = ParseLrcLines(text);
                if (lines.Count == 0) continue;

                bool isTxt = spec.Ext.Equals(".txt", StringComparison.OrdinalIgnoreCase);
                int syncedOrder = preferZh ? spec.ZhOrder : spec.EnOrder;
                int priority = isSynced
                    ? (isTxt ? 70 : syncedOrder)
                    : (isTxt ? 20 : 40);

                int langScore = ScoreLanguage(spec.LangTag, text, preferZh);
                candidates.Add(new LyricCandidate(priority, isSynced, langScore, lines.Count, "External:" + spec.Ext, lines));
            }
        }

        private static string ReadTextFileWithEncodingFallback(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
                return Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
            if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
                return Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
            if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);

            try
            {
                return new UTF8Encoding(false, true).GetString(raw);
            }
            catch
            {
                try
                {
                    return Encoding.GetEncoding(936).GetString(raw);
                }
                catch
                {
                    return Encoding.Default.GetString(raw);
                }
            }
        }

        private static void CollectMpvMetadataCandidates(string mpvMetadata, bool preferZh, List<LyricCandidate> candidates)
        {
            string trimmed = mpvMetadata.Trim();
            if (trimmed.StartsWith("{") && trimmed.EndsWith("}"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.Value.ValueKind != JsonValueKind.String) continue;
                            string key = prop.Name;
                            string? val = prop.Value.GetString();
                            if (string.IsNullOrWhiteSpace(val)) continue;
                            if (!IsLyricMetadataKey(key)) continue;

                            AddTextLyricCandidate(val, key, "mpv:" + key, preferZh, candidates);
                        }
                        return;
                    }
                }
                catch { }
            }

            AddTextLyricCandidate(mpvMetadata, "lyrics", "mpv:raw", preferZh, candidates);
        }

        private static bool IsLyricMetadataKey(string key)
        {
            string k = key.Trim().ToLowerInvariant();
            return k == "lyrics"
                || k == "uslt"
                || k == "sylt"
                || k == "syncedlyrics"
                || k == "synced_lyrics"
                || k == "unsyncedlyrics"
                || k == "unsynced_lyrics"
                || k == "©lyr"
                || k == "wm/lyrics"
                || k == "wm/lyrics_synchronised"
                || k.StartsWith("lyrics-")
                || k.StartsWith("lyrics_")
                || k.StartsWith("uslt-")
                || k.StartsWith("syncedlyrics-");
        }

        private static void AddTextLyricCandidate(string rawText, string keyOrLangHint, string source, bool preferZh, List<LyricCandidate> candidates)
        {
            if (string.IsNullOrWhiteSpace(rawText)) return;
            var (lines, isSynced) = ParseLrcLines(rawText);
            if (lines.Count == 0) return;

            string keyLower = keyOrLangHint.Trim().ToLowerInvariant();
            int basePriority;
            if (isSynced)
            {
                if (keyLower.Contains("syncedlyrics") || keyLower.Contains("synchronised"))
                    basePriority = 85;
                else if (keyLower.Contains("unsynced"))
                    basePriority = 75;
                else
                    basePriority = 80;
            }
            else
            {
                basePriority = keyLower.Contains("unsynced") ? 28 : 30;
            }

            int langScore = ScoreLanguage(keyLower, rawText, preferZh);
            candidates.Add(new LyricCandidate(basePriority, isSynced, langScore, lines.Count, source, lines));
        }

        private static int ScoreLanguage(string hint, string sampleText, bool preferZh)
        {
            string h = (hint ?? string.Empty).Trim().ToLowerInvariant();
            bool hasCjk = ContainsCjk(sampleText);

            bool isZhHint = h.Contains("chi") || h.Contains("zho") || h.Contains("chs") || h.Contains("cht") || h == "zh" || h.EndsWith("-zh") || h.EndsWith("_zh") || h.Contains("zh-");
            bool isEnHint = h.Contains("eng") || h == "en" || h.EndsWith("-en") || h.EndsWith("_en");

            if (preferZh)
            {
                if (isZhHint) return 10;
                if (hasCjk) return 8;
                if (isEnHint) return 2;
                return 4;
            }
            else
            {
                if (isEnHint) return 10;
                if (!hasCjk && string.IsNullOrEmpty(h)) return 7;
                if (!hasCjk) return 6;
                if (isZhHint) return 2;
                return 3;
            }
        }

        private static bool ContainsCjk(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            int checkedChars = 0;
            foreach (char ch in text)
            {
                if (ch >= 0x4E00 && ch <= 0x9FFF) return true;
                if (++checkedChars >= 400) break;
            }
            return false;
        }

        private static void CollectEmbeddedCandidatesFromFile(string filePath, bool preferZh, List<LyricCandidate> candidates)
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();

            // 1. ID3v2 tags (at file start, or embedded inside RIFF WAVE / FORM AIFF chunks)
            if (TryReadId3v2TagBytes(filePath, out byte[] id3Buffer, out int majorVersion, out int tagEnd))
            {
                foreach (var frame in EnumerateId3v2Frames(id3Buffer, majorVersion, tagEnd))
                {
                    if (frame.Id == "SYLT" && frame.Size >= 7)
                    {
                        var (lang, syltLines) = ParseSyltFrame(id3Buffer, frame.PayloadOffset, frame.Size);
                        if (syltLines.Count > 0)
                        {
                            int langScore = ScoreLanguage(lang, string.Join(" ", syltLines.Take(3).Select(l => l.Text)), preferZh);
                            candidates.Add(new LyricCandidate(90, true, langScore, syltLines.Count, "ID3v2:SYLT", syltLines));
                        }
                    }
                    else if (frame.Id == "USLT" && frame.Size >= 5)
                    {
                        var (lang, usltText) = ParseUsltFrame(id3Buffer, frame.PayloadOffset, frame.Size);
                        if (!string.IsNullOrWhiteSpace(usltText))
                        {
                            AddTextLyricCandidate(usltText, lang, "ID3v2:USLT", preferZh, candidates);
                        }
                    }
                    else if (frame.Id == "TXXX" && frame.Size >= 2)
                    {
                        var (desc, val) = ParseTxxxFrame(id3Buffer, frame.PayloadOffset, frame.Size);
                        if (!string.IsNullOrWhiteSpace(desc) && !string.IsNullOrWhiteSpace(val) && IsLyricMetadataKey(desc))
                        {
                            AddTextLyricCandidate(val, desc, "ID3v2:TXXX:" + desc, preferZh, candidates);
                        }
                    }
                }
            }

            // 2. FLAC / OGG / Opus Vorbis Comments
            if (ext == ".flac")
            {
                CollectFlacVorbisLyrics(filePath, preferZh, candidates);
            }
            else if (ext == ".ogg" || ext == ".opus" || ext == ".oga")
            {
                CollectOggVorbisLyrics(filePath, preferZh, candidates);
            }

            // 3. MP4 / M4A / ALAC / AAC ISO BMFF boxes (©lyr)
            if (ext == ".m4a" || ext == ".mp4" || ext == ".alac" || ext == ".aac")
            {
                CollectMp4Lyrics(filePath, preferZh, candidates);
            }

            // 4. APEv2 tag footer (APE, MP3, etc.)
            CollectApeV2Lyrics(filePath, preferZh, candidates);
        }

        private static bool TryReadId3v2TagBytes(string filePath, out byte[] buffer, out int majorVersion, out int tagEnd)
        {
            buffer = Array.Empty<byte>();
            majorVersion = 0;
            tagEnd = 0;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 10) return false;

            long id3Offset = LocateId3v2Offset(fs);
            if (id3Offset < 0 || id3Offset + 10 > fs.Length) return false;

            fs.Seek(id3Offset, SeekOrigin.Begin);
            byte[] header = new byte[10];
            if (fs.Read(header, 0, 10) < 10) return false;
            if (header[0] != (byte)'I' || header[1] != (byte)'D' || header[2] != (byte)'3') return false;

            majorVersion = header[3];
            if (majorVersion < 2 || majorVersion > 4) return false;

            int tagSize = ((header[6] & 0x7F) << 21) | ((header[7] & 0x7F) << 14) | ((header[8] & 0x7F) << 7) | (header[9] & 0x7F);
            int totalSize = (int)Math.Min(fs.Length - id3Offset, Math.Min(16L * 1024 * 1024, 10L + tagSize));
            if (totalSize <= 10) return false;

            buffer = new byte[totalSize];
            Buffer.BlockCopy(header, 0, buffer, 0, 10);
            int bytesRead = 10 + fs.Read(buffer, 10, totalSize - 10);

            if ((header[5] & 0x80) != 0 && majorVersion < 4)
            {
                byte[] body = Unsynchronise(buffer, 10, bytesRead - 10);
                byte[] normalized = new byte[10 + body.Length];
                Buffer.BlockCopy(buffer, 0, normalized, 0, 10);
                Buffer.BlockCopy(body, 0, normalized, 10, body.Length);
                buffer = normalized;
                tagEnd = normalized.Length;
            }
            else
            {
                tagEnd = bytesRead;
            }

            return tagEnd > 10;
        }

        private static long LocateId3v2Offset(FileStream fs)
        {
            byte[] head = new byte[12];
            if (fs.Read(head, 0, 12) < 10) return -1;

            if (head[0] == (byte)'I' && head[1] == (byte)'D' && head[2] == (byte)'3')
                return 0;

            bool isRiff = head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F';
            bool isForm = head[0] == (byte)'F' && head[1] == (byte)'O' && head[2] == (byte)'R' && head[3] == (byte)'M';
            if (!isRiff && !isForm) return -1;

            long pos = 12;
            byte[] chunkHdr = new byte[8];
            int guard = 0;
            while (pos + 8 <= fs.Length && guard++ < 256)
            {
                fs.Seek(pos, SeekOrigin.Begin);
                if (fs.Read(chunkHdr, 0, 8) < 8) break;

                string id = Encoding.ASCII.GetString(chunkHdr, 0, 4);
                uint size = isRiff
                    ? ((uint)chunkHdr[4] | ((uint)chunkHdr[5] << 8) | ((uint)chunkHdr[6] << 16) | ((uint)chunkHdr[7] << 24))
                    : (((uint)chunkHdr[4] << 24) | ((uint)chunkHdr[5] << 16) | ((uint)chunkHdr[6] << 8) | chunkHdr[7]);

                if (id.Equals("id3 ", StringComparison.OrdinalIgnoreCase))
                    return pos + 8;

                long step = 8L + size + (size % 2);
                if (step <= 8) break;
                pos += step;
            }
            return -1;
        }

        private static byte[] Unsynchronise(byte[] buf, int offset, int length)
        {
            var outBytes = new List<byte>(length);
            int end = Math.Min(buf.Length, offset + length);
            for (int i = offset; i < end; i++)
            {
                outBytes.Add(buf[i]);
                if (buf[i] == 0xFF && i + 1 < end && buf[i + 1] == 0x00)
                {
                    i++;
                }
            }
            return outBytes.ToArray();
        }

        private static IEnumerable<(string Id, int PayloadOffset, int Size)> EnumerateId3v2Frames(byte[] buffer, int majorVersion, int tagEnd)
        {
            int pos = 10;
            bool tagUnsync = (buffer[5] & 0x80) != 0;

            if (majorVersion >= 3 && (buffer[5] & 0x40) != 0 && pos + 4 <= tagEnd)
            {
                int extSize = majorVersion == 4
                    ? ((buffer[pos] & 0x7F) << 21) | ((buffer[pos + 1] & 0x7F) << 14) | ((buffer[pos + 2] & 0x7F) << 7) | (buffer[pos + 3] & 0x7F)
                    : (buffer[pos] << 24) | (buffer[pos + 1] << 16) | (buffer[pos + 2] << 8) | buffer[pos + 3];
                if (extSize > 0 && pos + extSize < tagEnd)
                    pos += majorVersion == 4 ? extSize : extSize + 4;
            }

            if (majorVersion == 2)
            {
                while (pos + 6 <= tagEnd)
                {
                    if (buffer[pos] == 0) yield break;
                    string rawId = Encoding.ASCII.GetString(buffer, pos, 3);
                    int frameSize = (buffer[pos + 3] << 16) | (buffer[pos + 4] << 8) | buffer[pos + 5];
                    if (frameSize <= 0 || pos + 6 + frameSize > tagEnd) yield break;

                    string normId = rawId switch
                    {
                        "SLT" => "SYLT",
                        "ULT" => "USLT",
                        "TXX" => "TXXX",
                        _ => rawId
                    };
                    yield return (normId, pos + 6, frameSize);
                    pos += 6 + frameSize;
                }
                yield break;
            }

            while (pos + 10 <= tagEnd)
            {
                if (buffer[pos] == 0) yield break;

                string frameId = Encoding.ASCII.GetString(buffer, pos, 4);
                int frameSize = majorVersion == 4
                    ? ((buffer[pos + 4] & 0x7F) << 21) | ((buffer[pos + 5] & 0x7F) << 14) | ((buffer[pos + 6] & 0x7F) << 7) | (buffer[pos + 7] & 0x7F)
                    : (buffer[pos + 4] << 24) | (buffer[pos + 5] << 16) | (buffer[pos + 6] << 8) | buffer[pos + 7];

                if (frameSize <= 0 || pos + 10 + frameSize > tagEnd) yield break;

                int payloadOffset = pos + 10;
                int payloadSize = frameSize;
                if (majorVersion == 4)
                {
                    byte flags2 = buffer[pos + 9];
                    bool hasDataLen = (flags2 & 0x01) != 0;
                    bool frameUnsync = tagUnsync || (flags2 & 0x02) != 0;

                    if (hasDataLen && payloadSize >= 4)
                    {
                        payloadOffset += 4;
                        payloadSize -= 4;
                    }

                    if (frameUnsync && payloadSize > 0)
                    {
                        byte[] decoded = Unsynchronise(buffer, payloadOffset, payloadSize);
                        Buffer.BlockCopy(decoded, 0, buffer, payloadOffset, decoded.Length);
                        payloadSize = decoded.Length;
                    }
                }

                yield return (frameId, payloadOffset, payloadSize);
                pos += 10 + frameSize;
            }
        }

        private static (string Lang, List<LyricLine> Lines) ParseSyltFrame(byte[] buf, int offset, int size)
        {
            var lines = new List<LyricLine>();
            int end = offset + size;
            if (size < 7) return ("", lines);

            byte encoding = buf[offset];
            string lang = Encoding.ASCII.GetString(buf, offset + 1, 3).Trim('\0', ' ');
            byte tsFormat = buf[offset + 4];
            byte contentType = buf[offset + 5];
            if (tsFormat != 2 || (contentType != 1 && contentType != 2 && contentType != 0))
                return (lang, lines);

            int p = offset + 6;
            p = SkipId3NullTerminated(buf, p, end, encoding);

            while (p < end)
            {
                int textStart = p;
                int termPos = FindId3NullTerminator(buf, p, end, encoding);
                if (termPos < 0) break;

                string text = DecodeId3String(buf, textStart, termPos - textStart, encoding)
                    .Trim('\uFEFF', '\0', '\r', '\n', ' ');

                p = termPos + ((encoding == 1 || encoding == 2) ? 2 : 1);
                if (p + 4 > end) break;

                uint ms = ((uint)buf[p] << 24) | ((uint)buf[p + 1] << 16) | ((uint)buf[p + 2] << 8) | buf[p + 3];
                p += 4;

                if (!string.IsNullOrWhiteSpace(text))
                {
                    lines.Add(new LyricLine { Time = TimeSpan.FromMilliseconds(ms), Text = text });
                }
            }

            return (lang, MergeSimultaneousLyrics(lines));
        }

        private static (string Lang, string Text) ParseUsltFrame(byte[] buf, int offset, int size)
        {
            int end = offset + size;
            if (size < 5) return ("", "");

            byte encoding = buf[offset];
            string lang = Encoding.ASCII.GetString(buf, offset + 1, 3).Trim('\0', ' ');
            int p = SkipId3NullTerminated(buf, offset + 4, end, encoding);
            if (p >= end) return (lang, "");

            string text = DecodeId3String(buf, p, end - p, encoding).Trim('\uFEFF', '\0', ' ', '\r', '\n');
            return (lang, text);
        }

        private static (string Description, string Value) ParseTxxxFrame(byte[] buf, int offset, int size)
        {
            int end = offset + size;
            if (size < 2) return ("", "");

            byte encoding = buf[offset];
            int descStart = offset + 1;
            int termPos = FindId3NullTerminator(buf, descStart, end, encoding);
            if (termPos < 0) return ("", "");

            string desc = DecodeId3String(buf, descStart, termPos - descStart, encoding).Trim('\uFEFF', '\0', ' ');
            int valStart = termPos + ((encoding == 1 || encoding == 2) ? 2 : 1);
            if (valStart >= end) return (desc, "");

            string val = DecodeId3String(buf, valStart, end - valStart, encoding).Trim('\uFEFF', '\0', ' ', '\r', '\n');
            return (desc, val);
        }

        private static void CollectFlacVorbisLyrics(string filePath, bool preferZh, List<LyricCandidate> candidates)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] magic = new byte[4];
            if (fs.Read(magic, 0, 4) < 4) return;
            if (magic[0] != (byte)'f' || magic[1] != (byte)'L' || magic[2] != (byte)'a' || magic[3] != (byte)'C')
                return;

            byte[] hdr = new byte[4];
            int guard = 0;
            while (fs.Position + 4 <= fs.Length && guard++ < 128)
            {
                if (fs.Read(hdr, 0, 4) < 4) break;
                bool isLast = (hdr[0] & 0x80) != 0;
                int blockType = hdr[0] & 0x7F;
                int blockLen = (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];
                if (blockLen < 0 || fs.Position + blockLen > fs.Length) break;

                if (blockType == 4 && blockLen >= 8 && blockLen <= 4 * 1024 * 1024)
                {
                    byte[] block = new byte[blockLen];
                    int read = fs.Read(block, 0, blockLen);
                    ParseVorbisCommentBlock(block, 0, read, "FLAC", preferZh, candidates);
                    break;
                }

                fs.Seek(blockLen, SeekOrigin.Current);
                if (isLast) break;
            }
        }

        private static void CollectOggVorbisLyrics(string filePath, bool preferZh, List<LyricCandidate> candidates)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var packets = new List<byte[]>();
            using var currentPacket = new MemoryStream();
            byte[] pageHdr = new byte[27];
            int pages = 0;

            while (fs.Position + 27 <= fs.Length && pages++ < 64 && packets.Count < 3)
            {
                if (fs.Read(pageHdr, 0, 27) < 27) break;
                if (pageHdr[0] != (byte)'O' || pageHdr[1] != (byte)'g' || pageHdr[2] != (byte)'g' || pageHdr[3] != (byte)'S')
                    break;

                int segCount = pageHdr[26];
                byte[] segTable = new byte[segCount];
                if (fs.Read(segTable, 0, segCount) < segCount) break;

                foreach (byte segLen in segTable)
                {
                    if (segLen > 0)
                    {
                        byte[] seg = new byte[segLen];
                        if (fs.Read(seg, 0, segLen) < segLen) break;
                        if (currentPacket.Length + segLen <= 4 * 1024 * 1024)
                            currentPacket.Write(seg, 0, segLen);
                    }
                    if (segLen < 255)
                    {
                        packets.Add(currentPacket.ToArray());
                        currentPacket.SetLength(0);
                        if (packets.Count >= 3) break;
                    }
                }
            }

            foreach (var pkt in packets)
            {
                if (pkt.Length > 7 && pkt[0] == 3
                    && pkt[1] == (byte)'v' && pkt[2] == (byte)'o' && pkt[3] == (byte)'r'
                    && pkt[4] == (byte)'b' && pkt[5] == (byte)'i' && pkt[6] == (byte)'s')
                {
                    ParseVorbisCommentBlock(pkt, 7, pkt.Length - 7, "OggVorbis", preferZh, candidates);
                    break;
                }
                if (pkt.Length > 8 && Encoding.ASCII.GetString(pkt, 0, 8) == "OpusTags")
                {
                    ParseVorbisCommentBlock(pkt, 8, pkt.Length - 8, "OpusTags", preferZh, candidates);
                    break;
                }
            }
        }

        private static void ParseVorbisCommentBlock(byte[] buf, int offset, int length, string sourcePrefix, bool preferZh, List<LyricCandidate> candidates)
        {
            int end = Math.Min(buf.Length, offset + length);
            int p = offset;
            if (p + 4 > end) return;

            uint vendorLen = ReadUInt32LE(buf, p);
            p += 4;
            if (vendorLen > (uint)(end - p)) return;
            p += (int)vendorLen;

            if (p + 4 > end) return;
            uint count = ReadUInt32LE(buf, p);
            p += 4;

            for (uint i = 0; i < count && p + 4 <= end; i++)
            {
                uint itemLen = ReadUInt32LE(buf, p);
                p += 4;
                if (itemLen > (uint)(end - p)) break;

                string entry = Encoding.UTF8.GetString(buf, p, (int)itemLen);
                p += (int)itemLen;

                int eq = entry.IndexOf('=');
                if (eq <= 0) continue;
                string key = entry.Substring(0, eq).Trim();
                string val = entry.Substring(eq + 1).Trim('\0', '\r', '\n', ' ');
                if (IsLyricMetadataKey(key) && !string.IsNullOrWhiteSpace(val))
                {
                    AddTextLyricCandidate(val, key, sourcePrefix + ":" + key, preferZh, candidates);
                }
            }
        }

        private static void CollectMp4Lyrics(string filePath, bool preferZh, List<LyricCandidate> candidates)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!TryFindMp4ChildBox(fs, 0, fs.Length, "moov", out long moovData, out long moovEnd))
                return;

            long ilstData = -1, ilstEnd = -1;
            if (TryFindMp4ChildBox(fs, moovData, moovEnd, "udta", out long udtaData, out long udtaEnd)
                && TryFindMp4ChildBox(fs, udtaData, udtaEnd, "meta", out long metaData, out long metaEnd)
                && metaData + 4 < metaEnd
                && TryFindMp4ChildBox(fs, metaData + 4, metaEnd, "ilst", out ilstData, out ilstEnd))
            {
                // Found standard moov/udta/meta/ilst
            }
            else if (TryFindMp4ChildBox(fs, moovData, moovEnd, "meta", out long directMeta, out long directMetaEnd)
                && directMeta + 4 < directMetaEnd)
            {
                TryFindMp4ChildBox(fs, directMeta + 4, directMetaEnd, "ilst", out ilstData, out ilstEnd);
            }

            if (ilstData < 0 || ilstEnd <= ilstData) return;

            long pos = ilstData;
            int guard = 0;
            byte[] hdr = new byte[8];
            while (pos + 8 <= ilstEnd && guard++ < 256)
            {
                if (!ReadMp4BoxHeader(fs, pos, ilstEnd, hdr, out long boxEnd, out long dataOffset, out string boxName))
                    break;

                if (boxName == "\u00A9lyr" && TryFindMp4ChildBox(fs, dataOffset, boxEnd, "data", out long payloadStart, out long payloadEnd))
                {
                    if (payloadStart + 8 < payloadEnd && payloadEnd - (payloadStart + 8) <= 2 * 1024 * 1024)
                    {
                        fs.Seek(payloadStart, SeekOrigin.Begin);
                        byte[] typeHdr = new byte[8];
                        if (fs.Read(typeHdr, 0, 8) == 8)
                        {
                            int dataType = (typeHdr[0] << 24) | (typeHdr[1] << 16) | (typeHdr[2] << 8) | typeHdr[3];
                            int textLen = (int)(payloadEnd - (payloadStart + 8));
                            byte[] raw = new byte[textLen];
                            int read = fs.Read(raw, 0, textLen);
                            string text = dataType == 2
                                ? Encoding.BigEndianUnicode.GetString(raw, 0, read)
                                : Encoding.UTF8.GetString(raw, 0, read);

                            if (!string.IsNullOrWhiteSpace(text))
                                AddTextLyricCandidate(text.Trim('\0', '\r', '\n', ' '), "mp4-lyrics", "MP4:©lyr", preferZh, candidates);
                        }
                    }
                }

                pos = boxEnd;
            }
        }

        private static bool TryFindMp4ChildBox(FileStream fs, long start, long limit, string targetBox, out long dataOffset, out long boxEnd)
        {
            dataOffset = 0;
            boxEnd = 0;
            long pos = start;
            int guard = 0;
            byte[] hdr = new byte[8];
            while (pos + 8 <= limit && guard++ < 256)
            {
                if (!ReadMp4BoxHeader(fs, pos, limit, hdr, out long nextEnd, out long payloadStart, out string boxName))
                    break;
                if (boxName == targetBox)
                {
                    dataOffset = payloadStart;
                    boxEnd = nextEnd;
                    return true;
                }
                pos = nextEnd;
            }
            return false;
        }

        private static bool ReadMp4BoxHeader(FileStream fs, long pos, long limit, byte[] hdr, out long boxEnd, out long dataOffset, out string boxName)
        {
            boxEnd = limit;
            dataOffset = pos + 8;
            boxName = "";
            fs.Seek(pos, SeekOrigin.Begin);
            if (fs.Read(hdr, 0, 8) < 8) return false;

            uint size32 = ((uint)hdr[0] << 24) | ((uint)hdr[1] << 16) | ((uint)hdr[2] << 8) | hdr[3];
            boxName = Encoding.Latin1.GetString(hdr, 4, 4);

            long size = size32;
            if (size32 == 1)
            {
                byte[] ext = new byte[8];
                if (fs.Read(ext, 0, 8) < 8) return false;
                ulong size64 = ((ulong)ext[0] << 56) | ((ulong)ext[1] << 48) | ((ulong)ext[2] << 40) | ((ulong)ext[3] << 32)
                             | ((ulong)ext[4] << 24) | ((ulong)ext[5] << 16) | ((ulong)ext[6] << 8) | ext[7];
                if (size64 < 16 || size64 > (ulong)(limit - pos)) return false;
                size = (long)size64;
                dataOffset = pos + 16;
            }
            else if (size32 == 0)
            {
                size = limit - pos;
            }
            else if (size32 < 8)
            {
                return false;
            }

            boxEnd = Math.Min(limit, pos + size);
            return boxEnd > dataOffset || boxEnd > pos;
        }

        private static void CollectApeV2Lyrics(string filePath, bool preferZh, List<LyricCandidate> candidates)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 32) return;

            long[] candidateFooterOffsets = fs.Length >= 160
                ? new[] { fs.Length - 32, fs.Length - 160 }
                : new[] { fs.Length - 32 };

            byte[] footer = new byte[32];
            long footerPos = -1;
            foreach (long off in candidateFooterOffsets)
            {
                if (off < 0) continue;
                fs.Seek(off, SeekOrigin.Begin);
                if (fs.Read(footer, 0, 32) == 32 && Encoding.ASCII.GetString(footer, 0, 8) == "APETAGEX")
                {
                    footerPos = off;
                    break;
                }
            }
            if (footerPos < 0) return;

            uint tagSize = ReadUInt32LE(footer, 12);
            uint itemCount = ReadUInt32LE(footer, 16);
            if (tagSize <= 32 || tagSize > 4 * 1024 * 1024 || itemCount == 0 || itemCount > 1024) return;

            long itemsStart = footerPos + 32 - tagSize;
            long itemsSize = tagSize - 32;
            if (itemsStart < 0 || itemsSize <= 0) return;

            fs.Seek(itemsStart, SeekOrigin.Begin);
            byte[] buf = new byte[itemsSize];
            int read = fs.Read(buf, 0, buf.Length);
            int p = 0;

            for (uint i = 0; i < itemCount && p + 8 <= read; i++)
            {
                uint valSize = ReadUInt32LE(buf, p);
                uint flags = ReadUInt32LE(buf, p + 4);
                p += 8;

                int keyEnd = Array.IndexOf<byte>(buf, 0, p);
                if (keyEnd < 0 || keyEnd >= read) break;

                string key = Encoding.ASCII.GetString(buf, p, keyEnd - p);
                p = keyEnd + 1;
                if (valSize > (uint)(read - p)) break;

                uint itemType = (flags >> 1) & 0x03;
                if (itemType == 0 && IsLyricMetadataKey(key))
                {
                    string val = Encoding.UTF8.GetString(buf, p, (int)valSize).Trim('\0', '\r', '\n', ' ');
                    if (!string.IsNullOrWhiteSpace(val))
                        AddTextLyricCandidate(val, key, "APEv2:" + key, preferZh, candidates);
                }

                p += (int)valSize;
            }
        }

        private static uint ReadUInt32LE(byte[] buf, int offset)
        {
            return (uint)buf[offset]
                | ((uint)buf[offset + 1] << 8)
                | ((uint)buf[offset + 2] << 16)
                | ((uint)buf[offset + 3] << 24);
        }

        private static int FindId3NullTerminator(byte[] buf, int start, int end, byte encoding)
        {
            if (encoding == 1 || encoding == 2)
            {
                for (int i = start; i + 1 < end; i += 2)
                {
                    if (buf[i] == 0 && buf[i + 1] == 0) return i;
                }
                return -1;
            }
            for (int i = start; i < end; i++)
            {
                if (buf[i] == 0) return i;
            }
            return -1;
        }

        private static int SkipId3NullTerminated(byte[] buf, int start, int end, byte encoding)
        {
            int term = FindId3NullTerminator(buf, start, end, encoding);
            if (term < 0) return end;
            return Math.Min(end, term + ((encoding == 1 || encoding == 2) ? 2 : 1));
        }

        private static string DecodeId3String(byte[] buf, int offset, int len, byte encoding)
        {
            if (len <= 0) return "";
            switch (encoding)
            {
                case 1:
                    if (len >= 2 && buf[offset] == 0xFE && buf[offset + 1] == 0xFF)
                        return Encoding.BigEndianUnicode.GetString(buf, offset + 2, len - 2);
                    if (len >= 2 && buf[offset] == 0xFF && buf[offset + 1] == 0xFE)
                        return Encoding.Unicode.GetString(buf, offset + 2, len - 2);
                    return Encoding.Unicode.GetString(buf, offset, len);
                case 2:
                    return Encoding.BigEndianUnicode.GetString(buf, offset, len);
                case 3:
                    return Encoding.UTF8.GetString(buf, offset, len);
                default:
                    try
                    {
                        var strictUtf8 = new UTF8Encoding(false, true);
                        return strictUtf8.GetString(buf, offset, len);
                    }
                    catch
                    {
                        return Encoding.Latin1.GetString(buf, offset, len);
                    }
            }
        }

        public (LyricLine? current, LyricLine? next) GetLyricsAt(TimeSpan position)
        {
            if (CurrentLyrics.Count == 0) return (null, null);

            for (int i = CurrentLyrics.Count - 1; i >= 0; i--)
            {
                if (position >= CurrentLyrics[i].Time)
                {
                    var current = CurrentLyrics[i];
                    LyricLine? next = (i + 1 < CurrentLyrics.Count) ? CurrentLyrics[i + 1] : null;
                    return (current, next);
                }
            }

            return (null, CurrentLyrics.FirstOrDefault());
        }

        public int GetCurrentLyricIndex(TimeSpan position)
        {
            if (CurrentLyrics.Count == 0) return -1;

            for (int i = CurrentLyrics.Count - 1; i >= 0; i--)
            {
                if (position >= CurrentLyrics[i].Time)
                {
                    return i;
                }
            }

            return 0;
        }
    }
}
