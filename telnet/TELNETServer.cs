// TELNETServer.cs  -  BSM317 Bilgisayar Aglari projesi, TELNET modulu
// C# 5 uyumlu, tek dosya.
// Kullanim:  TELNETServer [ip] [port]
//   Argumanlar verilmezse TELNETServer.conf okunur, o da yoksa varsayilanlar kullanilir.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

class TELNETServer
{
    // ---- TELNET protokol sabitleri (RFC 854 / 857 / 858) ----
    const byte IAC = 255;   // Interpret As Command
    const byte DONT = 254;
    const byte DO = 253;
    const byte WONT = 252;
    const byte WILL = 251;
    const byte SB = 250;    // subnegotiation baslangici
    const byte SE = 240;    // subnegotiation sonu
    const byte OPT_ECHO = 1;
    const byte OPT_SGA = 3; // Suppress Go Ahead

    // ---- Varsayilan degerler (conf dosyasi ve argumanlarla degistirilebilir) ----
    static string ipStr = "127.0.0.1";
    static int port = 23;
    static string prompt = ">";
    static string banner = "";

    static IPAddress ip;
    static TcpListener listener;
    static readonly object consoleLock = new object();

    // ------------------------------------------------------------------
    static void Main(string[] args)
    {
        LoadConfig("TELNETServer.conf");

        // Komut satiri argumanlari conf dosyasindan once gelir
        if (args.Length > 0) ipStr = args[0];
        if (args.Length > 1)
        {
            int p;
            if (int.TryParse(args[1], out p)) port = p;
        }

        if (!IPAddress.TryParse(ipStr, out ip))
        {
            Console.WriteLine("Gecersiz IP adresi: " + ipStr);
            return;
        }

        try
        {
            listener = new TcpListener(ip, port);
            listener.Start();
        }
        catch (SocketException ex)
        {
            Console.WriteLine("Dinleme baslatilamadi (" + ip + ":" + port + "): " + ex.Message);
            return;
        }

        Log("TELNET listening on " + ip + ":" + port);

        Thread acceptThread = new Thread(AcceptLoop);
        acceptThread.IsBackground = true;
        acceptThread.Start();

        ConsoleLoop();
    }

    // ------------------------------------------------------------------
    // Konfigurasyon dosyasi: anahtar=deger satirlari, # ile baslayanlar yorum
    static void LoadConfig(string fileName)
    {
        string path = fileName;
        if (!File.Exists(path))
            path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName);
        if (!File.Exists(path)) return;

        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            string key = line.Substring(0, eq).Trim().ToLowerInvariant();
            string val = line.Substring(eq + 1).Trim();

