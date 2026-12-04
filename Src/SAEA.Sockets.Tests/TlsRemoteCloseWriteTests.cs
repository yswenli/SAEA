/****************************************************************************
 * 
  ____    _    _____    _      ____             _        _   
 / ___|  / \  | ____|  / \    / ___|  ___   ___| | _____| |_ 
 \___ \ / _ \ |  _|   / _ \   \___ \ / _ \ / __| |/ / _ \ __|
  ___) / ___ \| |___ / ___ \   ___) | (_) | (__|   <  __/ |_ 
 |____/_/   \_\_____/_/   \_\ |____/ \___/ \___|_|\_\___|\__|
                                                              
 
*Copyright (c) yswenli All Rights Reserved.
*CLR版本： net10.0
*机器名称：WALLE
*公司名称：yswenli
*命名空间：SAEA.Sockets.Tests
*文件名： TlsRemoteCloseWriteTests
*版本号： net10.0
*唯一标识：8c5d3f6e-2a1b-4c7d-9e0f-3a5b7c9d1e2f
*当前的用户域：WALLE
*创建人： yswenli
*电子邮箱：yswenli@outlook.com
*创建时间：2026/12/4 10:00:00
*描述：TLS 对端关闭后服务端继续写入的快速失败与收尾分级用例
*
*=====================================================================
*修改标记
*修改时间：2026/12/4 15:10:00
*修改人： yswenli
*版本号： net10.0
*描述：新增客户端方向用例，覆盖服务端断开后客户端发送走收尾分级、不触发 OnError
*
 *****************************************************************************/
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using SAEA.Sockets;
using SAEA.Sockets.Core.Tcp;
using SAEA.Sockets.Interface;
using SAEA.Sockets.Model;
using SAEA.Sockets.Ssl;
using SAEA.Sockets.Ssl.Internal;

