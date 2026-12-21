using System.Collections.Generic;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>绘制模式（序号与模块 EnumSetting 的选项顺序一一对应）。</summary>
    internal enum TerraformMode
    {
        Brush = 0,
        Line = 1,
        Rect = 2
    }

    /// <summary>单格一次改动：撤销 / 重做只认坐标 + 旧 id + 新 id。</summary>
    internal struct TerraformEdit
    {
        internal int X;
        internal int Y;
        internal ushort Old;
        internal ushort New;
    }

    /// <summary>液体格一次改动（FluidManager.fluid[x,y]）：0 = 空（不是水），1..7 = 液体的 id（见 FluidManager.LiquidName）。</summary>
    internal struct TerraformFluidEdit
    {
        internal int X;
        internal int Y;
        internal byte Old;
        internal byte New;
    }

    /// <summary>
    /// 一笔（一次按下到松开，或一次直线 / 矩形确认）的全部改动。
    /// Seen / FluidSeen 保证同一格在一笔里只记录第一次碰到的旧 id —— 来回拖动同一格不能把旧值覆盖成中途值。
    /// 方块改动在 Edits，液体改动在 FluidEdits（同一笔不可能同时改两种：绘制对象在按下时定死）。
    /// </summary>
    internal sealed class TerraformStroke
    {
        internal readonly List<TerraformEdit> Edits = new List<TerraformEdit>();
        internal readonly HashSet<long> Seen = new HashSet<long>();
        internal readonly List<TerraformFluidEdit> FluidEdits = new List<TerraformFluidEdit>();
        internal readonly HashSet<long> FluidSeen = new HashSet<long>();

        internal int TotalEdits => Edits.Count + FluidEdits.Count;
    }

    /// <summary>
    /// 笔刷与图形的纯数学部分：不碰世界、不分配（结果写进入参列表），便于单独核对。
    ///
    /// 坐标口径：格坐标 = WorldGeneration::WorldToBlockPos(worldPos)，与 GamePathWorld.CellOf 同源；
    /// 格心 = WorldGeneration::BlockToWorldPos(cell)，一格 = 1 世界单位。
    /// </summary>
    internal static class TerraformBrush
    {
        /// <summary>格坐标打包成 long 键（x 符号放高位、y 低位）；负坐标也唯一。</summary>
        internal static long Key(int x, int y)
        {
            return ((long)x << 32) | (long)(uint)y;
        }

        /// <summary>
        /// 以 center 为中心、边长 size 格的笔刷落点（size=1 → 单格；2 → 2×2；3 → 3×3 …）。
        /// 方形取 size×size；圆形按「格子中心到笔刷中心距离 ≤ size/2」取舍。
        /// 偶数边长时笔刷中心落在四格交界处，所以自然占 2×2 / 4×4 的网格范围。
        /// 结果不裁世界边界（调用方负责过滤）。
        /// </summary>
        internal static void Footprint(Vector2Int center, int size, bool square, List<Vector2Int> into)
        {
            if (into == null) return;
            if (size < 1) size = 1;
            int x0 = center.x - (size - 1) / 2;
            int y0 = center.y - (size - 1) / 2;

            if (square)
            {
                for (int dy = 0; dy < size; dy++)
                    for (int dx = 0; dx < size; dx++)
                        into.Add(new Vector2Int(x0 + dx, y0 + dy));
                return;
            }

            float half = (size - 1) * 0.5f;
            float radius = size * 0.5f;
            float r2 = radius * radius;
            for (int dy = 0; dy < size; dy++)
            {
                float oy = dy - half;
                for (int dx = 0; dx < size; dx++)
                {
                    float ox = dx - half;
                    if (ox * ox + oy * oy > r2) continue;
                    into.Add(new Vector2Int(x0 + dx, y0 + dy));
                }
            }
        }

        /// <summary>整数 Bresenham 直线：含两端点，逐格输出（不分配）。步数 = max(|dx|,|dy|)。</summary>
        internal static void Line(Vector2Int a, Vector2Int b, List<Vector2Int> into)
        {
            if (into == null) return;
            int x0 = a.x, y0 = a.y, x1 = b.x, y1 = b.y;
            int dx = Mathf.Abs(x1 - x0);
            int dy = Mathf.Abs(y1 - y0);
            int sx = x0 < x1 ? 1 : -1;
            int sy = y0 < y1 ? 1 : -1;
            int err = dx - dy;
            int steps = Mathf.Max(dx, dy);
            for (int i = 0; i <= steps; i++)
            {
                into.Add(new Vector2Int(x0, y0));
                if (x0 == x1 && y0 == y1) break;
                int e2 = 2 * err;
                if (e2 > -dy) { err -= dy; x0 += sx; }
                if (e2 < dx) { err += dx; y0 += sy; }
            }
        }

        /// <summary>矩形（含边界）所有格，坐标先归一化再逐行输出。</summary>
        internal static void Rect(Vector2Int a, Vector2Int b, List<Vector2Int> into)
        {
            if (into == null) return;
            int minX = Mathf.Min(a.x, b.x), maxX = Mathf.Max(a.x, b.x);
            int minY = Mathf.Min(a.y, b.y), maxY = Mathf.Max(a.y, b.y);
            for (int y = minY; y <= maxY; y++)
                for (int x = minX; x <= maxX; x++)
                    into.Add(new Vector2Int(x, y));
        }
    }
}
