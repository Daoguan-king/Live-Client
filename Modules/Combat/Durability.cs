using System;
using System.Collections.Generic;
using Live.Core;
using Live.Modules.Player;
using Live.Modules.World;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 耐久修补（一次性）。内部标识仍是 "Durability"（ConfigStore 的段名是 "Module." + Name，见 Live/Core/ConfigStore.cs），
    /// 改名会丢旧配置里的开关状态；只有显示名/描述走 L.K("durability") / L.K("tooltip_durability")。
    /// 归类是「世界」（ModuleCategory.World），旧的 Harmony 拦耐久补丁（开火 / 受击 / 老化）已全部移除。
    ///
    /// 触发条件（同 Immortal 的一次性模式）：OnEnable 置 pending → 之后第一帧拿到「活着的玩家身体」时执行一次 →
    ///   立刻通过 ModuleManager.SetEnabled(this, false) 自关并弹提示；玩家未生成或已死亡时一个物品都不写，
    ///   模块保持待命（状态不变、不自关），换成活着的玩家身体后的第一帧照常修补。
    ///
    /// 物品范围取证（AsmScan il Body::GetAllItemsThorough，当前程序集）：
    ///   · IL_0000-0085：按 slots.Length 逐个 Body::GetItem(i)，有 Container 的再把其 transform 直接子物体上的 Item 加入；
    ///   · IL_0085-0116：遍历 Body::GetAllWearables()（GetAllWearables IL_0000-0074：扫 limbs 的 transform 直接子物体，
    ///     ItemInfo.wearable 为真即穿戴物），每个穿戴物也加入并展开其 Container 的直接子物体。
    ///   所以它已覆盖「背包槽 + 槽内容器子物 + 穿戴物 + 穿戴物内容器子物」，但每个容器只展开直接子物体一层；
    ///   这里再用队列沿 Container 递归补齐嵌套容器里的物品，并用 HashSet 去重。
    ///
    /// 只写耐久：对 condition < 1 的物品调用游戏自己的 item.SetCondition(1f)，不碰弹匣 / 电量 / 水量，
    /// 也不扫描或修改任何建筑 / 世界地面物品（只从玩家 body 的物品集合出发）。
    /// </summary>
    public sealed class Durability : ModuleBase
    {
        private bool _pending;
        private bool _noted;
        private int _failures;
        private float _nextAttempt;

        /// <summary>失败后的退避步长（秒），退避序列 1s / 2s / 3s，同 Immortal。</summary>
        private const float RetryStepSeconds = 1f;
        private const int MaxConsecutiveFailures = 3;

        public override string Name => "Durability";

        public override string DisplayName => L.K("durability");

        public override string Description => L.K("tooltip_durability");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnEnable()
        {
            _pending = true;
            _noted = false;
            _failures = 0;
            _nextAttempt = 0f;
            Apply();
        }

        public override void OnUpdate()
        {
            if (!_pending) return;
            if (Time.unscaledTime < _nextAttempt) return;
            Apply();
        }

        public override void OnDisable()
        {
            _pending = false;
        }

        private void Apply()
        {
            Body body = PlayerUtil.PlayerBody;
            if (body == null || !PlayerUtil.IsPlayer(body))
            {
                // 还没进游戏：保持待命，等玩家身体出现后的第一帧修补。
                Note("Durability: 玩家身体尚未出现，进入游戏后立即修补耐久");
                return;
            }

            if (!body.alive)
            {
                // 死亡：一个物品都不写，也不累计失败、不自关；换到活着的玩家身体（新开一局/读档）后的第一帧照常修补。
                Note("Durability: 玩家已死亡，跳过本次耐久修补");
                return;
            }

            int total;
            int repaired;
            int failed;
            try
            {
                RepairAll(body, out total, out repaired, out failed);
            }
            catch (Exception e)
            {
                // 同 Immortal：1s/2s/3s 线性退避；连续 3 次失败放弃本次并记录，然后自关。
                _failures++;
                if (_failures >= MaxConsecutiveFailures)
                {
                    _pending = false;
                    WorldLog.Once("Durability.Repair", e);
                    DisableSelf();
                }
                else
                {
                    float delay = RetryStepSeconds * _failures;
                    _nextAttempt = Time.unscaledTime + delay;
                    WorldLog.Info("Durability: 修补第 " + _failures + " 次失败，" + delay + " 秒后重试: " + e.Message);
                }
                return;
            }

            _failures = 0;
            _pending = false;
            string note = L.K("durability_repaired") + " (" + repaired + "/" + total + ")";
            if (failed > 0)
                note += L.T("（" + failed + " 件写入失败，详见日志）", " (" + failed + " failed, see log)");
            Notifications.Show(note, failed == 0);
            WorldLog.Info("Durability: 身上物品共 " + total + " 件，本次修补 " + repaired + " 件"
                + (failed == 0 ? "" : "，失败 " + failed + " 件"));
            DisableSelf();
        }

        /// <summary>
        /// 收集并修补玩家身上全部物品。起点是 body.GetAllItemsThorough()（当前程序集 IL 已含 slots、
        /// slots 内容器直接子物、GetAllWearables() 的穿戴物与穿戴物内容器直接子物，见类注释）；
        /// 再沿 Container 递归展开嵌套容器。逐物品 try/catch：单件异常只跳过该件并计入 failed，
        /// 已满（condition >= 1）的不重复调用 SetCondition。只写 condition，不动其他任何属性。
        /// </summary>
        private static void RepairAll(Body body, out int total, out int repaired, out int failed)
        {
            total = 0;
            repaired = 0;
            failed = 0;

            HashSet<Item> seen = new HashSet<Item>();
            Queue<Item> queue = new Queue<Item>();

            List<Item> items = body.GetAllItemsThorough();
            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i] != null) queue.Enqueue(items[i]);
                }
            }

            while (queue.Count > 0)
            {
                Item item = queue.Dequeue();
                if (item == null || !seen.Add(item)) continue;
                total++;

                try
                {
                    if (item.condition < 1f)
                    {
                        item.SetCondition(1f);
                        repaired++;
                    }
                }
                catch (Exception e)
                {
                    failed++;
                    WorldLog.Once("Durability.SetCondition." + item.GetInstanceID(), e);
                }

                // GetAllItemsThorough 只展开一层容器；嵌套容器里的物品在这里补齐。
                try
                {
                    Container container = item.GetComponent<Container>();
                    if (container == null) continue;
                    Transform t = container.transform;
                    for (int i = 0; i < t.childCount; i++)
                    {
                        Item child = t.GetChild(i).GetComponent<Item>();
                        if (child != null) queue.Enqueue(child);
                    }
                }
                catch (Exception e)
                {
                    WorldLog.Once("Durability.Container." + item.GetInstanceID(), e);
                }
            }
        }

        /// <summary>自关走 Manager（StateChanged 才能通知 GUI/配置）；拿不到 Manager 时才退回直接 SetEnabled。</summary>
        private void DisableSelf()
        {
            try
            {
                ModuleManager manager = LivePlugin.Instance != null ? LivePlugin.Instance.Modules : null;
                if (manager != null) manager.SetEnabled(this, false);
                else SetEnabled(false);
            }
            catch (Exception e)
            {
                WorldLog.Once("Durability.Disable", e);
            }
        }

        /// <summary>待命原因只记一次（OnUpdate 每帧都会走到这里）。</summary>
        private void Note(string message)
        {
            if (_noted) return;
            _noted = true;
            WorldLog.Info(message);
        }
    }
}
