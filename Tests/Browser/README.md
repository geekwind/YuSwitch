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

每次运行在 `.cachetest/browser/` 下创建独立目录。默认流程先检查导航、主题、折叠栏、资源和移动端弹窗，再检查业务操作，最后生成桌面、窄屏、深色截图。每组的 `results.json` 记录页面异常、宽度溢出、标签关联和宽表格滚动。通过键盘切换的五个门户标签页另存为 `portal-0.png` 至 `portal-4.png`。

测试进程会移除继承的代理环境变量，确保本机 WebSocket 升级请求直连。浏览器尺寸模拟无法代替手机实机。测试不触发应用自更新、重启或真实供应商扣费。测试目录中的数据库、密钥和日志仅供本地排查，分享时只选用已检查过的截图。
