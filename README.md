# Codex Mode Switcher

<p align="center">
  <b>专为 Windows 版 OpenAI Codex 桌面端打造的多账号 & 自定义 API 网关一键切换工具</b><br/>
  简体中文 · <a href="README.en.md">English</a>
</p>

<p align="center">
  <img src="docs/preview.png" alt="Codex Mode Switcher 界面预览" width="428" />
</p>

---

**Codex Mode Switcher** 是一个基于 `.NET 10` 原生 WinForms 编写的零第三方依赖桌面伴侣工具，用于在 **ChatGPT 官方登录账号（支持多账号）** 与 **自定义 API 网关（如公司内网网关、LiteLLM / NewAPI 等代理）** 之间实现**真正干净、无损、旧对话不断裂**的一键切换。

> [!NOTE]
> 本项目为非官方开源工具，仅在本地读写 `~/.codex` 与 `%LOCALAPPDATA%\CodexModeSwitcher` 配置文件，不包含任何遥测或数据上传逻辑。

---

## 为什么需要它？（直击四大真实痛点）

在日常混合使用 **ChatGPT Plus / Pro / Team 订阅账号** 与 **第三方/内网 API 网关** 时，直接改 `config.toml` 或使用常规切换器通常会踩到以下四个深坑，本工具在底层逐一做了根治：

1. **痛点一：切回官方账号后，旧对话仍在暗中消耗 API 网关额度**
   - **原因**：Codex 会在本地数据库 `state_*.sqlite` 和 `.jsonl` 会话头记录每条对话创建时的 `model_provider`；同时若后台运行着 `cc-switch`（默认关闭按钮仅最小化到托盘），还会自动把会话改写回代理网关。只要 `config.toml` 里还留着 `[model_providers.*]`，继续在旧对话发消息依然会打向网关接口。
   - **解决**：切到官方账号时，自动终止后台 `cc-switch` 进程，并将 `[model_providers.*]` 与代理专用根配置物理剥离暂存到独立保险箱（切回网关时原样恢复），确保官方模式下 **100% 零网关请求**。
2. **痛点二：换号或切模式后，历史对话报 `The encrypted content for item rs_... could not be verified`**
   - **原因**：OpenAI Responses API 使用当前账号/组织专属密钥加密推理块（`reasoning.encrypted_content` 与压缩历史 `compacted.replacement_history`），跨账号或跨网关续聊时新账号无法解密旧密文而直接报错拒绝。
   - **解决**：桌面端重启间隙自动并行扫描并无损剥离跨账号密文块，**100% 保留聊天正文、工具调用记录与界面展示消息**，并自动对齐 `thread_history_*.sqlite` 分页偏移，旧对话无缝接着聊。
3. **痛点三：切换 ChatGPT 账号后，原本的历史聊天被隐藏或锁定不让用**
   - **原因**：Codex 会在 `state_*.sqlite` 写入 `creator_user_id` / `creator_account_id` 并在会话头标记 `account_scoped: true`。
   - **解决**：通过系统内置 `winsqlite3.dll` 毫秒级自动解除账号归属锁，所有历史对话在任意账号与网关间自由共享。
4. **痛点四：传统 `codex logout` 切换每次都要重新走浏览器扫码/网页登录**
   - **解决**：内置多账号凭证保险箱（`vault/accounts/`），只需首次通过浏览器授权一次，后续在 **多个 ChatGPT 账号 ⇄ 多个 API 网关** 之间来回切换均秒级生效、免重复登录。
5. **痛点五：ChatGPT 账号 5 小时额度用光才被动报错中断工作**
   - **解决**：双通道自动监测当前账号 **5 小时窗口剩余额度与周额度**（`FileSystemWatcher` 毫秒级监听 `.jsonl` 每轮 `rate_limits` 事件 + `codex app-server` 官方 JSON-RPC `account/rateLimits/read` 实时核验）；当检测到 5h 额度降至 `0%`（或触发限额拦截）时，**全自动切换到保险箱中剩余 5h 额度最高的其他 ChatGPT 账号**；若所有已存账号均无额度，则**自动无缝回退到可用的自定义 API 网关**并通知切换结果。

---

## 核心特性

- **双桌面交互入口**：
  - **窗口标题栏无焦点悬浮胶囊**：仅当 Codex 桌面端位于前台时显示，采用 `WS_EX_NOACTIVATE` 不抢输入框焦点；默认位置自动避让右上角的 `CodexTokenOverlay` 状态条，支持直接按住拖拽调整位置或右键隐藏。
  - **系统托盘常驻面板**：左键单击弹出可视化卡片，右键菜单支持快速翻转模式与开机自启。
- **多账号 & 多网关管理 + 5h 额度自动故障转移**：
  - **ChatGPT 登录账号卡片**：实时展示当前账号 `5h 剩余 XX% (HH:mm 重置) · 周剩余 YY%`，标题栏胶囊同步显示 `ChatGPT · 5h XX%`（低于 `10%` 或耗尽时指示灯自动变黄预警）；右侧 **「切换账号 ▾」** 菜单支持一键切换账号、**「🔄 检测全部已存账号 5h 额度」**、浏览器授权新增账号或导入外部 `auth.json`。
  - **5 小时额度归零自动切换**：勾选 **「5小时额度为 0 时自动切换可用账号或网关」**（默认开启）后，一旦当前账号 5h 额度归零，自动按 **「有额度的其他保存账号（取剩余最高者） → 可用自定义 API 网关」** 顺序完成切换、清洗跨账号会话并重启桌面端。
  - **自定义网关卡片**：自动识别 `config.toml` 中所有 `[model_providers.<id>]`，支持 **「换网关 ↻」** 循环切换，并实时检测环境变量密钥与网关 HTTP 连通延迟；分模式独立记忆各自使用的 `model`。
