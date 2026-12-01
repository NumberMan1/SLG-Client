using System;
using System.Buffers.Binary;
#if !UNITY_WEBGL || UNITY_EDITOR
using System.Net.Sockets;
#endif
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Slg.Protocol;
using UnityEngine.Networking;

namespace Slg.Networking
{
    // 只将已经本地化的网关错误展示给玩家，系统异常由界面给出中文提示。
    internal sealed class GatewayException : Exception
    {
        internal GatewayException(string message, Exception inner = null) : base(message, inner) { }
    }

    internal sealed class ResumeExpiredException : Exception { }

    /// <summary>持有通过网关认证的长连接，原生端使用 TCP，网页端使用 WebSocket。</summary>
    public sealed partial class GatewayConnection : IDisposable
    {
        internal const string RegistrationLengthMessage = "账号和密码均须为 1～8 个字符。";

        // Orbit 帧头包含负载长度、消息类型、序号和错误码，整数按大端序编码。
        private const int HeaderSize = 10;
        private const int MaxPayload = 1024;
        private const int MaxWorldReplyPayload = 8192;
        private const uint ProtocolVersion = 1;
        private const uint ConnectSequence = 1;
        private uint nextSequence = ConnectSequence;
        private bool worldRequestPending;
        private readonly Uri gateway;
        private readonly uint tcpPort;

        /// <summary>网关确认的账号及当前连接的会话编号。</summary>
        public ConnectReply Session { get; }

        /// <summary>通过 HTTP 取得一次性登录票据，再认证长连接。调用方负责释放返回的连接。</summary>
        public static async Task<GatewayConnection> LoginAsync(string gatewayUrl, string account, string password)
        {
            var gateway = ParseGateway(gatewayUrl);
            var login = await RequestTicketAsync(gateway, account, password);
            if (string.IsNullOrEmpty(login.Ticket)) throw new GatewayException("网关返回的登录响应无效。");
            var request = new ConnectRequest { Ticket = login.Ticket, ProtocolVersion = ProtocolVersion, RequestResume = true };
            return await ConnectAsync(gateway, login.TcpPort, account, request);
        }

        // 重连凭据只随当前会话保存在内存中，重建连接时无需再次提交密码。
        internal bool CanResume => Session.ResumeToken.Length != 0;

        internal Task<GatewayConnection> ResumeAsync() => ConnectAsync(gateway, tcpPort, Session.Account,
            new ConnectRequest { ResumeToken = Session.ResumeToken, ProtocolVersion = ProtocolVersion });

        /// <summary>在当前认证连接上读取状态或提交行军。每条连接同一时间只处理一个玩法请求。</summary>
        public async Task<WorldReply> UpdateWorldAsync(WorldRequest request)
        {
            if (worldRequestPending)
            {
                throw new GatewayException("上一条世界请求尚未完成。");
            }
            var payload = request.ToByteArray();
            if (payload.Length > MaxPayload)
            {
                throw new GatewayException("世界请求的数据过大。");
            }
            var sequence = ++nextSequence;
            if (sequence == 0) sequence = ++nextSequence;
            var frame = new byte[HeaderSize + payload.Length];
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), (ushort)payload.Length);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)WorldMessageId.Request);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), sequence);
            Buffer.BlockCopy(payload, 0, frame, HeaderSize, payload.Length);

            worldRequestPending = true;
            try
            {
                return await ExchangeWorldAsync(frame, sequence);
            }
            finally
            {
                worldRequestPending = false;
            }
        }

        private static int ValidateWorldHeader(ReadOnlySpan<byte> header, uint sequence)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(0, 2));
            if (length == 0 || length > MaxWorldReplyPayload ||
                BinaryPrimitives.ReadUInt16BigEndian(header.Slice(2, 2)) != (ushort)WorldMessageId.Reply ||
                BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4)) != sequence ||
                BinaryPrimitives.ReadUInt16BigEndian(header.Slice(8, 2)) != 0)
            {
                throw new GatewayException("网关返回的世界数据无效。");
            }
            return length;
        }

