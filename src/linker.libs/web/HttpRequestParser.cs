using System;
using System.Collections.Generic;
using System.Text;

namespace linker.libs.web
{
    /// <summary>
    /// 解析出来的 http 请求行与头
    /// </summary>
    public sealed class HttpRequestInfo
    {
        public string Method { get; set; }
        public string Path { get; set; }
        public Dictionary<string, string> Headers { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public bool TryGetHeader(string name, out string value)
        {
            return Headers.TryGetValue(name, out value);
        }
        public bool IsWebSocketRequest
        {
            get
            {
                return TryGetHeader("Upgrade", out string upgrade) && upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>
    /// 原始 socket 上跑 http 时的公共解析，不依赖 http.sys
    /// </summary>
    public static class HttpRequestParser
    {
        /// <summary>
        /// 找到 \r\n\r\n 的位置，返回头结束的下标，没读全返回 -1
        /// </summary>
        public static int FindHeaderEnd(byte[] buffer, int length)
        {
            for (int i = 3; i < length; i++)
            {
                if (buffer[i] == (byte)'\n' && buffer[i - 1] == (byte)'\r' && buffer[i - 2] == (byte)'\n' && buffer[i - 3] == (byte)'\r')
                {
                    return i - 3;
                }
            }
            return -1;
        }

        /// <summary>
        /// 解析请求行与头，headerEnd 是 FindHeaderEnd 的返回值
        /// </summary>
        public static bool TryParse(byte[] buffer, int headerEnd, out HttpRequestInfo info)
        {
            info = null;
            string[] lines = Encoding.UTF8.GetString(buffer, 0, headerEnd).Split("\r\n");
            if (lines.Length < 1)
            {
                return false;
            }
            string[] requestLine = lines[0].Split(' ');
            if (requestLine.Length < 2)
            {
                return false;
            }

            info = new HttpRequestInfo
            {
                Method = requestLine[0],
                Path = requestLine[1],
            };
            for (int i = 1; i < lines.Length; i++)
            {
                int index = lines[i].IndexOf(':');
                if (index <= 0)
                {
                    continue;
                }
                info.Headers[lines[i].Substring(0, index).Trim()] = lines[i].Substring(index + 1).Trim();
            }
            return true;
        }

        /// <summary>
        /// websocket 握手回应，必须按 RFC6455 用 sha1
        /// 项目里 websocket 工具类的 BuildSecWebSocketAccept 用的是 sha256，浏览器不认
        /// </summary>
        public static string GetAcceptKey(string key)
        {
            return Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(
                Encoding.UTF8.GetBytes((key ?? string.Empty) + WebSocketMagic)));
        }
        private const string WebSocketMagic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    }
}
