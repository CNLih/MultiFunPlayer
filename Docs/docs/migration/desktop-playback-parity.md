---
sidebar_position: 3
title: 原版播放差异、功能同步与验收标准
description: Windows 桌面版与 Web/Linux/fnOS 版的播放差异清单、实施顺序及可复现验收要求。
---

# 原版播放差异、功能同步与验收标准

更新日期：**2026-12-03**。面向接手实现、测试和部署的 AI 与维护者。

**当前 NAS 版尚未达到原 Windows 桌面版的完整播放一致性。** 两者共享脚本解析和关键帧插值等基础实现，
但使用不同的播放循环、轴状态处理和输出调度。服务运行正常、测试通过、设备能够连接，均不等于动作与原版一致。
本文给出差异和后续验收要求；标为“待验收”的项目不能作为已完成能力对外声明。

**2026-12-03 交付核对：** 第 1–2 节保留 2026-11-10 部署基线和最初差异，第 10 节按时间记录修复与各自的验收范围；历史条目中的“未接入”或“pending”不代表最新实现状态。最新 D16 IPv6 候选 `linux-d16-output-import-ipv6-route-tcp-8h-20261201-201543-ub6vEe` 已用当前 `tools/audit-playback-soak.py --strict` 独立复核通过：实测 28,800.005 秒、TCP 实收 2,880,000 帧、7 项构建清单和 59 个发布文件均匹配，包装器 `runner=0 audit=0`。正式报告 SHA-256 为 `f9652e04150bd4c9c55dd268329603a8b6c4ce09b32ed2c1e92a7355c1977712`。

该长跑仅覆盖**导入关闭时的 Linux 默认固定 IPv4 TCP 100 Hz 命名路由**，不是 IPv6 UDP、轮询、片段循环或迁移写入的八小时验证。A07 裸 TCP 接收缓冲仍失败，D16 完整自动迁移仍未完成；真实 Windows 回传、同一不可变镜像的 Linux/fnOS 实测及硬件验收继续待验。测试工具、合成夹具与边界说明进入源码交付；`artifacts/` 中的冻结二进制、采集和审计原件保留本地，不随 Git 推送。

## 1. 比较基线与结论边界

### 1.1 本文比较的是哪个“原版”

参考端是**本仓库保留的 Windows/WPF 实现**，主要入口为
`Source/MultiFunPlayer/UI/Controls/ViewModels/ScriptViewModel.cs`。
Git 基线为 `daf8e3aa5b6f67bea4b0ed7153ebdff30b79e0f1`。
本文没有验证互联网上另一版本的上游发行包，也没有取得用户 Windows 机器的实际配置。
“原版默认”仅指这个代码基线的默认值；后续如指定其他发行版，应重新固定版本、配置和参考输出。

当前 NAS 部署基于上述提交及未提交修复，不能只用 Git HEAD 识别产物：

| 项目 | 已核对的状态 |
| --- | --- |
| 主机与应用 | `192.168.1.103`，fnOS FPK `0.1.1`，Compose 项目 `multifunplayer` |
| 镜像标签 | `multifunplayer:fix-20261110-003654`，同时标记 `multifunplayer:local` |
| 镜像 ID | `sha256:f33fa31399a78b63a0cb907fac33f1fdc77c65d429277b601e1e114ffb6af229` |
| 部署证据 | 本地 `artifacts/deploy-20261110/build-provenance.json`、`production-verification.json` |
| 当前播放链路 | Jellyfin 媒体源 → 精确匹配脚本 → NAS 求值 → TCP 输出 |
| 当前调度与输出配置 | `/api/v1/settings` 的 `tickHz=20`；TCP 目标 `updateRateHz=20` |
| 当前轴配置 | `/api/v1/device-axes` 返回的 11 个轴均为 `Linear`；部分轴已配置范围、反向和限位 |
| 已完成验证 | Server 59 项、桌面浏览器 13 项、手机连接状态 2 项、隔离容器 API 验收 15 项；正式图标可连接真实服务 |
| 尚无证据 | Windows/NAS 同脚本、同配置、同媒体事件、同设备的逐帧输出和物理动作对照 |

读取当前配置属于只读审计。本文不要求立即修改用户的插值、轴范围或设备输出参数。
后续验收应导出脱敏配置和哈希，避免把变化后的配置继续称为本次基线。

### 1.2 状态与优先级

- **同源**：复用部分代码，仍需验证调用参数、边界和后处理；不自动代表整条链路相同。
- **已确认差异**：存在明确实现或实际配置差异。
- **部分实现／待实测**：有适配代码，但覆盖范围或实机行为尚未完成对照。
- **平台差异**：依赖 Windows 的能力，需要独立适配或代理，不能通过 Docker 授权直接获得。

P0 为核心播放、默认动作和当前 Jellyfin→TCP 链路的阻断项；P1 为完整播放功能补齐；
P2 为其他平台集成和扩展。优先级表示实施先后，不表示低优先级可从“完整一致”的声明中悄悄删除。

## 2. 差异项目与应该同步的功能

“代码依据”引用第 8 节的 S 编号；验收用例使用相同 D 编号，便于追踪。

| ID / 优先级 | 原版参考行为 | 当前 Web/Linux/fnOS 状态 | 应同步的目标功能 | 依据 |
| --- | --- | --- | --- | --- |
| D01 / P0 | 默认 PCHIP；支持 Linear、PCHIP、Makima、Step | **同源算法、配置不同**：当前全部 Linear；新轴默认也为 Linear | 提供明确的桌面兼容默认配置；保留已有用户选择；四种插值与关键帧边界一致 | S01、S02 |
| D02 / P0 | 轴求值活动循环约 2 ms；TCP 固定输出默认间隔 10 ms，可配置 | **已确认差异**：引擎和路由默认及上限 20 Hz；目标输出也限制在 1–20 Hz | 分离求值、设备发送和浏览器推送频率；支持参考目标的发送模式和频率，100 Hz TCP 是首个目标；不能仅改 UI 或环境变量绕过上限 | S01、S03、S04 |
| D03 / P0 | 媒体时间校正、速度变化和 seek 检测参与内部时钟更新 | **已确认差异**：HTTP 媒体默认 500 ms 轮询，路由用样本时间加已过时间推算；外部时间使用 UTC 收样时间 | 统一媒体事件、单调时间、速度和 seek 处理；明确样本延迟、失联及过期策略；不要把 HTTP 轮询频率当成设备频率 | S01、S05 |
| D04 / P0 | 全局时间偏移、逐轴时间偏移、围绕轴默认值的脚本缩放、脚本反向 | **部分实现**：有输出范围与反向；没有对应的完整时间偏移、ScriptScale 处理链 | 同步时间偏移正负语义、脚本缩放、反向和处理顺序；区分时间偏移、脚本幅度缩放与最终机械行程映射 | S01、S02 |
| D05 / P0 | 播放/暂停、seek、换媒体/脚本、脚本首尾等触发平滑同步；默认同步时长 4 秒 | **已确认差异**：没有原版 SyncSettings/SyncTime 状态机 | 同步触发条件、持续时间、起始值和插值进度，覆盖连续 seek 和重复状态事件 | S01、S02、S05 |
| D06 / P0 | 自动回中默认启用，含延迟、持续时间、目标值和脚本内开关；不同轴有不同默认值 | **已确认差异**：脚本求值在首尾之外使用端点值，没有完整自动回中链 | 同步首帧之前、末帧之后、暂停及无脚本时的轴状态；按原配置实现自动回中和恢复播放衔接 | S01、S02 |
| D07 / P0 | 每轴速度限制，以及依赖另一轴的智能数值/速度限制 | **已确认差异**：当前主要是范围映射、反向、静态裁剪；MaximumTravel 不等于运行时速度限制 | 迁移限速和智能限制及其在处理链中的顺序；明确单位和启用状态；不能用静态限位代替动态限速 | S01、S02 |
| D08 / P0 | 按设备轴名匹配多个同名分轴脚本，支持单文件多轴、轴链接和链接优先级 | **部分实现**：能解析单文件多轴，但路由求值器读取一个脚本；未复刻完整分轴组装与轴链接 | 组装 `movie.funscript` 与 `movie.roll.funscript` 等符合设备别名规则的文件；保留显式多轴和链接优先级，防止旧媒体轴残留 | S01、S06、S07 |
| D09 / P0→P1 | Random、Pattern、CustomCurve、LoopingScript 动作源；混合、空隙填充、暂停策略、随另一轴速度限制；默认 R0/R1/R2 可在无脚本时生成动作 | **已确认差异**：当前生产求值链未接入原版 MotionProviderManager | P0 同步默认无脚本轴行为及依赖；P1 补齐所有动作源、混合、空隙和外部 transition；随机源支持可复现测试 | S01、S08 |
| D10 / P0 | 每个输出目标有独立轴启用开关和范围 | **已确认差异**：当前主要使用全局轴配置，目标 sourceAxis 用途不等同于逐目标轴策略 | 分清脚本处理与目标机械范围；每目标独立启用/映射/范围，多个设备不互相覆盖；禁用轴不发送 | S02、S04 |
| D11 / P0→P1 | TCP 等支持固定/轮询输出；TCode 时间参数、精度、仅发送变化值和时间处理选项 | **同源格式化、调度不同**：当前限速层通常附加配置周期；桌面固定输出使用实际 elapsed；命名脚本的 TCP PolledUpdate 已接入；其他协议与实机未验 | P0 对齐固定输出和 TCode 时间语义；P1 补齐轮询模式及对应选项；慢设备不能积压并重放过时动作 | S03、S04 |
| D12 / P1 | 媒体同目录、按顺序的脚本库、递归选项、ZIP、路径修饰和轴名规则；Core 另有 CSV 读取器 | **部分实现**：当前目录主要扫描 `.funscript`/`.json`，精确/模糊名称匹配不同；本机重叠根目录使 93 个文件出现 186 条记录 | 迁移桌面本地查找顺序、分轴/ZIP 行为及必要的导入格式；新增模糊匹配保留为显式模式；根目录去重且 ID 稳定、同名不误选 | S06、S07 |
| D13 / P1 | 播放/暂停/停止/seek、变速、片段循环、章节/书签跳转、自动跳到脚本开始 | **部分实现**：有基本控制及路由整段循环；没有完整桌面操作集合，内部/外部播放语义也需对照 | 同步这些操作及状态反馈；区分媒体停止、脚本暂停、回中和设备断开，不能都实现成 position=0 | S01、S05、S09 |
| D14 / P0→P1 | 各媒体适配器有各自的会话选择、事件/轮询及控制命令语义 | **部分实现／待实测**：Internal、Jellyfin、Emby、Plex、VLC、MPC、OFS 已接入；接口存在不证明时序一致 | P0 验收当前 Jellyfin 会话/设备选择及控制；P1 对其余已接入源逐个建立事件与时钟一致性用例 | S05、S09 |
| D15 / P0→P1 | TCP、UDP、WebSocket、Serial、File、The Handy、Buttplug 各有连接、停止和恢复行为 | **部分实现／待实测**：便携适配器存在，硬件与原版对照尚未完成 | P0 验收当前 TCP；P1 逐协议核对配置、编码、连接/断开、故障、停止及恢复，按设备型号记录实机范围 | S04、S10 |
| D16 / P0 | 桌面配置保存播放、轴、动作源、同步和目标设置 | **已确认差异**：旧配置迁移器只提取部分字段；生成迁移结果不等于参数实际应用 | 建立逐字段迁移表、版本与缺失字段报告；API、Web、持久化和引擎统一生效；不静默重置已有校准 | S11、S02 |
| D17 / P0 | 原版全局轴状态围绕当前媒体工作 | **新增架构需独立验收**：NAS 可把多个媒体源分别路由到输出，并复用全局引擎/脚本缓存 | 每路时钟、脚本、动作源、同步和缓存状态隔离；输出只能由其绑定路由驱动；生命周期无死锁 | S05、S07、S09 |
| D18 / P2 | MPV、PotPlayer、DeoVR、HereSphere、Whirligig、Windows 输入、命名管道、桌面插件等 | **平台差异／未接入完整便携链路** | 网络适配器或 Windows 代理逐项实现；无法支持的能力在能力清单和 UI 中明确说明；不要求逐像素复刻 WPF | S09、S12 |

上述差异中，D12 的重复索引是 NAS 新增目录模型的问题，并非需要照搬原版的行为。
D17 同理：新增多路功能应有自己的约束，不能因为原版没有多路场景就免验收。

## 3. 实施要求与顺序

### 3.1 共享算法与状态机

将不依赖 WPF 的轴处理和状态机放到 Core/Application，由 Windows 与 Server 宿主调用；
媒体协议、物理 I/O 留在 Infrastructure/宿主，Web 仅编辑配置、发送命令和显示结果。
原版流程中已有的“脚本求值/缩放/反向 → 动作源与过渡 → 自动回中 → 平滑同步 → 智能限制 → 速度限制”，
以及最终每目标的范围映射，必须按源码确认优先级后迁移，不能因为模块都存在就任意交换顺序。
还要保留轴状态、前一帧值和无有效值状态；不能统一把 NaN/缺失值变成 0 而掩盖语义差异。

不要求 NAS 照搬桌面线程模型或忙等。要求在相同输入、配置和时间下输出一致，并达到第 5 节的调度指标。
不要把新引擎提高到 100 Hz 后让 WebSocket、DOM 或 3D 跟着每帧重绘。

### 3.2 可独立提交和验收的任务

| 阶段 | 工作包 | 依赖 | 交付与退出条件 |
| --- | --- | --- | --- |
| M0 | 固定 Windows 参考版本、配置、事件轨迹和结果导出器；建立差异比较工具 | 无 | 第 4 节的参考产物能复现，原版输出作为独立 oracle；否则后续只能记为实现完成、对照待验收 |
| M1 | D01、D04、D08、D16：参数、插值、分轴装配、配置兼容 | M0 | 可用冻结配置重放所有基础轴，算法用例通过；Web 保存后可读取到引擎实际生效值 |
| M2 | D03、D05–D07、D09 默认行为、D17：时钟及有状态轴处理 | M1 | 默认轴、暂停/seek/换片/无脚本等参考轨迹一致，多路互不干扰 |
| M3 | D02、D10、D11 固定模式、D14 Jellyfin、D15 TCP | M2 | 可复现 100 Hz TCP 输出；受控协议、NAS 时序与当前链路实机验收通过 |
| M4 | D09 其他动作源、D11 轮询、D12–D15 其余 P1 功能 | M3 | 每一功能/协议均有对应参考用例和目标环境证据 |
| M5 | D18 平台适配、远程资源库及桌面扩展 | 按依赖拆分 | 为每个适配器单独定义范围并验收；未实现项继续标为不支持 |

每个工作包必须包含实现、对应配置/API/Web 接入、持久化/迁移、行为用例和证据路径。
远程资源库 XBVR/Stash 的适配列入 M5；本地目录与播放所需脚本查找列入 M4。
现有脚本库、授权目录和校准保持为用户数据，不因切换“桌面兼容”配置而自动覆盖。

## 4. 验收方法：先定义输入，再比较结果

### 4.1 独立参考端

1. 在 Windows 上构建并运行固定参考版本，导出轴处理结果与实际发送命令；记录构建来源及配置哈希。
2. 对相同脚本、媒体事件、配置、随机种子和采样时间运行便携端。
3. 对比每个阶段的轴值、状态转换、最终命令与接收时间；保留所有失败样本。
4. 最后在隔离测试目标上验证 NAS 镜像，再在已约定的真实设备/连接方式上对照。

参考端可添加时钟/随机数注入及只读采样接口，但应先证明采样改动不改变原行为。
不要让“参考端”和“待测端”只调用同一个新函数再互相比对，也不要从待测端自动更新期望结果。
同源代码回归测试与独立版本对照需要同时保留。

### 4.2 固定输入集合

| 夹具组 | 必须包含的输入 |
| --- | --- |
| 脚本数值 | 常值、斜坡、三角、尖峰、非均匀间隔、端点、单关键帧、空脚本、重复/乱序时间、超范围/无效值 |
| 脚本边界 | 首关键帧晚于 0、不同轴结束时间、长空隙、脚本短于视频、换片后旧轴缺失 |
| 多轴资源 | 单文件多轴、符合设备轴别名规则的分轴文件、ZIP、冲突优先级、轴链接及循环依赖 |
| 媒体事件 | 播放/暂停/停止、正反向 seek、快速连续 seek、0.5×/1×/2×变速、换会话/换媒体、重复/乱序/丢失样本、重连 |
| 轴参数 | 正负时间偏移、缩放 0/1/大于 1、反向、上下限、禁用轴、默认值、限速、智能限制、所有动作源及组合 |
| 输出目标 | 不同频率、精度、时间参数开关、变化值发送、断线/重连、慢接收、两个输出绑定同源、两个源分别绑定目标 |

确定性重放以 **1 ms 虚拟时间步长**推进状态，并包含所有关键帧和事件的前后边界采样。
输出按配置的独立时间表采样。若参考行为依赖实际 deltaTime，还应重放记录的非均匀 deltaTime 序列。
随机动作源固定种子；若原版暂不支持注入，应先补采样接缝，该用例标为阻塞，不能拿“看起来差不多”替代。

### 4.3 证据格式

建议为本次同步工作新增以下产物；这些是**待实现的验收工具/文件约定**，不是已有工具承诺：

```text
artifacts/playback-parity/<run-id>/
  manifest.json                 # 两端版本、镜像/配置/夹具哈希、主机与设备信息
  reference/frames.csv          # Windows 参考输出
  candidate/frames.csv          # 便携端输出
  reference/commands.jsonl      # 原始命令及时间
  candidate/commands.jsonl
  comparison.json               # 各 D 项和用例的状态、误差、阈值、失败样本
  timing.json                   # 频率、间隔分位数、最大停顿、队列和丢帧统计
  tests/                        # 单测、集成、浏览器及实机日志
  report.md                     # 验收范围、结果、未完成项和复现步骤
```

`frames.csv` 至少包含 `case_id, sample_index, monotonic_us, media_position_ms, route_id,
axis, raw_script_value, final_value, state, sync_active, auto_home_active, speed_limited`。
未定义/缺失值需要单独表示，不能与数值 0 混淆。
命令日志记录发送与接收时间；跨主机时钟未校准时不能直接相减，优先使用同一采集主机的单调时间。
不记录口令或令牌，不为生成夹具把用户媒体文件名作为公开样例。

## 5. 验收标准

本节是**后续实现的建议首版门槛，尚未测得通过**。功能语义以冻结参考端为准；
性能门槛以明示的测试主机、设备和负载为准。若确需调整门槛，应记录原因和变更，不能在测试失败后静默放宽。

### 5.1 通用数值与时间标准

| 编号 | 标准 | 通过条件 |
| --- | --- | --- |
| A01 | 确定性轴值 | 同一输入、同一采样时刻，所有归一化轴值绝对误差最大值不超过 `1e-6`；不是只看平均值 |
| A02 | 状态转换 | 轴集合、有效/缺失、播放、同步、回中、限速等状态顺序一致；虚拟时间触发差不超过一个 1 ms 步长 |
| A03 | 编码 | 固定输入值和相同配置直接进入格式化器时，命令字段、精度、舍入、时间参数与分隔符一致；整条求值链的最终位置字段最多相差 1 个最低有效单位，禁用轴不得出现 |
| A04 | 不掩盖时间偏差 | 不允许通过事后给某端整体平移时间、删除尖峰/首尾/暂停段或仅画平滑曲线来判定通过；合法配置偏移必须在输入中明确 |
| A05 | 受控事件响应 | 在服务已收到完整媒体事件/样本后，命令响应延迟 p95 不超过 `2T + 20 ms`，T 是目标发送周期；平滑同步比较开始响应而非要求立即到最终位置 |
| A06 | 100 Hz 调度 | 本机 TCP 模拟接收器、单源单目标、每帧变化的脚本、预热 60 秒后测 10 分钟：平均频率误差不超过 1%，相邻接收间隔对 10 ms 的绝对偏差 p95 不超过 5 ms、p99 不超过 20 ms，最大间隔不超过 100 ms；无命令乱序或非预期丢帧 |
| A07 | 慢输出和失联 | 注入 1 秒、5 秒接收阻塞和媒体失联；队列有界、状态可观测、其他路由保持响应；恢复时不得重放阻塞前过时动作；暂停/seek 后旧时间线命令不能穿过新时间线边界 |
| A08 | 稳定性与界面隔离 | NAS 单路持续 60 分钟，并测 4 路各 100 Hz 10 分钟：无死锁、OOM、异常断连；在现有 512 MiB 容器限制内；后台标签页/关闭浏览器不改变播放轨迹；停播后没有高频无效求值和推送 |

TCP/UDP 包边界不同于 TCode 命令边界，比较器应按协议解析，不能以“一次 read 就是一帧”为假设。
仅发送变化值时不适用“每秒必须 100 条命令”的断言，A06 使用持续变化夹具，另测静止值的发送策略。
媒体端的采样/轮询延迟应单独报告；A05 不包含“视频变化到 NAS 获得样本”的时间，不能据此宣称端到端延迟只有几十毫秒。
物理动作误差还依赖设备行程与传感器；应在验收设备清单中定义单位和阈值，协议输出通过不等于机械动作已经通过。

### 5.2 按差异项验收

