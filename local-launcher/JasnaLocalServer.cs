using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

class JasnaLocalServer
{
    static string Root;
    static string DataFile;
    static int Port;
    static bool NoBrowser;
    static string ProxyUrl = "";
    static readonly object ConsoleLock = new object();
    static readonly object UpdateLock = new object();

    static readonly string[] JavBases = new string[] {
        "https://javdb570.com",
        "https://javdb581.com",
        "https://javdb582.com",
        "https://javdb.com"
    };
    static readonly string[] JavPaths = new string[] {
        "/", "/video_codes/SIRO", "/video_codes/GANA"
    };

    static void Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        // .NET Framework 默认可能只启用旧版 TLS，wsrv.nl / GitHub 等站点要求 TLS 1.2+
        try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11; } catch { }

        string rootArg = AppDomain.CurrentDomain.BaseDirectory;
        bool rootExplicit = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "-port" && i + 1 < args.Length)
            {
                int.TryParse(args[i + 1], out Port);
                i++;
            }
            else if (args[i] == "-no-browser")
            {
                NoBrowser = true;
            }
            else if (args[i] == "-proxy" && i + 1 < args.Length)
            {
                ProxyUrl = args[i + 1];
                i++;
            }
            else if (!args[i].StartsWith("-"))
            {
                rootArg = args[i];
                rootExplicit = true;
            }
        }

        Root = Path.GetFullPath(rootArg).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!rootExplicit && !File.Exists(Path.Combine(Root, "index.html")))
        {
            string probeParent = Directory.GetParent(Root.TrimEnd(Path.DirectorySeparatorChar)).FullName;
            if (File.Exists(Path.Combine(probeParent, "index.html"))) Root = probeParent + Path.DirectorySeparatorChar;
        }

        DataFile = Path.Combine(Root, "data", "movies.json");
        if (!File.Exists(DataFile))
        {
            string parent = Directory.GetParent(Root.TrimEnd(Path.DirectorySeparatorChar)).FullName;
            DataFile = Path.Combine(parent, "data", "movies.json");
        }

        TcpListener listener = new TcpListener(IPAddress.Loopback, Port);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string url = "http://127.0.0.1:" + Port + "/";

        Log("Jasna-LTX 本地服务已启动");
        Log("访问地址: " + url);
        Log("网站目录: " + Root);
        if (!string.IsNullOrEmpty(ProxyUrl)) Log("代理: " + ProxyUrl);
        Log("关闭这个黑窗口即可停止服务");

        if (!NoBrowser)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { Log("自动打开浏览器失败，请手动复制地址访问: " + ex.Message); }
        }

        while (true)
        {
            TcpClient client = listener.AcceptTcpClient();
            Thread t = new Thread(new ParameterizedThreadStart(HandleClient));
            t.IsBackground = true;
            t.Start(client);
        }
    }

    static void Log(string msg)
    {
        lock (ConsoleLock) { Console.WriteLine(msg); }
    }

    static void HandleClient(object obj)
    {
        TcpClient client = (TcpClient)obj;
        try
        {
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 180000;
            NetworkStream ns = client.GetStream();

            byte[] buf = new byte[8192];
            int total = 0;
            string requestText = "";
            while (total < buf.Length)
            {
                int n = ns.Read(buf, total, buf.Length - total);
                if (n <= 0) break;
                total += n;
                requestText = Encoding.ASCII.GetString(buf, 0, total);
                if (requestText.IndexOf("\r\n\r\n") >= 0) break;
            }
            if (requestText.Length == 0) return;

            string firstLine = requestText.Split(new string[] { "\r\n" }, StringSplitOptions.None)[0];
            string[] parts = firstLine.Split(' ');
            if (parts.Length < 2) return;
            string method = parts[0].ToUpperInvariant();
            string fullUrl = parts[1];
            string rawUrl = fullUrl;
            int q = rawUrl.IndexOf('?');
            if (q >= 0) rawUrl = rawUrl.Substring(0, q);

            if (method == "POST" && rawUrl == "/api/update")
            {
                bool dry = fullUrl.IndexOf("dry=1", StringComparison.OrdinalIgnoreCase) >= 0;
                HandleUpdate(ns, dry);
                return;
            }
            if (method == "GET" && rawUrl == "/api/status")
            {
                HandleStatus(ns);
                return;
            }

            string rel = Uri.UnescapeDataString(rawUrl);
            rel = rel.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            while (rel.StartsWith(Path.DirectorySeparatorChar.ToString())) rel = rel.Substring(1);
            string full = Path.GetFullPath(Path.Combine(Root, rel));
            if (!full.StartsWith(Root, StringComparison.OrdinalIgnoreCase))
            {
                SendError(ns, 403, "Forbidden");
                return;
            }
            if (Directory.Exists(full)) full = Path.Combine(full, "index.html");
            if (!File.Exists(full)) { SendError(ns, 404, "Not Found: " + rawUrl); return; }

            byte[] data;
            try { data = File.ReadAllBytes(full); }
            catch (Exception ex) { SendError(ns, 500, ex.Message); return; }

            string header =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: " + GetContentType(full) + "\r\n" +
                "Content-Length: " + data.Length + "\r\n" +
                "Cache-Control: no-store\r\n" +
                "Connection: close\r\n\r\n";
            byte[] head = Encoding.ASCII.GetBytes(header);
            ns.Write(head, 0, head.Length);
            if (method != "HEAD") ns.Write(data, 0, data.Length);
            ns.Flush();
        }
        catch (Exception ex) { try { Log("请求处理失败: " + ex.Message); } catch { } }
        finally { try { client.Close(); } catch { } }
    }

    static void HandleStatus(NetworkStream ns)
    {
        string updated = "";
        try
        {
            var ser = NewSerializer();
            var d = ser.Deserialize<Dictionary<string, object>>(
                File.ReadAllText(DataFile, Encoding.UTF8));
            if (d != null && d.ContainsKey("updated_at")) updated = Convert.ToString(d["updated_at"]);
        }
        catch { }
        SendJson(ns, "{\"data\":{\"updated_at\":" + Quote(updated) + "}}");
    }

    static void HandleUpdate(NetworkStream ns, bool dry)
    {
        lock (UpdateLock)
        {
            try
            {
                string localPath = DataFile;
                JavaScriptSerializer ser = NewSerializer();
                Dictionary<string, object> local = ser.Deserialize<Dictionary<string, object>>(
                    File.ReadAllText(localPath, Encoding.UTF8));
                if (local == null || !local.ContainsKey("items"))
                {
                    SendJson(ns, "{\"ok\":false,\"error\":\"本地数据格式异常\"}");
                    return;
                }

                IList localItems = local["items"] as IList ?? new object[0];
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object o in localItems)
                {
                    var d = o as Dictionary<string, object>;
                    if (d != null && d.ContainsKey("code")) known.Add(Convert.ToString(d["code"]));
                }

                int covers = 0, refreshed = 0, skipped = 0, unreachable = 0;
                var fresh = new List<object>();
                string source = "";

                // 1) 主路径：LTX 候选（Nyaa 种子 + JavDB 列表）逐个校验去马赛克图，只收录有去马赛克图的番号
                try
                {
                    source = "javdb:detail";
                    ScrapeJavdb(localItems, known, dry, 20, ref covers, out refreshed, fresh,
                                out skipped, out unreachable);
                    Log("LTX 去马赛克抓取：新增 " + fresh.Count + "，刷新 " + refreshed +
                        "，无去马赛克跳过 " + skipped + "，网络不可达 " + unreachable);
                }
                catch (Exception ex)
                {
                    Log("LTX 去马赛克抓取失败: " + ex.Message);
                    source = "";
                }

                // 2) 兜底：Nyaa/JavDB 都不可用时，从 GitHub 同步结果里取已有的去马赛克番号增量
                if (string.IsNullOrEmpty(source) || (fresh.Count == 0 && refreshed == 0 && unreachable > 0))
                {
                    try
                    {
                        ScrapeGithub(localItems, known, dry, ref covers, fresh);
                        if (fresh.Count > 0) source = "github:demosaic";
                        Log("GitHub 去马赛克增量：新增 " + fresh.Count);
                    }
                    catch (Exception ex)
                    {
                        Log("GitHub 增量失败: " + ex.Message);
                    }
                }

                int total = localItems.Count + fresh.Count;
                if (!dry && (fresh.Count > 0 || refreshed > 0))
                {
                    if (fresh.Count > 0)
                    {
                        var list = new List<object>();
                        foreach (object old in localItems) list.Add(old);
                        list.InsertRange(0, fresh);
                        local["items"] = list.ToArray();
                    }
                    local["updated_at"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                    if (local.ContainsKey("nyaa") && local["nyaa"] is Dictionary<string, object>)
                    {
                        var nyaa = (Dictionary<string, object>)local["nyaa"];
                        long added = 0;
                        if (nyaa.ContainsKey("added")) long.TryParse(Convert.ToString(nyaa["added"]), out added);
                        nyaa["added"] = added + fresh.Count;
                    }
                    File.WriteAllText(localPath, ser.Serialize(local), new UTF8Encoding(false));
                }

                SendJson(ns, "{\"ok\":true,\"dry\":" + (dry ? "true" : "false") +
                    ",\"source\":" + Quote(source) +
                    ",\"newItems\":" + fresh.Count +
                    ",\"refreshed\":" + refreshed +
                    ",\"coversDownloaded\":" + covers +
                    ",\"skippedNoDemosaic\":" + skipped +
                    ",\"unreachable\":" + unreachable +
                    ",\"total\":" + total + "}");
            }
            catch (Exception ex)
            {
                SendJson(ns, "{\"ok\":false,\"error\":" + Quote(ex.Message) + "}");
            }
        }
    }

    // ---------- 原作者逻辑：JavDB 列表 -> 详情页全字段 -> 去马赛克长图作为可选字段 ----------
    static string[] JavListPaths = new string[] { "/", "/video_codes/SIRO", "/video_codes/GANA" };

    static void ScrapeJavdb(IList localItems, HashSet<string> known, bool dry, int maxAdd,
                            ref int covers, out int refreshed, List<object> fresh,
                            out int skipped, out int unreachable)
    {
        refreshed = 0; skipped = 0; unreachable = 0;

        List<string> vids = CollectJavdbVids();
        if (vids.Count == 0) throw new Exception("无法获取 JavDB 列表页");

        foreach (string vid in vids)
        {
            if (fresh.Count >= maxAdd) break;

            string html = "", baseUrl = "";
            foreach (string b in JavBases)
            {
                try
                {
                    string tmp = Encoding.UTF8.GetString(HttpGet(b + "/v/" + vid, 30000, "over18=1"));
                    if (tmp.Length > 20000 && tmp.IndexOf("movie-panel-info", StringComparison.OrdinalIgnoreCase) >= 0)
                    { html = tmp; baseUrl = b; break; }
                }
                catch { }
            }
            if (string.IsNullOrEmpty(html)) { unreachable++; continue; }

            Dictionary<string, object> item = ParseJavdbDetail(html, baseUrl + "/v/" + vid, dry, ref covers);
            if (item == null) { skipped++; continue; }
            string code = Val(item, "code");
            if (string.IsNullOrEmpty(code)) { skipped++; continue; }

            if (known.Contains(code))
            {
                if (!dry && RefreshExistingFull(localItems, item)) refreshed++;
                continue;
            }

            fresh.Add(item);
            known.Add(code);
        }
    }

    static List<string> CollectJavdbVids()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in JavListPaths)
        {
            foreach (string b in JavBases)
            {
                try
                {
                    string html = Encoding.UTF8.GetString(HttpGet(b + path, 30000, "over18=1"));
                    if (html.Length <= 20000) continue;
                    foreach (Match m in Regex.Matches(html, @"href=""/v/([A-Za-z0-9]{5,10})"""))
                    {
                        string vid = m.Groups[1].Value;
                        if (seen.Add(vid)) result.Add(vid);
                    }
                    break;
                }
                catch { }
            }
        }
        return result;
    }

    static Dictionary<string, object> ParseJavdbDetail(string html, string url, bool dry, ref int covers)
    {
        string code = "";
        Match cm = Regex.Match(html, @"data-clipboard-text=""([^""]+)""");
        if (cm.Success) code = HtmlDecode(cm.Groups[1].Value).Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(code))
        {
            Match c2 = Regex.Match(html, @"<strong>\s*番號[:：]?\s*</strong>([\s\S]*?)</div>", RegexOptions.IgnoreCase);
            if (c2.Success) code = NormalizeCode(StripTags(c2.Groups[1].Value));
        }
        if (string.IsNullOrEmpty(code)) return null;

        string title = "";
        Match tm = Regex.Match(html, @"<strong class=""current-title"">([\s\S]*?)</strong>", RegexOptions.IgnoreCase);
        if (tm.Success) title = StripTags(tm.Groups[1].Value).Trim();
        if (string.IsNullOrEmpty(title))
        {
            Match t2 = Regex.Match(html, @"<h2[^>]*class=""[^""]*title[^""]*""[^>]*>([\s\S]*?)</h2>", RegexOptions.IgnoreCase);
            if (t2.Success) title = StripTags(t2.Groups[1].Value).Trim();
        }
        if (string.IsNullOrEmpty(title)) return null;

        string cover = "";
        Match cov = Regex.Match(html, @"<img[^>]+src=""(https://c\d+\.jdbstatic\.com/covers/[^""]+)""", RegexOptions.IgnoreCase);
        if (cov.Success) cover = HtmlDecode(cov.Groups[1].Value);

        string date = FieldValue(html, "日期");
        string director = FieldValue(html, "導演|导演");
        string maker = FieldValue(html, "片商|發行商|发行商");
        string series = FieldValue(html, "系列");

        string genreText = FieldBlock(html, "類別|类别");
        var genres = new List<string>();
        foreach (Match g in Regex.Matches(StripTags(genreText), @"[^,，]+"))
        {
            string v = g.Value.Trim();
            if (!string.IsNullOrEmpty(v) && !genres.Contains(v)) genres.Add(v);
        }

        string actorBlock = FieldBlock(html, "演員|演员");
        var actors = new List<string>();
        foreach (Match a in Regex.Matches(actorBlock, @"<a[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase))
        {
            string v = StripTags(a.Groups[1].Value).Trim();
            if (!string.IsNullOrEmpty(v) && !actors.Contains(v)) actors.Add(v);
        }
        if (actors.Count == 0)
        {
            foreach (Match a in Regex.Matches(StripTags(actorBlock), @"[^\s,，]+"))
            {
                string v = a.Value.Trim();
                if (!string.IsNullOrEmpty(v) && !actors.Contains(v)) actors.Add(v);
            }
        }

        double score = 0; int votes = 0;
        Match sm = Regex.Match(StripTags(html), @"([\d.]+)\s*分[,，]?\s*由\s*([\d,]+)\s*人評價");
        if (sm.Success)
        {
            double.TryParse(sm.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out score);
            int.TryParse(sm.Groups[2].Value.Replace(",", ""), out votes);
        }

        string shot = CheckDemosaic(code) == "yes" ? DemosaicBase + code + "-demosaic.jpeg" : "";
        string subtitle = FindZhSubtitle(code);

        var item = new Dictionary<string, object>();
        item["actors"] = actors.ToArray();
        item["added_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        item["code"] = code;
        item["comments"] = 0;
        item["cover"] = string.IsNullOrEmpty(cover) ? "" : LocalizeCover(cover, url, ref covers, dry);
        item["date"] = date;
        item["director"] = director;
        item["genres"] = genres.ToArray();
        item["likers"] = 0;
        item["link"] = "";
        item["linkPending"] = true;
        item["linkType"] = "";
        item["links"] = new object[0];
        item["lists"] = 0;
        item["maker"] = maker;
        item["missing"] = false;
        item["pending"] = true;
        item["pending_links"] = new object[0];
        item["people"] = 0;
        item["rawScore"] = score;
        item["score"] = score;
        item["series"] = series;
        item["shot"] = shot;
        item["size"] = 0;
        item["subtitle"] = subtitle;
        item["title"] = title;
        item["title_zh"] = title;
        item["url"] = url;
        item["votes"] = votes;
        item["waiting"] = false;
        item["_source"] = "javdb:detail";
        return item;
    }

    static string FieldBlock(string html, string labels)
    {
        foreach (string label in labels.Split('|'))
        {
            Match m = Regex.Match(html, @"<strong>\s*" + label + @"\s*[:：]?\s*</strong>([\s\S]*?)</div>",
                                  RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (m.Success) return m.Groups[1].Value;
        }
        return "";
    }

    static string FieldValue(string html, string labels)
    {
        return StripTags(FieldBlock(html, labels)).Trim();
    }

    static string NormalizeCode(string s)
    {
        return Regex.Replace((s ?? "").ToLowerInvariant(), @"[^a-z0-9]", "");
    }

    // 去马赛克长图：原作者只把它当作可选 shot 字段，不用来过滤番号
    const string DemosaicBase = "https://cf.javfree.me/HLIC/";

    // yes = 有去马赛克图；no = 明确 404；unreachable = 网络/代理问题
    static string CheckDemosaic(string code)
    {
        string url = DemosaicBase + code.ToUpperInvariant() + "-demosaic.jpeg";
        try
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 6000;
            req.ReadWriteTimeout = 6000;
            req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/157.0.0.0 Safari/537.36";
            req.Headers["Range"] = "bytes=0-0";
            if (!string.IsNullOrEmpty(ProxyUrl)) req.Proxy = new WebProxy(ProxyUrl);
            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                int status = (int)resp.StatusCode;
                string ct = resp.ContentType ?? "";
                return (status == 200 || status == 206) && ct.IndexOf("image", StringComparison.OrdinalIgnoreCase) >= 0 ? "yes" : "no";
            }
        }
        catch (WebException we)
        {
            if (we.Response != null)
            {
                int status = (int)((HttpWebResponse)we.Response).StatusCode;
                return status == 404 ? "no" : "unreachable";
            }
            return "unreachable";
        }
        catch { return "unreachable"; }
    }

    static string FindZhSubtitle(string code)
    {
        string want = NormalizeCode(code);
        if (string.IsNullOrEmpty(want)) return "";
        try
        {
            string searchUrl = "https://www.subtitlecat.com/index.php?search=" + Uri.EscapeDataString(code);
            string html = Encoding.UTF8.GetString(HttpGet(searchUrl, 15000));
            var ups = new List<string>();
            foreach (Match m in Regex.Matches(html, @"href=""(subs/[^""]+)"""))
            {
                string rel = HtmlDecode(m.Groups[1].Value);
                string name = rel.Substring(rel.LastIndexOf('/') + 1);
                if (!want.Contains(NormalizeCode(name))) continue;
                if (name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
                {
                    if (Regex.IsMatch(name, @"zh[-_]?cn|zh[-_]?tw|chs|sehuatang", RegexOptions.IgnoreCase))
                        return "https://www.subtitlecat.com/" + rel;
                    continue;
                }
                ups.Add(rel);
            }
            int tries = 0;
            foreach (string rel in ups)
            {
                if (tries >= 4) break;
                tries++;
                string page = Encoding.UTF8.GetString(HttpGet("https://www.subtitlecat.com/" + rel, 15000));
                foreach (Match s in Regex.Matches(page, @"href=""([^""]+\.srt)""", RegexOptions.IgnoreCase))
                {
                    string srt = HtmlDecode(s.Groups[1].Value);
                    string fname = srt.Substring(srt.LastIndexOf('/') + 1);
                    if (!want.Contains(NormalizeCode(fname))) continue;
                    if (Regex.IsMatch(fname, @"zh[-_]cn|zh[-_]tw|chs", RegexOptions.IgnoreCase))
                        return srt.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? srt : "https://www.subtitlecat.com" + srt;
                }
            }
        }
        catch { }
        return "";
    }

    static bool RefreshExistingFull(IList items, Dictionary<string, object> src)
    {
        bool changed = false;
        string code = Val(src, "code");
        foreach (object o in items)
        {
            var d = o as Dictionary<string, object>;
            if (d == null || !d.ContainsKey("code")) continue;
            if (!string.Equals(Convert.ToString(d["code"]), code, StringComparison.OrdinalIgnoreCase)) continue;

            string[] textKeys = new string[] { "title", "title_zh", "date", "maker", "director", "series", "cover", "shot", "subtitle", "url" };
            foreach (string key in textKeys)
            {
                string v = Val(src, key);
                if (!string.IsNullOrEmpty(v) && !string.Equals(Val(d, key), v, StringComparison.Ordinal))
                { d[key] = v; changed = true; }
            }
            double score = 0, oldScore = 0; int votes = 0, oldVotes = 0;
            double.TryParse(Val(src, "score"), NumberStyles.Any, CultureInfo.InvariantCulture, out score);
            int.TryParse(Val(src, "votes"), out votes);
            double.TryParse(Val(d, "score"), NumberStyles.Any, CultureInfo.InvariantCulture, out oldScore);
            int.TryParse(Val(d, "votes"), out oldVotes);
            if (score > 0 && Math.Abs(oldScore - score) > 0.001) { d["score"] = score; d["rawScore"] = score; changed = true; }
            if (votes > 0 && votes != oldVotes) { d["votes"] = votes; changed = true; }

            string[] listKeys = new string[] { "actors", "genres" };
            foreach (string key in listKeys)
            {
                string v = JoinList(src, key);
                if (!string.IsNullOrEmpty(v) && !string.Equals(JoinList(d, key), v, StringComparison.Ordinal))
                { d[key] = src[key]; changed = true; }
            }
            break;
        }
        return changed;
    }

    static string JoinList(Dictionary<string, object> d, string key)
    {
        if (d == null || !d.ContainsKey(key) || d[key] == null) return "";
        Array arr = d[key] as Array;
        if (arr == null) return Convert.ToString(d[key]);
        var parts = new List<string>();
        foreach (object o in arr) parts.Add(Convert.ToString(o));
        return string.Join(",", parts.ToArray());
    }

    static string Val(Dictionary<string, object> d, string key)
    {
        return d.ContainsKey(key) ? Convert.ToString(d[key]) : "";
    }

    // ---------- 兜底：GitHub 同步结果增量 ----------
    static void ScrapeGithub(IList localItems, HashSet<string> known, bool dry, ref int covers, List<object> fresh)
    {
        string json = FetchRemoteData();
        if (string.IsNullOrEmpty(json)) throw new Exception("无法从 GitHub 获取最新数据");
        JavaScriptSerializer ser = NewSerializer();
        Dictionary<string, object> remote = ser.Deserialize<Dictionary<string, object>>(json);
        if (remote == null || !remote.ContainsKey("items")) throw new Exception("远端数据格式异常");
        IList remoteItems = remote["items"] as IList ?? new object[0];
        foreach (object o in remoteItems)
        {
            var d = o as Dictionary<string, object>;
            if (d == null) continue;
            string code = d.ContainsKey("code") ? Convert.ToString(d["code"]) : "";
            if (string.IsNullOrEmpty(code) || known.Contains(code)) continue;
            string cover = d.ContainsKey("cover") ? Convert.ToString(d["cover"]) : "";
            if (cover.IndexOf("/api/img") < 0) continue;
            string shot = d.ContainsKey("shot") ? Convert.ToString(d["shot"]) : "";
            if (shot.IndexOf("-demosaic.jpeg", StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (dry)
            {
                if (cover.IndexOf("/api/img?w=900") < 0) covers++;
            }
            else
            {
                if (d.ContainsKey("cover")) d["cover"] = LocalizeProxyImage(Convert.ToString(d["cover"]), ref covers);
                if (d.ContainsKey("shot")) d["shot"] = LocalizeProxyImage(Convert.ToString(d["shot"]), ref covers);
            }
            fresh.Add(d);
            known.Add(code);
        }
    }

    static string FetchRemoteData()
    {
        string bust = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        string[] urls = new string[] {
            "https://raw.githubusercontent.com/kangkang4468/jasna-ltx-site/main/data/movies.json",
            "https://fastly.jsdelivr.net/gh/kangkang4468/jasna-ltx-site@main/data/movies.json?v=" + bust,
            "https://cdn.jsdelivr.net/gh/kangkang4468/jasna-ltx-site@main/data/movies.json?v=" + bust
        };
        for (int i = 0; i < urls.Length; i++)
        {
            try
            {
                byte[] b = HttpGet(urls[i], i == 0 ? 12000 : 90000);
                Log("已从 " + new Uri(urls[i]).Host + " 拉取最新数据 " + b.Length + " 字节");
                return Encoding.UTF8.GetString(b);
            }
            catch (Exception ex) { Log("拉取远端数据失败 (" + new Uri(urls[i]).Host + "): " + ex.Message); }
        }
        return "";
    }

    static byte[] HttpGet(string url, int timeout, string cookie)
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = "GET";
        req.Timeout = timeout;
        req.ReadWriteTimeout = timeout;
        req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/157.0.0.0 Safari/537.36";
        req.Accept = "text/html,application/xhtml+xml,application/json,*/*;q=0.8";
        req.Headers["Accept-Language"] = "zh-CN,zh;q=0.9";
        if (!string.IsNullOrEmpty(cookie)) req.Headers["Cookie"] = cookie;
        if (!string.IsNullOrEmpty(ProxyUrl)) req.Proxy = new WebProxy(ProxyUrl);
        using (var resp = (HttpWebResponse)req.GetResponse())
        using (var ms = new MemoryStream())
        {
            resp.GetResponseStream().CopyTo(ms);
            return ms.ToArray();
        }
    }

    static byte[] HttpGet(string url, int timeout)
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = "GET";
        req.Timeout = timeout;
        req.ReadWriteTimeout = timeout;
        req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/157.0.0.0 Safari/537.36";
        req.Accept = "text/html,application/xhtml+xml,application/json,*/*;q=0.8";
        req.Headers["Accept-Language"] = "zh-CN,zh;q=0.9";
        if (!string.IsNullOrEmpty(ProxyUrl)) req.Proxy = new WebProxy(ProxyUrl);
        using (var resp = (HttpWebResponse)req.GetResponse())
        using (var ms = new MemoryStream())
        {
            resp.GetResponseStream().CopyTo(ms);
            return ms.ToArray();
        }
    }

    // ---------- 封面本地化 ----------
    static string LocalizeCover(string orig, string pageUrl, ref int covers, bool dry)
    {
        string key = Md5Hex(orig + "|360|500").Substring(0, 12);
        string rel = "covers/" + key + ".webp";
        string full = Path.Combine(Root, "covers", key + ".webp");
        if (dry) { covers++; return rel; }
        if (!File.Exists(full) || new FileInfo(full).Length < 100)
            DownloadCover(orig, 360, 500, full, pageUrl, ref covers);
        return File.Exists(full) ? rel : orig;
    }

    static string LocalizeProxyImage(string val, ref int covers)
    {
        if (string.IsNullOrEmpty(val) || val.IndexOf("/api/img") < 0) return val;
        int qi = val.IndexOf('?');
        string qs = qi >= 0 ? val.Substring(qi + 1) : "";
        string u = "", w = "360", h = "None";
        foreach (string pair in qs.Split('&'))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0) continue;
            string k = Uri.UnescapeDataString(pair.Substring(0, eq));
            string v = Uri.UnescapeDataString(pair.Substring(eq + 1));
            if (k == "u") u = v;
            else if (k == "w") w = v;
            else if (k == "h") h = v;
        }
        if (string.IsNullOrEmpty(u)) return val;
        if (w == "900") return u;
        string key = Md5Hex(u + "|" + w + "|" + h).Substring(0, 12);
        string rel = "covers/" + key + ".webp";
        string full = Path.Combine(Root, "covers", key + ".webp");
        if (!File.Exists(full) || new FileInfo(full).Length < 100)
            DownloadCover(u, int.Parse(w), h == "None" ? 0 : int.Parse(h), full, u, ref covers);
        return File.Exists(full) ? rel : u;
    }

    static void DownloadCover(string orig, int w, int h, string full, string referer, ref int covers)
    {
        try
        {
            string wurl = "https://wsrv.nl/?w=" + w;
            if (h > 0) wurl += "&h=" + h + "&fit=cover";
            wurl += "&output=webp&q=80&url=" + Uri.EscapeDataString(orig);
            byte[] b = HttpGet(wurl, 45000);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllBytes(full, b);
            covers++;
        }
        catch (Exception ex) { Log("封面下载失败 (" + Path.GetFileName(full) + "): " + ex.Message); }
    }

    static string Md5Hex(string s)
    {
        using (var md5 = MD5.Create())
        {
            byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(s));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }

    static string StripTags(string s)
    {
        return Regex.Replace(HtmlDecode(s ?? ""), @"<[^>]+>", " ").Replace("\r", "").Replace("\n", " ");
    }

    static string HtmlDecode(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("&nbsp;", " ").Replace("&amp;", "&").Replace("&quot;", "\"")
                .Replace("&#39;", "'").Replace("&lt;", "<").Replace("&gt;", ">");
    }

    static JavaScriptSerializer NewSerializer()
    {
        var ser = new JavaScriptSerializer();
        ser.MaxJsonLength = int.MaxValue;
        ser.RecursionLimit = 200;
        return ser;
    }

    static string Quote(string s) { return new JavaScriptSerializer().Serialize(s ?? ""); }

    static void SendJson(NetworkStream ns, string json)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        string header =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            "Content-Length: " + body.Length + "\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        byte[] h = Encoding.ASCII.GetBytes(header);
        ns.Write(h, 0, h.Length);
        ns.Write(body, 0, body.Length);
        ns.Flush();
    }

    static void SendError(NetworkStream ns, int code, string msg)
    {
        string reason = code == 404 ? "Not Found" : (code == 403 ? "Forbidden" : "Internal Server Error");
        byte[] body = Encoding.UTF8.GetBytes(msg);
        string header =
            "HTTP/1.1 " + code + " " + reason + "\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "Content-Length: " + body.Length + "\r\n" +
            "Connection: close\r\n\r\n";
        byte[] h = Encoding.ASCII.GetBytes(header);
        ns.Write(h, 0, h.Length);
        ns.Write(body, 0, body.Length);
        ns.Flush();
    }

    static string GetContentType(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        switch (ext)
        {
            case ".html": case ".htm": return "text/html; charset=utf-8";
            case ".js": return "application/javascript; charset=utf-8";
            case ".css": return "text/css; charset=utf-8";
            case ".json": return "application/json; charset=utf-8";
            case ".webp": return "image/webp";
            case ".jpg": case ".jpeg": return "image/jpeg";
            case ".png": return "image/png";
            case ".gif": return "image/gif";
            case ".svg": return "image/svg+xml";
            case ".ico": return "image/x-icon";
            case ".txt": return "text/plain; charset=utf-8";
            case ".woff": return "font/woff";
            case ".woff2": return "font/woff2";
            case ".map": return "application/json; charset=utf-8";
            default: return "application/octet-stream";
        }
    }
}
