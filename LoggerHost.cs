using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LogModule
{
    internal class Program
    {
        private static UdpClient senderClient;
        private static IPEndPoint serverEndPoint;
        private static string hostIp = "127.0.0.9";

        private static void Main(string[] args)
        {
            string serverIp = "127.0.0.5";
            int serverPort = 5514;

            LoadConfig("LoggerHost.conf", ref hostIp, ref serverIp, ref serverPort);

            if (args.Length >= 1) hostIp = args[0];
            if (args.Length >= 2) serverIp = args[1];
            if (args.Length >= 3)
            {
                int p;
                if (int.TryParse(args[2], out p)) serverPort = p;
            }

            try
            {
                senderClient = new UdpClient(new IPEndPoint(IPAddress.Parse(hostIp), 0));
                serverEndPoint = new IPEndPoint(IPAddress.Parse(serverIp), serverPort);

                Console.WriteLine("LoggerHost starting. IP=" + hostIp + ", LogServer=" + serverIp + ":" + serverPort);
                SendLog("LoggerHost (" + hostIp + ") starting.");

                while (true)
                {
                    Console.Write("> ");
                    string line = Console.ReadLine();
                    if (line == null) break;

                    string trimmed = line.Trim();
                    if (trimmed.Length == 0) continue;

                    if (trimmed == "show ip")
                    {
                        Console.WriteLine("IP: " + hostIp);
                        SendLog("source=CONSOLE cmd=show ip");
                    }
                    else if (trimmed.StartsWith("echo "))
                    {
                        string msg = trimmed.Substring(5);
                        Console.WriteLine(msg);
                        SendLog("source=CONSOLE cmd=echo " + msg);
                    }
                    else if (trimmed.StartsWith("log "))
                    {
                        string customMsg = trimmed.Substring(4);
                        SendLog("source=CONSOLE event=" + customMsg);
                        Console.WriteLine("Log sent.");
                    }
                    else if (trimmed == "exit" || trimmed == "quit")
                    {
                        SendLog("source=CONSOLE cmd=" + trimmed);
                        SendLog("LoggerHost (" + hostIp + ") exiting");
                        Console.WriteLine("exiting...");
                        break;
                    }
                    else
                    {
                        SendLog("source=CONSOLE cmd=" + trimmed);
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
                if (senderClient != null) senderClient.Close();
            }
        }

        private static void SendLog(string message)
        {
            if (senderClient == null || serverEndPoint == null) return;
            byte[] bytes = Encoding.UTF8.GetBytes(message);
            senderClient.Send(bytes, bytes.Length, serverEndPoint);
        }

        private static void LoadConfig(string path, ref string ip, ref string serverIp, ref int serverPort)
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
                else if (key == "server_ip") serverIp = val;
                else if (key == "server_port")
                {
                    int p;
                    if (int.TryParse(val, out p)) serverPort = p;
                }
            }
        }
    }
}