# Update Engine V2

独立 Windows x64 Rust 进程，拥有 check、prepare、install 的更新规则。GUI 负责 UI、确认、进程通信和运行环境生命周期。
Rust 1.98.1 MSVC 与 Cargo.lock 固定工具链/依赖，Windows CRT 静态链接，不依赖 .NET runtime。

## 构建与验证

- 正式 baseline：`src/Gui/scripts/build.ps1 -Locked`。
- 开发 GUI：`src/Gui/scripts/build-development.ps1 -Configuration Release`。
- 自动化：`src/Gui/scripts/test-automated.ps1`，含 GUI、Worker、进程适配、Rust tests 和 Clippy。
- 完整包集成和真实 Windows 验收条件见 [GitHub Issues](https://github.com/ArcherSore/Bunshin/issues)；
  本仓库的前端 baseline 不包含项目与 Python 内容。

## JSONL v1

每次启动提交一个 UTF-8 JSONL 请求，包含 `protocolVersion: 1`、`operation` 和绝对路径 `installation`。

| 操作 | 额外输入 | 输出 |
| --- | --- | --- |
| check | 可选 channel（`stable` 或 `beta`，默认 `stable`）、可选 cdk（仅经标准输入传递，空白视为未提供） | result：currentVersion、source（`mirrorchyan` 或 `github`）、update（null 或 version/notes/可选 releaseUrl/可选 descriptor）、可选 warning、可选 cdkExpiresAtUnixUtc（正整数 UTC Unix 秒）、可选 cdkExpired（布尔，7001 时为 `true`） |
| prepare | 原样 descriptor、可选 channel（`stable` 或 `beta`，默认 `stable`）、可选 cdk（仅经标准输入传递） | progress（phase `source`：source、version、可选 notes、可选 reason；`download`；`validate`）、最终 result 或 cancelled/error。result 的 status 为 `prepared`（reference、source、version、可选 notes、可选 reason）或 `upToDate`（无 reference） |
| install | 原样 reference、guiPid | 实际安装副本的 ready，或修改前 error |

展示字段与 opaque descriptor/reference 分离，GUI 不解析 opaque 内容、不管理缓存。
`update` 省略 `descriptor`（或为 `null`）是合法结果，表示已发现新版本但当前无可用下载包；`warning`、`cdkExpiresAtUnixUtc`、`cdkExpired` 均可与“有更新”或“已是最新”同时出现，7001 即使未返回时间戳也会设置 `cdkExpired: true`。
项目 `interface.json` 未声明（或空白）`mirrorchyan_rid` 时不访问 Mirror酱，直接校验 `github` 仓库并按频道查 GitHub（不向 GitHub 发送 `cdk`）；声明了 `mirrorchyan_rid`（`mirrorchyan_multiplatform` 布尔值接受但不改变请求）时，先访问 Mirror酱，仅在需要 GitHub 取包或回退时校验 `github` 仓库：
- 请求 `https://mirrorchyan.com/api/resources/{rid}/latest`，携带 `user_agent=Bunshin`、`channel`、`os=win`、`arch=x86_64`（与官方上传配置一致，见 MaaNOP#36），仅在提供非空 `cdk` 时附加 `cdk` 查询参数，不带 `current_version`。主域名请求失败（网络错误、超时、非 JSON）或返回非 0 业务码时试 `mirrorchyan.net`；HTTP 非 2xx 响应也读取 JSON 业务错误码和版本信息；备用域名请求失败时保留主域名的业务响应。
- 按 SemVer 版本号比较判断是否有更新：Mirror酱 回答已是最新时直接采信（`source: "mirrorchyan"`、`update: null`），不再查 GitHub；有新版本、业务码为 0 且同时给出 HTTPS 下载链接、`sha256` 和 `filesize` 时下载来源为 Mirror酱（`source: "mirrorchyan"`），不再查 GitHub，descriptor 只记版本、不含 CDK 和下载链接，不带 releaseUrl；任一项缺失或无效视为 Mirror酱 不能提供下载，到 GitHub `/releases/tags/{tag}` 取同一版本的完整包；GitHub 标签不存在（404）或缺少兼容包时改用 GitHub 自己的检查结果；GitHub 连不上或无有效仓库时仍返回新版本且不带 `descriptor`；Mirror酱 不可用（请求失败、8001、错误且无版本号、版本号无法解析）时走 GitHub 检查，两者都失败才算检查失败；回退 GitHub 时，非 0 业务错误码仍保留对应 `warning`，CDK 到期信息亦保留。
GitHub 检查：`stable` 频道查 `/releases/latest` 最新正式 Release；`beta` 频道分页查 `/releases`（每页 100 条，最多 10 页），在非草稿正式版与 `beta`/`rc` 预发布版中按 SemVer 取最高且带兼容 Windows x64 包的候选（忽略 `alpha`/`ci`/`dev` 等其他预发布版与非 SemVer 标签；最高版缺兼容包时顺延取次高）。所有频道均只升级不降级，版本不高于当前版本时返回 `update: null`。
prepare 下载时的来源与回退：
- GitHub 来源的 descriptor 直接下载其中的包，不发元数据请求。
- Mirror酱 来源在下载开始时按 check 相同的参数和主备域名规则重新请求版本接口，下载此时的最新版本（可能比候选新，progress 与 result 带实际 version 和 notes）；它不高于当前版本时返回 `upToDate`，不下载。
- 取链接阶段拿不到可用链接（请求失败、超时、业务错误码、版本号或下载字段缺失）：同一次准备改走 GitHub `/releases/tags/{tag}`，`{tag}` 取 Mirror酱 返回的合法版本号，拿不到时沿用候选版本，并在 source 进度与 result 的 reason 中给出原因；GitHub 没有该版本或连不上时报错，错误写明原因和版本。
- 开始下载后 Mirror酱 返回 4xx（含 408、429，不重试；416 先清下载缓存）：同一次准备改走 GitHub 取同一版本。网络中断、超时和 5xx 按下方重试规则处理后报失败，不换来源，再次准备仍走 Mirror酱 并续传。
- SHA256 与大小只用当前来源给出的值；换源后按新来源重算候选身份，相同才续传。校验、解压、Bunshin 完整包布局（入口为 `Bunshin.exe`、`update-engine.exe` 和 `worker/Bunshin.Worker.exe`）检查沿用同一流程。下载只允许 HTTPS。
releaseUrl 为发布说明页面的展示链接；GUI 可消费没有该字段的 V2 返回，此时在弹窗内查看说明。
错误统一为 type=error、code、message，退出码 1；成功退出码 0。stdout 不混入诊断，GUI 持续排空 stderr；`logs/updater.log` 与 stderr 只记录来源、阶段、错误码和 libcurl 的固定错误描述（不写入响应 `message` 或原始请求文本）；未知业务码只显示“未知错误 (码)”，不回显响应原文。Engine 的错误文本、stdout、stderr 与日志均不输出 CDK、带参数的请求地址或下载链接。
check/install 请求写完关闭 stdin。prepare 保持输入打开；固定取消消息为 protocolVersion=1、operation=cancel。
prepare 输入断开也取消，保留下载缓存并清理未完成的解压内容；关闭 Drawer 不取消。
GUI 重启不恢复 prepared reference，再次准备同一候选时复用下载缓存。

单条消息上限 1 MiB，check 的 PI 上限 1 MiB、元数据单次响应上限 4 MiB。
check HTTP 共用总超时最长 60 秒（Mirror酱 主备域名单次请求各上限 15 秒，与 GitHub 取包、回退及公测版分页共享该预算），GUI 等待 75 秒。prepare 的元数据请求（Mirror酱 主备域名、GitHub 取同一版本）每次上限 15 秒，取消后不再发下一次请求，下载总预算（含重试和换源，从准备开始计）1 小时，连接超时 15 秒，连续 15 秒低于 1 byte/s 时中断重试，
GUI 取消宽限 20 秒。暂时性网络错误最多重试 5 次，等待 1/2/4/8/16 秒；取消不重试。
实际安装副本等待根入口释放最长 10 秒；ready 后等待 GUI PID 结束最长 30 秒，之后不再依赖 stdout。
`--install-copy` 是内部转交参数，不是第四种公开操作；安装正常 UI 只显示状态和错误。

## 文件与失败

prepare 清理 cache/updater 的废弃准备内容，保留 download/ 下的候选身份与 package.part。
候选身份包含版本、文件名、大小和 SHA256（不论来自哪个下载来源）；身份不一致时清理旧下载。
libcurl 通过 Rust curl 绑定执行 HTTPS 下载、重定向和按文件长度续传；服务器忽略 Range、返回 416 或范围不符时停止并清除下载缓存，下次准备从头下载。
网络失败、取消、进程退出后保留已写入文件；缓存长度达到目标后仍须校验整个文件的 SHA256。
下载后校验长度/SHA256、全部 ZIP 路径与完整包布局，再形成 Payload；成功准备或哈希不符时清理下载缓存。
候选包的 runtimeconfig 声明 frameworks 时，要求系统 .NET 目录已安装满足版本的框架；未安装时拒绝准备并保留下载缓存，安装后重试不重新下载。
cache/updater.lock 的操作系统文件锁防止多个 prepare 同时写缓存，进程退出释放锁。
check 与下载均使用静态链接 libcurl 与 Windows Schannel，无需用户安装 curl，也不依赖外部 curl.exe；重定向只允许 HTTPS。
吊销信息无法获取时继续（revoke best effort），证书链与主机名校验不变；下载的 TLS 握手失败按暂时性错误重试。
包内 config/logs/debug/cache 内容忽略，保留名称类型冲突拒绝；不复制旧用户数据，不接受 state 或缺少内置 Python 的包。
install 只做前置检查，不重复整包验证；GUI 退出后先移走全部受管理根内容，再写入新版。
每次移动短暂占用时退避重试 5 次（200 ms 起倍增）；仍失败则停止，错误写明阶段和源/目标路径，
并按相反顺序把已移动的条目移回原处，恢复旧版本后提示手动启动；回滚也失败时列出未恢复的条目并给出手动恢复提示。
成功后先尽力清理 old/Payload，再 relaunch。启动失败可手动启动，清理失败仅记日志。
运行副本留到下次 prepare；无安装锁、目录 swap、长期备份或健康确认，回滚记录只在本次安装进程内。

## 验收工具

`examples/prepare_local_package.rs` 仅用于本地完整包验收：复用生产 check/prepare，HTTP 用指定 ZIP 替代。
运行方式：`cargo run --release --locked --example prepare_local_package -- INSTALLATION ZIP TAG`（crate 目录内）。
它不发布、不进入产品命令，不等同于 GUI 从 GitHub 端到端下载验收。
