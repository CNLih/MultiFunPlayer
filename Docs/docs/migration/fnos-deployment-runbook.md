---
sidebar_position: 2
title: fnOS 安装部署与故障修复交接
description: 给接手 AI 的 MultiFunPlayer 镜像、FPK、桌面入口、数据恢复和验收操作记录。
---

# fnOS 安装部署与故障修复交接

更新日期：**2026-11-10**。本文根据 `192.168.1.103` 的实际部署整理，面向接手本仓库的 AI 和维护者。
它记录已验证的方法及失败原因；地址、版本、数据库 ID、用户 ID 和历史路径都必须在下一次操作前重新核对。
不包含 SSH 密码、NAS 密码或 API 令牌。
第 1–10 节保留 10 月 30 日安装记录；当前镜像及本地演示模式故障修复见第 11 节。
播放行为与 Windows 原版的差异、同步任务和独立验收要求见
[原版播放差异、功能同步与验收标准](./desktop-playback-parity.md)。本文的部署成功不代表播放一致性已通过。

## 1. 接手时先读这些结论

1. **镜像与 FPK 是两个交付物。** 镜像包含 Server 与 Web SPA；FPK 包含安装声明、Compose、生命周期脚本、图标和入口配置。复制 FPK 到 NAS 不等于安装，替换镜像不等于更新安装登记。
2. **必须使用飞牛安装器完成 FPK 登记。** 手动复制 `/var/apps`、启动 Docker，甚至补一条应用数据库记录，都不能代替完整安装。
3. **不要仅凭 `appcenter-cli list` 的 `running` 宣布成功。** 同时核对真实容器、镜像 ID、持久化写权限、应用中心操作和桌面图标；双击图标确实打开应用后才算入口验收通过。
4. **卸载前备份数据及密钥。** 本机实测卸载会清理应用数据、安装目录和 `multifunplayer:local` 标签。不能依据“用了持久化目录”推断卸载不会丢数据。
5. **部署身份必须可追溯。** 记录 Git HEAD、未提交改动、镜像 ID、FPK SHA-256 和发布文件哈希；相同 `0.1.1` 包版本可能对应不同镜像或工作区内容。
6. **先判断当前部署形态，再决定操作。** 没有 Compose 标签的手工容器与飞牛管理的容器不同；不要直接克隆手工容器后宣称已经完成 FPK 部署。
7. **保留已有授权、配置和用户改动。** 不重置工作区，不输出完整带密钥的 Env，不把旧会话中的脚本目录当成当前授权目录，也不为了图标随意扩大到所有用户可见。
8. **命令失败立即检查后置条件。** 本机 `appcenter-cli` 曾打印错误却返回退出码 0；脚本应同时检查日志、登记、实际容器和健康状态。

## 2. 本次完成后的实际状态

| 项目 | 2026-10-30 验证结果 |
| --- | --- |
| NAS / SSH 用户 | `192.168.1.103` / `admin`，凭据另行安全提供 |
| fnOS / Docker / Compose | `1.2.0505` / `28.5.2` / `2.40.3` |
| appcenter-cli / fnpack | `1.0.1` / 本地打包使用 `1.2.3` |
| 飞牛桌面 | `http://192.168.1.103:5666/` |
| 应用地址 | `http://192.168.1.103:8081/`，容器内部端口 `8080` |
| 源码基线 | `daf8e3aa5b6f67bea4b0ed7153ebdff30b79e0f1`，另含本次未提交的 Web 修复 |
| FPK | `0.1.1`；已通过 `appcenter-cli install-fpk ... --volume 1` 正式安装 |
| 镜像标签 | `multifunplayer:local` 与 `multifunplayer:update-20261030-014621` |
| 运行方式 | fnOS 管理的 Compose 项目，项目名 `multifunplayer` |
| 容器用户 | `988:984`；这是本机安装器分配结果，不能照搬到其他机器 |
| 健康与入口 | `healthy`；官方停用/启动成功；管理员桌面图标可见，双击打开 iframe 成功 |
| 数据 | 恢复了重装前快照中的 3 个文件，并逐文件核对哈希；四个持久化根目录写入检查通过 |
| 脚本基线 | 本轮开始时脚本列表为 0；没有擅自恢复旧会话中的外部目录映射 |

