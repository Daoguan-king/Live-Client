using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 物品显示名与「是否被携带」判据（AsmScan 取证）：
    ///   · 玩家在游戏里看到的物品名来自 ItemInfo::fullName —— Item::SetupItems 在 IL_bd4d 调
    ///     Locale::GetItem(System.String)、IL_bd52 把结果存进 ItemInfo::fullName；
    ///     PlayerCamera::ItemHoverDescription 在 IL_0019 直接用 Item::get_fullName 拼提示框。
    ///   · Item::get_fullName 的取名顺序是 label（玩家改名，SaveSystem 写回）→ ItemInfo::fullName，
    ///     旧代码 EntityCache.ItemLabel 却直接退回 gameObject.name（prefab 名，英文），这就是「全是英文」的来源。
    ///   · 携带判据（任一成立即算"身上带着"）：① Body::GetAllItemsThorough() 的清单（游戏口径：
    ///     槽位物品 + 槽位物品内 Container 的子物体 + 穿着物）；② slots[slot].transform 的直接子物体；
    ///     ③ 祖先里有 Body 或 InventorySlot（槽位本身未必挂在 Body 层级下，保留这条兜底）。
    ///     三条都在 ItemNames.Carried / AddCarried 里，ESP 的「显示身上/背包物品」开关统一控制它们。
    /// </summary>
    internal static class ItemNames
    {
        private static readonly Regex RichText = new Regex("<[^>]*>", RegexOptions.Compiled);

        /// <summary>剥掉 &lt;color=…&gt; / &lt;sprite=…&gt; 标签：GuiStyles 的 richText=false，带标签会原样显示出来。</summary>
        internal static string Strip(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.IndexOf('<') < 0 ? text.Trim() : RichText.Replace(text, string.Empty).Trim();
        }

        /// <summary>把多行合成标签（水晶的「名字 + 效果」）压成一行：只有单行绘制的地方（屏幕边缘箭头）用它。</summary>
        internal static string OneLine(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('\n') < 0) return text;
            return text.Replace("\n", " · ");
        }

        /// <summary>
        /// 游戏内显示名：label（玩家改名）→ ItemInfo::fullName（本地化）→ 用 Item::id 直接查 Lang → prefab 名。
        ///
        /// 第三档为什么必须有：Item::get_Stats() IL_0000-000b 是 GlobalItems[id]，Item::GetItem IL_0000-000b
        /// 同样是 Dictionary 的**索引器**（不是 TryGetValue），id 不在表里就抛 KeyNotFoundException。
        /// 实测（UnityPy 读 resources.assets 里 Item 组件的 id，对照 Item::SetupItems IL 里的 297 个
        /// GlobalItems 键）：301 个物品预制体中有 4 个 id 不在表里 —— smallbattery / mediumbattery /
        /// largebattery / reinforcedrope。这 4 个永远拿不到 fullName（ItemInfo::fullName 全程序集只有
        /// SetupItems 末尾那一个 WRITE 点，AsmScan fld 可查），旧代码直接退回 prefab 名，于是地上一直是
        /// 英文（zh-CN.json:494-498 明明有「小型电池 / 中型电池 / 大型电池」）。加上这一档就补上了。
        ///
        /// 最后一档才是 prefab 名：Locale::GetString IL_003c-0041 查不到时返回键本身，所以「结果等于 id」
        /// 视为没有本地化名，继续往下退（reinforcedrope 就是这种：Lang 里没有它的条目）。
        /// </summary>
        internal static string Of(Item item)
        {
            if (item == null) return string.Empty;

            string label = Strip(item.label);
            if (label.Length > 0) return label;

            try
            {
                ItemInfo stats = item.Stats;
                string full = stats == null ? string.Empty : Strip(stats.fullName);
                if (full.Length > 0) return full;
            }
            catch (Exception e) { RenderLog.Once("ItemNames.Of", e); }

            string localized = LangItemName(item.id);
            if (localized.Length > 0) return localized;

            return item.gameObject == null ? string.Empty : item.gameObject.name;
        }

        /// <summary>Item::id → Lang（Locale::GetItem = 游戏的物品名表）。查不到时游戏返回 id 本身，按「没名字」处理。</summary>
        private static string LangItemName(string id)
        {
            if (string.IsNullOrEmpty(id)) return string.Empty;

            try
            {
                string name = Strip(Locale.GetItem(id));
                if (name.Length > 0 && !string.Equals(name, id, StringComparison.Ordinal)) return name;
            }
            catch (Exception e) { RenderLog.Once("ItemNames.LangItemName", e); }

            return string.Empty;
        }

        private static readonly HashSet<int> CarriedIds = new HashSet<int>();
        private static float _nextCarried = float.NegativeInfinity;

        /// <summary>
        /// 重建「被携带物品」集合（与 EntityCache 同节拍，0.5s 一次；只在 GameObject 实例 id 上做哈希查找）。
        /// 两条来源，缺一不可：
        ///   ① 所有 Body 的 slots[i].transform 下的 Item —— Body::PickUpItem IL_00c4-00d7 正是
        ///      SetParent(slots[slot].transform)，摘下走同一条父子链；
        ///   ② Body::GetAllItemsThorough() —— 游戏自己的清单，额外覆盖「装进背包容器的内容」与
        ///      GetAllWearables()（穿着物）；只靠 ① 会漏掉被重新挂走/装进背包的实例。
        /// </summary>
        internal static void RefreshCarried()
        {
            float now = Time.unscaledTime;
            if (now < _nextCarried) return;
            _nextCarried = now + EntityCache.RefreshInterval;

            CarriedIds.Clear();

            // 玩家本体先收（不依赖 EntityCache.Bodies 有没有扫到它），再收其余 Body 的。
            Body player = EntityCache.PlayerBody;
            AddCarried(player);

            List<Entity> bodies = EntityCache.Bodies;
            for (int i = 0; i < bodies.Count; i++)
            {
                Body body = bodies[i].Body;
                if (body == null || body == player) continue;
                AddCarried(body);
            }
        }

        /// <summary>把一个 Body 身上/背包里的物品实例 id 收进集合。</summary>
        private static void AddCarried(Body body)
        {
            if (body == null) return;

            InventorySlot[] slots = body.slots;
            if (slots != null)
            {
                for (int s = 0; s < slots.Length; s++)
                {
                    InventorySlot slot = slots[s];
                    if (slot == null) continue;

                    Transform st = slot.transform;
                    if (st == null) continue;

                    for (int c = 0; c < st.childCount; c++)
                    {
                        Item item = st.GetChild(c).GetComponent<Item>();
                        if (item != null) CarriedIds.Add(item.gameObject.GetInstanceID());
                    }
                }
            }

            // 游戏自己的「身上所有物品」清单：Body::GetAllItemsThorough（public），它 = GetAllItems（槽位）
            // + 槽位物品里 Container 的子物体（背包内容）+ GetAllWearables()（穿着物）。
            // 只认槽位直接子物体会漏掉「装进背包容器」「被重新挂到别处」的实例，这里以游戏的清单为准。
            try
            {
                List<Item> owned = body.GetAllItemsThorough();
                if (owned == null) return;

                for (int k = 0; k < owned.Count; k++)
                {
                    Item item = owned[k];
                    if (item != null) CarriedIds.Add(item.gameObject.GetInstanceID());
                }
            }
            catch (Exception e) { RenderLog.Once("ItemNames.GetAllItemsThorough", e); }
        }

        /// <summary>被某个 Body 拿着/穿着：实例 id 命中，或祖先里有 Body / InventorySlot（任一成立）。</summary>
        internal static bool Carried(Transform t)
        {
            if (t == null) return false;
            if (CarriedIds.Count > 0 && CarriedIds.Contains(t.gameObject.GetInstanceID())) return true;
            // 挂在手上/身上的：祖先里是 Body；槽位本身未必挂在 Body 层级下，所以再看一层 InventorySlot。
            return t.GetComponentInParent<Body>() != null || t.GetComponentInParent<InventorySlot>() != null;
        }

        /// <summary>世界重载/模块关闭后作废缓存（下一次 RefreshCarried 立刻重建）。</summary>
        internal static void ResetCarried()
        {
            CarriedIds.Clear();
            _nextCarried = float.NegativeInfinity;
        }
    }

    /// <summary>
    /// 透视 ESP：物品 / 生物 / 陷阱 / 玩家（本体标记）/ 容器 / 水晶 六类各自开关与颜色，共用一条米制范围。
    /// 生物方框附带自绘血条。数据全部来自 EntityCache（0.5s 缓存），本类每帧只做投影与绘制；
    /// 物品名与携带状态另建一份 0.5s 的行缓存（ItemNames），避免每帧 GetComponent / 取本地化名。
    /// 关闭后 ModuleManager 不再调用 OnUpdate/OnGui，EntityCache 也被 Release 清空 → 零绘制、零扫描。
    /// </summary>
    public sealed class Esp : ModuleBase
    {
        private const float BoxSizeBase = 10f;
        private const float LabelWidthBase = 170f;
        private const int LabelFontBase = 10;

        private readonly BoolSetting _items;
        private readonly ColorSetting _itemColor;
        private readonly BoolSetting _carried;
        private readonly BoolSetting _bodies;
        private readonly ColorSetting _bodyColor;
        private readonly BoolSetting _traps;
        private readonly ColorSetting _trapColor;
        /// <summary>陷阱冷却时间（默认关）：标签后追加「发动 / 重置」倒计时，字段证据见 TrapTimer。</summary>
        private readonly BoolSetting _trapCooldown;
        private readonly BoolSetting _players;
        private readonly ColorSetting _playerColor;
        private readonly BoolSetting _containers;
        private readonly ColorSetting _containerColor;
        private readonly BoolSetting _crystals;
        private readonly ColorSetting _crystalColor;
        private readonly BoolSetting _crystalThroughWall;
        private readonly SliderSetting _range;
        private readonly BoolSetting _health;
        private readonly ColorSetting _healthColor;
        private readonly SliderSetting _healthWidth;
        private readonly SliderSetting _healthHeight;

        private struct ItemRow
        {
            public Transform Transform;
            public string Name;
            public bool Carried;
        }

        private readonly List<ItemRow> _itemRows = new List<ItemRow>();
        private float _nextItemRows = float.NegativeInfinity;

        /// <summary>实例 id → 冷却读数（0.5s 重建一次，与 EntityCache.Traps 同节拍；只有真有计时字段的陷阱才入表）。</summary>
        private readonly Dictionary<int, TrapTimer> _trapTimers = new Dictionary<int, TrapTimer>();
        private float _nextTrapTimers = float.NegativeInfinity;

        private Camera _cam;
        private Vector2 _origin;
        private float _rangeSqr;
        private GUIStyle _labelStyle;
        private float _labelWidth;
        private float _labelHeight;
        private float _boxSize;
        private float _boxHalf;
        private float _lineWidth;

        public Esp()
        {
            _items = Add(new BoolSetting("items", L.K("esp_items"), true));
            _itemColor = Add(new ColorSetting("itemColor", L.K("esp_item_color"), Theme.Hex("#FFD24A")));
            _carried = Add(new BoolSetting("carried", L.K("esp_show_carried_backpack_items"), false));
            // 依赖声明（Core/Settings.cs 的 Setting.DependsOn）：父开关关掉后，子项在设置面板里隐藏且不占行高，
            // 值照旧保存在配置里，重新打开父开关即恢复。
            _itemColor.DependsOn(_items);
            _carried.DependsOn(_items);

            _bodies = Add(new BoolSetting("bodies", L.K("esp_creatures"), true));
            _bodyColor = Add(new ColorSetting("bodyColor", L.K("esp_creature_color"), Theme.Hex("#FF5A5A")));
            _bodyColor.DependsOn(_bodies);

            _traps = Add(new BoolSetting("traps", L.K("esp_traps"), true));
            _trapColor = Add(new ColorSetting("trapColor", L.K("esp_trap_color"), Theme.Hex("#FF9F43")));
            // 默认关：多一列读数会挤掉 170px 标签里的陷阱名，只有想看冷却的玩家才打开。
            _trapCooldown = Add(new BoolSetting("trapCooldown", L.K("esp_trap_cooldown"), false));
            _trapColor.DependsOn(_traps);
            _trapCooldown.DependsOn(_traps);

            _players = Add(new BoolSetting("players", L.K("esp_players_self_marker"), false));
            _playerColor = Add(new ColorSetting("playerColor", L.K("esp_player_color"), Theme.Hex("#00D9FF")));
            _playerColor.DependsOn(_players);

            _containers = Add(new BoolSetting("containers", L.K("esp_containers"), true));
            _containerColor = Add(new ColorSetting("containerColor", L.K("esp_container_color"), Theme.Hex("#C08BFF")));
            _containerColor.DependsOn(_containers);

            // 特殊水晶（第七层起生成的那种）：效果名由 EntityCache.Crystals 预先拼好，这里只负责画。
            // 做成 Esp 的子开关而不是独立模块：它复用 EntityCache 的 0.5s 快照、Esp 的范围/投影/标签尺寸，
            // 独立模块要自带 Acquire/Release、HudLayer 注册、范围滑块和第二份 DrawAt，没有收益。
            _crystals = Add(new BoolSetting("crystals", L.K("esp_crystals"), true));
            _crystalColor = Add(new ColorSetting("crystalColor", L.K("esp_crystal_color"), Theme.Hex("#4DE1FF")));
            _crystalThroughWall = Add(new BoolSetting("crystalThroughWall",
                L.K("esp_crystals_through_walls"), true));
            _crystalColor.DependsOn(_crystals);
            _crystalThroughWall.DependsOn(_crystals);

            _range = Add(new SliderSetting("range", L.K("esp_range"), 60.0, 5.0, 150.0, 0, " m"));

            _health = Add(new BoolSetting("health", L.K("esp_creature_health_bars"), true));
            _healthColor = Add(new ColorSetting("healthColor", L.K("esp_health_color"), Theme.Hex("#00D900")));
            _healthWidth = Add(new SliderSetting("healthWidth", L.K("esp_bar_width"), 26.0, 6.0, 80.0, 0, " px"));
            _healthHeight = Add(new SliderSetting("healthHeight", L.K("esp_bar_height"), 3.0, 1.0, 8.0, 0, " px"));
            // 血条只画在生物/敌对生物的方框上（Esp.cs:364、366 传 health=true，509 才读 _health），
            // 所以整个血条组挂在「生物」下；颜色/宽高再挂在自己的父开关下（链式求值）。
            _health.DependsOn(_bodies);
            _healthColor.DependsOn(_health);
            _healthWidth.DependsOn(_health);
            _healthHeight.DependsOn(_health);
        }

        public override string Name => "Esp";

        public override string DisplayName => L.K("esp");

        public override string Description => L.K("tooltip_esp");

        public override ModuleCategory Category => ModuleCategory.Render;

        public override void OnEnable() => EntityCache.Acquire();

        public override void OnDisable()
        {
            EntityCache.Release();
            // L22：ItemNames.CarriedIds 是 Esp/Radar/Search 共用的缓存；还有别的消费者（EntityCache.Active）时不能清，
            // 否则 RADAR/搜索会把背包里的物品当成世界物品画出来（下一次自身 Refresh 前）。
            if (!EntityCache.Active) ItemNames.ResetCarried();
            _itemRows.Clear();
            _nextItemRows = float.NegativeInfinity;
            _trapTimers.Clear();
            _nextTrapTimers = float.NegativeInfinity;
        }

        public override void OnUpdate()
        {
            try
            {
                EntityCache.Ensure();
                ItemNames.RefreshCarried();
                RefreshItemRows();
                RefreshTrapTimers();
                RefreshTrapTexts();
            }
            catch (Exception e) { RenderLog.Once("Esp.OnUpdate", e); }
        }

        /// <summary>物品名 + 携带状态的行缓存：与 EntityCache 同一节拍重建，绝不每帧 GetComponent。</summary>
        private void RefreshItemRows()
        {
            if (!_items.Value) { _itemRows.Clear(); return; }

            float now = Time.unscaledTime;
            if (now < _nextItemRows) return;
            _nextItemRows = now + EntityCache.RefreshInterval;

            _itemRows.Clear();
            List<Entity> items = EntityCache.Items;
            for (int i = 0; i < items.Count; i++)
            {
                Transform t = items[i].Transform;
                if (t == null) continue;

                Item item = t.GetComponent<Item>();
                if (item == null) continue;

                _itemRows.Add(new ItemRow
                {
                    Transform = t,
                    Name = ItemNames.Of(item),
                    Carried = ItemNames.Carried(t)
                });
            }
        }

        public override void OnGui()
        {
            // M25：纯绘制入口，只在 Repaint 趟跑（投影/射线/标签拼接每帧只需一次）。
            Event current = Event.current;
            if (current != null && current.type != EventType.Repaint) return;

            try { RenderEsp(); }
            catch (Exception e) { RenderLog.Once("Esp.OnGui", e); }
        }

        private void RenderEsp()
        {
            Camera cam = Camera.main;
            if (cam == null) return;

            Body player = EntityCache.PlayerBody;

            _cam = cam;
            _origin = player == null ? Vector2.zero : (Vector2)player.transform.position;
            _rangeSqr = _range.ValueF * _range.ValueF;
            _boxSize = BoxSizeBase * Theme.Scale;
            _boxHalf = _boxSize * 0.5f;
            _lineWidth = Mathf.Max(1f, Theme.Scale);
            _labelWidth = LabelWidthBase * Theme.Scale;
            _labelStyle = GuiStyles.Get(TextAnchor.MiddleCenter, Mathf.Max(6, Mathf.RoundToInt(LabelFontBase * Theme.Scale)));
            _labelHeight = GuiStyles.LineHeightFor(Mathf.Max(6, Mathf.RoundToInt(LabelFontBase * Theme.Scale)));

            if (_items.Value) DrawItems();
            if (_bodies.Value)
            {
                DrawList(EntityCache.Bodies, _bodyColor.Value, true, player);
                // 守卫与「暗影爬行者」这类生物都不是 Body，统一由 EntityCache.Hostiles 提供（同一 0.5s 缓存）。
                DrawList(EntityCache.Hostiles, _bodyColor.Value, true, player);
            }
            if (_traps.Value) DrawTraps();
            if (_containers.Value) DrawList(EntityCache.Containers, _containerColor.Value, false, null);
            if (_crystals.Value) DrawList(EntityCache.Crystals, _crystalColor.Value, false, null, _crystalThroughWall.Value);

            if (_players.Value && player != null)
            {
                Entity self = new Entity
                {
                    Transform = player.transform,
                    Label = L.K("esp_you"),
                    Body = player
                };
                DrawOne(self, _playerColor.Value, false, null);
            }
        }

        /// <summary>
        /// 物品层。默认不画「身上/背包里的物品」：ItemRow.Carried 由 ItemNames 计算，
        /// 覆盖 ① 槽位直接子物体 ② Body::GetAllItemsThorough（背包容器内容 + 穿着物）
        /// ③ 祖先里有 Body 或 InventorySlot 三条路径，开关一键全控。
        /// </summary>
        private void DrawItems()
        {
            bool showCarried = _carried.Value;
            for (int i = 0; i < _itemRows.Count; i++)
            {
                ItemRow row = _itemRows[i];
                if (row.Transform == null) continue;
                if (row.Carried && !showCarried) continue;
                DrawAt(row.Transform.position, row.Name, _itemColor.Value, false, new Entity());
            }
        }

        /// <summary>
        /// 陷阱层：与 DrawList 同一条绘制路径，只在标签尾部追加冷却读数（见 TrapTimer）。
        /// 开关关闭、或该陷阱没有「多久后发动」的计时字段时 text 为空，标签原样 —— 不显示 0.00s。
        /// </summary>
        private void DrawTraps()
        {
            bool cooldown = _trapCooldown.Value;
            List<Entity> traps = EntityCache.Traps;
            for (int i = 0; i < traps.Count; i++)
            {
                Entity e = traps[i];
                Transform t = e.Transform;
                if (t == null) continue;

                string text = cooldown ? TrapText(t) : null;
                // 每帧一次小拼接（与 DrawLabel 的「名字 + 距离」同一做法）；整份标签不重建。
                string label = string.IsNullOrEmpty(text) ? e.Label : e.Label + "  " + text;
                DrawAt(t.position, label, _trapColor.Value, false, e);
            }
        }

        private string TrapText(Transform t)
        {
            TrapTimer row;
            return _trapTimers.TryGetValue(t.GetInstanceID(), out row) ? row.Text : null;
        }

        private void DrawList(List<Entity> list, Color color, bool health, Body exclude, bool throughWall = true)
        {
            for (int i = 0; i < list.Count; i++) DrawOne(list[i], color, health, exclude, throughWall);
        }

        private void DrawOne(Entity e, Color color, bool health, Body exclude, bool throughWall = true)
        {
            Transform t = e.Transform;
            if (t == null) return;
            if (exclude != null && e.Body == exclude) return;
            // 关掉「穿透墙体」时只画视线内的：贴墙/贴天花板的水晶由 WallBlocked 的豁免放行。
            // 前面的距离粗筛与 DrawAt 同一条判据，作用只是不给范围外的水晶白跑一次 Linecast。
            float dx = t.position.x - _origin.x;
            float dy = t.position.y - _origin.y;
            if (!throughWall && dx * dx + dy * dy <= _rangeSqr && WallBlocked(t)) return;

            DrawAt(t.position, e.Label, color, health, e);
        }

        private static readonly RaycastHit2D[] LosHits = new RaycastHit2D[8];
        private static int _groundMask = -1;

        /// <summary>视线遮挡用的层：与 Body::Attack IL_0582–0595（Aim.LineBlocked 照抄的那段）同一个 Ground 掩码。</summary>
        private static int GroundMask
        {
            get
            {
                if (_groundMask < 0) _groundMask = LayerMask.GetMask(new[] { "Ground" });
                return _groundMask;
            }
        }

        /// <summary>
        /// 「水晶穿透墙体」关闭时的视线检查：摄像机 → 水晶 在 Ground 层 Linecast，命中即视为被墙挡。
        /// 两处豁免照抄 Aim.LineBlocked，否则贴墙/贴天花板的水晶会被自己的安装面挡住：
        ///   · 命中点落在目标点 0.35m 以内；· 命中物属于水晶自己的层级（本体/子物体/父链）。
        /// 默认「穿透墙体」开着，所以这条线只在用户关掉开关后才每帧跑（每颗水晶一次 LinecastNonAlloc）。
        /// </summary>
        private bool WallBlocked(Transform target)
        {
            int mask = GroundMask;
            if (mask == 0 || _cam == null || target == null) return false;

            Vector2 to = target.position;
            int count = Physics2D.LinecastNonAlloc(_cam.transform.position, to, LosHits, mask);
            const float tolerance = 0.35f * 0.35f;
            for (int i = 0; i < count; i++)
            {
                RaycastHit2D hit = LosHits[i];
                if (hit.collider == null) continue;
                if ((hit.point - to).sqrMagnitude <= tolerance) continue;

                Transform ht = hit.collider.transform;
                if (ht == target || ht.IsChildOf(target) || target.IsChildOf(ht)) continue;
                return true;
            }
            return false;
        }

        private void DrawAt(Vector3 world, string label, Color color, bool health, Entity e)
        {
            float dx = world.x - _origin.x;
            float dy = world.y - _origin.y;
            float distSqr = dx * dx + dy * dy;
            if (distSqr > _rangeSqr) return;

            // 改前：WorldToScreenPoint → z<=0 丢弃 → y 翻转 → 越界丢弃；三步现在都在 WorldProject 里（同一套比较）。
            if (!WorldProject.TryProject(_cam, world, out Vector2 screen)) return;
            if (!WorldProject.IsOnScreen(screen)) return;

            float sx = screen.x;
            float sy = screen.y;

            Rect box = new Rect(sx - _boxHalf, sy - _boxHalf, _boxSize, _boxSize);
            Draw.Border(box, color, _lineWidth);
            DrawLabel(
                new Rect(sx - _labelWidth * 0.5f, box.yMax + 1f, _labelWidth, _labelHeight),
                label,
                distSqr,
                color);

            if (!health || !_health.Value) return;
            if (e.Body == null && e.Building == null) return;

            float width = _healthWidth.ValueF * Theme.Scale;
            float height = Mathf.Max(1f, _healthHeight.ValueF * Theme.Scale);
            Rect bar = new Rect(sx - width * 0.5f, box.y - height - 2f, width, height);

            if (e.Body != null) HealthBar.Draw(bar, e.Body, _healthColor.Value);
            else DrawHealthBar(bar, e.Health01, _healthColor.Value);
        }

        /// <summary>
        /// 非 Body 生物的血条：它们的血量宿主是 BuildingEntity（不是 Body），HealthBar.Draw(type Body) 用不了。
        /// 与 HealthBar.Draw 同一套画法；比例来自 EntityCache.Hostiles 的高水位分母（见 EntityCache.RefreshHostiles）。
        /// </summary>
        private static void DrawHealthBar(Rect bar, float fraction, Color fill)
        {
            if (bar.width <= 0f || bar.height <= 0f) return;

            Draw.Fill(bar, Theme.WithAlpha(Theme.Background, 0.85f));

            float innerWidth = bar.width - 2f;
            float innerHeight = bar.height - 2f;
            Rect inner = innerWidth > 0f && innerHeight > 0f
                ? new Rect(bar.x + 1f, bar.y + 1f, innerWidth, innerHeight)
                : bar;

            float f = Mathf.Clamp01(fraction);
            if (f > 0f) Draw.Fill(new Rect(inner.x, inner.y, inner.width * f, inner.height), fill);

            Draw.Border(bar, Theme.WithAlpha(Theme.Text, 0.35f), 1f);
        }

        /// <summary>
        /// 标签绘制：Entity.Label 里可能有 "\n"（水晶 = 水晶名一行 + 每种效果一行，见 EntityCache.RefreshCrystals）。
        /// 逐行各画一次 Draw.Text —— Fit 因此只作用于**一行**，长中文名（「不稳定」「温度异常」）不会被
        /// 逐字截断；行数按续行数累加，不再把整串压进一行 170px 的矩形里让 Fit 二分截成省略号。
        /// 距离只挂在第一行（名字行）后面，效果行保持纯名字。
        /// </summary>
        private void DrawLabel(Rect first, string label, float distSqr, Color color)
        {
            string meters = Mathf.RoundToInt(Mathf.Sqrt(distSqr)) + "m";
            if (string.IsNullOrEmpty(label))
            {
                Draw.Text(first, meters, _labelStyle, color);
                return;
            }

            string[] lines = label.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string text = i == 0
                    ? (lines[i].Length == 0 ? meters : lines[i] + "  " + meters)
                    : lines[i];
                if (text.Length == 0) continue;

                Rect row = new Rect(first.x, first.y + i * _labelHeight, first.width, _labelHeight);
                Draw.Text(row, text, _labelStyle, color);
            }
        }

        // ───────────────────── 陷阱冷却时间（默认关）─────────────────────
        // 读的是「游戏自己用来决定多久后发动/重置」的那个字段，逐条 AsmScan IL 取证：
        //   · MineScript::timeSincePressed —— Update IL_0000-002d：pressed 后每帧 += deltaTime，
        //     > 0.8f 就 CreateExplosion（IL_0028）。⇒ 0 &lt; t ≤ 0.8 时剩余引信 = 0.8 − t（发动）。
        //   · GunmineScript::cooldown —— OnWillRenderObject IL_004e-005b：射线没打到 Body/Limb 时
        //     -= deltaTime；IL_00a6-00b3 只有 &lt;= 0 才开火，开火后 IL_0158 置 6f。⇒ 剩余 = cooldown（重置）。
        //   · CoilScript::cooldown —— Shock IL_0127 置 30f，OnWillRenderObject IL_0000-000d 每帧递减，
        //     OnCollisionEnter2D IL_0000-000b 只有 &lt;= 0 才会电人。⇒ 剩余 = cooldown（重置）。
        //   · TurretScript::timeSinceFired —— Update IL_0026-0033 每帧 += deltaTime；IL_008c-0097 在
        //     &gt; 15f 且 didShoot 时清 didShoot（装填完成，IL_0092 = 15）。发现玩家后 didBeep 置真、
        //     beepTime 累计到 0.5f（IL_0107）才 Shoot 并把 timeSinceFired 归零（IL_0119-0129）。
        //     ⇒ didShoot：剩余装填 = 15 − timeSinceFired（重置）；didBeep 未开火：剩余 = 0.5 − beepTime（发动）。
        //     beepTime / didShoot 是 private，反射读（EntityNames.CrystalEffects 同款做法）。
        // CeilingTurret::timeSinceShot **不是**冷却：OnWillRenderObject 只拿它喂 barrelAnimCurve（后坐动画），
        // 开火闸门是 timeSawMovement &gt; 0.7（IL_0361）；它没有「多少秒后可再开火」的字段，故不显示。
        // 捕兽夹 / 风扇 / 尖刺 / 锯片 / 激光无人机 / 音波炮 / 活塞 / 弹跳板 / 间歇泉 / 辐射源等同样没有
        // 这个语义的计时字段 —— 一律不入表，标签保持空白；有字段但当前待机的显示「就绪」。

        private enum TrapClock { None, Mine, Gunmine, Coil, Turret }

        private const float MineFuse = 0.8f;        // MineScript::Update IL_0028
        private const float TurretReload = 15f;     // TurretScript::Update IL_0092
        private const float TurretCharge = 0.5f;    // TurretScript::Update IL_0107

        private static readonly FieldInfo TurretDidShootField =
            typeof(TurretScript).GetField("didShoot", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo TurretBeepTimeField =
            typeof(TurretScript).GetField("beepTime", BindingFlags.Instance | BindingFlags.NonPublic);

        private sealed class TrapTimer
        {
            internal Transform Transform;
            internal TrapClock Clock;
            internal MineScript Mine;
            internal GunmineScript Gunmine;
            internal CoilScript Coil;
            internal TurretScript Turret;

            /// <summary>要拼到标签后的文本：倒计时 / 「就绪」。空串表示不显示。</summary>
            internal string Text = "";

            /// <summary>已缓存的量化档（百分之一秒；-1 = 就绪）。数值没跨档就不重建字符串。</summary>
            private int _shown = int.MinValue;

            internal void Refresh()
            {
                if (Transform == null) return;   // 陷阱已销毁（Unity 的空引用）

                float remaining;
                bool fires;
                switch (Clock)
                {
                    case TrapClock.Mine:
                        {
                            if (Mine == null) return;
                            float elapsed = Mine.timeSincePressed;
                            if (elapsed <= 0f || elapsed > MineFuse) { ShowReady(); return; }
                            remaining = MineFuse - elapsed;
                            fires = true;
                            break;
                        }
                    case TrapClock.Gunmine:
                        if (Gunmine == null) return;
                        remaining = Gunmine.cooldown;
                        fires = false;
                        break;
                    case TrapClock.Coil:
                        if (Coil == null) return;
                        remaining = Coil.cooldown;
                        fires = false;
                        break;
                    default:
                        {
                            TurretScript turret = Turret;
                            if (turret == null) return;
                            if (!turret.didBeep) { ShowReady(); return; }   // 没发现玩家：没有倒计时
                            if (DidShoot(turret))
                            {
                                remaining = TurretReload - turret.timeSinceFired;   // 已开火，装填中
                                fires = false;
                            }
                            else
                            {
                                remaining = TurretCharge - BeepTime(turret);        // 已发现玩家，蓄势中
                                fires = true;
                            }
                            break;
                        }
                }

                if (remaining <= 0f) { ShowReady(); return; }

                int key = remaining >= 100f ? int.MaxValue : (int)(remaining * 100f);
                if (key == _shown) return;
                _shown = key;
                Text = (fires ? L.K("fires_in") : L.K("resets_in"))
                     + (remaining >= 10f ? remaining.ToString("0.0") : remaining.ToString("0.00")) + "s";
            }

            private void ShowReady()
            {
                if (_shown == -1) return;
                _shown = -1;
                Text = L.K("ready");
            }
        }

        /// <summary>0.5s 重建绑定：实例 id → 计时组件。没有计时字段的陷阱返回 null，不入表。</summary>
        private void RefreshTrapTimers()
        {
            if (!_traps.Value || !_trapCooldown.Value) { _trapTimers.Clear(); return; }

            float now = Time.unscaledTime;
            if (now < _nextTrapTimers) return;
            _nextTrapTimers = now + EntityCache.RefreshInterval;

            _trapTimers.Clear();
            List<Entity> traps = EntityCache.Traps;
            for (int i = 0; i < traps.Count; i++)
            {
                Transform t = traps[i].Transform;
                if (t == null) continue;

                TrapTimer row = BindTrapTimer(t);
                if (row != null) _trapTimers[t.GetInstanceID()] = row;
            }
        }

        private static TrapTimer BindTrapTimer(Transform t)
        {
            TrapTimer row = new TrapTimer { Transform = t };

            MineScript mine = t.GetComponentInChildren<MineScript>(true);
            if (mine != null) { row.Clock = TrapClock.Mine; row.Mine = mine; return row; }

            GunmineScript gunmine = t.GetComponentInChildren<GunmineScript>(true);
            if (gunmine != null) { row.Clock = TrapClock.Gunmine; row.Gunmine = gunmine; return row; }

            CoilScript coil = t.GetComponentInChildren<CoilScript>(true);
            if (coil != null) { row.Clock = TrapClock.Coil; row.Coil = coil; return row; }

            TurretScript turret = t.GetComponentInChildren<TurretScript>(true);
            if (turret != null)
            {
                if (TurretDidShootField != null && TurretBeepTimeField != null)
                {
                    row.Clock = TrapClock.Turret;
                    row.Turret = turret;
                    return row;
                }
                // L23：字段反射失败不再静默 —— 只报一次（炮塔冷却读数缺失时能看出是反射问题）。
                RenderLog.Once("Esp.TurretFields", new MissingFieldException("TurretScript.didShoot / beepTime not found"));
            }

            return null;
        }

        /// <summary>每帧刷新读数文本（倒计时必须逐帧走；字符串只在跨量化档时重建）。</summary>
        private void RefreshTrapTexts()
        {
            foreach (KeyValuePair<int, TrapTimer> pair in _trapTimers) pair.Value.Refresh();
        }

        private static bool DidShoot(TurretScript turret)
        {
            try { return (bool)TurretDidShootField.GetValue(turret); }
            catch (Exception e) { RenderLog.Once("Esp.TurretDidShoot", e); return false; }
        }

        private static float BeepTime(TurretScript turret)
        {
            try { return (float)TurretBeepTimeField.GetValue(turret); }
            catch (Exception e) { RenderLog.Once("Esp.TurretBeepTime", e); return 0f; }
        }
    }
}
