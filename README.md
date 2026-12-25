# Codex Voice Input

在 Windows 版 Codex 里用中文或英文说出提示词。文字会边说边写进聊天输入框，浮钮只显示状态和倒计时。停顿 **2 秒** 后结束听写，可以选择自动发送。

<img src="docs/idle.png" alt="蓝色听写按钮" height="36">　<img src="docs/pause.png" alt="红色浮钮显示两秒后停止" height="36">

**Local Chinese and English dictation for Codex on Windows.** Press **Ctrl + Alt + M** to dictate into the focused composer. Two seconds of silence finish the draft. Automatic submission is optional. [English quick start](#english-quick-start)

这是一个独立的 Windows 桌面工具，只在 Codex 位于前台时显示。它不会修改 Codex 安装包，无需单独的语音 API 密钥或桌面代理。

## 安装

适用于 Windows 11 x64 和 Microsoft Store 版 Codex。准备 [Python 3.12 x64](https://www.python.org/downloads/windows/)、[PowerShell 7](https://github.com/PowerShell/PowerShell/releases) 和 .NET Framework 4.8。首次安装需要联网下载 Python 依赖和约 135 MB 的语音模型。请把仓库放在可以写入、以后也会保留的目录中。

在 PowerShell 7 中运行以下命令。

~~~powershell
git clone https://github.com/Melody-ly/codex-voice-input.git
cd codex-voice-input
.\setup.ps1
~~~

没有 Git 也可以[下载源码 ZIP](https://github.com/Melody-ly/codex-voice-input/archive/refs/heads/main.zip)，解压后在仓库目录运行安装脚本。脚本会建立隔离的 Python 环境，校验依赖和模型的 SHA-256，编译浮钮并创建开始菜单快捷方式。若有多个 Python 版本，使用 `.\setup.ps1 -Python 'D:\Python312\python.exe'` 指定解释器。

安装完成后，从开始菜单打开 **Codex Voice Input**，再切到 Codex。第一次使用时模型加载可能需要几秒。启动程序不会打开麦克风。

## 日常使用

1. 点击 Codex 底部聊天输入框，把光标放在想写入的位置。
2. 点击 **听写** 或按 **Ctrl + Alt + M**。等浮钮变红后开始说话。
3. 说完停顿 2 秒，文字会留在输入框里。倒计时期间继续说话可以接着输入。

| 操作 | 结果 |
| --- | --- |
| 点击停止，或再按一次 Ctrl + Alt + M | 提前结束，只留草稿 |
| 按 Esc | 取消本次听写和待发送动作，已经写入的文字保留 |
| 切到其他应用 | 收起浮钮，停止当前听写，不向其他窗口输入 |
| 拖动浮钮 | 保存它相对于 Codex 窗口右下角的位置 |
| 右键浮钮 | 切换自动发送、设置登录启动、重置位置或退出 |

### 开启自动发送

右键浮钮，勾选 **停顿 2 秒后发送整条草稿**，对本次运行生效。要让开始菜单快捷方式默认打开自动发送，可在退出浮钮后运行 `.\setup.ps1 -AutoSend`。也可以直接运行 `.\CodexDictation.exe --auto-send`。

> **注意**　自动发送会尝试按一次 Enter，提交输入框中的全部内容，包括已有草稿。背景人声也可能被识别。建议先在空白对话中用默认草稿模式试用。焦点、选区或输入内容出现意外变化时，工具会尝试中止发送。若 Codex 正在处理任务或使用自定义发送键，Enter 的行为取决于客户端。

## 隐私和兼容性

- 录音和识别在本机完成。程序不保存录音或听写历史，不借用剪贴板。识别出的文字进入 Codex 后，草稿保存和消息传输由 Codex 及其配置的服务处理。
- 听写时程序通过 Windows UI Automation 检查当前编辑框、光标和草稿内容，再通过 Windows 输入接口增量写入。它不需要屏幕截图。
- 当前支持的应用包系列为 `OpenAI.Codex_2p2nqsd0c76g0`。网页、终端和其他软件不在目标范围。客户端升级可能改变可访问性信息。看不到浮钮时，先检查 Codex 是否在前台。若提示检查输入框，取消文字选中，点回聊天输入框后重试。
- 连续约 15 秒没有检测到语音会停止，不发送消息。单次录音上限为 3 分钟。音频分帧、解码和写入确认会产生少量延迟。

## 测试与维护

退出浮钮后，可在仓库目录运行以下命令。测试使用系统合成语音和模拟输入设备，不录制麦克风，也不会给 AI 发送消息。语音测试需要 Windows 桌面中文或英语合成音色。

~~~powershell
.\setup.ps1 -Test -NoShortcut
~~~

脚本支持 `-ModelCache <目录>` 复用已解压的模型。目录中应包含 `silero_vad.onnx` 和 [setup_models.py](setup_models.py) 指定的 X-ASR 子目录，校验通过才会复制。安装后请保留目录位置，因为虚拟环境和快捷方式都依赖它。

更新时退出浮钮，拉取新代码后重新运行安装命令。卸载时先在右键菜单关闭登录启动并退出，再移除开始菜单里的 **Codex Voice Input** 快捷方式和应用所在目录。

## English quick start

On Windows 11 x64, install the Microsoft Store build of Codex, Python 3.12 x64, PowerShell 7 and .NET Framework 4.8. Clone this repository and run `.\setup.ps1` in PowerShell 7. Launch **Codex Voice Input** from Start. Focus the chat composer and press **Ctrl + Alt + M**. Speak when the floating microphone turns red. The overlay currently uses Chinese labels.

The default launcher leaves a draft. To opt in to automatic submission, exit the overlay and run `.\setup.ps1 -AutoSend`. After two seconds of silence, the app attempts to submit **the entire draft**, including existing text, with a single Enter keypress. Press **Esc** before submission to cancel, or stop manually to keep a draft. Transcription runs locally. Text in the Codex composer is subject to the client's storage and network settings.

## 依赖与许可

项目代码采用 [MIT 许可证](LICENSE)。语音识别采用 [X-ASR](https://github.com/Gilgamesh-J/X-ASR)，语音活动检测采用 [Silero VAD](https://github.com/snakers4/silero-vad)，通过 [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) 和 [NumPy](https://numpy.org/) 在本机执行。模型从 [sherpa-onnx 发布页](https://github.com/k2-fsa/sherpa-onnx/releases/tag/asr-models) 获取。依赖和模型按各自的许可使用。

这是社区项目，与 OpenAI 没有隶属关系。
