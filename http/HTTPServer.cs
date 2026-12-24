// HTTPServer.cs  -  BSM317 Bilgisayar Aglari Projesi  (C# 5 uyumlu, tek dosya)
//
// Kullanim : HTTPServer [ip] [port]
// Konfig.  : HTTPServer.conf  (ip, port, root, index, require_host)
// Oncelik  : komut satiri argumani > konfigurasyon dosyasi > varsayilan deger
//
// Desteklenen metotlar : GET, HEAD  (diger gecerli metotlar icin 405)
// Durum kodlari        : 200 OK, 400 Bad Request, 404 Not Found (+405 Method Not Allowed)
// Baglanti             : her cevaptan sonra "Connection: close" (keep-alive desteklenmez)
//
// root dizini goreceli verilirse konfigurasyon dosyasinin bulundugu dizine gore cozulur.
// root dizini yoksa olusturulur ve ornek bir index.html yazilir.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

class HTTPServer
{
    // ---- Varsayilan degerler ----
    static string ipStr = "127.0.0.4";
    static int port = 80;
    static string rootStr = "www";
    static string indexName = "index.html";
    static bool requireHost = false;     // HTTP/1.1'de Host basligi zorunlu olsun mu (RFC 7230)

    static string rootFull;
    static readonly object consoleLock = new object();
    static TcpListener listener;
    static volatile bool running = true;

    static void Main(string[] args)
    {
        string confPath = FindFile("HTTPServer.conf");
        Dictionary<string, string> conf = ReadConf(confPath);
        string v;
        int p;
        if (conf.TryGetValue("ip", out v)) ipStr = v;
        if (conf.TryGetValue("port", out v) && int.TryParse(v, out p)) port = p;
        if (conf.TryGetValue("root", out v)) rootStr = v;
        if (conf.TryGetValue("index", out v)) indexName = v;
        if (conf.TryGetValue("require_host", out v)) requireHost = (v == "1" || v.ToLower() == "true");
        if (args.Length > 0) ipStr = args[0];
        if (args.Length > 1 && int.TryParse(args[1], out p)) port = p;

        string baseDir = Path.GetDirectoryName(Path.GetFullPath(confPath));
        rootFull = Path.GetFullPath(Path.IsPathRooted(rootStr) ? rootStr : Path.Combine(baseDir, rootStr));
        EnsureSampleSite();

        IPAddress ip;
        if (!IPAddress.TryParse(ipStr, out ip)) { Console.WriteLine("Gecersiz IP adresi: " + ipStr); return; }
        try
        {
            listener = new TcpListener(ip, port);
            listener.Start();
        }
        catch (Exception ex)
        {
            Console.WriteLine("Dinleme baslatilamadi (" + ip + ":" + port + "): " + ex.Message);
            return;
        }

        Console.WriteLine("HTTP listening on {0}:{1} (Root: {2})", ip, port, rootFull);
        Console.Write(">");

        Thread t = new Thread(AcceptLoop);
        t.IsBackground = true;
        t.Start();

        while (running)
        {
            string line = Console.ReadLine();
            if (line == null) break;
            string cmd = line.Trim();
            string lower = cmd.ToLower();
            if (lower == "exit" || lower == "quit") { running = false; break; }
            else if (lower == "show ip") Console.WriteLine(ipStr);
            else if (lower == "echo" || lower.StartsWith("echo ")) Console.WriteLine(cmd.Length > 5 ? cmd.Substring(5) : "");
            else if (cmd.Length > 0) Console.WriteLine("Unknown command: " + cmd);
            lock (consoleLock) { Console.Write(">"); }
        }
        try { listener.Stop(); } catch { }
    }

    static void Log(string msg)
    {
        lock (consoleLock)
        {
            Console.WriteLine(msg);
            Console.Write(">");
        }
    }