#if !UNITY_WEBGL || UNITY_EDITOR
        private readonly TcpClient tcp;
        private GatewayConnection(TcpClient tcp, Uri gateway, uint tcpPort, ConnectReply session)
        {
            this.tcp = tcp;
            this.gateway = gateway;
            this.tcpPort = tcpPort;
            Session = session;
        }

        private static async Task<GatewayConnection> ConnectAsync(Uri gateway, uint tcpPort, string account, ConnectRequest request)
        {
            if (tcpPort == 0 || tcpPort > 65535)
            {
                throw new GatewayException("网关返回的登录响应无效。");
            }

            var tcp = new TcpClient { NoDelay = true };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            // 主动关闭套接字，使同一个时限覆盖 TCP 建连和认证收发。
            using var closeOnTimeout = timeout.Token.Register(tcp.Dispose);
            try
            {
                await tcp.ConnectAsync(gateway.DnsSafeHost, (int)tcpPort);
                var stream = tcp.GetStream();
                await SendConnectAsync(stream, request, timeout.Token);
                var reply = await ReadConnectAsync(stream, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                ValidateSession(reply, account, request);
                return new GatewayConnection(tcp, gateway, tcpPort, reply);
            }
            catch (Exception error)
            {
                tcp.Dispose();
                if (timeout.IsCancellationRequested)
                {
                    throw new GatewayException("连接认证超时，请重试。", error);
                }
                throw;
            }
        }

#endif
        /// <summary>通过网关创建账号。注册成功后，由调用方发起登录并建立会话。</summary>
        public static async Task RegisterAsync(string gatewayUrl, string account, string password)
        {
            using var request = CreateCredentialRequest(ParseGateway(gatewayUrl), "/v1/register",
                new RegisterRequest { Account = account, Password = password });
            await SendCredentialRequestAsync(request);
            if (request.result != UnityWebRequest.Result.Success || request.responseCode != 201)
            {
                throw new GatewayException(request.responseCode switch
                {
                    400 => RegistrationLengthMessage,
                    0 => "无法连接网关，请检查地址和网络。",
                    409 => "账号已存在，请更换账号或直接登录。",
                    429 => "注册请求过于频繁，请稍后重试。",
                    503 => "注册服务暂不可用，请稍后重试。",
                    _ => $"注册失败（HTTP {request.responseCode}）。"
                });
            }
        }

        private static Uri ParseGateway(string gatewayUrl)
        {
            if (!Uri.TryCreate(gatewayUrl, UriKind.Absolute, out var gateway) ||
                (gateway.Scheme != "http" && gateway.Scheme != "https"))
            {
                throw new GatewayException("网关地址必须以 http:// 或 https:// 开头。");
            }
            return gateway;
        }

        private static void ValidateSession(ConnectReply reply, string account, ConnectRequest request)
        {
            if (reply.ResumeExpired && request.ResumeToken.Length != 0) throw new ResumeExpiredException();
            if (reply.SessionId == 0 || reply.Account != account)
            {
                throw new GatewayException("网关返回的会话信息无效。");
            }
            if (request.ResumeToken.Length != 0) reply.ResumeToken = request.ResumeToken;
        }

        private static async Task<LoginReply> RequestTicketAsync(Uri gateway, string account, string password)
        {
            using var request = CreateCredentialRequest(gateway, "/v1/login",
                new LoginRequest { Account = account, Password = password });
            await SendCredentialRequestAsync(request);
            if (request.result != UnityWebRequest.Result.Success || request.responseCode != 200)
            {
                string message = request.responseCode switch
                {
                    0 => "无法连接网关，请检查地址和网络。",
                    401 => "账号或密码错误。新玩家可选择「注册账号」。",
                    503 => "登录服务暂不可用，请稍后重试。",
                    _ => $"登录失败（HTTP {request.responseCode}）。"
                };
                throw new GatewayException(message);
            }
            return LoginReply.Parser.ParseFrom(request.downloadHandler.data);
        }

        private static UnityWebRequest CreateCredentialRequest(Uri gateway, string path, IMessage credentials)
        {
            // 原生端和网页端共用 HTTP 协议，凭据只提交给指定的网关地址。
            var request = new UnityWebRequest(new Uri(gateway, path).AbsoluteUri, "POST")
            {
                uploadHandler = new UploadHandlerRaw(credentials.ToByteArray()),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = 5,
                redirectLimit = 0
            };
            request.SetRequestHeader("Content-Type", "application/protobuf");
            return request;
        }

        private static Task SendCredentialRequestAsync(UnityWebRequest request)
        {
            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            request.SendWebRequest().completed += _ => finished.TrySetResult(true);
            return finished.Task;
        }

#if !UNITY_WEBGL || UNITY_EDITOR
        private static async Task SendConnectAsync(NetworkStream stream, ConnectRequest request, CancellationToken token)
        {
            var payload = request.ToByteArray();
            if (payload.Length > MaxPayload)
            {
                throw new GatewayException("连接请求的数据过大。");
            }
            var frame = new byte[HeaderSize + payload.Length];
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), (ushort)payload.Length);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)SessionMessageId.ConnectRequest);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), ConnectSequence);
            Buffer.BlockCopy(payload, 0, frame, HeaderSize, payload.Length);
            await stream.WriteAsync(frame, 0, frame.Length, token);
        }

        private static async Task<ConnectReply> ReadConnectAsync(NetworkStream stream, CancellationToken token)
        {
            var header = new byte[HeaderSize];
            await ReadExactlyAsync(stream, header, token);
            int size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0, 2));
            if (size == 0 || size > MaxPayload ||
                BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2)) != (ushort)SessionMessageId.ConnectReply ||
                BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4)) != ConnectSequence ||
                BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(8, 2)) != 0)
            {
                throw new GatewayException("网关返回的认证响应无效。");
            }
            var payload = new byte[size];
            await ReadExactlyAsync(stream, payload, token);
            return ConnectReply.Parser.ParseFrom(payload);
        }

        private static async Task ReadExactlyAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
        {
            // TCP 读取可能只返回部分数据，凑齐所需字节后再解析帧。
            int offset = 0;
            while (offset < buffer.Length)
            {
                int count = await stream.ReadAsync(buffer, offset, buffer.Length - offset, token);
                if (count == 0)
                {
                    throw new GatewayException("数据接收完成前连接已断开。");
                }
                offset += count;
            }
        }

        private async Task<WorldReply> ExchangeWorldAsync(byte[] frame, uint sequence)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var closeOnTimeout = timeout.Token.Register(tcp.Dispose);
            var stream = tcp.GetStream();
            await stream.WriteAsync(frame, 0, frame.Length, timeout.Token);
            var header = new byte[HeaderSize];
            await ReadExactlyAsync(stream, header, timeout.Token);
            var payload = new byte[ValidateWorldHeader(header, sequence)];
            await ReadExactlyAsync(stream, payload, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return WorldReply.Parser.ParseFrom(payload);
        }

        /// <summary>关闭认证后的 TCP 连接。</summary>
        public void Dispose() => tcp.Dispose();
#endif
    }
}