| ID | 必须执行的验收与完成条件 |
| --- | --- |
| D01 | 四种插值逐个跑数值夹具及边界，满足 A01；兼容新配置默认 PCHIP，既有 Linear 配置升级后仍为 Linear；切换后 API、持久化和实际曲线一致 |
| D02 | 验证 20/50/100 Hz 配置及所有校验层，确认没有隐藏的 20 Hz 截断；100 Hz 满足 A06；更高/更低频率按所声明的参考目标配置单独验证；Web 刷新率不随发送率增长 |
| D03 | 同样媒体事件和接收时间重放，校正、速度、seek 及暂停位置满足 A01/A02；注入系统时钟前后跳变不得跳动媒体时间；记录丢样本和恢复策略；真实 Jellyfin 单独测事件到达延迟 |
| D04 | ±250 ms 全局/轴偏移、两者叠加、脚本缩放 0/1/1.5、反向与范围组合，逐阶段满足 A01；不能用修改媒体位置替代逐轴偏移 |
| D05 | 逐个覆盖参考 SyncSettings 开关；默认 4 秒及自定义时长的开始/中途/结束、再次触发都满足 A01/A02；seek 后不突发发送积压旧值 |
| D06 | 无脚本、暂停、脚本外、允许/禁止脚本内回中及 V 轴默认值，满足 A01/A02；检查配置延迟和曲线，恢复播放时按原同步逻辑衔接 |
| D07 | 陡变脚本和不同 deltaTime 下验证速度限制；智能限制分别用 Value/Speed 模式和另一轴输入；数值满足 A01，且启用限速时 `abs(Δvalue)/Δt` 不超过配置阈值加数值容差 |
| D08 | 单文件多轴、分轴脚本、链接优先级和缺失轴的最终轴集合与参考一致；数值满足 A01；换媒体清除旧绑定；循环链接明确拒绝而非无限递归 |
| D09 | 各动作源固定时钟/种子，覆盖默认 R 轴无脚本行为、混合 0/0.5/1、空隙阈值、暂停及随轴限速；满足 A01/A02；仅用随机分布相近不能通过逐帧一致性 |
| D10 | 同一源连接两个范围不同的输出，逐目标结果符合独立参考配置；禁用轴零命令；修改一个目标不改变另一个；范围映射只能应用一次 |
| D11 | 固定模式分别测试名义/抖动 deltaTime、时间参数开关、精度及变化值发送，满足 A03；轮询模式比较关键帧目标和持续时间；慢接收满足 A07 |
| D12 | 建立临时目录/ZIP/格式夹具，比较查找顺序、轴文件选择、中文/编码/重名路径；嵌套授权根中的 93 个唯一文件不再出现 186 个重复条目；去重后已有脚本 ID/路由引用迁移可追踪；不可读文件和权限错误有明确状态 |
| D13 | 每项控制比较命令、副作用及状态；片段循环至少连续 100 次不累积漂移或串到片段外；书签、章节、跳至脚本开始命中与参考一致；内部/外部源分别验证 |
| D14 | 每个源记录支持矩阵；模拟服务做会话过滤、暂停、seek、变速、媒体切换、重连测试，再记录真实服务版本实测；未支持的控制明确报错，不能返回假成功 |
| D15 | 每个输出协议分别记录连接、正常动作、停止、故障、恢复证据；TCP 先满足 A03/A06/A07；Serial/Handy/Buttplug 必须注明实测设备/固件/服务版本，模拟器通过不代替硬件验收 |
| D16 | 每个迁移字段都有源字段、目标字段、默认值、单位及应用位置；未映射项列出；重启后逐字段一致、原文件不变；旧校准和范围保留，密钥不进入公开配置或日志 |
| D17 | 两个源使用不同脚本、速度和 seek，分别与各自单路参考比较；同源双目标无重复驱动；精确/模糊匹配下连接/断开/列举连续 100 次，每次 API 在受控环境 3 秒内完成且无死锁 |
| D18 | 每个适配器分别明确本地/远程/代理部署方式、能力与缺失项；用同样媒体事件或输出夹具验收；仅列入菜单、标记 Available 或能建立 socket 不算功能完成 |

### 5.3 配置、Web 和部署验收

- Web 的每个新增开关有 API 契约、默认值、单位和范围，保存后立即读取并在实际输出验证；刷新和服务重启不丢失。
- 校准预览、模拟动画、全局轴配置和每目标范围有明确用途；不能把 3D 动画一致当成设备命令一致。
- 服务不可达、初始化超时或失败时显示明确状态；仅 `?demo=1` 显示演示数据。首次连接时不闪现虚构媒体源/设备。
- 自动脚本匹配无命中、多候选、文件消失或授权未挂载时，显示实际原因；不能继续暗中播放上一部媒体的脚本。
- Docker/fnOS 验证实际镜像 ID、持久化、授权挂载、UID:GID 和图标入口；备份及回滚按 [部署交接](./fnos-deployment-runbook.md) 操作。
- 浏览器、API 与播放引擎通过后，才在对应测试设备上做物理验收；生产设备不作为未经说明的压力测试接收器。

## 6. 现有测试能证明什么

| 现有位置/工具 | 可复用范围 | 不能据此直接宣称 |
| --- | --- | --- |
| `Source/MultiFunPlayer.Core.Tests` | 读取、关键帧、插值、轴格式等核心回归 | 完整 Windows/NAS 输出相同 |
| `Source/MultiFunPlayer.Application.Tests` | 便携引擎时钟、状态与轴策略 | 桌面高级轴处理已经迁移 |
| `Source/MultiFunPlayer.Infrastructure.Tests` | 协议、迁移、输出队列等单元/集成行为 | 所有真实设备验收通过 |
| `Source/MultiFunPlayer.Server.Tests` | API、路由、匹配、空闲调度和死锁回归 | 物理时序和原版体验一致 |
| `Source/MultiFunPlayer.Web/tests` | 界面交互、语言、连接及可见性状态 | 前端动画即真实输出 |
| `Source/MultiFunPlayer.Tests` | Windows 原有行为回归 | Linux 上构建成功即可替代 Windows 运行 |
| `tools/run-target-acceptance.py` | 部署后 API 黑盒检查 | 原版对照；脚本会写测试资源/播放，应在隔离目标执行 |

本次文档工作没有补实现上述同步功能，也没有运行物理设备动作。
完整对照工具尚需 M0 建立，不能把已有通过的 59 项 Server 测试改名为“播放一致性 59 项通过”。

## 7. 交付状态与发布措辞

| 可使用的结论 | 必要条件 |
| --- | --- |
| 服务部署与入口正常 | 实际镜像、健康、业务 API、持久化与桌面入口通过；这是当前已有证据范围 |
| 指定场景基本播放兼容 | 列出脚本类型、媒体源、输出协议、配置及设备；相关 P0 项和 A01–A08 通过；未覆盖项明确列出 |
| 声明范围内与桌面播放一致 | 所有 P0 和 P1，包括 D09/D11/D14/D15 的后半部分，均有独立参考结果及目标环境证据；任何排除项写进声明范围 |
| 原版全部功能一致 | 还需 D18 和远程资源库/扩展逐项通过；不能用“核心已共享”替代平台功能验收 |

建议在实现 PR 或交接报告中使用下面的记录格式，每个 D 项一条；初始状态均为“待实施/待验收”，不要预先打勾：

```text
差异 ID：Dxx
当前状态：待实施 / 实现中 / 待验收 / 通过 / 失败 / 阻塞 / 明确不在声明范围
实现提交与产物：
参考版本、配置和夹具哈希：
对应测试用例与实际运行环境：
观测误差、阈值、失败样本数：
原始证据路径：
遗留差异或阻塞原因：
验收日期：
```

测试结果只能使用“通过/失败/阻塞/明确排除”，不能把未运行测试记成通过。
阻塞在 Windows 主机或设备缺失时，可以继续实现其他独立项，但该场景保持阻塞。

## 8. 代码依据索引

以下路径均相对仓库根目录。行号会变化，优先按类型/方法名定位。

| 编号 | 文件与定位点 |
| --- | --- |
| S01 | `Source/MultiFunPlayer/UI/Controls/ViewModels/ScriptViewModel.cs`：`UpdateThread`、`UpdateScript`、`CalculateFinalValue`、`GetAxisPosition`、`AxisSettings`、`SyncSettings`、轴链接与章节/书签操作 |
| S02 | `Source/MultiFunPlayer.Application/ScriptEngine.cs`、`Source/MultiFunPlayer.Application/HeadlessPlayerEngine.cs`、`Source/MultiFunPlayer.Application/AxisConfiguration.cs`；`Source/MultiFunPlayer.Server/DeviceAxisRegistry.cs` |
| S03 | `Source/MultiFunPlayer.Server/ServerOptions.cs`：`ResolveTickHz`；`Source/MultiFunPlayer.Infrastructure/Output/RateLimitedOutputSink.cs`：频率范围、采样和时间参数 |
| S04 | `Source/MultiFunPlayer/OutputTarget/IUpdateContext.cs`、`Source/MultiFunPlayer/OutputTarget/DeviceAxisSettings.cs`、`Source/MultiFunPlayer/OutputTarget/AbstractOutputTarget.cs`、`Source/MultiFunPlayer/OutputTarget/ViewModels/TcpOutputTarget.cs`；`Source/MultiFunPlayer.Server/OutputTargetRegistry.cs`；`Source/MultiFunPlayer.Infrastructure/Output/TCodeFormatter.cs`、`Source/MultiFunPlayer.Infrastructure/Output/TCodeOutputSink.cs` |
| S05 | `Source/MultiFunPlayer.Server/MediaSourceRegistry.cs`、`Source/MultiFunPlayer.Server/RuntimeRoutingRegistry.cs`：`RuntimeRouteTicker`；`Source/MultiFunPlayer.Infrastructure/Media/NetworkMediaSourceAdapter.cs` |
| S06 | `Source/MultiFunPlayer/Script/Repository/ViewModels/LocalScriptRepository.cs`；`Source/MultiFunPlayer.Core/Script/IScriptReader.cs`；`Source/MultiFunPlayer.Core/Common/Utils/DeviceAxisUtils.cs`；`Source/MultiFunPlayer/MediaSource/MediaResource/Modifier/` |
| S07 | `Source/MultiFunPlayer.Server/ScriptCatalog.cs`、`Source/MultiFunPlayer.Server/RuntimeScriptMatcher.cs`、`Source/MultiFunPlayer.Server/RuntimeScriptEvaluator.cs` |
| S08 | `Source/MultiFunPlayer/MotionProvider/ViewModels/` 下的 `RandomMotionProvider.cs`、`PatternMotionProvider.cs`、`CustomCurveMotionProvider.cs`、`LoopingScriptMotionProvider.cs` |
| S09 | `Source/MultiFunPlayer/MediaSource/ViewModels/`；`Source/MultiFunPlayer.Infrastructure/Media/OfsWebSocketMediaAdapter.cs`；`Source/MultiFunPlayer.Server/Program.cs` 的播放器、媒体源和路由 API |
| S10 | `Source/MultiFunPlayer/OutputTarget/ViewModels/`；`Source/MultiFunPlayer.Infrastructure/Output/`、`Source/MultiFunPlayer.Infrastructure/Transport/`、`Source/MultiFunPlayer.Infrastructure/Capabilities/InfrastructureCapabilities.cs` |
| S11 | `Source/MultiFunPlayer.Infrastructure/Configuration/ConfigurationMigration.cs`；`Source/MultiFunPlayer.Server/DeviceAxisRegistry.cs`；`Source/MultiFunPlayer.Web/src/main.ts` |
| S12 | `Source/MultiFunPlayer/Input/`、`Source/MultiFunPlayer/Plugin/`、`Source/MultiFunPlayer/Script/Repository/ViewModels/XBVRScriptRepository.cs`、`Source/MultiFunPlayer/Script/Repository/ViewModels/StashScriptRepository.cs` |

架构阅读入口见 [框架与代码导读](./architecture-walkthrough.md)。
[早期功能矩阵](./feature-matrix.md) 是迁移规划，不作为上述差异已完成的证据。

## 9. 2026-11-10 代码落地（未完成验收）

以下改动已经进入当前工作区，但**没有** Windows 参考端逐帧对照，也没有 NAS/实机通过 A01–A08。不能把这些测试称为播放一致性已通过。

已接到便携播放链：

- `PlaybackSession` 移植了桌面轴循环的时间偏移、脚本缩放/反向、脚本起止同步、自动回中、速度限制、默认两点智能限制。R0/R1/R2 的随机源改为 Core `OpenSimplex.Calculate2D`（八度/持续度/间隙度/速度 0.3，先采样再推进时间），种子是显式 `MotionSeed`，不再使用正弦。桌面每次启动用 `Random.Shared.NextInt64()` 换一条曲线；便携端用稳定 `MotionSeed`。两边算法相同，种子不同造成的波形差异按约定忽略，不再当成未完成项。默认还会等上一帧关联轴（L0）有变化且不在自动回中时才推进噪声。
- 精确/模糊路由按脚本求值时走该状态机；每个路由单独保存状态。媒体样本使用单调时钟外推，系统时间跳变不再直接推动播放位置。浏览器快照仍限制在 20 Hz。
- 输出和引擎默认频率改为 100 Hz，与桌面固定输出的 10 ms 一致。上限仍是 333 Hz（最短 3 ms）。已保存的目标继续使用文件里的 `updateRateHz`。浏览器快照仍限制在 20 Hz。
- 同一目录的 `movie.funscript` 与 `movie.roll.funscript` 会组装到一次求值。重叠脚本根按完整路径去重，保留较短 ID。
- 新安装的轴默认是 PCHIP 和桌面自动回中。R0/R1/R2 在创建时写入 Random、无脚本也可动、关联 L0 和稳定种子。这些字段进入 `device-axis-settings.json` schema 3，并出现在轴 API 中。只保存行程、插值、反向和限位时，省略的动作字段保持原值；`MFP_PLAYBACK_PROFILE=portable` 的新安装不创建这条关联。
- `tools/compare-playback-frames.py` 只比较两边的 `frames.csv`。缺参考文件时结果是阻塞，不是通过。

仍未实现或不能在此环境关闭的门禁：

- M0 的 Windows 参考导出器、冻结配置和独立 oracle。
- 每个输出目标独立的轴启用/范围（D10），以及轮询输出模式（D11 后半）。
- 外部 transition 仍未接入。Pattern、Custom Curve、Looping Script 已按桌面 `Update` 接到 `PlaybackSession`：图案公式、曲线拼接和循环脚本的采样顺序一致；曲线点和循环关键帧可随轴配置保存。空隙填充会检查最短时长，并在进入或离开可填充空隙时触发同步。
- 桌面配置逐字段迁移并实际应用到引擎（D16 目前只增加了“检测到未迁移播放字段”的警告）。
- D13 的章节、书签、变速和跳到脚本起点；D14/D15 的实机时序；D18 平台适配。
- A06/A08 的 100 Hz 与 60 分钟 soak，以及 fnOS 上的物理动作对照。


## 10. 2026-12-01 Linux 实机自检与剩余门槛

本轮将路由时钟和播放状态移到 Application 的 `RoutePlaybackSession`：同一轮各路由使用同一 Linux 单调时钟样本，各自保存前次采样；暂停后只在同步、回中、限速或启用的暂停动作源还有工作时继续求值。全局播放器仍是另一入口，不能用该入口的测试结果替代路由验收。

TCode 的 `tcodeAxes` 是**每个输出目标独立**的可选覆盖，可在输出目标的「TCode axis overrides」中设置。例如 `{"L0":{"minimum":0.2,"maximum":0.8},"R0":{"enabled":false}}`。未配置的轴沿用现有行为，禁用轴不写到设备。已有全局范围仍保留；目标范围是在全局校准后的最终映射。若要复刻原版的单次机械行程映射，应把全局机械范围留为 `0..1`，只在目标设置范围，不要在两层重复配置。此项不包括轮询输出、配置迁移或真实设备回放。

Linux Docker Compose 与 fnOS 的 Docker Compose 都接受 `MFP_IMAGE`。同架构验收必须使用同一镜像 digest，不允许在部署时本地重建替代镜像。`MFP_PLATFORM=fnos` 所控制的文件授权入口与这些播放和输出行为独立。

本地验收入口：

```sh
# Windows 黑盒输出审计；有 TCP 数据不等于有媒体时间对齐
python3 tools/inspect-tcode-capture.py path/to/commands.jsonl --axis L0 --script path/to/input.funscript

# 独立原版和移植端帧；缺失参考时返回 2（阻塞）
python3 tools/compare-playback-frames.py --reference path/to/reference/frames.csv --candidate path/to/candidate/frames.csv

# Linux 原生 Server + 手工 Internal 路由 + 回环 TCP 接收器
python3 tools/run-portable-soak.py --protocol tcp --update-rate-hz 100 --routed \
  --warmup-seconds 60 --duration-seconds 600 --require-tcp-timing
./build.sh soak 8h
```

8 小时预设使用回环 TCP 和人工脚本，先预热 60 秒，再开始计量；报告区分接收的协议行和 Server 的入队计数，并记录连续采样中的最大 RSS。TCP 同一接收批次里的行共享时间戳，不能当作原版发送时间或机械动作采样。运行未满、终止、报告缺失均不能成为通过证据。Windows 黑盒采集不包含精确媒体位置，不能建立 `frames.csv` 的对照；仍需固定版 Windows 导出器和配对输入。Docker/fnOS digest 实机验收、含媒体事件的 Windows 逐帧对照、真实设备/ARM 单独列为未验收。

### Windows 参考采集子迭代：单轴实时采样 + Linux 重放

`DesktopPlaybackTrace` 是 WPF 原求值循环的可选只读观察点，不调用便携实现生成参考值。正式采集包从 `daf8e3aa5b6f67bea4b0ed7153ebdff30b79e0f1` 构建，只叠加 WPF 采样挂钩。未设置 `MFP_PARITY_CAPTURE_DIR` 时不启用。启用后使用有界队列把数据交给后台写入；采样线程不写磁盘。该首版每次只抓一个轴和一份脚本；换脚本或媒体复位会结束该次可用轨迹。

1. Windows x64 用新的空目录解压参考包，不复制生产配置，不连接真实设备。包是 framework-dependent，需要 Windows x64 的 .NET 10 Desktop Runtime。运行同目录的 `start-windows-parity-capture.ps1`，或在 PowerShell 中给新启动的 `MultiFunPlayer.exe` 设置 `MFP_PARITY_CAPTURE_DIR`（目录在启动前不能存在）。
2. 在原版窗口选 **Internal**，加载一份测试 `.funscript`，从 0 开始播放，不换片。记录脱敏的插值、偏移、缩放、反向、同步、回中、限速和动作源设置；第一轮建议只比较 `L0`，手工关闭自动跳到脚本开始，并用显式简单配置测一次。之后另抓一次有暂停或 seek 的轨迹。正常关闭应用刷新队列，不要杀进程。
3. 交回 `reference/frames.csv`、`reference/timeline.jsonl`、`reference/manifest.json`、同一份脚本和脱敏设置。只有完整结束、样本数大于 0、无丢样且两个文件的哈希与 manifest 相符才可比较。TCP 命令仍由单独的接收器采集，不拿它充当 Windows 求值时间。
4. 按 `tools/PlaybackReplay/fixtures/basic-l0/request.json` 写请求，将 `caseId`、`routeId`、`compareAxes` 对齐参考 manifest，显式配置实际参数并添加 `"referenceManifest": "reference/manifest.json"`、`"timeline": "reference/timeline.jsonl"`。WPF 此处捕获的是 TCode 目标行程映射**之前**的轴值，候选端为比较该阶段应记录 `minimum=0`、`maximum=1` 且不施加新增的目标行程映射。真实协议输出另行比较。

```sh
dotnet restore tools/PlaybackReplay/PlaybackReplay.csproj --locked-mode
dotnet build tools/PlaybackReplay/PlaybackReplay.csproj -c Release --no-restore
dotnet tools/PlaybackReplay/bin/Release/net10.0/PlaybackReplay.dll request.json candidate
python3 tools/compare-playback-frames.py --reference reference/frames.csv \
  --candidate candidate/frames.csv --time-tolerance-us 0 --media-tolerance-ms 0
```

候选使用 Server 同款 `RoutePlaybackSession` 接收 Windows 实测媒体位置和单调采样轨迹；不做事后整体平移。此路径目前只回放一份脚本的采样序列，**不等价于 Windows 原始事件流重放**：短距离显式 seek、切片、不同输入时钟、跨脚本接续、多轴同时采样、端到端媒体适配器、真实设备仍要另行覆盖。仓库的五帧合成夹具仅是工具链回归，不是 Windows 原版结果。

平台隔离和 8 小时报告自检（均在 Linux）可单独复跑：

```sh
python3 tools/check-playback-platform-profiles.py --server path/to/MultiFunPlayer.Server.dll
python3 tools/audit-playback-soak.py path/to/frozen-soak-directory
```

前者用相同程序集和虚拟输入在两次进程中开关 `MFP_PLATFORM=fnos`，比较轴配置和收到的 TCode 字节；这是平台开关回归，**不**验 FPK、系统挂载或实际 NAS。后者对保存了程序集的耐久运行目录检查 8 小时计量、物理 TCP 接收、Linux RSS 和程序集哈希；没有最终报告时返回 2。

### A07 子迭代：实时输出队列

实时 TCode 目标（不含 File）排队超过 250 ms、被更近的帧挤出队列或属于已切换的时间轴时，会丢弃尚未提交给传输层的动作。`supersededFrames` 在目标 API 和 Web 诊断中单列，不当作速率采样所产生的 `coalescedFrames`。全局播放的 Load/Play/Pause/Stop/Seek 和状态化路由检测到的停播、恢复、换脚本或明显 seek 都可使旧队列失效。File 目标保留原先写入顺序和满队列错误语义。

受控阻塞传输测试覆盖 1 秒和 5 秒后的待发队列恢复及时间轴切换。该机制**不能撤回已提交给传输层的在途命令或操作系统 TCP 缓冲中的字节**；真实慢 TCP、设备失联和外部播放器未明确通知的短距离跳转仍需独立验收。正在运行的 8 小时任务使用此前冻结的产物，本次变更的短测不得合并进该 8 小时证据。

### D03/A07 子迭代：明确的短距离跳转

`player/seek` 和成功发出的媒体源 seek 会更新各自时钟上的 `SeekRevision`。状态化路由据此处理短跳转（例如暂停时前进 50 ms），而不是只依赖位置变化超过推断阈值。启动同步与切换输出队列仍分开处理：禁用 `SyncOnSeek` 后不平滑插值，但旧时间轴的待发动作仍会失效。没有显式命令的外部位置变化仍走原有推断。

Linux 回归覆盖内部路由实际输出、外部适配器命令登记和候选重放。重放 `timeline.jsonl` 可带单调不回退的可选 `seekRevision`；`explicit-seek-l0` 是独立的合成期望，两次媒体位置只相差 50 ms，第二次必须开启同步。此前打包的 Windows 采集器不带该字段，原包仍可用于跑不含跳转的参考轨迹；不能仅凭旧轨迹验证原版短跳转事件。

### D14/A07 子迭代：HTTP 媒体样本停滞

Emby/Jellyfin、Plex、VLC、MPC 的采样期限现在覆盖整个 HTTP 交换，包括响应头之后的正文和为同一采样所需的子请求。路由按最后一次**成功入站采样**计算新鲜度：默认在 1.5 秒无样本时停止外推，实际门槛是 `max(1.5 秒, 3 × 轮询间隔)`；成功发出播放/暂停/seek 控制不刷新该期限。OFS 为事件推送源，不套用 HTTP 轮询的静默门槛，但连接断开会唤醒路由停止。

