using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace OBSMusicWidget
{
    internal static class Program
    {
        private const int DefaultPort = 4123;
        private const int MaxThumbnailBytes = 5 * 1024 * 1024;
        private const int IdleTrimDelayMs = 30000;

        [DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLengthW(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private const uint ProcessQueryLimitedInformation = 0x1000;

        private struct FallbackTrack
        {
            public string Artist;
            public string Title;
            public string Source;
            public int Priority;
        }

        private static readonly object MediaLock = new object();
        private static GlobalSystemMediaTransportControlsSessionManager _sessionManager;

        private static string _cachedTrackKey = "";
        private static long _trackChangedTicks;
        private static byte[] _cachedCoverBytes;
        private static string _cachedCoverContentType = "image/jpeg";
        private static string _cachedCoverId = "";

        private static long _lastRequestTicks = DateTime.UtcNow.Ticks;
        private static int _trimmedSinceLastRequest;

        private static string _rootDir;
        private static int _port = DefaultPort;

        private static void Main(string[] args)
        {
            ResolveConfig(args);

            bool createdNew;
            using (var mutex = new Mutex(true, "Local\\OBSMusicWidgetServer_" + _port, out createdNew))
            {
                if (!createdNew)
                {
                    return;
                }

                InitializeSessionManager();

                var listener = new TcpListener(IPAddress.Loopback, _port);
                try
                {
                    listener.Start();
                }
                catch
                {
                    return;
                }

                // Periodically trim working set when OBS is closed and no requests arrive
                using (var idleTimer = new Timer(IdleTrimCallback, null, 5000, 15000))
                {
                    TrimMemory();

                    while (true)
                    {
                        try
                        {
                            TcpClient client = listener.AcceptTcpClient();
                            ThreadPool.QueueUserWorkItem(HandleClient, client);
                        }
                        catch
                        {
                            Thread.Sleep(250);
                        }
                    }
                }
            }
        }

        private static void ResolveConfig(string[] args)
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            _rootDir = exeDir;

            DirectoryInfo searchDir = new DirectoryInfo(exeDir);
            for (int depth = 0; depth < 4 && searchDir != null; depth++)
            {
                if (File.Exists(Path.Combine(searchDir.FullName, "index.html")))
                {
                    _rootDir = searchDir.FullName;
                    break;
                }
                searchDir = searchDir.Parent;
            }

            if (args != null && args.Length >= 1 && !string.IsNullOrWhiteSpace(args[0]))
            {
                string candidate = Path.GetFullPath(args[0].TrimEnd('\\', '/'));
                if (Directory.Exists(candidate))
                {
                    _rootDir = candidate;
                }
            }

            _rootDir = Path.GetFullPath(_rootDir);

            bool portSpecified = false;
            if (args != null && args.Length >= 2)
            {
                int parsedPort;
                if (int.TryParse(args[1], out parsedPort) && parsedPort >= 1024 && parsedPort <= 65535)
                {
                    _port = parsedPort;
                    portSpecified = true;
                }
            }

            if (!portSpecified)
            {
                int configPort = TryReadPortFromConfigJs(Path.Combine(_rootDir, "config.js"));
                if (configPort >= 1024 && configPort <= 65535)
                {
                    _port = configPort;
                }
            }
        }

        private static int TryReadPortFromConfigJs(string configPath)
        {
            try
            {
                if (!File.Exists(configPath))
                {
                    return 0;
                }

                string text = File.ReadAllText(configPath, Encoding.UTF8);
                int keyIdx = text.IndexOf("serverUrl", StringComparison.Ordinal);
                if (keyIdx < 0)
                {
                    return 0;
                }

                int httpIdx = text.IndexOf("http", keyIdx, StringComparison.OrdinalIgnoreCase);
                if (httpIdx < 0)
                {
                    return 0;
                }

                int endIdx = text.IndexOfAny(new[] { '"', '\'', ' ', '\r', '\n', ',' }, httpIdx);
                string urlStr = endIdx > httpIdx ? text.Substring(httpIdx, endIdx - httpIdx) : text.Substring(httpIdx);
                Uri uri;
                if (Uri.TryCreate(urlStr, UriKind.Absolute, out uri))
                {
                    return uri.Port;
                }
            }
            catch
            {
            }

            return 0;
        }

        private static void InitializeSessionManager()
        {
            try
            {
                _sessionManager = AwaitOp(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
            }
            catch
            {
                _sessionManager = null;
            }
        }

        private static void IdleTrimCallback(object state)
        {
            long elapsedMs = (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastRequestTicks)) / TimeSpan.TicksPerMillisecond;
            if (elapsedMs >= IdleTrimDelayMs && Interlocked.Exchange(ref _trimmedSinceLastRequest, 1) == 0)
            {
                TrimMemory();
            }
        }

        private static void TrimMemory()
        {
            try
            {
                GC.Collect(2, GCCollectionMode.Optimized, false);
                SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
            }
            catch
            {
            }
        }

        private static T AwaitOp<T>(IAsyncOperation<T> op)
        {
            if (op.Status == AsyncStatus.Started)
            {
                using (var ev = new ManualResetEventSlim(false))
                {
                    op.Completed = (info, status) => ev.Set();
                    ev.Wait();
                }
            }
            return op.GetResults();
        }

        private static void HandleClient(object state)
        {
            Interlocked.Exchange(ref _lastRequestTicks, DateTime.UtcNow.Ticks);
            Interlocked.Exchange(ref _trimmedSinceLastRequest, 0);

            using (var client = (TcpClient)state)
            {
                try
                {
                    client.ReceiveTimeout = 3000;
                    client.SendTimeout = 3000;

                    using (NetworkStream stream = client.GetStream())
                    using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true))
                    {
                        string requestLine = reader.ReadLine();
                        if (string.IsNullOrEmpty(requestLine))
                        {
                            return;
                        }

                        // Drain HTTP headers
                        string line;
                        int headerLines = 0;
                        while (!string.IsNullOrEmpty(line = reader.ReadLine()) && headerLines < 64)
                        {
                            headerLines++;
                        }

                        string[] parts = requestLine.Split(' ');
                        if (parts.Length < 2)
                        {
                            WriteResponse(stream, "400 Bad Request", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Bad Request"), false);
                            return;
                        }

                        string method = parts[0].ToUpperInvariant();
                        string rawTarget = parts[1];

                        if (method == "OPTIONS")
                        {
                            WriteResponse(stream, "204 No Content", "text/plain", new byte[0], true);
                            return;
                        }

                        if (method != "GET" && method != "HEAD")
                        {
                            WriteResponse(stream, "405 Method Not Allowed", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Method Not Allowed"), false);
                            return;
                        }

                        bool isHead = (method == "HEAD");
                        int queryIndex = rawTarget.IndexOf('?');
                        string path = queryIndex >= 0 ? rawTarget.Substring(0, queryIndex) : rawTarget;

                        if (path == "/api/now-playing")
                        {
                            byte[] json = Encoding.UTF8.GetBytes(GetNowPlayingJson());
                            WriteResponse(stream, "200 OK", "application/json; charset=utf-8", json, isHead);
                            return;
                        }

                        if (path == "/api/cover")
                        {
                            byte[] coverBytes;
                            string contentType;
                            lock (MediaLock)
                            {
                                coverBytes = _cachedCoverBytes;
                                contentType = _cachedCoverContentType;
                            }

                            if (coverBytes != null && coverBytes.Length > 0)
                            {
                                WriteResponse(stream, "200 OK", contentType, coverBytes, isHead);
                            }
                            else
                            {
                                WriteResponse(stream, "404 Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("No cover available"), isHead);
                            }
                            return;
                        }

                        if (path == "/api/health")
                        {
                            byte[] ok = Encoding.UTF8.GetBytes("{\"ok\":true}");
                            WriteResponse(stream, "200 OK", "application/json; charset=utf-8", ok, isHead);
                            return;
                        }

                        ServeStaticFile(stream, path, isHead);
                    }
                }
                catch
                {
                }
            }
        }

        private static string GetNowPlayingJson()
        {
            lock (MediaLock)
            {
                // Layer 1: Native Windows Media Session (GSMTC) — provides metadata + native cover art
                string gsmtcJson = TryGetGsmtcNowPlayingJson();
                if (gsmtcJson != null)
                {
                    return gsmtcJson;
                }

                // Layer 2: Lightweight Win32 window-title fallback (for Windows builds without NPSMSvc or players with media overlay disabled)
                FallbackTrack fallback;
                if (TryGetWindowFallbackTrack(out fallback))
                {
                    ClearCoverCache();
                    return BuildNowPlayingJson(fallback.Title, fallback.Artist, "", "Playing", fallback.Source, false, "");
                }

                ClearCoverCache();
                return "{\"active\":false}";
            }
        }

        private static string TryGetGsmtcNowPlayingJson()
        {
            try
            {
                if (_sessionManager == null)
                {
                    InitializeSessionManager();
                }

                if (_sessionManager == null)
                {
                    return null;
                }

                GlobalSystemMediaTransportControlsSession session = SelectBestSession(_sessionManager);
                if (session == null)
                {
                    return null;
                }

                GlobalSystemMediaTransportControlsSessionMediaProperties props = AwaitOp(session.TryGetMediaPropertiesAsync());
                if (props == null)
                {
                    return null;
                }

                string title = (props.Title ?? "").Trim();
                string artist = (props.Artist ?? "").Trim();
                string album = (props.AlbumTitle ?? "").Trim();

                if (title.Length == 0 && artist.Length == 0)
                {
                    return null;
                }

                string status = "Unknown";
                try
                {
                    GlobalSystemMediaTransportControlsSessionPlaybackInfo playback = session.GetPlaybackInfo();
                    if (playback != null)
                    {
                        status = playback.PlaybackStatus.ToString();
                    }
                }
                catch
                {
                }

                string appId = session.SourceAppUserModelId ?? "";
                string trackKey = artist + "\n" + title + "\n" + album;
                bool trackChanged = (trackKey != _cachedTrackKey);

                if (trackChanged)
                {
                    _cachedTrackKey = trackKey;
                    _trackChangedTicks = DateTime.UtcNow.Ticks;
                    _cachedCoverBytes = null;
                    _cachedCoverId = "";
                    _cachedCoverContentType = "image/jpeg";
                }

                long msSinceTrackChange = (DateTime.UtcNow.Ticks - _trackChangedTicks) / TimeSpan.TicksPerMillisecond;
                bool shouldReadThumbnail = trackChanged || _cachedCoverBytes == null || msSinceTrackChange < 4000;

                // Read thumbnail on track change, or re-check briefly in case the player updates artwork slightly after title
                if (props.Thumbnail != null && shouldReadThumbnail)
                {
                    string ct;
                    byte[] bytes = ReadThumbnailBytes(props.Thumbnail, out ct);
                    if (bytes != null && bytes.Length > 0)
                    {
                        string newCoverId = ComputeFnv1aHex(bytes);
                        if (newCoverId != _cachedCoverId)
                        {
                            _cachedCoverBytes = bytes;
                            _cachedCoverContentType = ct;
                            _cachedCoverId = newCoverId;
                        }
                    }
                }

                bool hasCover = (_cachedCoverBytes != null && _cachedCoverBytes.Length > 0);
                return BuildNowPlayingJson(title, artist, album, status, appId, hasCover, _cachedCoverId);
            }
            catch
            {
                _sessionManager = null;
                return null;
            }
        }

        private static string BuildNowPlayingJson(string title, string artist, string album, string status, string source, bool hasCover, string coverId)
        {
            var sb = new StringBuilder(256);
            sb.Append("{\"active\":true,\"track_name\":\"");
            AppendEscapedJson(sb, title);
            sb.Append("\",\"artist_name\":\"");
            AppendEscapedJson(sb, artist);
            sb.Append("\",\"release_name\":\"");
            AppendEscapedJson(sb, album);
            sb.Append("\",\"status\":\"");
            AppendEscapedJson(sb, status);
            sb.Append("\",\"source\":\"");
            AppendEscapedJson(sb, source);
            sb.Append("\",\"has_cover\":");
            sb.Append(hasCover ? "true" : "false");
            sb.Append(",\"cover_id\":\"");
            AppendEscapedJson(sb, coverId);
            sb.Append("\"}");
            return sb.ToString();
        }

        private static bool TryGetWindowFallbackTrack(out FallbackTrack best)
        {
            FallbackTrack found = new FallbackTrack { Priority = int.MaxValue };
            bool hasFound = false;

            var pidCache = new Dictionary<uint, string>(16);
            var titleBuf = new StringBuilder(256);
            var pathBuf = new StringBuilder(260);

            EnumWindows((hWnd, lParam) =>
            {
                int len = GetWindowTextLengthW(hWnd);
                if (len <= 2 || len > 512)
                {
                    return true;
                }

                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == 0)
                {
                    return true;
                }

                string procName;
                if (!pidCache.TryGetValue(pid, out procName))
                {
                    procName = GetProcessExeName(pid, pathBuf);
                    pidCache[pid] = procName;
                }

                if (string.IsNullOrEmpty(procName))
                {
                    return true;
                }

                bool isSpotify = (procName == "spotify.exe");
                if (!isSpotify && !IsWindowVisible(hWnd))
                {
                    return true;
                }

                if (titleBuf.Capacity < len + 1)
                {
                    titleBuf.Capacity = len + 1;
                }
                titleBuf.Length = 0;
                if (GetWindowTextW(hWnd, titleBuf, titleBuf.Capacity) <= 0)
                {
                    return true;
                }

                string rawTitle = titleBuf.ToString().Trim();
                FallbackTrack candidate;
                if (TryParsePlayerWindowTitle(procName, rawTitle, out candidate))
                {
                    if (!hasFound || candidate.Priority < found.Priority)
                    {
                        found = candidate;
                        hasFound = true;
                        if (found.Priority == 1)
                        {
                            return false; // Top priority (dedicated desktop player) found
                        }
                    }
                }

                return true;
            }, IntPtr.Zero);

            best = found;
            return hasFound;
        }

        private static string GetProcessExeName(uint pid, StringBuilder pathBuf)
        {
            IntPtr hProc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (hProc == IntPtr.Zero)
            {
                return "";
            }

            try
            {
                uint size = (uint)pathBuf.Capacity;
                pathBuf.Length = 0;
                if (!QueryFullProcessImageNameW(hProc, 0, pathBuf, ref size) || size == 0)
                {
                    return "";
                }

                string full = pathBuf.ToString(0, (int)size);
                int slash = full.LastIndexOf('\\');
                string fileName = slash >= 0 ? full.Substring(slash + 1) : full;
                return fileName.ToLowerInvariant();
            }
            catch
            {
                return "";
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        private static bool TryParsePlayerWindowTitle(string procName, string rawTitle, out FallbackTrack track)
        {
            track = default(FallbackTrack);
            if (string.IsNullOrEmpty(rawTitle))
            {
                return false;
            }

            // Priority 1: Dedicated desktop music players
            if (procName == "spotify.exe")
            {
                if (rawTitle.Equals("Spotify", StringComparison.OrdinalIgnoreCase) ||
                    rawTitle.Equals("Spotify Free", StringComparison.OrdinalIgnoreCase) ||
                    rawTitle.Equals("Spotify Premium", StringComparison.OrdinalIgnoreCase) ||
                    rawTitle.Equals("Advertisement", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                string artist, title;
                if (SplitFirst(rawTitle, " - ", out artist, out title))
                {
                    track = new FallbackTrack { Artist = artist, Title = title, Source = procName, Priority = 1 };
                    return true;
                }
                return false;
            }

            if (procName == "tidal.exe")
            {
                if (rawTitle.Equals("TIDAL", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                string title, artist;
                if (SplitFirst(rawTitle, " - ", out title, out artist))
                {
                    track = new FallbackTrack { Artist = artist, Title = title, Source = procName, Priority = 1 };
                    return true;
                }
                return false;
            }

            if (procName == "vlc.exe")
            {
                string trimmed = StripSuffixIgnoreCase(rawTitle, " - VLC media player");
                if (trimmed == rawTitle) trimmed = StripSuffixIgnoreCase(rawTitle, " - Reproductor multimedia VLC");
                if (trimmed != rawTitle && trimmed.Length > 0)
                {
                    string artist, title;
                    if (SplitFirst(trimmed, " - ", out artist, out title))
                    {
                        track = new FallbackTrack { Artist = artist, Title = title, Source = procName, Priority = 1 };
                    }
                    else
                    {
                        track = new FallbackTrack { Artist = "VLC", Title = trimmed, Source = procName, Priority = 1 };
                    }
                    return true;
                }
                return false;
            }

            if (procName == "foobar2000.exe" || procName == "musicbee.exe" || procName == "aimp.exe")
            {
                string trimmed = StripSuffixIgnoreCase(rawTitle, " [foobar2000]");
                trimmed = StripSuffixIgnoreCase(trimmed, " - MusicBee");
                trimmed = StripSuffixIgnoreCase(trimmed, " - AIMP");
                string artist, title;
                if (SplitFirst(trimmed, " - ", out artist, out title))
                {
                    track = new FallbackTrack { Artist = artist, Title = title, Source = procName, Priority = 1 };
                    return true;
                }
                return false;
            }

            // Priority 2: Web browsers running recognized music services
            if (IsBrowserProcess(procName))
            {
                string tabTitle = StripBrowserSuffix(rawTitle);
                if (string.IsNullOrEmpty(tabTitle))
                {
                    return false;
                }

                // Spotify Web Player: "Track • Artist"
                string webTrack, webArtist;
                if (SplitFirst(tabTitle, " \u2022 ", out webTrack, out webArtist))
                {
                    if (!webTrack.Equals("Spotify", StringComparison.OrdinalIgnoreCase) &&
                        !webArtist.StartsWith("Spotify", StringComparison.OrdinalIgnoreCase))
                    {
                        track = new FallbackTrack { Artist = webArtist, Title = webTrack, Source = procName, Priority = 2 };
                        return true;
                    }
                }

                // YouTube Music: "Title - YouTube Music" or "Artist - Title - YouTube Music"
                string ytm = StripSuffixIgnoreCase(tabTitle, " - YouTube Music");
                if (ytm != tabTitle && ytm.Length > 0)
                {
                    string artist, title;
                    if (SplitFirst(ytm, " - ", out artist, out title))
                    {
                        track = new FallbackTrack { Artist = artist, Title = title, Source = procName, Priority = 2 };
                    }
                    else
                    {
                        track = new FallbackTrack { Artist = "YouTube Music", Title = ytm, Source = procName, Priority = 2 };
                    }
                    return true;
                }

                // SoundCloud: "▶ Track by Artist | Listen online for free on SoundCloud"
                string sc = StripSuffixIgnoreCase(tabTitle, " | Listen online for free on SoundCloud");
                if (sc == tabTitle) sc = StripSuffixIgnoreCase(tabTitle, " on SoundCloud");
                if (sc == tabTitle) sc = StripSuffixIgnoreCase(tabTitle, " - SoundCloud");
                if (sc != tabTitle && sc.Length > 0)
                {
                    if (sc.StartsWith("\u25B6 ")) sc = sc.Substring(2).Trim();
                    string title, artist;
                    if (SplitFirst(sc, " by ", out title, out artist))
                    {
                        track = new FallbackTrack { Artist = artist, Title = title, Source = procName, Priority = 2 };
                        return true;
                    }
                }

                // Deezer: "Track - Artist - Deezer"
                string dz = StripSuffixIgnoreCase(tabTitle, " - Deezer");
                if (dz != tabTitle && dz.Length > 0)
                {
                    string title, artist;
                    if (SplitFirst(dz, " - ", out title, out artist))
                    {
                        track = new FallbackTrack { Artist = artist, Title = title, Source = procName, Priority = 2 };
                        return true;
                    }
                }

                // Apple Music Web: "Track - Artist - Apple Music" or "Track by Artist on Apple Music"
                string am = StripSuffixIgnoreCase(tabTitle, " - Apple Music");
                if (am == tabTitle) am = StripSuffixIgnoreCase(tabTitle, " on Apple Music");
                if (am != tabTitle && am.Length > 0)
                {
                    string left, right;
                    if (SplitFirst(am, " by ", out left, out right) || SplitFirst(am, " - ", out left, out right))
                    {
                        track = new FallbackTrack { Artist = right, Title = left, Source = procName, Priority = 2 };
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsBrowserProcess(string procName)
        {
            return procName == "chrome.exe" ||
                   procName == "msedge.exe" ||
                   procName == "brave.exe" ||
                   procName == "opera.exe" ||
                   procName == "firefox.exe" ||
                   procName == "vivaldi.exe" ||
                   procName == "arc.exe" ||
                   procName == "zen.exe";
        }

        private static string StripBrowserSuffix(string title)
        {
            string[] suffixes =
            {
                " - Brave",
                " - Google Chrome",
                " - Microsoft\u200B Edge",
                " - Microsoft Edge",
                " - Opera GX",
                " - Opera",
                " - Mozilla Firefox",
                " - Vivaldi",
                " - Arc",
                " - Zen Browser"
            };

            for (int i = 0; i < suffixes.Length; i++)
            {
                string stripped = StripSuffixIgnoreCase(title, suffixes[i]);
                if (stripped != title)
                {
                    return stripped;
                }
            }

            return title;
        }

        private static string StripSuffixIgnoreCase(string value, string suffix)
        {
            if (value.Length > suffix.Length && value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return value.Substring(0, value.Length - suffix.Length).Trim();
            }
            return value;
        }

        private static bool SplitFirst(string value, string separator, out string left, out string right)
        {
            int idx = value.IndexOf(separator, StringComparison.Ordinal);
            if (idx > 0 && idx + separator.Length < value.Length)
            {
                left = value.Substring(0, idx).Trim();
                right = value.Substring(idx + separator.Length).Trim();
                return left.Length > 0 && right.Length > 0;
            }

            left = "";
            right = "";
            return false;
        }

        private static GlobalSystemMediaTransportControlsSession SelectBestSession(GlobalSystemMediaTransportControlsSessionManager manager)
        {
            GlobalSystemMediaTransportControlsSession current = null;
            try
            {
                current = manager.GetCurrentSession();
                if (current != null && IsPlaying(current))
                {
                    return current;
                }
            }
            catch
            {
            }

            IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions = null;
            try
            {
                sessions = manager.GetSessions();
            }
            catch
            {
            }

            if (sessions != null)
            {
                for (int i = 0; i < sessions.Count; i++)
                {
                    GlobalSystemMediaTransportControlsSession s = sessions[i];
                    if (s != null && IsPlaying(s))
                    {
                        return s;
                    }
                }
            }

            if (current != null)
            {
                return current;
            }

            if (sessions != null && sessions.Count > 0)
            {
                return sessions[0];
            }

            return null;
        }

        private static bool IsPlaying(GlobalSystemMediaTransportControlsSession session)
        {
            try
            {
                GlobalSystemMediaTransportControlsSessionPlaybackInfo info = session.GetPlaybackInfo();
                return info != null && info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            }
            catch
            {
                return false;
            }
        }

        private static byte[] ReadThumbnailBytes(IRandomAccessStreamReference thumbRef, out string contentType)
        {
            contentType = "image/jpeg";
            if (thumbRef == null)
            {
                return null;
            }

            try
            {
                using (IRandomAccessStreamWithContentType stream = AwaitOp(thumbRef.OpenReadAsync()))
                {
                    if (stream == null || stream.Size == 0)
                    {
                        return null;
                    }

                    if (!string.IsNullOrEmpty(stream.ContentType))
                    {
                        contentType = stream.ContentType;
                    }

                    uint size = (uint)Math.Min(stream.Size, (ulong)MaxThumbnailBytes);
                    using (var reader = new DataReader(stream))
                    {
                        uint loaded = AwaitOp<uint>(reader.LoadAsync(size));
                        if (loaded == 0)
                        {
                            return null;
                        }

                        byte[] bytes = new byte[loaded];
                        reader.ReadBytes(bytes);

                        // Detect PNG signature if Windows reported generic content type
                        if (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                        {
                            contentType = "image/png";
                        }

                        return bytes;
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private static void ClearCoverCache()
        {
            _cachedTrackKey = "";
            _cachedCoverBytes = null;
            _cachedCoverId = "";
            _cachedCoverContentType = "image/jpeg";
        }

        private static string ComputeFnv1aHex(byte[] data)
        {
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= 1099511628211UL;
            }
            return hash.ToString("x16");
        }

        private static void ServeStaticFile(NetworkStream stream, string requestPath, bool isHead)
        {
            string relativePath;
            try
            {
                relativePath = Uri.UnescapeDataString(requestPath).TrimStart('/');
            }
            catch
            {
                WriteResponse(stream, "400 Bad Request", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Invalid path"), isHead);
                return;
            }

            if (string.IsNullOrEmpty(relativePath))
            {
                relativePath = "index.html";
            }

            // Block access to server source, runner scripts, git metadata, and internal binary directory
            string normalizedLower = relativePath.Replace('\\', '/').ToLowerInvariant();
            if (normalizedLower.StartsWith(".git") ||
                normalizedLower.StartsWith(".bin") ||
                normalizedLower.StartsWith("run widget") ||
                normalizedLower.EndsWith(".cs") ||
                normalizedLower.EndsWith(".bat") ||
                normalizedLower.EndsWith(".exe"))
            {
                WriteResponse(stream, "403 Forbidden", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Forbidden"), isHead);
                return;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(Path.Combine(_rootDir, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            }
            catch
            {
                WriteResponse(stream, "400 Bad Request", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Invalid path"), isHead);
                return;
            }

            string rootPrefix = _rootDir.EndsWith("\\") ? _rootDir : _rootDir + "\\";
            if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            {
                WriteResponse(stream, "404 Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not Found"), isHead);
                return;
            }

            byte[] content = File.ReadAllBytes(fullPath);
            string mimeType = GetMimeType(Path.GetExtension(fullPath));
            WriteResponse(stream, "200 OK", mimeType, content, isHead);
        }

        private static string GetMimeType(string ext)
        {
            switch ((ext ?? "").ToLowerInvariant())
            {
                case ".html": return "text/html; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".js": return "application/javascript; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".png": return "image/png";
                case ".webp": return "image/webp";
                case ".svg": return "image/svg+xml";
                case ".ico": return "image/x-icon";
                default: return "application/octet-stream";
            }
        }

        private static void WriteResponse(NetworkStream stream, string status, string contentType, byte[] body, bool isHead)
        {
            string header =
                "HTTP/1.1 " + status + "\r\n" +
                "Content-Type: " + contentType + "\r\n" +
                "Content-Length: " + body.Length + "\r\n" +
                "Access-Control-Allow-Origin: *\r\n" +
                "Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n" +
                "Cache-Control: no-store, no-cache, must-revalidate\r\n" +
                "Connection: close\r\n\r\n";

            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (!isHead && body.Length > 0)
            {
                stream.Write(body, 0, body.Length);
            }
            stream.Flush();
        }

        private static void AppendEscapedJson(StringBuilder sb, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.AppendFormat("\\u{0:x4}", (int)c);
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
        }
    }
}
