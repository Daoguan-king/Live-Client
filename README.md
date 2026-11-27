# Live —— 《未知伤亡 / Casualties Unknown》辅助模组

单机游戏 [Casualties Unknown](https://store.steampowered.com/app/4576490) 的 BepInEx 5 插件：66 个功能模块 + 自绘 ClickGUI。
以「能读到游戏真实数据就绝不猜」为原则实现，绝大多数功能直接复用游戏自己的方法/字段，而不是另写一套逻辑。
> 为什么要叫Live？ 因为我只是想让小狗简单地活下去🥲

> 仅用于单机与本地存档。未测试联机或任何形式的对战环境。

![ClickGUI](docs/images/gui.jpg)

## 环境

| 项 | 版本 |
| --- | --- |
| 游戏 | Casualties Unknown（Unity 2022.3.62 / Mono / x64） |
| 框架 | BepInEx 5.4.23.5 x64 |
| 目标框架 | .NET Framework 4.8（C# 9） |

## 安装

1. 按官方说明安装 **BepInEx 5.4.x x64**，先运行一次游戏让 `BepInEx/plugins` 生成。
2. 把 `Live.dll` 放到：

   ```
   <游戏目录>\BepInEx\plugins\Live\Live.dll
   ```

3. 启动游戏，日志 `BepInEx\LogOutput.log` 里应出现：

   ```
   [Live] 输入拦截补丁已挂载，覆盖 44 个方法
   [Live] Live 0.1.0 已加载，模块 66 个
   ```

## 使用

| 操作 | 说明 |
| --- | --- |
| **R-SHIFT** | 打开 / 关闭 ClickGUI |
| 点击模块行右侧方块 | 开关模块 |
| 鼠标悬停模块行 | 点击箭头展开该模块的设置 |
| 设置里的键位项 | 点一下再按目标键；**Esc 解除绑定** |
| 界面设置窗口 | 缩放 / 不透明度 / 强调色 / 滚轮反转 / 非游戏界面隐藏 HUD / 重置窗口位置 |

配置落盘在 `BepInEx\config\com.live.casualties.cfg`，按模块名分段；删掉该文件即恢复默认。

## 功能总览

共 **66** 个模块，六个分类。完整清单、每个模块的实现依据与已知限制见 [docs/MODULES.md](docs/MODULES.md)。

- **战斗（10）**：自瞄（可按调用栈精确判定只接管玩家自己的枪）、自动拉栓、自动装弹、无限子弹（无弹匣也生效）、自定义射速、不卡壳、无后坐力、近战范围/攻速、不掉耐久
- **玩家（18）**：万灵药（只治伤，可选连饥饿/体重一起重置）、抗辐射、小狗抖水、无限体力、保持体温/心情、自动吃喝（wiki 分类 + 黑白名单选择器）、包扎大师（按出血量缠）、截肢/正骨/拔片大师、隔空取物（可穿墙）、无昏迷、不倒地、我有洁癖、脆皮生物、刷好感、注射剂量 HUD
- **移动（12）**：移动/攀爬/跳跃速度、空中跳跃、飞行（含轨迹）、穿墙、反重力、不脚滑、耶稣、负重行走、无摔落、定点传送
- **视觉（12）**：透视 ESP（物品/生物/陷阱/容器/水晶，陷阱用「读组件 IL 判断能否伤到玩家」统一判据）、雷达、状态栏 HUD、全知之眼、夜视、反屏幕特效、视野、轨迹预测（拿枪时与真实弹道同源，霰弹画散射扇形）、灵魂出窍、开锁高亮（含有效角度带）、爆炸物倒计时
- **世界（8）**：秒撬锁、自动拾取、超级矿工、跳层（含卡死看门狗与旧物品清理开关）、一键引爆、强制保存、讲价高手、大扫除
- **杂项（6）**：刷物品、查找（中英双语 + 关注列表）、矿透、无视智力、切换语言、音响

## 从源码构建

需要 .NET SDK 8 或更新（用它编 net48 目标），以及一份装了 BepInEx 的游戏。

```bat
build.cmd
rem 等价于
dotnet build -c Release
rem 游戏不在默认路径时：
dotnet build -c Release -p:GameFolder="D:\Steam\steamapps\common\Casualties Unknown"
```

`Live.csproj` 里的 `GameFolder` 默认指向 `D:\SteamLibrary\steamapps\common\Casualties Unknown`，可用上面的 `-p:GameFolder=...` 覆盖。
`deploy.cmd` 会把编好的 dll 复制进游戏目录（**游戏运行中会被文件锁挡住，需先退出**）。

## 文档

| 文件 | 内容 |
| --- | --- |
| [docs/MODULES.md](docs/MODULES.md) | 66 个模块总表 + 「已知限制与待实机验证」逐条说明 |
| [docs/GUI-API.md](docs/GUI-API.md) | 模块与 GUI 的契约（设置类型、路由、绘制原语） |
| [docs/AIM.md](docs/AIM.md) | 自瞄链路取证（FireInfo / TurretScript::Shoot / targetLookPos） |
| [docs/MISC.md](docs/MISC.md) | 刷物品、查找、音响、语言切换、智力等侦察记录 |

## 实现取向

- **不猜字段**：所有功能先反编译取证（方法 IL、字段读写点、预制体组件表），再写补丁；每条结论都能指到具体方法与行号。
- **不加轮询**：周期性数据统一走 0.5s 快照缓存，世界重生成时失效重建。
- **异常不连坐**：模块逐个 try/catch，补丁类逐个挂载，单点失败不会拖垮整个模组。
- **可回退**：每个模块关闭时还原它改过的字段；游戏自己改过的值会被当作新基线。

## 许可

MIT，见 [LICENSE](LICENSE)。
