// BSM317 - Yerel DNS sunucusu (C# 5, UDP)
// Kullanım: DNSServer.exe [ip] [port]
// DNSServer.conf dosyasını EXE ile aynı klasöre koyun.
// Komut satırındaki IP ve port, dosyadaki dinleme ayarlarının önüne geçer.
// A, NS, PTR ve ANY sorgularını yerel kayıtlardan cevaplar.
// İnternette adres aramaz. TCP ve özyinelemeli çözümleme desteklenmez.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

class DNSServer
{
    // Varsayılan değerler
    static string ipStr = "127.0.0.3";
    static int port = 53;
    static uint ttl = 300;
    static bool autoPtr = true;

    // Listeler aynı ad için birden fazla A veya NS kaydına izin verir.
    static List<KeyValuePair<string, string>> aRecs = new List<KeyValuePair<string, string>>();    // ad -> ip
    static List<KeyValuePair<string, string>> nsRecs = new List<KeyValuePair<string, string>>();   // bölge -> ns adi
    static List<KeyValuePair<string, string>> ptrRecs = new List<KeyValuePair<string, string>>();  // ip -> ad

    static readonly object consoleLock = new object();
    static UdpClient udp;
    static volatile bool running = true;

    static int Main(string[] args)
    {
        try
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DNSServer.conf");
            LoadConf(path);
            if (args.Length > 2) throw new FormatException("Kullanım: DNSServer.exe [ip] [port]");
            if (args.Length > 0) ipStr = ServerIP(args[0]);
            if (args.Length > 1) port = PortNumber(args[1]);
            udp = new UdpClient(new IPEndPoint(IPAddress.Parse(ipStr), port));
        }
        catch (SocketException ex)
        {
            Console.Error.WriteLine("{0}:{1} dinlenemiyor. Portu ve erişim iznini kontrol edin. {2}", ipStr, port, ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Başlatma hatası: " + ex.Message);
            return 1;
        }

        Console.WriteLine("DNS dinleniyor {0}:{1}", ipStr, port);
        Console.Write(">");
        Thread t = new Thread(ReceiveLoop);
        t.IsBackground = true;
        t.Start();

        while (running)
        {
            string line = Console.ReadLine();
            if (line == null) break;
            string cmd = line.Trim();
            string lower = cmd.ToLowerInvariant();
            if (lower == "exit" || lower == "quit") { running = false; break; }
            else if (lower == "show ip") Console.WriteLine(ipStr);
            else if (lower == "echo" || lower.StartsWith("echo ")) Console.WriteLine(cmd.Length > 5 ? cmd.Substring(5) : "");
            else if (lower == "show records")
            {
                foreach (KeyValuePair<string, string> r in nsRecs) Console.WriteLine("NS  " + r.Key + " " + r.Value);
                foreach (KeyValuePair<string, string> r in aRecs) Console.WriteLine("A   " + r.Key + " " + r.Value);
            }
            else if (cmd.Length > 0) Console.WriteLine("Bilinmeyen komut: " + cmd);
            lock (consoleLock) { Console.Write(">"); }
        }
        running = false;
        udp.Close();
        return 0;
    }

    static void Log(string msg)
    {
        lock (consoleLock)
        {
            Console.WriteLine(msg);
            Console.Write(">");
        }
    }

    static string IPv4(string value)
    {
        string[] parts = value.Split('.');
        byte octet;
        if (parts.Length != 4) throw new FormatException("IPv4 adresi bekleniyor: " + value);
        foreach (string part in parts)
            if (!byte.TryParse(part, out octet) || octet.ToString() != part)
                throw new FormatException("Geçersiz IPv4 adresi: " + value);
        return value;
    }

    static string ServerIP(string value)
    {
        if (!IPAddress.IsLoopback(IPAddress.Parse(IPv4(value))))
            throw new FormatException("Sunucu adresi 127.x.x.x olmalı.");
        return value;
    }

