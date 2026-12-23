using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LogModule
{
    internal class Program
    {
        private static readonly object LogLock = new object();
        private static readonly List<string> Logs = new List<string>();
        private static int maxLogs = 100;
        private static volatile bool running = true;

        private static void Main(string[] args)
        {
            string ip = "127.0.0.5";
            int port = 5514;

            LoadConfig("LogServer.conf", ref ip, ref port, ref maxLogs);

            if (args.Length >= 1) ip = args[0];
            if (args.Length >= 2)
            {
                int parsedPort;
                if (int.TryParse(args[1], out parsedPort)) port = parsedPort;
            }

            UdpClient listener = null;
            try
            {
                IPAddress localAddr = IPAddress.Parse(ip);
                IPEndPoint localEp = new IPEndPoint(localAddr, port);
                listener = new UdpClient(localEp);

                Console.WriteLine("LogServer baslatildi. IP=" + ip + ", UDP=" + port);

                Thread recvThread = new Thread(ReceiveLoop);
                recvThread.IsBackground = true;
                recvThread.Start(listener);

                while (running)
                {
                    Console.Write("> ");
                    string line = Console.ReadLine();
                    if (line == null) break;

                    string cmd = line.Trim();
                    if (cmd.Length == 0) continue;

                    if (cmd == "show ip")
                    {
                        Console.WriteLine(ip);
                    }
                    else if (cmd.StartsWith("echo "))
                    {
                        Console.WriteLine(cmd.Substring(5));
                    }
                    else if (cmd == "show logs")
                    {
                        lock (LogLock)
                        {
                            for (int i = 0; i < Logs.Count; i++)
                            {
                                Console.WriteLine(Logs[i]);
                            }
                        }
                    }
                    else if (cmd == "exit" || cmd == "quit")
                    {
                        running = false;
                        break;
                    }
                    else
                    {
                        Console.WriteLine("Bilinmeyen komut.");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Hata: " + ex.Message);
            }
            finally
            {
                running = false;
                if (listener != null) listener.Close();
            }
        }

        private static void ReceiveLoop(object state)
        {
            UdpClient listener = (UdpClient)state;
            while (running)
            {
                try
                {
                    IPEndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = listener.Receive(ref remoteEp);
                    string payload = Encoding.UTF8.GetString(data).Trim();

                    string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    string formatted = "[" + timestamp + "] host=" + remoteEp.Address.ToString() + " msg=" + payload;

                    lock (LogLock)
                    {
                        if (Logs.Count >= maxLogs && maxLogs > 0)
                        {
                            Logs.RemoveAt(0);
                        }
                        if (maxLogs > 0)
                        {
                            Logs.Add(formatted);
                        }
                    }

                    Console.WriteLine();
                    Console.WriteLine(formatted);
                    Console.Write("> ");
                }
                catch (SocketException)
                {
                    if (!running) break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }

        private static void LoadConfig(string path, ref string ip, ref int port, ref int limit)
        {
            if (!File.Exists(path)) return;

            string[] lines = File.ReadAllLines(path);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;

                int idx = line.IndexOf('=');
                if (idx <= 0) continue;

                string key = line.Substring(0, idx).Trim().ToLowerInvariant();
                string val = line.Substring(idx + 1).Trim();

                if (key == "ip") ip = val;
                else if (key == "port")
                {
                    int p;
                    if (int.TryParse(val, out p)) port = p;
                }
                else if (key == "max_logs")
                {
                    int m;
                    if (int.TryParse(val, out m)) limit = m;
                }
            }
        }
    }
}