本次镜像 ID：

```text
sha256:af11d3f4e5d15b8aaffd92d6ddcade95497d4798301ab4a6210b420bb1be7cbb
```

本次 FPK SHA-256：

```text
841f9c76ec85046489fac3f4d7aa62aff6dcc9614e2c64da53286210525bb346
```

本次导出镜像归档 SHA-256：

```text
cf9b4b216d7edd469a6b264417cd76b854c59d7b601a84f7207a58961eb3a3cd
```

“最新代码”在本次记录中指上述工作区内容，不能据此推断未来远端分支也是这个提交。
下次如要求远端最新代码，先检查 remote/branch 并 fetch、比较差异，再合并部署；保留未提交改动。

## 3. 文件与数据在哪里

| 位置 | 用途 |
| --- | --- |
| 仓库根目录 `Dockerfile` | 合并 Server + Web 的标准多阶段镜像构建 |
| `deploy/fnos/fnpack/manifest` | 真正的 FPK manifest；旁边旧 JSON manifest 仅用于仓库静态契约 |
| `deploy/fnos/fnpack/app/docker/docker-compose.yaml` | 飞牛管理的容器配置 |
| `deploy/fnos/fnpack/app/ui/config` | 桌面入口与 iframe 配置 |
| `deploy/fnos/fnpack/app/ui/images/` | `icon_64.png`、`icon_256.png` |
| `deploy/fnos/fnpack/cmd/` | 安装、配置回调、状态探测、脚本目录映射 |
| `/vol1/1000/program/multifunplayer.fpk` 及 `.sha256` | NAS 上发布的安装包与校验文件 |
| `/vol1/1000/program/mfp-latest.tar` 及 `.sha256` | NAS 上发布的镜像归档与校验文件 |
| `/var/apps/multifunplayer/` | fnOS 安装入口、manifest、cmd 和各目录的符号链接 |
| `/vol1/@appcenter/multifunplayer/` | 安装后的应用内容，含 `docker/` 和 `ui/` |
| `/vol1/@appdata/multifunplayer/` | `config`、`keys`、`scripts`、`logs` 与外部目录映射入口 |
| `/vol1/@appconf/multifunplayer/`、`@appmeta` 等 | 安装器维护的其他应用目录；为空不一定异常 |
| `/var/log/apps/multifunplayer.log` | 应用安装与启动日志 |
| `/var/log/trim_app_center/{info,error}.log` | 应用中心安装、卸载及登记故障日志 |

`config` 保存业务配置和认证状态；`keys` 保存 ASP.NET Data Protection 密钥；`scripts` 保存托管脚本；`logs` 保存日志及 File 输出。
恢复配置时也要恢复配套密钥。不要只备份镜像。

本次备份与证据：

```text
NAS 工作目录：/vol1/1000/program/mfp-update-20261030-014621
NAS 初始备份：/vol1/1000/program/mfp-backup-20261030-014621
正式重装前备份：上述备份目录/before-official-install
本地构建与验收：artifacts/deploy-20261030
```

重装前备份包含 `appdata.tar.gz`、`data-hashes.json`、容器 inspect、安装文件归档、应用中心数据库备份
`appcenter-before-repair.dump`、原应用记录以及 `legacy-paths/` 中保留的目录。
备份含配置和密钥，应保持仅维护者可读，不提交 Git。

## 4. 部署前检查

### 4.1 开发机

```sh
git status --short
git rev-parse HEAD
git log -5 --oneline
./build.sh doctor
```

确认 `.NET` 和 Node 在 `PATH` 中；本次使用 `~/.dotnet` 与 `~/.local/mfp-node/bin`。
只调用绝对路径的 dotnet 可执行文件仍可能使 MSBuild 子进程找不到它。
不要把开发机用户名或临时工具目录写入通用构建脚本。

### 4.2 NAS

使用有时限的 SSH 连接，提升权限后执行 Docker/安装操作；不要把密码放进命令参数或日志。
`admin` 的 `/home/admin` 不存在会输出 chdir 提示，本机该提示没有阻止连接。

