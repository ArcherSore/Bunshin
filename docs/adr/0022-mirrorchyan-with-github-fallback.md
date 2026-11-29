# 更新接入 Mirror酱，GitHub 兜底

直接从 GitHub 下载完整包太慢，因此接入 Mirror酱：版本检查以 Mirror酱 优先、GitHub 兜底；下载来源按有无可用 CDK 自动选择，CDK 出错时提示原因并改走 GitHub，让没有可用 CDK 的用户照常更新。同时增加更新频道（正式版 / 公测版）与 CDK 到期时间显示。首版仍只更新完整包，下载和安装仍由用户确认。

只有 Mirror酱 给不出可用结果时才查 GitHub：请求失败、没有该资源、返回错误且不带版本号，或它报的新版本在 GitHub 上找不到。GitHub 连不上、拿不到下载链接时，仍显示 Mirror酱 报的新版本，不提供下载并提示填写 CDK 或检查网络（照 MXU）。它回答“已是最新”就直接采信，所以它上传滞后时用户暂时看不到 GitHub 上的新版。从 Mirror酱 下载时遇到 CDK 错误、当日次数用完或拿不到链接，同一次下载改走 GitHub 并提示原因；普通网络中断只报下载失败，重试仍走 Mirror酱，不因网络抖动换到更慢的来源。

点下载时重新向 Mirror酱 取链接，直接下载此时的最新版本，不要求重新检查（照 MFAAvalonia：下载需手动点击，检查时的链接可能已过期，MXU 靠检查后自动下载避开这一点）。调试版本由 GUI 在本地判断（照 MXU）；这是更新规则集中在 Update Engine 的例外，换来协议不必增加不联网查询。检查、下载和安装交接进行中禁用更新频道下拉框（照 MFAAvalonia），空闲时切换并保存成功后立即清除当前检查结果与已准备更新且不自动重查。

照 MXU：GitHub 下载中途填入 CDK 时停掉当前下载、改从 Mirror酱 下载（安装仍需确认）；无 CDK 且下载持续偏慢时，更新弹窗给出跳到 CDK 设置的“其他渠道”入口；调试版本禁用自动更新，因为测试包的版本号低于它所基于的正式版，提示“更新”实际是退回旧代码。`interface.json` 没有 `mirrorchyan_rid` 时只隐藏 CDK 与到期时间，不像 MXU 那样隐藏整个更新分区，现有的 GitHub 更新要保留。

已知限制：调试版本的包又缺少 `interface.json` 引用的导入文件时，项目加载失败，GUI 拿不到版本号，仍按普通版本检查更新（下载和安装仍需确认）。需要两种异常同时发生，不为此单独读取版本号。

发版不等官方确认平台参数：没有 `mirrorchyan_rid` 时 Mirror酱 部分不运行。关卡放在 MaaNOP 添加该字段这一步，须在支持它的 Bunshin 已发布（旧版会拒绝加载这个字段）、官方参数已核对之后。

## 考虑过的方案

- **由用户手动选择更新源**（MFAAvalonia）：未采用，按 MXU 自动选源。
- **CDK 出错时停下，不改走 GitHub**（MXU）：未采用。
- **增量包**（MXU、MFAAvalonia）：首版不做；就地覆盖与[完整包更新](0006-rust-engine-owns-whole-package-updates.md)不一致。
- **发现新版后自动下载并安装**（MXU）：保持手动确认。
- **不校验下载内容的 SHA256**（MXU）：保留校验。它主要防损坏和拿错包，防不住下载源被攻破；续传缓存靠它识别同一个包，保留也不需要新代码。

## 依据

用户直接拍板（2026-11-29）：其余细节优先照 MXU，MXU 没有的（到期时间显示）照 MFAAvalonia。做法调研自 [MXU](https://github.com/MaaXYZ/MXU) 的 `src/services/updateService.ts`、`src/components/settings/UpdateSection.tsx`，[MFAAvalonia](https://github.com/MaaXYZ/MFAAvalonia) 的 `MFAAvalonia/Helper/VersionChecker.cs`，以及 [Mirror酱 官方文档](https://github.com/MirrorChyan/docs)。

## 更新

- 2026-11-29：修改 CDK 后立即清掉旧到期时间，仅在空闲时自动重查一次；检查或下载进行中、或已有下好待安装的包时只保存、不补查，也不动当前下载和已准备好的包（待 #233 实现“GitHub 下载中由未填变为填入 CDK”换源这一唯一例外）。
