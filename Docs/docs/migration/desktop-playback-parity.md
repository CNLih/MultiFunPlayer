---
sidebar_position: 3
title: 原版播放差异、功能同步与验收标准
description: Windows 桌面版与 Web/Linux/fnOS 版的播放差异清单、实施顺序及可复现验收要求。
---

# 原版播放差异、功能同步与验收标准

更新日期：**2026-11-10**。面向接手实现、测试和部署的 AI 与维护者。

**当前 NAS 版尚未达到原 Windows 桌面版的完整播放一致性。** 两者共享脚本解析和关键帧插值等基础实现，
但使用不同的播放循环、轴状态处理和输出调度。服务运行正常、测试通过、设备能够连接，均不等于动作与原版一致。
本文给出差异和后续验收要求；标为“待验收”的项目不能作为已完成能力对外声明。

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
| D11 / P0→P1 | TCP 等支持固定/轮询输出；TCode 时间参数、精度、仅发送变化值和时间处理选项 | **同源格式化、调度不同**：当前限速层通常附加配置周期；桌面固定输出使用实际 elapsed；PolledUpdate 未完整对应 | P0 对齐固定输出和 TCode 时间语义；P1 补齐轮询模式及对应选项；慢设备不能积压并重放过时动作 | S03、S04 |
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

