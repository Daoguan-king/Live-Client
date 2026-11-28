using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 矿透：把玩家自定义的方块类型（非实体）在屏幕上描出轮廓 + 名字，屏幕外的目标在屏幕边缘画
    /// 方向箭头 + 距离，箭头样式与查找（Search）完全一致——两者共用 <see cref="HudArrow"/>，不复制第二份。
    ///
    /// 方块数据来源（AsmScan 复核，见报告）：
    ///   · WorldGeneration（public MonoBehaviour，public static WorldGeneration world，Awake 里 stsfld 自己）；
    ///     F private UInt16[,] worldBlocks 是方块 id 网格，公开读口是
    ///     `public UInt16 GetBlock(Vector2Int pos)`（内部 Math.Clamp 到 [0,width-1]/[0,height-1]，不会越界抛异常）
    ///     和 `public UInt16 GetBlock(Vector2Int)` / `GetBlock(Vector2)`；
    ///   · id → 名字/分组全部走 <see cref="BlockTable"/> 这一张表（唯一副本，带来源注释与自检，见那个类）：
    ///     id → Locale key 来自 `WorldGeneration::GetBlockInfo(UInt16)` 的 43 路 switch，名字字段是
    ///     `F public String BlockInfo::name`（= Locale::GetOther(key) 的返回值，和 PlayerCamera::HandleBlockHover
    ///     给方块 tooltip 用的是同一条路径）；分组是模组自己的 11 组，也只在 BlockTable 里写一次。
    ///     世界就绪后 BlockTable 会用真名与表逐条比对，不一致只记一条日志并把该 id 标成「未命名 #id」。
    ///   · 坐标换算直接用游戏自己的两个函数（IL 已核对）：`WorldToBlockPos(Vector2)` = (int)(x+halfWidth),
    ///     (int)(y+halfHeight)；`BlockToWorldPos(Vector2Int)` = (bx-halfWidth+0.5, by-halfHeight+0.5)，
    ///     即 BlockToWorldPos 返回的是方块**中心**，一格 = 1 世界单位（游戏自己的 hoverSquare 就是这么摆的：
    ///     Set_position(BlockToWorldPos(...)) + localScale = Vector3.one）。
    ///
    /// 性能：绝不每帧扫世界。命中集合按 0.5s（= EntityCache.RefreshInterval）重建一次，另外三种情况立即失效：
    /// 目标集合/半径改了、WorldGeneration 实例换了（换图/读档）、RegenerateWorld postfix 触发。
    /// 扫描范围是玩家周围 radius 格（默认 32，上限 64）与 [0,width-1]×[0,height-1] 的交集。
    /// </summary>
    public sealed class Xray : ModuleBase, IHudElement
    {
        private const float RebuildInterval = 0.5f;
        private const int ScanIdLimit = BlockTable.ScanLimit;
        private const int MaxHits = 512;
        private const int LabelFontBase = 10;
        private const float LabelWidthBase = 150f;

        internal static bool Active;
        private static bool _dirty = true;

        private struct Hit
        {
            public Vector2 World;
            public ushort Id;
            public float SqrDist;
        }

        private static readonly Comparison<Hit> ByNear = (a, b) => a.SqrDist.CompareTo(b.SqrDist);

        private readonly CategoryPicker _picker;
        private readonly ActionSetting _toggle;
        private readonly ActionSetting _clear;
        private readonly TextSetting _targets;
        private readonly SliderSetting _radius;
        private readonly ColorSetting _color;
        private readonly SliderSetting _arrowLimit;
        private readonly BoolSetting _showNames;

        private readonly HashSet<int> _targetSet = new HashSet<int>();
        private readonly List<Hit> _hits = new List<Hit>();
        private readonly List<HudArrow.Hit> _arrows = new List<HudArrow.Hit>();

        private string _builtTargets;
        private float _builtRadius = float.NaN;
        private float _nextRebuild = float.NegativeInfinity;

        private GUIStyle _labelStyle;
        private float _lineWidth;
        private float _labelWidth;
        private float _labelHeight;

        public Xray()
        {
            // 键名与显示名不变：pickCategory / pickBlock（分类 → 方块），数据源是 BlockTable 的 11 组。
            _picker = new CategoryPicker("Xray", "pickCategory", L.T("方块分类", "Block category"),
                "pickBlock", L.T("方块", "Block"), s => Add(s), PickerSignature, BuildBlockGroups);
            _toggle = Add(new ActionSetting("toggle", ToggleText, ToggleSelected));
            _clear = Add(new ActionSetting("clear", ClearText, ClearTargets));
            _targets = Add(new TextSetting("targets", L.T("已选方块 id", "Target block ids"), "34,35"));
            _targets.Visible = () => false; // 纯存储：id 以逗号分隔落盘，界面用上面的分类下拉框维护
            _radius = Add(new SliderSetting("radius", L.T("半径（格）", "Radius (blocks)"), 32.0, 4.0, 64.0, 0));
            _color = Add(new ColorSetting("color", L.T("轮廓颜色", "Outline color"), Theme.Hex("#FF6BD6")));
            _arrowLimit = Add(new SliderSetting("arrowLimit", L.T("屏幕外箭头上限", "Offscreen arrows"), 8.0, 1.0, 32.0, 0));
            _showNames = Add(new BoolSetting("showNames", L.T("显示方块名", "Show block names"), true));
        }

        public override string Name => "Xray";

        public override string DisplayName => L.T("矿透", "Xray");

        public override string Description => L.T(
            "把选中的方块类型全部描出轮廓并标名字，隔着墙也能看见；屏幕外的目标在屏幕边缘显示方向箭头与距离。" +
            "用「方块分类 + 方块 + 加入/移出」维护列表（默认铜矿 34 / 钛铁矿 35）。" +
            "只扫描玩家周围半径内的方块（0.5 秒一次，不每帧扫世界），方块名取自游戏本地化表，语言切换后自动重建。",
            "Outlines every selected block type with its name, visible through walls; off-screen targets get " +
            "an edge arrow with distance. Maintain the list with the category/block dropdowns plus Add/Remove " +
            "(defaults: copper 34 and ilmenite 35). Scans only the configured radius, once every 0.5s; block names come from the game's own localization table and are rebuilt after a language switch.");

        public override ModuleCategory Category => ModuleCategory.Misc;

        public override void OnEnable()
        {
            Active = true;
            _dirty = true;
            HudLayer.Register(this);
        }

        public override void OnDisable()
        {
            Active = false;
            HudLayer.Unregister(this);
            _hits.Clear();
            _arrows.Clear();
        }

        public override void OnUpdate()
        {
            if (!Active) return;
            try
            {
                _picker.Sync();
                Rebuild();
            }
            catch (Exception e) { MiscLog.Once("Xray.OnUpdate", e); }
        }

        public bool Visible => Active && _hits.Count > 0;

        internal static void Invalidate() => _dirty = true;

        // ───────────────────────── 分类下拉框（分类 → 方块，数据源 = BlockTable）─────────────────────────

        /// <summary>数据源签名：方块名表版本（世界/语言/自检结果变化时 +1）与界面语言。</summary>
        private static int PickerSignature()
        {
            BlockTable.Refresh();
            return (BlockTable.Version * 397) ^ (int)L.Language;
        }

        private static void BuildBlockGroups(CategoryPicker picker)
        {
            for (int group = 0; group < BlockTable.GroupCount; group++)
            {
                int[] ids = BlockTable.IdsOfGroup(group);
                if (ids == null || ids.Length == 0) continue;

                List<CategoryPicker.Entry> entries = new List<CategoryPicker.Entry>(ids.Length);
                for (int i = 0; i < ids.Length; i++)
                {
                    entries.Add(new CategoryPicker.Entry
                    {
                        Id = ids[i].ToString(CultureInfo.InvariantCulture),
                        Display = BlockTable.Label(ids[i])
                    });
                }
                picker.Group(BlockTable.GroupLabel(group), entries);
            }
        }

        private int SelectedBlockId()
        {
            CategoryPicker.Entry entry = _picker.Current;
            return int.TryParse(entry.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ? id : 0;
        }

        // ───────────────────────── 目标集合（id 逗号分隔，落盘在隐藏的 TextSetting）─────────────────────────

        private string ToggleText()
        {
            int id = SelectedBlockId();
            if (id <= 0) return L.T("（没有可用方块）", "(no block)");
            string name = BlockTable.Label(id);
            return _targetSet.Contains(id)
                ? L.T("移出透视：", "Remove: ") + name
                : L.T("加入透视：", "Add: ") + name;
        }

        private string ClearText()
            => L.T("清空已选", "Clear") + " (" + _targetSet.Count + ")";

        private void ToggleSelected()
        {
            int id = SelectedBlockId();
            if (id <= 0) return;
            if (!_targetSet.Remove(id)) _targetSet.Add(id);
            SaveTargets();
        }

        private void ClearTargets()
        {
            _targetSet.Clear();
            SaveTargets();
        }

        private void SaveTargets()
        {
            List<int> ids = new List<int>(_targetSet);
            ids.Sort();
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < ids.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(ids[i].ToString(CultureInfo.InvariantCulture));
            }
            _targets.Value = sb.ToString(); // Changed → 自动落盘；下一拍 Rebuild 按字符串比对重新解析
            _dirty = true;
        }

        private void ParseTargets(string raw)
        {
            _targetSet.Clear();
            if (string.IsNullOrEmpty(raw)) return;
            string[] parts = raw.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i].Trim(), out int id)) continue;
                if (id <= 0 || id >= ScanIdLimit) continue;
                _targetSet.Add(id);
            }
        }

        // ───────────────────────── 命中集合（0.5s 冷却 + 失效位）─────────────────────────

        private void Rebuild()
        {
            string raw = _targets.Value;
            if (!string.Equals(raw, _builtTargets, StringComparison.Ordinal))
            {
                _builtTargets = raw;
                ParseTargets(raw);
                _dirty = true;
            }

            float radius = _radius.ValueF;
            if (!Mathf.Approximately(radius, _builtRadius))
            {
                _builtRadius = radius;
                _dirty = true;
            }

            float now = Time.unscaledTime;
            if (!_dirty && now < _nextRebuild) return;
            _nextRebuild = now + RebuildInterval;
            _dirty = false;

            _hits.Clear();
            if (_targetSet.Count == 0) return;

            WorldGeneration world = WorldGeneration.world;
            if (world == null || !world.worldExists || world.generatingWorld) return;

            Body player = EntityCache.PlayerBody;
            if (player == null) return;
            Vector2 playerPos = player.transform.position;
            Vector2Int center = world.WorldToBlockPos(playerPos);

            int r = Mathf.Max(1, Mathf.RoundToInt(radius));
            int x0 = Mathf.Max(0, center.x - r);
            int x1 = Mathf.Min((int)world.width - 1, center.x + r);
            int y0 = Mathf.Max(0, center.y - r);
            int y1 = Mathf.Min((int)world.height - 1, center.y + r);

            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    ushort id = world.GetBlock(new Vector2Int(x, y));
                    if (!_targetSet.Contains(id)) continue;

                    Vector2 world2d = world.BlockToWorldPos(new Vector2Int(x, y));
                    Vector2 delta = world2d - playerPos;
                    _hits.Add(new Hit { World = world2d, Id = id, SqrDist = delta.sqrMagnitude });
                }
            }

            if (_hits.Count > MaxHits)
            {
                _hits.Sort(ByNear);
                _hits.RemoveRange(MaxHits, _hits.Count - MaxHits);
            }
        }

        // ───────────────────────── 绘制 ─────────────────────────

        public void Draw()
        {
            if (!Active || _hits.Count == 0) return;

            Camera cam = Camera.main;
            if (cam == null) return;

            float scale = Theme.Scale;
            _lineWidth = Mathf.Max(1f, scale);
            _labelWidth = LabelWidthBase * scale;
            int font = Mathf.Max(6, Mathf.RoundToInt(LabelFontBase * scale));
            _labelStyle = GuiStyles.Get(TextAnchor.MiddleCenter, font);
            _labelHeight = GuiStyles.LineHeightFor(font);

            Color color = _color.Value;
            bool names = _showNames.Value;
            int screenWidth = Screen.width;
            int screenHeight = Screen.height;
            Vector2 screenCenter = new Vector2(screenWidth * 0.5f, screenHeight * 0.5f);
            int limit = (int)Math.Round(_arrowLimit.Value);

            Body player = EntityCache.PlayerBody;
            Vector3 origin = player != null ? player.transform.position : cam.transform.position;

            _arrows.Clear();

            for (int i = 0; i < _hits.Count; i++)
            {
                Hit hit = _hits[i];
                Vector3 world = hit.World;
                if (!WorldProject.TryProject(cam, world, out Vector2 screen))
                {
                    PushArrow(cam, hit, origin);
                    continue;
                }

                // BlockToWorldPos 给的是方块中心，一格 = 1 世界单位 ⇒ 半格 = 0.5；中心 + (0.5,0) 的投影差量
                // （像素长度，正交相机下两轴同尺度且与相机旋转无关）现在在 WorldProject.HalfCellPixels。
                float half = WorldProject.HalfCellPixels(cam, world);

                Rect rect = new Rect(screen.x - half, screen.y - half, half * 2f, half * 2f);
                if (rect.xMax < 0f || rect.xMin > screenWidth || rect.yMax < 0f || rect.yMin > screenHeight)
                {
                    PushArrow(cam, hit, origin);
                    continue;
                }

                global::Live.GUI.Draw.Border(rect, color, _lineWidth);
                if (names && half >= 4f * scale)
                {
                    global::Live.GUI.Draw.Text(
                        new Rect(rect.center.x - _labelWidth * 0.5f, rect.yMax + 1f, _labelWidth, _labelHeight),
                        BlockTable.Name(hit.Id),
                        _labelStyle,
                        color);
                }
            }

            if (_arrows.Count > limit)
            {
                _arrows.Sort(HudArrow.ByDistance);
                _arrows.RemoveRange(limit, _arrows.Count - limit);
            }

            for (int i = 0; i < _arrows.Count; i++)
                HudArrow.Draw(_arrows[i], screenCenter, color, _labelStyle, _labelWidth, _labelHeight);
        }

        private void PushArrow(Camera cam, Hit hit, Vector3 origin)
        {
            Vector3 world = hit.World;
            _arrows.Add(new HudArrow.Hit
            {
                Dir = WorldProject.ArrowDirection(cam, world),
                Distance = Vector3.Distance(origin, world),
                Label = BlockTable.Name(hit.Id)
            });
        }

        /// <summary>世界重建后立刻丢弃旧命中（世界数组被换掉，旧坐标会指到新地形上）。</summary>
        [HarmonyPatch(typeof(WorldGeneration), "RegenerateWorld")]
        internal static class RegenerateWorldPatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                if (!Active) return;
                _dirty = true;
            }
        }
    }
}
