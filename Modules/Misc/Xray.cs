using System;
using System.Collections.Generic;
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
    ///   · id → 名字走 `public BlockInfo GetBlockInfo(UInt16 block)`（43 个 switch case，越界返回 null），
    ///     名字字段是 `F public String BlockInfo::name`，由 `Locale::GetOther(key)` 本地化，
    ///     和 `PlayerCamera::HandleBlockHover` 给方块 tooltip 用的是同一条路径；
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
        private const int ScanIdLimit = 64;
        private const int MaxHits = 512;
        private const int LabelFontBase = 10;
        private const float LabelWidthBase = 150f;

        internal static bool Active;
        private static bool _dirty = true;

        private static string Placeholder => L.T("（未加载）", "(not loaded)");

        /// <summary>
        /// 方块 id 分组。id 顺序来自 `il 'WorldGeneration::GetBlockInfo'` 的 43 个 switch case
        /// （0 air，1 lightrock … 34 copper，35 ilmenite … 42 indestructiblealloy），id 0（空气）不在任何组里。
        /// </summary>
        private sealed class BlockGroup
        {
            public string Zh;
            public string En;
            public int[] Ids;
        }

        private static readonly BlockGroup[] Groups =
        {
            new BlockGroup { Zh = "矿物", En = "Ores", Ids = new[] { 34, 35 } },
            new BlockGroup { Zh = "常见岩层", En = "Rock", Ids = new[] { 1, 2, 13, 17, 18, 19 } },
            new BlockGroup { Zh = "深层岩层", En = "Deep rock", Ids = new[] { 14, 30, 37, 38, 39 } },
            new BlockGroup { Zh = "危险方块", En = "Hazard", Ids = new[] { 22, 36, 42 } },
            new BlockGroup { Zh = "沙土", En = "Soil", Ids = new[] { 12, 15, 16 } },
            new BlockGroup { Zh = "冰雪", En = "Ice", Ids = new[] { 26, 27, 28, 29 } },
            new BlockGroup { Zh = "植物", En = "Plant", Ids = new[] { 23, 24, 25, 40 } },
            new BlockGroup { Zh = "菌类", En = "Fungus", Ids = new[] { 31, 32, 33, 41 } },
            new BlockGroup { Zh = "建材", En = "Building", Ids = new[] { 5, 6, 11, 20, 21 } },
            new BlockGroup { Zh = "材质", En = "Material", Ids = new[] { 7, 8, 9, 10 } },
            new BlockGroup { Zh = "杂物", En = "Debris", Ids = new[] { 3, 4 } }
        };

        // id → 本地化名（索引 = 方块 id，null = 无效 id）。跟着世界实例和游戏语言一起失效。
        private static string[] _names;
        private static int _nameCount;
        private static int _nameVersion;
        private static WorldGeneration _nameWorld;
        private static string _nameLang;

        private struct Hit
        {
            public Vector2 World;
            public ushort Id;
            public float SqrDist;
        }

        private static readonly Comparison<Hit> ByNear = (a, b) => a.SqrDist.CompareTo(b.SqrDist);

        private readonly EnumSetting _pickCategory;
        private readonly EnumSetting _pickBlock;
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
        private int _pickerVersion = -1;
        private int _pickerLang = -1;

        private GUIStyle _labelStyle;
        private float _lineWidth;
        private float _labelWidth;
        private float _labelHeight;

        public Xray()
        {
            _pickCategory = Add(new EnumSetting("pickCategory", L.T("方块分类", "Block category"), new[] { Placeholder }));
            _pickBlock = Add(new EnumSetting("pickBlock", L.T("方块", "Block"), new[] { Placeholder }));
            _toggle = Add(new ActionSetting("toggle", ToggleText, ToggleSelected));
            _clear = Add(new ActionSetting("clear", ClearText, ClearTargets));
            _targets = Add(new TextSetting("targets", L.T("已选方块 id", "Target block ids"), "34,35"));
            _targets.Visible = () => false; // 纯存储：id 以逗号分隔落盘，界面用上面的分类下拉框维护
            _radius = Add(new SliderSetting("radius", L.T("半径（格）", "Radius (blocks)"), 32.0, 4.0, 64.0, 0));
            _color = Add(new ColorSetting("color", L.T("轮廓颜色", "Outline color"), Theme.Hex("#FF6BD6")));
            _arrowLimit = Add(new SliderSetting("arrowLimit", L.T("屏幕外箭头上限", "Offscreen arrows"), 8.0, 1.0, 32.0, 0));
            _showNames = Add(new BoolSetting("showNames", L.T("显示方块名", "Show block names"), true));

            _pickCategory.Changed += SyncBlockOptions;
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
                SyncPicker();
                Rebuild();
            }
            catch (Exception e) { MiscLog.Once("Xray.OnUpdate", e); }
        }

        public bool Visible => Active && _hits.Count > 0;

        internal static void Invalidate() => _dirty = true;

        // ───────────────────────── 方块名表（BlockInfo.name，游戏本地化）─────────────────────────

        /// <summary>返回 false 表示世界还没就绪；名字随世界实例 / 游戏语言失效重建。</summary>
        private static bool EnsureNames()
        {
            WorldGeneration world = WorldGeneration.world;
            string lang = Locale.currentLangName;

            if (world == null)
            {
                if (_names != null)
                {
                    _names = null;
                    _nameCount = 0;
                    _nameWorld = null;
                    _nameVersion++;
                }
                return false;
            }

            if (_names != null && _nameWorld == world && string.Equals(_nameLang, lang, StringComparison.Ordinal))
                return _nameCount > 0;

            string[] names = new string[ScanIdLimit];
            int count = 0;
            for (int id = 1; id < ScanIdLimit; id++)
            {
                BlockInfo info;
                try { info = world.GetBlockInfo((ushort)id); }
                catch (Exception e) { MiscLog.Once("Xray.GetBlockInfo", e); break; }
                if (info == null) break;
                names[id] = string.IsNullOrEmpty(info.name) ? "#" + id : info.name;
                count = id;
            }

            _names = names;
            _nameCount = count;
            _nameWorld = world;
            _nameLang = lang;
            _nameVersion++;
            if (count > 0)
                MiscLog.Info("矿透方块表已建立：" + count + " 种方块 (xray block table: " + count + " block types)");
            return count > 0;
        }

        private static string NameOf(int id)
            => _names != null && id > 0 && id < _names.Length && _names[id] != null ? _names[id] : "#" + id;

        // ───────────────────────── 分类下拉框 ─────────────────────────

        private void SyncPicker()
        {
            bool ready = EnsureNames();
            int version = ready ? _nameVersion : -1;
            int lang = (int)L.Language;
            if (version == _pickerVersion && lang == _pickerLang) return;
            _pickerVersion = version;
            _pickerLang = lang;

            string[] labels = new string[Groups.Length];
            for (int i = 0; i < Groups.Length; i++)
                labels[i] = ready ? L.T(Groups[i].Zh, Groups[i].En) : Placeholder;
            _pickCategory.SetOptions(labels, _pickCategory.Index);
            SyncBlockOptions();
        }

        private void SyncBlockOptions()
        {
            int[] ids = SelectedIds();
            string[] labels;
            if (ids == null || ids.Length == 0) labels = new[] { Placeholder };
            else
            {
                labels = new string[ids.Length];
                for (int i = 0; i < ids.Length; i++) labels[i] = NameOf(ids[i]);
            }
            _pickBlock.SetOptions(labels, 0);
        }

        private int[] SelectedIds()
        {
            int index = _pickCategory.Index;
            return index >= 0 && index < Groups.Length ? Groups[index].Ids : null;
        }

        private int SelectedBlockId()
        {
            int[] ids = SelectedIds();
            int index = _pickBlock.Index;
            return ids != null && index >= 0 && index < ids.Length ? ids[index] : 0;
        }

        // ───────────────────────── 目标集合（id 逗号分隔，落盘在隐藏的 TextSetting）─────────────────────────

        private string ToggleText()
        {
            int id = SelectedBlockId();
            if (id <= 0) return L.T("（没有可用方块）", "(no block)");
            string name = NameOf(id);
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
                sb.Append(ids[i].ToString(System.Globalization.CultureInfo.InvariantCulture));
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
            if (!EnsureNames()) return;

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
                Vector3 screen = cam.WorldToScreenPoint(world);
                if (screen.z <= 0f)
                {
                    PushArrow(cam, hit, origin);
                    continue;
                }

                // BlockToWorldPos 给的是方块中心，一格 = 1 世界单位 ⇒ 半格 = 0.5。
                // 用中心 + (0.5,0) 的投影差量出半格在屏幕上的像素长度（正交相机下两轴同尺度，且与相机旋转无关）。
                Vector3 edge = cam.WorldToScreenPoint(new Vector3(hit.World.x + 0.5f, hit.World.y, 0f));
                float half = Mathf.Max(0.5f, new Vector2(edge.x - screen.x, edge.y - screen.y).magnitude);

                float sx = screen.x;
                float sy = screenHeight - screen.y;
                Rect rect = new Rect(sx - half, sy - half, half * 2f, half * 2f);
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
                        NameOf(hit.Id),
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
                HudArrow.Draw(_arrows[i], screenCenter, color, screenWidth, screenHeight, _labelStyle, _labelWidth, _labelHeight);
        }

        private void PushArrow(Camera cam, Hit hit, Vector3 origin)
        {
            Vector3 world = hit.World;
            _arrows.Add(new HudArrow.Hit
            {
                Dir = HudArrow.Direction(cam, world),
                Distance = Vector3.Distance(origin, world),
                Label = NameOf(hit.Id)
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
