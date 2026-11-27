using System;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 耶稣（水面行走）。EVIDENCE-EXTRA 标注“需验证”：程序集内没有 buoyancy/swim 成员，
    ///   Body 也没有浮力字段，只有 LiquidAffect（private rb/body + public wasWater）这一层触发器。
    /// 近似实现（数据源已核实）：
    ///   FluidManager::main（静态）+ 字段 fluid 是 public Byte[,]（fluid[x,y]，0 表示无液体）；
    ///   GetLiquid(Vector2) 同样是 WorldGeneration.world.WorldToBlockPos(ps) 后取 fluid[x,y]；
    ///   WorldGeneration::world.BlockToWorldPos(Vector2Int) 给出该格世界坐标。
    /// 做法：玩家所在格有液体时向上扫到该列最高液体格，把目标点定在液面之上，
    ///   每帧把 velocity.y 逼近目标并关掉重力 → 停在液面上而不是沉下去。
    /// 这是近似：不做真正的浮力，快速冲刺时会有轻微抖动。
    /// </summary>
    public sealed class Jesus : ModuleBase
    {
        internal static bool Active;
        internal static float LiftSpeed = 4f;
        internal static float FloatHeight = 1.0f;

        private readonly SliderSetting _lift;
        private readonly SliderSetting _height;

        public Jesus()
        {
            _lift = Add(new SliderSetting("lift", L.T("抬升速度", "Lift speed"), 4.0, 0.5, 15.0, 1, ""));
            _height = Add(new SliderSetting("height", L.T("离液面高度", "Float height"), 1.0, 0.0, 3.0, 1, ""));
        }

        public override string Name => "Jesus";

        public override string DisplayName => L.T("耶稣", "Jesus");

        public override string Description => L.T(
            "自动漂浮在水/熔岩等液体的液面上（近似实现：游戏没有浮力系统，靠每帧给垂直速度并关重力）。飞行开启时由飞行接管。",
            "Automatically floats on top of liquids (approximation: the game has no buoyancy). Flight takes priority.");

        public override ModuleCategory Category => ModuleCategory.Movement;

        public override void OnEnable()
        {
            LiftSpeed = (float)_lift.Value;
            FloatHeight = (float)_height.Value;
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            LiftSpeed = 4f;
            FloatHeight = 1f;
        }

        public override void OnUpdate()
        {
            LiftSpeed = (float)_lift.Value;
            FloatHeight = (float)_height.Value;
        }
    }

    [HarmonyPatch(typeof(Body), "FixedUpdate")]
    internal static class JesusPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!Jesus.Active) return;
            if (Flight.Active) return;
            try
            {
                if (!MovementUtil.IsPlayer(__instance)) return;
                FluidManager fluids = FluidManager.main;
                WorldGeneration world = WorldGeneration.world;
                if (fluids == null || world == null) return;
                byte[,] grid = fluids.fluid;
                if (grid == null) return;
                int width = grid.GetLength(0);
                int height = grid.GetLength(1);
                if (width <= 0 || height <= 0) return;
                Vector2 pos = __instance.transform.position;
                Vector2Int block = world.WorldToBlockPos(pos);
                int x = Mathf.Clamp(block.x, 0, width - 1);
                int y = Mathf.Clamp(block.y, 0, height - 1);
                if (grid[x, y] == 0) return;
                int top = y;
                while (top + 1 < height && grid[x, top + 1] != 0) top++;
                float surface = world.BlockToWorldPos(new Vector2Int(x, top)).y;
                float target = surface + Jesus.FloatHeight;
                Rigidbody2D rb = __instance.rb;
                if (rb == null) return;
                float vy = Mathf.Clamp((target - pos.y) * 3f, -Jesus.LiftSpeed, Jesus.LiftSpeed);
                rb.gravityScale = 0f;
                rb.velocity = new Vector2(rb.velocity.x, vy);
            }
            catch (Exception e)
            {
                MovementLog.Once("Jesus.Postfix", e);
            }
        }
    }
}