以下是只读检查示例：

```sh
appcenter-cli list
appcenter-cli status multifunplayer
docker inspect --format '{{.Id}} {{.Image}} {{.Config.User}} {{.State.Status}}' multifunplayer
docker inspect --format '{{json .Config.Labels}}' multifunplayer
docker inspect --format '{{json .Mounts}}' multifunplayer
cat /var/apps/multifunplayer/manifest
readlink -f /var/apps/multifunplayer/target
readlink -f /vol1/@appdata/multifunplayer/authorized-scripts
curl --noproxy '*' --fail --max-time 5 http://127.0.0.1:8081/health/live
```

完整 inspect 可能包含令牌，保存到权限 `0600` 的备份文件，避免直接打印。
记录实际端口、网络、设备、重启策略、资源限制、环境变量、挂载、目录所有者及外部目录授权。
有 `com.docker.compose.project=multifunplayer` 才说明当前容器带有相应 Compose 项目标记；还需要验证飞牛能管理其生命周期。

## 5. 从源码产出镜像与 FPK

### 5.1 先检查和修复当前源码

按改动范围运行必要检查。完整便携检查入口是 `./build.sh test --browser`，单项命令例如：

```sh
npm run typecheck --prefix Source/MultiFunPlayer.Web
npm run check:static --prefix Source/MultiFunPlayer.Web
npm run build --prefix Source/MultiFunPlayer.Web
dotnet test Source/MultiFunPlayer.Server.Tests/MultiFunPlayer.Server.Tests.csproj -c Release
dotnet test Source/MultiFunPlayer.Application.Tests/MultiFunPlayer.Application.Tests.csproj -c Release
npm run test:e2e --prefix Source/MultiFunPlayer.Web -- --project=chromium
./build.sh package validate
```

本次新代码的问题在部署前已修复：

- 状态枚举使用有效的 `connecting`，而非不存在的 `busy`。
- 校准保存调用实际存在的 `store.updateDeviceAxes`。
- 校准按钮模板使用 `${t(...)}` 插值，避免输出字面量 `{t(...)}`。
- 空数组 Proxy 会使 `map`/`some` 跳过导航项，改为直接使用 `getRoutes()`。
- 切换语言时刷新导航标签及语言按钮。

改动位于 `Source/MultiFunPlayer.Web/src/main.ts`，回归用例位于
`Source/MultiFunPlayer.Web/tests/language-calibration.spec.ts`。这些修复已进入本次镜像，但未代用户提交 Git。
界面翻译仍有未覆盖文字，不应宣称全部界面已汉化。

### 5.2 构建

从仓库根目录执行，用时间戳隔离本轮产物：

```sh
set -Eeuo pipefail
mfp_run_id=$(date +%Y%m%d-%H%M%S)
mfp_out="artifacts/deploy-$mfp_run_id"
./build.sh package server portable --output-dir "$mfp_out/server"
FNPACK=/path/to/fnpack ./build.sh package fnos x86 --output-dir "$mfp_out/fnos"
docker build --platform linux/amd64 -f Dockerfile -t "multifunplayer:update-$mfp_run_id" .
```

`x86` 对应 `linux/amd64`，`arm` 对应 `linux/arm64`。本次只验证了 x86 NAS，不能外推 ARM 和物理串口。
使用官方 fnpack；`build-fpk.sh` 会复制模板、修正 `cmd` 可执行权限、打包并运行 FPK 校验。
不要把没有执行权限的临时目录直接交给安装器；此前出现过 `install_init: permission denied`。

如果开发机没有 Docker，可将已发布的 `server/publish/` 传到 NAS，在 NAS 构建运行时镜像。
本次采用根 `Dockerfile` 的 runtime 阶段、相同固定基础镜像、用户、busybox 健康探测与入口，仅将
跨阶段 COPY 改成复制已发布目录。记录生成的 `Dockerfile.runtime` 和发布文件哈希，避免凭手写简化镜像丢失运行契约。

FPK 构建不会把业务镜像一起装入 NAS。默认 Compose 引用 `multifunplayer:local`，安装前必须在目标 Docker 中加载或构建对应镜像。
通过私有环境文件设置 `MFP_IMAGE` 时，验证安装器实际采用的值，不把它只留在当前交互 shell 中。

