using HarmonyLib;
using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// GunScript 循环状态机的公共修复器（InfiniteAmmo / CustomFireRate / NoJam 共用）。
    ///
    /// 证据（GunScript::Update 完整 IL）——能推动枪机的只有两条边沿，而且都只跑一帧：
    ///   · 释放边沿 lastRacked == true &amp;&amp; racked == false（IL_00ce 起）：弹仓里还有弹时把一发塞进枪膛
    ///     （IL_0148–019c：roundsInMag &gt; 0 &amp;&amp; roundInChamber == None → roundInChamber = Round、roundsInMag--）；
    ///   · 抛壳边沿 !lastRacked &amp;&amp; racked == true（IL_01a8 起）：把枪膛里的 Casing 抛出去、置 None。
    /// 两条边沿的区别就是 lastRacked 与 racked 是否相反，而 Update 末尾无条件 lastRacked = racked（IL_02d2–02e0）。
    /// racked 只有两个写入点：Fire 的复进块（IL_00f3：racked = true; gasTime = desiredGasTime）和
    /// gasTime 归零块（IL_008f：gasTime &lt; 0 &amp;&amp; gasTime &gt; -100 &amp;&amp; roundsInMag &gt; 0 → racked = false），
    /// 后者随后无条件把 gasTime 钉成 -100（IL_00c3–00c9）。于是下面三种状态一旦出现就永久冻结，
    /// 而开火门禁（IL_0000–005b：roundInChamber == Round &amp;&amp; !racked &amp;&amp; !safe）永远不成立：
    ///   a) racked == true 且 gasTime 已钉在 -100：打空弹匣的那一刻（归零块要求 roundsInMag &gt; 0 才清 racked），
    ///      或 Fire 的卡壳分支（IL_0108 起只写 racked、不给 gasTime 赋值）——即「打空那一发补不上」；
    ///   b) roundInChamber == Casing 且 racked == lastRacked：抛壳被卡住后两条边沿都不可能再触发；
    ///   c) roundInChamber == None、racked == false、roundsInMag &gt; 0：没有边沿替它上膛
    ///      （没插弹匣走后门补弹、或刚插上弹匣）——即「自动装弹不生效」。
    ///
    /// Repair 只写 GunScript 的公开字段 + 私有 gasTime（AccessTools.FieldRef，与 NoJam 同一套做法），
    /// 取值与引擎自己的「已上膛待击发」等价：roundInChamber == Round、racked == false、lastRacked == false、gasTime == -100。
    /// 不碰 firingPinStruck / triggerPressed / hasMag / 弹匣 Item。泵动枪（FiringMode.Pump）节奏由玩家拉栓决定，一律跳过；
    /// 引擎还在倒计时（gasTime &gt; -100）时也不插手，避免把正在复进的枪提前截断。
    /// </summary>
    internal static class GunCycle
    {
        /// <summary>Update 的「静止」标记：gasTime 只可能是 desiredGasTime 递减后的值或这个常量。</summary>
        private const float IdleGas = -100f;

        /// <summary>字段解析失败后的重试间隔（秒）：不再永久闩死，过一段时间再试并再次报告。</summary>
        private const float LookupRetrySeconds = 60f;

        private static AccessTools.FieldRef<GunScript, float> _gasTime;
        private static float _nextLookup;

        private static AccessTools.FieldRef<GunScript, float> GasTime
        {
            get
            {
                if (_gasTime != null) return _gasTime;
                if (Time.unscaledTime < _nextLookup) return null;
                try
                {
                    _gasTime = AccessTools.FieldRefAccess<GunScript, float>("gasTime");
                    if (_gasTime == null)
                    {
                        _nextLookup = Time.unscaledTime + LookupRetrySeconds;
                        CombatLog.Line("GunCycle: GunScript.gasTime 字段解析返回空，" + LookupRetrySeconds + " 秒后重试");
                    }
                }
                catch (System.Exception e)
                {
                    _nextLookup = Time.unscaledTime + LookupRetrySeconds;
                    CombatLog.Line("GunCycle: GunScript.gasTime 字段解析失败，" + LookupRetrySeconds + " 秒后重试: " + e.Message);
                }
                return _gasTime;
            }
        }

        /// <summary>读取私有 gasTime；字段未解析（或读取抛异常）时返回 false 并安排限时重试。</summary>
        internal static bool TryGetGasTime(GunScript gun, out float value)
        {
            value = 0f;
            if (gun == null) return false;
            AccessTools.FieldRef<GunScript, float> gasTime = GasTime;
            if (gasTime == null) return false;
            try
            {
                value = gasTime(gun);
                return true;
            }
            catch (System.Exception e)
            {
                _gasTime = null;
                _nextLookup = Time.unscaledTime + LookupRetrySeconds;
                CombatLog.Line("GunCycle: 读取 gasTime 失败，" + LookupRetrySeconds + " 秒后重试: " + e.Message);
                return false;
            }
        }

        /// <summary>写入私有 gasTime；字段未解析（或写入抛异常）时返回 false 并安排限时重试。</summary>
        internal static bool SetGasTime(GunScript gun, float value)
        {
            if (gun == null) return false;
            AccessTools.FieldRef<GunScript, float> gasTime = GasTime;
            if (gasTime == null) return false;
            try
            {
                gasTime(gun) = value;
                return true;
            }
            catch (System.Exception e)
            {
                _gasTime = null;
                _nextLookup = Time.unscaledTime + LookupRetrySeconds;
                CombatLog.Line("GunCycle: 写入 gasTime 失败，" + LookupRetrySeconds + " 秒后重试: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 这把枪的 Item 就是玩家手上那件物品。GunScript::get_body() 的 IL 恒为
        /// ldsfld PlayerCamera::main / ldfld body / ret（永远返回玩家身体），不能用来区分敌我；
        /// 守卫的枪是 GuardScript::Die 用 Utils::Create("pistol") 生成的，必须挡掉。
        /// </summary>
        internal static bool IsHeldByPlayer(GunScript gun)
        {
            if (gun == null) return false;
            PlayerCamera camera = PlayerCamera.main;
            Body body = camera != null ? camera.body : null;
            if (body == null) return false;
            Item held = body.GetItem(body.handSlot);
            if (held == null) return false;
            Item gunItem = gun.GetComponent<Item>();
            if (gunItem == null) gunItem = gun.GetComponentInParent<Item>();
            return gunItem == held;
        }

        /// <summary>引擎是否正在自己推进这把枪（gasTime 还在倒计时）：倒计时期间绝不插手。</summary>
        private static bool Cycling(GunScript gun)
        {
            float gas;
            if (!TryGetGasTime(gun, out gas)) return true;          // 读不到状态就当作"别动"，宁可少修不乱改
            return gas > IdleGas + 0.001f;
        }

        /// <summary>
        /// 把冻结的枪推回「已上膛待击发」。返回 true 表示这次真的动过（调用方可以拿它做日志自证）。
        /// 只在玩家手上的非泵动枪、且引擎已经停摆时动手。
        /// </summary>
        internal static bool Repair(GunScript gun)
        {
            if (gun == null) return false;
            if (gun.firingMode == GunScript.FiringMode.Pump) return false;
            if (!IsHeldByPlayer(gun)) return false;
            if (Cycling(gun)) return false;

            bool casing = gun.roundInChamber == GunScript.RoundInChamber.Casing;
            bool empty = gun.roundInChamber == GunScript.RoundInChamber.None;
            if (!casing && !empty && !gun.racked) return false;      // 已经是「膛内有弹、枪机闭锁」

            if (casing) gun.roundInChamber = GunScript.RoundInChamber.None;
            if (gun.racked) gun.racked = false;
            if (gun.roundInChamber == GunScript.RoundInChamber.None && gun.roundsInMag > 0)
            {
                // 等价于释放边沿 IL_0167–0177 的上膛结果（卡壳判定不参与：这条路本来就是"修残留"）。
                gun.roundInChamber = GunScript.RoundInChamber.Round;
                gun.roundsInMag--;
            }
            gun.lastRacked = false;                                  // 与 racked 对齐，下一帧不会跑出多余的边沿

            SetGasTime(gun, IdleGas);
            return true;
        }
    }
}
