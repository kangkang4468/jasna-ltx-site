using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

class JasnaLocalServer
{
    static string Root;
    static int Port;
    static readonly object ConsoleLock = new object();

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

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("自动打开浏览器失败，请手动复制地址访问: " + ex.Message);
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
            client.SendTimeout = 15000;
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
            string rawUrl = parts[1];
            int q = rawUrl.IndexOf('?');
            if (q >= 0) rawUrl = rawUrl.Substring(0, q);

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