已接管外部源的路由在样本过期、HTTP 服务确认没有播放会话、或连接退出时使实时 TCode 待发队列失效，不发送归零或回中姿势；新鲜的轮询即使返回相同内容也会唤醒路由，并重新建立播放会话。API 和 Web 通过 `clockStale` 说明“连接仍在但路由暂停输出”。完整 HTTP 超时后状态进入错误/断开，按原有连接操作重连，不将迟到的成功控制认作已恢复。该保护不撤回已经交给 TCP/设备的字节。

验收分别跑了真实 HTTP 回环的“有响应头、正文卡住”故障注入，以及受控 Jellyfin 采样停滞 + 真实 Linux TCP 收线；验证输出停止、未受影响的另一条内部路由仍响应 seek、相同内容的采样恢复后 TCP 恢复；HTTP 报告空会话时也会再次停止，随后能随会话恢复。远端真实 Jellyfin、NAS/FPK、机械设备的行为仍未验收。

### 部署子迭代：可验证的同镜像引用

fnOS 的开发 FPK 仍允许 Compose 读取 `MFP_IMAGE`；发布验收应使用 `./build.sh package fnos … --image "$RELEASE_IMAGE"` 把实际发布的 `repository@sha256:…` 直接写进 FPK，再把同一引用传给 Linux Compose 的 `--no-build`。归档校验器会核对包内镜像引用，拒绝多条 `image:`、可变标签作为发布 pin，以及与期望不符的 digest。双架构同时指定一个引用时应使用真实多平台索引；按架构使用不同引用时，应逐个打包并验实际选中的系统架构。FPK 本身不含容器镜像。

本轮使用 CI 固定版本和 SHA-256 的 fnpack 生成了 x86/ARM 两个开发 FPK，并验了归档、校验和及清单。两者按文件比较时应用和打包脚本载荷相同；架构标签分别正确。嵌入 digest 的控制用例使用不可部署的测试引用，只证明封装与拒绝不匹配有效。没有 Docker 镜像 digest 和隔离实机前，不能算同产物 fnOS 部署已通过。

原生 Linux 发布原先只还原普通 `net10.0`，用 `--no-restore` 发布 RID 归档时会失败。现在锁定还原和发布共享 RID 与 self-contained 参数，普通还原仍用原来的锁。x64/ARM64 归档均已生成并验 SHA-256，x64 归档解包后用自身 apphost 在隔离 Linux 上运行目标 HTTP 验收；ARM64 仅交叉发布和检查，未运行。

### A06 证据纠偏：证明耐久运行真的使用了路由

**撤回旧耐久进程作为手工路由证据的标注。** 2026-12-01 08:31（美东）冻结的 `runner.py` 仅用 `--routed` 设置报告标签，既未创建或读回路由，也未把生成的交替变值传给实际加载命令。旧进程未中断，原材料只保留为全局播放器/慢斜坡对照，不可并入 A06 手工路由时长。同一旧脚本生成的短测亦是全局路径。

更正后的运行先上传独立的 20–80% 变值脚本，通过 API 建立并反复读回 `Internal -> TCP` 的手工绑定。全局播放器只加载常值 5% 的时钟脚本，确保误走全局路径不会产生合格的 L0。接收端要求每帧有 L0、始终在路由脚本范围内，且相邻有效帧至少 90% 变化；审计器单独要求起止回读、采样检查、变值证据和冻结程序集哈希，旧报告不能通过。路由改为直接采样引擎单调时钟，避免两个独立 100 Hz ticker 读到上一次快照造成重复位置；恢复播放也保留暂停位置而不是重复累计。更正后的 8 小时从 09:59 新进程重新计量，保留单独证据目录，绝不拼接旧进程的时长。

### A08 子迭代：原生 Linux 四路并发 TCP

`tools/run-multi-route-soak.py` 在独立的临时配置中建立四条手工 `Internal -> TCP` 路由，使用四个互不重叠的 L0 变值范围和独立的 5% 全局时钟脚本。每条路都有自己的脚本、播放会话和回环 TCP 接收器，但四个 Internal 源共享同一个媒体时钟。预热 60 秒后，在共同的单调时钟窗口内分别统计 600 秒：验证路由回读、线上的 L0 范围与变化率、各路 100 Hz 频率/抖动、连接与队列计数、进程 RSS。停播后留 15 秒供默认回中和同步完成，再观测 2 秒，要求目标计数不增长且回环 TCP 无新命令。15 秒等待不是输出停止延迟；本用例也不直接计量后台求值次数。

```sh
python3 tools/run-multi-route-soak.py --dotnet dotnet \
  --server path/to/frozen/server/MultiFunPlayer.Server.dll \
  --output artifacts/playback-parity/four-route.json
```

短测用较小的 `--duration-seconds` / `--warmup-seconds`，报告不把它计为完整四路时长。此测试只覆盖原生 Linux、共享 Internal 时钟和软件回环；并不覆盖 fnOS 容器限额、独立媒体时钟、浏览器前后台切换或真实设备。四路报告也不能代替单路 8 小时报告。

### A07 实测缺口：慢 TCP 对端会收到 seek 前的内核积压

`tools/check-slow-tcp-route.py` 使用两个真实回环 TCP 接收器，对其中一个分别停止读取 1 秒、5 秒，中途发起 seek。恢复读取前没有接触慢连接；seek 前用 Linux `FIONREAD` 记录彼端已经排队的字节数，恢复后只计算该字节前缀中的完整行（排除跨边界的半行）。这个计数不依赖动作值是否因同步曲线而接近上一帧，因此可区分旧 TCP 字节和 seek 后新生成的平滑帧。

```sh
python3 tools/check-slow-tcp-route.py --dotnet dotnet \
  --server path/to/frozen/server/MultiFunPlayer.Server.dll \
  --output artifacts/playback-parity/slow-tcp.json
```

2026-12-01 在冻结构建上，1 秒和 5 秒两次都复现了旧行，分别确认至少 **50、112** 条；健康目标分别持续收到 **101、501** 条，两个目标随后也都收敛到各自的新位置。虽然应用的 `failedFrames`、`supersededFrames` 和 `reconnects` 此时均为 0，TCP 对端仍读到了旧指令。结论是 **A07 的旧动作隔离未通过**；这不是应用队列容量无界的证据，也不能由已有应用队列单测抵消。测试不测设备是否实际执行了旧指令。

现有裸 TCode/TCP 流没有时间轴代号、过期时间或设备端确认。发送方无法撤回已到达接收端的命令。缩小发送缓冲和缩短写入超时只能收紧发送端积压，不能证明对端没有旧数据。若要严格兑现本条验收，需要支持丢弃失效会话／指令的接收器，定义 seek 与恢复的会话切换，并对真实目标验证；持续使用同一裸 TCP 会话的设备不能声明满足这一保证。此项不改动已冻结的八小时构建，也不把单路健康耐久重新定义为慢接收验收。

2026-12-01 原生 Linux 正式四路报告：60 秒预热、600 秒共同计量窗口，四路各收到 **60,000** 条有效 TCP 命令，均约 **100.00 Hz**；最差 p95/p99 间隔偏差 **1.0/1.3 ms**，最大间隔 **14.4 ms**。135 次路由回读一致，峰值采样 RSS **131.4 MiB**，停播稳定窗口四路各 0 条。报告 `artifacts/playback-parity/linux-four-route-20261201/full.json` 的程序集及 runner 哈希已核对；该原生 Linux 子项通过，不代表整项 A08 或 fnOS 验收通过。

### A08 子迭代：浏览器真实前后台切换、关闭与 TCP 轨迹

`tools/check-browser-playback-isolation.mjs` 启动携带 Web 静态文件的同一冻结 Linux 服务和真实 Chromium，认证后核对浏览器确实接收 `/hubs/state`。在隔离的 Xvfb 显示上用 Chromium 的新标签快捷键实际覆盖原标签，要求原标签由浏览器报告 `hidden`、状态流关闭；最后关闭整个浏览器。测试不重写 `document.hidden`，也不合成 `visibilitychange`。请使用 Xvfb，勿在正在使用的桌面运行该键盘自动化：

```sh
xvfb-run -a node tools/check-browser-playback-isolation.mjs dotnet \
  path/to/frozen/server/MultiFunPlayer.Server.dll artifacts/playback-parity/browser-isolation.json
```

除各个阶段外，连续 TCP 计量窗口包含浏览器启动、标签切换及关闭瞬间。收到的行和单调时钟时间写入配套 `*.wire.jsonl`，计量用播放请求往返包围的原点，并按固定三角夹具检验相位与轨迹，不对输出时间事后对齐。接收端短窗仅覆盖原生 Linux Chromium 与回环 TCP，不代替物理输出、Windows 浏览器或 fnOS 容器试验。

2026-12-01 在 Chrome 140 的隔离 X11 会话实测通过。前台收到状态帧，覆盖后原标签自然进入 `hidden` 且停止状态流，关闭后浏览器进程正常退出。跨启动／切换／关闭的连续窗口约 **24.87 秒、2,487 条命令**，平均 **100.00 Hz**，最大相邻接收间隔 **54.3 ms 内**，对理想夹具的最大位置偏差 **68 个 TCode 单位**（含接收调度误差）。以原始 JSONL 重新计算并核对了各窗口帧数、间隔、夹具偏差和轨迹哈希。没有将此结果用于 Windows 逐帧精度 A01，也没有将 Linux 本机浏览器通过视为 fnOS 通过。

### 部署子迭代：核验 Docker 实际运行镜像，不只校验 FPK 清单

同架构的 Linux Docker 与 fnOS 测试主机现在可分别用 `tools/check-container-image-parity.py capture` 只读提取证据；回传后用 `compare` 将独立提供的发布 digest、容器创建时的镜像引用、该 digest 在各 Docker daemon 上的解析结果和实际运行镜像 ID 交叉验证。不同 daemon、容器和平台标记是必要检查；不同架构只用同一个索引 digest 不算相同镜像。工具不回传完整 Docker inspect 环境或 auth token。运行方式见部署 README。

此核验器不是 fnOS 硬件证明，也不执行安装、升级、回滚或回环播放。一致性必须与真实隔离主机记录、FPK 生命周期结果和相关 TCP 证据一起验收。当前 Linux 工作区没有 Docker CLI 或 socket，只验证了采集失败会明确非零退出，并用测试数据验证一致、错 digest、错配置 ID、跨架构、复用 daemon 和采样中重启等判定；未将测试 JSON 作为实机产物。

### Windows 回传验收：把原版记录绑定到指定 Windows 与冻结 Linux 构建

实际回传后，优先使用 `tools/verify-windows-playback-capture.py`。用本地可信解包目录中的 `MultiFunPlayer.dll` 和原始夹具作为独立已知输入，不要用回传者附带的 DLL 或同一个回传副本代替。`--reference` 对应含 `manifest.json`、`timeline.jsonl`、`frames.csv` 的目录；`--captured-script` 是 Windows 播放并回传的文件。`sanitized-settings.json` 只包含 `singleAxis`、`axes`、`sync`，按 Windows 本次实际设置转录；输出段映射不属于 WPF 采样点，比较轴用 `minimum: 0`、`maximum: 1`、`inverted: false`、`limitEnabled: false`，脚本反向应在 `playback.scriptInvert` 中另行记录。不要把下面的参数结构当作实际 Windows 设置。

```sh
python3 tools/verify-windows-playback-capture.py \
  --reference returned/reference --captured-script returned/parity-l0.funscript \
  --known-desktop-dll known-windows-package/MultiFunPlayer.dll \
  --known-script known-windows-package/parity-l0.funscript \
  --settings returned/sanitized-settings.json \
  --frozen-server path/to/frozen/server \
  --replay tools/PlaybackReplay/bin/Release/net10.0/PlaybackReplay.dll \
  --output artifacts/playback-parity/windows-reference-verified
```

工具比较原版 CSV 与时间线中同索引的时刻、媒体位置和播放状态，检查参考 DLL、脚本、输入文件哈希及完整样本数，然后验证 replay 实际绑定的 Application/Core DLL 与指定冻结服务目录完全相同。候选文件和 manifest 校验通过后才逐帧比较；采样时钟和媒体位置要求精确一致，轴值误差门限 `1e-6`。缺失采集退出 2；采集异常、不匹配或逐帧失败退出 1。工具保存输入快照与报告供复核，但不会证明操作者提供的设置一定是 Windows 的真实设置，也不会让单轴、单脚本通过变成多轴/硬件通过。

2026-12-01 发现旧 `PlaybackReplay` 本地构建的 Application DLL 与 8 小时服务不一致；重新构建后，Application/Core 的 SHA-256 与冻结服务相同。用明确标记的仓库合成五帧验证了整条摄取、重放、核对和输出路径；合成结果不作为 Windows 原版证据。

### A05 子迭代：Linux Internal HTTP seek 到 TCP 响应起点

`tools/check-routed-seek-latency.py` 在冻结 Linux 构建上，以两段不同的 L0 恒值运行同一手工路由，每次通过 HTTP 在两段间交替 seek。每次确认原始平台位置稳定、HTTP 确认新位置、真实 TCP 命令首次沿正确方向偏离至少两个整数单位、最后收敛到目标区段。独立 5% 全局时钟哨兵、首尾路由回读与输出计数用于排除绕过路由或连接变更。 seek 后保持 4.5 秒供默认同步完成，报告不把收敛耗时当成首次响应。

```sh
python3 tools/check-routed-seek-latency.py --dotnet dotnet \
  --server path/to/frozen/server/MultiFunPlayer.Server.dll \
  --output artifacts/playback-parity/seek-latency.json
```

以同一 Linux 进程的单调时钟记录发送 HTTP 请求前、收到 HTTP 确认、收到首条可辨别 TCP 命令的时间。用**请求开始**到**首次变化**做上界，包含 HTTP 客户端、本机收发和同步曲线跨越整数门槛的额外时间，不依赖两个独立系统时钟同步；不把 HTTP 确认之后的差作为主要门槛。默认要求 30 次有效交替 seek、100 Hz 下最近秩 p95 不超过 `2 × 10 + 20 = 40 ms`。范围仅为原生 Linux 的显式 Internal seek，不覆盖外部媒体事件、真实播放器轮询、短跳转路由状态或接收设备动作。

2026-12-01 的正式实测完成 30/30 次，首次变化实测上界 p50 **8.57 ms**、p95 **11.48 ms**、最大 **12.42 ms**；全部达到各自新恒值，输出异常计数均为 0。按报告中的 30 条单次记录重新核对方向、时间差和最近秩 p95，并核对冻结程序集及测试工具哈希。原生 Linux 显式 Internal seek 的 A05 子项通过；A05 的外部事件和设备范围未验收。

### A03 子迭代：原版 TCode 编码源码与冻结版逐字节比较

`tools/check-tcode-format-parity.py` 用 `git show` 提取固定参考 `daf8e3aa` 的 WPF `DeviceAxis.cs` 原文件（不改格式化源码）并在 Linux 上独立编译，只用薄配置类型替代 WPF 元数据和设置存储。对照端加载冻结的 Application/Core/Infrastructure DLL 并验证副本哈希。测试按固定轴顺序使用有效归一化输入，覆盖边界、舍入、10 ms 及抖动的 interval、去掉 interval、目标行程映射、禁用轴、空格和换行。报告保存双方实际字符串及哈希。

```sh
python3 tools/check-tcode-format-parity.py --dotnet dotnet \
  --frozen path/to/frozen/server --output artifacts/playback-parity/tcode-format.json
```

2026-12-01，原版 TCode-0.3 的 **4 位固定格式 264/264 逐字节一致**；原版 TCode-0.2 的 **3 位格式 264/264 不一致**。冻结 Linux 默认初始化 4 位设备配置，当前格式化器即便传入 `OutputPrecision=3`，已知轴仍走采用全局 4 位精度的 `DeviceAxis` 分支。例：原版全行程 `L0999I10`，冻结版 `L09999I10`。因此工具整体返回 1，不能把 TCode-0.2 标为兼容。后续需要明确的设备／目标精度模型及迁移，再跑旧配置、固定输出、按变化发送与轮询对照；不要仅靠改格式化参数默认值，也不要改动正在跑的冻结进程。

本项是在 Linux 上调用原版纯格式化源码的对照，不是 Windows 实机运行，也不验证 WPF 固定循环调度、只发送变化值、轮询模式、端到端轴值或物理设备。

#### 精度修复候选：每个目标独立覆盖，不改旧配置的默认值

较新的候选构建引入可空的 `tcodeOutputPrecision`（API）／**Position digits**（Web 输出目标表单）。与设备确认后可显式设为 `3`（TCode-0.2）或 `4`（TCode-0.3）；允许区间 1–8，仅限 TCP、UDP、WebSocket、Serial、File。留空或传 `null` 保持原有设备配置（便携服务已知轴默认 4 位），不会把现有目标静默切成 3 位。已知轴显式设置才改用所选的原版数值格式。桌面迁移清单只记录 `selectedDeviceOutputPrecision` 建议值，不自动改写或连接现有输出；旧设备配置应核对该值再手工核准目标。

新候选的 528 条原版源码字节对照全部通过。原生 Linux 实际回环 TCP 分别核对了无覆盖、显式 3 位、显式 4 位，并验证切换 `MFP_PLATFORM=fnos` 的进程输出相同；这只是平台标记模拟。单路 100 Hz 变值短测通过，原冻结 8 小时仍继续。新候选单独启动 8 小时计量，自动另写 `audit.json`，不复用旧进程时长或结论。Windows/设备实机、按变化发送、轮询及 A07 慢 TCP 缺口仍不能由本次修复标为通过。

### D17 子迭代：两个不同速率的外部媒体时钟与同源双目标

`tools/check-independent-media-routes.py` 在原生 Linux 上启动两个独立 HTTP Jellyfin 协议夹具，模拟各自的单调媒体时钟。两端均返回不应被选中的干扰会话，服务通过正式的 HTTP 适配器选设备、轮询、控制。A（1.25×）路由到两个 TCP 目标，B（0.5×）到另一个，脚本的轨迹方向与范围均不同。分别给 A、B 发 seek 期间，核对另一来源的真实 TCP 输出在整个过渡期贴合自己的独立期望轨迹。被跳转的来源则在默认同步后的窗口核对；不删除或改写原始轨迹，报告保留计量窗口和用于复算的时钟锚点。每个目标持续约 100 Hz，避免因双目标绑定重复发布。

```sh
python3 tools/check-independent-media-routes.py --dotnet dotnet \
  --server path/to/frozen/server/MultiFunPlayer.Server.dll \
  --output artifacts/playback-parity/independent-media.json
```

2026-12-01 在精度修复候选中通过：两处模拟会话分别收到且只收到 45 s 和 55 s 的 seek；三个目标在各个适用窗口内均维持约 100 Hz，独立公式最大偏差 1 个 TCode 单位，失败、合并、过时丢弃和重连计数都为 0。已从配套 JSONL 独立复算各窗口并核对构建哈希。此项不代替真实 Jellyfin 实机、每源独立运行的单路对照、100 次配对／断开／列举压测或 NAS/硬件验收。

#### D17 生命周期：精确和模糊匹配各 100 轮

`tools/check-route-lifecycle.py` 在同一候选上保持两个文件名不同的媒体源与各自 TCP 目标。先证明模糊样例在 `exact` 模式下不匹配，然后重复源连接、自动匹配、目标连接、核对实际 L0、目标断开并见到 TCP EOF、源断开并确认脚本解绑；整个过程中额外并发列举路由、输出和媒体源。每个 API 请求独立记录单调耗时，限制 3 秒；没有把连接轮数改成只读请求数。

```sh
python3 tools/check-route-lifecycle.py --dotnet dotnet \
  --server path/to/frozen/server/MultiFunPlayer.Server.dll \
  --output artifacts/playback-parity/route-lifecycle.json
```

2026-12-01，精确和模糊各 **100/100** 轮完成，**200** 个 TCP 会话均确认正确输出与断开，**1,061** 个主流程请求与 **1,332** 个并发列举请求均在门槛内，最慢一次 **49.22 ms**。报告和对应程序集已独立复核。范围是原生 Linux、HTTP 模拟媒体、TCP 软件回环；不替代真实媒体服务器、各源单路独立复跑或 NAS 实机测试。

### D02/D11 子迭代：同一 100 Hz 引擎下的 20/50/100 Hz TCP 目标

耐久 runner 支持 `--engine-tick-hz` 与 `--update-rate-hz` 独立设置，并核对引擎能力和目标 API 回读。现在 TCP 观测窗口有明确起止，并独立统计 TCode `I` 字段；收包频率不能证明编码里宣告的时间参数正确。复现示例：

```sh
python3 tools/run-portable-soak.py --server path/to/frozen/server/MultiFunPlayer.Server.dll \
  --protocol tcp --routed --engine-tick-hz 100 --update-rate-hz 20 \
  --warmup-seconds 10 --duration-seconds 60 --min-duration-seconds 60 \
  --require-tcp-timing --output artifacts/playback-parity/rate-20.json
```

2026-12-01 在精度候选的同一冻结程序集上，20/50/100 Hz 目标于各自严格 60 秒收线窗口收到 1,200/3,000/6,000 帧，实际频率约 20/50/100 Hz，帧间隔偏差 p95 为 0.9/0.8/0.9 ms。**D02 原生 Linux TCP 速率子项通过。** 但三种目标的 `I` 字段中位数均为 10 ms，而发送周期应分别是约 50/20/10 ms。降采样保留了引擎步长，不是原版目标循环的经过时间，**D11 的 20/50 Hz 固定模式时间字段未通过**。这不表明已测得物理设备上的运动偏差；需另修复目标时钟到编码的传递并对比原版/设备。

实际运行中的两个八小时 runner 都早于窗口上限修正，冻结不变；它们的 TCP 汇总可能包含正常关停尾部。最终独立审计会从帧数与频率反算第一帧到最后一帧的观测跨度，并声明尾部策略；不会把长试验的帧数标成恰好截到八小时时点。本次 60 秒数据已采用严格终点，不混入关停期。

#### 降采样修复候选：目标单调时钟，而不是媒体位置或引擎步长

