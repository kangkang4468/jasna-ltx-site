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
            }
        }

        Root = Path.GetFullPath(rootArg).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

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
                File.ReadAllText(Path.Combine(Root, "data", "movies.json"), Encoding.UTF8));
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
                string localPath = Path.Combine(Root, "data", "movies.json");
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
                    source = "ltx:javdb+nyaa+demosaic";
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

    // ---------- Jasna-LTX 专属增量：Nyaa LTX 种子 + JavDB 元数据 + 去马赛克校验 ----------
    static readonly string[] NyaaUrls = new string[] {
        "https://sukebei.nyaa.si/?page=rss&q=LTX&c=2_2&f=0",
        "https://sukebei.nyaa.si/?page=rss&q=LTX",
        "https://nyaa.si/?page=rss&q=LTX&c=2_2&f=0"
    };
    const string DemosaicBase = "https://cf.javfree.me/HLIC/";

    static void ScrapeJavdb(IList localItems, HashSet<string> known, bool dry, int maxAdd,
                            ref int covers, out int refreshed, List<object> fresh,
                            out int skipped, out int unreachable)
    {
        refreshed = 0; skipped = 0; unreachable = 0;
        int checkedCnt = 0;

        // JavDB 元数据（番号 -> 标题/封面/日期/评分）
        var meta = BuildJavdbMeta();

        // 候选优先来自 Nyaa 的 LTX 种子，其次才是 JavDB 列表
        var nyaa = ScrapeNyaaCandidates();
        var order = new List<string>();
        foreach (var n in nyaa) if (!order.Contains(n["code"])) order.Add(n["code"]);
        foreach (var k in meta.Keys) if (!order.Contains(k)) order.Add(k);
        if (order.Count == 0) throw new Exception("没有找到任何候选番号（Nyaa 与 JavDB 都不可用）");

        foreach (string code in order)
        {
            if (fresh.Count >= maxAdd) break;
            if (checkedCnt >= 24) break;
            checkedCnt++;

            string shot = DemosaicBase + code.ToUpperInvariant() + "-demosaic.jpeg";
            string dres = CheckDemosaic(code);
            if (dres == "unreachable") { unreachable++; continue; }
            if (dres == "no") { skipped++; continue; }

            string title = "", date = "", url = "", coverOrig = "";
            double score = 0; int votes = 0;
            Dictionary<string, object> m = null;
            if (meta.ContainsKey(code)) m = meta[code] as Dictionary<string, object>;
            if (m != null)
            {
                title = Val(m, "title"); date = Val(m, "date");
                url = Val(m, "url"); coverOrig = Val(m, "_coverOrig");
                double.TryParse(Val(m, "score"), NumberStyles.Any, CultureInfo.InvariantCulture, out score);
                int.TryParse(Val(m, "votes"), out votes);
            }
            else
            {
                foreach (var n in nyaa)
                    if (n["code"] == code) { title = n["title"]; break; }
                url = NyaaUrls[0].Split(new string[] { "?" }, StringSplitOptions.None)[0] + "/?q=LTX&c=2_2";
            }

            if (known.Contains(code))
            {
                if (!dry && RefreshExisting(localItems, code, title, date, score, votes, shot)) refreshed++;
                continue;
            }

            var item = NewItemTemplate(code, title);
            item["cover"] = string.IsNullOrEmpty(coverOrig) ? "" : LocalizeCover(coverOrig, url, ref covers, dry);
            item["date"] = date;
            item["rawScore"] = score;
            item["score"] = score;
            item["shot"] = shot;
            item["title"] = title;
            item["title_zh"] = title;
            item["url"] = url;
            item["votes"] = votes;
            item["_source"] = "ltx:demosaic";

            // Nyaa 种子链接直接落到 link 字段，方便下载器联动
            foreach (var n in nyaa)
            {
                if (n["code"] != code) continue;
                string link = n["link"];
                if (!string.IsNullOrEmpty(link))
                {
                    item["link"] = link;
                    item["linkType"] = link.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) ? "magnet" : "ed2k";
                    item["linkPending"] = false;
                    item["size"] = n["size"];
                    item["_source"] = "nyaa:ltx+demosaic";
                }
                break;
            }

            fresh.Add(item);
            known.Add(code);
        }
    }

    static Dictionary<string, object> BuildJavdbMeta()
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var pages = new List<string>();
        foreach (string path in JavPaths)
        {
            foreach (string b in JavBases)
            {
                try
                {
                    string html = Encoding.UTF8.GetString(HttpGet(b + path, 30000));
                    if (html.Length > 20000) { pages.Add(html); break; }
                }
                catch { }
            }
        }
        if (pages.Count == 0) return result;

        Regex cardRe = new Regex(
            @"<div class=""item"">\s*<a href=""/v/([A-Za-z0-9]{5,10})""[^>]*>(.*?)</a>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Regex titleRe = new Regex(@"<div class=""video-title"">\s*<strong>(.*?)</strong>(.*?)</div>", RegexOptions.Singleline);
        Regex coverRe = new Regex(@"<img[^>]+src=""(https://c\d+\.jdbstatic\.com/covers/[^""]+)""", RegexOptions.IgnoreCase);
        Regex dateRe = new Regex(@"<div class=""meta"">\s*([0-9-]{8,10})", RegexOptions.Singleline);
        Regex scoreRe = new Regex(@"([\d.]+)\s*分[,，]?\s*由\s*([\d,]+)\s*人評價", RegexOptions.Singleline);

        foreach (string page in pages)
        {
            foreach (Match card in cardRe.Matches(page))
            {
                string vid = card.Groups[1].Value;
                string body = card.Groups[2].Value;
                string code = "", title = "";
                Match tm = titleRe.Match(body);
                if (tm.Success)
                {
                    code = StripTags(tm.Groups[1].Value).Trim().ToUpperInvariant();
                    title = StripTags(tm.Groups[2].Value).Trim();
                }
                if (string.IsNullOrEmpty(code) || result.ContainsKey(code)) continue;
                Match cm = coverRe.Match(body);
                Match dm = dateRe.Match(body);
                double score = 0; int votes = 0;
                Match sm = scoreRe.Match(StripTags(body));
                if (sm.Success)
                {
                    double.TryParse(sm.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out score);
                    int.TryParse(sm.Groups[2].Value.Replace(",", ""), out votes);
                }
                var m = new Dictionary<string, object>();
                m["title"] = title;
                m["date"] = dm.Success ? dm.Groups[1].Value.Trim() : "";
                m["score"] = score;
                m["votes"] = votes;
                m["url"] = JavBases[0] + "/v/" + vid;
                m["_coverOrig"] = cm.Success ? HtmlDecode(cm.Groups[1].Value) : "";
                result[code] = m;
            }
        }
        return result;
    }

    static List<Dictionary<string, string>> ScrapeNyaaCandidates()
    {
        var result = new List<Dictionary<string, string>>();
        foreach (string url in NyaaUrls)
        {
            try
            {
                string xml = Encoding.UTF8.GetString(HttpGet(url, 20000));
                if (xml.IndexOf("<item>") < 0) continue;
                foreach (Match block in Regex.Matches(xml, @"<item>[\s\S]*?</item>"))
                {
                    string title = XmlTag(block.Value, "title");
                    string link = XmlTag(block.Value, "link");
                    string size = "";
                    Match sz = Regex.Match(block.Value, @"size[^<]*<[^>]*>([^<]+)");
                    if (sz.Success) size = sz.Groups[1].Value.Trim();
                    string code = ExtractCode(title);
                    if (string.IsNullOrEmpty(code)) continue;
                    var d = new Dictionary<string, string>();
                    d["code"] = code; d["title"] = title; d["link"] = link; d["size"] = size;
                    result.Add(d);
                }
                if (result.Count > 0) break;
            }
            catch { }
        }
        return result;
    }

    static string XmlTag(string xml, string tag)
    {
        Match m = Regex.Match(xml, @"<" + tag + @">([\s\S]*?)</" + tag + @">");
        if (!m.Success) return "";
        string s = m.Groups[1].Value;
        Match cd = Regex.Match(s, @"<!\[CDATA\[([\s\S]*?)\]\]>");
        if (cd.Success) s = cd.Groups[1].Value;
        return HtmlDecode(s).Trim();
    }

    static string ExtractCode(string title)
    {
        Match m = Regex.Match(title ?? "", @"\b([A-Za-z]{2,6}[-_]?\d{2,5})\b");
        if (!m.Success) return "";
        return m.Groups[1].Value.Replace('_', '-').ToUpperInvariant();
    }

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

    static Dictionary<string, object> NewItemTemplate(string code, string title)
    {
        var item = new Dictionary<string, object>();
        item["actors"] = new string[0];
        item["added_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        item["code"] = code;
        item["comments"] = 0;
        item["cover"] = "";
        item["date"] = "";
        item["director"] = "";
        item["genres"] = new string[0];
        item["likers"] = 0;
        item["link"] = "";
        item["linkPending"] = true;
        item["linkType"] = "";
        item["links"] = new object[0];
        item["lists"] = 0;
        item["maker"] = "";
        item["missing"] = false;
        item["pending"] = true;
        item["pending_links"] = new object[0];
        item["people"] = 0;
        item["rawScore"] = 0.0;
        item["score"] = 0.0;
        item["series"] = "";
        item["shot"] = "";
        item["size"] = 0;
        item["subtitle"] = "";
        item["title"] = title ?? "";
        item["title_zh"] = title ?? "";
        item["url"] = "";
        item["votes"] = 0;
        item["waiting"] = false;
        return item;
    }

    static bool RefreshExisting(IList items, string code, string title, string date, double score, int votes, string shot)
    {
        bool changed = false;
        foreach (object o in items)
        {
            var d = o as Dictionary<string, object>;
            if (d == null || !d.ContainsKey("code")) continue;
            if (!string.Equals(Convert.ToString(d["code"]), code, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(title) && !string.Equals(Val(d, "title"), title, StringComparison.Ordinal))
            { d["title"] = title; changed = true; }
            if (!string.IsNullOrEmpty(date) && !string.Equals(Val(d, "date"), date, StringComparison.Ordinal))
            { d["date"] = date; changed = true; }
            double oldScore = 0; int oldVotes = 0;
            double.TryParse(Val(d, "score"), NumberStyles.Any, CultureInfo.InvariantCulture, out oldScore);
            int.TryParse(Val(d, "votes"), out oldVotes);
            if (score > 0 && Math.Abs(oldScore - score) > 0.001) { d["score"] = score; d["rawScore"] = score; changed = true; }
            if (votes > 0 && votes != oldVotes) { d["votes"] = votes; changed = true; }
            if (!string.IsNullOrEmpty(shot) && !string.Equals(Val(d, "shot"), shot, StringComparison.Ordinal))
            { d["shot"] = shot; changed = true; }
            break;
        }
        return changed;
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
