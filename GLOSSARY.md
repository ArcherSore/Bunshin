# Bunshin

Bunshin 是 Windows 图形前端，目前服务 MaaNOP；这里统一项目特有的术语。

## Language

**MaaNOP**:
基于 MaaFramework 的火影忍者 Online 自动化项目，定义任务、选项与资源。
_Avoid_: MaaFramework、MFAAvalonia

**Bunshin**:
在 Child Session 中配置、运行和观察 Project Interface 项目自动化的前端。
_Avoid_: MaaNOP、Worker

**项目**:
Bunshin 运行的自动化项目，由 Project Interface 描述。目前只支持 MaaNOP；项目专属的取舍集中在 ProjectModel 的支持范围和 ProjectProfile，其余机制不写死项目名。
_Avoid_: MaaNOP

**MaaFramework**:
执行 MaaNOP 自动化任务的框架。
_Avoid_: MaaNOP

**MFAAvalonia**:
用于人工对照 MaaNOP 行为的另一前端，不属于 Bunshin 的正常运行链路。
_Avoid_: MaaNOP、Child Session Worker

**桌面分身**:
让游戏和自动化输入在隔离桌面中运行、使主桌面可继续使用的用户能力。
_Avoid_: 普通后台进程

**Child Session**:
承载桌面分身的 Windows 会话，与用户正在操作的主会话相区分。
_Avoid_: 子进程、Worker

**Child Session Worker**:
在 Child Session 中承载 MaaNOP 自动化运行的进程角色。
_Avoid_: Windows 服务、GUI 后台线程

**Runtime Environment（运行环境）**:
协同运行的 Child Session、其中已接纳的 Child Session Worker 与游戏客户端，共同承载 Run。
运行环境就绪不代表游戏已确认处于可直接执行任务的状态。
_Avoid_: 桌面分身、Worker Launch Context

**Project Interface**:
项目向前端声明可用任务、选项、资源和展示信息的接口。
_Avoid_: 用户配置、Run Plan

**Configuration Set**:
Bunshin 保存的任务配置集合与当前激活配置，表达用户选择。
_Avoid_: Application Settings、Run Plan

**Task Configuration（任务配置）**:
一份独立的用户选择，包含要执行的任务、顺序和显式设置的选项。
_Avoid_: task 实例、Run Plan

**配置组**:
有序的一组任务配置，可以一次性依次运行组内全部配置，每份配置在新的运行环境中执行。一份任务配置最多属于一个配置组。
_Avoid_: 项目、Project、队列

**Schedule Policy（定时策略）**:
属于一份任务配置或一个配置组的重复启动规则，指定每周哪些日子、哪些本地时间点自动启动该配置或配置组。
_Avoid_: Windows 计划任务、Run Plan

**Active Configuration（激活配置）**:
用户正在查看、手动开始时运行的任务配置。激活配置只随用户选择改变。
_Avoid_: Active Run

**Running Configuration（运行中配置）**:
运行环境当前正在为其准备或执行 Run 的任务配置。它可以与激活配置不同。

**Application Settings**:
Bunshin 自身的偏好设置，不包含 MaaNOP 任务和选项。
_Avoid_: Configuration Set

**Settings Definition**:
Bunshin 设置页面的内容定义，不是用户偏好或 MaaNOP 项目接口。
_Avoid_: Application Settings、Project Interface

**Run**:
Worker 接受的一次项目自动化执行。
_Avoid_: IPC 连接、GUI 操作

**命令行任务**:
由本次启动的命令行自动执行所发起的 Run。带 `-q`（`--quit-after-run`）时称为“命令行 `-q` 任务”，程序在该 Run 成功、失败或取消后退出。

**Active Run**:
Worker 当前尚未终结的 Run。
_Avoid_: Active Configuration、Last Run

**Last Run**:
Worker 最近一次已终结的 Run。
_Avoid_: Active Run、持久化运行历史

**运行记录**:
某份任务配置最近一次 Run 的结果，归属于该配置；之后修改配置内容不改变它。
_Avoid_: Last Run、运行历史

**运行动态**:
某份任务配置近期各次 Run 的用户可见日志，按 Run 分段，归属于该配置；只在本次程序运行期间保留。
_Avoid_: 运行记录、运行历史、日志文件

**继续运行**:
按当前计划顺序，从第一个仍勾选且在运行记录中未成功（失败、停止或未执行）的项起，执行该项及其之后各项的一次新 Run。该项从头执行，它之前的项（含前置程序）不执行。
_Avoid_: 重新运行、任务内断点续做

**Run Plan**:
一次 Run 使用的任务和参数计划，在开始执行后不随用户配置变化。
_Avoid_: Configuration Set、Worker Launch Context

**Plan Item**:
Run Plan 中一次前置程序或顶层 MaaNOP 任务执行。
_Avoid_: 任务定义、整个 Run

**Worker Launch Context**:
一个 Worker 实例使用的 MaaNOP 项目和执行环境。
_Avoid_: Run Plan、用户任务配置

**Run Snapshot**:
Worker 提供的完整运行状态视图。
_Avoid_: GUI 推测状态、日志流

**GUI Observation**:
GUI 对 Worker 身份、连接和存活情况的本地观察，与 Worker 报告的运行状态不同。
_Avoid_: Worker State、Run State

**观看模式**:
桌面分身窗口的只读状态，用户可观察完整分身桌面但不能向其中发送键鼠输入；不依赖活动任务。
_Avoid_: 游戏窗口截图、任务状态

**Update Engine**:
负责项目 Windows 完整包检查、准备与安装规则的更新组件。
_Avoid_: GUI 更新窗口、独立组件更新

**更新频道**:
用户选择接收哪类版本：正式版或公测版。
_Avoid_: 更新渠道、下载来源

**调试版本**:
不参与自动更新的项目版本：版本号低于 1.0.0，或带有 beta、rc 以外的预发布标记（如 ci、alpha、dev）。
_Avoid_: 公测版、测试版

**下载来源**:
某次更新从哪里取得完整包：Mirror酱或 GitHub。
_Avoid_: 更新渠道、更新频道
