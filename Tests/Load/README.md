# 网关并发压测与逐笔对账

使用 Python 3.11+ 和本机平台的 YuSwitch 自包含单文件。脚本在当前目录的 `.cachetest/load/` 下创建独立目录，复制程序，启动两次以初始化空库和载入测试数据。网关与模拟上游仅监听 `127.0.0.1`，不读取现有业务库，不需要真实 API Key。请保留足够磁盘空间，脚本会在可用空间不足 8 GiB 或进程 RSS 超过 5 GiB 时终止。

在仓库根目录执行以下命令。Linux x64 将目标替换为 `net10.0`、`linux-x64` 和无扩展名的 `YuSwitch`。

```powershell
dotnet test Tests/YuSwitch.Tests -c Release
dotnet publish YuSwitch.csproj -f net10.0-windows -r win-x64 -c Release --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o .cachetest/standalone
python -m pip install aiohttp psutil
python Tests/Load/soak.py .cachetest/standalone/YuSwitch.exe --workers 256 --seconds 1800 --delay 450 --idle 90
python Tests/Load/soak.py .cachetest/standalone/YuSwitch.exe --workers 256 --copies 4 --seconds 900 --delay 120 --idle 60
```

## 负载与判定

- 8 个独立用户和密钥轮流访问 `/v1/chat/completions`，每 5 笔中有 1 笔 SSE。普通模式下每 3 笔中有 2 笔带客户端幂等键。闭环客户端收到响应后再发下一笔，`--workers` 为 HTTP 并发上限，`--delay` 为模拟上游等待毫秒数。
- `--copies 4` 让每个业务请求同时提交 4 次，然后原样重试 1 次，再用同键修改负载提交 1 次。256 路时最多并发 64 个业务请求。验证每组至少一次成功、流式只完成一次、已完成的普通响应可以重放、流式重放和改写请求返回 409。每组只允许 1 次上游调用和 1 次扣费。该模式下延迟和吞吐按整组统计，HTTP 次数看 `statuses`。
- 单笔预期费用为 (100 × 8 + 40 × 24) × 7.20 ÷ 1,000,000 元，即 126,720,000 个内部金额单位。脚本按请求编号核对用户、密钥、输入输出 token、流式标记、状态和金额。再按用户和幂等键关联流水与用量，核对余额、累计消费、密钥总额及 5 小时、1 天、7 天窗口，并执行 SQLite `quick_check`。
- 客户端响应、上游次数、任何对账项不符合预期都会导致非零退出码。以 `result.json` 中的 `reconcile.violations` 和进程退出码判断结果。单看 HTTP 200 无法确认计费正确。

## 采样与边界

首行输出是本轮目录，第二行是 PID 和本地地址。每 15 秒采集常驻内存、线程、句柄或文件描述符、TCP 连接、数据库大小及累计延迟分位数。负载结束后再空闲 `--idle` 秒复采。结果保存在 `metrics.jsonl` 和 `result.json`。附加 `--counters <dotnet-counters 可执行文件路径>` 可生成 `gc.csv`。可在运行时访问输出地址的 `/logs`、`/usage` 和 `/` 观察自动刷新、断连及重连。

使用 `dotnet-gcdump collect -p <PID> -o <文件名>.gcdump` 在预热、稳态、关闭页面后分别采样，再用 `dotnet-gcdump report <文件名>.gcdump` 比较存活对象。采集本身会触发 GC，繁忙时可能丢失事件。要结合进程内存、连接数、回收后存活量和对象类型解读。Blazor 会暂存断开的会话以允许重连。数据库文件随记录增加属正常现象。

脚本覆盖单网关、单 SQLite、固定长度的模拟响应。真实提供商、跨主机故障、跨天额度重置、长文本和长连接需要单独验证。测试库及服务日志留在本机，可能包含随机生成的测试密钥，不要直接对外分发。
