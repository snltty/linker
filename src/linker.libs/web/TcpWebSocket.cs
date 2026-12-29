using linker.libs.websocket;
using System;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace linker.libs.web
{
    /// <summary>
    /// 基于原始 socket 的 websocket 实现，不依赖 http.sys
    /// win7 的 http.sys 不支持 websocket，HttpListener 无法升级，这里自己实现帧收发
    /// </summary>
    public sealed class TcpWebSocket : WebSocket
    {
        private readonly Socket socket;
        private readonly NetworkStream stream;
        private readonly SemaphoreSlim sendLock = new(1, 1);

        /// <summary>
        /// 接收缓存，握手后可能已经带了少量数据
        /// </summary>
        private byte[] receiveBuffer = new byte[16 * 1024];
        private int receiveLength = 0;

        private WebSocketState state = WebSocketState.Open;
        private WebSocketCloseStatus closeStatus = WebSocketCloseStatus.Empty;
        private string closeStatusDescription = string.Empty;

        public TcpWebSocket(Socket socket, byte[] remain, int remainOffset, int remainLength)
        {
            this.socket = socket;
            this.stream = new NetworkStream(socket, false);
            if (remainLength > 0)
            {
                Buffer.BlockCopy(remain, remainOffset, receiveBuffer, 0, remainLength);
                receiveLength = remainLength;
            }
        }

        public override WebSocketCloseStatus? CloseStatus => closeStatus;
        public override string CloseStatusDescription => closeStatusDescription;
        public override WebSocketState State => state;
        public override string SubProtocol => string.Empty;

        public override void Abort()
        {
            state = WebSocketState.Aborted;
            CloseSocket();
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            int messageLength = 0;
            WebSocketMessageType messageType = WebSocketMessageType.Text;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (receiveLength >= 2 && WebSocketFrameInfo.TryParse(receiveBuffer.AsMemory(0, receiveLength), out WebSocketFrameInfo frame))
                {
                    switch (frame.Opcode)
                    {
                        case WebSocketFrameInfo.EnumOpcode.Close:
                            {
                                if (frame.PayloadData.Length >= 2)
                                {
                                    closeStatus = (WebSocketCloseStatus)(int)BinaryPrimitives.ReadUInt16BigEndian(frame.PayloadData.Span);
                                }
                                SendFrame(WebSocketFrameInfo.EnumOpcode.Close, frame.PayloadData);
                                state = WebSocketState.CloseReceived;
                                Consume(frame.TotalLength);
                                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, closeStatus, closeStatusDescription);
                            }
                        case WebSocketFrameInfo.EnumOpcode.Ping:
                            {
                                SendFrame(WebSocketFrameInfo.EnumOpcode.Pong, frame.PayloadData);
                                Consume(frame.TotalLength);
                                continue;
                            }
                        case WebSocketFrameInfo.EnumOpcode.Pong:
                            {
                                Consume(frame.TotalLength);
                                continue;
                            }
                        case WebSocketFrameInfo.EnumOpcode.Text:
                        case WebSocketFrameInfo.EnumOpcode.Binary:
                        case WebSocketFrameInfo.EnumOpcode.Data:
                            {
                                int payloadLength = frame.PayloadData.Length;
                                if (messageLength + payloadLength > buffer.Count)
                                {
                                    //单条消息超过接收缓存，按协议错误断开
                                    await CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too big", CancellationToken.None).ConfigureAwait(false);
                                    throw new WebSocketException("message too big");
                                }
                                if (messageLength == 0 && frame.Opcode != WebSocketFrameInfo.EnumOpcode.Data)
                                {
                                    messageType = frame.Opcode == WebSocketFrameInfo.EnumOpcode.Text ? WebSocketMessageType.Text : WebSocketMessageType.Binary;
                                }
                                if (payloadLength > 0)
                                {
                                    frame.PayloadData.CopyTo(new Memory<byte>(buffer.Array, buffer.Offset + messageLength, payloadLength));
                                    messageLength += payloadLength;
                                }
                                bool fin = frame.Fin == WebSocketFrameInfo.EnumFin.Fin;
                                Consume(frame.TotalLength);
                                if (fin)
                                {
                                    return new WebSocketReceiveResult(messageLength, messageType, true);
                                }
                                continue;
                            }
                        default:
                            {
                                //保留操作码，直接丢弃
                                Consume(frame.TotalLength);
                                continue;
                            }
                    }
                }

                //数据不够一个完整帧，继续读
                if (await ReadMoreAsync(cancellationToken).ConfigureAwait(false) == false)
                {
                    state = WebSocketState.Aborted;
                    return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
                }
            }
        }

        private async Task<bool> ReadMoreAsync(CancellationToken cancellationToken)
        {
            if (receiveLength >= receiveBuffer.Length)
            {
                byte[] bigger = new byte[receiveBuffer.Length * 2];
                Buffer.BlockCopy(receiveBuffer, 0, bigger, 0, receiveLength);
                receiveBuffer = bigger;
            }
            int length = await stream.ReadAsync(receiveBuffer.AsMemory(receiveLength), cancellationToken).ConfigureAwait(false);
            if (length <= 0)
            {
                return false;
            }
            receiveLength += length;
            return true;
        }

        private void Consume(int length)
        {
            if (length >= receiveLength)
            {
                receiveLength = 0;
                return;
            }
            Buffer.BlockCopy(receiveBuffer, length, receiveBuffer, 0, receiveLength - length);
            receiveLength -= length;
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            WebSocketFrameInfo.EnumOpcode opcode = messageType == WebSocketMessageType.Text
                ? WebSocketFrameInfo.EnumOpcode.Text
                : WebSocketFrameInfo.EnumOpcode.Binary;
            return SendFrameAsync(opcode, new Memory<byte>(buffer.Array, buffer.Offset, buffer.Count), cancellationToken);
        }

        private void SendFrame(WebSocketFrameInfo.EnumOpcode opcode, Memory<byte> data)
        {
            SendFrameAsync(opcode, data, CancellationToken.None).GetAwaiter().GetResult();
        }

        private async Task SendFrameAsync(WebSocketFrameInfo.EnumOpcode opcode, Memory<byte> data, CancellationToken cancellationToken)
        {
            byte[] bytes = WebSocketParser.BuildFrameData(new WebSocketFrameRemarkInfo
            {
                Fin = WebSocketFrameInfo.EnumFin.Fin,
                Opcode = opcode,
                Data = data,
            }, out int length);

            await sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (state == WebSocketState.Aborted || state == WebSocketState.Closed)
                {
                    return;
                }
                await stream.WriteAsync(bytes.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            finally
            {
                WebSocketParser.Return(bytes);
                sendLock.Release();
            }
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken)
        {
            if (state != WebSocketState.Open && state != WebSocketState.CloseReceived)
            {
                return Task.CompletedTask;
            }
            this.closeStatus = closeStatus;
            this.closeStatusDescription = statusDescription ?? string.Empty;

            int length = 2 + (statusDescription == null ? 0 : statusDescription.Length);
            byte[] payload = new byte[length];
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(0, 2), (ushort)(int)closeStatus);
            if (statusDescription != null && statusDescription.Length > 0)
            {
                System.Text.Encoding.UTF8.GetBytes(statusDescription).AsSpan(0, Math.Min(statusDescription.Length, length - 2)).CopyTo(payload.AsSpan(2));
            }
            SendFrame(WebSocketFrameInfo.EnumOpcode.Close, payload);

            state = WebSocketState.CloseSent;
            try
            {
                socket.Shutdown(SocketShutdown.Send);
            }
            catch (Exception)
            {
            }
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken)
        {
            return CloseAsync(closeStatus, statusDescription, cancellationToken);
        }

        public override void Dispose()
        {
            state = WebSocketState.Closed;
            CloseSocket();
        }

        private void CloseSocket()
        {
            try { stream.Dispose(); } catch (Exception) { }
            try { socket.Dispose(); } catch (Exception) { }
        }
    }
}
