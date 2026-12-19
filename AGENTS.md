# 遥控语音项目分工

- MiniMax Code 负责全部前端和 UI 工作，包括交互方案、界面文案、WPF 视图、样式、界面状态展示和前端测试。通过 Orca 的 `orchestration` 技能对接，代理 ID 为 `minimax-code`。有正在处理该项目的 MiniMax Code 工作会话时优先沿用。
- Codex 负责后端、语音识别、目标窗口与焦点校验、文字注入、配置、后端测试和联调。
- 跨前后端的改动先对齐事件、数据和验收场景。共享的 ViewModel 按职责划分改动，避免同时改写同一段代码。
- 继续听写相关工作时，先读 [前端方案](docs/frontend-plan.md) 与 [前后端接口决定](docs/voice-integration.md)。后者记录下一轮约定，实际可用能力以源码为准。