### 5.3 传输与校验

保留唯一镜像标签，再准备安装器默认使用的标签：

```sh
docker tag "multifunplayer:update-$mfp_run_id" multifunplayer:local
docker save -o mfp-latest.tar multifunplayer:local "multifunplayer:update-$mfp_run_id"
sha256sum mfp-latest.tar > mfp-latest.tar.sha256
```

逐台检查 FPK 和镜像归档校验；FPK 校验文件由构建脚本生成。需要跨机加载时执行 `docker load -i ...`。
先写入本轮 staging 目录，校验成功后再原子替换 `/vol1/1000/program/` 下的发布文件，旧文件放入唯一备份目录。
不能只看标签；比较 `docker image inspect` 的 ID 与最终容器的 `.Image`。

## 6. 正式安装与重装顺序

### 6.1 安装前备份

为本轮创建新的备份目录，不能覆盖上次备份。NAS root shell 示例：
先在该 shell 中将 `mfp_run_id` 设置为本轮产物使用的唯一编号；开发机变量不会通过 SSH 自动传入。

```sh
test -n "${mfp_run_id:?请设置本轮编号}"
umask 077
mfp_backup="/vol1/1000/program/mfp-backup-$mfp_run_id"
mkdir "$mfp_backup"
docker inspect multifunplayer > "$mfp_backup/container-inspect.json"
```

首次安装无旧容器时跳过 inspect。已有实例先从飞牛停用，再确认实际容器已经停止；若原来是手工容器，飞牛停用可能无效，必须核对实际 Docker 状态。
停止成功后，对数据制作包含 ACL/扩展属性的快照，并记录文件哈希：

```sh
tar --acls --xattrs -czpf "$mfp_backup/appdata.tar.gz" \
  -C /vol1/@appdata multifunplayer
```

同时备份已安装文件、实际环境变量、旧镜像标签及外部目录授权信息。tar 默认保留符号链接；不要加 `--dereference`，也不要把外部脚本库误当作可随应用删除的数据。
恢复点必须在**本次停机后**产生，不能用几个小时前的快照替代。

### 6.2 安装器在本机的实际行为

| 操作 | 实测行为与处理 |
| --- | --- |
| `install-fpk` 指向已有应用 | 会提示已经安装，不能把它当作覆盖升级成功 |
| `install-local --dir ... --volume 1 --autostart no` | 曾自动先卸载再安装，不能用于未经备份的试探 |
| 不提供卷参数 | 曾报 `Volume is unavailable`，卸载后的 CLI 还发生过崩溃；明确指定目标卷 |
| 卸载 | 可能移除数据目录、安装文件和 `multifunplayer:local`，并影响外部目录 ACL |
| 安装完成提示“请执行 start” | 本机容器实际上已运行；恢复数据前仍要检查并停用 |
| 命令退出码 0 | 不保证成功；曾同时输出 `code 10000` 或 `10390` |

全新安装，或已安全完成旧版卸载后：

```sh
# 如刚卸载过，必须重新确认并恢复默认标签。
docker tag "multifunplayer:update-$mfp_run_id" multifunplayer:local
appcenter-cli install-fpk /path/to/multifunplayer.fpk --volume 1
```

保留唯一版本标签；必要时用隔离测试容器持有新镜像，避免卸载时误移除唯一可用版本。
如果旧实例是手工启动、与安装器将创建的 `multifunplayer` 同名，先停止并改名保存，关闭它的自动重启，避免名称冲突及重启后抢占端口。
已由 Compose 管理的旧容器可能被卸载器移除，不能把“改名保留”当成充分备份。

### 6.3 恢复数据和权限

1. 检查新容器的 `.Config.User`；本次正式安装从手工容器的 `10001:10001` 变为 `988:984`。
2. 通过 `appcenter-cli stop multifunplayer` 停用，确认 Docker 的 `Running=false`。
3. 将新安装自动生成的初始数据另存，再恢复原 `config`、`keys`、`scripts`、`logs`，核对文件哈希。
4. 按**实际容器 UID:GID**修复恢复文件的所有者。不要用登录用户的主组代替，不跟随符号链接递归修改外部 NAS 文件夹。
5. 保留安装器生成的目录授权结构；根据当前有效授权恢复映射，不能盲目复制历史 symlink。
6. `appcenter-cli start multifunplayer`，检查健康、写权限及应用中心状态。