    static int PortNumber(string value)
    {
        int number;
        if (!int.TryParse(value, out number) || number < 1 || number > 65535)
            throw new FormatException("Port 1 ile 65535 arasında olmalı.");
        return number;
    }

    static string Domain(string value)
    {
        string name = Norm(value);
        if (name.Length > 253) throw new FormatException("Alan adı çok uzun.");
        foreach (string label in name.Split('.'))
            if (label.Length < 1 || label.Length > 63 || label.StartsWith("-") ||
                label.EndsWith("-") || !System.Text.RegularExpressions.Regex.IsMatch(label, "^[a-z0-9_-]+$"))
                throw new FormatException("Geçersiz alan adı: " + value);
        return name;
    }

    static void LoadConf(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Ayar dosyası bulunamadı: " + path);
        int lineNo = 0;
        foreach (string raw in File.ReadAllLines(path))
        {
            lineNo++;
            string line = raw.Split('#', ';')[0].Trim();
            if (line == "") continue;
            try
            {
                string[] pair = line.Split('=');
                if (pair.Length != 2) throw new FormatException("anahtar=değer bekleniyor.");
                string key = pair[0].Trim().ToLowerInvariant();
                string val = pair[1].Trim();
                switch (key)
                {
                    case "ip": ipStr = ServerIP(val); break;
                    case "port": port = PortNumber(val); break;
                    case "ttl":
                        if (!uint.TryParse(val, out ttl) || ttl > 2147483647)
                            throw new FormatException("TTL 0 ile 2147483647 arasında olmalı.");
                        break;
                    case "auto_ptr":
                        if (val == "1") autoPtr = true;
                        else if (val == "0") autoPtr = false;
                        else if (!bool.TryParse(val, out autoPtr))
                            throw new FormatException("auto_ptr için 1 veya 0 girin.");
                        break;
                    case "a": case "ns": case "ptr":
                        string[] f = val.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (f.Length != 2) throw new FormatException("Kayıtta iki alan olmalı.");
                        if (key == "a") aRecs.Add(new KeyValuePair<string,string>(Domain(f[0]), IPv4(f[1])));
                        if (key == "ns") nsRecs.Add(new KeyValuePair<string,string>(Domain(f[0]), Domain(f[1])));
                        if (key == "ptr") ptrRecs.Add(new KeyValuePair<string,string>(IPv4(f[0]), Domain(f[1])));
                        break;
                    default: throw new FormatException("Bilinmeyen ayar: " + key);
                }
            }
            catch (FormatException ex)
            {
                throw new FormatException("DNSServer.conf satır " + lineNo + ": " + ex.Message);
            }
        }
        if (aRecs.Count == 0 || nsRecs.Count == 0)
            Console.WriteLine("Uyarı: Projede hem A hem NS kaydı bekleniyor.");
    }

    static string Norm(string s)
    {
        s = s.Trim().ToLowerInvariant();
        if (s.EndsWith(".")) s = s.Substring(0, s.Length - 1);
        return s;
    }