namespace SAEA.Sockets.Tests
{
    /// <summary>
    /// TLS 对端关闭后服务端写方向的收尾用例：写必须快速失败，且不得按错误级别上报。
    /// </summary>
    [TestClass]
    public class TlsRemoteCloseWriteTests
    {
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// 客户端发 close_notify 后：服务端观察到 TLS 关闭再写应快速失败，且不触发 OnError。
        /// </summary>
        /// <returns>该用例的异步执行任务。</returns>
        [TestMethod]
        public async Task SaeaServerSocket_TlsPeerCloseNotify_WriteAfterCloseNotifyFailsWithoutErrorReport()
        {
            var port = GetFreePort();
            var payload = Encoding.ASCII.GetBytes("tls-after-close-notify-" + Guid.NewGuid().ToString("N"));
            var sendResult = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var errors = new ConcurrentBag<string>();
            var collecting = 0;
            IServerSocket server = null;

            using (var bundle = CreateCertificate())
            {
                try
                {
                    var option = new SocketOptionBuilder()
                        .SetSocket(SAEASocketType.Tcp)
                        .UseStream()
                        .WithSsl(bundle.Certificate, SslProtocols.Tls12)
                        .UseConnectionOpened(info => { })
                        .UseInputHandler(async (userToken, reader, flow, token) =>
                        {
                            // 先读走请求数据，再等对端 close_notify 被 BC 标成关闭；
                            // 此时 Pipe 未必有 FIN 的结束标记，写失败判定以 TLS 关闭状态为准。
                            var first = await reader.ReadAsync(token).ConfigureAwait(false);

                            if (!first.IsCompleted)
                                reader.AdvanceTo(first.Buffer.End);

                            await WaitForTlsClosedAsync(server, userToken, TimeSpan.FromSeconds(2)).ConfigureAwait(false);

                            Interlocked.Exchange(ref collecting, 1);

                            try
                            {
                                await server.SendAsync(userToken.ID, new ReadOnlyMemory<byte>(payload), null)
                                    .WaitAsync(TimeSpan.FromSeconds(5))
                                    .ConfigureAwait(false);

                                sendResult.TrySetResult(null);
                            }
                            catch (Exception ex)
                            {
                                sendResult.TrySetResult(ex);
                            }
                        })
                        .SetIP("127.0.0.1")
                        .SetPort(port)
                        .SetActionTimeOut(10 * 1000)
                        .SetFreeTime(60 * 1000)
                        .Build();

                    server = SocketFactory.CreateServerSocket(option);

                    server.OnError += (id, ex) =>
                    {
                        if (Volatile.Read(ref collecting) == 1)
                            errors.Add((id ?? "") + " | " + ex.GetType().Name + " | " + ex.Message);
                    };

                    server.Start();

                    using (var client = await ConnectTlsAsync(port).ConfigureAwait(false))
                    {
                        var ssl = client.Ssl;

                        var request = Encoding.ASCII.GetBytes("close-notify-request");

                        await ssl.WriteAsync(request, 0, request.Length).WaitAsync(WaitTimeout).ConfigureAwait(false);
                        await ssl.FlushAsync().WaitAsync(WaitTimeout).ConfigureAwait(false);

                        // 先发 close_notify，客户端保持连接直到服务端写失败被观察到。
                        await ssl.ShutdownAsync().WaitAsync(WaitTimeout).ConfigureAwait(false);

                        // 服务端此时已把 TLS 判为关闭，继续写应快速失败；连接在断言后再释放。
                        var error = await sendResult.Task.WaitAsync(WaitTimeout).ConfigureAwait(false);

                        Assert.IsNotNull(error, "TLS 对端关闭后继续写入应以异常结束。");
                        Assert.IsInstanceOfType(error, typeof(IOException), "写前检查应在进入 BC 之前抛出 IOException：" + error);
                    }

                    // 续体里的上报可能比发送任务晚一拍，给一个短窗口收尾，不用长睡眠规避问题。
                    await Task.Delay(100).ConfigureAwait(false);
                    Interlocked.Exchange(ref collecting, 0);

                    Assert.AreEqual(0, errors.Count, "TLS 关闭后的写失败属预期收尾，不应触发 OnError：" + string.Join(" || ", errors));
                }
                finally
                {
                    try
                    {
                        if (server != null)
                            server.Stop();
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        /// <summary>
        /// 客户端不发 close_notify 直接关闭套接字：服务端发送同样不得触发 OnError。
        /// </summary>
        /// <returns>该用例的异步执行任务。</returns>
        [TestMethod]
        public async Task SaeaServerSocket_TlsPeerAbruptClose_WriteAfterEofDoesNotRaiseError()
        {
            var port = GetFreePort();
            var payload = Encoding.ASCII.GetBytes("tls-after-abrupt-close-" + Guid.NewGuid().ToString("N"));
            var sendResult = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var errors = new ConcurrentBag<string>();
            var collecting = 0;
            IServerSocket server = null;

            using (var bundle = CreateCertificate())
            {
                try
                {
                    var option = new SocketOptionBuilder()
                        .SetSocket(SAEASocketType.Tcp)
                        .UseStream()
                        .WithSsl(bundle.Certificate, SslProtocols.Tls12)
                        .UseConnectionOpened(info => { })
                        .UseInputHandler(async (userToken, reader, flow, token) =>
                        {
                            while (true)
                            {
                                var result = await reader.ReadAsync(token).ConfigureAwait(false);

                                if (result.IsCompleted)
                                    break;

                                reader.AdvanceTo(result.Buffer.End);
                            }

                            // FIN 触发的 CloseInput 可能失败，只等它把 closed/failed 标记写入即可
                            await WaitForTlsClosedAsync(server, userToken, TimeSpan.FromSeconds(1)).ConfigureAwait(false);

                            Interlocked.Exchange(ref collecting, 1);

                            try
                            {
                                await server.SendAsync(userToken.ID, new ReadOnlyMemory<byte>(payload), null)
                                    .WaitAsync(TimeSpan.FromSeconds(5))
                                    .ConfigureAwait(false);

                                sendResult.TrySetResult(null);
                            }
                            catch (Exception ex)
                            {
                                sendResult.TrySetResult(ex);
                            }
                        })
                        .SetIP("127.0.0.1")
                        .SetPort(port)
                        .SetActionTimeOut(10 * 1000)
                        .SetFreeTime(60 * 1000)
                        .Build();

                    server = SocketFactory.CreateServerSocket(option);

                    server.OnError += (id, ex) =>
                    {
                        if (Volatile.Read(ref collecting) == 1)
                            errors.Add((id ?? "") + " | " + ex.GetType().Name + " | " + ex.Message);
                    };

                    server.Start();

                    var client = await ConnectTlsAsync(port).ConfigureAwait(false);

                    var request = Encoding.ASCII.GetBytes("abrupt-close-request");

                    await client.Ssl.WriteAsync(request, 0, request.Length).WaitAsync(WaitTimeout).ConfigureAwait(false);
                    await client.Ssl.FlushAsync().WaitAsync(WaitTimeout).ConfigureAwait(false);

                    // 不发 close_notify：先关底层套接字，最后才释放 TLS 状态。
                    try { client.Tcp.Client.Close(); } catch { }
                    try { client.Ssl.Dispose(); } catch { }
                    client.Tcp.Dispose();

                    var error = await sendResult.Task.WaitAsync(WaitTimeout).ConfigureAwait(false);

                    await Task.Delay(100).ConfigureAwait(false);
                    Interlocked.Exchange(ref collecting, 0);

                    Assert.IsNotNull(error, "对端直接关闭后继续写入应以异常结束。");
                    Assert.IsInstanceOfType(error, typeof(IOException), "写前检查应在进入 BC 之前抛出 IOException：" + error);
                    Assert.AreEqual(0, errors.Count, "TLS 关闭后的写失败属预期收尾，不应触发 OnError：" + string.Join(" || ", errors));
                }
                finally
                {
                    try
                    {
                        if (server != null)
                            server.Stop();
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        /// <summary>
        /// 同一 TLS 服务端在客户端异常断开后仍能接受新连接并完成一次收发，证明收口没有卡死。
        /// </summary>
        /// <returns>该用例的异步执行任务。</returns>
        [TestMethod]
        public async Task SaeaServerSocket_TlsPeerAbruptClose_ServerAcceptsNextConnection()
        {
            var port = GetFreePort();
            var ack = Encoding.ASCII.GetBytes("tls-ack");
            IServerSocket server = null;

            using (var bundle = CreateCertificate())
            {
                try
                {
                    var option = new SocketOptionBuilder()
                        .SetSocket(SAEASocketType.Tcp)
                        .UseStream()
                        .WithSsl(bundle.Certificate, SslProtocols.Tls12)
                        .UseConnectionOpened(info => { })
                        .UseInputHandler(async (userToken, reader, flow, token) =>
                        {
                            while (true)
                            {
                                var result = await reader.ReadAsync(token).ConfigureAwait(false);

                                if (result.IsCompleted)
                                    break;

                                var hasData = result.Buffer.Length > 0;

                                reader.AdvanceTo(result.Buffer.End);

                                if (hasData)
                                {
                                    try
                                    {
                                        await server.SendAsync(userToken.ID, new ReadOnlyMemory<byte>(ack), null).ConfigureAwait(false);
                                    }
                                    catch (Exception)
                                    {
                                        // 对端可能在响应发出前离开，本用例只关心下一条连接仍可用
                                    }
                                }
                            }
                        })
                        .SetIP("127.0.0.1")
                        .SetPort(port)
                        .SetActionTimeOut(10 * 1000)
                        .SetFreeTime(60 * 1000)
                        .Build();

                    server = SocketFactory.CreateServerSocket(option);

                    server.Start();

                    // 第一条连接完成握手后直接关闭，不发 close_notify。
                    using (var abrupt = await ConnectTlsAsync(port).ConfigureAwait(false))
                    {
                        try { abrupt.Tcp.Client.Close(); } catch { }
                        try { abrupt.Ssl.Dispose(); } catch { }
                    }

                    // 给收口一点时间，但只是短延迟，连接可用性仍由后续收发证明。
                    await Task.Delay(100).ConfigureAwait(false);

                    using (var client = await ConnectTlsAsync(port).ConfigureAwait(false))
                    {
                        var ping = Encoding.ASCII.GetBytes("tls-ping");

                        await client.Ssl.WriteAsync(ping, 0, ping.Length).WaitAsync(WaitTimeout).ConfigureAwait(false);
                        await client.Ssl.FlushAsync().WaitAsync(WaitTimeout).ConfigureAwait(false);

                        var received = new List<byte>();
                        var buffer = new byte[64];

                        using (var cancellation = new CancellationTokenSource(WaitTimeout))
                        {
                            while (received.Count < ack.Length)
                            {
                                var read = await client.Ssl.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellation.Token)
                                    .ConfigureAwait(false);

                                if (read == 0)
                                    break;

                                for (var i = 0; i < read; i++)
                                    received.Add(buffer[i]);
                            }
                        }

                        CollectionAssert.AreEqual(ack, received.ToArray(), "收口后的新连接应能完成一次 TLS 收发。");
                    }
                }
                finally
                {
                    try
                    {
                        if (server != null)
                            server.Stop();
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        /// <summary>
        /// 服务端断开 TLS 连接后：客户端发送应走收尾分级，不触发 OnError。
        /// </summary>
        /// <returns>该用例的异步执行任务。</returns>
        [TestMethod]
        public async Task SaeaClientSocket_TlsServerClose_WriteAfterEofDoesNotRaiseError()
        {
            var port = GetFreePort();
            var payload = Encoding.ASCII.GetBytes("tls-client-after-close-" + Guid.NewGuid().ToString("N"));
            var errors = new ConcurrentBag<string>();
            var collecting = 0;
            var eofSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SaeaClientSocket client = null;
            TlsServerConnection serverConnection = null;
            var listener = new TcpListener(IPAddress.Loopback, port);

            using (var serverCertificate = CreateServerCertificate())
            {
                try
                {
                    listener.Start();

                    var option = new SocketOptionBuilder()
                        .SetSocket(SAEASocketType.Tcp)
                        .UseStream()
                        .WithSsl(tls =>
                        {
                            tls.Protocols = SslProtocols.Tls12;
                            tls.TargetHost = "127.0.0.1";
                            tls.CertificateValidationCallback = (sender, certificate, chain, sslPolicyErrors) => true;
                        })
                        .UseConnectionOpened(info => { })
                        .UseInputHandler(async (userToken, reader, flow, token) =>
                        {
                            while (true)
                            {
                                var result = await reader.ReadAsync(token).ConfigureAwait(false);

                                if (result.IsCompleted)
                                    break;

                                reader.AdvanceTo(result.Buffer.End);
                            }

                            // 入站 EOF 已由 CompleteInput 标记 TLS 关闭；处理器挂住，
                            // 保持连接仍算「已建立」，让随后的发送真正走到 TLS 冷却态。
                            eofSeen.TrySetResult(true);

                            await release.Task.ConfigureAwait(false);
                        })
                        .SetIP("127.0.0.1")
                        .SetPort(port)
                        .SetActionTimeOut(10 * 1000)
                        .SetFreeTime(60 * 1000)
                        .Build();

                    var acceptTask = AcceptTlsServerAsync(listener, serverCertificate);

                    client = SocketFactory.CreateClientSocket(option) as SaeaClientSocket;
                    Assert.IsNotNull(client, "SocketFactory 应返回 SaeaClientSocket。");

                    client.OnError += (id, ex) =>
                    {
                        if (Volatile.Read(ref collecting) == 1)
                            errors.Add((id ?? "") + " | " + ex.GetType().Name + " | " + ex.Message);
                    };

                    using (var cancellation = new CancellationTokenSource(WaitTimeout))
                    {
                        await client.ConnectAsync(cancellation.Token).ConfigureAwait(false);
                    }

                    serverConnection = await acceptTask.WaitAsync(WaitTimeout).ConfigureAwait(false);

                    // 服务端直接断开 TCP，不先发 close_notify，客户端只能靠入站 EOF 判定关闭。
                    serverConnection.Dispose();

                    await eofSeen.Task.WaitAsync(WaitTimeout).ConfigureAwait(false);

                    var tlsClosed = await WaitForClientTlsClosedAsync(client, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    Assert.IsTrue(tlsClosed, "客户端应在服务端断开后把 TLS 判为关闭。");

                    Interlocked.Exchange(ref collecting, 1);

                    // Send 走 TrySendViaTls 的续体分级；TLS 关闭后的 IOException 应只记 Debug。
                    client.Send(payload);

                    // 续体里的上报可能比调用晚一拍，给一个短窗口收尾，不用长睡眠规避问题。
                    await Task.Delay(100).ConfigureAwait(false);
                    Interlocked.Exchange(ref collecting, 0);

                    Assert.AreEqual(0, errors.Count, "TLS 关闭后的客户端写失败属预期收尾，不应触发 OnError：" + string.Join(" || ", errors));
                }
                finally
                {
                    release.TrySetResult(true);

                    try { client?.Dispose(); } catch (Exception) { }
                    try { serverConnection?.Dispose(); } catch (Exception) { }
                    try { listener.Stop(); } catch (Exception) { }
                }
            }
        }

        /// <summary>
        /// 创建 .NET SslStream 服务端可用的自签证书：私钥经 PFX 往返，保证可被 SslStream 稳定访问。
        /// </summary>
        /// <returns>自签证书与私钥</returns>
        private static X509Certificate2 CreateServerCertificate()
        {
            const string password = "saea";

            using (var rsa = RSA.Create(2048))
            {
                var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));

                var usages = new OidCollection
                {
                    new Oid("1.3.6.1.5.5.7.3.1")
                };
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, false));

                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName("localhost");
                san.AddIpAddress(IPAddress.Loopback);
                request.CertificateExtensions.Add(san.Build());

                using (var certificate = request.CreateSelfSigned(
                    DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)))
                {
                    var pfx = certificate.Export(X509ContentType.Pfx, password);
                    return X509CertificateLoader.LoadPkcs12(pfx, password);
                }
            }
        }

        /// <summary>
        /// 创建测试用自签证书：主题与 IP SAN 均为 127.0.0.1。
        /// </summary>
        /// <returns>自签证书与私钥</returns>
        private static SaeaCertificateBundle CreateCertificate()
        {
            return SaeaCertificateFactory.CreateSelfSigned(new SaeaCertificateOptions
            {
                Subject = "CN=127.0.0.1",
                DnsNames = new[] { "localhost" },
                IpAddresses = new[] { "127.0.0.1" }
            });
        }

        /// <summary>
        /// 建立并完成一次 TLS 客户端握手。
        /// </summary>
        /// <param name="port">服务端口</param>
        /// <returns>已握手的 TCP 与 TLS 对象</returns>
        private static async Task<TlsClient> ConnectTlsAsync(int port)
        {
            var tcp = new TcpClient();

            try
            {
                await tcp.ConnectAsync(IPAddress.Loopback, port).WaitAsync(WaitTimeout).ConfigureAwait(false);

                var ssl = new SslStream(tcp.GetStream(), false, (sender, certificate, chain, errors) => true);

                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "127.0.0.1",
                    EnabledSslProtocols = SslProtocols.Tls12
                }).WaitAsync(WaitTimeout).ConfigureAwait(false);

                return new TlsClient(tcp, ssl);
            }
            catch
            {
                try { tcp.Dispose(); } catch { }
                throw;
            }
        }

        /// <summary>
        /// 接受一条客户端连接并完成 TLS 服务端握手。
        /// </summary>
        /// <param name="listener">已启动的监听器</param>
        /// <param name="serverCertificate">服务端自签证书</param>
        /// <returns>已握手的 TCP 与 TLS 对象</returns>
        private static async Task<TlsServerConnection> AcceptTlsServerAsync(TcpListener listener, X509Certificate2 serverCertificate)
        {
            var tcp = await listener.AcceptTcpClientAsync().WaitAsync(WaitTimeout).ConfigureAwait(false);

            try
            {
                var ssl = new SslStream(tcp.GetStream(), false);

                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCertificate,
                    EnabledSslProtocols = SslProtocols.Tls12
                }).WaitAsync(WaitTimeout).ConfigureAwait(false);

                return new TlsServerConnection(tcp, ssl);
            }
            catch
            {
                try { tcp.Dispose(); } catch { }
                throw;
            }
        }

        /// <summary>
        /// 轮询客户端连接的 TLS 状态直到关闭；超时返回 false。
        /// </summary>
        /// <param name="client">客户端实例</param>
        /// <param name="timeout">最长等待时间</param>
        /// <returns>观察到 TLS 已关闭返回 true</returns>
        private static async Task<bool> WaitForClientTlsClosedAsync(SaeaClientSocket client, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                var tls = client.TlsContext as SaeaTlsTransport;

                if (tls != null && tls.IsClosed)
                    return true;

                await Task.Delay(10).ConfigureAwait(false);
            }

            return false;
        }

        /// <summary>
        /// 轮询连接的 TLS 状态直到关闭；超时返回 false，由调用方决定是否继续。
        /// </summary>
        /// <param name="server">服务端实例</param>
        /// <param name="userToken">目标连接令牌</param>
        /// <param name="timeout">最长等待时间</param>
        /// <returns>观察到 TLS 已关闭返回 true</returns>
        private static async Task<bool> WaitForTlsClosedAsync(IServerSocket server, IUserToken userToken, TimeSpan timeout)
        {
            var provider = server as IServerConnectionProvider;

            if (provider == null)
                return false;

            var deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                var tls = provider.GetTlsContext(userToken) as SaeaTlsTransport;

                if (tls != null && tls.IsClosed)
                    return true;

                await Task.Delay(10).ConfigureAwait(false);
            }

            return false;
        }

        /// <summary>取一个当前空闲的回环端口，先占后放，避免与其它用例撞端口。</summary>
        /// <returns>空闲端口号</returns>
        private static int GetFreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);

