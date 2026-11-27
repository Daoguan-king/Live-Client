using Live.GUI;
using GD = Live.GUI.Draw;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 自己画的生物血条（游戏没有可复用的世界空间血条类型）。
    /// 血量取值：Body.brainHealth 与每个 Limb 的 min(skinHealth, muscleHealth) 的最小值；
    /// 三个字段在 Body::.ctor / Limb::.ctor 里都初始化为 100（IL 已核实），因此 /100 归一化才是满分。
    /// 刻意不用 bloodVolumePercentage：它的 IL 是 0.5 + bloodVolume / 200，不是血量占比。
    /// </summary>
    internal static class HealthBar
    {
        internal static float Fraction(Body body)
        {
            if (body == null) return 0f;

            float worst = Mathf.Clamp01(body.brainHealth * 0.01f);

            Limb[] limbs = body.limbs;
            if (limbs != null)
            {
                for (int i = 0; i < limbs.Length; i++)
                {
                    Limb limb = limbs[i];
                    if (limb == null) continue;

                    float part = Mathf.Min(limb.skinHealth, limb.muscleHealth) * 0.01f;
                    if (part < worst) worst = part;
                }
            }

            return Mathf.Clamp01(worst);
        }

        internal static void Draw(Rect bar, Body body, Color fill)
        {
            if (body == null || bar.width <= 0f || bar.height <= 0f) return;

            GD.Fill(bar, Theme.WithAlpha(Theme.Background, 0.85f));

            float innerWidth = bar.width - 2f;
            float innerHeight = bar.height - 2f;
            Rect inner = innerWidth > 0f && innerHeight > 0f
                ? new Rect(bar.x + 1f, bar.y + 1f, innerWidth, innerHeight)
                : bar;

            float fraction = Fraction(body);
            if (fraction > 0f) GD.Fill(new Rect(inner.x, inner.y, inner.width * fraction, inner.height), fill);

            GD.Border(bar, Theme.WithAlpha(Theme.Text, 0.35f), 1f);
        }
    }
}