低于源帧率的固定模式现在用目标自己的单调时间计算采样相位。播放速度、暂停中保持同一位置、外部媒体时钟误差不会改变目标输出频率。已接受命令之间的实际调度时间用于 `I` 字段；只做原版取整，不强行把抖动抹成目标整数周期。错过多个周期时跳过而不补发；显式时间轴边界及长空档重新定相，边界使用名义周期。同速率目标保留来源已有时间字段；手动姿势仍立即发布并保留显式请求的持续时间。此处的实际调度时间是应用接受相邻目标命令的时间，不宣称等于网络到达或设备执行时间。

在独立的新候选上，20/50/100 Hz 三个 30 秒回环窗口均符合目标速率，`I` 字段中位数分别 **50/21/10 ms**（50 Hz 实际发送约 20 ms，`I` 依原版 `floor(elapsed+0.75)` 取整）；各组至少 99% 在名义周期 ±2 ms。复测 1.25×、0.5× 的两条 HTTP 模拟媒体源和三条 20 Hz TCP 目标，收到 **19.94–20.00 Hz**，与独立位置期望偏差至多 1 个 TCode 单位，交替 seek 不影响另一来源。528 条固定格式原版源码对照仍通过。固定输入格式测试与目标调度测试分开，不能替代轮询模式、物理设备、旧帧内核缓冲或 Windows 实机。

该候选独立开始第三次 8 小时测试，使用有结束界限的 TCP 窗口；旧两次继续、各自保留报告，不能把它们的时长累加为修复候选证据。原版协议无时间轴过期标记的 A07 缺口仍存在。

### D01/D04 子迭代：四种原版插值源码、区段边界与偏移/缩放/反向

`tools/check-playback-math-parity.py` 从 `daf8e3aa` 原样提取并编译 `Keyframe.cs`、`KeyframeCollection.cs`、`MathUtils.cs`，只补未调用的 WPF Point 类型与相同索引保护；便携候选加载冻结的 Core/Application DLL。逐模式检验两点、水平段、不均匀时间、陡角和乱序重复时刻等夹具，每段 65 个位置（含端点）。另外在真实 `RoutePlaybackSession` 中，组合全局/轴 `-250/0/+250 ms`、缩放 `0/1/1.5`、脚本反向；对照原版插值、WPF 脚本变换与无回中/同步/动作源条件下的最后值保留逻辑。最后一个关键帧没有有效插值区段，原版 raw 缺失但最终位置保留；不是强制输出空值。首轮参考公式错误地假设清空，已按 `ScriptViewModel.CalculateFinalValue` 的 `LastValue` 起点纠正，未修改产品或阈值。

```sh
python3 tools/check-playback-math-parity.py --frozen path/to/frozen/server \
  --output artifacts/playback-parity/interpolation.json
python3 tools/check-interpolation-config.py --server path/to/frozen/server/MultiFunPlayer.Server.dll \
  --output artifacts/playback-parity/interpolation-config.json
```

2026-12-01，**3,900** 条直接插值记录和 **119,496** 条路由数学记录全部一致，原始及最终轴值最大绝对误差为 0。原始记录、参考 Git 源和冻结程序集已独立复核。实际 Linux HTTP 进程确认全新配置默认 PCHIP、schema 1 中明确设置的 Linear 保留、四种选择经 API 写入 schema 3 并在服务重启后保持。报告范围是原版源码及显式条件下的数学对照和 Linux API，不是 Windows 采样、全状态轨迹、机械范围映射/运动控制或 fnOS 实机对照。

### D08 子迭代：多轴组装、切换、替换与链接优先级的实测矩阵

`tools/check-script-axis-assembly.py` 使用冻结节奏候选、真实 Linux HTTP API 和 TCP 回环。恒值脚本让轴和值可以独立核对，切换或覆盖用例在默认同步结束后才判定。以原版 `LocalScriptRepository` 先选择多轴脚本、`TryAdd` 防覆盖和 `ScriptViewModel` 的链接优先、防循环及更换媒体清理为参考。合成脚本和每项实测轴值保存在报告中。

```sh
python3 tools/check-script-axis-assembly.py --server path/to/frozen/server/MultiFunPlayer.Server.dll \
  --output artifacts/playback-parity/script-axes.json
```

2026-12-01，9 项中 4 项通过：单文件多轴、单轴主脚本加分轴文件、普通链接填补缺失轨道、非优先链接不覆盖已有轨道。**5 项未通过**：

- 同一路由切换成只含 L0 的脚本后，原有 R2 仍随 TCP 发出；这次试验切换的是路由脚本，不是假定已测外部媒体事件。
- 分轴文件已由 API 成功覆盖并可读回新内容，活动基础脚本仍输出旧 R1；缓存以选中脚本 ID 为键，但上传只使被写文件的 ID 失效。
- 选中的多轴文件中 R2 为 73%，便携端被同名分轴文件覆写成 43%，且多发了 R1。原版的已匹配多轴组不会被同名分轴补入或覆写。
- `linkHasPriority` 没有被配置 DTO 接受并读回，因此 L0 不会覆盖 R2 的本地轨道。
- API 接受并保存 L1→L2→L1；求值器的 visited 集合可避免无限递归，但不算配置时拒绝错误图。

此轮只补验收工具，不改冻结程序集。应在一次连贯的候选修复中区分脚本组依赖失效、原版组装优先级、切换时清理消失轴，以及 API/Web 的链接图事务校验，然后重跑同一矩阵。另用该冻结构建复跑 A07，停读 1 秒和 5 秒后分别仍收到了至少 **50、116** 条 seek 前就进入对端内核的旧命令；未通过结论仍适用最新候选，而不是只依赖更早构建。

#### D08 修复候选：组装优先级、替换与链接配置

同目录同主名的脚本组成一个逻辑组。显式多轴文件优先，保留其缺失轨道不被分轴文件填入或覆写；只有全组是单轴文件时才按原版设备别名补齐。经上传 API 替换任何组成员时，使同组缓存和失败退避一并失效，不清掉无关组。路由重新选轨时重置区段索引，消失的轨道清除旧轴状态；同一轨道到达脚本末尾仍保留最后有效值。此失效覆盖应用 API 上传，不宣称已检测所有外部文件修改。

API 与 Web 支持 `linkAxis`、`linkHasPriority`。不传 `linkAxis` 保留已配置值，空字符串清除；未知或循环链接在单轴修改与整组替换时均拒绝，且不写盘。启动读取早期包遗留的非法图时，仅清理错误链接并记录警告，保留其他轴校准。Web 提供选择目标及优先选项。

2026-12-01 修复候选重跑完全相同的 Linux HTTP/TCP 矩阵，**9/9 项通过**，并复跑 **123,396 条**原版插值/路由数学向量、原生 100 Hz 回环及 fnOS 标记模拟。新产品程序集另启 8 小时有界 TCP 试验；早三个冻结均独立保留。D08 结果限于合成脚本、本机 API 和 TCP，不能替代真实 Windows 逐帧、远端媒体事件、fnOS、ZIP/目录多根完整兼容或物理设备。A07 的对端 TCP 缓冲问题未由本改动处理。

#### D17 单源独立基线与双源实测对照

`check-independent-media-routes.py --only-source a`／`--only-source b` 各自只启动一套 HTTP 媒体时钟和一个 TCP 目标；不传参数运行 A、B 双源，保留 A 的同源双目标。一组三进程使用相同冻结程序集、同样的初始位置、播放速率及各自的 seek 请求。`tools/compare-single-and-dual-media.py` 校验两类拓扑和原始线收记录校验和，在各源初始锚点或模拟服务实际收到对应 seek 的时刻建立输入相对时间。按已定义的时间窗取重叠部分，逐样本取最近收线记录，不拟合平移，不平滑，不把二端 TCP 叫作同序号逐帧。校验覆盖每个来源 seek 前和同步后的稳态；双路报告另保留对方 seek 时本路轨迹核对。

2026-12-01 在 D08 修复冻结候选上，6 组窗口共 **1,791 个样本配对**，最大配对时间差 **6.12 ms 以内**、位置差 **1 个 TCode 单位**，均在明确门槛 12 ms／3 单位内。同一源分发到两个目标均通过。范围仍为原生 Linux、HTTP Jellyfin 协议夹具和真实 TCP 回环，不是实际 Jellyfin 媒体服务器、Windows A01 数值误差、fnOS 容器或设备动作通过。

### D12 子迭代：重叠根、中文路径、同名文件、归档及读取失败

`tools/check-script-library-parity.py` 对冻结候选启动隔离 Linux HTTP 服务器。先在父目录和其授权子目录各加一个脚本根，放置 93 个真实临时 Funscript 文件（中文和空格）；交换根顺序后重启，核对去重及 ID；然后用旧相对路径与当前短 ID 加载同一文件并 seek，确认实际轴值一致。另增加独立的第三根并制造同名不同内容，试测安全的普通 ZIP 夹具、坏 JSON 与权限不可读文件。不访问生产脚本目录。

```sh
python3 tools/check-script-library-parity.py --server path/to/frozen/server/MultiFunPlayer.Server.dll \
  --output artifacts/playback-parity/script-catalog.json
```

2026-12-01，重叠目录正确列出 **93 个互异 ID**，反转父/子根顺序并重启仍一致；新旧 ID 均加载同一中文脚本并得到 L0=0.47，坏 Funscript 返回 HTTP 400。D12 整体仍未通过：彼此不重叠的两个目录里的同名脚本各应可辨别，但列表暴露两个完全相同的 ID，二者加载都落到第一根的 21% 而不是独立读取第二根的 79%；ZIP 内脚本没有被枚举，通过归档名加载返回 404；无读权限的普通脚本导致 500，而不是可处理的权限错误。CSV 也没有出现在当前 catalog，单独记为格式支持缺口，不当作桌面本地 Funscript 仓库对 CSV 的功能承诺。该回合未改变产品或冻结试验。

#### D12 修复候选：稳定 ID、只读 ZIP 和可读错误

不重叠的根中若存在同一个相对名，旧裸 ID 继续按已配置的根顺序解析；冲突的其他文件以 `@root/<根路径摘要>/...` 唯一寻址，无需重编号。显式分根 ID 在调整根顺序后仍指向同一根；移动根的实际配置路径需要重新绑定。重叠父子根仍按实际文件去重，保留已能解析的旧路径。运行时分轴按解析后的真实目录或同一归档内部目录组装，避免跨根串脚本。含 `/` 的列表 ID 可用 `GET /api/v1/script-content?id=…` 读取，或者在 `POST /api/v1/scripts/load` 的 JSON 中传递。

ZIP 中 `.funscript` 成员以带归档源身份的 ID 枚举和只读加载，不解压到磁盘，不接受通过成员 ID 写入，限制归档大小、成员数和单脚本读取大小。权限错误映射为 HTTP 403，其他读取异常用结构化 422，找不到仍为 404。当前仍未支持按 catalog ID 直接加载 CSV，也未覆盖桌面全部 ZIP 优先级或所有根／平台文件系统语义。

2026-12-01 在最终 D12 候选重跑原矩阵，**6/6** 通过，三份分根和归档结果也用查询式读取 API 验证。D08 的 **9/9**、100 Hz 单路短测和本机的 fnOS 标记模拟也通过；这不是实际 NAS 或 Docker。变更了 Server DLL，单独冻结并开始新 8 小时采样，不继承不同构建时长。

### D13 子迭代：整片循环控制的 100 次复测

`tools/check-media-loop.py` 用真实 Linux HTTP 适配器连接一个独立 Jellyfin 协议夹具，记录每次真正到达模拟媒体服务的 seek，另用回环 TCP 证明路由仍有实际输出。测的是**整片循环控制**，不是桌面片段编辑、设备机械跳转或循环中同步轨迹。候选当前在总长减 0.35 秒处触发；对 1.4 秒、2× 的夹具，101 条指令形成 **100 个完整周期**，间隔 **528.3–533.7 ms**，每次均在预期末段发出并请求回到 0。关闭循环后仍收到 201 个输出帧，但没有额外 seek。指令、周期与构建/工具哈希已独立复核。

同一构建的 0.8 秒外部媒体只触发一次 seek，不再重新启动循环；当前重新武装条件是 `position < max(0, duration - 1s)`，小于等于 1 秒时可用正位置永远进不去。Internal 上同样通过 API 保存 `loopEnabled=true`，实际无回绕，最终 `Completed` 于 0.8 秒；实现只处理含外部媒体状态的控制路径。因此 **D13 整体未通过**，两项实测子场景失败，不能用长外部媒体的 100 个周期覆盖。章节、书签、内部/外部片段循环、真实播放器及硬件也没有在此用例中验收。

```sh
python3 tools/check-media-loop.py --server path/to/frozen/server/MultiFunPlayer.Server.dll \
  --output artifacts/playback-parity/media-loop.json
```

#### D13 修复候选：短外部媒体和共享 Internal 整片循环

外部循环的提前量不超过片长的一半，并用正且低于触发点的迟滞区重新武装，因此短片 seek 回低位也能进入下一轮。Internal 的循环在共享引擎时钟自然到达末尾时执行，保留多出的单调时间（取模），避免每轮累计一个 tick 的长度误差；递增 seek revision 并通知输出时间轴边界。只有已连接 Internal 输入绑定已连接输出且明确启用时才开启；多个 Internal 路由仍共用时钟，任一符合条件的循环绑定会影响该时钟。主动暂停、停止和没有启用循环的 `Completed` 不自动重启。

2026-12-01 在新候选上，1.4 秒和 0.8 秒的模拟外部媒体各复跑 **100 个完整周期**；0.8 秒夹具，2× 下实际周期约 **229–232 ms**。Internal TCP 实测观察到 3 次回绕，关闭后在 0.8 秒正常完成；虚拟时钟另外验证 100 个带 overshoot 的无漂移回绕和暂停/停止优先。此处通过的是整片循环；桌面片段循环、章节/书签、真实播放器、机械轴和 A07 TCP 缓冲仍不由此验收。候选单独冻结并使用新的有界 TCP 8 小时计量。

### 用户单轴脚本：确定性数值对照与两种 Linux 部署标记的实际收线

同一份用户文件有 **893** 个严格递增动作点、没有附加 `axes`，使用标准 L0 映射。`tools/check-virtual-funscript.py` 从同一原始字节生成 10 ms 网格和每个动作前／中／后 1 ms 的固定时间线，使用与最新冻结 Server 字节相同的 Application/Core DLL 重放；独立用分段线性公式核对原始与最终值，完整保留首尾。它是确定性 Linux 样本，不是 Windows 同一段播放事件。`tools/check-live-funscript.py` 用同文件、显式 Linear 和独立全局时钟哨兵创建手工 `Internal → TCP` 路由，分别在 Linux 无标记与 `--fnos-profile` 下、各运行完整脚本；保留全程原始接收记录。对中间线性区域仅用预声明的接收时标包络，不把启动 4 秒同步误作瞬时线性输出；头部另验未提前发命令、尾部另验保留最后位置，不拟合时间位移。两个真实 Server 进程都在同一 Linux 主机；fnOS 标记不等价于 NAS 实机或同 digest 容器部署。

```sh
python3 tools/check-virtual-funscript.py --script path/to/fixture.funscript \
  --frozen-server path/to/frozen/server --replay path/to/PlaybackReplay.dll \
  --output artifacts/playback-parity/fixture-virtual
python3 tools/check-live-funscript.py --script path/to/fixture.funscript \
  --server path/to/frozen/server/MultiFunPlayer.Server.dll \
  --output artifacts/playback-parity/fixture-linux.json
# 独立跑第二遍，附加 --fnos-profile 并保存到另一个路径。
```

2026-12-01，确定性对照 **20,137 个时刻**，最大轴值绝对误差小于 `1e-13`、无失配。两种平台标记各实时收 **16,896** 帧，预声明的可比线性窗口各 **16,317** 帧，全部落在接收包络内，头部零提前命令，尾部各 142 帧均保持同一个值。两个报告的脚本与冻结程序集哈希和原始线收文件已独立核对。没有对两条异步 TCP 流宣称逐个收线时间与字节严格相等，也没有取得独立 Windows 参考输出。

### 冻结候选：Linux 发布归档与 fnOS 开发包

2026-12-01，Linux self-contained x64/arm64 归档和 fnOS x86/arm FPK 各自通过 SHA-256 校验。把 **x64 归档**重新解压到临时目录，以其自带 apphost 在 Linux 实机运行，不使用 SDK 启动应用，也不复用生产配置；`tools/run-target-acceptance.py` 对健康、SPA、鉴权与脱敏、脚本上传/加载、seek/播放/停止等 HTTP 行为的 **15/15** 项通过，服务正常退出。ARM64 则仅交叉发布，并确认 apphost 和 CoreCLR 都是 AArch64 ELF，未运行。

两个 Linux 归档的 Core/Application/Infrastructure DLL 与 13:15:38（EST）冻结耐久服务逐字节一致。Server DLL 的 SHA-256 不同，但按托管元数据 token 核对各自的 **2,268 个方法定义**，比较名称、签名及完整方法体，未发现差异；这不等于整个归档或装载行为相同。两个归档的 `index.html` 及其入口 JS/CSS 也与冻结服务文件一致；发布目录另有预压缩形式，耐久副本仍留有不被入口引用的旧资产，整个 `wwwroot` 目录不能宣称字节一致。

两个 fnOS 开发包的内部 `app.tgz` 字节一致，外部 manifest 则各自声明目标架构。内部是 Compose/UI/权限配置，仍引用 `${MFP_IMAGE:-multifunplayer:local}`，没有嵌入产品容器镜像，也没有钉住镜像 digest；包校验不等于在 NAS 安装、运行或通过升级回滚。验收文件位于 `artifacts/deployment/loop-freeze-20261201/`（HTTP 报告 `linux-x64-archive-acceptance.json`，归档与冻结关联 `package-provenance.json`、`linux-*-dll-hashes.json` 和 `linux-*-Server-methods.json`）。归档 HTTP 短测与单路 8 小时计量是不同试验，不合并时长。

### 最终冻结候选：原生 Linux 升级回滚与 A07 复测

`tools/run-portable-upgrade.py --baseline-server <D12 Server.dll> --server <D13 Server.dll> --rollback-server <D12 Server.dll>` 在本机启动四个独立进程，使用同一组临时数据根。D12 写入测试脚本、L0 反转设置和运行日志后正常关闭；D13 启动后被强制终止，再启动 D13，最后回滚到原 D12。升级后和回滚后都看到同一脚本、L0 反转、日志文件及四个目录；两构建的 Server 哈希不同，已分别与冻结目录核对。该检查验证 Linux 原生进程切换和基础读回，不验证 fnOS 镜像、包生命周期、密钥材料解密、日志逐字节留存或写入过程中断的原子性。证据为 `artifacts/deployment/loop-freeze-20261201/linux-native-upgrade-rehearsal.json`。

同一个 D13 耐久冻结构建另启两个短测进程，重跑 `tools/check-slow-tcp-route.py`。1 秒、5 秒接收停读时，seek 前分别已有 491、1,098 个字节进入慢目标的接收队列；恢复读取后至少交付 **50、112** 条可确定为 seek 前的完整旧行。独立健康路由期间仍收到 **101、501** 帧，两路最终也到达各自目标位置，但 **A07 旧帧隔离仍失败**。报告 `artifacts/playback-parity/media-loop-candidate-20261201/slow-tcp-final-freeze.json` 记录四个 DLL 哈希；此处观察的是软件 TCP 对端收到的旧命令，不是设备实际执行。保持原耐久进程与验收门槛不变。

### D07：原版限速与智能限制器逐帧对照

`tools/check-playback-limits-parity.py` 从固定参考 `daf8e3aa` 提取原版 `ScriptViewModel` 中两个限制函数，并直接编译原 `MathUtils`、`WpfInterpolation`；只有 WPF `Point` 和所需状态用小型夹具代替。以禁用同步、回中、动作源的真实冻结 `RoutePlaybackSession` 供相同的陡变双轴脚本，核对原始脚本值、归一化输出和值/速度两类状态。夹具覆盖两个依赖方向、无输入／缺失／恒定／变化、两种智能模式、默认／自定义曲线及 1–200 ms 时步。原版所有轴的 `EndUpdate` 晚于同 tick 的所有限幅计算，故对照端给智能限制函数喂**上一帧提交**的依赖轴值。自定义曲线用例保留原版自定义输入；冻结便携候选没有对应的曲线配置，只能用其固定默认曲线，此场景明确核对功能缺失，不主张两端可配置同一曲线。

```sh
python3 tools/check-playback-limits-parity.py --frozen path/to/frozen/server \
  --output artifacts/playback-parity/limits-source-compare.json
```

2026-12-01，以 13:15:38（美东）冻结版运行 **576 帧**：开启普通限速时未超过 1.25 单位/秒；无依赖的普通限速子组 **96 帧**数值及状态均一致。但 **D07 整体未通过**：有 **207 帧**数值超出 `1e-6`、**64 帧**智能限制状态不一致、**24 帧**普通限速状态不一致（计数可能重叠），最大轴值差 **0.763699**。冻结端在排序靠后的轴处理智能限制时读取先处理轴的**本帧值**，而原版使用上一帧；例如 R0 依赖 L0，原版读 0.25 不限、便携端读 0.26 已限。非默认曲线则是独立配置缺口。后续产品修复需要同时使依赖读数不受轴处理顺序影响，并将编辑后的点阵连贯地接入持久化、API 和求值，按同一矩阵回归。结果是 Linux 上的原版函数源码对照，非 Windows WPF 实机录制，也未改变正在计量的构建。证据位于 `artifacts/playback-parity/media-loop-candidate-20261201/limits-source-compare.json` 及配套原始向量。

#### D07 修复候选：同一帧快照规则与自定义曲线

共享求值器在处理任何当帧输出前保存各轴上一帧的已提交值，智能限制读取该快照。缺失源不参与限幅；`Value` 和 `Speed` 都按原版曲线分段线性计算，普通速度限制继续在最后执行。Linux / fnOS 的同一个 `device-axes` API 和配置文件保存 `smartLimitInputAxis`、`smartLimitMode`、`smartLimitTarget`、`smartLimitPoints`，Web 的轴表可编辑。同一 API 更新中省略或传 `null` 保留已有值；从未设置曲线时使用 `(25,100),(90,0)`，空曲线禁用，输入轴传空字符串解除绑定。曲线接受最多 64 个非降序点，坐标单位为 0–100%；目标位置为 0–1。桌面配置导入仍只提示手动重录，不声称已自动导入曲线。

