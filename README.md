# 截屏问 ChatGPT

一个 Windows 小工具。在 ChatGPT 桌面端的当前对话里写完问题并按下 Enter，助手会截取一帧屏幕，等图片附件就绪后把截图和文字作为同一条消息发送。助手使用桌面端已经登录的账号，无需配置 API 密钥。

**请使用 v1.3.19 或更新版本。** 此版本识别 ChatGPT 输入框的组词事件，让微软拼音先接收用于确认拼音的 Enter。

## 使用

1. 在 Windows x64 上打开并登录 ChatGPT 桌面端，再启动 `ChatGPT-Screen-Helper.exe`。
2. 选择日常对话，或在 ChatGPT 里新建对话。手动启动助手后启用识屏，圆钮需在屏幕上可见。
3. 在输入框写完问题后按 Enter。Shift+Enter 用于换行。微软拼音正在组词时，Enter 输入拼音字母，空格选择中文候选词。完成输入后再按 Enter 发送。

圆钮可以拖动。单击圆钮回到当前 ChatGPT 窗口，右键可以关闭识屏、调整置顶、切换窗口大小或退出。可为可执行文件创建桌面快捷方式。最小化或关闭 ChatGPT 会退出助手，下次使用时手动打开快捷方式。

## 截图和对话

从 v1.3.16 起，只有助手运行、圆钮实际可见且用户主动发送时才允许截图。圆钮被其他窗口盖住时，Enter 保持 ChatGPT 原有行为。截图时会临时移开助手和聊天窗口，截取聊天窗口所在的显示器。

本工具在内存里处理截图，使用 Windows 剪贴板把图片交给 ChatGPT，并在粘贴后尝试恢复原剪贴板内容。工具不保存截图文件，已发送的图片仍属于对应的 ChatGPT 对话附件。

工具通过 Windows UI 自动化操作 ChatGPT 桌面端。桌面端界面或控件发生变化时，截图附加和提交可能需要适配。出现失败提示时，可以先查看当前草稿或已发送的消息。

## 从源码构建

在 Windows x64 的 PowerShell 中，于仓库根目录运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1
```

脚本使用系统安装的 .NET Framework 4.x C# 编译器，以及 Windows Forms 和 Windows UI Automation 组件。输出位于 `dist\ChatGPT-Screen-Helper.exe`，构建不下载软件包。

本项目是独立工具。源码采用 [MIT 许可证](LICENSE)。
