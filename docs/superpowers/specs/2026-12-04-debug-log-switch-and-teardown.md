# Debug 日志开关、日志顺序与 TLS 收尾分级补全

- 日期：2026-12-04
- 范围：`SAEA.Common`、`SAEA.Sockets`、`SAEA.Http`

## 1. 背景

### 1.1 Debug 缺少全局开关

`LogHelper.Debug` 没有级别开关，生产环境无法整体关闭调试输出，只能逐处删除调用。带异常或参数的重载在调用点就会序列化参数，即使最终不关心这些日志，开销也已经发生。

### 1.2 重复输出与时间顺序错乱

旧实现有三个问题叠加：

- `_cache` 使用 `ConcurrentBag<LogItem>`，出队顺序不是 FIFO；
- 后台线程落盘时才调用 `DateTimeHelper.ToString()` 取时间戳，日志顺序与真实发生顺序不一致；
- `Debug` 先调用 `ConsoleHelper.WriteLine`（控制台 + Console 专属日志文件），又把同一条写入 `LogHelper` 队列，后台再 `Console.WriteLine` 一次。

结果同一条 Debug 会相隔约 500ms 出现两遍，且不同级别之间顺序错乱，截图里的日志时间也不能用来推断因果。

### 1.3 TLS 收尾分级仍有遗漏

上一轮只覆盖了服务端 `SendAsyncCore` TLS 分支和 `TrySendViaTls` 的续体，并且条件写成「预期收尾或 TLS 已关闭」。这有两个问题：

- 关闭态下即使是锁等待超时等非 IO 异常也会被吞掉，真实故障漏报；
- 服务端 `End` 的 TLS 收尾发送、客户端 TLS 发送续体、HTTP WebSocket 升级后的原始发送仍未纳入同一分级。

## 2. Debug 全局开关

`SAEA.Common.LogHelper` 新增静态属性：

```csharp
public static bool DebugEnabled { get; set; }
```

- 背衬字段 `private static int _debugEnabled = 1;`，`get` 用 `Volatile.Read`，`set` 用 `Volatile.Write`，读写线程安全；
- 默认开启；
- `Debug(string des, params object[] @params)` 与 `Debug(string des, byte[] data)` 在方法首行判断 `if (!DebugEnabled) return;`，位置早于任何字符串拼接、参数序列化和 UTF-8 解码；
- 关闭后不构造字符串、不序列化参数、不写控制台与日志文件。

`Info` / `Warn` / `Error` 不增加开关，行为不变。

## 3. 日志顺序与去重

`LogHelper` 内部调整：

1. `_cache` 由 `ConcurrentBag<LogItem>` 改为 `ConcurrentQueue<LogItem>`；
2. `LogItem` 增加 `Time`，`Write` 在入队时用 `DateTimeHelper.ToString()` 记录时间戳；
3. 后台循环用 `TryDequeue`，输出使用 `logItem.Time` 而不是落盘时刻，保证 FIFO 与真实时间顺序；
4. 两个 `Debug` 重载不再调用 `ConsoleHelper.WriteLine`，只入队；由后台统一 `Console.WriteLine` + 写文件，同一句只输出一次；
5. 静态构造中的后台线程与滚动日志逻辑保持不变，`ConsoleHelper` 文件不改。

行为差异：

| 项目 | 修改前 | 修改后 |
| --- | --- | --- |
| Debug 控制台输出次数 | 2 次（直接 + 后台） | 1 次（仅后台） |
| 时间戳来源 | 后台落盘时刻 | 入队时刻 |
| 出队顺序 | `ConcurrentBag`，非 FIFO | `ConcurrentQueue`，FIFO |
| 关闭开关后的开销 | 无开关 | 首行直接返回，不序列化、不解码 |

## 4. TLS 收尾分级补全

统一条件：

```csharp
SendTeardownClassifier.IsExpectedSendTeardown(ex) || (tlsClosed && ex is IOException)
```

其中 `tlsClosed` 取对应 `SaeaConnection.IsTlsClosed` 快照。`tlsClosed` 为 true 但异常不是 `IOException`（例如锁等待 `TimeoutException`）时仍上报 `OnError`，不吞真实故障。

补全点：

- `SaeaServerSocket.SendAsyncCore` 的 TLS catch：由 `|| tlsClosed` 收紧为 `|| (tlsClosed && ex is IOException)`；
- `SaeaServerSocket.TrySendViaTls` 续体：同样收紧；
- `SaeaServerSocket.End` 的 TLS 收尾发送 catch：加入 `connection.IsTlsClosed` 判定，预期收尾只记 Debug、不 `OnError`；
- `SaeaClientSocket.TrySendViaTls` 续体：加入同样判定，`tlsClosed` 取 `_connection` 快照；
- `HttpConnectionSession`：`HandleWriteFailure(Exception)` 改为 `HandleWriteFailure(Exception ex, string description)`，两处 HTTP 写失败传 `"HTTP 响应写出失败"`；`SendRawCoreAsync`（WebSocket 升级后的收发）catch 改为调用同一方法并传 `"WebSocket 发送失败"`，获得「每连接最多一条 Debug + 真实发送失败即收口」行为。

其它语义不变：异常仍按原路径重新抛出，safe 写「不向业务抛出」的契约不变，`CloseCoreAsync` 等处不扩大使用。

## 5. 测试覆盖

- `SAEA.Common.Tests/LogHelperTests`
  - `DebugEnabled_SetFalse_SuppressesDebugAndEnabledWritesOnce`：关闭开关后写唯一标记，等待 1.2 秒确认控制台无输出（既未直接写也未入队）；重新开启后写同一标记，3 秒内出现且只出现一次，防止重复输出回归。用例内使用唯一 marker，避免受其它日志干扰。
- `SAEA.Sockets.Tests/TlsRemoteCloseWriteTests`
  - 新增 `SaeaClientSocket_TlsServerClose_WriteAfterEofDoesNotRaiseError`：本机 TLS 服务端（`TcpListener` + `SslStream.AuthenticateAsServerAsync` + 自签证书）握手后直接断开 TCP，客户端通过入站 EOF 把 TLS 判为关闭；随后 `Send` 走 `TrySendViaTls` 续体，不触发 `OnError`。

## 6. 已知限制

- Debug 开关是进程级全局状态，测试或宿主临时修改后必须恢复原值；并发场景下关闭只影响之后进入的调用。
- `LogHelper` 的时间戳是入队时刻，不是内核收发时刻；跨线程日志仍可能与外部事件存在毫秒级偏差。
- 客户端方向用例依赖 `SaeaTlsTransport.IsClosed` 在收到 EOF 后及时置位；若底层实现改变关闭标记时机，用例可能需要在发送前等待更久。