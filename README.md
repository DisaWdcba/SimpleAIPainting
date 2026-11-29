# 抹茶画图

通过 OpenAI 兼容的 API 生成和编辑图片，也可以把 Base64 或 Data URL 解析为图片。项目提供单文件网页版和原生 Windows 客户端。

## 网页版

用浏览器打开 [index.html](index.html)。样式通过 Tailwind CSS CDN 加载。使用生图功能时，在右上角「设置」填写 API 地址、API Key 和模型。

## Windows 客户端

在 Windows 上安装 .NET 8 SDK，然后在仓库根目录运行。

```powershell
dotnet run --project MicuPaint.Wpf/MicuPaint.csproj
```

使用 PowerShell 7 生成 Windows x64 便携包。

```powershell
pwsh -File ./tools/Package-Windows.ps1
```

ZIP 和校验文件位于 `dist/`。解压后运行 `MicuPaint.exe`，便携包自带运行时。客户端将配置、历史记录和缓存写入 `%APPDATA%\MicuPaint`。

## 源码

- [网页版](index.html)
- [WPF 客户端](MicuPaint.Wpf/)
- [打包和开发工具](tools/)

项目许可证见 [LICENSE](LICENSE)。