            listener.Start();

            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        /// <summary>
        /// 已握手的 TLS 服务端连接：用于在测试里主动断开对端。
        /// </summary>
        private sealed class TlsServerConnection : IDisposable
        {
            /// <summary>创建服务端包装。</summary>
            /// <param name="tcp">底层 TCP 连接</param>
            /// <param name="ssl">已握手的 TLS 流</param>
            public TlsServerConnection(TcpClient tcp, SslStream ssl)
            {
                Tcp = tcp;
                Ssl = ssl;
            }

            /// <summary>底层 TCP 连接。</summary>
            public TcpClient Tcp { get; }

            /// <summary>已握手的 TLS 流。</summary>
            public SslStream Ssl { get; }

            /// <summary>直接关闭底层套接字，制造不带 close_notify 的断开。</summary>
            public void Dispose()
            {
                try { Tcp.Client.Close(); } catch { }
                try { Ssl.Dispose(); } catch { }
                try { Tcp.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// 已握手的 TLS 客户端：TCP 套接字用于模拟 FIN，SslStream 用于应用数据。
        /// </summary>
        private sealed class TlsClient : IDisposable
        {
            /// <summary>创建客户端包装。</summary>
            /// <param name="tcp">底层 TCP 连接</param>
            /// <param name="ssl">已握手的 TLS 流</param>
            public TlsClient(TcpClient tcp, SslStream ssl)
            {
                Tcp = tcp;
                Ssl = ssl;
            }

            /// <summary>底层 TCP 连接。</summary>
            public TcpClient Tcp { get; }

            /// <summary>已握手的 TLS 流。</summary>
            public SslStream Ssl { get; }

            /// <summary>依次释放 TLS 流与 TCP 连接。</summary>
            public void Dispose()
            {
                try { Ssl.Dispose(); } catch { }
                try { Tcp.Dispose(); } catch { }
            }
        }
    }
}