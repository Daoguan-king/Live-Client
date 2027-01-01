using System;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Movement;
using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 指爆：按下热键时在鼠标指向的世界位置制造一次爆炸（范围可调）。
    ///
    /// 取证（当前程序集，AsmScan 原始输出见交付报告）：
    ///   · WorldGeneration::CreateExplosion(ExplosionParams) 是爆炸的唯一入口；calls 命中 8 处：
    ///     CustomItemBehaviour.DynamiteExplode、MineScript.Update/OnDestroy、CrystalUnstable.Update、
    ///     TurretScript.Update、CustomItemBehaviour.Update、ConsoleScript 的 explode 命令
    ///     （KeypadMinigame.CheckForMegalovania）。
    ///   · ExplosionParams..ctor 的 IL 默认值已足以造成伤害：
    ///       muscleDamage RangeF(0,60)、skinDamage RangeF(0,75)、skinDamageChance 0.2f、
    ///       boneBreakChance 0.06f、dislocationChance 0.135f、disfigureChance 0.34f、
    ///       bleedChance 0.15f、bleedAmount RangeF(4,30)、structuralDamage 500f、
    ///       range 12f、velocity 60f、shrapnelChance 0.4f、sound "explosion"。
    ///     ⇒ 与第三方参考一致，只覆写 position / range，其余保持 ctor 默认值即可（伤害不为零）。
    ///   · CreateExplosion 内部直接解引用 WorldGeneration.world（IL_004a-0064 WorldToBlockPos/GetClosestChunk）、
    ///     PlayerCamera.main.shaker（IL_00ad-00c3）、PlayerCamera.main.body.transform（IL_00ce-00e2、IL_01a5-01c1）
    ///     ⇒ 调用前必须保证 world / worldExists / PlayerCamera.main / body 非空且存活。
    ///   · 鼠标世界坐标走游戏自己的那条路径：Camera.main.ScreenToWorldPoint(Input.mousePosition)
    ///     （Blink::Teleport、SpawnCreature、Terraform 同源）。
    ///
    /// 热键默认 G：与现有 Live 默认键位无冲突（Blink F、Detonate F8、Baritone F9，其余默认 None）。
    /// 独立的 trigger 设置而不是 ModuleBase.Bind，同 Detonate。
    /// 触发豁免：ClickGUI 可见/键位捕获（CapturingKey 覆盖改键捕获与文本编辑）/游戏输入已被
    /// Plugin.SyncInputLock 阻断/HUD 持有输入期间一律不响应，避免点菜单或打字时误爆。
    /// </summary>
    public sealed class FingerBlast : ModuleBase
    {
        private readonly KeybindSetting _trigger;
        private readonly SliderSetting _range;

        public FingerBlast()
        {
            _trigger = Add(new KeybindSetting("trigger", L.K("finger_blast_key"), KeyCode.G));
            _range = Add(new SliderSetting("range", L.K("finger_blast_range"), 12.0, 1.0, 40.0, 0, " m"));
        }

        public override string Name => "FingerBlast";

        public override string DisplayName => L.K("finger_blast");

        public override string Description => L.K("tooltip_finger_blast");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnUpdate()
        {
            KeyCode key = _trigger.Value;
            if (key == KeyCode.None || !Input.GetKeyDown(key)) return;

            try
            {
                LivePlugin plugin = LivePlugin.Instance;
                ClickGuiManager gui = plugin != null ? plugin.ClickGui : null;
                // 改键捕获 / 文本编辑期间（CapturingKey 同时覆盖两者）不响应。
                if (gui != null && gui.CapturingKey) return;
                // ClickGUI 可见（指针必在其窗口/输入锁范围内）或 HUD 窗口持有输入时，游戏输入已被阻断，不误爆。
                if (gui != null && gui.Visible) return;
                if (HudLayer.WantsInput || MovementUtil.InputBlocked) return;

                // 与世界就绪：CreateExplosion 内部直接解引用这些对象，缺一个都会抛异常。
                PlayerCamera camera = PlayerCamera.main;
                if (camera == null) return;
                Body body = camera.body;
                if (body == null || !body.alive) return;

                WorldGeneration world = WorldGeneration.world;
                if (world == null || !world.worldExists) return;

                Camera view = Camera.main;
                if (view == null) return;

                Vector2 position = view.ScreenToWorldPoint(Input.mousePosition);
                WorldGeneration.CreateExplosion(new ExplosionParams
                {
                    position = position,
                    range = _range.ValueF
                });
            }
            catch (Exception e)
            {
                CombatLog.Once("FingerBlast.OnUpdate", e);
            }
        }
    }
}