    static void EnsureSampleSite()
    {
        try
        {
            if (!Directory.Exists(rootFull)) Directory.CreateDirectory(rootFull);
            string idx = Path.Combine(rootFull, indexName);
            if (!File.Exists(idx))
                File.WriteAllText(idx,
                    "<!DOCTYPE html>\r\n<html><head><meta charset=\"utf-8\"><title>www.ex</title></head>\r\n" +
                    "<body><h1>www.ex calisiyor</h1>\r\n<p>HTTPServer tarafindan sunulan " + indexName + " dosyasi.</p>\r\n" +
                    "</body></html>\r\n", new UTF8Encoding(false));
        }
        catch { }
    }

    static void AcceptLoop()
    {
        while (running)
        {
            try
            {
                TcpClient c = listener.AcceptTcpClient();
                ThreadPool.QueueUserWorkItem(HandleClient, c);
            }
            catch (Exception) { if (!running) break; }
        }
    }

    // ---------------- Istek isleme ----------------
    static void HandleClient(object state)
    {
        TcpClient c = (TcpClient)state;
        string remote = c.Client.RemoteEndPoint.ToString();
        try
        {
            c.ReceiveTimeout = 5000;
            NetworkStream ns = c.GetStream();

            byte[] buf = new byte[16384];
            int total = 0;
            string method = null, target = null, version = null;
            bool requestLineOk = false;
            bool headersDone = false;
            bool bad = false;

            while (!headersDone && !bad)
            {
                if (total >= buf.Length) { bad = true; break; }   // cok buyuk baslik
                int n;
                try { n = ns.Read(buf, total, buf.Length - total); }
                catch (IOException) { return; }                    // zaman asimi / kopma: sessizce kapat
                if (n <= 0) return;
                total += n;

                string text = Encoding.ASCII.GetString(buf, 0, total);

                // Ilk satir tamamlandiysa hemen dogrula (telnet ile bozuk istek yazilinca beklemeden 400)
                if (!requestLineOk)
                {
                    int nl = text.IndexOf('\n');
                    if (nl >= 0)
                    {
                        string first = text.Substring(0, nl).TrimEnd('\r');
                        if (!ParseRequestLine(first, out method, out target, out version)) { bad = true; break; }
                        requestLineOk = true;
                    }
                }

                if (requestLineOk && (text.Contains("\r\n\r\n") || text.Contains("\n\n")))
                {
                    headersDone = true;
                    if (!ValidateHeaders(text, version)) bad = true;
                }
            }

            if (bad || !requestLineOk)
            {
                SendResponse(ns, 400, "Bad Request", null, false);
                Log("HTTP (bad request) from " + remote + " -> 400");
                return;
            }

            bool head = (method == "HEAD");
            if (method != "GET" && !head)
            {
                SendResponse(ns, 405, "Method Not Allowed", null, false);
                Log("HTTP " + method + " " + target + " from " + remote + " -> 405");
                return;
            }

            // hedef yolu coz
            string path = target;
            int q = path.IndexOfAny(new char[] { '?', '#' });
            if (q >= 0) path = path.Substring(0, q);
            if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                int s = path.IndexOf('/', 7);
                path = s >= 0 ? path.Substring(s) : "/";
            }

            string file = MapPath(path);
            if (file == null)
            {
                SendResponse(ns, 404, "Not Found", null, head);
                Log("HTTP " + method + " " + target + " from " + remote + " -> 404");
                return;
            }

            byte[] body;
            try { body = File.ReadAllBytes(file); }
            catch (Exception)
            {
                SendResponse(ns, 404, "Not Found", null, head);
                Log("HTTP " + method + " " + target + " from " + remote + " -> 404");
                return;
            }

            SendResponse(ns, 200, "OK", new FileBody(body, ContentType(file)), head);
            Log("HTTP " + method + " " + target + " from " + remote + " -> 200 (" + body.Length + " bytes)");
        }
        catch (Exception) { }
        finally
        {
            try { c.Close(); } catch { }
        }
    }

    class FileBody
    {
        public byte[] Data;
        public string Type;
        public FileBody(byte[] d, string t) { Data = d; Type = t; }
    }

    static bool ParseRequestLine(string line, out string method, out string target, out string version)
    {
        method = target = version = null;
        string[] parts = line.Split(' ');
        if (parts.Length != 3) return false;
        method = parts[0]; target = parts[1]; version = parts[2];
        if (method.Length == 0) return false;
        foreach (char ch in method) if (ch < 'A' || ch > 'Z') return false;
        if (!(target.StartsWith("/") || target.StartsWith("http://", StringComparison.OrdinalIgnoreCase))) return false;
        if (version != "HTTP/1.0" && version != "HTTP/1.1") return false;
        return true;
    }

    static bool ValidateHeaders(string text, string version)
    {
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        bool hasHost = false;
        for (int i = 1; i < lines.Length; i++)
        {
            string l = lines[i];
            if (l.Length == 0) break;                         // basliklarin sonu
            if (l[0] == ' ' || l[0] == '\t') return false;
            int c = l.IndexOf(':');
            if (c <= 0) return false;
            string name = l.Substring(0, c);
            if (name.IndexOf(' ') >= 0) return false;
            if (name.ToLower() == "host") hasHost = true;
        }
        if (requireHost && version == "HTTP/1.1" && !hasHost) return false;
        return true;
    }

    // URL yolunu dosya sistemine esle; bulunamazsa/kok disina cikarsa null
    static string MapPath(string urlPath)
    {
        try
        {
            string rel = Uri.UnescapeDataString(urlPath).Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            string full = Path.GetFullPath(Path.Combine(rootFull, rel));
            string rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar.ToString()) ? rootFull : rootFull + Path.DirectorySeparatorChar;
            if (full != rootFull && !full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)) return null;   // dizin disina cikma engeli
            if (Directory.Exists(full)) full = Path.Combine(full, indexName);
            return File.Exists(full) ? full : null;
        }
        catch (Exception) { return null; }
    }

    static void SendResponse(NetworkStream ns, int code, string reason, FileBody fb, bool headOnly)
    {
        byte[] body;
        string ctype;
        if (fb != null) { body = fb.Data; ctype = fb.Type; }
        else
        {
            string html = "<html><head><title>" + code + " " + reason + "</title></head><body><h1>" + code + " " + reason + "</h1></body></html>";
            body = Encoding.UTF8.GetBytes(html);
            ctype = "text/html; charset=utf-8";
        }

        StringBuilder sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(reason).Append("\r\n");
        sb.Append("Date: ").Append(DateTime.UtcNow.ToString("r", System.Globalization.CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Server: BSM317-HTTPServer/1.0\r\n");
        sb.Append("Content-Type: ").Append(ctype).Append("\r\n");
        sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        if (code == 405) sb.Append("Allow: GET, HEAD\r\n");
        sb.Append("Connection: close\r\n\r\n");

        try
        {
            byte[] h = Encoding.ASCII.GetBytes(sb.ToString());
            ns.Write(h, 0, h.Length);
            if (!headOnly) ns.Write(body, 0, body.Length);
            ns.Flush();
        }
        catch (Exception) { }
    }

    static string ContentType(string file)
    {
        switch (Path.GetExtension(file).ToLower())
        {
            case ".html": case ".htm": return "text/html; charset=utf-8";
            case ".css": return "text/css";
            case ".js": return "application/javascript";
            case ".json": return "application/json";
            case ".txt": return "text/plain; charset=utf-8";
            case ".xml": return "application/xml";
            case ".png": return "image/png";
            case ".jpg": case ".jpeg": return "image/jpeg";
            case ".gif": return "image/gif";
            case ".svg": return "image/svg+xml";
            case ".ico": return "image/x-icon";
            case ".webp": return "image/webp";
            case ".pdf": return "application/pdf";
            default: return "application/octet-stream";
        }
    }

    // ---------- Yardimcilar ----------
    static string FindFile(string name)
    {
        string p = Path.Combine(Directory.GetCurrentDirectory(), name);
        if (File.Exists(p)) return p;
        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name);
    }

    static Dictionary<string, string> ReadConf(string path)
    {
        Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return d;
        foreach (string raw in File.ReadAllLines(path))
        {
            string l = raw.Trim();
            if (l.Length == 0 || l.StartsWith("#") || l.StartsWith(";")) continue;
            int i = l.IndexOf('=');
            if (i <= 0) continue;
            d[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim();
        }
        return d;
    }
}
