// DynamicHost.cs  -  BSM317 Bilgisayar Aglari Projesi  (C# 5 uyumlu, tek dosya)
//
// Kullanim : DynamicHost [MAC] [dhcpServerIp[:port]]
//            MAC verilmezse rastgele (yerel yonetimli, unicast) bir MAC adresi uretilir.
//            Ornek: DynamicHost 06:BF:B5:97:1F:CC
// Konfig.  : Gerekmiyor. Varsayilan DHCP sunucusu 127.0.0.2:67 (argumanla degistirilebilir).
//
// Komutlar : show ip | echo <mesaj> | dhcp | dhcp renew | dhcp release | exit | quit
//
// Not: Istemci, sunucuya UNICAST yazar (bkz. DHCPServer.cs basindaki aciklama); sunucu cevabi
//      istemcinin gecici (ephemeral) UDP portuna geri gonderir. Boylece ayni makinede birden
//      fazla DynamicHost ayni anda calisabilir.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;

class DynamicHost
{
    // ---- Varsayilan degerler ----
    static string serverIpStr = "127.0.0.2";
    static int serverPort = 67;
    const int TimeoutMs = 2000;
    const int Retries = 3;

    class DhcpMsg
    {
        public byte Op;
        public byte[] Xid, Flags, Ciaddr, Yiaddr, Mac;
        public int Type;
        public Dictionary<byte, byte[]> Opts = new Dictionary<byte, byte[]>();
    }

    static byte[] mac;
    static IPAddress myIp = IPAddress.Any;      // 0.0.0.0
    static IPAddress mask, gateway;
    static uint leaseSecs;
    static byte[] serverId;
    static UdpClient udp;
    static IPEndPoint serverEp;
    static Random rnd = new Random();

