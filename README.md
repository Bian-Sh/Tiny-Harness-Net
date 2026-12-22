# Tiny Harness

Tiny Harness 是一套可嵌入 Windows 桌面应用的 .NET 10 AI 助手组件，包含 WPF 聊天与设置界面、会话核心、模型协议适配和微信 Bot。内置离线样例，无需数据库、模型密钥或微信账号即可体验。

## 界面一览

### 在对话中切换模型

点击输入区的模型按钮，按服务商选择当前会话的模型，并为支持的模型调整思考等级。右侧的活动清单由离线模型在确认活动形式后生成，演示了追问题卡、工具调用和 Markdown 表格。Copilot 还支持会话历史、图片与文本附件，以及停靠和浮窗。

![Windows 11 浅色 Copilot 的模型菜单，保留系统绘制的圆角、细边和阴影，并选中 nova-reasoner](docs/screenshots/chat-model-selection-win11-native.png)

配图为 Windows 11 浅色磨砂主题的应用实拍，保留系统绘制的弹窗外缘。图中服务商和模型为演示配置。

### 管理多个模型提供商

在「AI 设置」中可同时保存多家提供商，分别配置端点、协议和模型目录。图中的「星桥中转站」和「云舟中转站」均为虚构示例，`.example` 地址与演示密钥不能用于实际连接。微信 Bot 可独立选模，也可在不绑定账号的情况下离线模拟单聊。

![AI 设置列出两家虚构中转站，展开云舟中转站后可见示例端点与 Anthropic Messages 协议](docs/screenshots/ai-provider-settings.png)

## 快速开始

在 Windows 上安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，然后运行：

```powershell
git clone https://github.com/Bian-Sh/Tiny-Harness-Net.git
Set-Location Tiny-Harness-Net
dotnet run --project samples/TinyHarness.Demo
```

1. 在右侧 Copilot 中用离线模型发送「帮我制定一份活动计划」，在确认卡片上选择活动形式，查看流式生成的 Markdown 清单。左侧「活动计划」可把表单内容带入助手。右上角助手按钮切换停靠显隐；面板标题中的浮出按钮保留当前对话和草稿。
2. 在左侧「微信模拟」发送同一句话，回复 `1` 或 `2`。可用 `/file` 获取当前清单，用 `/new` 开启新会话。微信会话独立保存在对话历史中，不会把桌面对话同步到微信，模拟不联网。
3. 在桌面聊天点击 `@` 并选择 `activity-plan`，发送后完成活动形式确认。设置中的「Skill」可查看内置包，也可选择本地 `<id>/SKILL.md`，预览、批准、启用或停用。预览不会写配置；本地包只用于桌面会话。

## 接入实际服务

- **模型**：打开右上角「设置 → AI 设置」维护服务商、端点、代理、模型目录和桌面默认。内置 Chat Completions、Responses 和 Anthropic Messages；远程模型端点须用 HTTPS，本机环回可用 HTTP。普通编辑在失焦或回车时保存；验证和拉取使用当前编辑副本，失败不覆盖已保存的方案。只有主动验证、拉取模型或发送时才访问模型服务。
- **微信**：在设置窗口滚动到「微信 Bot」分区，或点击左侧同名导航。模型和思考档位在该分区独立选择，不改变桌面默认。真实微信默认不连接，扫码并启用后才开始轮询。支持已绑定的单聊，不支持群聊或多账号。通道接入和媒体限制见 [微信 Bot 文档](src/TinyHarness.WeChat/README.md)。
- **本机数据**：配置和会话历史默认保存在 `%LOCALAPPDATA%\TinyHarness\Demo`。模型密钥、代理密码和微信绑定由当前 Windows 用户的 DPAPI 保护。离线演示或测试时，可用 `dotnet run --project samples/TinyHarness.Demo -- --data <目录>` 指定独立数据目录；此模式不会连接真实微信。

## 项目结构

可在宿主工程中添加所需模块的 `ProjectReference`：

| 模块 | 用途与接入方式 |
| --- | --- |
| [TinyHarness.Core](src/TinyHarness.Core) | `ConversationHub` 管理会话、流式消息、追问与工具调用。宿主提供 `IConversationStore` 和 `IChatModel`，用 `ChatTool` 显式注册工具，可选 `SkillCatalog` 接入本地 Skill。 |
| [TinyHarness.Wpf](src/TinyHarness.Wpf) | 嵌入 `ChatPanel`、`AiSettingsView` 或 `WechatSettingsView`，也可用 `AppearanceSettingsWindow`。用 `CustomCardRenderer` 扩展卡片，`ThemeService` 和 `WindowTitleBar` 统一外观。 |
| [TinyHarness.Configuration](src/TinyHarness.Configuration) | `ConfigurationService` 管理服务商、模型目录和默认模型。宿主指定配置路径、`ISecretProtector` 和 `IProviderAdapter`。 |
| [TinyHarness.OpenAI](src/TinyHarness.OpenAI) | 注册 `OpenAiAdapter`、`OpenAiResponsesAdapter` 和 `AnthropicMessagesAdapter`。默认构造使用档案中的代理，禁用自动重定向。 |
| [TinyHarness.WeChat](src/TinyHarness.WeChat) | `WechatBot` 负责 iLink 扫码、轮询和收发；宿主回调通过 `IWechatReply` 回复文本、图片或文件。 |

接入示例见 [WPF 样例宿主](samples/TinyHarness.Demo/MainWindow.xaml.cs) 和 [微信会话桥接](samples/TinyHarness.Demo/WechatConversationBridge.cs)。模块边界、公共契约和会话行为见 [设计文档](docs/design/tiny-harness/design.md)。

Skill 格式可参考[随样例发布的活动计划](samples/TinyHarness.Demo/skills/builtin/activity-plan/SKILL.md)：`---` 包围 JSON 声明，其后是 Markdown。宿主指定内置目录和独立的用户批准目录；旧宿主无需配置。Skill 正文在当前轮加载到模型指令，不执行包内脚本，也不注册新工具。`ChatTool.RequiresSkill` 可限制工具只在已加载且声明该工具的轮次中可用。不要向将发送给模型的 Skill 正文写入密钥或敏感数据。

## 构建、测试和发布

```powershell
dotnet build TinyHarness.slnx -c Release
dotnet test TinyHarness.slnx -c Release --no-build
dotnet run --project tests/TinyHarness.Wpf.Tests -c Release --no-build
dotnet run --project tests/TinyHarness.Theme.Tests -c Release --no-build
```

自动化测试使用本机服务和合成凭据，不会连接真实微信账号或外部模型。发布 Windows x64 自包含样例时运行 `& ./samples/TinyHarness.Demo/Publish-Demo.ps1`，然后在带时间戳的 `outputs/` 子目录中启动 `TinyHarness.Demo.exe`。

## 许可证

本项目使用 [MIT 许可证](LICENSE)。Fluent 图标保留其[原始许可证](src/TinyHarness.Wpf/Assets/Icons/Fluent.LICENSE.txt)。
