using linker.libs.extends;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace linker.libs.web
{
    /// <summary>
    /// 本地web api 服务器
    /// </summary>
    public class WebApiServer : IWebApiServer
    {
        private readonly ConcurrentDictionary<string, IWebApiController> dic = new();

        public WebApiServer()
        {
        }

        /// <summary>
        /// 开启web api
        /// </summary>
        public void Start(int port, bool ipv6 = false)
        {
            Task.Factory.StartNew(() =>
            {
                try
                {
                    Socket listener = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
                    listener.IPv6Only(AddressFamily.InterNetworkV6, false);
                    listener.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                    listener.Listen(1024);

                    while (true)
                    {
                        Socket client = listener.Accept();
                        try
                        {
                            client.NoDelay = true;
                        }
                        catch (Exception)
                        {
                        }
                        _ = HandleClient(client);
                    }
                }
                catch (Exception ex)
                {
                    LoggerHelper.Instance.Error(ex);
                }
            }, TaskCreationOptions.LongRunning);
        }

        public void AddController(IWebApiController controller)
        {
            if (controller == null || string.IsNullOrWhiteSpace(controller.Path)) return;

            dic.TryAdd(controller.Path.ToLower(), controller);
        }
        public void AddControllers(List<IWebApiController> controllers)
        {
            foreach (var controller in controllers)
            {
                if (controller == null || string.IsNullOrWhiteSpace(controller.Path)) continue;

                dic.TryAdd(controller.Path.ToLower(), controller);
            }
        }

        /// <summary>
        /// 自己解析 http 请求，不再依赖 http.sys（与 WebServer 同一套监听层）
        /// </summary>
        private async Task HandleClient(Socket client)
        {
            try
            {
                NetworkStream stream = new NetworkStream(client, false);
                byte[] buffer = new byte[16 * 1024];
                int length = 0;
                int headerEnd = -1;
                while ((headerEnd = HttpRequestParser.FindHeaderEnd(buffer, length)) < 0)
                {
                    if (length >= buffer.Length)
                    {
                        break;
                    }
                    int read = await stream.ReadAsync(buffer.AsMemory(length), CancellationToken.None).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }
                    length += read;
                }
                if (headerEnd < 0)
                {
                    client.SafeClose();
                    return;
                }
                if (HttpRequestParser.TryParse(buffer, headerEnd, out HttpRequestInfo requestInfo) == false)
                {
                    client.SafeClose();
                    return;
                }

                Memory<byte> memory = Helper.EmptyArray;
                bool found = false;
                string contentType = "application/json";
                if (requestInfo.Method != "OPTIONS")
                {
                    try
                    {
                        string path = requestInfo.Path;
                        int index = path.IndexOf('?');
                        string query = index >= 0 ? path.Substring(index) : string.Empty;
                        if (index >= 0)
                        {
                            path = path.Substring(0, index);
                        }
                        //默认页面
                        path = path.ToLower();
                        if (path == "/") path = "online.json";

                        if (dic.TryGetValue(path, out IWebApiController controller))
                        {
                            memory = await controller.Handle(query).ConfigureAwait(false);
                            found = true;
                            controller.Free();
                        }
                    }
                    catch (Exception)
                    {
                        memory = Helper.EmptyArray;
                        found = false;
                    }
                }

                StringBuilder sb = new StringBuilder(512);
                sb.Append(found ? "HTTP/1.1 200 OK" : (requestInfo.Method == "OPTIONS" ? "HTTP/1.1 200 OK" : "HTTP/1.1 404 Not Found")).Append("\r\n");
                sb.Append($"Server: {Helper.GlobalString}\r\n");
                sb.Append("Access-Control-Allow-Private-Network: true\r\n");
                if (requestInfo.TryGetHeader("Origin", out string origin))
                {
                    sb.Append($"Access-Control-Allow-Origin: {origin}\r\n");
                }
                sb.Append("Access-Control-Allow-Methods: GET, POST, PUT, DELETE, OPTIONS\r\n");
                sb.Append("Access-Control-Allow-Headers: Content-Type, Authorization, X-Requested-With\r\n");
                sb.Append("Access-Control-Allow-Credentials: true\r\n");
                sb.Append("Access-Control-Max-Age: 86400\r\n");
                if (found)
                {
                    sb.Append($"Content-Type: {contentType}\r\n");
                }
                sb.Append($"Content-Length: {memory.Length}\r\n");
                sb.Append("Connection: close\r\n");
                sb.Append("\r\n");
                await stream.WriteAsync(sb.ToString().ToBytes()).ConfigureAwait(false);

                if (memory.Length > 0 && requestInfo.Method != "HEAD")
                {
                    await stream.WriteAsync(memory).ConfigureAwait(false);
                }
                await stream.FlushAsync().ConfigureAwait(false);

                client.SafeClose();
            }
            catch (Exception)
            {
                client.SafeClose();
            }
        }

    }

}
