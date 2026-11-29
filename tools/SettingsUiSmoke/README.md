# 设置下拉框回归检查

在仓库根目录依次运行：

```powershell
dotnet build MicuPaint.Wpf/MicuPaint.csproj
dotnet run --project tools/SettingsUiSmoke
```

测试载入客户端实际编译的设置窗口和样式，使用默认内存配置，不读写用户设置，不发送 API 请求。运行期间会显示测试窗口并移动鼠标。

在亮色、暗色主题下，检查模型预设、BACKGROUND、MODERATION 三个下拉框：

- 内部切换按钮覆盖整个控件，点击命中正确。
- 通过 `SendInput` 发送鼠标输入，确认下拉展开。
- 点击其他选项，确认选中值变化、弹窗收起、模型输入同步。
- 检查文字区和箭头区都能打开下拉。

`--probe-only` 只输出模板尺寸和命中结果；`--trace` 附加原生消息与 WPF 点击事件记录。
