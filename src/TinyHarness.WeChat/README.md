# 微信 Bot

`TinyHarness.WeChat` 是独立的 .NET 10 库，不依赖 WPF 或数据库。它处理 iLink 扫码绑定、单聊轮询、消息交付和媒体加解密；应用内会话、`/new`、问答及模型选择由宿主处理。

## 接入

1. 用 `WechatFileStateStore(path, protect, unprotect)` 指定独立路径和保护函数。Windows 宿主可用当前用户范围的 DPAPI；保护函数应返回新的受保护缓冲区。每份状态同一时间只允许一个 Bot 写入。合成测试可替换为 `MemoryWechatStateStore`。
2. 用 `new WechatBot(client, store, onMessage)` 接入消息处理。`InitializeAsync` 只读取已有状态，不发网络请求。监听 `StatusChanged` 或读取 `Status`；在 UI 宿主中把事件切换回界面线程。
3. 用户显式扫码时，调用 `FetchQrCodeAsync`，用返回的 `ImageContent` 生成二维码。使用同一个 `Code` 调用 `PollQrStatusAsync`，直到确认、过期，或用户取消；确认后才保存并激活绑定。未确认或保存失败不替换原来绑定。
4. 用户显式启用连接后，用取消令牌启动 `RunAsync`。取消令牌后等待任务退出；解绑用 `UnbindAsync`。断开不会移除可供重连的绑定，解绑则清空该绑定的去重状态与游标。

消息回调只收到当前授权单聊的文字和附件。校验或读取失败的附件保留 `Error`，`Content` 为 `null`；不要凭名称推断内容，也不要自动执行附件。回调用 `IWechatReply.SendTextAsync` 和 `SendMediaAsync` 回复同一绑定下的入站消息。不要阻塞在等待下一条微信答案的回调里：先发送问题并返回，让 Bot 继续收取答案。停止或换绑后原回复对象无法再次发送。普通桌面会话无需引用此通道。

默认客户端固定使用正式 iLink/CDN 地址并关闭重定向。`new WechatILinkClient(http, loopbackUri)` 可接本机合成端点；未指定 CDN 时也用该本机地址，两者不得混用正式与本机环境。宿主管理注入的 `HttpClient`，请关闭重定向，不设置默认认证或其他秘密标头。

## 交付边界

- 已接受的消息 ID 会在回调前持久化；完成一批再推进游标。崩溃发生在持久化与执行之间时，不会重跑该消息。去重记录达到上限时停止受理新消息，不静默淘汰旧身份。
- 投递结果分为成功、失败、取消和未知。客户端不自动重试发送；多段文字遇到第一段非成功回执会停止。输入状态按 5 秒续报，结束后尽力清除；状态请求失败不妨碍回复。
- 支持 JPG、PNG、GIF、WebP 等图片和白名单内的 PDF、UTF-8 文本类文件。单条消息至多读取前 10 个附件，有效媒体总量上限 20 MiB。没有群聊、多账号、语音、引用原件、主动推送和本地文件自动外传。
- 本机测试覆盖真实协议代码，不访问实际微信账号。真实微信须由用户显式开启，扫码、正式 CDN 及服务端行为仍需真机验证。