在 `d07-candidate-20261201-UeTTXT` 上复跑上述 **576 帧**：数值、智能限制及普通限速状态均零失配，最大差为 `5.56e-17` 以内，且未超过测试所设的归一化速度阈值。Linux API 测试核对保存、重启、非法配置及清空；当前 16 秒软件 TCP 回环收到 1,600 帧，Linux 标记／fnOS 标记模拟的固定命令字节一致。该短测与标记检查不代表真实 NAS，不代表设备机械输出，也不覆盖 A07。已另启 `linux-smart-limit-route-tcp-8h-20261201-134523-L3CxQE`，计时不从 D13 或其他运行继承。

补充端到端验证：`tools/check-smart-limit-platforms.py --server <D07 冻结 Server.dll> --output <report.json>` 在同一台 Linux 上分别以原生标记与 fnOS 标记启动、配置并重启应用。两次都从持久化数据恢复 R0 曲线；在手工 `Internal → TCP` 路由和独立 5% 时钟守卫下，等默认的 4 秒启动同步结束后取固定窗口。L0 原始 50%、机械校准后 20%；R0 原始 80%、目标 20%，自定义曲线在 L0 原始 50% 处给 50% 因子，因此四位线收为 L0=2000、R0=5000。改写为显式空曲线后 R0=7999，证明解除智能限幅，且依赖取的是原始轴值而非校准后值。两个标记各有两个 27 帧窗口、全部符合预期。较早在启动同步中取样并不符合稳态预期，已保留原失败记录；此报告只验已声明的同步后稳态，不声称同步过程也已验收。它不替代 fnOS NAS 实机或设备验证。

D07 的 Linux 发布归档也已重新生成，不把 D13 包验收继承过来。x64、ARM64 的归档 SHA-256 均校验通过；两者的 Core/Application/Infrastructure 和 Web 入口资源与 D07 耐久冻结版逐字节一致，Server DLL 的文件哈希不同但 **2,293** 个托管方法的名称、签名和方法体均一致。x64 从归档独立解压并用自身 apphost 运行，HTTP 验收 **15/15**，进程正常退出；ARM64 仅核对交叉构建和二进制架构。产物证据见 `artifacts/deployment/d07-freeze-20261201/`。本轮没有可验证的同 digest fnOS 镜像或 NAS，不能把旧开发 FPK 或 Linux 标记模拟作为 D07 的 fnOS 部署通过证据。

### D05：固定版同步公式与开关事件矩阵

`tools/check-playback-sync-parity.py --frozen <D07 冻结 server 目录> --output <report.json>` 提取 `daf8e3aa` 的 `UpdateSync`、`GetSyncProgress` 并直接编译原 `MathUtils`。夹具以独立事件和 1 ms 虚拟时钟喂桌面公式及实际 `RoutePlaybackSession`，先逐帧验证两者的脚本输入，再比较归一化输出、缺失值及同步标志。覆盖进入脚本、退出脚本、播放/暂停反转、两次小于自动推断阈值的显式 seek、以及脚本资源替换；每种情况分别切换同步开关和 0／35 ms／4 秒时长。桌面资源替换的开关语义来自原 `SetScript`，不是 Linux 代码的镜像。独立媒体资源换片、回中交互、真实 WPF 事件及 TCP 队列不是本夹具的验收范围。

结果为 **123,060 帧、30 组，28 组通过**。唯一两组差异是桌面明确关闭脚本资源切换同步且时长非零：原版立刻从 0.2 切到 0.8，但冻结便携端的 `NotifyScriptChanged()` 无条件启动混合，首帧只到 0.2005859375。两个用例共 **1,880 帧**超过 `1e-6`、**4,034 帧**同步标志不一致（允许重叠），最大值差 **0.5994140625**。D05 仍不能判为通过；修复应独立表示资源切换开关，关闭时只跳过数值混合，不取消路由时间线边界或旧帧失效处理。另需针对媒体换片与回中补用例。证据在 `artifacts/playback-parity/d07-candidate-20261201-UeTTXT/sync-source-compare.json` 和配套向量；未修改此次冻结的产品。

同一 D07 冻结版也复跑 A07 软件 TCP：停读 1 秒／5 秒后分别收到至少 **50／108** 条 seek 前入接收队列的完整行；健康目标分别仍收 **101／501** 帧。仍为 A07 不通过，见候选目录的 `slow-tcp-d07-freeze.json`；这不是实物机械动作记录。另重新构建 Windows 采集摄取用的 Linux `PlaybackReplay`，Core/Application 与 D07 冻结版逐字节一致，人工五帧只用于核验摄取链路可以运行（`synthetic-intake-NOT-WINDOWS/verification.json`），未收到实际 Windows 回传。

#### D05 修复候选：路由可关闭脚本 ID 切换时的同步

便携 `PlaybackSyncOptions` 增加 `SyncOnScriptResourceChanged`，默认为启用；路由识别脚本 ID 变化时，仍无条件标记 `StartsNewTimeline`，此开关只控制是否启动数值混合。Linux/fnOS 共用的路由 API 和 Web 非全局路由界面可设置 `syncOnScriptResourceChanged`；省略字段维持旧默认及旧响应结构。设置保存到 `runtime-routes.json`，按运行中的路由读取，不重建会话或清空同路由其他选项。全局脚本路径、独立媒体资源变化、同 ID 内容编辑的触发语义及回中交互未由此改动验收。

2026-12-01，在 `d05-candidate-20261201-HGjBB8` 上复跑 D05：**123,060 帧、30/30 组**无数值或同步标志失配。用 `tools/check-script-switch-sync.py` 在同一活动的 `Internal → TCP` 上切换脚本：显式关闭时，接收队列留有一个旧的 2000，之后直接到 7999；省略字段则从 7993 开始逐步回到低位，没有关闭同步。这项用例允许切换前已在对端的旧行，不能拿来证明 A07。D07 576 帧源码对照和 12 秒 Linux 100 Hz 回环也通过。该构建于 14:08:30 美东独立冻结，无旧冻结时长可继承；此前运行保持原状。

### D06：固定版自动回中与恢复播放

`tools/check-playback-sync-parity.py --auto-home --frozen <D05 冻结 server 目录> --output <report.json>` 复用固定参考 `daf8e3aa` 的 `CheckIfAutoHomeAllowed`、`ResetAutoHome`、`UpdateAutoHome`、`UpdateSync` 与 `GetSyncProgress`，并用虚拟时钟配合同一原始脚本数值送给实际 `RoutePlaybackSession`。L0 默认回中是 5 秒延迟、3 秒归中至 0.5；V0 默认无延迟、1 秒归到 0；另测零时长、仅延迟、禁用、脚本内开关和回中/同步交互。脚本末尾用原版默认的结束同步分支，该分支把索引设成 `AfterScript`。首个建模版本关闭该分支却仍假设终点已退出脚本，属于夹具误差，已更正并隔离原记录，未变更产品。

在 D05 冻结版共测 **158,560 帧、160 组**：空脚本初始、同一脚本自然结束、暂停恢复、播放中常值段的 **128 组**数值和两个状态均一致。另 **32 组**在已输出轴被直接移除脚本时不一致：桌面的 `SetScript(axis, null)` 保留已提交轴值供接下来的回中，便携求值器在 track 丢失时重建轴运行时并立刻停发。后者也用于防止换片时把已经消失的旧轴带入新路由；若修复，必须区分显式单轴卸载和换片/路由丢失，不得用统一「保留旧轴」破坏 D08。矩阵不把此直接移除等同于桌面媒体换片。

另以同一冻结版原生 HTTP 实测提交 `autoHomeEnabled: true, autoHomeInsideScript: true`；PUT 成功，前者进入配置，但后者没有进入 PUT/GET 回读或落盘。这是共享求值器已有、Server/Web 尚未接线的独立配置缺口。源码对照不能代替 WPF 实测或完整 D06。证据位于 `artifacts/playback-parity/d05-candidate-20261201-HGjBB8/auto-home-source-compare.json`、配套向量及 `auto-home-api-probe.json`。

#### D06 配置候选：脚本内回中设置已接通

Linux/fnOS 共用的轴配置 API、配置文件和 Web 轴表现接入 `autoHomeInsideScript`，它与启用、延迟、时长和目标一起可读、可编辑。旧配置没有该字段时保持 `false`；只更新此字段不改变其他回中参数。Web 的机械校准重置回填现有回中设置，不把回中开关静默切换为其他动作策略。

`tools/check-smart-limit-platforms.py --auto-home` 对 `d06-config-candidate-20261201-PYRxml` 实际在同一台 Linux 上以两种标记各启动两次。保存 R0 目标 0.25、延迟 0.1 秒、时长 0.2 秒和「允许脚本内回中」，独立进程重启后完整回读；两边各有 27 个稳定 TCP 帧确认 R0=2500。只关闭「脚本内」后（总开关仍开启），另各收 27 帧、R0=7999，即保持 80% 脚本值。Server 测试也核对重启及部分更新。两种标记仍是同主机模拟，不是 fnOS 实机。该候选不改变共享求值器，D05 30 组复跑仍通过，D06 直接卸下单轴的 32 组仍未通过；先保留 D05 八小时运行，未把本配置候选提升为最终冻结版。

#### D06 单轴卸载候选：同资源可回中，换资源不继承旧轴

手工绑定已命名脚本的路由可通过 Web 或 `PUT /api/v1/runtime/routes` 设置 `detachedScriptAxes`（标准轴名列表；空列表或省略为不卸载）。显式卸载该轴及其脚本链接，不改文件；在同一活动资源下保留该轴最后已提交的位置供既有回中策略使用。切换脚本 ID、检测到不同外部媒体路径或会话断开时，先前卸载轴的历史不进入新资源；非显式的轨道消失继续清轴。改变卸载表也会标记输出时间线边界，不承诺撤回已进入 TCP 接收端的旧指令。Web 更换手工脚本时清空选择，自动匹配与全局模式不支持这一操作。

`d06-detach-candidate-20261201-Anwqg3`：原版源码 D06 **160/160 组、158,560 帧**数值与状态均一致；D05 和 D07 同候选复跑通过。`tools/check-script-axis-assembly.py --verify-detach` 原生 Linux TCP **12/12 项**，含 D08 原有 9 项：R2 从脚本的 73% 卸下后回至 25%，同一 TCP 路由切换资源后只收到新 L0，22 个核验帧均未携带 R2。直接的媒体身份变化清历史另外用 Application 单元测试校验，不将其当真实播放器证据。便携 .NET **180/180**，Web 类型检查/构建通过。新候选 14:31:46 美东独立冻结，新旧计量不合并。

### D06 冻结版发布归档与四路重验收

在 `linux-axis-detach-route-tcp-8h-20261201-143146-Jw0Rxt` 之后，重新构建该代码的 self-contained Linux x64/ARM64 发布包。`tools/check-linux-publish-provenance.py --frozen <冻结 server> --x64 <x64.tar.gz> --arm64 <arm64.tar.gz> --output <report.json>` 校验归档 SHA-256、解包后 ELF 架构、Core/Application/Infrastructure 字节和入口 Web 资源。Server DLL 文件哈希不同，托管方法比较扩展到声明类型、方法名、签名段、完整方法体，两个归档各 **2,315** 项，未见差异；不等同于完整 PE 元数据相同。x64 用归档自带的 apphost 独立解压起服务，**15/15** HTTP 验收，通过后正常退出；ARM64 未执行。证据位于 `artifacts/deployment/d06-detach-freeze-20261201/`。这不是 fnOS 镜像或 FPK 安装证据。

2026-12-01 14:36:18（美东）另用冻结 DLL 启动原生 Linux 四条软件 TCP 路由，要求同一窗口 60 秒预热、600 秒计量和停播后的空闲检查。该进程与单路八小时各自独立，材料在 `artifacts/playback-parity/d06-four-route-20261201-B1gRvQ/`；只有真实终态报告和退出状态可据以验收。

### D10：同一手工路由的两套 TCode 目标策略

`tools/check-target-axis-isolation.py --server <D06 冻结 Server.dll> --output <report.json>` 用两条回环 TCP 连接验证同源两个目标。输入 L0=0.30，经全局反向 0.70、限位 0.60、输出范围映射至 0.58；独立 95% 全局时钟夹具经同变换为 0.26，避免全局路径伪装成合格路由。各目标按自己的范围再做一次映射，测试按十进制独立算出期望，拒绝重复应用同一目标映射或漏掉全局校准。A 的禁用 R0 从所有初始核验命令里缺席，B 仍有 R0；倒置范围的在线修改被拒绝且两个原连接继续发同样的命令；有效修改只使 A 按当前实现重连，A 新值改变，B 原连接继续保持全部轴和值。

D06 冻结构建的两个 Linux 标记各 **184** 个核验帧、零失配；编辑 A 后 B 原连接继续收 **40／41** 帧，L0/R0 一律为 4560/6699。A 从仅 L0=3740 变为 L0/R0=6319/1670。证据是 `artifacts/playback-parity/d06-detach-candidate-20261201-Anwqg3/target-axis-isolation.json`。这验证 D10 的原生软件 TCP 目标范围/禁用/隔离，不证实 Windows 对照、fnOS 实机、机械轴动作或 A07 慢接收。

D06 四路 A08 原生 Linux 子项已取得正式终态：600 秒共同计量窗口内四路各 **60,000** 帧，最差 p95/p99 间隔偏差 **1.0/1.5 ms**、最大间隔 **13.55 ms**；135 次路由回读、约 **131.9 MiB** 峰值采样 RSS，停播稳定窗口各路零命令。已用独立核验重新检查实际退出状态、报告及冻结程序集/runner 哈希、TCP 观测跨度、各路 L0 区间、计数、时序和停播状态，见 `artifacts/playback-parity/d06-four-route-20261201-B1gRvQ/independent-audit.json`。这只有共享 Internal 时钟、Linux 软件 TCP；不能迁移为 NAS/设备或单路八小时的通过结论。

同一冻结版也独立复跑 A07：停读 1 秒、5 秒后分别收到至少 **50、116** 条 seek 前已入慢目标接收队列的完整命令；健康目标对应仍收 101、501 帧。旧帧隔离仍失败，见 D06 候选目录的 `slow-tcp-d06-freeze.json`。Linux TCP 收到旧命令，并不证明设备已执行。

### D15：原生 Linux 上的 UDP / WebSocket 软件接收端生命周期

`tools/check-network-output-lifecycle.py --server <D06 冻结 Server.dll> --output <report.json>` 在真实回环 UDP 套接字和小型 Kestrel WebSocket 接收端上接同一条 `Internal` 手工路由，使用独立全局 5% 时钟脚本。UDP 按数据报、WebSocket 按文本消息检查 L0=3400、R0=6899、同一帧的轴时间字段相等，并验证声明时间字段的中位数在 9–11 ms；未将普通调度抖动抹成固定 `I10`。首轮测试误把全部 `I` 字段要求为 10，实际发现 9/10/11，原夹具失败报告保留，未修改产品。

正式复测中，两端起始各收 **35** 帧。然后只杀掉合成 WebSocket 对端：应用报告该目标断线及发送错误，UDP 真实接收仍有 **41** 帧。替换 WebSocket 对端并从 API 手动连接，确认一次重连与 **42** 帧实际收线；停播先等待 15 秒，再在 2 秒核验窗口观察两端均为 **0**。这是 Linux 软件发送/接收、WebSocket 失联与手动恢复证据；UDP 无对端确认，此处没有宣称检测 UDP 对端消失，也不覆盖自动重连、UDP 故障恢复、Windows 或硬件。报告 `artifacts/playback-parity/d06-detach-candidate-20261201-Anwqg3/network-output-lifecycle-retest.json` 与配套原始 WebSocket 文本记录各自保存。

### D06 冻结版的累积回归

`artifacts/playback-parity/d06-final-regression-20261201/` 中，同一 D06 冻结版重新通过原版 TCode **528 条**字节向量、四种插值 **123,396 条**源码向量和用户 L0 脚本 **20,137** 个确定性时刻（最大误差 `<1e-13`，无失配）。隔离 Linux Chromium 的四阶段各 600 帧；后台标签实际进入 `hidden`、状态流关闭，浏览器进程退出后路由继续发。跨阶段的连续窗口实收 **2,486** 帧，最大间隔约 **59 ms**；独立复核原始时间戳、帧数以及浏览器/服务/Web 资源和固定构建哈希。源码和 Linux Chromium 都不是 Windows WPF 或 fnOS 证据。

D05 与 D06 冻结版另以四个独立 Linux 进程和同一组临时数据根，跑过正常升级、进程被强停后重启及回滚；脚本、L0 设置、日志文件及四目录在升级和回滚后可读。证据在 `artifacts/deployment/d06-detach-freeze-20261201/linux-native-upgrade-rehearsal.json`，使用两个不同 Server DLL 哈希，不声明 fnOS 包升级或容器生命周期通过。

同一 D06 构建对用户的 L0 脚本进行了两个同主机实时复跑：Linux 标记和 fnOS 标记各收到 **16,897** 帧，宣告的稳态线性比较窗口各 **16,318** 帧，程序和独立重算均为零越界。首点前无提前命令，尾部各 142 帧保持一个值。两个独立接收时钟、原始 JSONL 与哈希各自保留，不宣称异步 TCP 流逐帧同一时刻，也不算 NAS/Windows 实机。综合核验位于 D06 累积回归目录的 `independent-audit.json`。

D06 冻结版另复测 A05 显式 Internal HTTP seek：**30/30** 次到达预期平台，按客户端请求开始到方向正确的 TCP 首次变化计量，p95 上界 **11.98 ms**、上限 40 ms；无连接变化或失败/合并计数。此值不是 seek 全部收敛耗时，也不是从实际外部视频画面到设备响应的端到端时延。报告 `seek-latency.json` 和独立核验均位于 D06 累积回归目录。

### D06 冻结版：模拟媒体绑定、时钟与整片循环复验

同一冻结版对 D14/D17、D13 的回环 HTTP+TCP 夹具复跑，记录在 `artifacts/playback-parity/d06-final-media-20261201/`。精确/模糊各 **100** 轮，实际验证 **200** 个 TCP 会话的正确分路、断开和解绑；并发请求最慢约 **54 ms**。按预声明源时标交叉核对单源/双源原始收线，6 个窗口 **1,733** 组最近样本配对，最大时差 **4.67 ms**、最大轴值差 **1 个 TCode 单位**，都在 12 ms／3 单位阈值内，没有事后拟合平移。同一冻结版从字节相同的测试依赖程序集复跑了 HTTP 超时、丢样导致实收暂停及相同采样唤醒、Emby/Jellyfin/Plex/VLC/MPC 与 OFS 的协议夹具测试，共 **10** 项通过；这不替代真实媒体服务或 D14 所有控制组合。

D13 对 1.4 秒和 0.8 秒的两段模拟 HTTP 媒体各复跑 **100** 个完整整片周期；Internal 观察到 3 次回绕，关闭后分别验证不再发送外部 seek、Internal 正常结束。独立核对冻结哈希、媒体命令与周期、原始单/双路收线及报告哈希，见该目录 `independent-audit.json`。此处未验证桌面片段循环、书签、章节、真实媒体服务、Windows、NAS 或物理设备。

### D06 冻结版 D11：50 Hz 时序抖动与原版输出选项缺口

同一冻结版以 100 Hz 引擎分别运行 20、50、100 Hz 目标，预热 10 秒、TCP 有界计量 60 秒。首轮三路分别收齐 1,200/3,000/6,000 帧，但 20/50 Hz 误用不允许计划降采样的零合并门槛，故退出非零；原报告保留。针对较低目标，另用预声明的 `(100−目标 Hz) × 70 秒 + 7` 合并预算重跑，其他包括 TCP 每段间隔 p95 ±5 ms 的门槛不变。**20 Hz 和 100 Hz 通过，50 Hz 不稳定且未通过复跑**：仍收齐 3,000 帧、约 49.99 Hz，但间隔偏差 p95 **9.9 ms**，多个 `I` 字段约 10/30 ms。独立虚拟时钟夹具通过已比对 SHA 的相同 `RateLimitedOutputSink` 复现 30 ms／10 ms 成对间隔；上游在接受相位边缘的小变化会选择相邻采样帧。不得把正确的平均频率当作 50 Hz 时序已通过。本复验不更改 100 Hz 耐久门槛。见 `artifacts/playback-parity/d06-final-cadence-20261201/independent-audit.json` 和 `phase-fixture.cs`。

另用 `tools/check-tcode-output-modes.py` 在真实 TCP 上提交原版选项形状 `SendDirtyValuesOnly`、`OffloadElapsedTime`、`PolledUpdate`。API 创建成功但未回读这些字段，三个接收端都继续收到两段各 60 条相同位置的固定输出，且全部包含 `I`。原版 `IUpdateContext` 的固定模式默认只发变化，时间卸载时不带 `I`；原版轮询模式消费轴事件目标与持续时间。该探测证明便携候选缺少对应配置与行为，不是原版轮询事件逐帧比较。未修改产品、既有冻结或设备通路。

#### D11 修复候选：整数降采样时保持同一源槽位

整数分频才将相位容差放到半个源周期，并设置最小相邻间隔；迟到帧若已进入更新目标槽位，消费已经错过的槽位而不补发。非整数比沿用原有相位策略；同速率保持直接转发，显式姿势和时间线边界仍即时转发。保留限速器相邻接纳帧的实际单调时钟间隔作为 TCode `I`，没有用硬编码 20 ms 掩盖抖动。原 50 Hz 10/30 ms 确定性输入现在通过回归；另验证实际漏掉目标槽时不产生追赶短帧。

`d11-cadence-candidate-20261201-1OTu4b` 五个完成的 60 秒 Linux TCP 窗口通过：20 Hz 与 100 Hz 分别收 1,200 / 6,000 帧，三个 50 Hz 完成窗口分别收 3,000 / 3,000 / 2,998 帧，间隔偏差 p95 为 0.8 / 0.7 / 0.7 ms，仍使用相同 5 ms 门槛。另一个并行启动的 50 Hz 过程计量 0 秒即报告 `[Errno 104] Connection reset by peer`，原因未确认、已保留；不该计为成功窗口，最后一次独立复跑通过也不抹去该异常。182 项便携 .NET 和 90 项工具测试通过，528 个原版编码向量及真实脚本切换回归通过。此修复不接入原版按变化、卸载 `I` 或 PolledUpdate，也不改变 A07。新构建于 15:19:27 美东另起 100 Hz 八小时计量，既有 D06 未中断。

