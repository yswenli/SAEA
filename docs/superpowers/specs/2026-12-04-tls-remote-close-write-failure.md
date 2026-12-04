# TLS 对端关闭后的写失败处理

- 日期：2026-12-04
- 范围：`SAEA.Sockets`、`SAEA.Sockets.Pipeline`、`SAEA.Http`

## 1. 现象

HTTPS 场景下，客户端收到部分响应后取消下载或直接关闭连接，服务端日志出现完整堆栈的错误：

```
IOException: Cannot write application data on closed/failed TLS connection
```

错误由 `SAEA.Http.Base.Net.HttpSocket` 的 `OnError` 打印，并伴随 HTTP 层重复的「响应写出失败」调试日志。大文件或流式响应在被取消后仍会继续逐块尝试写出，直到连接被回收。

## 2. 根因链

1. 对端关闭 TLS 连接时，可能发送 close_notify；也可能只关闭 TCP（FIN）。
2. FIN 触发 `SaeaConnection.CompleteInput`，其中调用 `tls.CloseInput()`。`CloseInput()` 只是「输入方向到达 EOF」的通知，不会发送 close_notify；对端未先发 close_notify 时，BouncyCastle 会把连接判为 closed/failed。
3. 此后服务端仍在写响应。`SaeaConnection.WriteAsync` 原先只检查 `IsClosed`，不检查 `_tls.IsClosed`，直接进入 `WriteApplicationData`，BC 抛出上述 `IOException`。
4. `SaeaServerSocket.SendAsyncCore` 与 `TrySendViaTls` 只按 `SendTeardownClassifier.IsExpectedSendTeardown` 分级，TLS 关闭异常不匹配，于是上报 `OnError`。
5. `HttpConnectionSession.WriteBytesSafeAsync` / `WriteFrameSafeAsync` 各自吞异常打 Debug，连接不会因写失败提前收口；`HttpBigDataResult` 只靠 `Channel.IsActive` 退出，于是继续白写。
6. `ChannelPipelineExecutor.DrainOnRemoteEofAsync` 在写方向已失效时打 Warn，放大噪音。

日志时间戳不可用于推断因果：`LogHelper` 用 ConcurrentBag 收集并由后台批量落盘，落盘时才取时间戳。

## 3. 修复策略

### 3.1 写前快速失败

`SaeaConnection.WriteAsync` 在取得 `_tlsLock` 之后、调用 `WriteApplicationData` 之前检查 `_tls.IsClosed`。关闭时直接抛出 `IOException("TLS 连接已关闭，不能继续写入。")`，不进入 BC。检查放在锁内，与 `CloseInput` / `Close` 使用同一把锁，避免 check-then-act。

### 3.2 收尾分级纳入 TLS 关闭态

TLS 发送路径（`SaeaServerSocket.SendAsyncCore` 的 TLS 分支与 `TrySendViaTls` 的续体）在 catch/续体中读取 `connection.IsTlsClosed` 快照：只有「TLS 已关闭且异常为 `IOException`」才与 `IsExpectedSendTeardown` 一起视为预期收尾，只记 Debug，不触发 `OnError`。关闭态下的非 IO 异常仍按故障上报。异常仍重新抛出，调用方 Task 的失败语义不变。客户端方向、服务端 `End` 与 HTTP/WebSocket 升级写失败的同类分级见 `2026-12-04-debug-log-switch-and-teardown.md`。

`IsTlsClosed` 是 `SaeaConnection` 的内部属性（`_tls != null && _tls.IsClosed`）：公开的 `ISaeaTlsContext` 只暴露握手与证书信息，没有 `IsClosed`，直接用 `connection.Tls.IsClosed` 无法通过编译；内部属性还能避免把关闭状态判定扩散成公开 API。

明文路径不变：只有能拿到 TLS 连接对象的 TLS 发送分支增加了该判断。

### 3.3 HTTP 写失败后停止继续写

`HttpConnectionSession` 新增连接级失败处理：

- `Channel` 为 null 或已不活跃时直接返回，不记录；
- 每个连接最多记录一条 Debug，使用 `Interlocked.CompareExchange` 保证只记一次；
- 异常为 `ChannelClosedException`（底层发送失败被管线包装后的类型）时请求 `Channel.CloseAsync("http-write-failed")`，让 `Channel.IsActive` 立即转 false，流式/大文件响应下一轮检查即可退出；
- 其他异常（例如 `MaxPendingWrites` 的 `InvalidOperationException`）不触发断连。

safe 写「不向业务抛出」的契约、`WriteBytesAndCloseAsync` / `WriteFrameAndCloseAsync` 的语义均未改变。

### 3.4 排空告警降级

`ChannelPipelineExecutor.DrainOnRemoteEofAsync` 中「写方向已失效」分支由 Warn 改为 Debug；超时分支的 Warn 保留。TLS 远端关闭后写方向不可恢复，继续排空没有意义。

## 4. 与明文 TCP 半关的差异

明文 TCP 支持半关：客户端 `shutdown(SHUT_WR)` 后服务端只把对端 EOF 当作入站结束，写方向仍可用，因此可以在有界排空预算内把响应正文写完。

TLS 下对端关闭即终态：收到 close_notify 或 FIN 后，BC 已将连接判为 closed/failed，写方向不可恢复。服务端会立即停止写出并收口，不再承诺「半关后写完响应」。`WebConfig.RemoteEofDrainTimeout` 的半关等待对 TLS 不适用。

## 5. 测试覆盖

- `SAEA.Sockets.Tests/TlsRemoteCloseWriteTests`
  - `SaeaServerSocket_TlsPeerCloseNotify_WriteAfterCloseNotifyFailsWithoutErrorReport`：close_notify 后写以 `IOException` 快速失败，`OnError` 不触发。客户端保持 TCP 连接直到断言完成，避免未读数据把关闭变成 RST。
  - `SaeaServerSocket_TlsPeerAbruptClose_WriteAfterEofDoesNotRaiseError`：客户端不发 close_notify 直接关闭，发送失败不触发 `OnError`。
  - `SaeaServerSocket_TlsPeerAbruptClose_ServerAcceptsNextConnection`：异常断开后同一服务端仍能接受新连接并完成一次收发。
- `SAEA.Http.Tests/HttpsClientAbortWriteTests`
  - `WebHost_HttpsClientAbortsDownload_ServesNextRequestAndStopsPromptly`：HTTPS 大文件下载中途断开后，新请求返回 200，`host.Stop()` 在 10 秒内返回。

时序取舍：用短轮询等待 `Tls.IsClosed` 或短 `Task.Delay` 让 EOF 收尾先完成，避免发送抢在关闭标记之前；close_notify 用例中客户端保持 TCP 连接直到发送结果返回，防止未读字节把 FIN 变成 RST；未使用长睡眠规避问题。

## 6. 已知限制

- 分类条件现在是「TLS 已关闭且异常为 `IOException`」，不是仅看关闭态；关闭态下的非 IO 异常（例如锁等待 `TimeoutException`）仍会上报 `OnError`，避免吞掉真实故障。
- 服务端 `End` 的 TLS 收尾发送、客户端 `TrySendViaTls` 续体、HTTP WebSocket 升级后的原始发送已补全为同一分级。
- 客户端只发 close_notify、不关闭 TCP 时，服务端可能先读到关闭记录但不触发 `CompleteInput`；此类场景依赖首次写失败来发现，写失败后由本次分级与快速收口兜底。
- `SendTeardownClassifier` 自身未把 `IOException` 列为收尾；TLS 关闭态下的 `IOException` 由外层组合条件识别，依据仍是连接关闭状态加异常类型，而不是异常文本。