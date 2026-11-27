using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.Modules.Render
{
    /// <summary>
    /// 爆炸物倒计时。AsmScan 已核实程序集里没有 C4 / Bomb / Grenade / Dynamite 类型，能炸的放置物是：
    ///   · MineScript（地雷）：public float timeSincePressed；private bool pressed; private bool exploded;
    ///     Update() 的 IL：if (!pressed) return; timeSincePressed += Time.deltaTime; if (exploded) return;
    ///                     if (timeSincePressed &gt; 0.8f) { exploded = true; build.health = 0; WorldGeneration.CreateExplosion(...); }
    ///     ⇒ 引信固定 0.8s，倒计时只在 pressed 后递增，爆炸后不再重置 → 判定条件 0 &lt; timeSincePressed &lt;= 0.8。
    ///   · GunmineScript（枪雷）：public float cooldown；OnWillRenderObject() 命中 Body/Limb 且 cooldown&lt;=0 时开火并把 cooldown 设为 6f，
    ///     未命中时 cooldown -= deltaTime。⇒ 显示的是剩余冷却（命中后不会递减，与游戏逻辑一致）。
    /// 缓存：两个类型各自 FindObjectsOfType 每 0.5s 一次，WorldGeneration.RegenerateWorld 时失效。
    ///
    /// 玩家扔出的炸药棒（AsmScan 已核实）：程序集里没有 Dynamite 类型，炸药棒是 id 为 "dynamite" 的 Item
    /// 加上 CustomItemBehaviour 组件（成员 F item / F public Int32 state / F public Object[] data）。
    /// 点火发生在 Item/&lt;&gt;c::&lt;SetupItems&gt;b__43_223（ItemInfo "dynamite" 的 useAction），IL 全文：
    ///   if (data != null &amp;&amp; data.Length != 0 &amp;&amp; (bool)data[0]) return;   // 已点着就返回
    ///   SpriteRenderer.enabled = true; AudioSource.Play();
    ///   Invoke("DynamiteExplode", 5f);  data = new object[]{ true };
    /// ⇒ 引信 = 5.0s，且「已点着」标志就是 data[0]==true；剩余时间没有任何字段保存（走的是 MonoBehaviour.Invoke 定时器），
    ///   所以本模块用 data[0] 的 false→true 跳变记下点火时刻，再用 5s 倒推剩余。
    /// 扫描周期用 0.1s（倒计时精度 0.1s），对象被 DynamiteExplode 里的 Destroy 销毁后自动从列表消失；
    /// 已扔出的炸药棒 GameObject 不变，因此「扔出后仍在倒计时」同样能画到（锚点用该物件自己的 transform）。
    /// </summary>
    public sealed class ExplosiveTimer : ModuleBase
    {
        private const float RefreshInterval = 0.5f;
        private const float MineFuse = 0.8f;
        private const float DynamiteFuse = 5f;
        private const float DynamiteRefresh = 0.1f;

        private static readonly List<MineScript> _mines = new List<MineScript>();
        private static readonly List<GunmineScript> _gunmines = new List<GunmineScript>();
        private static readonly List<CustomItemBehaviour> _dynamites = new List<CustomItemBehaviour>();
        private static readonly Dictionary<int, float> _ignited = new Dictionary<int, float>();
        private static readonly HashSet<int> _seen = new HashSet<int>();
        private static readonly List<int> _stale = new List<int>();

        private readonly ColorSetting _color;
        private readonly SliderSetting _size;
        private readonly BoolSetting _showMines;
        private readonly BoolSetting _showGunmines;
        private readonly BoolSetting _showDynamite;

        private static float _nextRefresh;
        private static float _nextDynamiteRefresh;

        public ExplosiveTimer()
        {
            _color = Add(new ColorSetting("color", L.T("文字颜色", "Text colour"), Theme.Hex("#FF5A3C")));
            _size = Add(new SliderSetting("size", L.T("文字大小", "Text size"), 12.0, 8.0, 28.0, 0, "px"));
            _showMines = Add(new BoolSetting("mines", L.T("地雷引信", "Mine fuse"), true));
            _showGunmines = Add(new BoolSetting("gunmines", L.T("枪雷冷却", "Gunmine cooldown"), true));
            _showDynamite = Add(new BoolSetting("dynamite", L.T("炸药棒引信", "Dynamite fuse"), true));
        }

        public override string Name => "ExplosiveTimer";

        public override string DisplayName => L.T("爆炸物倒计时", "Explosive timer");

        public override string Description => L.T(
            "在已放置的地雷上画出剩余引信（0.8s）、在枪雷上画出剩余冷却（6s）、在已点燃的炸药棒（含刚扔出去的）上画出剩余引信（5.0s）。",
            "Draws the remaining fuse (0.8s) on mines, the remaining cooldown (6s) on gunmines, and the remaining fuse (5.0s) on lit dynamite, including sticks you just threw.");

        public override ModuleCategory Category => ModuleCategory.Render;

        internal static void Invalidate() => _nextRefresh = 0f;

        public override void OnEnable()
        {
            _mines.Clear();
            _gunmines.Clear();
            _dynamites.Clear();
            _ignited.Clear();
            _nextRefresh = 0f;
            _nextDynamiteRefresh = 0f;
        }

        public override void OnDisable()
        {
            _mines.Clear();
            _gunmines.Clear();
            _dynamites.Clear();
            _ignited.Clear();
        }

        public override void OnUpdate()
        {
            try
            {
                if (Time.unscaledTime >= _nextDynamiteRefresh)
                {
                    _nextDynamiteRefresh = Time.unscaledTime + DynamiteRefresh;
                    RefreshDynamite();
                }

                if (Time.unscaledTime < _nextRefresh) return;
                _nextRefresh = Time.unscaledTime + RefreshInterval;

                _mines.Clear();
                MineScript[] mines = UnityEngine.Object.FindObjectsOfType<MineScript>();
                for (int i = 0; i < mines.Length; i++)
                    if (mines[i] != null) _mines.Add(mines[i]);

                _gunmines.Clear();
                GunmineScript[] gunmines = UnityEngine.Object.FindObjectsOfType<GunmineScript>();
                for (int i = 0; i < gunmines.Length; i++)
                    if (gunmines[i] != null) _gunmines.Add(gunmines[i]);
            }
            catch (Exception e)
            {
                RenderLog.Once("ExplosiveTimer.Update", e);
            }
        }

        /// <summary>每 0.1s 重扫一次炸药棒；data[0] 由 false 变 true 的那一帧就是点火时刻。</summary>
        private static void RefreshDynamite()
        {
            _dynamites.Clear();
            _seen.Clear();

            CustomItemBehaviour[] found = UnityEngine.Object.FindObjectsOfType<CustomItemBehaviour>();
            for (int i = 0; i < found.Length; i++)
            {
                CustomItemBehaviour behaviour = found[i];
                if (behaviour == null) continue;
                _dynamites.Add(behaviour);

                int id = behaviour.GetInstanceID();
                _seen.Add(id);

                // CustomItemBehaviour 是通用组件（同一个类还被冰晶等自定义道具使用），
                // 只认 id == "dynamite" 的 Item，避免给别的自定义道具画假倒计时。
                if (!IsDynamite(behaviour) || !IsLit(behaviour))
                {
                    _ignited.Remove(id);
                    continue;
                }

                if (!_ignited.ContainsKey(id))
                {
                    // 扫描周期 0.1s，点火最多发生在 0.1s 之前：补偿半个周期，避免倒计时系统性偏大。
                    _ignited[id] = Time.time - DynamiteRefresh * 0.5f;
                }
            }

            if (_ignited.Count == 0) return;
            _stale.Clear();
            foreach (KeyValuePair<int, float> pair in _ignited)
                if (!_seen.Contains(pair.Key)) _stale.Add(pair.Key);
            for (int i = 0; i < _stale.Count; i++) _ignited.Remove(_stale[i]);
            _stale.Clear();
        }

        /// <summary>Item::id 是 public String；炸药棒的 ItemInfo id 就是 "dynamite"（strings 扫描：Item::SetupItems 里 ldstr "dynamite"）。</summary>
        private static bool IsDynamite(CustomItemBehaviour behaviour)
        {
            Item item = behaviour.GetComponent<Item>();
            return item != null && item.id == "dynamite";
        }

        /// <summary>data[0] 是自定义行为用来标记「已点燃」的 object[] 载荷（见文件头 IL）。</summary>
        private static bool IsLit(CustomItemBehaviour behaviour)
        {
            object[] data = behaviour.data;
            if (data == null || data.Length == 0) return false;
            object first = data[0];
            return first is bool && (bool)first;
        }

        public override void OnGui()
        {
            try
            {
                Camera camera = Camera.main;
                if (camera == null) return;

                int fontSize = Mathf.Max(8, Mathf.RoundToInt(_size.ValueF * Theme.Scale));
                GUIStyle style = GuiStyles.Get(TextAnchor.MiddleCenter, fontSize);
                Color color = _color.Value;

                if (_showMines.Value)
                {
                    for (int i = 0; i < _mines.Count; i++)
                    {
                        MineScript mine = _mines[i];
                        if (mine == null) continue;
                        float elapsed = mine.timeSincePressed;
                        if (elapsed <= 0f || elapsed > MineFuse) continue;
                        DrawLabel(camera, mine.transform.position, (MineFuse - elapsed).ToString("0.00"), style, color);
                    }
                }

                if (_showGunmines.Value)
                {
                    for (int i = 0; i < _gunmines.Count; i++)
                    {
                        GunmineScript gunmine = _gunmines[i];
                        if (gunmine == null || gunmine.cooldown <= 0f) continue;
                        DrawLabel(camera, gunmine.transform.position, gunmine.cooldown.ToString("0.0") + "s", style, color);
                    }
                }

                if (_showDynamite.Value)
                {
                    float now = Time.time;
                    for (int i = 0; i < _dynamites.Count; i++)
                    {
                        CustomItemBehaviour behaviour = _dynamites[i];
                        if (behaviour == null) continue;

                        float ignitedAt;
                        if (!_ignited.TryGetValue(behaviour.GetInstanceID(), out ignitedAt)) continue;

                        float remaining = DynamiteFuse - (now - ignitedAt);
                        if (remaining <= 0f) continue;
                        DrawLabel(camera, behaviour.transform.position, remaining.ToString("0.0") + "s", style, color);
                    }
                }
            }
            catch (Exception e)
            {
                RenderLog.Once("ExplosiveTimer.Gui", e);
            }
        }

        private static void DrawLabel(Camera camera, Vector3 world, string text, GUIStyle style, Color color)
        {
            Vector3 screen = camera.WorldToScreenPoint(world);
            if (screen.z <= 0f) return;

            float x = screen.x;
            float y = Screen.height - screen.y;
            Vector2 size = GD.Measure(text, style);
            Rect rect = new Rect(x - size.x * 0.5f - 4f, y - size.y - 12f * Theme.Scale, size.x + 8f, size.y + 2f);
            GD.Fill(rect, Theme.WithAlpha(Theme.Background, 0.6f));
            GD.Text(rect, text, style, color);
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(WorldGeneration), "RegenerateWorld")]
    internal static class ExplosiveTimerInvalidatePatch
    {
        [HarmonyLib.HarmonyPostfix]
        private static void Postfix() => ExplosiveTimer.Invalidate();
    }
}