#### D11 固定模式选项：只发变化与省略 `I`

Linux/fnOS Web 与 API 的 TCode 目标可分别启用 `sendDirtyValuesOnly` 和 `offloadElapsedTime`；两项对原有配置仍默认关闭，保留旧固定输出。只发变化使用映射后轴值和目标有效精度阈值，从最近**成功提交到传输层**的各轴值比较，不以排队后丢弃的命令更新基线。换时间线及连接重建重新播种；始终保留现有 250 ms 过期处理，不撤回已在对端的命令。禁用或不存在的轴不发送，后续重新出现会补发；旧目标 `sentFrames` 仍表示排队层的接受/提交计数，不能代替收线计数。`PolledUpdate` 在请求中明确返回 HTTP 400，不静默退回固定模式；基于关键帧事件的轮询尚未移植。

`d11-fixed-options-candidate-20261201-2jXjG4` 的 Linux 标记／fnOS 标记软件回环均验证：只发变化在两段稳定窗口零命令，换脚本及相同轴值的 seek 各发送一次，时间卸载窗口各 **120** 帧均无 `I`。保存重读、逐轴阈值、边界重置及重新出现的轴均有测试；183 项 .NET、90 项工具测试、Web 构建、528 个原版 TCode 编码向量和默认 100 Hz 短测通过。两个标记仅在同一台 Linux 主机执行，报告 `fixed-options-audit.json`。新候选 15:32:49（美东）另起默认固定模式八小时计量，不当成可选模式本身的八小时证据。

### D11 固定选项冻结版发布归档复验

以 `linux-fixed-options-route-tcp-8h-20261201-153249-gbpAfs` 的代码重新生成两个 self-contained Linux 发布归档和两个 fnOS 开发 FPK，四份归档都通过 SHA-256。Linux 入口 Web 文件和 Core/Application/Infrastructure 与冻结内容同字节，两个架构的 Server 文件哈希不同，但各自 **2,333** 个托管方法定义的声明类型、签名与方法体比较无差异。x64 以包内 apphost 独立实机启动，HTTP **15/15**、正常退出；ARM64 只核对交叉发布和 AArch64 ELF，未运行。

x86/arm FPK 使用 CI 钉住的 fnpack 二进制，包内 `app.tgz` 及启停/安装等钩子字节一致，manifest 架构标签分别正确，仓库结构校验通过。Compose 引用仍为 `${MFP_IMAGE:-multifunplayer:local}`，内无镜像，**没有真实发布 digest、同镜像运行或 NAS 安装证据**。报告位于 `artifacts/deployment/d11-fixed-options-freeze-20261201/`，不作为 fnOS 升级或播放验收。

D11 同一冻结版对可选固定模式新增 100 次交替脚本绑定压力验证（`tools/check-tcode-output-modes.py --fixed-implemented --repeat-switches 100`）。两种 Linux 标记各 100 次，每次只发变化目标恰收一条更新；卸载 `I` 的另一条连接持续使用新值发不含 `I` 的命令，故障、合并、失效、重连计数为 0。初版压力夹具在上一个「相同轴值 seek」的四秒平滑还没结束时换脚本，收到了正在变化的输出；保留该记录，整改是把前序 seek 的同步与本次切换隔离，而不是修改产品或强行关闭既有 seek 混合。独立重算每轮线收及冻结哈希（`fixed-settled-switch-audit.json`），不是可选模式八小时耐久、PolledUpdate 或真实 fnOS 证据。

### D11 轮询源码 oracle：事件目标、持续时间与慢消费者语义

`tools/check-polled-tcode-oracle.py --frozen <D11 冻结 server> --output <report.json>` 从 `daf8e3aa` 原样编译轴事件类型、原 `BroadcastEvents`、原 `BroadcastEvent`/等待扩展和 TCP 轮询回调的发送逻辑。WPF 状态、日志和连接由测试夹具代替，TCP 字节写入内存；不是实际 Windows 事件循环或设备流量。

两种精度、三套范围/禁用设置共 **84 个向量**。实测参考会取当前区段的**下一关键帧目标与整段时长**，限速只修正目标，回中开始优先于同 tick 的索引变化，没有下一目标时不发。**78 个可比较结果**（其中 32 条非空命令）与把已计算事件交给便携格式化器后的内容逐字节一致。另 6 个首关键帧前边界没有 `From`、因此 `Duration` 非有限；四个允许发送的实例在本 Linux SDK 编译的旧代码中得到 `I0`，两个禁用不发。该边界未纳入编码通过统计，也不能推断真实 Windows/历史运行时一定发 `I0`。

直接验证旧 `BroadcastEvent`：快消费者先收到事件 1；同一轴发布 2、3 后，两个消费者各收到最新 3，而不重放 2；另一轴的事件独立保留，空等待可取消。这不是固定采样或全局 FIFO。现运行 D11 便携 Server 对 `PolledUpdate` 仍明确返回 400，并没有生产轮询事件或在传输层派发。后续验收需确立每源/轴事件生成、连接独立消费及时间线失效，再把原版事件送到实际 TCP/设备比较；不得直接用固定模式或已有编码通过替代。证据 `artifacts/playback-parity/d11-polled-oracle-20261201/oracle.json` 与原始向量。

#### D11 便携轮询子迭代一：共享路由事件产出（未开放输出）

共享 `RoutePlaybackSession` 现在可以显式请求原始轴事件，与固定帧分开。索引变化采用下一关键帧与整段持续时间，不从固定帧的插值结果推导；速度限制修正目标、不改时长；回中开始优先。首边界的缺失时长、末尾的缺失目标以 `null` 显式保存，不将未知值当成普通周期。相同区段的 seek 可以标记输出时间线变化而没有新轴事件，以便后续传输层当作清除旧事件，而非凭空再播一条事件。固定模式默认完全不启用事件采集。

`tools/check-polled-tcode-oracle.py --verify-producer` 对构建 `d11-polled-producer-20261201/staged-server`，以同一固定时线直接运行原 `BroadcastEvents` 和共享路由求值，**17 个 tick**事件种类、目标、时长与空事件均一致；同时对照了固定的 84 个原版向量。186 项便携 .NET、90 项工具测试及默认 100 Hz 单路 TCP 短测通过。这个阶段还没有每连接的按轴最新事件调度与传输接入，`PolledUpdate` 仍明确返回 400，因此未更换现有固定模式耐久冻结构建。完整轮询、真实 Windows/fnOS/设备仍不算通过。

#### D11 便携轮询子迭代二：每连接消费器（仍未开放运行时路由）

`PolledTCodeOutputSink` 每个连接、每轴最多保留一个待发事件；同轴的新值或缺失目标会替换／取消旧事件，不阻塞其他连接。按时间线边界取消未提交事件，实时事件最长待发 250 ms；锁内交给传输接口之后的在途命令不承诺撤回。显式零时长可生成 `I0`，首关键帧前的未知时长不擅自替换成即刻移动；这一差异须用真实 Windows/设备证据再决定。事件使用目标的轴开关、范围和精度，固定输出保持原状。

便携 189 项 .NET 测试均通过。三个本阶段针对测试用阻塞传输验证同轴只保留最新、不同轴和其他连接继续、切换与过期丢弃；另将前一阶段的 `RoutePlaybackSession` 直接接同一消费器和真实 Linux TCP，收到映射后的 `L07399I500`、`L02600I250`。`artifacts/playback-parity/d11-polled-consumer-20261201/consumer-audit.json` 绑定对应 TRX 和程序集。此处是进程内组件联试，Server 路由选择和 API 未接入：用户请求 `PolledUpdate` 仍拒绝，Windows/设备端原版对照和 A07 TCP 接收缓冲仍未关闭。保留正在计量的固定模式冻结版。

#### D11 命名路由接入 TCP 轮询与实线短验（2026-12-01）

Web 的 **Output targets → TCode axis and output options → TCP update mode** 可选 **Polled keyframe events**；API 可在 TCP 目标设置 `updateType: "PolledUpdate"`。只在运行时路由解析到命名脚本时输出；未分配、仅使用全局脚本或手动设备姿态都不产生轮询命令。其他协议及与固定模式专用选项的组合明确拒绝。重连不重放已有段；改绑会使旧路由快照再也不能提交，新的源会按自身时间线求值。缺失时长不发 `I0`，明确零时长仍可发 `I0`。这些行为都不保证撤销已进入系统/设备接收缓冲的命令。

`tools/check-polled-tcp-route.py` 启动发布版进程，经真实本机 HTTP 和 TCP 测试两个独立校准的轮询目标与同路由固定目标。在正常 Linux 和同机 fnOS 标志两组中，轮询的八个窗口逐字节一致；例如校准目标收 `L07399I500`、`L02600I250`。同时核过未分配、全局绑定、缺首段时长、重连不重放、改绑和固定目标输出。独立对账、原版源码夹具、190 项 .NET、90 项 Python 与 30 秒固定 100 Hz 短测证据在 `artifacts/playback-parity/d11-polled-route-20261201/`。Chromium 桌面/移动目标编辑回归共四项通过。fnOS 标志不等于 NAS、原版夹具不等于 Windows 实机，A07 已缓冲字节问题没有关闭。

这一构建的新 8 小时试验是 **100 Hz 默认固定 TCP 的回归验收**，不是轮询模式连续八小时，且不能继承前版计时。冻结 `artifacts/soak/linux-polled-route-build-default-tcp-8h-20261201-162651-C5uk2f` 于美东 2026-12-01 16:26:51 启动，预计美东 2026-12-02 00:28 左右完成，须在最终报告和哈希独立对账后才能标记通过。

#### D11 同冻结部署制品复核（2026-12-01）

最新轮询接入冻结重新打包了 self-contained Linux x64/ARM64。两包的 Core/Application/Infrastructure 均与冻结 DLL 字节一致；Server PE 哈希不同，2333 条托管方法记录和完整方法体对照无差异；两包全量 `wwwroot` 的 25 个文件与冻结逐个同哈希。x64 从校验后的归档独立启动 apphost，通过 15/15 HTTP 验收，并在普通 Linux 与同机 fnOS 标志上复跑八个 TCP 窗口，轮询实收字节一致。ARM64 仅核对包内 ELF 架构与内容，未执行。`tools/check-linux-publish-provenance.py` 现在也会拒绝入口未引用资源的缺失、多出或字节改变，`tools/check-polled-tcp-route.py --native-apphost` 可独立复现归档实线验证。

x86/arm 的 FPK 仅是开发包结构验收：解包后的钩子、配置和内部载荷逐文件匹配，Compose 仍引用 `${MFP_IMAGE:-multifunplayer:local}`，不包含应用镜像，也没有在 NAS 安装。Windows 摄取侧已重新构建 `PlaybackReplay`，Core/Application 与该冻结逐字节一致；返回目录仍无 `manifest.json`、`frames.csv` 和 `timeline.jsonl`，不计作 Windows 原版通过。联合部署审计：`artifacts/deployment/d11-polled-route-freeze-20261201/deployment-scope-audit.json`。

对该冻结另复跑 A07：真实 Linux TCP 对端分别停读 1 秒及 5 秒，恢复后证实收到至少 50、113 条 seek 前已在接收缓冲的完整旧指令。独立健康目标同期仍收到 100、501 帧。结论仍是 A07 旧动作隔离失败；接收指令不代表已测量物理执行，也不能用应用内失效或轮询短验通过覆盖。证据 `artifacts/deployment/d11-polled-route-freeze-20261201/a07-slow-tcp-final-candidate.json`。

#### 最终候选的原版源码与用户脚本全量回归（2026-12-01）

在 `linux-polled-route-build-default-tcp-8h-20261201-162651-C5uk2f` 对应的同一冻结程序集上复跑，而非引用旧构建的通过记录。`tools/audit-frozen-playback-oracles.py --live` 对原始 JSONL、CSV 与实收 TCP 重新计算，检查冻结 DLL、轨迹哈希、时钟索引、行数、数值、状态和编码字节。插值及变换 123,396 行，同步 123,060 行，回中 158,560 行，限速 576 行，固定编码 528 行，轮询 17 个生产 tick 及 78 个可比编码向量均符合门槛；轮询仍单列 6 个缺时长的不可比向量。

用户提供的单 L0 脚本有 893 个关键点；20,137 个虚拟采样的最大绝对误差为 `9.55e-14` 以内。另独立启动两套同机发布进程，Linux 与 fnOS 标志各收 16,897 行真实回环 TCP；各有 16,318 行在预先定义的稳态时间窗内接受数值包络检查，均无越界。原始 TCP 轨迹保留全部帧，不事后平移；起始同步段不属于瞬时线性包络比较，虚拟采样另验证首尾。以 `artifacts/playback-parity/final-frozen-oracles-20261201/independent-combined-audit.json` 为证据。仍非 Windows/WPF 实机对照、真实 fnOS 或设备；不覆盖 A07 失败，不替代八小时耐久。

#### D16 桌面迁移报告安全边界与原生回滚（2026-12-01）

`tools/check-desktop-migration-boundary.py` 用合成桌面配置在发布进程上验证首次导出、重启、原文件不变、摘要字段、有效运行配置及凭据隔离，分别使用普通 Linux 与同机 fnOS 标志。两组在 D11 冻结上都证实：独立密钥字段没有写入，但 URL 用户信息及查询参数的合成凭据进入了配置卷中的迁移摘要；探针没有在该次 HTTP 响应或日志中找到这些标记。摘要未自动迁入轴校准/输出模式或创建目标，D16 整体不通过。另用固定模式前版与 D11 轮询冻结实测 Linux 原生升级、强制终止、重启和回滚，测试脚本、L0 反转、日志及状态根均可读；该演练没有验证 fnOS 卷、密钥解密或物理设备。

D16 修复候选在**新生成**的摘要中完全省略含用户信息、查询或片段的端点并报告警告；普通端点、普通路径和原配置不变。两种 Linux 标志复验未发现三个合成标记进入配置摘要、HTTP 返回或日志。旧摘要不会自动覆盖；已用旧构建生成含凭据的摘要时应先限制访问／隔离，必要时轮换凭据，再由可信原始文件生成新摘要。完整自动迁移未实现，不因脱敏通过而关闭 D16。候选 81 项 Infrastructure、74 项 Server、94 项 Python 测试，默认固定 100 Hz 短测和命名 TCP 轮询短测通过。审计见 `artifacts/deployment/d16-endpoint-redaction-candidate-20261201/d16-redaction-audit.json`。

候选有新的运行库哈希，旧长跑保留且不继承时长。新冻结 `artifacts/soak/linux-d16-endpoint-redaction-route-tcp-8h-20261201-165313-r2hvwH` 在美东 2026-12-01 16:53:13 启动，预计美东 2026-12-02 00:54 左右完成；复核安排在 01:02。计量范围仍是默认固定 100 Hz Linux TCP。

#### D16 冻结的验收证据索引（2026-12-01）

以下子项用 D16 脱敏冻结的哈希验证，不把早期版本的运行时间算到该构建：

| 门槛 | D16 冻结已经验证的范围 | 不可据此关闭的范围 |
| --- | --- | --- |
| A01–A04、D01、D04–D07 | 原版 `daf8e3aa` 源码数值和状态夹具；虚拟用户脚本；原版固定字节格式。原始向量由独立审计重算。 | 真实 Windows 事件记录、未覆盖功能的动态差异 |
| A05、D03 | 30 次显式 Internal HTTP seek 到有方向的 TCP 起效上界，p95 15.33 ms，门槛 40 ms。 | 真实外部播放器事件到达、其他控制及设备延迟 |
| A06 | 默认固定 TCP 100 Hz 短验通过，单路八小时另跑。 | 不用短验覆盖正式长跑最终报告 |
| A07 | D16 软件对端停读 1/5 秒后，分别仍收到 50/113 条提前进入接收缓冲的旧指令。 | 旧指令隔离为失败，未测实际执行 |
| A08 | D16 四路各 100 Hz 单独实测十分钟，经独立重算通过；每路 60,000 帧，停播稳定后没有命令。 | 真实 fnOS 连续 60 分钟及 NAS 资源约束不是同机内存采样 |
| D02、D08、D10、D12 | D16 分轴（含解除独立轴）、逐目标范围及脚本库矩阵完成复跑；D16 包自带基本多轴上传/装载。 | D02 全频率范围未在此轮复跑，不继承旧构建通过结论 |
| D09 | 共享播放链已具备 Random/Pattern/CustomCurve/LoopingScript 和部分旧策略。 | 固定种子原版逐帧矩阵、外部 transition 和完整默认组合仍待验 |
| D11 | D16 的固定和轮询源码编码、实际 TCP 固定及命名轮询短验通过。 | 缺时长轮询例外、未接协议及 A07 不算通过 |
| D13、D14 | 旧冻结覆盖了整片循环及多个媒体协议模拟；D16 复跑了带不同速度/seek 的独立 HTTP 夹具。 | 桌面片段循环、章节/书签、真实播放器和媒体实现覆盖仍不完整 |
| D15、D18 | D16 x64 原生包的 15 项 HTTP 检查含能力目录；固定和轮询 TCP 有实线证据。 | 串口/Handy/Buttplug 等硬件生命周期、各真实平台适配，不能由目录通过代替 |
| D16 | 摘要端点脱敏及 Linux D11→D16 原生升级、进程中断、重启和回滚通过。 | 完整自动配置迁移、旧摘要自动处理、密钥恢复、fnOS 包升级／回滚 |
| D17 | 精确及模糊匹配各 100 次生命周期，2,504 条请求样本最大约 50.37 ms；6 个独立时钟对照窗口符合 12 ms／3 单位门槛。 | HTTP 模拟源不代表真实媒体服务版本或 NAS |

D16 可重复的源码证据：`artifacts/playback-parity/d16-frozen-oracles-20261201/independent-source-audit.json`。验收索引与独立复算：`artifacts/deployment/d16-endpoint-redaction-candidate-20261201/d16-cross-check-audit.json`。x64/ARM64 原生归档重新打包，冻结的核心库和整套 Web 内容溯源通过；x64 裸进程原生运行、ARM64 仅交叉打包。没有真实 fnOS 镜像身份与安装证据。

D16 四路 100 Hz 十分钟在本机共享 Internal 时钟下通过：各目标收到 60,000 帧、最坏间隔偏差 p95 1.0 ms，最大观察间隔 17.37 ms 以下，峰值抽样 RSS 132.37 MiB；四路停止后均无命令。独立核对了聚合证据、冻结哈希、135 次路由读回和四个不相交轴值带，不声称保留了逐帧原始接收时钟。见 `artifacts/playback-parity/d16-four-route-20261201-lHMgG8/independent-audit.json` 和 `artifacts/deployment/d16-endpoint-redaction-candidate-20261201/d16-cross-check-with-four-route-audit.json`。此专项不覆盖真实 NAS、真实设备或八小时单路耐久。

#### D09 固定种子源码对照与关联轴修复（2026-12-01）

`tools/check-playback-motion-parity.py` 从 `daf8e3aa` 原样提取 Random、Pattern、CustomCurve、LoopingScript 的求值方法以及 `ScriptViewModel` 的混合、空隙、暂停与关联轴限速段；桌面宿主、时钟、随机种子及脚本/关联轴状态由隔离夹具提供。用同一轨迹分别对照 D16 冻结和 D09 修复候选：**36 个场景、每版 15,120 帧**，包含六种 Pattern、四种插值的曲线和循环脚本、循环与非循环曲线、混合 0/0.5/1、暂停、空隙阈值、R0/R1/R2 固定种子关联 L0，以及开启/关闭关联轴限速。

D16 原始失败 909 帧，集中在三个 R 轴开启关联轴限速时，最大归一化偏差 0.01424 以内。原版在全部轴求值完成后提交；便携端逐轴提交导致先计算的 L0 可能将本帧速度泄漏给后计算的 R 轴。候选改为**同一 tick 先完成全部轴计算再提交**，关联限速读取上一个完整 tick；两种轴名字典序相对位置都加了单测。相同原版行与候选逐帧独立重算后，超 `1e-6` 的误差为零，最大绝对误差 `5.56e-17` 以内。保留 `artifacts/playback-parity/d16-motion-oracle-20261201/motion-same-harness.json` 的失败及 `artifacts/playback-parity/d09-motion-candidate-20261201/independent-motion-audit.json`。

四套 .NET 共 200 项、98 项 Python，原版插值/同步/回中/智能限速/轮询回归，Linux 默认固定 TCP 100 Hz 与命名轮询 TCP 短测通过。外部 transition、动作源同步渐入、关联轴自动回中、真实播放器/软件快捷键和物理输出仍不在本次 D09 对照范围。该修复产生新 Application 哈希；新冻结 `artifacts/soak/linux-d09-linked-motion-route-tcp-8h-20261201-171509-U5oxkr` 在美东 2026-12-01 17:15:09 启动，预计美东 2026-12-02 01:16 完成，01:24 独立复核。较早耐久未中断、时长不继承。

#### D09 同一冻结上的同步、回中与实线补验（2026-12-01）

不更换 D09 冻结。固定源码夹具扩展到 **48 场景、20,160 帧**，原样提取原版同步曲线和自动回中分支。对 1 秒的脚本空隙用 0.8、1、1.2 秒阈值覆盖进入/离开和负例；分别用 0.22 秒、4 秒同步，检查非循环曲线 `SyncOnEnd` 开关；再覆盖 L0 实际经历自动回中时对 R0 更新门控和关联轴限速的影响。独立从原始轨迹复算：559 个同步活动帧、400 个关联轴回中活动帧，状态一致，最大数值误差 `5.56e-17` 以内。曲线结束的 WPF 通知在夹具中同步送达，不能证明真实事件总线的派发时机；仍不覆盖外部 transition、WPF 快捷键/资源生命周期、真实 NAS 或设备。

`tools/check-linked-motion-wire.py` 对同一发布构建实测 HTTP→Internal→TCP。普通 Linux 与同机 fnOS 标志下，R0 无独立脚本；L0 上行时 R0 随动，L0 进入稳态平台时两轴各连续 100 帧不变，L0 下行后 R0 恢复运动。只比较各自提前定义的状态窗，不把不同实时轨迹强行逐字节匹配。共 99 项 Python 测试通过，核心只改验收夹具，不改发布 DLL。见 `artifacts/playback-parity/d09-motion-continuations-20261201/independent-latest-motion-audit.json`。