            if (key == "ip") ipStr = val;
            else if (key == "port")
            {
                int p;
                if (int.TryParse(val, out p)) port = p;
            }
            else if (key == "prompt" && val.Length > 0) prompt = val;
            else if (key == "banner") banner = val;
        }
    }

    // ------------------------------------------------------------------
    // Olay yazdir; ardindan sunucu konsolunun promptunu goster
    static void Log(string msg)
    {
        lock (consoleLock)
        {
            Console.WriteLine(msg);
            Console.Write(prompt);
        }
    }

    // ------------------------------------------------------------------
    // Host komutlari (show ip, echo, exit, quit). Hem konsol hem TELNET icin ortak.
    static string Execute(string cmd, out bool exit)
    {
        exit = false;
        string lower = cmd.ToLowerInvariant();

        if (lower == "show ip") return ip.ToString();
        if (lower == "echo") return "";
        if (lower.StartsWith("echo ")) return cmd.Substring(5).TrimStart();
        if (lower == "exit" || lower == "quit")
        {
            exit = true;
            return "Bye";
        }
        return "Unknown command: " + cmd;
    }

    // ------------------------------------------------------------------
    // Sunucu konsolundan komut okuma
    static void ConsoleLoop()
    {
        while (true)
        {
            string line = Console.ReadLine();
            if (line == null) break;
            line = line.Trim();

            if (line.Length > 0)
            {
                bool exit;
                string result = Execute(line, out exit);
                if (exit) break;
                lock (consoleLock) { Console.WriteLine(result); }
            }
            lock (consoleLock) { Console.Write(prompt); }
        }
        try { listener.Stop(); } catch (Exception) { }
    }

    // ------------------------------------------------------------------
    // Gelen baglantilari kabul et, her biri icin ayri thread ac
    static void AcceptLoop()
    {
        while (true)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch (Exception) { break; }

            Thread t = new Thread(HandleClient);
            t.IsBackground = true;
            t.Start(client);
        }
    }

    // ------------------------------------------------------------------
    static void SendBytes(NetworkStream ns, byte[] data)
    {
        ns.Write(data, 0, data.Length);
        ns.Flush();
    }

    static void SendText(NetworkStream ns, string text)
    {
        SendBytes(ns, Encoding.ASCII.GetBytes(text));
    }

    // ------------------------------------------------------------------
    // Bir TELNET istemcisiyle olan oturum
    static void HandleClient(object state)
    {
        TcpClient client = (TcpClient)state;
        string remote = client.Client.RemoteEndPoint.ToString();
        Log("Accepted " + remote + " on " + ip + ":" + port);

        NetworkStream ns = client.GetStream();
        bool echo = false;          // istemci DO ECHO derse true olur
        bool prevCR = false;
        StringBuilder line = new StringBuilder();

        try
        {
            // Kendi tarafimizdan ECHO ve SGA sunuyoruz (IAC WILL ECHO, IAC WILL SGA)
            SendBytes(ns, new byte[] { IAC, WILL, OPT_ECHO, IAC, WILL, OPT_SGA });

            if (banner.Length > 0) SendText(ns, banner + "\r\n");
            SendText(ns, prompt);

            int b;
            while ((b = ns.ReadByte()) != -1)
            {
                // ---- TELNET komut dizileri (IAC ...) ----
                if (b == IAC)
                {
                    int cmd = ns.ReadByte();
                    if (cmd == -1) break;
                    if (cmd == IAC) continue; // 255 verisi: yok sayiyoruz

                    if (cmd == DO || cmd == DONT || cmd == WILL || cmd == WONT)
                    {
                        int opt = ns.ReadByte();
                        if (opt == -1) break;

                        if (cmd == DO)
                        {
                            if (opt == OPT_ECHO) { echo = true; Log("[" + remote + "] option ECHO enabled"); }
                            else if (opt == OPT_SGA) { /* zaten sunduk */ }
                            else SendBytes(ns, new byte[] { IAC, WONT, (byte)opt });
                        }
                        else if (cmd == DONT)
                        {
                            if (opt == OPT_ECHO)
                            {
                                if (echo) SendBytes(ns, new byte[] { IAC, WONT, OPT_ECHO });
                                echo = false;
                                Log("[" + remote + "] option ECHO disabled");
                            }
                        }
                        else if (cmd == WILL)
                        {
                            if (opt != OPT_SGA) SendBytes(ns, new byte[] { IAC, DONT, (byte)opt });
                        }
                        // WONT: cevap gerekmez
                    }
                    else if (cmd == SB)
                    {
                        // IAC SE gelene kadar alt-muzakere verisini atla
                        int x, prev = 0;
                        while ((x = ns.ReadByte()) != -1)
                        {
                            if (prev == IAC && x == SE) break;
                            prev = x;
                        }
                    }
                    continue;
                }

                // ---- Normal veri ----
                // CR LF veya CR NUL ciftinin ikinci baytini atla
                if (prevCR && (b == 10 || b == 0)) { prevCR = false; continue; }
                prevCR = false;

                if (b == 13 || b == 10)
                {
                    if (b == 13) prevCR = true;
                    if (echo) SendText(ns, "\r\n");

                    string cmdLine = line.ToString().Trim();
                    line.Length = 0;

                    if (cmdLine.Length > 0)
                    {
                        Log("[" + ip + "] TELNET (" + remote + "): " + cmdLine);
                        bool exit;
                        string result = Execute(cmdLine, out exit);
                        SendText(ns, result + "\r\n");
                        if (exit) break;
                    }
                    SendText(ns, prompt);
                }
                else if (b == 8 || b == 127)
                {
                    // Backspace
                    if (line.Length > 0)
                    {
                        line.Length--;
                        if (echo) SendText(ns, "\b \b");
                    }
                }
                else if (b >= 32 && b < 127)
                {
                    line.Append((char)b);
                    if (echo) SendBytes(ns, new byte[] { (byte)b });
                }
                // diger kontrol karakterleri yok sayilir
            }
        }
        catch (Exception)
        {
            // baglanti koptu / istemci aniden kapandi
        }
        finally
        {
            try { client.Close(); } catch (Exception) { }
            Log("Connection closed " + remote);
        }
    }
}
