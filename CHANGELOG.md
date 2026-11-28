# 更新日志

## 1.1.0 / 2025-11-28

### 修复（用户反馈的 19 + 18 + 14 项里的缺陷）

- 语言切换不再需要重启：设置项标签过去是模块构造时求值的字符串，换语言只改绘制期文案。现在换语言会重建全部模块与 GUI（存盘、卸载、换语言、重建、恢复配置），标签、窗口标题、悬停说明、底部提示条即时同步。
- 不卡壳 / 无限子弹 / 自动装弹：卡壳分支不给 gasTime 赋值导致永久哑火；弹匣枪容量在弹匣物品上、旧逻辑在 roundsInMag == 0 时直接返回；两处都按 IL 证据重写。
- 自瞄：删掉「枪口距手 <= 3m」的门禁（手枪 0.96m、步枪 1.93m、泵动霰弹枪 3.21m，等于只有手枪能用），改为「这一枪在玩家自己的 GunScript::Fire 调用栈里」；员工（GuardScript）与陷阱不是 Body，改走独立敌对层；不再自建场景扫描，与 ESP 同帧。
- 近战加成只作用于玩家：Body::Attack 是玩家与 NPC 共用方法，MeleeSpeed / MeleeRange 过去会给敌人的挥击也加成，并把敌人冷却写进玩家的冷却圈。
- 反屏幕特效：关闭「血迹」会把 _BloodAmount（血量着色值）清零导致整屏灰白；全局变暗只写 darkProgress 会让 darkening 永不复位，进而 RegenerateWorld 的 WaitUntil 永挂、纸条不销毁、timeScale 卡 0.16（表现为卡死）。现在改由 _Bloodloss 承担血迹，darkening 用三态判据收敛。
- 跳层：完成判据取错字段（doingRegen 在 InstantiateWorld 之前就被清 false），改为四个闩的显式状态机 + 90s 兜底；跳层前捕获物品引用，只清理本次生成的旧实例。
- 卡死第二因：任一模块抛异常会让输入闩 Blocked 停在 true（GUI 能开关但游戏键鼠全哑）。现在逐模块 try/catch、每帧重算、GUI 隐藏即撤销。
- 万灵药（Immortal）：字段表化后逐字段跳过，不再整段失败；加死亡门禁（Body::alive 就是 brainHealth > 0，写回 100 会把尸体重判成活人）。
- 雷达 / ESP / 查找：屏幕外目标改画箭头 + 距离；物品名走 label、ItemInfo.fullName、Locale.GetItem 三档回退（smallbattery 等 4 个 id 不在 GlobalItems 会抛异常）；携带物品不再显示成世界点；陷阱判据改为读组件 IL（wiki 26 条全中）。
- 其它：抛物线预测起点改手持物位置并按真实重力与投掷力积分；爆炸物倒计时对地雷走事件驱动（最坏延迟 500ms 降到 1 帧）；自动吃喝支持黑白名单与口渴；刷好感量纲 0 到 200；隔空取物补 DoPickupCheck 的穿墙；喷子散射框改用同一顶点表栅格化；撬锁扇形补中线。

### 新增

- 模块总数 66（战斗 10 / 玩家 18 / 移动 12 / 视觉 12 / 世界 8 / 杂项 6），含状态栏 HUD、矿透、全知之眼、强制保存、讲价高手、保持温度/心情、抗辐射、大扫除、注射剂量 HUD、脆皮生物、永不耳鸣等。
- 界面：ESC 关闭、长文本悬停滚动、颜色选择器默认收起、滚轮反转、中文可粘贴输入、悬停说明 66 条。

### 重构（不改行为）

- EntityCache 1043 行拆成 85 行门面 + 12 个分层快照文件；消费者零改动。
- ClickGuiManager 876 行拆成 5 个 partial（输入 / 窗口与外观 / 持久化 / 渲染 / 核心）。
- Aim 666 行拆成 272 + AimTargets 393，去掉第二份场景扫描。
- SkipLayer 527 行拆成 347 + WorldGenState 343（反射字段名全仓一处）。
- ConfigStore 349 行拆成 379 + ConfigMigrations 319：新增 [LiveMeta] Schema 与模块改名迁移（幂等、不覆盖新值、不删旧段）。
- 6 份日志器合并为 ModuleLog；5 份世界到屏幕投影合并为 WorldProject；4 份分类下拉合并为 CategoryPicker；43 个方块 id 合并为 BlockTable（带运行期漂移自检）。
- Theme 外观字段改为只读，模块无法再改全局缩放与配色。
- 文档新增 docs/ARCHITECTURE.md（as-built）；修正 11 处与代码不符的描述；AIM.md 与 EVIDENCE-EXTRA.md 标注为实现前取证快照。

### 已知限制

见 docs/MODULES.md 的「已知限制」表（自动发电机不可行、耶稣为近似、传送无落点检测、视野的 orthographicSize 同时是地图边界钳制依据、商人 TraderScript::Start 天生 100% 好感等）。
