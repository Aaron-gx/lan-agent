using System;
using System.Net;
using System.Net.Sockets;
using System.Text;

// 验证：TcpListener 绑定端口是否需要管理员权限
class TcpTest
{
    static void Main()
    {
        try
        {
            var listener = new TcpListener(IPAddress.Any, 8793);
            listener.Start();
            Console.WriteLine("[OK] TcpListener 启动成功，端口 8793，无需管理员权限");

            // 接受一个连接并返回 HTTP 响应
            var client = listener.AcceptTcpClient();
            var stream = client.GetStream();
            byte[] buf = new byte[4096];
            int n = stream.Read(buf, 0, buf.Length);
            string req = Encoding.ASCII.GetString(buf, 0, n);
            Console.WriteLine("[OK] 收到请求，首行: " + req.Split('\n')[0]);

            string body = "{\"ok\":true,\"msg\":\"hello from C# TcpListener\"}";
            string resp = "HTTP/1.1 200 OK\r\n"
                        + "Content-Type: application/json; charset=utf-8\r\n"
                        + "Content-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\n"
                        + "Connection: close\r\n\r\n"
                        + body;
            byte[] respBytes = Encoding.UTF8.GetBytes(resp);
            stream.Write(respBytes, 0, respBytes.Length);
            client.Close();
            listener.Stop();
            Console.WriteLine("[OK] 响应已发送");
        }
        catch (Exception ex)
        {
            Console.WriteLine("[FAIL] " + ex.GetType().Name + ": " + ex.Message);
        }
    }
}
