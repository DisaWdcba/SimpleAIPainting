# 标题栏鼠标点击回归检查

启动客户端后，在仓库根目录运行（PID 替换为客户端的进程号）：

```powershell
dotnet run --project tools/HeaderUiSmoke -- --pid=12345 --all-layouts
```

程序会在普通窗口、最小宽度窗口和最大化窗口下检查五个顶部控件的原生 `WM_NCHITTEST` 结果，再通过 `SendInput` 发送实际鼠标点击，验证两个页签互相切换、设置/历史记录/关于窗口打开并可关闭。结束后恢复原来的窗口位置和大小。运行期间会移动鼠标并切换窗口焦点。

只检查命中区域而不点击：

```powershell
dotnet run --project tools/HeaderUiSmoke -- --pid=12345 --hit-test-only
```

按钮的预期命中结果是 `HTCLIENT=1`，左侧应用标题的预期结果是 `HTCAPTION=2`。测试不使用 `InvokePattern` 触发按钮，以便捕获标题栏拦截鼠标的回归。