按该冻结重新发布 x64 和 ARM64 包：核心 DLL、25 个 Web 文件及 Server 托管方法核对通过，x64 自包含归档原生启动并通过 15/15 HTTP；ARM64 未运行。A07 同冻结复测 1/5 秒阻塞后仍能读到 50/115 条旧 TCP 指令，健康对端分别收到 100/501 帧，故保持失败。包审计 `artifacts/deployment/d09-linked-motion-freeze-20261201/package-provenance.json`，A07 证据 `artifacts/playback-parity/d09-motion-continuations-20261201/a07-slow-tcp.json`。八小时耐久继续，不因测试工具变更而重启。

#### A07 接收端会话隔离原型（2026-12-01，未改变产品默认行为）

`tools/check-cooperative-tcp-fence.py` 对既有 D09 冻结服务和真实 Linux 回环 TCP 分别运行 1 秒停读＋seek、5 秒停读＋暂停/seek/恢复。隔离顺序是：**接收端先关闭旧会话的执行入口并确认 → 发送端断开旧连接 → 确认播放控制 → 连接新 socket → 确认替代会话后才重新准入**。接收端实验门在命令进入模拟执行队列前检查会话；已解析但未执行的应用队列、旧连接的内核缓冲以及晚到回调都必须丢弃。第二个 TCP 对端没有重连；5 秒场景里的共享 Internal 暂停是用户控制，不宣称该段连续出线。

发送端已确认断开后，旧 socket 仍分别可读取 **490 / 1,142 字节**，其中 **50 / 115 条**可证明来自 fence 前的完整动作行。协作实验接收器没有让任何旧世代命令进入模拟执行队列，两组新世代各准入 551 条并到达新脚本平台。`tools/audit-cooperative-tcp-fence.py` 独立核对了时间顺序、旧前缀原始字节、已解析队列的拒收及冻结 DLL 哈希。证据在 `artifacts/playback-parity/d09-a07-fence-20261201/independent-audit.json`。

原型只在测试协调器中提供确认和有序准入；旧 TCode 没有任何协议扩展，本次没有部署或控制物理设备。若要进入产品，需要接收端可验证的会话确认、覆盖真实调度队列的序列化执行门和失败时保持禁用的机制，并在各部署上复现。**现有裸 TCP A07 仍不通过**，不能把主动配合的软件原型代替设备证明；此处也不承诺撤销已经执行的动作。冻结服务和八小时长跑均未改动。

#### D13 原版导航参考与当前 Linux 的功能边界（2026-12-01）

`tools/check-script-navigation-parity.py` 编译 `daf8e3aa` 的原版读入器、书签／章节集合、快捷键 seek 决策和片段循环判定；仅以测试捕获器替换 WPF 快捷键、事件总线及媒体时钟。两轴的章节、书签、关键帧与当前 D09 冻结 Core 完全匹配，覆盖 Unicode、顺序、无效时间、反向区间及章节相交。44 条书签／章节决策、16 条跳到脚本开始决策、7 条章节片段选择得到并独立核对完整输出。原版两组有效片段各输出 100 次 seek；还验证反向端点不激活。参考源码以约 100 ms 轮询检查终点，所测虚拟片段最大分别越过边界 70/20 ms，这是参考行为，不是便携端有界片段通过或真实播放器表现。

同一 D09 发布实例经 HTTP 完整保留原始元数据，可手工 seek 至 2.75 秒；公开能力及 OpenAPI 尚无书签、章节、脚本开始和片段循环操作。`tools/check-media-loop.py` 的当前 Linux 回环 HTTP/TCP 整片循环另测了 1.4 秒、0.8 秒模拟外部媒体各 100 个周期、Internal 3 次回绕和关闭循环负例，全部通过。未实现的导航与片段控制继续列为 D13 缺口；整片不是片段，参考源码也不是 Windows 实机。独立证据 `artifacts/playback-parity/d09-d13-navigation-20261201/independent-d13-audit.json`。

#### D13 命名路由导航实现（2026-12-01）

共享 Application 按原版的有效轴顺序解析导航位置，支持书签和章节的名称、零基索引、上一项／下一项，以及跳到第一个有效脚本动作（偏移和 `onlyWhenBefore`）。命名路由 API `POST /api/v1/runtime/routes/{sourceId}/navigate` 走同一共享逻辑；Internal 驱动现有共享时钟，外部只在媒体时钟可用且路由仍匹配时发 seek。解除轴、无脚本、无目标、非法选择器和断开源不产生旧命令；外部发送前重新核对媒体标识与 seek revision，不承诺控制远端自身在网络调用中发生的竞态。

`tools/check-route-navigation-api.py` 在普通 Linux 与同机 fnOS 标志模式各回放 60 条原版决策及无目标负例，读取实际 Linux HTTP/TCP 输出并确认外部 Jellyfin 协议夹具实际收到 2.75 秒 seek。原版是源码捕获，不是 Windows 实机；未接有界片段循环，也未加 Web 导航控件。候选短跑 100 Hz 默认固定 TCP 通过。见 `artifacts/playback-parity/d13-navigation-candidate-20261201/independent-navigation-audit.json`。

新增 Application/Server 代码后，`artifacts/soak/linux-d13-navigation-route-tcp-8h-20261201-174323-YKwU9s` 于美东 2026-12-01 17:43:23 另行冻结并启动，预计美东 2026-12-02 01:44 完成、01:52 独立复核。D09 的试验不终止，其时长不用于本构建。

#### D15 同一 D13 冻结的多协议本机验收（2026-12-01）

既有 `tools/check-network-output-lifecycle.py` 在最新冻结复跑：真实 Linux UDP 数据报、WebSocket 文本消息逐项检查；仅 WebSocket 对端失联时 UDP 仍收到 42 帧，替换对端后 WebSocket 实收 41 帧，停播稳定窗口两端均为零。UDP 没有对端确认，不宣称能检测 UDP 接收器离线。

`tools/check-file-serial-output-lifecycle.py` 只在临时文件和新分配的 `/dev/pts/` 伪终端运行。File 在常规 Linux 及同机 fnOS 标志下都拒绝路径逃逸与符号链接，报告打开故障，修复目标后连接；随后分别观察断开静默和重连追加不截断，前后各 35 条 `L03400`，按既定 15 秒稳定后 2 秒无写入。串口用同冻结的 Unix 托管与 Linux x64 原生依赖，经两个真实 Linux PTY 分别收 32 条已知字节，关闭旧对端后写入返回传输故障，再以独立 PTY 恢复。这不是 HTTP 串口路由打通，不使用已存在的 `/dev/serial/by-id` 真实设备；扫描端点只检查隔离的合成目录。保留测试夹具初版误引用 Windows 参考程序集和 0.5 秒过早判停两个报告，不把它们算作产品恢复通过。

`tools/check-handy-http-output.py` 从实际发布进程发送至本机 HDSP 模拟 HTTP 对端，观察两轮握手、`position=42`/`duration=50` 的发送、一次实际 HTTP 503 触发断线、手动重连、停播静默及合成凭据未进入配置或响应。另有 9 项 .NET 测试用与冻结版同哈希的产品程序集核对 Buttplug 软件 WebSocket 及 Handy/Serial 夹具。联合原始载荷、TRX 与冻结哈希见 `artifacts/playback-parity/d13-d15-protocols-20261201/independent-protocol-audit.json`。这些结果不证明设备固件、厂商真实服务、fnOS NAS 或 A07；产品 DLL 与长跑没有改动。

#### D13 Web 导航和 Linux 发布包补验（2026-12-01）

Web 路由卡加入书签、章节和脚本起点控件，按服务端 `runtime.navigate` 能力和当前时钟、已命名脚本状态启用；旧服务端不显示入口。真实 Chromium 在 1120 px 和 393 px 分别通过同一套操作：Unicode 书签跳到 2.75 s；受限脚本起点返回 404 且不移动；章节索引 0 跳到 0.8 s 并在 TCP 实收 `L02000`；脚本起点加偏移跳到 1.25 s；解除绑定后禁止操作。运行台日志来源的长字符串原先会撑宽真实服务器页面，修复后两种尺寸均无页面横向溢出。见 `artifacts/playback-parity/d13-web-navigation-20261201/browser-navigation-final.json`。这个专项不验证有界循环、真实外部播放器或设备。

浏览器验证用单独发布目录，它的四个后端产品 DLL 与已在运行的 D13 耐久冻结逐字节一致，但包含新 Web 文件；未改动耐久目录或进程。x64 与 ARM64 自包含归档的 **25 个 Web 文件**均与新浏览器候选完全一致，三个共享 DLL 哈希一致，RID 特定 Server DLL 的托管方法一致；x64 本机启动通过 **15/15** 项 HTTP 验收，ARM64 只交叉打包与静态核对。见 `artifacts/deployment/d13-web-navigation-20261201/package-provenance.json`。本次没有容器和 fnOS NAS 实机证据。

以与 D13 冻结版字节一致的 Core/Application 重新运行用户单轴脚本：独立线性公式对照 **20,137** 行，零字段不符，最大误差不超过 `9.55e-14`。见 `artifacts/playback-parity/d13-web-navigation-20261201/virtual-user-funscript/verification.json`。这证明指定线性配置的确定性数值一致，不是 Windows 实机逐帧或输出线验收。

Web 全量回归在 Xvfb 有头 Chromium 下以单 worker 通过 **32/32**（`web-e2e-xvfb-serial.log`）。本机无头 Chromium 无法创建 WebGL；旧静态版和新候选在桌面等比重现同样的超视口纯黑截图，测试改取实际可见的模型区域后仍保留原像素数据大小门槛。并行试跑另有 GPU 截图挂起记录，不把它掩作通过。

#### D13 有界片段循环：共享决策对照（2026-12-01）

Application 候选新增 `PlaybackSegmentLoop`，给出端点编辑、设置后的起点 seek、明确跳转越过片段外 1 秒时清除、以及桌面版约 100 ms 检查的回绕意图；当前章节沿用导航的有效轴顺序，优先用实际相交、没有相交才使用 ±1 秒。此候选**尚未接入** Internal 时钟、远程媒体或 Web；运行服务没有新增片段循环能力。原有整片循环行为不变。

`tools/check-script-navigation-parity.py --segment-candidate` 从 `daf8e3aa` 提取原版循环及显式 seek 清除条件，同一程序读取候选发布目录中的同哈希 Core/Application。共同用 10 ms 合成步长、即时确认 seek，严格比较 **226 行**（200 次回绕，另有章节、设置、端点编辑及越界跳转）；每次的 tick、周期、触发位置、seek 目标以及有效性完全一致。两段分别为 **1.1–1.8 s** 和 **3.7–3.9 s**，各 100 次；测得周期 770 ms / 220 ms 均恒定，约 70 ms / 20 ms 检查越界是原版时钟行为而非便携端已经对外输出了这些位置。原始轨迹与哈希见 `artifacts/playback-parity/d13-segment-decisions-20261201/portable-segment-parity-expanded.json`。这不是 Windows 实机回传，也不算 100 次 TCP 输出边界验收。

下一个集成步骤是在 Internal 共享时钟和外部路由分别绑定同一决策：用媒体身份和 seek revision 拒绝过期回绕，外部在实际新时钟样本确认回到片段后才恢复输出，边界超出期间不把片段外帧加入新队列。需实测每种时钟 100 次及暂停/停止、远端不确认、跳离片段和换媒体负例；无法取消已经进入裸 TCP 接收缓冲的旧帧，A07 单列。决策候选与正在运行的 D13 冻结是不同 DLL，不覆盖、继承或重启现有长跑。

#### D13 有界片段循环：Internal 路由与实线（2026-12-01）

Internal 路由新增 `GET/PUT/DELETE /api/v1/runtime/routes/{sourceId}/segment-loop`，可按端点或当前章节设置；能力声明为 `runtime.segment-loop.internal`。由共享 Internal 时钟执行 D13 回绕，检查待定期间不提交片段外帧；固定输出的路由和全局新连接快照都通过边界检查。同一时钟只有一个路由能管理循环，不允许别的路由改写。有界循环优先于整片循环，不启动或恢复暂停的媒体；暂停保留，超过 1 秒容差的明确 seek、stop、更换资源或删除拥有者都会清理。已连接的 keyframe-polled 目标不支持启用有界循环；运行中加入的 polled 目标不发送片段数据。

同一候选在普通 Linux 和同机 fnOS 标志下分别观察边界循环 **100 次**（0.4–0.55 s），实际 TCP 分别收到 **1,524 / 1,498** 帧，无越界或全局哨兵误入，每个完整间隔至少 14 帧。独立从逐条时间戳和 TCP 数值复算；原版源码 226 行/200 次回绕保持精确一致。暂停、越界 seek、停播、换媒体、解绑、共享时钟所有权、越界时新接全局目标等负例通过。默认不启用片段的 100 Hz 路由另做 12 秒短验，Application 48、Server 74、Python 104 项通过。证据见 `artifacts/playback-parity/d13-internal-segment-20261201/independent-internal-segment-audit.json`。它不包含外部媒体回绕、Web 片段控制、物理设备、真实 NAS 或已收旧 TCP 数据的撤销；新候选仍不能使用旧导航冻结的时长。

#### D13 外部片段循环：先以远端遥测确认，再恢复输出（2026-12-01）

Emby/Jellyfin 的命名脚本、固定输出路由现在可使用同一片段 API，另声明 `runtime.segment-loop.observed-http`。外部 seek 不写乐观位置；提交命令时绑定连接世代、会话、设备和资源，HTTP 返回后必须有**请求起始晚于接受时刻**、同一媒体且位于预期时间与片段边界内的独立遥测，才恢复新帧。早发晚到的轮询、HTTP 成功本身、超时后的迟到确认都不解锁。命令失败、3 秒未确认或有竞争 seek 时保持静默；媒体身份变化使绑定退役；需要显式清除或重设。不将此规则误作适用于所有外部播放器的逐命令确认；外部竞争 seek 的桌面容差语义和 Web 控件仍未实现。

Linux 回环真实 HTTP 和 TCP、普通 Linux 与同机 fnOS 标志各 **100 次** Jellyfin 协议夹具回绕，实收 **5,307 / 5,364** 个片段内 TCP 帧，各次完整间隔至少 32 帧。模拟远端接受但不执行时该路零帧、独立路继续送 81 帧；迟到确认无泄漏/自动重试，显式清除才恢复。独立从原始命令时间戳和 TCP 数值复核。另测真实候选的 226 行原版源码对照、Internal 短回归和默认 100 Hz 的 1,000 有效帧。见 `artifacts/playback-parity/d13-external-observation-20261201/independent-external-segment-audit.json`。这不是厂商真实服务、Windows 实机、fnOS NAS 或物理设备；未解决 A07，也不继承旧后端的八小时长跑时长。

同个候选还通过使用 Emby 专用认证头的 5 次回绕短验及超时负例；首次失败是夹具仅接受 Jellyfin 认证头，保留失败报告，不计作通过。Server 78 项（含刻意将先发轮询延迟至 seek 接受后的适配器测试）、Infrastructure 81 项、Python 104 项通过。

#### D13 Web 运行台片段循环（2026-12-01）

Web 只在服务端能力与对应源种类匹配时显示片段控件。可输入端点、按当前章节设置或清除；状态区分启动、等待远端位置、已确认、超时和媒体变化，HTTP 写入成功不被显示成已播放。只有展开的面板在前台读取状态，不在后台持续轮询；同一路由写入期间禁用重复提交。Internal 共享时钟由非拥有者打开时显示拥有者并禁用改写。

隔离 Linux 发布进程及真实 Chromium 两种视口（1120/393 px）验证：Internal 章节回绕产生实际 TCP；Jellyfin 协议夹具返回成功但未确认时零帧，真实轮询位置进入片段后恢复；后续故意超时、晚到确认仍零帧，清除后非片段播放恢复。反向区间不发送请求，同源整页关闭和切后台停止轮询。同一发布目录的原有 Web 导航回归通过。参见 `artifacts/playback-parity/d13-web-segment-20261201/independent-web-segment-audit.json`。只变更 Web，四个后端 DLL 与外部片段候选逐字节相同，不等于此前仅含导航的耐久冻结版，也不替代 NAS、Windows 或设备验收。

最终 Web 候选进一步验证 Internal 可以在空时钟时从浏览器加载绑定脚本，桌面/手机都能通过片段面板播放与暂停共享时钟，不依赖额外的 API 命令来启动播放。实际 TCP、外部超时、关闭/隐藏面板不轮询及此前脚本导航均复跑通过。发布候选为 `artifacts/playback-parity/d13-web-segment-20261201/published-clock-controls`，独立记录 `independent-web-clock-controls-audit.json`。

另独立核对较早的 09:59 导航前冻结：8 小时报告实际计量 28,800.005 秒，唯一 TCP 连接约 100 Hz，计量及有界关停尾部合计 2,881,502 条有效行，零无效/排队丢失/发送失败。只接受此冻结的 Linux 回环，不转用到最新含片段循环构建；四个组件中 3 个构建哈希不同。证据 `artifacts/playback-parity/d13-web-segment-20261201/earlier-verified-route-8h-independent-audit.json`。

Web 全量回归在 Xvfb Chromium 下 **32/32**。x64/ARM64 自包含归档再次与新 Web 候选对照，x64 在本机 **15/15** 项 HTTP 通过；ARM64 只核对架构与包内容，没有在 ARM 设备运行。详见 `artifacts/deployment/d13-web-segment-clock-controls-20261201/package-provenance.json`。

#### D13 外部手动 seek 容差与发布冻结（2026-12-01）

外部 API 和脚本导航的合法显式 seek 现在记录单独的接受戳和修订号，不把本地乐观时间应用到片段输出。新轮询必须在接受之后发起，并独立匹配目标；只有远端也确认跨过原版的 inclusive ±1 秒清除门槛，才移除片段。近边界但仍在容差内的 seek 保留片段，在片段外暂停时继续不出帧；未识别修订、失败或超时仍保持静默。

Jellyfin 协议夹具在普通 Linux 与同机 fnOS 标志各复跑 100 次自动回绕（5,268 / 5,279 个有效区间 TCP 帧），另复核原始独立遥测时间与实线：片段 1.35–2.15 s，跳至 1.65 s 保留并恢复；3.14 s 保留但在暂停状态不输出；书签 3.15 s 由于正好在清除门槛，旧样本 3.14 s 不能解锁，只有新的远端报告过线后清除并恢复非片段输出。Application 48、Server 83、Infrastructure 81、Python 104 项通过；原版 226 行、实际 Chromium 两项 D13 路径复验、x64 自包含 15/15 和 ARM64 静态归档一致性通过。证据 `artifacts/playback-parity/d13-external-manual-seek-20261201/independent-manual-seek-audit.json`。

美东 2026-12-01 18:53:25 用本轮已校验的发布目录（含最终 Web 文件）创建新的只用于验收的冻结 `artifacts/soak/linux-d13-bounded-segment-route-tcp-8h-20261201-185325-CuJxpz`，默认固定命名路由 TCP 100 Hz，60 秒预热 + 28,800 秒计量，预计美东 2026-12-02 02:54 完成，03:03 独立复核。既有导航冻结继续跑，不拼接或继承。此耐久不是片段循环启用时的负载验证，不替代 Windows、fnOS NAS 或物理设备。

同一冻结的裸 TCP A07 重测仍失败：1/5 秒停读后分别读到 **50/112** 条旧完整指令，健康路分别实收 **101/501** 帧。见本轮的 `a07-stock-route.json`；不把独立路健康或片段闸门当作已撤销旧接收缓冲。

#### 最新发布冻结复验用户脚本、原版源码与部署边界（2026-12-01）

在 `linux-d13-bounded-segment-route-tcp-8h-20261201-185325-CuJxpz` 的字节一致 Core/Application 上，重放用户单轴文件 893 个动作点，覆盖 20,137 个合成时刻，独立线性公式零不符、最大误差 `9.55e-14` 以内。由两套新的临时配置运行原生 Linux 的实际 TCP：普通 Linux 和同机 fnOS 标志各收到 **16,897** 帧，核对窗口各 **16,318** 帧均落入预先声明的时间包络，无早发帧、尾部各 142 帧稳定。不是逐条将独立时钟的接收时间强行对齐，也不是 Windows 回传。

同一冻结复算原版 `daf8e3aa` 的插值/脚本变换 123,396 行、同步 123,060 行、回中 158,560 行、限制 576 行、固定编码 528 行、轮询 84 条向量（6 条首边界缺时长单列）和 17 个轮询生产 tick；另对照 48 个动作源场景、20,160 帧，最大绝对数值偏差 `5.56e-17` 内。默认精度和显式 1–8 位的 9 组各 4 条 TCP 指令，与独立 Decimal 公式及两种运行标志逐字相同。一位精度的初轮夹具把两个位置量化到相同值，导致“须四个唯一值”失败；保留失败文件，重新设计能区分四个位置的线性夹具，没有改产品或冻结，106 项 Python 回归通过。

同一冻结在隔离的四个根目录完成 D16→当前→D16 的 Linux 原生进程升级、中断、重启和回滚；脚本和显式轴配置可读。D16 自动导入校准/目标仍**不通过**：仅生成脱敏摘要，重启幂等，没有应用行程或建立目标。两个开发 FPK (`x86`/`arm`) 均经结构和校验和核验，内部 Compose 相同，仍仅引用 `${MFP_IMAGE:-multifunplayer:local}`，没有镜像内容或不可变 digest，更无 NAS 安装/升级/回滚实证。Windows 采集 ZIP 已核对 x64、固定参考版本和 SHA，配套 replay 程序与冻结依赖相同；仍缺实际 `manifest.json`、`frames.csv`、`timeline.jsonl`。总索引 `artifacts/playback-parity/d13-frozen-user-and-targets-20261201/independent-target-matrix.json`，源码与实线 `independent-source-and-live-audit.json`。

另在此轮独立审核较早的精度冻结 `linux-precision-candidate-route-tcp-8h-20261201-105740-lrnf6I`，该构建以 **28,800.005 秒**通过；不继承给最新发布冻结。最新运行未改动。

#### 最新冻结 A08 / D17 与 D15 本机复验（2026-12-01）

