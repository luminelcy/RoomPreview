# RoomPreview

`gogh Focus with Your Avatar` 的 MelonLoader 联机装修 Mod：让房主和客人在**任意房间槽位**里实时看到同一套家具布置。

> 当前源码版本：**d280**（2026-12-15）。对应构建 `RoomPreview.dll` SHA256 前 12 位 `709F5D8B5625`（824,320 B，0 警告 0 错误）。
> 状态：已完成原生 RVA / IL2CPP interop 核对、真实存档数据校验和双端协议状态机模拟（15/15）；**尚未在双人真机联机中实测**。

## 功能范围

- 双端实时同步已放置家具：新增、移动、删除、旋转、缩放、`VerticalOffset`、`RotationSpeed`
- 父级（叠放/挂到另一件家具）与摆放区域（zone）变更，包括拆回顶层
- 自定义材质颜色 / 亮度 / 贴图参数与清除
- 房主权威 + 摘要对账自愈（漏包、晚进房、快照较旧时自动收敛）
- 保存保护：客机本地存档由 `SaveFileGuard` 监控并回滚，避免污染客机原存档

不在当前范围：

- 贴纸不同步（只同步材质；带贴纸家具改色后的贴纸叠加仍待真机确认）
- 房间级数据不同步（墙/地/天花板贴图、BGM、灯光、相机、子化身列表）
- 客机不做本地持久化保存；编辑结果由房主保存

## 源码结构（35 个 C# 源文件 + 项目文件）

| 文件 | 作用 |
|---|---|
| `FurnitureSync.cs` | 联机同步核心：协议收发、状态机、摘要对账、自定义材质、重试与幂等（约 10,100 行） |
| `P20.cs` | 客机从快照恢复房间并自动进入编辑模式的流程（支持 0 件空房间） |
| `GameBridge.cs` | IL2CPP / Unity / 游戏运行时反射与互操作封装 |
| `RoomPreviewMod.cs` | MelonLoader 入口、生命周期、配置与热键 |
| `RoomProbe.cs` | 房间/槽位探测与读档校验 |
| `EnterRoom.cs`、`EnterOverlay.cs`、`ConfigHook.cs`、`VarsPatch.cs` | 房间进入、UI 覆盖与游戏配置挂钩 |
| `CommandPatch.cs`、`EditForce.cs` | 放置/删除命令钩子与编辑模式控制 |
| `SessionGate.cs`、`SessionGate` 相关 | host/guest/idle 会话门与退出清理 |
| `SnapP2P.cs`、`P3Link.cs`、`LobbyCode.cs`、`ManagedSteam.cs` | Steam P2P 可靠传输、分片快照、房间码与 Steam 适配 |
| `SlotInjector.cs`、`GetSlotsPatch.cs`、`SelectGuardPatch.cs` | 槽位注入与 UI 槽位保护 |
| `SaveFileGuard.cs`、`SaveGuard.cs`、`SaveBlockPatch.cs`、`RepoSavePatch.cs`、`SaveStore.cs`、`GuestSave.cs`、`SessionDirty.cs`、`TempSlot.cs` | 存档监控、回滚、备份与临时槽位 |
| `SteamInterop.cs` | Steamworks 互操作 |
| `SoloTest.cs`、`PatchGate.cs`、`RoomSceneGuard.cs`、`GraffitiGate.cs`、`SaveIntent.cs`、`SaveProbe.cs` | 自测、补丁门禁与场景守卫 |

## 同步机制简述

- **权威数据**：两端都以 `UserRoomDataV2`（URD）的 `UserRoomItemPlacementDataList` / `UserCustomRoomItemDataList` 为准；游戏原生 `RoomItemObjectHandler` 的 `0xC8` 数据指针通过 `SetUserRoomItemPlacementData` 重绑到 URD 元素，再调用无参 `UpdateRotation()`，避免 `UpdateRotation(float)` 内部对象克隆导致数据断链。
- **主机权威**：host 维护房间状态并应答查询；客机进行本地即时操作（拖动/放置/删除/改材质）并广播，最终由摘要对账收敛。
- **摘要对账**：客机每 2 秒发送 `RT2H`（件数 + 规范化记录哈希）；不一致时 host → guest 查询 `RT2Q` → 客机 `RT2M` → host `RT2S` set/del。缺失条目会自动创建，多余条目会被删除，字段/父级/区域/数值/自定义会逐项校正。
- **移动与变换**：拖动结束发送 12 段 `RT2`（目标父级/目标区域 + 位置/旋转）；MoveWatch（300ms）与 NumericWatch（1s）兜底 15/18 段；接收端写入 URD 后重绑 handler、更新位置/旋转，并按需应用 `ApplyScale` / `SetRotationSpeed` / `SetParentPlaceZone`。
- **自定义材质**：`RT2C` 文本流传输各材质槽（启用、颜色索引、亮度、RGBA、名称、贴图名），主机对刚清除的自定义有 8 秒保护窗口，避免迟到的旧材质包把清除顶回。
- **非编辑场景**：消息先暂存到 `_inbox`，进入编辑场景后按顺序处理；摘要 / 状态包只在编辑场景生效，避免拿上一房间的变量对账。

## 构建

要求：

- .NET 6 SDK（或 .NET 8 SDK 构建 `net6.0` 目标）
- 已安装 `gogh Focus with Your Avatar` 与 MelonLoader（Il2Cpp 版）

`RoomPreview.csproj` 中的 `HintPath` 默认指向：

```
E:\steam\steamapps\common\gogh Focus with Your Avatar\MelonLoader\...
```

在自己的机器上构建前，把 `RoomPreview.csproj` 里的路径改成你本机的游戏安装目录，然后：

```powershell
dotnet build RoomPreview.csproj -c Release
```

输出：`bin\Release\net6.0\RoomPreview.dll`。

## 安装 / 联机

1. 两端都安装同一版本的 MelonLoader，并把**同一份** `RoomPreview.dll` 放入：
   `gogh Focus with Your Avatar\Mods\`
2. 联机时两端 DLL 必须完全一致（握手会比对模块 MVID 前 8 位，不同会拒绝连接）。
3. 房主创建房间，客机通过房间码加入；等待快照传输完成并自动进入编辑模式后即可同步装修。

## 已知边界

- 贴纸、房间级数据不在同步范围内。
- 客机本地保存采用回滚保护；进程异常崩溃时不会自动还原客机原存档。
- 空房间（0 件家具）自动进入编辑依赖 `handlers = items + 4` 的基线，若实际 handler 数不同需手动点击编辑。
- 超大房间（1,000+ 件 / 400+ 自定义材质）的首次摘要对账可能需要多轮，性能与日志量待实测观察。
- 当前版本尚未完成双人真机联机验证，实际游戏内的进入流程、材质渲染和保存回滚仍需联机测试确认。
