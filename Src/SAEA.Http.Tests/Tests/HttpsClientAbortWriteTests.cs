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
*命名空间：SAEA.Http.Tests
*文件名： HttpsClientAbortWriteTests
*版本号： net10.0
*唯一标识：2f7d4c1a-9b3e-4a6d-8c5f-1e9a3b7d2c4f
*当前的用户域：WALLE
*创建人： yswenli
*电子邮箱：yswenli@outlook.com
*创建时间：2026/12/4 10:00:00
*描述：HTTPS 客户端中途取消下载后服务端继续写出与收口的端到端用例
*
*=====================================================================
*修改标记
*修改时间：2026/12/4 10:00:00
*修改人： yswenli
*版本号： net10.0
*描述：新增，验证 TLS 客户端中断大文件下载后新请求仍可用且 Stop 不挂死
*
 *****************************************************************************/
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using SAEA.Http;
using SAEA.Sockets.Ssl;

namespace SAEA.Http.Tests
{
    /// <summary>
    /// HTTPS 大文件响应写出期间客户端断开：服务端应停止白写、继续服务新请求并按时收口。
    /// </summary>
    [TestClass]
    public class HttpsClientAbortWriteTests
    {
        private const int BodySize = 4 * 1024 * 1024 + 16;

        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(20);

        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// 下载 4MB 文件读到部分正文后断开，再发一次 HTTPS 请求应返回 200，且 Stop 在 10 秒内返回。
        /// </summary>
        /// <returns>该用例的异步执行任务。</returns>
        [TestMethod]
        public async Task WebHost_HttpsClientAbortsDownload_ServesNextRequestAndStopsPromptly()
        {
            var rootName = "saea-https-abort-" + Guid.NewGuid().ToString("N");
            var rootPath = Path.Combine(Path.GetDirectoryName(AppDomain.CurrentDomain.BaseDirectory), rootName);
            var largeName = "large-" + Guid.NewGuid().ToString("N") + ".bin";
            var smallName = "ok-" + Guid.NewGuid().ToString("N") + ".txt";
            var smallBody = "https-abort-ok";

            Directory.CreateDirectory(rootPath);
            File.WriteAllBytes(Path.Combine(rootPath, largeName), CreatePayload());
            File.WriteAllText(Path.Combine(rootPath, smallName), smallBody);

            var port = GetFreePort();
            var host = new WebHost(root: rootName, port: port, isStaticsCached: false, isZiped: false);
            var stopped = false;

            using (var bundle = CreateCertificate())
            {
                host.WebConfig.UseSsl(options =>
                {
                    options.Protocols = SslProtocols.Tls12;
                    options.ServerCertificate = bundle.Certificate;
                });

                try
                {
                    host.Start();

                    await AbortDownloadAsync(port, "/" + largeName).ConfigureAwait(false);

                    // 取消下载后立即发起新请求：旧连接的写失败不能影响新连接。
                    var response = await GetAsync(port, "/" + smallName).ConfigureAwait(false);

                    StringAssert.StartsWith(response, "HTTP/1.1 200", "中断下载后新的 HTTPS 请求应返回 200。");
                    StringAssert.Contains(response, smallBody, "新的 HTTPS 请求应返回完整正文。");

                    var stopwatch = Stopwatch.StartNew();

                    await Task.Run(() => host.Stop()).WaitAsync(StopTimeout).ConfigureAwait(false);

                    stopped = true;

                    Assert.IsTrue(stopwatch.Elapsed < StopTimeout, "host.Stop 应在 10 秒内返回，实际耗时：" + stopwatch.Elapsed);
                }
                finally
                {
                    if (!stopped)
                        StopQuietly(host);

                    DeleteDirectory(rootPath);
                }
            }
        }

        /// <summary>
        /// 发起大文件 GET，只读取部分正文就关闭 TLS 与 TCP，模拟取消下载。
        /// </summary>
        /// <param name="port">服务端口</param>
        /// <param name="path">请求路径</param>
        /// <returns>该用例的异步执行任务。</returns>
        private static async Task AbortDownloadAsync(int port, string path)
        {
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, port).WaitAsync(WaitTimeout).ConfigureAwait(false);

                using (var ssl = new SslStream(tcp.GetStream(), false, (sender, certificate, chain, errors) => true))
                {
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "127.0.0.1",
                        EnabledSslProtocols = SslProtocols.Tls12
                    }).WaitAsync(WaitTimeout).ConfigureAwait(false);

                    var request = Encoding.ASCII.GetBytes(
                        "GET " + path + " HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");

                    await ssl.WriteAsync(request, 0, request.Length).WaitAsync(WaitTimeout).ConfigureAwait(false);
                    await ssl.FlushAsync().WaitAsync(WaitTimeout).ConfigureAwait(false);

                    // 只读到响应中途就退出：服务端此时仍在流式写出剩余正文。
                    var buffer = new byte[16 * 1024];
                    var total = 0;

                    using (var cancellation = new CancellationTokenSource(WaitTimeout))
                    {
                        while (total < 64 * 1024)
                        {
                            var read = await ssl.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellation.Token)
                                .ConfigureAwait(false);

                            if (read == 0)
                                break;

                            total += read;
                        }
                    }

                    Assert.IsTrue(total > 0, "中断前应至少读到一部分响应。");
                }
            }
        }

        /// <summary>
        /// 完成一次 HTTPS GET，读到连接关闭为止。
        /// </summary>
        /// <param name="port">服务端口</param>
        /// <param name="path">请求路径</param>
        /// <returns>状态行、报头与正文</returns>
        private static async Task<string> GetAsync(int port, string path)
        {
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, port).WaitAsync(WaitTimeout).ConfigureAwait(false);

                using (var ssl = new SslStream(tcp.GetStream(), false, (sender, certificate, chain, errors) => true))
                {
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "127.0.0.1",
                        EnabledSslProtocols = SslProtocols.Tls12
                    }).WaitAsync(WaitTimeout).ConfigureAwait(false);

                    var request = Encoding.ASCII.GetBytes(
                        "GET " + path + " HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");

                    await ssl.WriteAsync(request, 0, request.Length).WaitAsync(WaitTimeout).ConfigureAwait(false);
                    await ssl.FlushAsync().WaitAsync(WaitTimeout).ConfigureAwait(false);

                    var text = new StringBuilder();
                    var buffer = new byte[16 * 1024];

                    using (var cancellation = new CancellationTokenSource(WaitTimeout))
                    {
                        while (true)
                        {
                            var read = await ssl.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellation.Token)
                                .ConfigureAwait(false);

                            if (read == 0)
                                break;

                            text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                        }
                    }

                    return text.ToString();
                }
            }
        }

        /// <summary>
        /// 创建固定内容的大文件负载，长度超过 4MB。
        /// </summary>
        /// <returns>负载字节</returns>
        private static byte[] CreatePayload()
        {
            var payload = new byte[BodySize];

            for (var i = 0; i < payload.Length; i++)
                payload[i] = (byte)('a' + i % 26);

            return payload;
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
        /// 有界停止服务：即使 Stop 卡住也不能让清理阶段把用例永久挂住。
        /// </summary>
        /// <param name="host">待停止的主机</param>
        private static void StopQuietly(WebHost host)
        {
            if (host == null)
                return;

            try
            {
                Task.Run(() => host.Stop()).Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 删除临时站点目录，删不掉不影响用例结论。
        /// </summary>
        /// <param name="path">目录完整路径</param>
        private static void DeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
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
    }
}