`tools/run-multi-route-soak.py --raw-trace` 将同一冻结的四条独立 TCP 连接逐行保存原始 TCode 与本机单调接收时间，限 600 秒采集，不把同一 `recv` 的多行视为独立硬件时钟。`tools/audit-multi-route-soak.py --require-raw` 不调用采集器重算：四路各 **60,000** 帧，两次复算文件一致；绝对间隔误差最坏 p95/p99 **1.0/1.4 ms**，最大观察间隔 **19.0 ms**，135 次绑定回读一致，Server 峰值抽样 RSS **134.91 MiB**，停播稳定观察每路 0 条。旧汇总仍可用旧范围审计，强制原始模式会拒绝旧报告。证据 `artifacts/playback-parity/d13-frozen-four-route-20261201/second-raw-audit.json`；不是 NAS 上的 60 分钟或物理设备验证。

同一冻结的 D17 精确/模糊匹配各 100 轮，共 2,374 个 API 请求样本，最大 50.19 ms；不同速率的媒体协议夹具在单路／并发三目标下的六个窗口 1,794 个配对，最大时差 **5.65 ms**、轴值差 **1 个 TCode 单位**。真实 Chromium 未打开、前台、切后台及正常关闭均不中断输出，独立从原始线收重算连续窗口 2,485 帧、约 100 Hz；30 次 Internal 手动 seek 的请求开始到 TCP 变化 p95 **13.34 ms**。汇总 `artifacts/playback-parity/d13-frozen-four-route-20261201/independent-d17-browser-seek-audit.json`。

D15 在同冻结复验 UDP/WebSocket 失联时独立性、File 故障/追加、Linux Unix 串口库在两条不同 PTY 上的恢复、The Handy 回环 HTTP 503/重连，以及与冻结程序集相同的 4 项 Buttplug 软件对端测试。不对厂商生产服务、真实串口/蓝牙设备或 A07 接收方旧队列作通过结论。证据 `artifacts/playback-parity/d13-frozen-four-route-20261201/d15/independent-protocol-audit.json`。本轮只改验收工具及文档，Python 回归 108 项通过，不改变 8 小时冻结。

#### 最新冻结的配置、频率与剩余门槛（2026-12-01）

同一 100 Hz 引擎驱动 20/50/100 Hz 目标，三个预先限定的 60 秒窗口分别有 **1,200 / 2,999 / 6,000** 个有效 TCP 包行，p95 间隔偏差 **0.9 / 0.8 / 0.9 ms**，命令 `I` 字段中位数 **50 / 21 / 10 ms**；各档至少 99% 的时间字段在相应名义周期 ±2 ms，20/50 的计划降采样不计为传输失败，100 Hz 要求零合并。实际 WebSocket 从认证后原始序号复算：100／333 Hz 引擎的推送为约 **17.5／19.6 Hz**，停播后不重复推送。REST 持久化接受 1／20／50／100／333，拒绝 0／334；333 Hz 只证明服务引擎和配置范围，不作 333 Hz TCP 实测结论。另启动固定 100 Hz 的独立十分钟 A06 计量，不将前述 60 秒冒充十分钟，八小时仍是独立任务。

同冻结补验插值默认 PCHIP/旧 Linear 迁移、重启后四种插值读回、两个部署标志下的智能限制和回中、脚本切换同步开关、12 种实时轴绑定、逐目标校准隔离和临时脚本库的 93 个唯一条目、稳定兼容 ID、ZIP 和 400/403。CSV 未实现，真实 NAS 授权挂载不由临时目录代替。固定发送的仅变化/卸载时间在两种标志各执行 **100 次**脚本切换；轮询用独立检查器实线验证，不要求当前版拒绝受支持的轮询模式。

将 A01–A08、D01–D18 及部署共 **27 项**按冻结程序集绑定后列入 `artifacts/playback-parity/d13-frozen-config-and-rates-20261201/candidate-gate-index.json`，标出本机/部分/失败/待终态的范围和每个证据 SHA。此文件不是整体通过凭证。A07 旧接收缓冲、D16 自动应用校准、Windows 原版回传、真实 fnOS/设备等未通过或未验收。只变更验收工具，不改发布 DLL。

#### 最新冻结的 A06 十分钟终态和 D03 墙钟跳变（2026-12-01 美东）

A06 同一冻结程序集使用独立命名 Internal → TCP 路由，预热 60 秒后计量 **600.005 秒**，接收 **60,000** 条合法运动帧，首帧后 L0 全部变化，平均 **99.99991 Hz**；对 10 ms 的绝对间隔偏差 p95/p99 为 **0.9/1.0 ms**，最大接收间隔 **15.35 ms**，峰值抽样 RSS **141.47 MiB**。重建首末接收跨度 599.991 秒，周期字段直方图覆盖全部帧，659 次路由检查一致；零报错、合并、丢帧、重连或被替换帧。验收工具独立验证终态摘要、冻结指纹及预算（此次没有逐帧时间戳文件）：`artifacts/playback-parity/d13-frozen-config-and-rates-20261201/a06-ten-minute/independent-a06-audit.json`。八小时耐久仍单独验收。

D03 用 Linux 进程内 `LD_PRELOAD` 仅改变 Kestrel 子进程 `CLOCK_REALTIME`，不改本机墙钟或单调钟。独立客户端根据 HTTP `Date` 见证约 **+3599.895 / −3600.106 / −0.101 秒**偏移，随后从三条 TCP 输出的原始 TCode 和单调接收戳复算六个窗口（跨跳变窗口与长窗口互相重叠，不把计数视为独立帧总量）：各窗口 **100.006–100.048 Hz**，最大间隔 **29.42 ms 以内**，轴值误差不超过 **1 个 TCode 单位**，两个模拟媒体会话各仅收到一次指定 seek。证据 `artifacts/playback-parity/d13-wall-clock-20261201/independent-d03-audit.json`。这不替代真实 Jellyfin 事件到达延迟或 Windows 对照。

#### D16 独立候选：可选择实际导入目标行程（2026-12-01 美东）

原有 `MFP_LEGACY_CONFIG_PATH=/path/to/settings.json` 不改变行为：只生成脱敏摘要。另设 `MFP_LEGACY_IMPORT_OUTPUTS=1` 才把可验证的桌面固定速率 TCP/UDP 输出写入便携端目标配置；使用专用临时配置根先试跑，容器内路径须由操作者显式挂载。已有 `output-targets.json` 不合并、不覆盖，即使文件为空；验证完成后移除导入开关。迁移目标以固定端口语法校验，导入时没有网络连接，`autoConnect=false`；**手动连接前须复查端点、范围和禁用轴**。进度及按源条目编号的跳过原因见 `GET /api/v1/configuration/migration`。

| 桌面保存字段 | 便携端应用位置 | 默认及边界 |
|---|---|---|
| `Device.SelectedDevice` → `Devices[*].Axes[*].Enabled`，再与目标 `AxisSettings.<轴>.Enabled` 取交集 | `output-targets.json` → 逐目标 `tCodeAxes` → 编码前过滤 | 未选轴不输出；未知启用轴、重复轴或缺校准时拒绝相应导入 |
| `AxisSettings.<轴>.Minimum/Maximum` | 逐目标 `tCodeAxes` → 编码前单次线性映射 | 归一化 0–1；不补缺失端点或缺失范围，不反转、不静默截断 |
| `Devices[*].OutputPrecision`，目标 `Endpoint`／`$type` | `tcodeOutputPrecision`、目标协议/端点 | 精度 1–8 位；只导固定 TCP/UDP、显式端口；凭据型端点拒绝，保留 IPv6 端口含义 |
| `UpdateContextSettings.TCodeThreadFixedUpdateContext` | `updateRateHz`、`sendDirtyValuesOnly`、`offloadElapsedTime` | 缺省 10 ms／仅变化／不卸载；3–33 ms 转最近整数 Hz，非整数转换告警；最终速率还受便携端引擎配置限制 |
| `AutoConnectEnabled` 及其它 | 不复用桌面自动连接；其它值不进入活动配置 | 设备静止默认值、脚本同步/播放策略、媒体源、密钥、轮询和其它协议仍须人工迁移；Windows 和 fnOS 实机仍未验收 |

独立原生候选在同一 Linux 宿主以 Linux 和 fnOS 标志分别跑“摘要 → 显式导入 → 操作员修改 → 重启”；两边都未发起自动连接，手动连接回环对端后各读到连续 20 条 `L0400`、没有被禁用的 R0。50% 经目标 10–70% 行程映射为 40%，再按三位精度编码；坏校准与含凭据的端点均未导入。见 `artifacts/playback-parity/d16-opt-in-calibration-20261201/live-output-import.json`。此候选变更了 Server/Infrastructure DLL，**没有替换或重启**现有八小时冻结，也不把后者的结果归给该候选。

原生旧冻结 → 独立候选 → 旧冻结另执行升级、强制中断、重启和回滚；脚本、既有轴设置、日志及存储卷仍可读。它不验证从两种桌面配置自动回滚到 NAS，也不验证所有旧配置字段。报告 `artifacts/playback-parity/d16-opt-in-calibration-20261201/native-upgrade-and-rollback.json`。

对同一导入流程增加 TCP/UDP 实线回滚，发现仅把桌面 IPv6 地址重写为 `[地址]:端口` 不够：旧 UDP 传输仅创建 IPv4 socket，手动连接返回 HTTP 502。后续候选按解析地址的协议族创建 UDP socket，域名保留 IPv4 优先且支持仅 IPv6 的解析结果；TCP/UDP 共享的端点解析向传输层传无方括号的主机名。原始失败报告保留，不把前一候选的 IPv6 配置读回当作网络通过。

新 Release 在两个部署标志下都分别向 TCP、UDP 回环对端输出连续 20 条 `L0400`、`L0599`，两目标采用不同机械行程且禁用的 R0 均未发出。IPv4 持久配置在旧 D13 进程回滚后仍产生同样的字节，再升级也不覆盖操作员文件；另对新 Release 直接实测 IPv6 TCP 和 UDP。报告在 `artifacts/playback-parity/d16-opt-in-ipv6-20261201/`。新 Release 于 2026-12-01 20:15:43（美东）单独开启默认固定单路 100 Hz TCP 八小时，60 秒预热后计量，预计 2026-12-02 04:17（美东）进入终态。较早的两个冻结继续独立运行；新的长跑不覆盖 UDP、实际执行导入期间的连续写入、NAS 或物理设备。

最新冻结的独立终态复核使用 `python3 tools/audit-playback-soak.py --strict <冻结目录>`。除原有时长、速率、延迟、路由与 RSS 阈值外，检查发布目录清单覆盖全体实文件、启动工具及程序集哈希、精确测量结束边界、每帧 `I` 直方图覆盖、发送/接收计数与 60 秒预热的差值、路由夹具及读回计数、采样跨度与最终资源/丢帧计数，并将两个退出码和自动审计绑定至同一终态报告哈希。仅有进度、报告未被包装器验收、或缺少正式发布清单时，均不能视为严格通过。统计读取的是 Linux 回环 TCP 接收汇总，并非物理设备或独立硬件逐帧时钟。

新 D16 IPv6 冻结在进行中已核对完整发布清单 **59 个文件**，严格结果仍 `pending`。旧目标速率和分轴终态只用于复验新测量规则，不追溯补造原发布清单，也不转移旧时长；更早无结束界限的精度试验被严格规则拒绝。预检见 `artifacts/playback-parity/d16-opt-in-ipv6-20261201/strict-audit-preflight.json`；2026-12-02 04:25（美东）单独复核新 D16 终态。

#### D16 IPv6 最终候选：同一冻结的逐帧与慢 TCP 复验（2026-12-01 美东）

直接加载八小时目录内的四个冻结程序集，锁定原版源码 `daf8e3aa5b6f67bea4b0ed7153ebdff30b79e0f1`。七组原始轨迹共 **426,364 条**，经不调用采集器的审计器逐条复算，覆盖插值、同步、回中、限制、固定 TCode、轮询以及 48 个动作源场景。轮询有 **78** 条可比编码、**6** 条原版缺时长而明确不可比；另验 17 个便携路由生产器 tick。独立虚拟时钟重放用户单轴 893 点脚本，**20,137** 个样本最大误差 **`9.55e-14`**；两种部署标志各收到 **16,897** 帧，约 100 Hz，预声明时间包络内各核对 **16,318** 帧，零越界、无早发，尾部稳定。这不是 Windows WPF 实测、真实 fnOS 或物理设备。原始轨迹和独立报告 `independent-source-live-and-motion-audit.json` 位于 `artifacts/playback-parity/d16-ipv6-final-oracles-20261201/`；复算使用 `tools/audit-frozen-playback-oracles.py --live --motion`（轮询采样用 `--verify-producer`）。

同一冻结的 A07 裸 TCP 在 1 秒／5 秒停读并 seek 后，恢复读取仍确实收到 **50／116** 条已排队旧指令；健康目标在停读窗口分别收到 **101／501** 帧。`tools/audit-stock-tcp-stall.py` 按 Linux `FIONREAD` 所取前缀的原始字节复算，不把半行或 seek 后生成的行计入。另跑协作接收端原型，有明确 fence/重新准入时模拟执行门拒绝了全部旧指令，两组分别准入 551／550 条新指令；这不是裸 TCP 修复，也不是硬件执行验证。两份审计均在同一证据目录，分别为 `a07-stock-independent.json` 与 `a07-cooperative-independent.json`。

#### D16 IPv6 最终候选的发布归档（2026-12-01 美东）

从同一工作树重新打包 Linux x64 / ARM64 自包含归档。解包后两种架构的 Core/Application/Infrastructure 与长跑冻结逐字节一致；各自 Server 的 2,615 个托管方法签名和方法体与冻结一致，25 个 Web 文件全部哈希相同。归档内 apphost 和 CoreCLR 的 ELF 架构分别核对正确。x64 从归档解包后直接以自包含 apphost 启动，通过 15 项 HTTP 检查；另在两种部署标志下直接执行同一个归档的 apphost，IPv6 TCP/UDP 的校准、输出和重启均通过。ARM64 只有归档静态验证，未执行。

`tools/check-fpk-pair.py` 独立核对实际 x86/arm 开发 FPK 的校验和、包内文件字节和权限，除了 manifest 的平台字段，其余包内内容一致。两包仍是 `${MFP_IMAGE:-multifunplayer:local}`，没有可验证的发布镜像 digest；没有在真实 NAS 安装、升级、回滚或连设备。证据和哈希索引在 `artifacts/deployment/d16-ipv6-final-20261201/deployment-scope-audit.json`。归档验收并不改变长跑的冻结范围或起算点。

#### D16 IPv6 最终候选：同一冻结的时钟、导航与速率（2026-12-01 美东）

同一冻结的原生进程，100 Hz 引擎分别驱动 20/50/100 Hz TCP 输出，各自 60 秒有界窗口得到 **1,200 / 2,999 / 6,000** 帧，平均 **19.9993 / 49.9917 / 99.9981 Hz**，100 Hz 档无合并。降采样仅在 20/50 Hz 档预期发生。A05 的 30 次显式 Internal HTTP seek，按客户端开始请求到首次正确方向 TCP 变化独立重算，p95 **13.37 ms**（门槛 40 ms）；不把这项算作真实外部媒体的事件到达延迟。D03 的三次进程内墙钟变化另有实读 HTTP `Date`，三路六窗口复算最大轴差 1 个 TCode 单位、最大间隔 31.12 ms，不改变宿主机时间。

D17 精确/模糊各 100 次，2,376 个请求、最慢 53.80 ms；三个真实 TCP 对端的单跑/并发六个窗口独立比对仍通过。D13 对相同冻结做源码和 API 双重复验；两个部署标志各复算 **60 个**导航决策，且原版来源对照有 **200 个**虚拟片段周期。导航测试第一次失败是复用单轴采集器误拒合法的仅 R0 帧；修正验收器后分别保留计数 2/3 条，不充作 L0，不改变播放代码。证据位于 `artifacts/playback-parity/d16-ipv6-final-timing-20261201/`，27 项同构建索引为 `candidate-gate-index.json`。未达到的真实 Windows、fnOS/设备和 A07 保持各自边界。

上述同冻结 A06/A08 原生短验已各自终止并通过独立审计。A06 预热 60 秒后实测 **600.005 秒**，**60,000** 帧、100.00011 Hz；p95/p99 间隔偏差 **0.9/1.0 ms**，最大间隔 **15.10 ms**。A08 原始四路各 **60,000** 帧，最坏 p95/p99 **1.0/1.6 ms**，最大间隔 **18.20 ms**，135 次路由回读一致；峰值采样 RSS **134.53 MiB**，停播稳定窗每路零命令。独立报告位于同目录的 `a06/independent-a06-audit.json` 和 `a08/independent-audit.json`。四路测试不是 NAS 容器测试，十分钟也不抵八小时。

#### D16 IPv6 最终候选：分轴、脚本库及局部输出协议（2026-12-01 美东）

同一冻结在 Linux 原生及同机 fnOS 标志分别跑了 12 个分轴、换资源、链接优先级、解除绑定及拒绝循环配置用例。两个标志各保留独立复算的 **242** 条已采样原始 TCP 行，编码值最大误差不超过 1 个 TCode 单位，轴集合一致。脚本库两个标志各得到 **93** 个唯一嵌套条目，调换根顺序仍保持 ID，旧别名、同名跨根、ZIP 和内容 API 通过；畸形/不可读分别实得 HTTP 400/403，CSV 仍不支持。另复验真实回环 TCP 更换脚本时同步关闭立即出线以及默认平滑切换。

同一冻结在 WebSocket 对端丢失时 UDP 仍连续实收 41 帧，替换 WebSocket 收到 42 条目标帧；稳定停止后两路静默。两个不同 Linux PTY 各收到 32 帧，File 的故障、重新打开/追加和停止静默通过。The Handy 只用本机 HTTP 模拟端：注入 503 后重新握手，未把连接密钥写入公开配置/API；Buttplug 的 4 项软件对端测试使用与冻结相同的 Core/Application/Infrastructure 程序集。原始证据与独立复算见 `artifacts/playback-parity/d16-ipv6-final-io-20261201/independent-io-audit.json`。这些不替代 A07、真实 fnOS NAS、厂商线上服务及物理设备实测。

#### D16 IPv6 最终候选：浏览器、命令流与 UI 刷新隔离（2026-12-01 美东）

实际 Chromium 在独立 Xvfb 显示器走未打开、前台、切后台、正常关闭四阶段，不模拟 `visibilityState`；从冻结输出的原始行复算整个连续窗口 **2,485** 帧、**100.00061 Hz**，最大接收间隔 **54.20 ms**，轴值误差在预声明 150 个 TCode 单位时基预算内（最坏 60）。隐藏后 WebSocket 停止接收，但冻结的独立 Internal 命名路由仍连续。实际认证 WebSocket 的序号样本复算：100/333 Hz 引擎约 **17.31 / 19.60 Hz** 推送，停止后无重复推送；333 Hz 不作 TCP 输出频率结论。桌面及手机视口的导航和片段控制用真实本地 API 与 TCP 验证，HTTP 外部源仅是协议夹具。见 `artifacts/playback-parity/d16-ipv6-final-web-20261201/independent-browser-audit.json`。A08 的真实 fnOS NAS 60 分钟和容器资源门槛仍未验收。

#### D16 IPv6 最终候选：片段循环、媒体失联和配置（2026-12-01 美东）

对同一冻结在 Linux 原生与同机 fnOS 标志分别验证 Internal、Jellyfin 协议夹具与 Emby 协议夹具，六组各 **100** 次片段循环。独立重算 Internal 时钟回绕、外部 HTTP seek 确认、窗间 TCP 命令和轴值范围；Internal 每完整间隔至少 14 帧，两个外部夹具各至少 32 帧。待确认时目标无输出，超时后的迟到样本无法解除阻断，清除片段后才恢复；外部 3.14 秒近界 seek 保持片段且暂停时不发，3.15 秒的书签 seek 清除片段。共 9 项协议／HTTP 正文超时测试和 1 项样本停滞→实线暂停→恢复测试通过，执行程序集与冻结相同。仅限软件协议夹具，不是厂商实际服务和物理 NAS；A07 已入裸 TCP 对端缓冲的旧命令仍无法撤回。

同冻结也验证了新配置 PCHIP、旧 Linear 保留、四种插值重启读回，并独立核对两种部署标志下 Smart Limit、允许脚本内回中及其负对照；逐目标范围检查 **366** 个采样帧，非法编辑不改变输出，合法修改 A 不更换或污染 B。见 `artifacts/playback-parity/d16-ipv6-final-media-20261201/independent-media-audit.json`。

#### D16 IPv6 最终候选：固定与轮询实线（2026-12-01 美东）

同一冻结的两种部署标志各执行 **100 次**固定模式切换，逐次检查只发变化的目标恰好发一条带 `I` 的新值，静态平台保持沉默，相同轴值的显式 seek 会重发；另一目标稳定连续发送且无 `I`，未丢帧、重连或合并。轮询每标志核对了 **8 个**窗口、**6 条**预期的原始命令：接入/解绑和换源后不重放旧事件、断开重连不回放历史、已知关键帧时长和各目标行程与独立重算一致；原版没有首段时长的情形明确静默。另保留并独立解析旁路固定输出的完整原始字节。证据 `artifacts/playback-parity/d16-ipv6-final-output-modes-20261201/independent-output-mode-audit.json`。范围仍是软件回环，不计作 A07、真 Windows、NAS 或机械实测。

#### Windows 原版回传单 ZIP（2026-12-01 美东）

`windows-x64-parity-capture-and-return.zip` 保留原固定提交包的 30 个文件的原始字节，另加入中文步骤、脱敏设置模板和 `tools/export-windows-parity-return.ps1`。用户正常关闭 WPF 后可将三份轨迹、实际播放脚本、脱敏设置及完整性回执打成一个 ZIP；模板不视为实际配置。`tools/verify-windows-playback-capture.py --bundle` 仅接受这六个固定成员，拒绝额外路径、重复/穿越项、超限与校验不符，然后仍以独立的 Windows DLL 指纹、已知脚本、原始采样时标和同冻结 Linux Replay 严格比较。

Linux 对传输封装与重放用明确标记的五帧合成夹具复验通过；把该合成包送到固定真实 Windows 入口被拒绝，尚未收到真实回传 ZIP 时返回 2（待外部数据）。此 Linux 宿主未执行 PowerShell 导出器或 WPF，不能把封装测试作为 Windows 采集通过。交付物和结果位于 `artifacts/playback-parity/d16-ipv6-windows-handoff-20261201/`。
