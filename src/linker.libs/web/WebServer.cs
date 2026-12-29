using linker.libs.extends;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace linker.libs.web
{
    /// <summary>
    /// 本地web管理端服务器
    /// </summary>
    public class WebServer : IWebServer
    {
        private string root = "";
        private string password = Helper.GlobalString;
        protected readonly Dictionary<string, PluginPathCacheInfo> plugins = new();

        private readonly IWebServerFileReader fileReader;
        public WebServer(IWebServerFileReader fileReader)
        {
            this.fileReader = fileReader;
        }

        /// <summary>
        /// 开启web
        /// </summary>
        public void Start(int port, string root, string password)
        {
            this.root = root;
            this.password = password;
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

        /// <summary>
        /// 自己解析 http 请求，不再依赖 http.sys（win7 的 http.sys 不支持 websocket 升级）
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
                string method = requestInfo.Method;
                string queryPath = requestInfo.Path;

                //websocket 升级
                if (requestInfo.IsWebSocketRequest)
                {
                    requestInfo.TryGetHeader("Sec-WebSocket-Key", out string key);
                    string response = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {HttpRequestParser.GetAcceptKey(key)}\r\n\r\n";
                    await stream.WriteAsync(response.ToBytes()).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);

                    TcpWebSocket websocket = new TcpWebSocket(client, buffer, headerEnd + 4, length - headerEnd - 4);
                    try
                    {
                        await HandleWs(websocket).ConfigureAwait(false);
                    }
                    finally
                    {
                        websocket.Dispose();
                    }
                    return;
                }

                await HandleWeb(stream, method, queryPath).ConfigureAwait(false);
                client.SafeClose();
            }
            catch (Exception)
            {
                client.SafeClose();
            }
        }

        private bool IsUnderRoot(string path)
        {
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullPath = Path.GetFullPath(Path.Join(fullRoot, path));
            if (fullPath.Length <= fullRoot.Length)
            {
                return false;
            }
            if (fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) == false)
            {
                return false;
            }
            return fullPath[fullRoot.Length] == Path.DirectorySeparatorChar || fullPath[fullRoot.Length] == Path.AltDirectorySeparatorChar;
        }

        private async Task HandleWeb(NetworkStream stream, string method, string queryPath)
        {
            string path = queryPath;
            int index = path.IndexOf('?');
            if (index >= 0)
            {
                path = path.Substring(0, index);
            }
            path = Uri.UnescapeDataString(path);
            //默认页面
            if (path == "/") path = "index.html";

            Memory<byte> memory = Helper.EmptyArray;
            DateTime last = DateTime.Now;
            bool found = false;
            try
            {
                if (specialPath.TryGetValue(path, out Func<string> func))
                {
                    memory = func().ToBytes();
                    found = memory.Length > 0;
                }
                //只能在 web 根目录内取文件，防止 ../ 或 url 编码穿越读走 configs
                else if (IsUnderRoot(path))
                {
                    memory = fileReader.Read(root, path, out last);
                    found = memory.Length > 0;
                }
            }
            catch (Exception)
            {
                memory = Helper.EmptyArray;
                found = false;
            }

            StringBuilder sb = new StringBuilder(256);
            sb.Append(found ? "HTTP/1.1 200 OK" : "HTTP/1.1 404 Not Found").Append("\r\n");
            sb.Append($"Server: {Helper.GlobalString}\r\n");
            if (found)
            {
                sb.Append($"Content-Type: {GetContentType(path)}\r\n");
                if (OperatingSystem.IsAndroid())
                {
                    sb.Append($"Last-Modified: {last:yyyy-MM-dd HH:mm:ss}\r\n");
                }
                else
                {
                    sb.Append($"Last-Modified: {last}\r\n");
                }
            }
            sb.Append($"Content-Length: {memory.Length}\r\n");
            sb.Append("Connection: close\r\n");
            sb.Append("\r\n");
            await stream.WriteAsync(sb.ToString().ToBytes()).ConfigureAwait(false);

            if (method != "HEAD" && memory.Length > 0)
            {
                await stream.WriteAsync(memory).ConfigureAwait(false);
            }
            await stream.FlushAsync().ConfigureAwait(false);
        }
        private Dictionary<string, Func<string>> specialPath = new Dictionary<string, Func<string>>
        {
            { "/health",()=>"ok"}
        };


        private Dictionary<string, string> types = new Dictionary<string, string> {
            { ".webp","image/webp"},
            { ".png","image/png"},
            { ".jpg","image/jpg"},
            { ".jpeg","image/jpeg"},
            { ".gif","image/gif"},
            { ".svg","image/svg+xml"},
            { ".ico","image/x-icon"},
            { ".js","text/javascript; charset=utf-8"},
            { ".html","text/html; charset=utf-8"},
            { ".css","text/css; charset=utf-8"},
            { ".zip","application/zip"},
            { ".pac","application/x-ns-proxy-autoconfig; charset=utf-8"},
        };
        private string GetContentType(string path)
        {
            string ext = Path.GetExtension(path);
            if (types.TryGetValue(ext, out string value))
            {
                return value;
            }
            return "text/plain; charset=utf-8";
        }

        public void SetPassword(string password)
        {
            this.password = password;
        }
        private async Task HandleWs(WebSocket websocket)
        {
            using IMemoryOwner<byte> buffer = MemoryPool<byte>.Shared.Rent(8 * 1024);
            try
            {
                ValueWebSocketReceiveResult result = await websocket.ReceiveAsync(buffer.Memory, CancellationToken.None).ConfigureAwait(false);
                if (result.MessageType != WebSocketMessageType.Text)
                {
                    await websocket.CloseAsync(WebSocketCloseStatus.ProtocolError, "only text frame", CancellationToken.None).ConfigureAwait(false);
                    return;
                }
                ApiControllerRequestInfo req = Encoding.UTF8.GetString(buffer.Memory.Slice(0, result.Count).Span).DeJson<ApiControllerRequestInfo>();
                if (req.Path != "password" || req.Content != this.password)
                {
                    await websocket.CloseAsync(WebSocketCloseStatus.ProtocolError, "password fail", CancellationToken.None).ConfigureAwait(false);
                    return;
                }
                await websocket.SendAsync(new ApiControllerResponseInfo
                {
                    Code = ApiControllerResponseCodes.Success,
                    Path = req.Path,
                    RequestId = req.RequestId,
                    Content = "password ok",
                }.ToJson().ToBytes(), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);


                req.Connection = websocket;
                req.SendLock = new SemaphoreSlim(1, 1);
                await HandConnection(req, buffer).ConfigureAwait(false);
            }
            catch (Exception ex)
            {

                LoggerHelper.Instance.Error(ex);
            }
            finally
            {
                try
                {
                    websocket.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }


        private async Task HandConnection(ApiControllerRequestInfo req, IMemoryOwner<byte> buffer)
        {
            while (req.Connection.State == WebSocketState.Open)
            {
                try
                {
                    ValueWebSocketReceiveResult _result = await req.Connection.ReceiveAsync(buffer.Memory, CancellationToken.None);
                    switch (_result.MessageType)
                    {
                        case WebSocketMessageType.Text:
                            {
                                ApiControllerRequestInfo _req = Encoding.UTF8.GetString(buffer.Memory.Slice(0, _result.Count).Span).DeJson<ApiControllerRequestInfo>();
                                _req.Connection = req.Connection;
                                _req.SendLock = req.SendLock;
                                _ = OnMessage(_req).ContinueWith(async (result) =>
                                {
                                    await _req.SendLock.WaitAsync();
                                    try
                                    {
                                        await _req.Connection.SendAsync(result.Result.ToJson().ToBytes(), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        _req.SendLock.Release();
                                    }
                                }).ConfigureAwait(false);
                            }
                            break;
                        case WebSocketMessageType.Binary:
                            break;
                        case WebSocketMessageType.Close:
                            await req.Connection.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed by client", CancellationToken.None).ConfigureAwait(false);
                            break;
                        default:
                            break;
                    }
                }
                catch (Exception ex)
                {
                    LoggerHelper.Instance.Error($"{req.Path}->{ex}");
                }
            }
        }

        private async Task<ApiControllerResponseInfo> OnMessage(ApiControllerRequestInfo model)
        {
            model.Path = model.Path.ToLower();
            if (plugins.TryGetValue(model.Path, out PluginPathCacheInfo plugin) == false)
            {
                return new ApiControllerResponseInfo
                {
                    Content = $"{model.Path} not exists",
                    RequestId = model.RequestId,
                    Path = model.Path,
                    Code = ApiControllerResponseCodes.NotFound,
                    Connection = model.Connection
                };
            }
            if (plugin.HasAccess(plugin.Access) == false)
            {
                return new ApiControllerResponseInfo
                {
                    Content = "no permission",
                    RequestId = model.RequestId,
                    Path = model.Path,
                    Code = ApiControllerResponseCodes.Error,
                    Connection = model.Connection
                };
            }

            try
            {
                ApiControllerParamsInfo param = new ApiControllerParamsInfo
                {
                    RequestId = model.RequestId,
                    Content = model.Content,
                    Connection = model.Connection
                };
                dynamic resultAsync = plugin.Method.Invoke(plugin.Target, new object[] { param });
                object resultObject = null;
                if (plugin.IsVoid == false)
                {
                    if (plugin.IsTask)
                    {
                        await resultAsync.ConfigureAwait(false);
                        if (plugin.IsTaskResult)
                        {
                            resultObject = resultAsync.Result;
                        }
                    }
                    else
                    {
                        resultObject = resultAsync;
                    }
                }
                return new ApiControllerResponseInfo
                {
                    Code = param.Code,
                    Content = param.Code != ApiControllerResponseCodes.Error ? resultObject : param.ErrorMessage,
                    RequestId = model.RequestId,
                    Path = model.Path,
                    Connection = model.Connection
                };
            }
            catch (Exception ex)
            {
                LoggerHelper.Instance.Error($"{model.Path} -> {ex}");
                return new ApiControllerResponseInfo
                {
                    Content = ex.Message,
                    RequestId = model.RequestId,
                    Path = model.Path,
                    Code = ApiControllerResponseCodes.Error,
                    Connection = model.Connection
                };
            }
        }
    }


    public interface IWebServerFileReader
    {
        public byte[] Read(string root, string fileName, out DateTime lastModified);
    }
    public sealed class WebServerFileReader : IWebServerFileReader
    {
        public byte[] Read(string root, string fileName, out DateTime lastModified)
        {
            fileName = Path.Join(root, fileName);
            if (fileName.StartsWith(root) == false)
            {
                throw new Exception("404");
            }

            lastModified = File.GetLastWriteTimeUtc(fileName);
            return File.ReadAllBytes(fileName);
        }
    }

    public struct PluginPathCacheInfo
    {
        /// <summary>
        /// 对象
        /// </summary>
        public object Target { get; set; }
        /// <summary>
        /// 方法
        /// </summary>
        public MethodInfo Method { get; set; }
        /// <summary>
        /// 是否void
        /// </summary>
        public bool IsVoid { get; set; }
        /// <summary>
        /// 是否task
        /// </summary>
        public bool IsTask { get; set; }
        /// <summary>
        /// 是否task result
        /// </summary>
        public bool IsTaskResult { get; set; }

        public int Access { get; set; }
        public Func<int, bool> HasAccess { get; set; }
    }
}
