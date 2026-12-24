// DHCPServer.cs  -  BSM317 Bilgisayar Aglari Projesi  (C# 5 uyumlu, tek dosya)
//
// Kullanim : DHCPServer [ip] [port]
// Konfig.  : DHCPServer.conf
//            ip, port, pool_start, pool_end, lease_seconds, subnet_mask, gateway, dns, offer_hold_seconds
// Oncelik  : komut satiri argumani > konfigurasyon dosyasi > varsayilan deger
//
// AG MIMARISI KISITI ve COZUMU:
//   Gercek DHCP'de istemci henuz IP'si olmadigi icin 0.0.0.0:68'den 255.255.255.255:67'ye
//   BROADCAST yayar, sunucu da cevabi broadcast ile (ya da chaddr'e unicast) verir.
//   Burada tum makineler ayni bilgisayarda (127.0.0.0/8 loopback) calistigi icin broadcast
//   yoktur ve birden fazla istemci ayni 68 portunu kullanamaz. Cozum: istemci mesajlari
//   sunucunun bilinen adresine (127.0.0.2:67) UNICAST gonderir, sunucu cevabi paketin
//   geldigi kaynak IP:port'a (istemcinin gecici portu) UNICAST yollar. Paket formati
//   (BOOTP/DHCP, RFC 2131/2132) aynen korunur.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

class DHCPServer
{
    // ---- Varsayilan degerler ----
    static string ipStr = "127.0.0.2";
    static int port = 67;
    static string poolStartStr = "127.0.0.100";
    static string poolEndStr = "127.0.0.150";
    static int leaseSeconds = 3600;
    static string maskStr = "255.255.255.0";
    static string gatewayStr = "127.0.0.1";
    static string dnsStr = "127.0.0.3";
    static int offerHold = 60;       // OFFER'in rezerve kaldigi sure (sn)

    class Lease
    {
        public string Mac;
        public uint Ip;
        public DateTime Expiry;      // UTC
        public bool Confirmed;       // ACK verildi mi?
    }

    class DhcpMsg
    {
        public byte Op;
        public byte[] Xid, Flags, Ciaddr, Yiaddr, Mac;
        public int Type;
        public Dictionary<byte, byte[]> Opts = new Dictionary<byte, byte[]>();
    }

    static readonly object sync = new object();
    static readonly object consoleLock = new object();
    static Dictionary<string, Lease> leases = new Dictionary<string, Lease>();
    static UdpClient udp;
    static volatile bool running = true;
    static IPAddress serverIp;
    static uint poolStart, poolEnd;
    static IPAddress maskIp, gatewayIp, dnsIp;

    static void Main(string[] args)
    {
        Dictionary<string, string> conf = ReadConf(FindFile("DHCPServer.conf"));
        string v;
        int n;
        if (conf.TryGetValue("ip", out v)) ipStr = v;
        if (conf.TryGetValue("port", out v) && int.TryParse(v, out n)) port = n;
        if (conf.TryGetValue("pool_start", out v)) poolStartStr = v;
        if (conf.TryGetValue("pool_end", out v)) poolEndStr = v;
        if (conf.TryGetValue("lease_seconds", out v) && int.TryParse(v, out n) && n > 0) leaseSeconds = n;
        if (conf.TryGetValue("subnet_mask", out v)) maskStr = v;
        if (conf.TryGetValue("gateway", out v)) gatewayStr = v;
        if (conf.TryGetValue("dns", out v)) dnsStr = v;
        if (conf.TryGetValue("offer_hold_seconds", out v) && int.TryParse(v, out n) && n > 0) offerHold = n;
        if (args.Length > 0) ipStr = args[0];
        if (args.Length > 1 && int.TryParse(args[1], out n)) port = n;

        IPAddress ps, pe;
        if (!IPAddress.TryParse(ipStr, out serverIp) ||
            !IPAddress.TryParse(poolStartStr, out ps) || !IPAddress.TryParse(poolEndStr, out pe) ||
            !IPAddress.TryParse(maskStr, out maskIp) || !IPAddress.TryParse(gatewayStr, out gatewayIp) ||
            !IPAddress.TryParse(dnsStr, out dnsIp))
        {
            Console.WriteLine("Konfigurasyonda gecersiz IP adresi var.");
            return;
        }
        poolStart = ToUInt(ps.GetAddressBytes());
        poolEnd = ToUInt(pe.GetAddressBytes());
        if (poolEnd < poolStart)
        {
            Console.WriteLine("pool_end, pool_start'tan kucuk olamaz.");
            return;
        }

        try
        {
            udp = new UdpClient(new IPEndPoint(serverIp, port));
            try { udp.Client.IOControl(-1744830452, new byte[] { 0 }, null); } catch { } // SIO_UDP_CONNRESET kapat
        }
        catch (Exception ex)
        {
            Console.WriteLine("Dinleme baslatilamadi (" + serverIp + ":" + port + "): " + ex.Message);
            return;
        }

        Console.WriteLine("DHCP listening on UDP :{0} (Pool: {1} - {2})", port, poolStartStr, poolEndStr);
        Console.Write(">");

        Thread t = new Thread(ReceiveLoop);
        t.IsBackground = true;
        t.Start();

        while (running)
        {
            string line = Console.ReadLine();
            if (line == null) break;
            string cmd = line.Trim();
            string lower = cmd.ToLower();
            if (lower == "exit" || lower == "quit") { running = false; break; }
            else if (lower == "show ip") Console.WriteLine(serverIp);
            else if (lower == "echo" || lower.StartsWith("echo ")) Console.WriteLine(cmd.Length > 5 ? cmd.Substring(5) : "");
            else if (lower == "show leases") ShowLeases();
            else if (cmd.Length > 0) Console.WriteLine("Unknown command: " + cmd);
            lock (consoleLock) { Console.Write(">"); }
        }
        try { udp.Close(); } catch { }
    }

