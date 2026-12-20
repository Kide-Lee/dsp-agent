using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using IcarusII.Common.Json;

namespace IcarusII.Core
{
    /// <summary>用回环 HTTP /health 判断已存在的 sidecar 是否为新版共享实例。</summary>
    internal static class SharedSidecarProbe
    {
        private const int TimeoutMs = 800;

        public static bool TryIsHealthyShared(RuntimeInfo info, out string error)
        {
            error = null;
            if (info == null || !info.Shared)
            {
                error = "不是共享 sidecar";
                return false;
            }
            if (info.Pid <= 0)
            {
                error = "runtime.json 缺少 pid";
                return false;
            }

            try
            {
                using (var client = new TcpClient())
                {
                    var connect = client.ConnectAsync(info.Host, info.Port);
                    if (!connect.Wait(TimeoutMs))
                    {
                        error = "health 连接超时";
                        return false;
                    }
                    var stream = client.GetStream();
                    stream.ReadTimeout = TimeoutMs;
                    stream.WriteTimeout = TimeoutMs;
                    var request =
                        $"GET /health HTTP/1.1\r\nHost: {info.Host}:{info.Port}\r\nConnection: close\r\n\r\n";
                    var bytes = Encoding.ASCII.GetBytes(request);
                    stream.Write(bytes, 0, bytes.Length);

                    using (var buffer = new MemoryStream())
                    {
                        var chunk = new byte[2048];
                        try
                        {
                            while (true)
                            {
                                var read = stream.Read(chunk, 0, chunk.Length);
                                if (read <= 0) break;
                                buffer.Write(chunk, 0, read);
                                if (buffer.Length > 64 * 1024) break;
                            }
                        }
                        catch (IOException)
                        {
                            // 已读到响应时超时可接受；没读到就由下面的解析失败报告。
                        }

                        var text = Encoding.UTF8.GetString(buffer.ToArray());
                        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (split < 0)
                        {
                            error = "health 响应不是 HTTP 响应";
                            return false;
                        }
                        if (!text.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
                        {
                            error = "health 非 200";
                            return false;
                        }
                        if (!JsonValue.TryParse(text.Substring(split + 4).Trim(), out var json) || !json.IsObject)
                        {
                            error = "health 响应不是 JSON 对象";
                            return false;
                        }
                        if (json["status"].AsString("") != "ok" || !json["shared"].AsBool(false))
                        {
                            error = "对端不是共享 sidecar";
                            return false;
                        }
                        if (json["pid"].AsInt(0) != info.Pid)
                        {
                            error = "health pid 与 runtime.json 不一致";
                            return false;
                        }
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }
    }
}