“HTTP 正常”并不能证明保存功能正常。此前四个数据根目录为 `root:root 0755`，非 root 容器能启动，却无法写入。
可以在 `/config`、`/keys`、`/scripts`、`/logs` 内各用唯一临时文件执行创建和删除，所有检查必须由容器默认用户运行。
不要用 `docker exec -u root` 验证业务用户权限。

### 6.4 仅更新镜像时

已有完整 FPK 安装时，先确认官方管理关系、持久化目录与环境，然后按照该安装的 Compose 配置重建服务。
**仅 `appcenter-cli stop/start` 或重新打上 `local` 标签不会必然重建容器。** 必须验证 `.Image` 已变更。
重建时要保留 fnOS 注入的 `TRIM_*`、业务 Env、Compose 项目名、设备和挂载；安装目录未必存在可直接复用的 `.env` 文件。
不要在缺少这些变量时裸跑 `docker compose up`，也不要用无 Compose 标签的 `docker run` 替代正式安装。
如果 FPK 的 manifest、入口、生命周期或资源声明也变了，仍需走包安装/升级流程，不能只替换文件。

## 7. “服务正常但没有图标”的排查与本次修复

### 7.1 先确认文件和可见性

源项目必须包含以下匹配关系：

```text
manifest:
  appname = multifunplayer
  desktop_uidir = ui
  desktop_applaunchname = multifunplayer.Application

app/ui/config:
  .url["multifunplayer.Application"]
  icon = images/icon_{0}.png
  type = iframe
  port = 8081
  url = /
```