    static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += delegate (object sender, UnhandledExceptionEventArgs e)
        {
            Console.WriteLine("BEKLENMEYEN HATA: " + e.ExceptionObject);
        };
        string macArg = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Contains(":") && args[i].Split(':').Length == 6 || args[i].Split('-').Length == 6) macArg = args[i];
            else
            {
                string[] pp = args[i].Split(':');
                if (pp.Length >= 1) serverIpStr = pp[0];
                int pt;
                if (pp.Length == 2 && int.TryParse(pp[1], out pt)) serverPort = pt;
            }
        }

        if (macArg != null)
        {
            mac = ParseMac(macArg);
            if (mac == null) { Console.WriteLine("Gecersiz MAC adresi: " + macArg); return; }
        }
        else
        {
            mac = new byte[6];
            rnd.NextBytes(mac);
            mac[0] = (byte)((mac[0] & 0xFE) | 0x02);   // unicast + locally administered
        }

        IPAddress sip;
        if (!IPAddress.TryParse(serverIpStr, out sip)) { Console.WriteLine("Gecersiz sunucu IP: " + serverIpStr); return; }
        serverEp = new IPEndPoint(sip, serverPort);
        serverId = sip.GetAddressBytes();

        udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        try { udp.Client.IOControl(-1744830452, new byte[] { 0 }, null); } catch { }  // SIO_UDP_CONNRESET kapat

        Console.WriteLine("DynamicHost MAC=" + MacToString(mac));
        while (true)
        {
            Console.Write(">");
            string line = Console.ReadLine();
            if (line == null) break;
            string cmd = line.Trim();
            string lower = cmd.ToLower();
            if (lower == "exit" || lower == "quit") break;
            try
            {
                if (lower == "show ip") Console.WriteLine(myIp);
                else if (lower == "show mac") Console.WriteLine(MacToString(mac));
                else if (lower == "echo" || lower.StartsWith("echo ")) Console.WriteLine(cmd.Length > 5 ? cmd.Substring(5) : "");
                else if (lower == "dhcp") DoDiscover();
                else if (lower == "dhcp renew") DoRenew();
                else if (lower == "dhcp release") DoRelease();
                else if (cmd.Length > 0) Console.WriteLine("Unknown command: " + cmd);
            }
            catch (Exception ex)
            {
                // Beklenmeyen bir hata olursa program kapanmasin, nedeni ekrana yazilsin
                Console.WriteLine("HATA: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
        try { udp.Close(); } catch { }
    }

    // ---------- DHCP istemci islemleri ----------
    static void DoDiscover()
    {
        byte[] xid = new byte[4];
        rnd.NextBytes(xid);

        DhcpMsg offer = null;
        for (int attempt = 0; attempt < Retries && offer == null; attempt++)
        {
            List<byte[]> o = new List<byte[]>();
            o.Add(Opt(53, 1));                                           // DHCPDISCOVER
            o.Add(Opt(61, new byte[] { 1 }.Concat2(mac)));               // client identifier
            o.Add(Opt(55, 1, 3, 6, 51, 54, 58, 59));                     // parameter request list
            Transmit(Build(1, xid, new byte[2], new byte[4], new byte[4], new byte[4], mac, o));
            offer = WaitFor(xid, 2);
        }
        if (offer == null)
        {
            Console.WriteLine("DHCPOFFER alinamadi (DHCPServer calisiyor mu?)");
            return;
        }

        byte[] sid;
        if (offer.Opts.TryGetValue(54, out sid) && sid.Length == 4) serverId = sid;

        List<byte[]> r = new List<byte[]>();
        r.Add(Opt(53, 3));                                               // DHCPREQUEST
        r.Add(Opt(61, new byte[] { 1 }.Concat2(mac)));
        r.Add(Opt(50, offer.Yiaddr));                                    // requested IP
        r.Add(Opt(54, serverId));                                        // server identifier
        r.Add(Opt(55, 1, 3, 6, 51, 54, 58, 59));
        Transmit(Build(1, xid, new byte[2], new byte[4], new byte[4], new byte[4], mac, r));

        DhcpMsg ack = WaitFor(xid, 5);
        if (ack == null) { Console.WriteLine("DHCPACK alinamadi."); return; }
        if (ack.Type == 6) { Console.WriteLine("DHCPNAK alindi, adres verilmedi."); return; }
        Apply(ack);
        Console.WriteLine("Assigned IP: {0} / Mask: {1} / GW: {2}", myIp, mask, gateway);
    }

    static void DoRenew()
    {
        if (myIp.Equals(IPAddress.Any)) { Console.WriteLine("Yenilenecek bir IP yok. Once 'dhcp' calistirin."); return; }
        byte[] xid = new byte[4];
        rnd.NextBytes(xid);
        DhcpMsg ack = null;
        for (int attempt = 0; attempt < Retries && ack == null; attempt++)
        {
            List<byte[]> r = new List<byte[]>();
            r.Add(Opt(53, 3));                                           // DHCPREQUEST (renewing: ciaddr dolu, opt 50/54 yok)
            r.Add(Opt(61, new byte[] { 1 }.Concat2(mac)));
            r.Add(Opt(55, 1, 3, 6, 51, 54, 58, 59));
            Transmit(Build(1, xid, new byte[2], myIp.GetAddressBytes(), new byte[4], new byte[4], mac, r));
            ack = WaitFor(xid, 5);
        }
        if (ack == null) { Console.WriteLine("DHCPACK alinamadi."); return; }
        if (ack.Type == 6)
        {
            Console.WriteLine("DHCPNAK alindi, IP kaybedildi.");
            myIp = IPAddress.Any;
            return;
        }
        Apply(ack);
        Console.WriteLine("Renewed IP: {0} (lease {1}s)", myIp, leaseSecs);
    }

    static void DoRelease()
    {
        if (myIp.Equals(IPAddress.Any)) { Console.WriteLine("Birakilacak bir IP yok."); return; }
        byte[] xid = new byte[4];
        rnd.NextBytes(xid);
        List<byte[]> r = new List<byte[]>();
        r.Add(Opt(53, 7));                                               // DHCPRELEASE
        r.Add(Opt(54, serverId));
        r.Add(Opt(61, new byte[] { 1 }.Concat2(mac)));
        Transmit(Build(1, xid, new byte[2], myIp.GetAddressBytes(), new byte[4], new byte[4], mac, r));
        Console.WriteLine("Released IP: " + myIp);
        myIp = IPAddress.Any;
        mask = null; gateway = null; leaseSecs = 0;
    }

    static void Apply(DhcpMsg m)
    {
        myIp = new IPAddress(m.Yiaddr);
        byte[] v;
        mask = (m.Opts.TryGetValue(1, out v) && v.Length == 4) ? new IPAddress(v) : IPAddress.Parse("255.255.255.0");
        gateway = (m.Opts.TryGetValue(3, out v) && v.Length >= 4) ? new IPAddress(Slice(v, 0, 4)) : IPAddress.Any;
        leaseSecs = (m.Opts.TryGetValue(51, out v) && v.Length == 4) ? ToUInt(v) : 0;
        if (m.Opts.TryGetValue(54, out v) && v.Length == 4) serverId = v;
    }

    static void Transmit(byte[] pkt)
    {
        try { udp.Send(pkt, pkt.Length, serverEp); }
        catch (Exception ex) { Console.WriteLine("Gonderilemedi: " + ex.Message); }
    }

    // Beklenen tipte (veya NAK) cevabi bekler; zaman asiminda null doner.
    static DhcpMsg WaitFor(byte[] xid, int wantType)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(TimeoutMs);
        while (true)
        {
            int remain = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (remain <= 0) return null;
            udp.Client.ReceiveTimeout = remain;
            try
            {
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                byte[] d = udp.Receive(ref from);
                DhcpMsg m = Parse(d);
                if (m == null || m.Op != 2) continue;
                if (!SameBytes(m.Xid, xid) || !SameBytes(m.Mac, mac)) continue;
                if (m.Type == wantType || m.Type == 6) return m;
            }
            catch (SocketException) { return null; }
        }
    }

    // ---------------- Paket olusturma / ayristirma ----------------
    static byte[] Opt(byte code, params byte[] data)
    {
        byte[] r = new byte[2 + data.Length];
        r[0] = code; r[1] = (byte)data.Length;
        Array.Copy(data, 0, r, 2, data.Length);
        return r;
    }

    static byte[] Build(byte op, byte[] xid, byte[] flags, byte[] ciaddr, byte[] yiaddr, byte[] siaddr,
                        byte[] macAddr, List<byte[]> opts)
    {
        byte[] p = new byte[240];
        p[0] = op; p[1] = 1; p[2] = 6; p[3] = 0;                  // op, htype=Ethernet, hlen=6, hops
        Array.Copy(xid, 0, p, 4, 4);
        Array.Copy(flags, 0, p, 10, 2);
        Array.Copy(ciaddr, 0, p, 12, 4);
        Array.Copy(yiaddr, 0, p, 16, 4);
        Array.Copy(siaddr, 0, p, 20, 4);
        Array.Copy(macAddr, 0, p, 28, 6);                         // chaddr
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

    // ---------- Yardimcilar ----------
    static byte[] Slice(byte[] d, int off, int len)
    {
        byte[] r = new byte[len];
        Array.Copy(d, off, r, 0, len);
        return r;
    }

    static bool SameBytes(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    static uint ToUInt(byte[] b)
    {
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    static byte[] ParseMac(string s)
    {
        string[] parts = s.Split(new char[] { ':', '-' });
        if (parts.Length != 6) return null;
        byte[] r = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            if (!byte.TryParse(parts[i], System.Globalization.NumberStyles.HexNumber,
                               System.Globalization.CultureInfo.InvariantCulture, out r[i]))
                return null;
        }
        return r;
    }

    static string MacToString(byte[] m)
    {
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < m.Length; i++)
        {
            if (i > 0) sb.Append(':');
            sb.Append(m[i].ToString("X2"));
        }
        return sb.ToString();
    }
}

static class ByteExt
{
    // C# 5'te dizi birlestirme icin kucuk yardimci
    public static byte[] Concat2(this byte[] a, byte[] b)
    {
        byte[] r = new byte[a.Length + b.Length];
        Array.Copy(a, 0, r, 0, a.Length);
        Array.Copy(b, 0, r, a.Length, b.Length);
        return r;
    }
}