    static void ReceiveLoop()
    {
        while (running)
        {
            try
            {
                IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                byte[] data = udp.Receive(ref remote);
                HandleQuery(data, remote);
            }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex) { if (!running) break; Log("UDP hatası: " + ex.Message); Thread.Sleep(100); }
            catch (Exception ex) { if (!running) break; Log("Hata: " + ex.Message); }
        }
    }

    // Soru çözülemiyorsa yalnızca 12 baytlık DNS başlığı döner.
    static void FormError(byte[] d, IPEndPoint remote, string reason)
    {
        byte[] reply = new byte[12];
        reply[0] = d[0]; reply[1] = d[1]; // İşlem kimliği
        reply[2] = (byte)(0x80 | (d[2] & 0x79)); // QR=1, Opcode ve RD korunur
        reply[3] = 1; // RCODE=1 (FORMERR). Tüm kayıt sayaçları sıfır.
        udp.Send(reply, reply.Length, remote);
        Log("DNS " + remote + " -> FORMERR: " + reason);
    }

    class Answer
    {
        public ushort Type;
        public byte[] Rdata;
        public string Text;      // günlük için
        public string Owner;     // ek kayıt bölümünde kullanılır
    }

    static void HandleQuery(byte[] d, IPEndPoint remote)
    {
        if (d.Length < 12) return;
        int flags = (d[2] << 8) | d[3];
        if ((flags & 0x8000) != 0) return;                 // gelen yanıtı tekrar cevaplama
        int opcode = (flags >> 11) & 0xF;
        int qd = (d[4] << 8) | d[5];
        if (opcode == 0 && qd > 1)
        {
            FormError(d, remote, "Standart sorguda birden fazla soru var.");
            return;
        }
        if (qd == 0) { Log("Soru içermeyen paket atlandı: " + remote); return; }

        // İlk 12 bayt başlık. Sonrasında etiket uzunluğu ve etiket çiftleri var.
        int pos = 12;
        List<string> labels = new List<string>();
        while (true)
        {
            if (pos >= d.Length || pos - 12 >= 255)
            {
                FormError(d, remote, "Alan adı eksik veya çok uzun.");
                return;
            }
            int len = d[pos++];
            if (len == 0) break;
            if (len > 63 || pos + len > d.Length)
            {
                FormError(d, remote, "Geçersiz etiket uzunluğu.");
                return;
            }
            labels.Add(Encoding.ASCII.GetString(d, pos, len));
            pos += len;
        }
        // Adın ardından QTYPE ve QCLASS için ikişer bayt gerekir.
        if (pos + 4 > d.Length)
        {
            FormError(d, remote, "QTYPE veya QCLASS eksik.");
            return;
        }
        int qtype = (d[pos] << 8) | d[pos + 1];
        int qclass = (d[pos + 2] << 8) | d[pos + 3];
        int qEnd = pos + 4;
        string qname = Norm(string.Join(".", labels.ToArray()));

        List<Answer> answers = new List<Answer>();
        List<Answer> additional = new List<Answer>();
        int rcode = 0;

        if (opcode != 0)
            rcode = 4;                                      // NOTIMP
        else if (qclass != 1 && qclass != 255)
            rcode = 5;                                      // REFUSED
        else
        {
            bool known = false;

            if (qtype == 1 || qtype == 255)                 // A (veya ANY)
                foreach (KeyValuePair<string, string> r in aRecs)
                    if (r.Key == qname) answers.Add(MakeA(r.Value));

            if (qtype == 2 || qtype == 255)                 // NS (veya ANY)
            {
                foreach (KeyValuePair<string, string> r in nsRecs)
                {
                    if (r.Key != qname) continue;
                    Answer a = new Answer();
                    a.Type = 2; a.Rdata = EncodeName(r.Value); a.Text = r.Value;
                    answers.Add(a);
                    foreach (KeyValuePair<string, string> ar in aRecs)       // ad sunucusunun ek A kaydı
                        if (ar.Key == r.Value) { Answer g = MakeA(ar.Value); g.Owner = r.Value; additional.Add(g); }
                }
            }

            if (qtype == 12 || qtype == 255)                // PTR
            {
                string target = PtrLookup(qname);
                if (target != null)
                {
                    Answer a = new Answer();
                    a.Type = 12; a.Rdata = EncodeName(target); a.Text = target;
                    answers.Add(a);
                }
            }

            foreach (KeyValuePair<string, string> r in aRecs) if (r.Key == qname) known = true;
            foreach (KeyValuePair<string, string> r in nsRecs) if (r.Key == qname) known = true;
            if (PtrLookup(qname) != null) known = true;

            if (answers.Count == 0 && !known) rcode = 3;    // NXDOMAIN
        }

        // ---- Yanıt paketi ----
        List<byte> resp = new List<byte>();
        resp.Add(d[0]); resp.Add(d[1]);                                      // ID
        int rflags = 0x8000 | (rcode == 0 || rcode == 3 ? 0x0400 : 0) | (flags & 0x7900) | rcode;             // QR, AA, RD kopyası, RCODE
        resp.Add((byte)(rflags >> 8)); resp.Add((byte)rflags);
        resp.Add(0); resp.Add(1);                                            // QDCOUNT
        resp.Add((byte)(answers.Count >> 8)); resp.Add((byte)answers.Count); // ANCOUNT
        resp.Add(0); resp.Add(0);                                            // NSCOUNT
        resp.Add((byte)(additional.Count >> 8)); resp.Add((byte)additional.Count); // ARCOUNT
        for (int i = 12; i < qEnd; i++) resp.Add(d[i]);                      // soru bölümü

        foreach (Answer a in answers) AppendRecord(resp, null, a);
        foreach (Answer a in additional) AppendRecord(resp, a.Owner, a);

        byte[] outp = resp.ToArray();
        udp.Send(outp, outp.Length, remote);

        // ---- log ----
        string tname = qtype == 1 ? "A" : qtype == 2 ? "NS" : qtype == 12 ? "PTR" : qtype == 255 ? "ANY" : "QTYPE" + qtype;
        string result;
        if (rcode == 3) result = "NXDOMAIN";
        else if (rcode == 4) result = "NOTIMP";
        else if (rcode == 5) result = "REFUSED";
        else if (answers.Count == 0) result = "NOERROR (NODATA)";
        else
        {
            List<string> txt = new List<string>();
            foreach (Answer a in answers) txt.Add(a.Text);
            result = string.Join(", ", txt.ToArray());
        }
        Log("DNS sorgusu " + remote + ": " + tname + " " + qname + " -> " + result + " (" + answers.Count + " ans)");
    }

    static Answer MakeA(string ip)
    {
        Answer a = new Answer();
        a.Type = 1;
        // Adres, ayar dosyası okunurken doğrulandı.
        a.Rdata = IPAddress.Parse(ip).GetAddressBytes();
        a.Text = ip;
        return a;
    }

    // ters sorgu: "3.0.0.127.in-addr.arpa" -> 127.0.0.3 -> ad
    static string PtrLookup(string qname)
    {
        const string suffix = ".in-addr.arpa";
        if (!qname.EndsWith(suffix)) return null;
        string[] o = qname.Substring(0, qname.Length - suffix.Length).Split('.');
        if (o.Length != 4) return null;
        string ip = o[3] + "." + o[2] + "." + o[1] + "." + o[0];
        foreach (KeyValuePair<string, string> r in ptrRecs)
            if (r.Key == ip) return r.Value;
        if (autoPtr)
        {
            // Önce ad sunucusuna ait kaydı tercih et (ns1.ex gibi).
            foreach (KeyValuePair<string, string> ns in nsRecs)
                foreach (KeyValuePair<string, string> r in aRecs)
                    if (r.Key == ns.Value && r.Value == ip) return r.Key;
            foreach (KeyValuePair<string, string> r in aRecs)
                if (r.Value == ip) return r.Key;
        }
        return null;
    }

    static void AppendRecord(List<byte> resp, string owner, Answer a)
    {
        if (owner == null) { resp.Add(0xC0); resp.Add(0x0C); }            // soru adına işaretçi
        else resp.AddRange(EncodeName(owner));
        resp.Add((byte)(a.Type >> 8)); resp.Add((byte)a.Type);
        resp.Add(0); resp.Add(1);                                         // CLASS IN
        resp.Add((byte)(ttl >> 24)); resp.Add((byte)(ttl >> 16)); resp.Add((byte)(ttl >> 8)); resp.Add((byte)ttl);
        resp.Add((byte)(a.Rdata.Length >> 8)); resp.Add((byte)a.Rdata.Length);
        resp.AddRange(a.Rdata);
    }

    static byte[] EncodeName(string name)
    {
        List<byte> b = new List<byte>();
        if (name.Length > 0)
            foreach (string label in name.Split('.'))
            {
                byte[] lb = Encoding.ASCII.GetBytes(label);
                b.Add((byte)lb.Length);
                b.AddRange(lb);
            }
        b.Add(0);
        return b.ToArray();
    }
}