检查实际安装后的 UI 配置和 64/256 图标是否存在、可读。`allUsers=false` 是管理员可见配置，不应为恢复管理员图标直接改成 `true`。
检查 `noDisplay`、入口 ID、端口及浏览器用户权限。官方入口规范见
[飞牛应用入口](https://developer.fnnas.com/docs/core-concepts/app-entry/)。

管理员刷新或重新登录后仍不见图标，再检查应用中心详情及实际安装记录。
图标更新可能延迟几秒，应使用有超时的等待，而非刷新一次便认定失败。

### 7.2 本次异常不是缺 PNG

本轮发现：

- UI 文件和 PNG 都存在，应用列表显示 `0.1.1 / running`。
- 容器却是没有 Compose 标签的手工实例；安装目录和数据库内容不一致。
- 应用中心返回 `isOpen=false`、`isStartStop=false`、`isUninstall=false`，点击详情报错。
- 数据库存在不完整的 `app`、`app_service` 和旧 `app_package` 记录，但缺少 `app_open` 与对应环境信息。
- `appcenter-cli uninstall` 报 `10390`，stop 报 `10000`。

数据库字段 `app.is_stop`、`app.is_uninstall` 在此控制能否停用/卸载，**不是当前进程是否停止/已卸载**。
仅将它们改为 `true` 仍未修复缺失的安装信息；不要把这种字段修补当成完整解决方案。
正常安装后 `app_shortcut` 仍可以没有记录，桌面图标照常出现；不能根据该表为空就手工插入快捷方式。

### 7.3 正常安装器无法处理残留时的恢复路径

这是本机已验证的异常恢复记录，不是每次部署都执行的步骤：

1. 停止真实容器，保存最新数据、哈希、安装目录和原容器配置。
2. 将应用中心 PostgreSQL 数据库完整导出到仅 root 可读的文件，再保存目标应用的相关行。
3. 只读检查 schema 和目标应用的关联；表结构和 ID 每次都需重新查。本机原记录是 `app.id=12`，重新安装后变为 `13`，这些数字不能复用。
4. 在确认正常 stop/uninstall 不可用后，把目标应用残留目录移到本轮备份的 `legacy-paths/`，不直接删除。确认旧容器停止且已让出名称。
5. 在事务中仅清理已备份且核实的目标应用残留记录。本次涉及其 `app_service`、`app_package`、`app` 三行；其他应用未修改。
6. 重新确认新镜像及 `local` 标签，执行官方 `install-fpk --volume 1`，由安装器建立完整登记和容器。
7. 停用新实例，恢复数据与正确所有者，再启动并完成桌面验收。

只读诊断示例，在 NAS root shell 执行：

```sh
runuser -u postgres -- psql -d appcenter -c \
  "SELECT id,app_name,status,install_type,is_stop,is_uninstall FROM app WHERE app_name='multifunplayer';"
runuser -u postgres -- psql -d appcenter -c \
  "SELECT * FROM app_open WHERE app_id=(SELECT id FROM app WHERE app_name='multifunplayer');"
```

数据库备份用 `pg_dump -Fc appcenter`，让 root shell 将标准输出写入保护目录：

```sh
umask 077
runuser -u postgres -- pg_dump -Fc appcenter > "$mfp_backup/appcenter-before-repair.dump"
```

不要打印 `app_env.v` 或整个数据库到对话；不要清空整个应用中心；不要手工伪造新的安装记录。
本次恢复脚本保存在本地证据目录，仅作审计记录，包含历史 ID/路径，**不能直接重跑**。

## 8. 生命周期与外部脚本目录

FPK 的 `cmd/main start|stop` 返回成功，由飞牛资源管理器执行 Docker 生命周期。
`status` 使用带时限的本机 HTTP `/health/live` 检测，返回 `0` 表示运行、`3` 表示未运行。
包用户不能访问 Docker socket；曾用 `docker inspect` 探测导致应用实际运行而飞牛判断异常。
不要通过给包用户 Docker 管理权限来绕过这个问题。

`sync_script_access` 读取 `TRIM_DATA_ACCESSIBLE_PATHS`，将第一个授权目录映射到
`authorized-scripts`，再只读挂载到容器 `/scripts/external`。未授权时使用 `authorized-scripts-empty` 占位。
映射改变后需要重启，使 bind mount 指向新位置；NAS 授权 ACL 和 symlink 两者都要检查。
当前只挂载第一个授权目录，不能因为 UI 记录了多个授权路径便宣称全部目录已挂载。

本次开工时 `authorized-scripts` 是实际空目录，脚本 API 也是 0。旧会话曾使用
`/vol2/1000/OSR/script`，但本轮没有该授权，不应自动恢复或递归修改它的权限。
安装回调会把挡住 symlink 的旧实目录另存为 `.stale.*`；处理这些目录前先确认其中是否有用户数据。

## 9. 验收、回滚与交付证据

### 9.1 完成条件

- FPK 与镜像归档校验通过；实际镜像 ID 与构建产物一致。
- 安装文件对应本轮 FPK；实际容器带正确 Compose 项目标签并由飞牛管理。
- Docker `healthy`，健康、页面及所需 API 正常；受保护接口使用既有认证，不能为通过验收临时关闭认证。
- 四个持久化目录可由实际业务用户写入；恢复文件哈希一致，重启后配置仍在。
- `appcenter-cli stop/start` 真实控制容器，应用中心提供正常打开、停用、卸载入口。
- 登录飞牛管理员桌面，等待图标出现并双击，确认 iframe 加载实际服务；仅测试 `:8081` 不算桌面验收。
- Web 六个导航项、直接进入设置页、语言切换及刷新保持正常；不向生产真实输出设备发送测试动作。
- 清理临时测试容器、临时凭据，保留回滚备份和构建证据。

完整黑盒验收脚本 `tools/run-target-acceptance.py` 会写入测试资源并执行播放等动作，优先在同镜像的隔离临时容器中运行。
临时容器绑定回环地址、使用独立数据目录或 tmpfs、单独令牌，避免连接生产设备。
生产验收以读取、浏览器入口和必要的持久化检查为主。

本次通过：Server 57 项、Application 12 项、打包检查 130 项、桌面 Chromium 原 7 项及新增 2 项、隔离容器 API 验收 15 项。
新增用例最初误以为所有标题均已汉化，修正预期后两项通过；原 7 项此前已通过。这不是手机视口或全平台硬件验收。

浏览器环境排障：本次 Chromium 缺 `libnspr4`/`libnss3`，将匹配系统的软件包解压到临时目录并设置
`LD_LIBRARY_PATH` 后可运行，无需改 NAS。预览端口问题还受代理变量影响；使用空闲 `MFP_PLAYWRIGHT_PORT`，检查并排除回环请求走代理。
截图中文字方框可能来自测试宿主缺中文字体，结合 DOM 文本和图标本身判断，不能直接归因于 NAS 页面故障。

### 9.2 回滚

1. 停止本轮真实实例并确认端口释放；保留失败现场和日志。
2. 确定要回到哪个数据快照与镜像版本，不把旧镜像直接连接到已经不兼容的新配置。
3. 镜像问题可恢复已验证的旧镜像及对应运行配置；正式 FPK 回滚仍通过安装器恢复登记，再恢复匹配数据。
4. 如恢复旧手工容器只能算临时恢复服务，不能宣称应用中心与图标已恢复。
5. 不直接恢复整个 `appcenter` 数据库覆盖其他应用的新状态；数据库备份用于有针对性的恢复。
6. 完成相同的健康、持久化、官方生命周期与桌面入口检查。

本次保留了停止状态的 `multifunplayer-rollback-20261030-014621` 和
`multifunplayer-pre-fpk-20261030-014621`，自动重启已关闭。
**这些旧容器的 bind 路径可能已被正式安装器重建，不能直接启动它们作为数据恢复。**
先恢复匹配数据和所有者，再依据备份配置选择回退方式。

### 9.3 本次证据文件

本地 `artifacts/deploy-20261030/` 中主要有：

| 文件 | 证明内容 |
| --- | --- |
| `build-provenance.json` | Git 基线、工作区修改、FPK 哈希、发布文件哈希 |
| `official-install-verification.json` | 正式安装后的镜像、Compose 项目、UID:GID、健康、API 和数据恢复 |
| `fnos-desktop-verification.json` | 桌面图标可见、双击打开 iframe、六个导航项 |
| `fnos-desktop-installed.png`、`fnos-launch-verified.png` | 真实飞牛桌面与应用入口截图 |
| `production-browser.json`、`production-zh.png` | 最新 Web 的设置路由、语言切换与刷新验证 |
| `canary-acceptance.json`、`canary-build.json` | 同一镜像的隔离 API 验收及镜像身份 |
| `test-*.log`、`build-*.log` | 构建与测试日志；读取具体通过/失败项，不只看文件存在 |

这些文件是本地/目标机运行产物，可能被 Git 忽略；交接前确认文件仍可访问。
较早的 `deployment-result.json` / `deployment-verification.json` 记录的是正式安装前的手工容器阶段，
最终状态以 `official-install-verification.json` 和桌面验收为准。

## 10. 给下一个 AI 的执行摘要

先重新确认目标、源码与实际部署状态；构建测试并记录身份；备份停止后的数据；准备新镜像和 FPK；
通过飞牛完成安装或有依据的升级；恢复数据与实际容器用户权限；验证官方启停、数据写入及桌面双击入口；
最后报告镜像/包版本、访问地址、验证结果、备份位置和仍未验证的范围。

其他参考：

- [当前使用、测试、运行与部署](./current-usage-testing-deployment.md)
- [Web 运行维护](./web-operations.md)
- [飞牛 fnpack](https://developer.fnnas.com/docs/cli/fnpack/)
- [飞牛 appcenter-cli](https://developer.fnnas.com/docs/cli/appcentercli/)
- [飞牛应用入口](https://developer.fnnas.com/docs/core-concepts/app-entry/)

## 11. 2026-11-10：桌面入口误显示本地演示模式

### 11.1 现象与根因

`:5666` 是飞牛桌面；MultiFunPlayer 图标是已安装 FPK 注册的 iframe 入口，指向
`http://192.168.1.103:8081/`，没有 `demo=1` 参数。本次不是图标指向错误，也不是 FPK 丢失。

故障时 `/health/live`、`/health/ready` 和其他多个 API 均返回 200，容器仍为 `healthy`，
但 `/api/v1/media-sources` 超过 45 秒没有响应，浏览器卡在初始化。
旧前端先显示模拟数据，全部 API 加载完成后才切换真实数据，因此出现“本地演示模式”。
**健康检查正常不能排除业务接口死锁；应逐个检查初始化请求，并设置请求时限。**

后端的 `MediaSourceRegistry` 在持有非重入锁时同步触发 `Changed`；
`RuntimeRoutingRegistry` 的处理函数立即刷新自动脚本匹配，调用 `GetClock` 再次获取同一把锁，造成死锁。
移除了这个同步回调，复用既有 `RuntimeRouteTicker` 的队列通知刷新绑定，并保留 tick 期间到达的唤醒通知。
前端改为普通入口显示连接中或连接失败；只有显式 `?demo=1` 才显示演示数据。

### 11.2 部署与验证

本次仅更新 Server/Web 镜像，FPK 内容和安装登记没有变化，无须卸载或重新安装 FPK。
先在同镜像的临时隔离容器验收，再通过飞牛停止生产容器，备份数据，以已安装的 Compose 重建。
从旧容器读取实际 UID:GID、端口、数据根目录和业务环境变量，保留 Compose 项目名及授权挂载。
`app_env` 没有自定义记录并不代表安装损坏，不应据此修补应用中心数据库。

验证结果：

- Server 测试 59 项通过，包括精确/模糊自动匹配下的连接、断开和媒体源列表响应。
- 桌面 Chromium 13 项、手机 Chromium 新增连接状态用例 2 项通过；Web 类型、静态检查和构建通过。
- 新镜像临时容器的 API 黑盒验收 15 项通过；临时容器已删除。
- 生产 `/api/v1/media-sources` 约 1 毫秒返回；原有 1 个媒体源、1 个输出目标、1 条路由保留。
- 停机后备份的 5 个配置文件哈希全部一致；容器 UID:GID `988:984`、绑定挂载及端口保持一致。
- Docker `healthy`、飞牛应用状态 `running`；登录 `:5666` 桌面双击图标，iframe `:8081/` 显示 `Server API connected`，没有页面异常。

当前外部目录已经挂载 `/vol2/1000/OSR/script`，其中有 93 个可读脚本文件。
由于 `/scripts` 递归扫描与 `/scripts/external` 显式根目录重叠，脚本 API 当前有 186 条记录；
这是另一个重复索引问题，本次未修改。不能把 API 条数当成不同文件数，也不要用修改目录权限解决它。

### 11.3 当前交付物与回滚

| 项目 | 本次记录 |
| --- | --- |
| 镜像标签 | `multifunplayer:local`、`multifunplayer:fix-20261110-003654` |
| 镜像 ID | `sha256:f33fa31399a78b63a0cb907fac33f1fdc77c65d429277b601e1e114ffb6af229` |
| 镜像归档 | `/vol1/1000/program/mfp-latest.tar`，已更新为修复镜像 |
| 归档 SHA-256 | `c4edcf29f1ebcc1a2dbd7b4cb7830d6b21bb752f3c0f2ff8bdc7898754d2910d` |
| FPK | 仍为正式安装的 `0.1.1`，SHA-256 见第 2 节 |
| NAS 构建与验收 | `/vol1/1000/program/mfp-fix-20261110-003654/` |
| NAS 回滚备份 | `/vol1/1000/program/mfp-backup-20261110-003654/`，仅 root 可读 |
| 回滚镜像标签 | `multifunplayer:rollback-20261110-003654` |
| 本地证据 | `artifacts/deploy-20261110/` 中的构建信息、生产/API/桌面验收及截图 |

备份包含旧容器 inspect、旧 Compose、停止后的 appdata 归档、配置哈希和旧镜像归档。
数据归档保留 ACL/xattr，不跟随外部脚本目录符号链接。镜像归档先写临时文件，再原子替换发布文件。
如需回滚，使用已备份镜像及原环境通过同一已安装 Compose 重建，再核验实际 `.Image` 和业务接口。
不要直接重跑本次证据目录中的脚本，它们含固定时间戳与路径。
