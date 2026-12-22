using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.World.Path
{
    /// <summary>
    /// 玩家碰撞箱（世界单位）的运行期取值：宽高只认 prefab 上的 Body.origColSize，蹲伏高 = 高 × 0.5。
    ///
    /// 为什么不写死 1.8 / 5.2 / 2.7（PATHFINDING.md 2.3 与第四节 #5、#6）：
    ///   · 站立尺寸没有任何代码设置，来自 prefab（Body::Awake IL_0084-008f 只是把 col.size 抄进 origColSize）；
    ///   · 蹲伏是严格公式 col.size.y = Lerp(origH, origH * 0.5, crouchAmount)（Body::HandlePhysics IL_024f-0280），
    ///     用户给的蹲伏表（5.2→2.8、4.45→2.3）与 H×0.5 并不自洽，第四节 #6 的判断是「crouchAmount 那时没到 1」
    ///     （Max(crouchAmount, 1 - energy) 会把它钉在 0.9 附近）。按住蹲键的稳态就是 1，所以判据取 H×0.5，
    ///     而 H 取运行期值 —— 表只用于「读不到 prefab」时的兜底（PlayerBox.Default）。
    /// </summary>
    internal static class PathBox
    {
        /// <summary>Body.origColSize 是 private（Body::Awake 从 col.size 抄一份，之后不再变），只能反射读。</summary>
        private static readonly FieldInfo OrigColSizeField = Resolve();

        internal static Body Body()
        {
            PlayerCamera camera = PlayerCamera.main;
            return camera == null ? null : camera.body;
        }

        /// <summary>站立/蹲伏两套高度都由调用方按需取；CrouchHeight 恒等于站立高的一半（游戏公式本身）。</summary>
        internal static PlayerBox Current()
        {
            Body body = Body();
            if (body == null) return PlayerBox.Default;
            Vector2 orig = OrigSize(body);
            if (orig.x <= 0.01f || orig.y <= 0.01f) return PlayerBox.Default;
            return new PlayerBox { Width = orig.x, Height = orig.y, CrouchHeight = orig.y * 0.5f };
        }

        /// <summary>M19：健康检查用 —— origColSize 反射句柄是否解析成功。</summary>
        internal static bool OrigColSizeResolved => OrigColSizeField != null;

        private static FieldInfo Resolve()
        {
            try
            {
                FieldInfo field = AccessTools.Field(typeof(Body), "origColSize");
                // M19：AccessTools.Field 找不到返回 null 不抛 —— 显式记一次，别让 Once 永不触发。
                if (field == null)
                    WorldLog.Once("PathBox.Resolve",
                        new MissingFieldException("Body.origColSize not found (game update?); reconstructing player box from col.size"));
                return field;
            }
            catch (Exception e)
            {
                WorldLog.Once("PathBox.Resolve", e);
                return null;
            }
        }

        private static Vector2 OrigSize(Body body)
        {
            Vector2 now = body.col != null
                ? body.col.size
                : new Vector2(PlayerBox.Default.Width, PlayerBox.Default.Height);

            if (OrigColSizeField != null)
            {
                try
                {
                    object value = OrigColSizeField.GetValue(body);
                    if (value is Vector2) return (Vector2)value;
                }
                catch (Exception e)
                {
                    WorldLog.Once("PathBox.OrigColSize", e);
                }
            }
            return Reconstruct(body, now);
        }

        /// <summary>
        /// 反解蹲伏公式（Body::HandlePhysics IL_024f-0280）：
        ///   col.size.y = Lerp(H, H * 0.5, crouchAmount) = H * (1 - 0.5 * crouchAmount)
        /// ⇒ H = col.size.y / (1 - 0.5 * crouchAmount)。蹲伏只压 y，宽度不参与。
        /// 这是反射失败时的兜底；它同时也是「蹲伏稳态别信表」在代码里的表达。
        /// </summary>
        private static Vector2 Reconstruct(Body body, Vector2 now)
        {
            float amount = Mathf.Clamp01(body.crouchAmount);
            float scale = 1f - 0.5f * amount;
            if (scale < 0.1f) return now;
            return new Vector2(now.x, now.y / scale);
        }
    }

    /// <summary>
    /// 缓存失效的补丁点（世界模块自己持有，不改 EntityCache 的文件）：
    ///   1) RegenerateWorld 的 Postfix —— 重生成走的是**同一个** WorldGeneration 实例（它是实例方法），
    ///      实例比对抓不到，必须在这里补；
    ///   2) SetBlock 的 Postfix —— 拆/放一个方块只影响被改格的 3×3 邻域，精确丢 9 条比整表清空便宜得多。
    /// 第三个入口是 PathService.Invalidate()（内部先调 GamePathWorld.Invalidate() 再作废当前搜索，M18）。
    /// </summary>
    [HarmonyPatch(typeof(WorldGeneration))]
    internal static class GamePathWorldPatches
    {
        [HarmonyPatch("RegenerateWorld")]
        [HarmonyPostfix]
        private static void RegenerateWorldPostfix()
        {
            try
            {
                // M18：走 PathService.Invalidate() —— 它先作废 GamePathWorld 缓存，再丢弃进行中的 A* 并清 Result，
                // 下次 Tick 用同一 Goal 重开（此前直接调 GamePathWorld.Invalidate()，旧搜索会继续搜到终态）。
                PathService.Invalidate();
            }
            catch (Exception e)
            {
                WorldLog.Once("GamePathWorldPatches.RegenerateWorld", e);
            }
        }

        [HarmonyPatch("SetBlock", new[] { typeof(Vector2Int), typeof(ushort) })]
        [HarmonyPostfix]
        private static void SetBlockPostfix(Vector2Int pos)
        {
            try
            {
                GamePathWorld.DropAround(pos.x, pos.y);
            }
            catch (Exception e)
            {
                WorldLog.Once("GamePathWorldPatches.SetBlock", e);
            }
        }
    }
}