- **行级无损 TOML 编辑**：仅精准修改顶层键值与网关块，100% 原样保留注释、Windows 单引号路径（`'\\?\C:\...'`）、`[plugins.*]` 与 `[mcp_servers.*]`。
- **144Hz 原生丝滑体验**：采用 Win32 `SetWinEventHook` 事件驱动替代高频轮询，拖动 Codex 窗口时胶囊零延迟贴合跟随、空闲 CPU 占用趋近 `0%`；面板采用热区（`HoverZone`）状态机与 DPI 字体缓存，高回报率鼠标滑过零冗余重绘。

```mermaid
flowchart LR
    UI["标题栏悬浮胶囊 / 托盘面板 / CLI"] --> Coord["SwitchCoordinator 切换编排"]
    Coord --> Toml["CodexConfigService\n无损更新 config.toml\n剥离/恢复网关配置段"]
    Coord --> Vault["CodexAuthVault\n多账号凭证保险箱\n网关连通性与密钥探测"]
    Coord --> Desktop["CodexDesktopController\n退出后台 cc-switch\n解锁会话 & 清洗跨账号加密块\n安全重启 OpenAI.Codex"]
```

---

## 下载与安装

可直接从 [GitHub Releases](../../releases) 下载最新打包版本：

| 版本 | 文件名 | 体积 | 说明 |
| --- | --- | --- | --- |
| **Windows x64 轻量单文件版** | `CodexModeSwitcher-win-x64-lite.zip` | ~350 KB | 推荐已安装 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) 的用户使用 |
| **Windows x64 独立单文件版** | `CodexModeSwitcher-win-x64-standalone.zip` | ~45 MB | 内置运行时，解压即用，无需安装 .NET |

### 快速上手

1. 解压后双击运行 `CodexModeSwitcher.exe`。
2. 打开 **Codex 桌面端**，标题栏将出现当前模式胶囊（如 `● 账号 · ChatGPT` 或 `● API · company-gw`），单击胶囊或右下角托盘图标即可呼出切换面板。
3. **首次添加官方账号**：点击面板左下角 **「浏览器登录账号」**（或 **「切换账号 ▾」 → 「🌐 浏览器登录新账号」**），在浏览器完成一次授权，程序将自动捕获凭证入库并重启桌面端生效。
4. **添加更多账号**：随时再次点击 **「切换账号 ▾」 → 「🌐 浏览器登录新账号」** 登录第二个 ChatGPT 账号，之后即可在下拉列表中一键秒切。

---

## 命令行用法（CLI）

同一个 `CodexModeSwitcher.exe` 同时支持无界面命令行调用，方便绑定全局快捷键、Stream Deck 或自动化脚本：

```powershell
# 查看当前模式、5h 剩余额度、已存账号数量及网关健康状态 (JSON)
CodexModeSwitcher.exe --status

# 检测当前账号 5h 额度，若为 0% 则自动切换到有额度的其他账号或可用网关
CodexModeSwitcher.exe --check-quota-failover --restart-desktop

# 在 ChatGPT 官方账号 与 默认网关 之间一键翻转并重启桌面端
CodexModeSwitcher.exe --toggle --restart-desktop

# 指定切换到 ChatGPT 官方账号模式（自动退出 cc-switch、隔离网关并解锁旧会话）
CodexModeSwitcher.exe --switch chatgpt --restart-desktop

# 指定切换到某个自定义网关 ID（如 company-gw / custom）
CodexModeSwitcher.exe --switch company-gw --restart-desktop

# 单独一键修复所有历史会话的跨账号锁定与 encrypted_content 报错
CodexModeSwitcher.exe --repair-sessions --restart-desktop

# 从外部导入 auth.json 到多账号保险箱
CodexModeSwitcher.exe --import-auth "C:\path\to\auth.json"
```

---

## 从源码构建与测试

环境要求：Windows 10 / 11 + [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（零外部 NuGet 依赖，完全支持离线编译）。

```powershell
# 1. 编译解决方案
dotnet build CodexModeSwitcher.sln -c Release

# 2. 运行全部 29 项隔离沙箱单元与集成测试（不会触碰本机真实 ~/.codex）
dotnet run --project tests\CodexModeSwitcher.Tests -c Release --no-build

# 3. 发布单文件 EXE 并安装到 %LOCALAPPDATA%\Programs\CodexModeSwitcher
powershell -ExecutionPolicy Bypass -File scripts\Publish-Local.ps1
```

## 数据存储目录说明

- Codex 配置与会话目录：`%USERPROFILE%\.codex`（支持环境变量 `CODEX_HOME` 覆盖）
- 切换器配置与保险箱目录：`%LOCALAPPDATA%\CodexModeSwitcher\`
  - `settings.json`：界面偏好、胶囊位置偏移及分模式记忆模型
  - `vault\accounts\*.json`：已保存的多账号 OAuth 凭证槽位
  - `vault\gateway-stash.json`：官方账号模式下暂存的 `[model_providers.*]` 配置块
  - `backups\config.toml.last.bak`：最近一次修改前的 `config.toml` 自动备份

## License

本项目基于 [MIT License](LICENSE) 开源。
