using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GuyanwuMic
{
    // 进程内 WebSocket 服务器(仅 loopback), 供同机 UE 连接接收 user/bot/interrupt 帧。
    // 用 TcpListener + WebSocket.CreateFromStream 而非 HttpListener: 后者在非管理员(asInvoker)下
    // 绑 127.0.0.1 前缀会 Access denied, 且按 Host 头路由(UE 用 127.0.0.1 连 localhost 前缀会 400);
    // TcpListener 绑 loopback 高端口免管理员/免 urlacl, 且不在乎 UE 拨 localhost 还是 127.0.0.1。
    // 只手写极小的 HTTP Upgrade 握手, RFC6455 分帧交给 WebSocket。
    public class UeRelayServer
    {
        const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";   // RFC6455 魔术串

        readonly Action<string> _log;
        TcpListener _listener;
        CancellationTokenSource _cts;

        sealed class ClientConn
        {
            public WebSocket Ws;
            public readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);   // WebSocket 禁并发 SendAsync
        }
        readonly ConcurrentDictionary<Guid, ClientConn> _clients = new ConcurrentDictionary<Guid, ClientConn>();

        public UeRelayServer(Action<string> log) { _log = log; }

        public int ClientCount => _clients.Count;

        public void Start(int port)
        {
            Stop();
            _cts = new CancellationTokenSource();
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, port);
                _listener.Start();
                _ = AcceptLoop(_cts.Token);
                _log?.Invoke($"[UE中转] 已启动 ws://127.0.0.1:{port}/ue_ws (等待 UE 连接)");
            }
            catch (Exception ex)
            {
                _log?.Invoke("[UE中转] 启动失败 " + ex.Message);
            }
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _listener = null;
            foreach (var kv in _clients)
            {
                try { kv.Value.Ws?.Abort(); kv.Value.Ws?.Dispose(); } catch { }
            }
            _clients.Clear();
            _cts = null;
        }

        async Task AcceptLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await _listener.AcceptTcpClientAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex) { _log?.Invoke("[UE中转] accept 异常 " + ex.Message); break; }
                _ = HandleClient(tcp, ct);   // 每个连接独立处理, 不阻塞 accept
            }
        }

        async Task HandleClient(TcpClient tcp, CancellationToken ct)
        {
            var id = Guid.NewGuid();
            try
            {
                tcp.NoDelay = true;
                var stream = tcp.GetStream();
                string key = await ReadHandshakeKey(stream, ct);
                if (key == null) { tcp.Close(); return; }

                string accept = Convert.ToBase64String(
                    SHA1.HashData(Encoding.ASCII.GetBytes(key + WsGuid)));
                string resp = "HTTP/1.1 101 Switching Protocols\r\n" +
                              "Upgrade: websocket\r\n" +
                              "Connection: Upgrade\r\n" +
                              "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
                byte[] respBytes = Encoding.ASCII.GetBytes(resp);
                await stream.WriteAsync(respBytes, ct);
                await stream.FlushAsync(ct);

                var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null,
                                                    keepAliveInterval: TimeSpan.FromSeconds(30));
                var conn = new ClientConn { Ws = ws };
                _clients[id] = conn;
                _log?.Invoke($"[UE中转] UE 已连接 (当前 {_clients.Count} 个)");

                // 只用于探测 UE 断开(UE 一般不发消息); 收到 Close 或异常即清理。
                var buf = new byte[1024];
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log?.Invoke("[UE中转] 连接处理结束 " + ex.Message); }
            finally
            {
                if (_clients.TryRemove(id, out var c))
                {
                    try { c.Ws?.Dispose(); } catch { }
                    _log?.Invoke($"[UE中转] UE 断开 (当前 {_clients.Count} 个)");
                }
                try { tcp.Close(); } catch { }
            }
        }

        // 读到 "\r\n\r\n" 为止, 从头部里取 Sec-WebSocket-Key; 失败返回 null。
        static async Task<string> ReadHandshakeKey(NetworkStream stream, CancellationToken ct)
        {
            var sb = new StringBuilder();
            var one = new byte[1];
            int guard = 0;
            while (guard++ < 16384)   // 防恶意超长头
            {
                int n = await stream.ReadAsync(one, ct);
                if (n == 0) return null;
                sb.Append((char)one[0]);
                if (sb.Length >= 4 &&
                    sb[sb.Length - 1] == '\n' && sb[sb.Length - 2] == '\r' &&
                    sb[sb.Length - 3] == '\n' && sb[sb.Length - 4] == '\r')
                    break;
            }
            foreach (var line in sb.ToString().Split("\r\n"))
            {
                int c = line.IndexOf(':');
                if (c <= 0) continue;
                if (line.Substring(0, c).Trim().Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                    return line.Substring(c + 1).Trim();
            }
            return null;
        }

        // 从任意线程向所有已连 UE 广播一条 JSON 文本; 发送失败的连接即移除。
        public void Broadcast(string json)
        {
            byte[] payload = Encoding.UTF8.GetBytes(json);
            foreach (var kv in _clients)
            {
                _ = SendOne(kv.Key, kv.Value, payload);
            }
        }

        async Task SendOne(Guid id, ClientConn conn, byte[] payload)
        {
            await conn.SendLock.WaitAsync();
            try
            {
                if (conn.Ws.State == WebSocketState.Open)
                    await conn.Ws.SendAsync(new ArraySegment<byte>(payload),
                                            WebSocketMessageType.Text, true, CancellationToken.None);
                else
                    RemoveDead(id, conn);
            }
            catch
            {
                RemoveDead(id, conn);
            }
            finally { conn.SendLock.Release(); }
        }

        void RemoveDead(Guid id, ClientConn conn)
        {
            if (_clients.TryRemove(id, out _))
            {
                try { conn.Ws?.Abort(); conn.Ws?.Dispose(); } catch { }
            }
        }
    }
}
