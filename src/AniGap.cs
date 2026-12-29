using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AniGap
{
    internal static class Program
    {
        private const string AniListEndpoint = "https://graphql.anilist.co";
        private const int CacheTtlMinutes = 15;
        private static readonly object StateLock = new object();
        private static readonly object CacheLock = new object();

        private static string AppDataDir;
        private static string StatePath;
        private static string CachePath;
        private static string WebDirOverride;
        private static bool ServerMode;
        private static long LastHeartbeatTicks = DateTime.UtcNow.Ticks;
        private static bool HadClient;
        private static bool ShutdownRequested;

        private static readonly Regex RecapRegex = new Regex(@"\b(recap|compilation|summary)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex StandaloneSkipRegex = new Regex(@"\b(season|part|vol\.?|volume|recap|compilation|summary)\b|[:\-]\s*the movie\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlTagRegex = new Regex(@"<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex MultiBlankRegex = new Regex(@"\n{3,}", RegexOptions.Compiled);

        private static JavaScriptSerializer NewJson()
        {
            var js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            return js;
        }

        [STAThread]
        private static int Main(string[] args)
        {
            ServicePointManager.DefaultConnectionLimit = 16;
            ServicePointManager.Expect100Continue = false;
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072 | (SecurityProtocolType)12288;
            }
            catch
            {
                try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; } catch { }
            }

            bool openBrowser = false;
            bool noOpen = false;
            bool selfTest = false;
            int requestedPort = 0;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--self-test") selfTest = true;
                else if (a == "--browser") openBrowser = true;
                else if (a == "--server") ServerMode = true;
                else if (a == "--no-open") noOpen = true;
                else if (a == "--port" && i + 1 < args.Length) int.TryParse(args[++i], out requestedPort);
                else if (a == "--web-dir" && i + 1 < args.Length) WebDirOverride = args[++i];
            }

            if (selfTest)
            {
                return RunSelfTests();
            }

            AppDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AniGap");
            try { Directory.CreateDirectory(AppDataDir); } catch { }
            StatePath = Path.Combine(AppDataDir, "state.json");
            CachePath = Path.Combine(AppDataDir, "cache.json");

            TcpListener listener = new TcpListener(IPAddress.Loopback, requestedPort);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            string url = string.Format("http://127.0.0.1:{0}/", port);

            if (ServerMode)
            {
                Console.WriteLine("AniGap v2 server listening at " + url);
                Console.WriteLine("Press Ctrl+C to stop.");
            }

            // Accept loop on background thread
            Task.Factory.StartNew(delegate { AcceptLoop(listener); }, TaskCreationOptions.LongRunning);

            if (!noOpen && !ServerMode)
            {
                LaunchAppWindow(url, openBrowser);
            }
            else if (!noOpen && ServerMode)
            {
                LaunchAppWindow(url, true);
            }

            if (ServerMode)
            {
                var mre = new ManualResetEvent(false);
                Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e)
                {
                    e.Cancel = true;
                    ShutdownRequested = true;
                    mre.Set();
                };
                while (!ShutdownRequested)
                {
                    Thread.Sleep(500);
                }
            }
            else
            {
                // Clean auto-exit once client closes (grace period avoids killing on reload).
                DateTime start = DateTime.UtcNow;
                while (!ShutdownRequested)
                {
                    Thread.Sleep(1000);
                    double idleSec = (DateTime.UtcNow - new DateTime(Interlocked.Read(ref LastHeartbeatTicks), DateTimeKind.Utc)).TotalSeconds;
                    if (HadClient && idleSec > 15.0)
                    {
                        break;
                    }
                    if (!HadClient && (DateTime.UtcNow - start).TotalSeconds > 120.0)
                    {
                        break;
                    }
                }
            }

            try { listener.Stop(); } catch { }
            return 0;
        }

        private static void LaunchAppWindow(string url, bool forceBrowser)
        {
            if (!forceBrowser)
            {
                string[] browserCandidates = new string[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe")
                };
                foreach (string exe in browserCandidates)
                {
                    if (File.Exists(exe))
                    {
                        try
                        {
                            var psi = new ProcessStartInfo
                            {
                                FileName = exe,
                                Arguments = string.Format("--app={0} --window-size=1220,840 --class=AniGap", url),
                                UseShellExecute = false
                            };
                            Process.Start(psi);
                            return;
                        }
                        catch { }
                    }
                }
            }

            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch { }
        }

        private static void AcceptLoop(TcpListener listener)
        {
            while (!ShutdownRequested)
            {
                TcpClient client = null;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch
                {
                    break;
                }
                TcpClient captured = client;
                ThreadPool.QueueUserWorkItem(delegate { HandleClient(captured); });
            }
        }

        private static void HandleClient(TcpClient client)
        {
            using (client)
            {
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 15000;
                NetworkStream stream = null;
                try
                {
                    stream = client.GetStream();
                    HttpRequestData req = ReadHttpRequest(stream);
                    if (req == null) return;

                    RouteRequest(req, stream);
                }
                catch
                {
                    // Ignore aborted sockets / keep-alive resets
                }
            }
        }

        private class HttpRequestData
        {
            public string Method;
            public string Path;
            public Dictionary<string, string> Query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string Body;
        }

        private static HttpRequestData ReadHttpRequest(NetworkStream stream)
        {
            byte[] headerBuf = new byte[65536];
            int total = 0;
            int headerEnd = -1;

            while (total < headerBuf.Length)
            {
                int read = stream.Read(headerBuf, total, headerBuf.Length - total);
                if (read <= 0) return null;
                total += read;
                headerEnd = FindHeaderEnd(headerBuf, total);
                if (headerEnd != -1) break;
            }
            if (headerEnd == -1) return null;

            string headerText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
            string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return null;

            string[] reqLine = lines[0].Split(' ');
            if (reqLine.Length < 2) return null;

            var data = new HttpRequestData();
            data.Method = reqLine[0].ToUpperInvariant();
            string rawTarget = reqLine[1];
            int qIdx = rawTarget.IndexOf('?');
            if (qIdx >= 0)
            {
                data.Path = rawTarget.Substring(0, qIdx);
                ParseQuery(rawTarget.Substring(qIdx + 1), data.Query);
            }
            else
            {
                data.Path = rawTarget;
            }

            int contentLength = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    string key = lines[i].Substring(0, colon).Trim();
                    string val = lines[i].Substring(colon + 1).Trim();
                    if (key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(val, out contentLength);
                    }
                }
            }

            int bodyStart = headerEnd + 4;
            int alreadyRead = total - bodyStart;
            if (contentLength > 0)
            {
                byte[] bodyBytes = new byte[contentLength];
                int copied = Math.Min(alreadyRead, contentLength);
                if (copied > 0) Array.Copy(headerBuf, bodyStart, bodyBytes, 0, copied);
                int offset = copied;
                while (offset < contentLength)
                {
                    int r = stream.Read(bodyBytes, offset, contentLength - offset);
                    if (r <= 0) break;
                    offset += r;
                }
                data.Body = Encoding.UTF8.GetString(bodyBytes, 0, offset);
            }
            else
            {
                data.Body = "";
            }

            return data;
        }

        private static int FindHeaderEnd(byte[] buf, int len)
        {
            for (int i = 0; i <= len - 4; i++)
            {
                if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                    return i;
            }
            return -1;
        }

        private static void ParseQuery(string qs, Dictionary<string, string> dict)
        {
            foreach (string part in qs.Split('&'))
            {
                if (string.IsNullOrEmpty(part)) continue;
                int eq = part.IndexOf('=');
                if (eq >= 0)
                {
                    string k = Uri.UnescapeDataString(part.Substring(0, eq).Replace('+', ' '));
                    string v = Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
                    dict[k] = v;
                }
                else
                {
                    dict[Uri.UnescapeDataString(part)] = "";
                }
            }
        }

        private static void WriteResponse(NetworkStream stream, int code, string reason, string contentType, byte[] body)
        {
            if (body == null) body = new byte[0];
            var sb = new StringBuilder();
            sb.AppendFormat("HTTP/1.1 {0} {1}\r\n", code, reason);
            sb.AppendFormat("Content-Type: {0}\r\n", contentType);
            sb.AppendFormat("Content-Length: {0}\r\n", body.Length);
            sb.Append("Cache-Control: no-store\r\n");
            sb.Append("Connection: close\r\n\r\n");
            byte[] header = Encoding.ASCII.GetBytes(sb.ToString());
            stream.Write(header, 0, header.Length);
            if (body.Length > 0) stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static void WriteJson(NetworkStream stream, int code, object obj)
        {
            string json = NewJson().Serialize(obj);
            string reason = code >= 400 ? "Error" : "OK";
            WriteResponse(stream, code, reason, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
        }

        private static byte[] LoadAsset(string fileName, string resourceName)
        {
            if (!string.IsNullOrEmpty(WebDirOverride))
            {
                string diskPath = Path.Combine(WebDirOverride, fileName);
                if (File.Exists(diskPath)) return File.ReadAllBytes(diskPath);
            }
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream s = asm.GetManifestResourceStream(resourceName))
            {
                if (s == null) return null;
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }

        private static void RouteRequest(HttpRequestData req, NetworkStream stream)
        {
            string p = req.Path;
            if (req.Method == "GET" && (p == "/" || p == "/index.html"))
            {
                HadClient = true;
                Interlocked.Exchange(ref LastHeartbeatTicks, DateTime.UtcNow.Ticks);
                byte[] b = LoadAsset("index.html", "AniGap.index.html");
                if (b == null) { WriteResponse(stream, 404, "Not Found", "text/plain", Encoding.UTF8.GetBytes("index.html missing")); return; }
                WriteResponse(stream, 200, "OK", "text/html; charset=utf-8", b);
                return;
            }
            if (req.Method == "GET" && p == "/styles.css")
            {
                byte[] b = LoadAsset("styles.css", "AniGap.styles.css");
                WriteResponse(stream, b == null ? 404 : 200, b == null ? "Not Found" : "OK", "text/css; charset=utf-8", b);
                return;
            }
            if (req.Method == "GET" && p == "/app.js")
            {
                byte[] b = LoadAsset("app.js", "AniGap.app.js");
                WriteResponse(stream, b == null ? 404 : 200, b == null ? "Not Found" : "OK", "application/javascript; charset=utf-8", b);
                return;
            }
            if (req.Method == "GET" && p == "/engine.js")
            {
                byte[] b = LoadAsset("engine.js", "AniGap.engine.js");
                WriteResponse(stream, b == null ? 404 : 200, b == null ? "Not Found" : "OK", "application/javascript; charset=utf-8", b);
                return;
            }
            if (req.Method == "GET" && p == "/favicon.ico")
            {
                byte[] b = LoadAsset("icon.ico", "AniGap.icon.ico");
                if (b == null) { WriteResponse(stream, 204, "No Content", "image/x-icon", null); return; }
                WriteResponse(stream, 200, "OK", "image/x-icon", b);
                return;
            }
            if (req.Method == "GET" && p == "/api/health")
            {
                WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true }, { "version", "2.0.0" } });
                return;
            }
            if (req.Method == "POST" && p == "/api/heartbeat")
            {
                HadClient = true;
                Interlocked.Exchange(ref LastHeartbeatTicks, DateTime.UtcNow.Ticks);
                WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }
            if (req.Method == "POST" && p == "/api/bye")
            {
                // Keep grace window in case it was just a refresh (F5).
                Interlocked.Exchange(ref LastHeartbeatTicks, DateTime.UtcNow.AddSeconds(-11).Ticks);
                WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            try
            {
                if (req.Method == "GET" && p == "/api/state")
                {
                    WriteJson(stream, 200, LoadState());
                    return;
                }
                if (req.Method == "POST" && p == "/api/settings")
                {
                    var body = ParseDict(req.Body);
                    var st = LoadState();
                    if (body.ContainsKey("titleLang")) st["titleLang"] = GetStr(body, "titleLang", "english");
                    if (body.ContainsKey("tagline")) st["tagline"] = GetStr(body, "tagline", "Love thy Latina");
                    if (body.ContainsKey("settings") && body["settings"] is Dictionary<string, object>)
                        st["settings"] = body["settings"];
                    SaveState(st);
                    WriteJson(stream, 200, st);
                    return;
                }
                if (req.Method == "POST" && p == "/api/presets")
                {
                    var body = ParseDict(req.Body);
                    string name = GetStr(body, "name", "").Trim();
                    if (string.IsNullOrEmpty(name)) { WriteJson(stream, 400, Err("Preset name required")); return; }
                    var st = LoadState();
                    var presets = GetListOfDicts(st, "presets");
                    presets.RemoveAll(delegate(Dictionary<string, object> x) { return GetStr(x, "name", "").Equals(name, StringComparison.OrdinalIgnoreCase); });
                    presets.Add(body);
                    st["presets"] = presets;
                    SaveState(st);
                    WriteJson(stream, 200, new Dictionary<string, object> { { "presets", presets } });
                    return;
                }
                if (req.Method == "DELETE" && p == "/api/presets")
                {
                    string name = req.Query.ContainsKey("name") ? req.Query["name"] : "";
                    var st = LoadState();
                    var presets = GetListOfDicts(st, "presets");
                    presets.RemoveAll(delegate(Dictionary<string, object> x) { return GetStr(x, "name", "").Equals(name, StringComparison.OrdinalIgnoreCase); });
                    st["presets"] = presets;
                    SaveState(st);
                    WriteJson(stream, 200, new Dictionary<string, object> { { "presets", presets } });
                    return;
                }
                if (req.Method == "POST" && p == "/api/hidden")
                {
                    var body = ParseDict(req.Body);
                    int id = GetInt(body, "id", 0);
                    string title = GetStr(body, "title", "");
                    var st = LoadState();
                    var hidden = GetListOfDicts(st, "hidden");
                    if (id > 0 && !hidden.Any(delegate(Dictionary<string, object> x) { return GetInt(x, "id", 0) == id; }))
                    {
                        hidden.Add(new Dictionary<string, object> { { "id", id }, { "title", title } });
                    }
                    st["hidden"] = hidden;
                    SaveState(st);
                    WriteJson(stream, 200, new Dictionary<string, object> { { "hidden", hidden } });
                    return;
                }
                if (req.Method == "DELETE" && p == "/api/hidden")
                {
                    var st = LoadState();
                    var hidden = GetListOfDicts(st, "hidden");
                    if (req.Query.ContainsKey("all"))
                    {
                        hidden.Clear();
                    }
                    else if (req.Query.ContainsKey("id"))
                    {
                        int id;
                        if (int.TryParse(req.Query["id"], out id))
                            hidden.RemoveAll(delegate(Dictionary<string, object> x) { return GetInt(x, "id", 0) == id; });
                    }
                    st["hidden"] = hidden;
                    SaveState(st);
                    WriteJson(stream, 200, new Dictionary<string, object> { { "hidden", hidden } });
                    return;
                }
                if (req.Method == "POST" && p == "/api/cache/clear")
                {
                    lock (CacheLock)
                    {
                        if (File.Exists(CachePath)) File.Delete(CachePath);
                    }
                    WriteJson(stream, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }
                if (req.Method == "POST" && p == "/api/search")
                {
                    var body = ParseDict(req.Body);
                    var result = ExecuteSearch(body);
                    WriteJson(stream, 200, result);
                    return;
                }

                WriteJson(stream, 404, Err("Not found"));
            }
            catch (Exception ex)
            {
                WriteJson(stream, 500, Err(ex.Message));
            }
        }

        private static Dictionary<string, object> Err(string msg)
        {
            return new Dictionary<string, object> { { "error", msg } };
        }

        private static Dictionary<string, object> ParseDict(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, object>();
            var obj = NewJson().DeserializeObject(json) as Dictionary<string, object>;
            return obj ?? new Dictionary<string, object>();
        }

        private static string GetStr(Dictionary<string, object> d, string k, string def)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            return Convert.ToString(d[k]);
        }

        private static int GetInt(Dictionary<string, object> d, string k, int def)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            int v;
            return int.TryParse(Convert.ToString(d[k]), out v) ? v : def;
        }

        private static bool GetBool(Dictionary<string, object> d, string k, bool def)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            bool v;
            return bool.TryParse(Convert.ToString(d[k]), out v) ? v : def;
        }

        private static List<string> GetStrList(Dictionary<string, object> d, string k)
        {
            var res = new List<string>();
            if (d == null || !d.ContainsKey(k) || d[k] == null) return res;
            var arr = d[k] as object[];
            if (arr != null)
            {
                foreach (var o in arr) if (o != null) res.Add(Convert.ToString(o));
                return res;
            }
            var list = d[k] as System.Collections.ArrayList;
            if (list != null)
            {
                foreach (var o in list) if (o != null) res.Add(Convert.ToString(o));
            }
            return res;
        }

        private static List<Dictionary<string, object>> GetListOfDicts(Dictionary<string, object> d, string k)
        {
            var res = new List<Dictionary<string, object>>();
            if (d == null || !d.ContainsKey(k) || d[k] == null) return res;
            var arr = d[k] as object[];
            if (arr != null)
            {
                foreach (var o in arr)
                {
                    var item = o as Dictionary<string, object>;
                    if (item != null) res.Add(item);
                }
                return res;
            }
            var list = d[k] as System.Collections.ArrayList;
            if (list != null)
            {
                foreach (var o in list)
                {
                    var item = o as Dictionary<string, object>;
                    if (item != null) res.Add(item);
                }
            }
            return res;
        }

        private static Dictionary<string, object> DefaultState()
        {
            return new Dictionary<string, object>
            {
                { "titleLang", "english" },
                { "tagline", "Love thy Latina" },
                { "lastUsernames", new string[0] },
                { "lastFormat", "TV+OVA" },
                { "lastMode", "discover" },
                { "lastMaxEpisodes", 14 },
                { "lastLimit", 20 },
                { "lastIncludeSequels", false },
                { "settings", new Dictionary<string, object>
                    {
                        { "excludeCurrent", true },
                        { "excludeRepeating", true },
                        { "excludePaused", false },
                        { "excludeDropped", false },
                        { "excludePlanning", false },
                        { "hideDismissed", true },
                        { "includeAdult", false }
                    }
                },
                { "presets", new List<Dictionary<string, object>>() },
                { "hidden", new List<Dictionary<string, object>>() }
            };
        }

        private static Dictionary<string, object> LoadState()
        {
            lock (StateLock)
            {
                try
                {
                    if (File.Exists(StatePath))
                    {
                        var st = ParseDict(File.ReadAllText(StatePath, Encoding.UTF8));
                        if (!st.ContainsKey("settings")) st["settings"] = DefaultState()["settings"];
                        if (!st.ContainsKey("presets")) st["presets"] = new List<Dictionary<string, object>>();
                        if (!st.ContainsKey("hidden")) st["hidden"] = new List<Dictionary<string, object>>();
                        return st;
                    }
                }
                catch { }
                return DefaultState();
            }
        }

        private static void SaveState(Dictionary<string, object> st)
        {
            lock (StateLock)
            {
                try
                {
                    File.WriteAllText(StatePath, NewJson().Serialize(st), Encoding.UTF8);
                }
                catch { }
            }
        }

        // --- CACHE ---
        private static Dictionary<string, object> LoadCache()
        {
            lock (CacheLock)
            {
                try
                {
                    if (File.Exists(CachePath))
                        return ParseDict(File.ReadAllText(CachePath, Encoding.UTF8));
                }
                catch { }
                return new Dictionary<string, object>();
            }
        }

        private static void SaveCache(Dictionary<string, object> cache)
        {
            lock (CacheLock)
            {
                try
                {
                    File.WriteAllText(CachePath, NewJson().Serialize(cache), Encoding.UTF8);
                }
                catch { }
            }
        }

        private static void SetCacheEntry(string key, Dictionary<string, object> data)
        {
            lock (CacheLock)
            {
                try
                {
                    Dictionary<string, object> cache = new Dictionary<string, object>();
                    if (File.Exists(CachePath))
                        cache = ParseDict(File.ReadAllText(CachePath, Encoding.UTF8));
                    cache[key] = new Dictionary<string, object>
                    {
                        { "ts", DateTime.UtcNow.Ticks.ToString() },
                        { "data", data }
                    };
                    File.WriteAllText(CachePath, NewJson().Serialize(cache), Encoding.UTF8);
                }
                catch { }
            }
        }

        // --- ANILIST DATA MODELS ---
        internal class RelationEdgeInfo
        {
            public string Type;
            public int TargetId;
            public string TargetFormat;
        }

        internal class UserSnapshot
        {
            public string RequestedName;
            public string DisplayName;
            public string Avatar;
            public bool Cached;
            public string Error;
            public HashSet<int> Completed = new HashSet<int>();
            public HashSet<int> Current = new HashSet<int>();
            public HashSet<int> Repeating = new HashSet<int>();
            public HashSet<int> Paused = new HashSet<int>();
            public HashSet<int> Dropped = new HashSet<int>();
            public HashSet<int> Planning = new HashSet<int>();
            public Dictionary<int, List<RelationEdgeInfo>> Relations = new Dictionary<int, List<RelationEdgeInfo>>();
        }

        // --- ANILIST GRAPHQL CLIENT WITH RATE-LIMIT & RETRY ---
        private static Dictionary<string, object> AniListQuery(string query, Dictionary<string, object> variables, ref int apiCalls)
        {
            var payload = NewJson().Serialize(new Dictionary<string, object>
            {
                { "query", query },
                { "variables", variables }
            });
            byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);

            int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                Interlocked.Increment(ref apiCalls);
                var req = (HttpWebRequest)WebRequest.Create(AniListEndpoint);
                req.Method = "POST";
                req.ContentType = "application/json";
                req.Accept = "application/json";
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                req.KeepAlive = true;
                req.Timeout = 20000;
                req.ReadWriteTimeout = 20000;
                req.UserAgent = "AniGap/2.0";
                req.ContentLength = payloadBytes.Length;

                try
                {
                    using (var rs = req.GetRequestStream())
                    {
                        rs.Write(payloadBytes, 0, payloadBytes.Length);
                    }
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string text = sr.ReadToEnd();
                        var parsed = ParseDict(text);
                        return parsed;
                    }
                }
                catch (WebException wex)
                {
                    var resp = wex.Response as HttpWebResponse;
                    if (resp != null)
                    {
                        int code = (int)resp.StatusCode;
                        string errBody = "";
                        try
                        {
                            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                                errBody = sr.ReadToEnd();
                        }
                        catch { }

                        if (code == 429 && attempt < maxAttempts)
                        {
                            int waitSec = 2;
                            string retryAfter = resp.Headers["Retry-After"];
                            if (!string.IsNullOrEmpty(retryAfter)) int.TryParse(retryAfter, out waitSec);
                            waitSec = Math.Max(1, Math.Min(waitSec, 15));
                            Thread.Sleep(waitSec * 1000);
                            continue;
                        }
                        if ((code == 502 || code == 503 || code == 504) && attempt < maxAttempts)
                        {
                            Thread.Sleep(1000 * attempt);
                            continue;
                        }

                        var errDict = ParseDict(errBody);
                        if (errDict.ContainsKey("errors"))
                        {
                            return errDict;
                        }
                        throw new Exception(string.Format("AniList HTTP {0}", code));
                    }
                    if (attempt < maxAttempts)
                    {
                        Thread.Sleep(700 * attempt);
                        continue;
                    }
                    throw new Exception("Could not reach AniList: " + wex.Message);
                }
            }
            throw new Exception("AniList request failed after retries.");
        }

        private static string ExtractGraphQLError(Dictionary<string, object> resp)
        {
            if (resp == null || !resp.ContainsKey("errors")) return null;
            var errs = GetListOfDicts(resp, "errors");
            if (errs.Count == 0) return null;
            return GetStr(errs[0], "message", "AniList API error");
        }

        private static UserSnapshot FetchUserSnapshot(string username, bool bypassCache, ref int apiCalls, ref int cacheHits)
        {
            var snap = new UserSnapshot();
            snap.RequestedName = username;
            string cacheKey = "user:" + username.Trim().ToLowerInvariant();

            Dictionary<string, object> rawData = null;
            if (!bypassCache)
            {
                var cache = LoadCache();
                if (cache.ContainsKey(cacheKey))
                {
                    var entry = cache[cacheKey] as Dictionary<string, object>;
                    if (entry != null)
                    {
                        long tsTicks = 0;
                        long.TryParse(GetStr(entry, "ts", "0"), out tsTicks);
                        if (tsTicks > 0 && (DateTime.UtcNow - new DateTime(tsTicks, DateTimeKind.Utc)).TotalMinutes < CacheTtlMinutes)
                        {
                            rawData = entry["data"] as Dictionary<string, object>;
                            if (rawData != null)
                            {
                                snap.Cached = true;
                                Interlocked.Increment(ref cacheHits);
                            }
                        }
                    }
                }
            }

            if (rawData == null)
            {
                string q = @"
query($u: String) {
  MediaListCollection(userName: $u, type: ANIME) {
    user { name avatar { medium } }
    lists {
      entries {
        status
        mediaId
        media {
          relations {
            edges {
              relationType
              node { id format }
            }
          }
        }
      }
    }
  }
}";
                var resp = AniListQuery(q, new Dictionary<string, object> { { "u", username } }, ref apiCalls);
                string gErr = ExtractGraphQLError(resp);
                if (!string.IsNullOrEmpty(gErr))
                {
                    snap.Error = gErr.IndexOf("Not Found", StringComparison.OrdinalIgnoreCase) >= 0 ? "User not found" : gErr;
                    return snap;
                }
                var dataNode = resp.ContainsKey("data") ? resp["data"] as Dictionary<string, object> : null;
                var mlc = dataNode != null && dataNode.ContainsKey("MediaListCollection") ? dataNode["MediaListCollection"] as Dictionary<string, object> : null;
                if (mlc == null)
                {
                    snap.Error = "User not found or private";
                    return snap;
                }
                rawData = mlc;
                SetCacheEntry(cacheKey, rawData);
            }

            var userObj = rawData.ContainsKey("user") ? rawData["user"] as Dictionary<string, object> : null;
            snap.DisplayName = userObj != null ? GetStr(userObj, "name", username) : username;
            if (userObj != null && userObj.ContainsKey("avatar") && userObj["avatar"] is Dictionary<string, object>)
            {
                snap.Avatar = GetStr((Dictionary<string, object>)userObj["avatar"], "medium", "");
            }

            var lists = GetListOfDicts(rawData, "lists");
            foreach (var lst in lists)
            {
                var entries = GetListOfDicts(lst, "entries");
                foreach (var entry in entries)
                {
                    int mediaId = GetInt(entry, "mediaId", 0);
                    if (mediaId <= 0) continue;
                    string status = GetStr(entry, "status", "").ToUpperInvariant();
                    if (status == "COMPLETED") snap.Completed.Add(mediaId);
                    else if (status == "CURRENT") snap.Current.Add(mediaId);
                    else if (status == "REPEATING") snap.Repeating.Add(mediaId);
                    else if (status == "PAUSED") snap.Paused.Add(mediaId);
                    else if (status == "DROPPED") snap.Dropped.Add(mediaId);
                    else if (status == "PLANNING") snap.Planning.Add(mediaId);

                    var mediaObj = entry.ContainsKey("media") ? entry["media"] as Dictionary<string, object> : null;
                    if (mediaObj != null && !snap.Relations.ContainsKey(mediaId))
                    {
                        snap.Relations[mediaId] = ParseRelations(mediaObj);
                    }
                }
            }
            return snap;
        }

        private static List<RelationEdgeInfo> ParseRelations(Dictionary<string, object> mediaObj)
        {
            var edgesOut = new List<RelationEdgeInfo>();
            var rels = mediaObj != null && mediaObj.ContainsKey("relations") ? mediaObj["relations"] as Dictionary<string, object> : null;
            if (rels == null) return edgesOut;
            var edges = GetListOfDicts(rels, "edges");
            foreach (var edge in edges)
            {
                var node = edge.ContainsKey("node") ? edge["node"] as Dictionary<string, object> : null;
                if (node == null) continue;
                int targetId = GetInt(node, "id", 0);
                if (targetId <= 0) continue;
                edgesOut.Add(new RelationEdgeInfo
                {
                    Type = GetStr(edge, "relationType", "").ToUpperInvariant(),
                    TargetId = targetId,
                    TargetFormat = GetStr(node, "format", "").ToUpperInvariant()
                });
            }
            return edgesOut;
        }

        private static string[] ResolveFormats(string formatChoice)
        {
            switch ((formatChoice ?? "TV+OVA").ToUpperInvariant())
            {
                case "TV": return new string[] { "TV" };
                case "OVA": return new string[] { "OVA", "ONA", "SPECIAL" };
                case "TV+OVA": return new string[] { "TV", "OVA", "ONA" };
                case "MOVIE": return new string[] { "MOVIE" };
                default: return new string[] { "TV", "OVA", "ONA", "SPECIAL", "MOVIE" };
            }
        }

        internal static bool PassesMovieTitleFilter(string titleEnglish, string titleRomaji, bool isSequelMovie, bool includeSequels)
        {
            string eng = titleEnglish ?? "";
            string rom = titleRomaji ?? "";
            if (isSequelMovie && includeSequels)
            {
                return !(RecapRegex.IsMatch(eng) || RecapRegex.IsMatch(rom));
            }
            return !(StandaloneSkipRegex.IsMatch(eng) || StandaloneSkipRegex.IsMatch(rom));
        }

        internal static bool IsPrequelChainCompleted(
            int startId,
            Dictionary<int, List<RelationEdgeInfo>> relationGraph,
            List<HashSet<int>> perUserCompleted,
            HashSet<int> visited)
        {
            if (visited.Contains(startId)) return true; // cycle guard
            visited.Add(startId);

            List<RelationEdgeInfo> edges;
            if (!relationGraph.TryGetValue(startId, out edges) || edges == null)
                return false;

            var prereqs = edges.Where(delegate(RelationEdgeInfo e) { return e.Type == "PREQUEL"; }).ToList();
            if (prereqs.Count == 0) return false;

            return VerifyAncestors(prereqs, relationGraph, perUserCompleted, visited);
        }

        private static bool VerifyAncestors(
            List<RelationEdgeInfo> prereqs,
            Dictionary<int, List<RelationEdgeInfo>> relationGraph,
            List<HashSet<int>> perUserCompleted,
            HashSet<int> visited)
        {
            foreach (var p in prereqs)
            {
                // Skip non-anime formats (like manga/novel) if any slipped in
                if (p.TargetFormat == "MANGA" || p.TargetFormat == "NOVEL" || p.TargetFormat == "ONE_SHOT")
                    continue;

                foreach (var uSet in perUserCompleted)
                {
                    if (!uSet.Contains(p.TargetId)) return false;
                }

                if (visited.Contains(p.TargetId)) continue;
                visited.Add(p.TargetId);

                List<RelationEdgeInfo> parentEdges;
                if (relationGraph.TryGetValue(p.TargetId, out parentEdges) && parentEdges != null)
                {
                    var grandPrereqs = parentEdges.Where(delegate(RelationEdgeInfo e) { return e.Type == "PREQUEL"; }).ToList();
                    if (grandPrereqs.Count > 0)
                    {
                        if (!VerifyAncestors(grandPrereqs, relationGraph, perUserCompleted, visited))
                            return false;
                    }
                }
            }
            return true;
        }

        private static Dictionary<int, Dictionary<string, object>> FetchMediaByIds(List<int> ids, bool includeAdult, ref int apiCalls)
        {
            var map = new Dictionary<int, Dictionary<string, object>>();
            if (ids == null || ids.Count == 0) return map;

            string adultClause = includeAdult ? "" : "isAdult: false, ";
            string q = @"
query($ids: [Int], $page: Int) {
  Page(page: $page, perPage: 50) {
    media(" + adultClause + @"id_in: $ids, status: FINISHED) {
      id
      title { english romaji }
      episodes
      duration
      averageScore
      popularity
      favourites
      format
      season
      startDate { year }
      coverImage { large medium }
      bannerImage
      description(asHtml: false)
      genres
      studios(isMain: true) { nodes { name } }
      trailer { id site }
      nextAiringEpisode { id }
      relations {
        edges {
          relationType
          node { id format title { english romaji } }
        }
      }
    }
  }
}";
            for (int i = 0; i < ids.Count; i += 50)
            {
                var chunk = ids.Skip(i).Take(50).ToArray();
                var resp = AniListQuery(q, new Dictionary<string, object> { { "ids", chunk }, { "page", 1 } }, ref apiCalls);
                var dataNode = resp.ContainsKey("data") ? resp["data"] as Dictionary<string, object> : null;
                var pageNode = dataNode != null && dataNode.ContainsKey("Page") ? dataNode["Page"] as Dictionary<string, object> : null;
                if (pageNode == null) continue;
                var media = GetListOfDicts(pageNode, "media");
                foreach (var m in media)
                {
                    int id = GetInt(m, "id", 0);
                    if (id > 0) map[id] = m;
                }
            }
            return map;
        }

        private static string CleanDescription(string desc)
        {
            if (string.IsNullOrWhiteSpace(desc)) return "";
            string s = WebUtility.HtmlDecode(desc);
            s = s.Replace("<br>", "\n").Replace("<br/>", "\n").Replace("<br />", "\n");
            s = HtmlTagRegex.Replace(s, "");
            s = MultiBlankRegex.Replace(s, "\n\n").Trim();
            return s;
        }

        private static Dictionary<string, object> BuildCard(
            Dictionary<string, object> m,
            bool isSequel,
            string prequelTitle,
            List<UserSnapshot> users,
            string titleLang)
        {
            int id = GetInt(m, "id", 0);
            var titleObj = m.ContainsKey("title") ? m["title"] as Dictionary<string, object> : null;
            string tEng = titleObj != null ? GetStr(titleObj, "english", "") : "";
            string tRom = titleObj != null ? GetStr(titleObj, "romaji", "") : "";
            var startDate = m.ContainsKey("startDate") ? m["startDate"] as Dictionary<string, object> : null;
            int year = startDate != null ? GetInt(startDate, "year", 0) : 0;

            var coverObj = m.ContainsKey("coverImage") ? m["coverImage"] as Dictionary<string, object> : null;
            string cover = coverObj != null ? (GetStr(coverObj, "large", "") ?? GetStr(coverObj, "medium", "")) : "";
            if (string.IsNullOrEmpty(cover) && coverObj != null) cover = GetStr(coverObj, "medium", "");

            string studio = "";
            var studiosObj = m.ContainsKey("studios") ? m["studios"] as Dictionary<string, object> : null;
            if (studiosObj != null)
            {
                var nodes = GetListOfDicts(studiosObj, "nodes");
                if (nodes.Count > 0) studio = GetStr(nodes[0], "name", "");
            }

            string trailerUrl = "";
            var trailerObj = m.ContainsKey("trailer") ? m["trailer"] as Dictionary<string, object> : null;
            if (trailerObj != null)
            {
                string site = GetStr(trailerObj, "site", "").ToLowerInvariant();
                string tid = GetStr(trailerObj, "id", "");
                if (site == "youtube" && !string.IsNullOrEmpty(tid))
                    trailerUrl = "https://www.youtube.com/watch?v=" + tid;
                else if (site == "dailymotion" && !string.IsNullOrEmpty(tid))
                    trailerUrl = "https://www.dailymotion.com/video/" + tid;
            }

            var planningBy = new List<string>();
            var pausedBy = new List<string>();
            var droppedBy = new List<string>();
            foreach (var u in users)
            {
                if (u.Planning.Contains(id)) planningBy.Add(u.DisplayName);
                if (u.Paused.Contains(id)) pausedBy.Add(u.DisplayName);
                if (u.Dropped.Contains(id)) droppedBy.Add(u.DisplayName);
            }

            if (isSequel && string.IsNullOrEmpty(prequelTitle))
            {
                var rels = m.ContainsKey("relations") ? m["relations"] as Dictionary<string, object> : null;
                if (rels != null)
                {
                    foreach (var edge in GetListOfDicts(rels, "edges"))
                    {
                        if (GetStr(edge, "relationType", "").Equals("PREQUEL", StringComparison.OrdinalIgnoreCase))
                        {
                            var node = edge.ContainsKey("node") ? edge["node"] as Dictionary<string, object> : null;
                            var nt = node != null && node.ContainsKey("title") ? node["title"] as Dictionary<string, object> : null;
                            if (nt != null)
                            {
                                string pe = GetStr(nt, "english", "");
                                string pr = GetStr(nt, "romaji", "");
                                prequelTitle = titleLang == "romaji" ? (string.IsNullOrEmpty(pr) ? pe : pr) : (string.IsNullOrEmpty(pe) ? pr : pe);
                                break;
                            }
                        }
                    }
                }
            }

            return new Dictionary<string, object>
            {
                { "id", id },
                { "titleEnglish", tEng },
                { "titleRomaji", tRom },
                { "score", GetInt(m, "averageScore", 0) },
                { "popularity", GetInt(m, "popularity", 0) },
                { "favourites", GetInt(m, "favourites", 0) },
                { "year", year },
                { "season", GetStr(m, "season", "") },
                { "episodes", GetInt(m, "episodes", 0) },
                { "duration", GetInt(m, "duration", 0) },
                { "format", GetStr(m, "format", "") },
                { "coverImage", cover },
                { "bannerImage", GetStr(m, "bannerImage", "") },
                { "description", CleanDescription(GetStr(m, "description", "")) },
                { "genres", GetStrList(m, "genres") },
                { "studio", studio },
                { "trailerUrl", trailerUrl },
                { "siteUrl", "https://anilist.co/anime/" + id },
                { "isSequel", isSequel },
                { "prequelTitle", prequelTitle ?? "" },
                { "planningBy", planningBy },
                { "pausedBy", pausedBy },
                { "droppedBy", droppedBy }
            };
        }

        private static bool MatchesCommonFilters(
            Dictionary<string, object> m,
            HashSet<string> allowedFormats,
            int minEps,
            int maxEps,
            int minScore,
            int minYear,
            int maxYear,
            HashSet<string> incGenres,
            HashSet<string> excGenres)
        {
            string fmt = GetStr(m, "format", "").ToUpperInvariant();
            if (allowedFormats.Count > 0 && !allowedFormats.Contains(fmt)) return false;

            int eps = GetInt(m, "episodes", 0);
            if (maxEps > 0 && eps > maxEps) return false;
            if (minEps > 0 && eps < minEps) return false;

            int score = GetInt(m, "averageScore", 0);
            if (minScore > 0 && score < minScore) return false;

            var sd = m.ContainsKey("startDate") ? m["startDate"] as Dictionary<string, object> : null;
            int year = sd != null ? GetInt(sd, "year", 0) : 0;
            if (minYear > 0 && (year == 0 || year < minYear)) return false;
            if (maxYear > 0 && (year == 0 || year > maxYear)) return false;

            if (incGenres.Count > 0 || excGenres.Count > 0)
            {
                var gList = new HashSet<string>(GetStrList(m, "genres"), StringComparer.OrdinalIgnoreCase);
                foreach (var g in incGenres) if (!gList.Contains(g)) return false;
                foreach (var g in excGenres) if (gList.Contains(g)) return false;
            }

            if (m.ContainsKey("nextAiringEpisode") && m["nextAiringEpisode"] != null) return false;
            return true;
        }

        private static List<Dictionary<string, object>> SortCards(List<Dictionary<string, object>> cards, string sort)
        {
            switch (sort)
            {
                case "POPULARITY_DESC":
                case "TRENDING_DESC":
                    return cards.OrderByDescending(delegate(Dictionary<string, object> c) { return GetInt(c, "popularity", 0); }).ToList();
                case "START_DATE_DESC":
                    return cards.OrderByDescending(delegate(Dictionary<string, object> c) { return GetInt(c, "year", 0); })
                                .ThenByDescending(delegate(Dictionary<string, object> c) { return GetInt(c, "score", 0); }).ToList();
                case "START_DATE":
                    return cards.OrderBy(delegate(Dictionary<string, object> c) { int y = GetInt(c, "year", 0); return y == 0 ? 9999 : y; })
                                .ThenByDescending(delegate(Dictionary<string, object> c) { return GetInt(c, "score", 0); }).ToList();
                case "EPISODES":
                    return cards.OrderBy(delegate(Dictionary<string, object> c) { int e = GetInt(c, "episodes", 0); return e == 0 ? 9999 : e; })
                                .ThenByDescending(delegate(Dictionary<string, object> c) { return GetInt(c, "score", 0); }).ToList();
                default:
                    return cards.OrderByDescending(delegate(Dictionary<string, object> c) { return GetInt(c, "score", 0); }).ToList();
            }
        }

        private static Dictionary<string, object> ExecuteSearch(Dictionary<string, object> req)
        {
            var sw = Stopwatch.StartNew();
            int apiCalls = 0;
            int cacheHits = 0;

            var usernames = GetStrList(req, "usernames")
                .Select(delegate(string s) { return s.Trim(); })
                .Where(delegate(string s) { return s.Length > 0; })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToList();
            if (usernames.Count == 0) throw new Exception("At least one AniList username is required.");

            string mode = GetStr(req, "mode", "discover").ToLowerInvariant();
            string formatChoice = GetStr(req, "format", "TV+OVA").ToUpperInvariant();
            bool includeSequels = GetBool(req, "includeSequels", false) || mode == "sequels_only";
            bool sequelsOnly = mode == "sequels_only";
            bool bypassCache = GetBool(req, "bypassCache", false);
            int maxEps = GetInt(req, "maxEpisodes", 14);
            int minEps = GetInt(req, "minEpisodes", 0);
            int limit = Math.Max(1, Math.Min(100, GetInt(req, "limit", 20)));
            int minScore = GetInt(req, "minScore", 0);
            int minYear = GetInt(req, "minYear", 0);
            int maxYear = GetInt(req, "maxYear", 0);
            string sort = GetStr(req, "sort", "SCORE_DESC");
            var incGenres = GetStrList(req, "includeGenres");
            var excGenres = GetStrList(req, "excludeGenres");
            var incGenreSet = new HashSet<string>(incGenres, StringComparer.OrdinalIgnoreCase);
            var excGenreSet = new HashSet<string>(excGenres, StringComparer.OrdinalIgnoreCase);

            // Persist last-used query parameters
            var st = LoadState();
            st["lastUsernames"] = usernames.ToArray();
            st["lastFormat"] = formatChoice;
            st["lastMode"] = mode;
            st["lastMaxEpisodes"] = maxEps;
            st["lastLimit"] = limit;
            st["lastIncludeSequels"] = GetBool(req, "includeSequels", false);
            SaveState(st);

            string titleLang = GetStr(st, "titleLang", "english");
            var settings = st.ContainsKey("settings") ? (st["settings"] as Dictionary<string, object>) : new Dictionary<string, object>();
            bool exclCurrent = GetBool(settings, "excludeCurrent", true);
            bool exclRepeating = GetBool(settings, "excludeRepeating", true);
            bool exclPaused = GetBool(settings, "excludePaused", false);
            bool exclDropped = GetBool(settings, "excludeDropped", false);
            bool exclPlanning = GetBool(settings, "excludePlanning", false);
            bool hideDismissed = GetBool(settings, "hideDismissed", true);
            bool includeAdult = GetBool(settings, "includeAdult", false);

            var hiddenIds = new HashSet<int>();
            if (hideDismissed)
            {
                foreach (var h in GetListOfDicts(st, "hidden"))
                {
                    int hid = GetInt(h, "id", 0);
                    if (hid > 0) hiddenIds.Add(hid);
                }
            }

            // 1. Fetch all users in PARALLEL
            var tasks = usernames.Select(delegate(string u)
            {
                return Task.Factory.StartNew(delegate
                {
                    int localApi = 0;
                    int localCache = 0;
                    var snap = FetchUserSnapshot(u, bypassCache, ref localApi, ref localCache);
                    Interlocked.Add(ref apiCalls, localApi);
                    Interlocked.Add(ref cacheHits, localCache);
                    return snap;
                });
            }).ToArray();
            Task.WaitAll(tasks);

            var allUsers = tasks.Select(delegate(Task<UserSnapshot> t) { return t.Result; }).ToList();
            var warnings = new List<string>();
            var validUsers = new List<UserSnapshot>();
            var userStats = new List<Dictionary<string, object>>();

            foreach (var u in allUsers)
            {
                userStats.Add(new Dictionary<string, object>
                {
                    { "username", string.IsNullOrEmpty(u.DisplayName) ? u.RequestedName : u.DisplayName },
                    { "avatar", u.Avatar ?? "" },
                    { "completedCount", u.Completed.Count },
                    { "cached", u.Cached },
                    { "error", u.Error ?? "" }
                });
                if (!string.IsNullOrEmpty(u.Error))
                    warnings.Add(u.RequestedName + ": " + u.Error);
                else
                    validUsers.Add(u);
            }

            if (validUsers.Count == 0)
            {
                throw new Exception("No valid AniList users could be loaded. " + string.Join("; ", warnings.ToArray()));
            }

            // Build excluded set based on user settings
            var excluded = new HashSet<int>(hiddenIds);
            var perUserCompleted = new List<HashSet<int>>();
            var globalRelations = new Dictionary<int, List<RelationEdgeInfo>>();

            foreach (var u in validUsers)
            {
                excluded.UnionWith(u.Completed);
                if (exclCurrent) excluded.UnionWith(u.Current);
                if (exclRepeating) excluded.UnionWith(u.Repeating);
                if (exclPaused) excluded.UnionWith(u.Paused);
                if (exclDropped) excluded.UnionWith(u.Dropped);
                if (exclPlanning && mode != "shared_planning") excluded.UnionWith(u.Planning);

                perUserCompleted.Add(u.Completed);
                foreach (var kv in u.Relations)
                {
                    if (!globalRelations.ContainsKey(kv.Key))
                        globalRelations[kv.Key] = kv.Value;
                }
            }

            string[] formatsArr = ResolveFormats(formatChoice);
            var allowedFormats = new HashSet<string>(formatsArr, StringComparer.OrdinalIgnoreCase);
            var results = new List<Dictionary<string, object>>();

            // --- MODE: SHARED PLANNING OVERLAP ---
            if (mode == "shared_planning")
            {
                var ptwCounts = new Dictionary<int, int>();
                foreach (var u in validUsers)
                {
                    foreach (int mid in u.Planning)
                    {
                        if (excluded.Contains(mid)) continue;
                        int c;
                        ptwCounts.TryGetValue(mid, out c);
                        ptwCounts[mid] = c + 1;
                    }
                }
                var rankedIds = ptwCounts
                    .OrderByDescending(delegate(KeyValuePair<int, int> kv) { return kv.Value; })
                    .Select(delegate(KeyValuePair<int, int> kv) { return kv.Key; })
                    .Take(250)
                    .ToList();

                var mediaMap = FetchMediaByIds(rankedIds, includeAdult, ref apiCalls);
                var candidates = new List<Dictionary<string, object>>();
                foreach (int id in rankedIds)
                {
                    Dictionary<string, object> m;
                    if (!mediaMap.TryGetValue(id, out m)) continue;
                    if (!MatchesCommonFilters(m, allowedFormats, minEps, maxEps, minScore, minYear, maxYear, incGenreSet, excGenreSet))
                        continue;
                    var card = BuildCard(m, false, "", validUsers, titleLang);
                    card["ptwCount"] = ptwCounts[id];
                    candidates.Add(card);
                }
                results = candidates
                    .OrderByDescending(delegate(Dictionary<string, object> c) { return GetInt(c, "ptwCount", 0); })
                    .ThenByDescending(delegate(Dictionary<string, object> c) { return GetInt(c, "score", 0); })
                    .Take(limit)
                    .ToList();
            }
            // --- MODE: SEQUELS ONLY (INSTANT GRAPH SCAN) ---
            else if (sequelsOnly)
            {
                var commonCompleted = new HashSet<int>(perUserCompleted[0]);
                for (int i = 1; i < perUserCompleted.Count; i++) commonCompleted.IntersectWith(perUserCompleted[i]);

                var candidateSeqIds = new HashSet<int>();
                foreach (int cid in commonCompleted)
                {
                    List<RelationEdgeInfo> edges;
                    if (!globalRelations.TryGetValue(cid, out edges)) continue;
                    foreach (var e in edges)
                    {
                        if (e.Type == "SEQUEL" && !excluded.Contains(e.TargetId))
                        {
                            if (allowedFormats.Count == 0 || string.IsNullOrEmpty(e.TargetFormat) || allowedFormats.Contains(e.TargetFormat))
                                candidateSeqIds.Add(e.TargetId);
                        }
                    }
                }

                var mediaMap = FetchMediaByIds(candidateSeqIds.ToList(), includeAdult, ref apiCalls);
                foreach (var kv in mediaMap)
                {
                    var m = kv.Value;
                    if (!MatchesCommonFilters(m, allowedFormats, minEps, maxEps, minScore, minYear, maxYear, incGenreSet, excGenreSet))
                        continue;

                    var edges = ParseRelations(m);
                    globalRelations[kv.Key] = edges;

                    // Movie adaptation/source safety + recap filter
                    if (formatChoice == "MOVIE")
                    {
                        bool badRel = edges.Any(delegate(RelationEdgeInfo e)
                        {
                            return (e.Type == "ADAPTATION" || e.Type == "SOURCE") &&
                                   (e.TargetFormat == "TV" || e.TargetFormat == "OVA" || e.TargetFormat == "ONA" || e.TargetFormat == "SPECIAL" || e.TargetFormat == "TV_SHORT");
                        });
                        if (badRel) continue;
                        var to = m.ContainsKey("title") ? m["title"] as Dictionary<string, object> : null;
                        if (!PassesMovieTitleFilter(GetStr(to, "english", ""), GetStr(to, "romaji", ""), true, true)) continue;
                    }

                    // Verify full prequel chain without skipping seasons
                    if (!IsPrequelChainCompleted(kv.Key, globalRelations, perUserCompleted, new HashSet<int>()))
                        continue;

                    results.Add(BuildCard(m, true, "", validUsers, titleLang));
                }
                results = SortCards(results, sort).Take(limit).ToList();
            }
            // --- MODE: DISCOVER (+ OPTIONAL READY SEQUELS) ---
            else
            {
                var foundIds = new HashSet<int>();
                var varDefs = new List<string> { "$fmts: [MediaFormat]", "$page: Int", "$sort: [MediaSort]" };
                var mediaArgs = new List<string> { "format_in: $fmts", "sort: $sort", "status: FINISHED" };
                var variables = new Dictionary<string, object>
                {
                    { "fmts", formatsArr },
                    { "sort", new string[] { sort } }
                };
                if (!includeAdult) mediaArgs.Add("isAdult: false");
                if (maxEps > 0)
                {
                    varDefs.Add("$maxEps: Int");
                    mediaArgs.Add("episodes_lesser: $maxEps");
                    variables["maxEps"] = maxEps + 1;
                }
                if (minEps > 0)
                {
                    varDefs.Add("$minEps: Int");
                    mediaArgs.Add("episodes_greater: $minEps");
                    variables["minEps"] = minEps - 1;
                }
                if (minScore > 0)
                {
                    varDefs.Add("$minScore: Int");
                    mediaArgs.Add("averageScore_greater: $minScore");
                    variables["minScore"] = minScore - 1;
                }
                if (minYear > 0)
                {
                    varDefs.Add("$after: FuzzyDateInt");
                    mediaArgs.Add("startDate_greater: $after");
                    variables["after"] = int.Parse(string.Format("{0}1231", minYear - 1));
                }
                if (maxYear > 0)
                {
                    varDefs.Add("$before: FuzzyDateInt");
                    mediaArgs.Add("startDate_lesser: $before");
                    variables["before"] = int.Parse(string.Format("{0}0101", maxYear + 1));
                }
                if (incGenres.Count > 0)
                {
                    varDefs.Add("$genreIn: [String]");
                    mediaArgs.Add("genre_in: $genreIn");
                    variables["genreIn"] = incGenres.ToArray();
                }
                if (excGenres.Count > 0)
                {
                    varDefs.Add("$genreNotIn: [String]");
                    mediaArgs.Add("genre_not_in: $genreNotIn");
                    variables["genreNotIn"] = excGenres.ToArray();
                }

                string query = string.Format(@"
query({0}) {{
  Page(page: $page, perPage: 50) {{
    pageInfo {{ hasNextPage }}
    media({1}) {{
      id
      title {{ english romaji }}
      episodes
      duration
      averageScore
      popularity
      favourites
      format
      season
      startDate {{ year }}
      coverImage {{ large medium }}
      bannerImage
      description(asHtml: false)
      genres
      studios(isMain: true) {{ nodes {{ name }} }}
      trailer {{ id site }}
      nextAiringEpisode {{ id }}
      relations {{
        edges {{
          relationType
          node {{ id format title {{ english romaji }} }}
        }}
      }}
    }}
  }}
}}", string.Join(", ", varDefs.ToArray()), string.Join(", ", mediaArgs.ToArray()));

                int currentPage = 1;
                int maxPages = 15;
                while (results.Count < limit && currentPage <= maxPages)
                {
                    variables["page"] = currentPage;
                    var resp = AniListQuery(query, variables, ref apiCalls);
                    string pageErr = ExtractGraphQLError(resp);
                    if (!string.IsNullOrEmpty(pageErr))
                    {
                        warnings.Add("AniList query error: " + pageErr);
                        break;
                    }
                    var dataNode = resp.ContainsKey("data") ? resp["data"] as Dictionary<string, object> : null;
                    var pageNode = dataNode != null && dataNode.ContainsKey("Page") ? dataNode["Page"] as Dictionary<string, object> : null;
                    if (pageNode == null) break;

                    var candidates = GetListOfDicts(pageNode, "media");
                    foreach (var m in candidates)
                    {
                        if (results.Count >= limit) break;
                        int id = GetInt(m, "id", 0);
                        if (id <= 0 || foundIds.Contains(id) || excluded.Contains(id)) continue;
                        if (m.ContainsKey("nextAiringEpisode") && m["nextAiringEpisode"] != null) continue;

                        var edges = ParseRelations(m);
                        globalRelations[id] = edges;

                        bool hasPrereq = edges.Any(delegate(RelationEdgeInfo e) { return e.Type == "PREQUEL" || e.Type == "PARENT"; });
                        bool isSeq = false;

                        if (formatChoice == "MOVIE")
                        {
                            bool badRel = edges.Any(delegate(RelationEdgeInfo e)
                            {
                                return (e.Type == "ADAPTATION" || e.Type == "SOURCE") &&
                                       (e.TargetFormat == "TV" || e.TargetFormat == "OVA" || e.TargetFormat == "ONA" || e.TargetFormat == "SPECIAL" || e.TargetFormat == "TV_SHORT");
                            });
                            if (badRel) continue;

                            if (hasPrereq)
                            {
                                if (!includeSequels) continue;
                                if (!IsPrequelChainCompleted(id, globalRelations, perUserCompleted, new HashSet<int>())) continue;
                                isSeq = true;
                            }
                            var to = m.ContainsKey("title") ? m["title"] as Dictionary<string, object> : null;
                            if (!PassesMovieTitleFilter(GetStr(to, "english", ""), GetStr(to, "romaji", ""), isSeq, includeSequels)) continue;
                        }
                        else if (hasPrereq)
                        {
                            if (!includeSequels) continue;
                            if (!IsPrequelChainCompleted(id, globalRelations, perUserCompleted, new HashSet<int>())) continue;
                            isSeq = true;
                        }

                        foundIds.Add(id);
                        results.Add(BuildCard(m, isSeq, "", validUsers, titleLang));
                    }

                    var pageInfo = pageNode.ContainsKey("pageInfo") ? pageNode["pageInfo"] as Dictionary<string, object> : null;
                    if (pageInfo == null || !GetBool(pageInfo, "hasNextPage", false)) break;
                    currentPage++;
                }
            }

            sw.Stop();
            return new Dictionary<string, object>
            {
                { "results", results },
                { "users", userStats },
                { "warnings", warnings },
                { "stats", new Dictionary<string, object>
                    {
                        { "elapsedMs", sw.ElapsedMilliseconds },
                        { "apiCalls", apiCalls },
                        { "cacheHits", cacheHits },
                        { "excludedCount", excluded.Count }
                    }
                }
            };
        }

        // --- BUILT-IN UNIT / SELF TESTS ---
        private static int RunSelfTests()
        {
            int failed = 0;
            Action<string, bool> check = delegate(string name, bool ok)
            {
                if (ok) Console.WriteLine("PASS: " + name);
                else { Console.WriteLine("FAIL: " + name); failed++; }
            };

            // 1. Movie title regex fixes (v10 false positives!)
            check("Movie keeps 'Revolution'", PassesMovieTitleFilter("Revolution", "", false, false));
            check("Movie keeps 'March Comes Home'", PassesMovieTitleFilter("March Comes Home", "", false, false));
            check("Movie keeps 'Monarch'", PassesMovieTitleFilter("Monarch", "", false, false));
            check("Movie keeps 'Arcade Dreams'", PassesMovieTitleFilter("Arcade Dreams", "", false, false));
            check("Movie keeps 'Revolver'", PassesMovieTitleFilter("Revolver", "", false, false));
            check("Movie skips 'Recap'", !PassesMovieTitleFilter("Cool Anime Recap", "", false, false));
            check("Movie skips 'Compilation'", !PassesMovieTitleFilter("Series Compilation", "", true, true));
            check("Movie skips 'Season 2'", !PassesMovieTitleFilter("Show Season 2", "", false, false));
            check("Movie skips ': The Movie'", !PassesMovieTitleFilter("Show: The Movie", "", false, false));
            check("Sequel movie allows 'Part 2'", PassesMovieTitleFilter("Show Part 2", "", true, true));

            // 2. Prequel chain verification & cycle guard
            var graph = new Dictionary<int, List<RelationEdgeInfo>>
            {
                { 1, new List<RelationEdgeInfo>() },
                { 2, new List<RelationEdgeInfo> { new RelationEdgeInfo { Type = "PREQUEL", TargetId = 1, TargetFormat = "TV" } } },
                { 3, new List<RelationEdgeInfo> { new RelationEdgeInfo { Type = "PREQUEL", TargetId = 2, TargetFormat = "TV" } } },
                // Cyclic pair
                { 10, new List<RelationEdgeInfo> { new RelationEdgeInfo { Type = "PREQUEL", TargetId = 11, TargetFormat = "TV" } } },
                { 11, new List<RelationEdgeInfo> { new RelationEdgeInfo { Type = "PREQUEL", TargetId = 10, TargetFormat = "TV" } } }
            };
            var u1 = new HashSet<int> { 1, 2 };
            var u2 = new HashSet<int> { 1 };
            check("S2 ready when both saw S1", IsPrequelChainCompleted(2, graph, new List<HashSet<int>> { u1, u2 }, new HashSet<int>()));
            check("S3 blocked when u2 missed S2", !IsPrequelChainCompleted(3, graph, new List<HashSet<int>> { u1, u2 }, new HashSet<int>()));
            check("S3 ready when both saw S1+S2", IsPrequelChainCompleted(3, graph, new List<HashSet<int>> { u1, new HashSet<int> { 1, 2 } }, new HashSet<int>()));
            check("Cyclic graph terminates safely", IsPrequelChainCompleted(10, graph, new List<HashSet<int>> { new HashSet<int> { 10, 11 } }, new HashSet<int>()));

            // 3. Embedded web resources exist
            check("Embedded index.html present", LoadAsset("index.html", "AniGap.index.html") != null);
            check("Embedded styles.css present", LoadAsset("styles.css", "AniGap.styles.css") != null);
            check("Embedded engine.js present", LoadAsset("engine.js", "AniGap.engine.js") != null);
            check("Embedded app.js present", LoadAsset("app.js", "AniGap.app.js") != null);
            check("Embedded icon.ico present", LoadAsset("icon.ico", "AniGap.icon.ico") != null);

            // 4. Clean description HTML stripping
            check("HTML stripped cleanly", CleanDescription("Hello<br><b>World</b>!") == "Hello\nWorld!");

            Console.WriteLine(failed == 0 ? "ALL SELF-TESTS PASSED." : string.Format("{0} TEST(S) FAILED.", failed));
            return failed == 0 ? 0 : 1;
        }
    }
}