    static void Log(string msg)
    {
        lock (consoleLock)
        {
            Console.WriteLine(msg);
            Console.Write(">");
        }
    }

    static void ShowLeases()
    {
        lock (sync)
        {
            PurgeExpired();
            foreach (Lease l in leases.Values)
            {
                if (!l.Confirmed) continue;
                Console.WriteLine("{0} -> {1} (UTC exp: {2})", l.Mac, UIntToIp(l.Ip), l.Expiry.ToString("HH:mm:ss"));
            }
        }
    }

    static void ReceiveLoop()
    {
        while (running)
        {
            try
            {
                IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                byte[] data = udp.Receive(ref remote);
                HandlePacket(data, remote);
            }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (!running) break; }
            catch (Exception ex) { if (!running) break; Log("Hata: " + ex.Message); }
        }
    }

    // ---------------- DHCP mantigi ----------------
    static void HandlePacket(byte[] data, IPEndPoint remote)
    {
        DhcpMsg m = Parse(data);
        if (m == null || m.Op != 1) return;       // sadece BOOTREQUEST
        string mac = MacToString(m.Mac);

        lock (sync)
        {
            PurgeExpired();
            switch (m.Type)
            {
                case 1: // DISCOVER
                    {
                        uint ip = FindIpFor(mac);
                        if (ip == 0)
                        {
                            Log("DHCPDISCOVER from " + mac + " -> havuzda bos adres yok (yanit yok)");
                            return;
                        }
                        Lease l = new Lease();
                        l.Mac = mac; l.Ip = ip; l.Confirmed = false;
                        l.Expiry = DateTime.UtcNow.AddSeconds(offerHold);
                        Lease old;
                        if (leases.TryGetValue(mac, out old) && old.Confirmed) { l = old; }  // mevcut kira korunur
                        leases[mac] = l;
                        Reply(2, m, ip, remote);
                        Log("DHCPDISCOVER from " + mac + " -> DHCPOFFER " + UIntToIp(ip));
                        break;
                    }
                case 3: // REQUEST
                    {
                        byte[] sid;
                        if (m.Opts.TryGetValue(54, out sid) && sid.Length == 4 && ToUInt(sid) != ToUInt(serverIp.GetAddressBytes()))
                            return;   // baska bir DHCP sunucusuna yapilmis secim

                        uint req = 0;
                        byte[] ro;
                        if (m.Opts.TryGetValue(50, out ro) && ro.Length == 4) req = ToUInt(ro);
                        else if (ToUInt(m.Ciaddr) != 0) req = ToUInt(m.Ciaddr);

                        Lease l;
                        leases.TryGetValue(mac, out l);
                        bool ok = false;
                        if (req != 0 && req >= poolStart && req <= poolEnd)
                        {
                            if (l != null && l.Ip == req) ok = true;
                            else if (l == null && !IpInUse(req))
                            {
                                l = new Lease(); l.Mac = mac; l.Ip = req; leases[mac] = l; ok = true;
                            }
                        }
                        if (ok)
                        {
                            l.Confirmed = true;
                            l.Expiry = DateTime.UtcNow.AddSeconds(leaseSeconds);
                            Reply(5, m, l.Ip, remote);
                            Log("DHCPREQUEST from " + mac + " -> DHCPACK " + UIntToIp(l.Ip) + " (" + leaseSeconds + "s)");
                        }
                        else
                        {
                            Reply(6, m, 0, remote);
                            Log("DHCPREQUEST from " + mac + " -> DHCPNAK");
                        }
                        break;
                    }
                case 7: // RELEASE
                    {
                        Lease l;
                        if (leases.TryGetValue(mac, out l))
                        {
                            leases.Remove(mac);
                            Log("DHCPRELEASE from " + mac + " -> " + UIntToIp(l.Ip) + " havuza iade edildi");
                        }
                        else
                            Log("DHCPRELEASE from " + mac + " -> kayit bulunamadi");
                        break;
                    }
                case 4: // DECLINE
                    {
                        Lease l;
                        if (leases.TryGetValue(mac, out l)) leases.Remove(mac);
                        Log("DHCPDECLINE from " + mac);
                        break;
                    }
            }
        }
    }

    static void PurgeExpired()
    {
        DateTime now = DateTime.UtcNow;
        List<string> dead = new List<string>();
        foreach (KeyValuePair<string, Lease> kv in leases)
            if (kv.Value.Expiry <= now) dead.Add(kv.Key);
        foreach (string k in dead) leases.Remove(k);
    }

    static bool IpInUse(uint ip)
    {
        foreach (Lease l in leases.Values) if (l.Ip == ip) return true;
        return false;
    }

    static uint FindIpFor(string mac)
    {
        Lease l;
        if (leases.TryGetValue(mac, out l)) return l.Ip;
        for (uint ip = poolStart; ip <= poolEnd; ip++)
        {
            if (!IpInUse(ip)) return ip;
            if (ip == uint.MaxValue) break;
        }
        return 0;
    }

    // type: 2=OFFER, 5=ACK, 6=NAK
    static void Reply(int type, DhcpMsg req, uint yiaddr, IPEndPoint remote)
    {
        List<byte[]> opts = new List<byte[]>();
        opts.Add(Opt(53, (byte)type));
        opts.Add(Opt(54, serverIp.GetAddressBytes()));
        if (type != 6)
        {
            opts.Add(Opt(51, UIntToBytes((uint)leaseSeconds)));
            opts.Add(Opt(58, UIntToBytes((uint)(leaseSeconds / 2))));          // T1 (renewal)
            opts.Add(Opt(59, UIntToBytes((uint)(leaseSeconds * 7L / 8L))));    // T2 (rebinding)
            opts.Add(Opt(1, maskIp.GetAddressBytes()));
            opts.Add(Opt(3, gatewayIp.GetAddressBytes()));
            opts.Add(Opt(6, dnsIp.GetAddressBytes()));
        }
        byte[] pkt = Build(2, req.Xid, req.Flags, new byte[4], UIntToBytes(type == 6 ? 0 : yiaddr),
                           serverIp.GetAddressBytes(), req.Mac, opts);
        udp.Send(pkt, pkt.Length, remote);
    }

    // ---------------- Paket olusturma / ayristirma ----------------
    static byte[] Opt(byte code, params byte[] data)
    {
        byte[] r = new byte[2 + data.Length];
        r[0] = code; r[1] = (byte)data.Length;
        Array.Copy(data, 0, r, 2, data.Length);
        return r;
    }

    // BOOTP duzeni: op(1) htype(1) hlen(1) hops(1) xid(4) secs(2) flags(2) ciaddr(4) yiaddr(4)
    //               siaddr(4) giaddr(4) chaddr(16) sname(64) file(128) magic cookie(4) options...
    static byte[] Build(byte op, byte[] xid, byte[] flags, byte[] ciaddr, byte[] yiaddr, byte[] siaddr,
                        byte[] mac, List<byte[]> opts)
    {
        byte[] p = new byte[240];
        p[0] = op; p[1] = 1; p[2] = 6; p[3] = 0;
        Array.Copy(xid, 0, p, 4, 4);
        Array.Copy(flags, 0, p, 10, 2);
        Array.Copy(ciaddr, 0, p, 12, 4);
        Array.Copy(yiaddr, 0, p, 16, 4);
        Array.Copy(siaddr, 0, p, 20, 4);
        Array.Copy(mac, 0, p, 28, 6);
        p[236] = 99; p[237] = 130; p[238] = 83; p[239] = 99;     // magic cookie
        List<byte> all = new List<byte>(p);
        foreach (byte[] o in opts) all.AddRange(o);
        all.Add(255);
        while (all.Count < 300) all.Add(0);
        return all.ToArray();
    }

    static DhcpMsg Parse(byte[] d)
    {
        if (d == null || d.Length < 241) return null;
        if (d[236] != 99 || d[237] != 130 || d[238] != 83 || d[239] != 99) return null;
        DhcpMsg m = new DhcpMsg();
        m.Op = d[0];
        m.Xid = Slice(d, 4, 4);
        m.Flags = Slice(d, 10, 2);
        m.Ciaddr = Slice(d, 12, 4);
        m.Yiaddr = Slice(d, 16, 4);
        m.Mac = Slice(d, 28, 6);
        int i = 240;
        while (i < d.Length)
        {
            byte c = d[i++];
            if (c == 0) continue;
            if (c == 255) break;
            if (i >= d.Length) break;
            int l = d[i++];
            if (i + l > d.Length) break;
            m.Opts[c] = Slice(d, i, l);
            i += l;
        }
        byte[] t;
        if (m.Opts.TryGetValue(53, out t) && t.Length == 1) m.Type = t[0];
        return m;
    }

    static byte[] Slice(byte[] d, int off, int len)
    {
        byte[] r = new byte[len];
        Array.Copy(d, off, r, 0, len);
        return r;
    }

    static uint ToUInt(byte[] b)
    {
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    static byte[] UIntToBytes(uint v)
    {
        return new byte[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };
    }

    static string UIntToIp(uint v)
    {
        return new IPAddress(UIntToBytes(v)).ToString();
    }

    static string MacToString(byte[] mac)
    {
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < mac.Length; i++)
        {
            if (i > 0) sb.Append(':');
            sb.Append(mac[i].ToString("X2"));
        }
        return sb.ToString();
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
