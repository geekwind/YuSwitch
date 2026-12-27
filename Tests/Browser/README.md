# 浏览器回归

在仓库根目录运行。测试进程使用随机回环端口、新建的 SQLite 数据库、临时管理员密码和本地模拟模型服务。它会创建用户、调整测试余额、购买测试订阅并运行门户登录流程。不要将脚本连接到正式服务。

```powershell
python -m pip install playwright
python -m playwright install chromium firefox webkit
dotnet build YuSwitch.csproj -f net10.0
python Tests/Browser/verify.py
```

使用 Windows 独立发布包时，以下命令会将 EXE 单独复制到测试目录。这样可以检查没有外置 wwwroot 时的脚本和样式。

```powershell
dotnet publish YuSwitch.csproj -f net10.0-windows -r win-x64 -c Release --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o .cachetest/release
$exe = '.cachetest/release/YuSwitch.exe'
python Tests/Browser/verify.py --exe $exe
python Tests/Browser/verify.py --exe $exe --engine firefox --navigation-only
python Tests/Browser/verify.py --exe $exe --engine webkit --navigation-only
```

要在另外两种浏览器引擎中验证所有业务流程，请去掉 `--navigation-only`。以下示例会依次运行完整流程。

```powershell
foreach ($engine in 'chromium', 'firefox', 'webkit') {
    python Tests/Browser/verify.py --exe $exe --engine $engine
    if ($LASTEXITCODE -ne 0) { throw "$engine 验证失败" }
}
```

每次运行在 `.cachetest/browser/` 下创建独立目录。默认流程先检查导航、主题、折叠栏、资源和移动端弹窗，再检查业务操作，最后生成桌面、窄屏、深色截图。每组的 `results.json` 记录页面异常、宽度溢出、标签关联和宽表格滚动。通过键盘切换的五个门户标签页另存为 `portal-0.png` 至 `portal-4.png`。

完整流程使用两个独立的浏览器上下文和四个日志标签页，检查自动刷新只在同一浏览器上下文中传播。导航离开后核对剩余标签页数，截图保存在 `tabs/`。首次加载服务端预渲染页面时，等待 `.page:not([inert])` 再操作表单。

登录和注册使用 Blazor 静态服务端渲染，登录成功后才会加载门户 WebAssembly 资源。隔离测试在独立的浏览器上下文中模拟经过本机代理的远程访问，验证管理员会话、备用令牌、普通用户会话、密钥归属、跨站表单拦截以及换号后的旧标签页。测试仅在临时数据库中配置备用令牌。

门户测试会重发一次同一购买请求，并验证只扣一次余额。完整流程在截图完成后追加历史记录回归。测试用 2 个并发连接向本机模拟上游发出 12 个请求，校验实时日志的行数。在本次新建的测试库中加入 111 条同时间戳记录和 111 条零金额流水，核对管理端与用户端末页、弹窗键盘焦点、会话失效及切换账号后的数据隔离。截图保存在本次运行的 `history/` 下。

手机调账测试设置 360 × 740 视口并启用触控。测试在临时 SQLite 写锁释放之前对“确认入账”连续触发三次点击，释放后核对只写入一笔 100 元的流水。汇率预览、金额越界、等待入账及最终余额截图保存在 `adjustments/`。

为检查失败提示和重试，本组测试会临时改名测试库里的 `CreditLedger` 表，随后恢复，并让浏览器模拟一次 HTTP 503。仅这些预期的故障请求会产生相应错误日志。请保持脚本自动创建隔离测试目录的行为。

测试进程会移除继承的代理环境变量，确保本机 WebSocket 升级请求直连。浏览器尺寸模拟无法代替手机实机。测试不触发应用自更新、重启或真实供应商扣费。测试目录中的数据库、密钥和日志仅供本地排查，分享时只选用已检查过的截图。
