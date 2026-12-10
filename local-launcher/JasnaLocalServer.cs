using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

class JasnaLocalServer
{
    static string Root;
    static int Port;
    static bool NoBrowser;
    static readonly object ConsoleLock = new object();
    static readonly object UpdateLock = new object();

    static void Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);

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
        Log("关闭这个黑窗口即可停止服务");

        if (!NoBrowser)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log("自动打开浏览器失败，请手动复制地址访问: " + ex.Message);
            }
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
        lock (ConsoleLock)
        {
            Console.WriteLine(msg);
        }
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
            if (!File.Exists(full))
            {
                SendError(ns, 404, "Not Found: " + rawUrl);
                return;
            }

            byte[] data;
            try { data = File.ReadAllBytes(full); }
            catch (Exception ex) { SendError(ns, 500, ex.Message); return; }

            string header =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: " + GetContentType(full) + "\r\n" +
                "Content-Length: " + data.Length + "\r\n" +
                "Cache-Control: no-store\r\n" +
                "Connection: close\r\n" +
                "\r\n";
            byte[] head = Encoding.ASCII.GetBytes(header);
            ns.Write(head, 0, head.Length);
            if (method != "HEAD") ns.Write(data, 0, data.Length);
            ns.Flush();
        }
        catch (Exception ex)
        {
            try { Log("请求处理失败: " + ex.Message); } catch { }
        }
        finally
        {
            try { client.Close(); } catch { }
        }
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
                string json = FetchRemoteData();
                if (string.IsNullOrEmpty(json))
                {
                    SendJson(ns, "{\"ok\":false,\"error\":\"无法从 GitHub 获取最新数据（网络不可达）\"}");
                    return;
                }

                JavaScriptSerializer ser = NewSerializer();
                Dictionary<string, object> remote = ser.Deserialize<Dictionary<string, object>>(json);
                if (remote == null || !remote.ContainsKey("items"))
                {
                    SendJson(ns, "{\"ok\":false,\"error\":\"远端数据格式异常\"}");
                    return;
                }

                string localPath = Path.Combine(Root, "data", "movies.json");
                Dictionary<string, object> local = ser.Deserialize<Dictionary<string, object>>(
                    File.ReadAllText(localPath, Encoding.UTF8));
                if (local == null || !local.ContainsKey("items"))
                {
                    SendJson(ns, "{\"ok\":false,\"error\":\"本地数据格式异常\"}");
                    return;
                }

                IList remoteItems = remote["items"] as IList ?? new object[0];
                IList localItems = local["items"] as IList ?? new object[0];

                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object o in localItems)
                {
                    var d = o as Dictionary<string, object>;
                    if (d != null && d.ContainsKey("code")) known.Add(Convert.ToString(d["code"]));
                }

                var fresh = new List<object>();
                int covers = 0;
                foreach (object o in remoteItems)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    string code = d.ContainsKey("code") ? Convert.ToString(d["code"]) : "";
                    if (string.IsNullOrEmpty(code) || known.Contains(code)) continue;
                    string cover = d.ContainsKey("cover") ? Convert.ToString(d["cover"]) : "";
                    // 只有 GitHub 同步器写入的 /api/img 条目才是新条目；静态封面的旧条目跳过
                    if (cover.IndexOf("/api/img") < 0) continue;

                    if (dry)
                    {
                        if (cover.IndexOf("/api/img?w=900") < 0) covers++;
                    }
                    else
                    {
                        if (d.ContainsKey("cover")) d["cover"] = LocalizeImage(Convert.ToString(d["cover"]), ref covers);
                        if (d.ContainsKey("shot")) d["shot"] = LocalizeImage(Convert.ToString(d["shot"]), ref covers);
                    }
                    fresh.Add(d);
                    known.Add(code);
                }

                int total = localItems.Count + fresh.Count;
                if (!dry && fresh.Count > 0)
                {
                    var list = new List<object>();
                    foreach (object old in localItems) list.Add(old);
                    list.InsertRange(0, fresh);
                    local["items"] = list.ToArray();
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
                    ",\"newItems\":" + fresh.Count + ",\"coversDownloaded\":" + covers +
                    ",\"total\":" + total + "}");
            }
            catch (Exception ex)
            {
                SendJson(ns, "{\"ok\":false,\"error\":" + Quote(ex.Message) + "}");
            }
        }
    }

    static JavaScriptSerializer NewSerializer()
    {
        var ser = new JavaScriptSerializer();
        ser.MaxJsonLength = int.MaxValue;
        ser.RecursionLimit = 200;
        return ser;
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
            catch (Exception ex)
            {
                Log("拉取远端数据失败 (" + new Uri(urls[i]).Host + "): " + ex.Message);
            }
        }
        return "";
    }

    static byte[] HttpGet(string url, int timeout)
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = "GET";
        req.Timeout = timeout;
        req.ReadWriteTimeout = timeout;
        req.UserAgent = "Mozilla/5.0";
        req.Accept = "application/json,text/plain,*/*";
        using (var resp = (HttpWebResponse)req.GetResponse())
        using (var ms = new MemoryStream())
        {
            resp.GetResponseStream().CopyTo(ms);
            return ms.ToArray();
        }
    }

    static string LocalizeImage(string val, ref int downloaded)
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
        if (w == "900") return u;   // 长截图保持原站直链

        string key = Md5Hex(u + "|" + w + "|" + h).Substring(0, 12);
        string rel = "covers/" + key + ".webp";
        string full = Path.Combine(Root, "covers", key + ".webp");
        if (!File.Exists(full) || new FileInfo(full).Length < 100)
        {
            try
            {
                string wurl = "https://wsrv.nl/?w=" + w;
                if (h != "None") wurl += "&h=" + h + "&fit=cover";
                wurl += "&output=webp&q=80&url=" + Uri.EscapeDataString(u);
                byte[] b = HttpGet(wurl, 45000);
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                File.WriteAllBytes(full, b);
                downloaded++;
            }
            catch (Exception ex)
            {
                Log("封面下载失败 (" + key + "): " + ex.Message);
            }
        }
        return File.Exists(full) ? rel : u;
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

    static string Quote(string s)
    {
        return new JavaScriptSerializer().Serialize(s ?? "");
    }

    static void SendJson(NetworkStream ns, string json)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        string header =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            "Content-Length: " + body.Length + "\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n" +
            "\r\n";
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
            "Connection: close\r\n" +
            "\r\n";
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
            case ".html":
            case ".htm": return "text/html; charset=utf-8";
            case ".js": return "application/javascript; charset=utf-8";
            case ".css": return "text/css; charset=utf-8";
            case ".json": return "application/json; charset=utf-8";
            case ".webp": return "image/webp";
            case ".jpg":
            case ".jpeg": return "image/jpeg";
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
