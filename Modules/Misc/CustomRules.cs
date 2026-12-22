using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Movement;
using Live.Modules.Player;
using Live.Modules.Render;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 一条用户规则。字段全部是「触发条件 + 动作 + 参数」的纯数据，解释器在 CustomRules 里，
    /// 编辑器在 Live/GUI/CustomRulesWindow.cs 里；本类不碰游戏对象，便于 JSON 往返。
    /// </summary>
    internal sealed class CustomRule
    {
        internal string Id = "";
        internal string Name = "";
        internal bool Enabled = true;

        /// <summary>触发条件 key，取值见 CustomRules.Triggers。</summary>
        internal string Trigger = "health";

        /// <summary>数值比较方向："lt" 小于 / "gt" 大于（布尔型条件不用）。</summary>
        internal string Op = "lt";

        internal double Threshold = 30;

        /// <summary>
        /// 触发参数：背包条件 = 物品 id；按键 = KeyCode 名（"F8"）；每 N 秒 = 间隔秒；
        /// 附近计数 = 半径（格）。数值型生命体征不用。
        /// </summary>
        internal string TriggerArg = "";

        /// <summary>动作 key，取值见 CustomRules.Actions。</summary>
        internal string Action = "use_item";

        /// <summary>动作参数：物品 id / 液体 id / 模块名 / 提示文字 / 音效名。</summary>
        internal string ActionArg = "bandage";

        /// <summary>注射剂量（mL）。</summary>
        internal double Dose = 50;

        /// <summary>部位序号（body.limbs 下标）；-1 = 自动挑选出血/受伤部位。</summary>
        internal int Limb = -1;

        /// <summary>每条规则独立冷却（秒），0–60，默认 0.5。</summary>
        internal double Cooldown = 0.5;

        internal CustomRule Clone()
        {
            return new CustomRule
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = Name,
                Enabled = Enabled,
                Trigger = Trigger,
                Op = Op,
                Threshold = Threshold,
                TriggerArg = TriggerArg,
                Action = Action,
                ActionArg = ActionArg,
                Dose = Dose,
                Limb = Limb,
                Cooldown = Cooldown
            };
        }
    }

    /// <summary>触发条件元数据：编辑器只按这张表生成控件，解释器按 Key 分派。</summary>
    internal sealed class CrTriggerDef
    {
        internal readonly string Key;
        internal readonly string LabelKey;
        internal readonly bool Numeric;
        internal readonly string ArgKey;
        internal readonly string UnitKey;

        internal CrTriggerDef(string key, string labelKey, bool numeric, string argKey = "", string unitKey = "")
        {
            Key = key;
            LabelKey = labelKey;
            Numeric = numeric;
            ArgKey = argKey;
            UnitKey = unitKey;
        }
    }

    /// <summary>动作元数据：UsesItem 决定是否显示物品库按钮，UsesDose/UsesLimb 决定参数行。</summary>
    internal sealed class CrActionDef
    {
        internal readonly string Key;
        internal readonly string LabelKey;
        internal readonly string ArgKey;
        internal readonly bool UsesItem;
        internal readonly bool UsesDose;
        internal readonly bool UsesLimb;

        internal CrActionDef(string key, string labelKey, string argKey, bool usesItem, bool usesDose, bool usesLimb)
        {
            Key = key;
            LabelKey = labelKey;
            ArgKey = argKey;
            UsesItem = usesItem;
            UsesDose = usesDose;
            UsesLimb = usesLimb;
        }
    }

    /// <summary>
    /// 设置弹层里的一行纯说明（不持久化、不可交互）。SettingsPopup 会画成「左侧标签 + 右侧空值」。
    /// 存在的理由：模块设置区只放一个 ActionSetting 时，用户仍需要看到「规则 = 触发条件 + 动作」。
    /// </summary>
    internal sealed class CrHintSetting : Live.Core.Setting
    {
        internal CrHintSetting(string key, string label) : base(key, label) { }

        public override bool Persistent => false;
        public override string Serialize() => "";
        public override void Deserialize(string raw) { }
    }

    /// <summary>
    /// 宏规则模块。用户不写代码，只选「触发条件 + 动作 + 参数」，编辑器窗口落盘到
    /// BepInEx/config/Live/custom.json（UTF-8、缩进、带 version）；游戏内本模块只读该文件并按顺序判定。
    ///
    /// 为什么不用 BepInEx 的 ConfigFile：cfg 是 INI（键值对 + 段），表达不了规则数组；
    /// 硬塞会把用户的 cfg 写成不可读的一团。所以规则走独立的 custom.json，模块设置区只留一个入口按钮。
    ///
    /// 执行路径全部是既有模块验证过的：
    ///   · 使用/吃/喝 → Body::UseItem(Item)（AutoEat 同一路径；ItemInfo::useAction 委托内部走 Eat / Drink）；
    ///   · 注射 → WaterContainerItem::Inject(Limb, Single)（InjectionHud 注释里 AsmScan 的 80ml/s 路径）；
    ///   · 包扎 → ItemInfo::useLimbAction(limb, item)（PlayerCamera::ApplyWoundItem IL_0062-0079）
    ///     或 WaterContainerItem::ApplyToLimb（同函数 IL_0084-0090 的液体药品分支）；
    ///   · 清除负面 → BodyFields.Apply(body)（Immortal 的字段表，只写字段，不重复实现）；
    ///   · 开关模块 → ModuleManager.SetEnabled（与 ClickGUI 同一入口）；
    ///   · 瞬移 → Blink 的 Camera.main.ScreenToWorldPoint + 写 body/相机位置；
    ///   · 提示/提示音 → Notifications.ShowInfo / SoundPlayer 的 Sound.Play(AudioClip…) 反射路径。
    /// 每条规则独立冷却（默认 0.5s，可配 0–60s），命中后执行动作；所有执行包 try/catch + ModuleLog.Once。
    /// </summary>
    public sealed class CustomRules : ModuleBase
    {
        internal static readonly ModuleLog Log = new ModuleLog("[CustomRules]");
        internal static bool Active;

        internal static readonly CrTriggerDef[] Triggers =
        {
            new CrTriggerDef("health",       "cr_trigger_health",       true,  unitKey: "cr_unit_points"),
            new CrTriggerDef("consciousness","cr_trigger_consciousness",true,  unitKey: "cr_unit_points"),
            new CrTriggerDef("stamina",      "cr_trigger_stamina",      true,  unitKey: "cr_unit_points"),
            new CrTriggerDef("hunger",       "cr_trigger_hunger",       true,  unitKey: "cr_unit_points"),
            new CrTriggerDef("thirst",       "cr_trigger_thirst",       true,  unitKey: "cr_unit_points"),
            new CrTriggerDef("temperature",  "cr_trigger_temperature",  true,  unitKey: "cr_unit_celsius"),
            new CrTriggerDef("radiation",    "cr_trigger_radiation",    true,  unitKey: "cr_unit_points"),
            new CrTriggerDef("bleeding",     "cr_trigger_bleeding",     true,  unitKey: "cr_unit_points"),
            new CrTriggerDef("pain",         "cr_trigger_pain",         true,  unitKey: "cr_unit_points"),
            new CrTriggerDef("mood",         "cr_trigger_mood",         true,  unitKey: "cr_unit_points"),
            new CrTriggerDef("has_item",     "cr_trigger_has_item",     false, argKey: "cr_arg_item_id"),
            new CrTriggerDef("near_hostiles","cr_trigger_near_hostiles",true,  argKey: "cr_arg_radius", unitKey: "cr_unit_count"),
            new CrTriggerDef("near_traps",   "cr_trigger_near_traps",   true,  argKey: "cr_arg_radius", unitKey: "cr_unit_count"),
            new CrTriggerDef("key",          "cr_trigger_key",          false, argKey: "cr_arg_key"),
            new CrTriggerDef("every",        "cr_trigger_every",        false, argKey: "cr_arg_interval"),
        };

        internal static readonly CrActionDef[] Actions =
        {
            new CrActionDef("use_item",       "cr_action_use_item",       "cr_arg_item_id", true,  false, false),
            new CrActionDef("eat_drink",      "cr_action_eat_drink",      "cr_arg_item_id", true,  false, false),
            new CrActionDef("inject",         "cr_action_inject",         "cr_arg_liquid_id", true, true,  true),
            new CrActionDef("bandage",        "cr_action_bandage",        "cr_arg_item_id", true,  false, true),
            new CrActionDef("clear_negative", "cr_action_clear_negative", "",               false, false, false),
            new CrActionDef("enable_module",  "cr_action_enable_module",  "cr_arg_module",  false, false, false),
            new CrActionDef("disable_module", "cr_action_disable_module", "cr_arg_module",  false, false, false),
            new CrActionDef("teleport_mouse", "cr_action_teleport_mouse", "",               false, false, false),
            new CrActionDef("toast",          "cr_action_toast",          "cr_arg_text",    false, false, false),
            new CrActionDef("sound",          "cr_action_sound",          "cr_arg_sound",   false, false, false),
        };

        private readonly ActionSetting _openEditor;
        private readonly Dictionary<string, float> _lastFire = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> _nextEvery = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly HashSet<string> _fireLogged = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>只有存在「附近敌对数/附近陷阱数」规则时才持有 EntityCache（否则零规则也会每 0.5s 全场景扫描）。</summary>
        private bool _cacheHeld;

        public CustomRules()
        {
            _openEditor = Add(new ActionSetting("openEditor",
                () => L.K("customrules_open_editor"), OpenEditor));
            Add(new CrHintSetting("hint", L.K("customrules_hint_rows")));

            // 默认开启：用户配好规则就该直接生效。ConfigStore 首次 Bind 的默认值取的是此刻的
            // Enabled（见 ConfigStore.Restore:191-199），所以新用户第一次启动就是 "1"；
            // 老用户已有 [Module.CustomRules].enabled 时仍以文件里的值为准。
            // 构造期只置 Enabled/OnEnable 的 Active 标志：OnEnable 不再碰 custom.json（文件 IO 延迟到首次 OnUpdate/开窗）。
            SetEnabled(true);
        }

        public override string Name => "CustomRules";

        public override string DisplayName => L.K("customrules");

        public override string Description => L.K("tooltip_customrules");

        public override ModuleCategory Category => ModuleCategory.Custom;

        private static void OpenEditor()
        {
            CustomRulesWindow.Instance.Open();
        }

        public override void OnEnable()
        {
            // 只置标志：构造（ModuleRegistry 的 Activator.CreateInstance → SetEnabled(true)）不再读写 custom.json。
            // 规则文件延迟到首次 OnUpdate（:EnsureLoaded）或打开编辑器时加载。
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            _lastFire.Clear();
            _nextEvery.Clear();
            _fireLogged.Clear();

            ReleaseCache();

            try { CustomRulesWindow.Instance.Close(); }
            catch (Exception e) { Log.Once("Disable.Window", e); }
        }

        public override void OnUpdate()
        {
            if (!Active) return;
            // 编辑器打开时游戏输入已被阻断：规则不判定，避免用户在窗口里打字/点按钮时误触发。
            if (HudLayer.WantsInput) { ReleaseCache(); return; }
            if (!HudLayer.InGame) { ReleaseCache(); return; }

            Body body = PlayerUtil.PlayerBody;
            if (body == null || !body.alive) { ReleaseCache(); return; }

            CustomRuleStore store = CustomRuleStore.Instance;
            if (!store.EnsureLoaded()) return;
            List<CustomRule> rules = store.Rules;
            SyncCache(rules);
            if (rules.Count == 0) return;

            float now = Time.unscaledTime;
            for (int i = 0; i < rules.Count; i++)
            {
                CustomRule rule = rules[i];
                if (rule == null || !rule.Enabled) continue;

                try
                {
                    double cooldown = Clamp(rule.Cooldown, 0.0, 60.0);
                    float last;
                    if (cooldown > 0.0 && _lastFire.TryGetValue(rule.Id, out last) && now - last < cooldown) continue;
                    if (!Triggered(rule, body, now)) continue;

                    _lastFire[rule.Id] = now;
                    if (rule.Trigger == "every") _nextEvery[rule.Id] = now + Interval(rule);
                    LogFireOnce(rule);

                    string message;
                    if (!Execute(rule, body, out message))
                        Log.Once("Run." + rule.Id, new InvalidOperationException("规则「" + rule.Name + "」动作未执行: " + message));
                }
                catch (Exception e)
                {
                    Log.Once("Run." + rule.Id, e);
                }
            }
        }

        /// <summary>按需持有快照缓存：规则集里没有「附近计数」条件时立即释放，避免常态全场景扫描。</summary>
        private void SyncCache(List<CustomRule> rules)
        {
            bool need = false;
            for (int i = 0; i < rules.Count; i++)
            {
                CustomRule rule = rules[i];
                if (rule == null || !rule.Enabled) continue;
                if (rule.Trigger == "near_hostiles" || rule.Trigger == "near_traps") { need = true; break; }
            }

            if (need == _cacheHeld) return;
            try
            {
                if (need) EntityCache.Acquire();
                else EntityCache.Release();
                _cacheHeld = need;
            }
            catch (Exception e)
            {
                Log.Once("Cache.Sync", e);
            }
        }

        private void ReleaseCache()
        {
            if (!_cacheHeld) return;
            _cacheHeld = false;
            try { EntityCache.Release(); }
            catch (Exception e) { Log.Once("Cache.Release", e); }
        }

        /// <summary>规则第一次命中只记一条 Info：日志里能对上「哪条规则在什么时候触发」，又不会每 0.5s 刷屏。</summary>
        private void LogFireOnce(CustomRule rule)
        {
            if (!_fireLogged.Add(rule.Id)) return;
            Log.Info("规则触发 rule=" + rule.Name + " trigger=" + rule.Trigger + " action=" + rule.Action);
        }

        // ───────────────────────── 条件 ─────────────────────────

        private bool Triggered(CustomRule rule, Body body, float now)
        {
            switch (rule.Trigger)
            {
                case "health": return Compare(body.brainHealth, rule);
                case "consciousness": return Compare(body.consciousness, rule);
                case "stamina": return Compare(body.stamina, rule);
                case "hunger": return Compare(body.hunger, rule);
                case "thirst": return Compare(body.thirst, rule);
                case "temperature": return Compare(body.temperature, rule);
                case "radiation": return Compare(body.radiationSickness, rule);
                case "bleeding": return Compare(body.totalBleedSpeed, rule);
                case "pain": return Compare(body.averagePain, rule);
                case "mood": return Compare(body.totalHappiness, rule);
                case "has_item": return FindItem(body, rule.TriggerArg) != null;
                case "near_hostiles": return Compare(CountNearbyHostiles(body, Radius(rule)), rule);
                case "near_traps": return Compare(CountNearbyTraps(body, Radius(rule)), rule);
                case "key": return KeyPressed(rule.TriggerArg);
                case "every":
                {
                    float next;
                    if (!_nextEvery.TryGetValue(rule.Id, out next))
                    {
                        _nextEvery[rule.Id] = now + Interval(rule);
                        return false;
                    }
                    return now >= next;
                }
                default: return false;
            }
        }

        private static bool Compare(float value, CustomRule rule)
        {
            return rule.Op == "gt" ? value > (float)rule.Threshold : value < (float)rule.Threshold;
        }

        private static float Interval(CustomRule rule)
        {
            double seconds = 5.0;
            if (!string.IsNullOrEmpty(rule.TriggerArg))
                double.TryParse(rule.TriggerArg, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds);
            return (float)Clamp(seconds, 0.1, 3600.0);
        }

        private static float Radius(CustomRule rule)
        {
            double radius = 15.0;
            if (!string.IsNullOrEmpty(rule.TriggerArg))
                double.TryParse(rule.TriggerArg, NumberStyles.Float, CultureInfo.InvariantCulture, out radius);
            return (float)Clamp(radius, 0.5, 200.0);
        }

        private static bool KeyPressed(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return false;
            KeyCode key;
            if (!Enum.TryParse(raw, true, out key)) return false;
            if (key == KeyCode.None) return false;
            return Input.GetKeyDown(key);
        }

        private static int CountNearbyHostiles(Body body, float radius)
        {
            if (body == null) return 0;
            Vector2 origin = body.transform.position;
            int count = 0;

            EntityCache.Ensure();
            List<Entity> bodies = EntityCache.Bodies;
            if (bodies != null)
            {
                for (int i = 0; i < bodies.Count; i++)
                {
                    Entity e = bodies[i];
                    if (e.Body == null || !e.Body.alive || e.Body == body) continue;
                    if (e.Transform != null && Vector2.Distance(origin, e.Transform.position) <= radius) count++;
                }
            }

            List<Entity> hostiles = EntityCache.Hostiles;
            if (hostiles != null)
            {
                for (int i = 0; i < hostiles.Count; i++)
                {
                    Entity e = hostiles[i];
                    if (e.Transform != null && Vector2.Distance(origin, e.Transform.position) <= radius) count++;
                }
            }

            return count;
        }

        private static int CountNearbyTraps(Body body, float radius)
        {
            if (body == null) return 0;
            Vector2 origin = body.transform.position;
            int count = 0;

            EntityCache.EnsureTraps();
            List<Entity> traps = EntityCache.Traps;
            if (traps == null) return 0;
            for (int i = 0; i < traps.Count; i++)
            {
                Entity e = traps[i];
                if (e.Transform != null && Vector2.Distance(origin, e.Transform.position) <= radius) count++;
            }
            return count;
        }

        // ───────────────────────── 动作 ─────────────────────────

        /// <summary>执行一条规则的动作。返回 false 时 message 说明原因，界面与日志共用同一句话。</summary>
        internal static bool Execute(CustomRule rule, Body body, out string message)
        {
            message = "";
            if (rule == null || body == null) { message = "no rule/body"; return false; }

            try
            {
                switch (rule.Action)
                {
                    case "use_item":
                    {
                        Item item = FindItem(body, rule.ActionArg);
                        if (item == null) { message = "物品未找到: " + rule.ActionArg; return false; }
                        body.UseItem(item);
                        message = "UseItem " + ItemId(item);
                        return true;
                    }
                    case "eat_drink":
                    {
                        Item item = FindItem(body, rule.ActionArg);
                        if (item == null) { message = "物品未找到: " + rule.ActionArg; return false; }
                        WaterContainerItem container = GetContainer(item);
                        if (container != null && container.CurrentTotal > 0f)
                        {
                            // 与游戏自己的液体 useAction 同一路径：Item/<SetupItems>b__43_43 → Drink(body, 50, "drink")
                            container.Drink(body, 50f, "drink");
                            message = "Drink " + ItemId(item);
                        }
                        else
                        {
                            body.UseItem(item);
                            message = "Eat " + ItemId(item);
                        }
                        return true;
                    }
                    case "inject":
                    {
                        WaterContainerItem container;
                        Item item = FindInjectable(body, rule.ActionArg, out container);
                        if (item == null || container == null) { message = "注射器/液体未找到: " + rule.ActionArg; return false; }
                        Limb limb = ResolveLimb(body, rule.Limb);
                        if (limb == null) { message = "无可用部位"; return false; }
                        float dose = (float)Clamp(rule.Dose, 0.1, 500.0);
                        container.Inject(limb, dose);
                        message = "Inject " + dose.ToString("0.#", CultureInfo.InvariantCulture) + "ml -> " + LimbName(limb);
                        return true;
                    }
                    case "bandage":
                    {
                        Item item = FindBandage(body, rule.ActionArg);
                        if (item == null) { message = "绷带物品未找到: " + rule.ActionArg; return false; }
                        if (!body.conscious) { message = "玩家无意识，无法包扎"; return false; }
                        Limb limb = ResolveLimb(body, rule.Limb);
                        if (limb == null) { message = "无可用部位"; return false; }

                        ItemInfo stats = item.Stats;
                        if (stats != null && stats.usableOnLimb && stats.useLimbAction != null)
                        {
                            // PlayerCamera::ApplyWoundItem IL_0047-0079 的同一判据与调用。
                            if (!stats.ActuallyUsableOnLimb(item)) { message = "该物品不能用于此部位"; return false; }
                            stats.useLimbAction(limb, item);
                        }
                        else
                        {
                            WaterContainerItem container = GetContainer(item);
                            if (container != null) container.ApplyToLimb(limb, 100f);
                            else body.UseItem(item);
                        }
                        message = "Bandage -> " + LimbName(limb);
                        return true;
                    }
                    case "clear_negative":
                    {
                        // 复用 Immortal 的字段表：只写 21 个伤/生命体征字段，不重复实现。
                        BodyFieldReport report = BodyFields.Apply(body);
                        message = "BodyFields " + report.Written + "/" + report.Declared;
                        return report.Written > 0;
                    }
                    case "enable_module":
                    case "disable_module":
                    {
                        bool enable = rule.Action == "enable_module";
                        ModuleBase module = FindModule(rule.ActionArg);
                        if (module == null) { message = "模块未找到: " + rule.ActionArg; return false; }
                        ModuleManager manager = LivePlugin.Instance == null ? null : LivePlugin.Instance.Modules;
                        if (manager == null) { message = "ModuleManager 不可用"; return false; }
                        manager.SetEnabled(module, enable);
                        message = (enable ? "Enable " : "Disable ") + module.Name;
                        return true;
                    }
                    case "teleport_mouse":
                    {
                        if (MovementUtil.InputBlocked) { message = "输入被界面占用"; return false; }
                        Camera cam = Camera.main;
                        if (cam == null) { message = "Camera.main 为空"; return false; }

                        Vector3 world = cam.ScreenToWorldPoint(Input.mousePosition);
                        Vector3 pos = body.transform.position;
                        Vector3 dest = new Vector3(world.x, world.y, pos.z);
                        if (body.rb != null) body.rb.velocity = Vector2.zero;
                        body.transform.position = dest;
                        PlayerCamera playerCamera = PlayerCamera.main;
                        if (playerCamera != null)
                        {
                            Vector3 camPos = playerCamera.transform.position;
                            playerCamera.transform.position = new Vector3(dest.x, dest.y, camPos.z);
                        }
                        message = "Teleport " + dest.x.ToString("0.0", CultureInfo.InvariantCulture) + ","
                                  + dest.y.ToString("0.0", CultureInfo.InvariantCulture);
                        return true;
                    }
                    case "toast":
                    {
                        string text = string.IsNullOrEmpty(rule.ActionArg) ? rule.Name : rule.ActionArg;
                        Notifications.ShowInfo(text);
                        message = "Toast";
                        return true;
                    }
                    case "sound":
                    {
                        if (!CrSound.Play(rule.ActionArg, body)) { message = "音效未找到: " + rule.ActionArg; return false; }
                        message = "Sound";
                        return true;
                    }
                    default:
                        message = "未知动作: " + rule.Action;
                        return false;
                }
            }
            catch (Exception e)
            {
                Log.Once("Action." + rule.Action, e);
                message = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        // ───────────────────────── 查找 / 部位 ─────────────────────────

        internal static Item FindItem(Body body, string id)
        {
            if (body == null || body.slots == null || string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < body.slots.Length; i++)
            {
                if (body.slots[i] == null) continue;
                Item item;
                try { item = body.GetItem(i); }
                catch (Exception e) { Log.Once("FindItem.GetItem", e); continue; }
                if (IdHit(item, id)) return item;
            }
            return null;
        }

        private static Item FindInjectable(Body body, string liquidId, out WaterContainerItem container)
        {
            container = null;
            if (body == null || body.slots == null) return null;
            for (int i = 0; i < body.slots.Length; i++)
            {
                if (body.slots[i] == null) continue;
                Item item;
                try { item = body.GetItem(i); }
                catch (Exception e) { Log.Once("FindInjectable.GetItem", e); continue; }
                if (item == null) continue;

                WaterContainerItem c = GetContainer(item);
                if (c == null) continue;
                bool match = string.IsNullOrEmpty(liquidId) || c.AmountOf(liquidId) > 0f || IdHit(item, liquidId);
                if (!match) continue;

                container = c;
                return item;
            }
            return null;
        }

        private static Item FindBandage(Body body, string id)
        {
            if (!string.IsNullOrEmpty(id))
            {
                Item named = FindItem(body, id);
                if (named != null) return named;
            }

            if (body == null || body.slots == null) return null;
            for (int i = 0; i < body.slots.Length; i++)
            {
                if (body.slots[i] == null) continue;
                Item item;
                try { item = body.GetItem(i); }
                catch (Exception e) { Log.Once("FindBandage.GetItem", e); continue; }
                if (item == null) continue;
                ItemInfo stats;
                try { stats = item.Stats; }
                catch (Exception e) { Log.Once("FindBandage.Stats", e); continue; }
                if (stats != null && stats.usableOnLimb && stats.useLimbAction != null) return item;
            }
            return null;
        }

        private static WaterContainerItem GetContainer(Item item)
        {
            if (item == null) return null;
            try { return item.GetComponent<WaterContainerItem>(); }
            catch (Exception e) { Log.Once("GetContainer", e); return null; }
        }

        private static bool IdHit(Item item, string id)
        {
            if (item == null || string.IsNullOrEmpty(id)) return false;
            if (Eq(item.id, id) || Eq(item.label, id)) return true;
            try
            {
                ItemInfo stats = item.Stats;
                if (stats != null && Eq(ItemNames.Strip(stats.fullName), id)) return true;
            }
            catch (Exception) { /* 物品已销毁：按 id 未命中处理 */ }
            return false;
        }

        private static bool Eq(string a, string b)
        {
            return !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        internal static int LimbCount(Body body)
        {
            return body == null || body.limbs == null ? 0 : body.limbs.Length;
        }

        internal static string LimbLabel(Body body, int index)
        {
            if (body == null || body.limbs == null || index < 0 || index >= body.limbs.Length) return "";
            Limb limb = body.limbs[index];
            if (limb == null) return "limb " + index;
            string name = ItemNames.Strip(limb.fullName);
            if (string.IsNullOrEmpty(name)) name = ItemNames.Strip(limb.shortName);
            return string.IsNullOrEmpty(name) ? "limb " + index : name;
        }

        private static Limb ResolveLimb(Body body, int index)
        {
            Limb[] limbs = body == null ? null : body.limbs;
            if (limbs == null || limbs.Length == 0) return body == null ? null : body.baseLimb;

            if (index >= 0)
            {
                if (index >= limbs.Length) index = limbs.Length - 1;
                Limb chosen = limbs[index];
                if (chosen != null && !chosen.dismembered) return chosen;
            }

            // 自动：先找出血部位，再找受伤部位，最后任意未断肢体。
            Limb best = null;
            float bestBleed = 0.001f;
            for (int i = 0; i < limbs.Length; i++)
            {
                Limb limb = limbs[i];
                if (limb == null || limb.dismembered) continue;
                if (limb.bleedAmount > bestBleed) { bestBleed = limb.bleedAmount; best = limb; }
            }
            if (best != null) return best;

            for (int i = 0; i < limbs.Length; i++)
            {
                Limb limb = limbs[i];
                if (limb == null || limb.dismembered) continue;
                if (limb.skinHealth < 100f || limb.muscleHealth < 100f) return limb;
            }

            for (int i = 0; i < limbs.Length; i++)
            {
                Limb limb = limbs[i];
                if (limb != null && !limb.dismembered) return limb;
            }
            return null;
        }

        private static string LimbName(Limb limb)
        {
            if (limb == null) return "?";
            string name = ItemNames.Strip(limb.fullName);
            return string.IsNullOrEmpty(name) ? limb.name : name;
        }

        private static ModuleBase FindModule(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            ModuleManager manager = LivePlugin.Instance == null ? null : LivePlugin.Instance.Modules;
            if (manager == null) return null;

            ModuleBase exact = manager.Get(name);
            if (exact != null) return exact;

            IReadOnlyList<ModuleBase> all = manager.Modules;
            for (int i = 0; i < all.Count; i++)
            {
                ModuleBase module = all[i];
                if (module == null) continue;
                if (string.Equals(module.Name, name, StringComparison.OrdinalIgnoreCase)) return module;
            }
            return null;
        }

        internal static string ItemId(Item item)
        {
            if (item == null) return "?";
            if (!string.IsNullOrEmpty(item.id)) return item.id;
            return ItemNames.Strip(item.label);
        }

        private static double Clamp(double value, double min, double max)
        {
            return value < min ? min : value > max ? max : value;
        }

        /// <summary>编辑器「立即测试」的入口：不判定触发条件，直接执行一次动作，返回可读结果。</summary>
        internal static bool Test(CustomRule rule, out string message)
        {
            Body body = PlayerUtil.PlayerBody;
            if (body == null) { message = "玩家身体不存在（先进入游戏）"; return false; }
            bool ok = Execute(rule, body, out message);
            Log.Info("测试 rule=" + rule.Name + " action=" + rule.Action + " -> " + (ok ? "OK " : "FAIL ") + message);
            return ok;
        }
    }

    /// <summary>
    /// custom.json 的唯一读写点。文件不存在时写一份空模板（version=1、rules=[]），
    /// 文件损坏时保留原文件不覆盖，只在日志里报一次并让规则集为空——绝不把用户的规则写成半截。
    /// </summary>
    internal sealed class CustomRuleStore
    {
        internal const int Version = 1;

        private static readonly ModuleLog Log = new ModuleLog("[CustomRules]");
        private static CustomRuleStore _instance;

        internal static CustomRuleStore Instance
        {
            get { return _instance ?? (_instance = new CustomRuleStore()); }
        }

        private readonly List<CustomRule> _rules = new List<CustomRule>();
        private bool _loaded;
        private bool _broken;

        // 加载失败不再一闩永逸：5s 后重试，最多 5 次，之后放弃并记一条 Warn（H10）。
        private const int MaxLoadAttempts = 5;
        private const float RetryDelay = 5f;
        private float _retryAt;
        private int _loadAttempts;

        internal List<CustomRule> Rules => _rules;
        internal float UiX = -1f;
        internal float UiY = -1f;
        internal string LastError = "";

        internal string FilePath => Path.Combine(Paths.ConfigPath, "Live", "custom.json");

        internal bool EnsureLoaded()
        {
            if (_loaded) return true;

            float now = Time.unscaledTime;
            if (now < _retryAt) return false;
            if (_loadAttempts >= MaxLoadAttempts) return false;

            _loadAttempts++;
            bool ok = false;
            try { ok = Load(); }
            catch (Exception e) { Log.Once("Load." + FilePath, e); }

            if (ok)
            {
                _loaded = true;
                _retryAt = 0f;
                _loadAttempts = 0;
                return true;
            }

            _retryAt = now + RetryDelay;
            if (_loadAttempts >= MaxLoadAttempts)
                Log.Warn("custom.json 连续加载失败 " + _loadAttempts + " 次，本会话不再重试: " + LastError);
            return false;
        }

        internal bool Load()
        {
            LastError = "";
            _rules.Clear();
            UiX = -1f;
            UiY = -1f;

            string path = FilePath;
            try
            {
                string folder = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

                if (!File.Exists(path))
                {
                    bool created = Save();
                    Log.Info("规则文件不存在，已写入空模板: " + path);
                    return created;
                }

                string text = File.ReadAllText(path, Encoding.UTF8);
                Parse(text);
                Log.Info("已加载 " + _rules.Count + " 条规则: " + path);
                return true;
            }
            catch (Exception e)
            {
                LastError = e.GetType().Name + ": " + e.Message;
                Log.Once("Load." + path, e);
                // 坏文件先备份再允许后续保存：原文件不会被下一次编辑器操作直接覆盖掉。
                _broken = !TryBackup(path);
                return false;
            }
        }

        private void Parse(string text)
        {
            object rootObj = CrJson.Parse(text);
            Dictionary<string, object> root = rootObj as Dictionary<string, object>;
            if (root == null) throw new FormatException("根节点不是对象");

            double version = Num(root, "version", 0);
            if ((int)version != Version)
                Log.Warn("custom.json version=" + version.ToString(CultureInfo.InvariantCulture)
                         + "（本版按 version=" + Version + " 解析）");

            if (root.TryGetValue("rules", out object rulesObj))
            {
                List<object> list = rulesObj as List<object>;
                if (list == null) throw new FormatException("rules 不是数组");
                for (int i = 0; i < list.Count; i++)
                {
                    Dictionary<string, object> d = list[i] as Dictionary<string, object>;
                    if (d == null) { Log.Warn("第 " + (i + 1) + " 条规则不是对象，已跳过"); continue; }
                    _rules.Add(FromJson(d, i + 1));
                }
            }

            if (root.TryGetValue("ui", out object uiObj))
            {
                Dictionary<string, object> ui = uiObj as Dictionary<string, object>;
                if (ui != null)
                {
                    UiX = (float)Num(ui, "x", -1);
                    UiY = (float)Num(ui, "y", -1);
                }
            }

            // 去重 id：同日复制文件/手改 id 时仍能按规则独立冷却。
            HashSet<string> used = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < _rules.Count; i++)
            {
                CustomRule rule = _rules[i];
                if (string.IsNullOrEmpty(rule.Name)) rule.Name = "规则 " + (i + 1);
                if (string.IsNullOrEmpty(rule.Id) || !used.Add(rule.Id)) rule.Id = Guid.NewGuid().ToString("N");
            }
        }

        private static CustomRule FromJson(Dictionary<string, object> d, int index)
        {
            CustomRule rule = new CustomRule
            {
                Id = Str(d, "id", ""),
                Name = Str(d, "name", "规则 " + index),
                Enabled = Bool(d, "enabled", true),
                Trigger = Str(d, "trigger", "health"),
                Op = Str(d, "op", "lt"),
                Threshold = Num(d, "threshold", 30),
                TriggerArg = Str(d, "triggerArg", ""),
                Action = Str(d, "action", "toast"),
                ActionArg = Str(d, "actionArg", ""),
                Dose = Num(d, "dose", 50),
                Limb = (int)Num(d, "limb", -1),
                Cooldown = Num(d, "cooldown", 0.5)
            };

            if (FindTrigger(rule.Trigger) == null)
            {
                Log.Warn("规则「" + rule.Name + "」触发条件未知: " + rule.Trigger + "，回退 health");
                rule.Trigger = "health";
            }
            if (FindAction(rule.Action) == null)
            {
                Log.Warn("规则「" + rule.Name + "」动作未知: " + rule.Action + "，回退 toast");
                rule.Action = "toast";
            }
            if (rule.Op != "gt") rule.Op = "lt";
            rule.Cooldown = Math.Min(60.0, Math.Max(0.0, rule.Cooldown));
            rule.Dose = Math.Min(500.0, Math.Max(0.1, rule.Dose));
            return rule;
        }

        internal static CrTriggerDef FindTrigger(string key)
        {
            for (int i = 0; i < CustomRules.Triggers.Length; i++)
                if (CustomRules.Triggers[i].Key == key) return CustomRules.Triggers[i];
            return null;
        }

        internal static CrActionDef FindAction(string key)
        {
            for (int i = 0; i < CustomRules.Actions.Length; i++)
                if (CustomRules.Actions[i].Key == key) return CustomRules.Actions[i];
            return null;
        }

        /// <summary>立即落盘（编辑器每次改动都调用；文件很小，不做去抖）。</summary>
        internal bool Save()
        {
            if (_broken)
            {
                LastError = "规则文件损坏且备份失败，已拒绝覆盖";
                return false;
            }

            LastError = "";
            try
            {
                string path = FilePath;
                string folder = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

                StringBuilder sb = new StringBuilder(4096);
                sb.Append("{\n");
                sb.Append("  \"version\": ").Append(Version).Append(",\n");
                sb.Append("  \"rules\": [");

                for (int i = 0; i < _rules.Count; i++)
                {
                    CustomRule r = _rules[i];
                    sb.Append(i == 0 ? "\n" : ",\n");
                    sb.Append("    {\n");
                    Field(sb, "id", r.Id);
                    Field(sb, "name", r.Name);
                    BoolField(sb, "enabled", r.Enabled);
                    Field(sb, "trigger", r.Trigger);
                    Field(sb, "op", r.Op);
                    NumberField(sb, "threshold", r.Threshold);
                    Field(sb, "triggerArg", r.TriggerArg);
                    Field(sb, "action", r.Action);
                    Field(sb, "actionArg", r.ActionArg);
                    NumberField(sb, "dose", r.Dose);
                    sb.Append("      \"limb\": ").Append(r.Limb.ToString(CultureInfo.InvariantCulture)).Append(",\n");
                    NumberFieldLast(sb, "cooldown", r.Cooldown);
                    sb.Append("    }");
                }

                sb.Append(_rules.Count == 0 ? "]" : "\n  ]").Append(",\n");
                sb.Append("  \"ui\": {\n");
                sb.Append("    \"x\": ").Append(NumText(UiX)).Append(",\n");
                sb.Append("    \"y\": ").Append(NumText(UiY)).Append("\n");
                sb.Append("  }\n");
                sb.Append("}\n");

                // 原子写：先写 .tmp，再 File.Replace 覆盖（同一步原子替换）；首写没有原文件时 File.Move。
                // 崩溃/断电只会留下不匹配 *.json 的 .tmp，不会把 custom.json 截成半截。
                string tmp = path + ".tmp";
                try
                {
                    File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                    if (File.Exists(path)) File.Replace(tmp, path, null, true);
                    else File.Move(tmp, path);
                }
                catch
                {
                    try
                    {
                        if (File.Exists(tmp)) File.Delete(tmp);
                    }
                    catch (Exception cleanup)
                    {
                        Log.Once("Save.Cleanup." + cleanup.GetType().Name, cleanup);
                    }
                    throw;
                }
                _broken = false;
                return true;
            }
            catch (Exception e)
            {
                LastError = e.GetType().Name + ": " + e.Message;
                Log.Once("Save", e);
                return false;
            }
        }

        /// <summary>解析失败时把原文件另存为 custom.json.broken；成功返回 true（之后允许写新文件）。</summary>
        private static bool TryBackup(string path)
        {
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length == 0) return true;
                string backup = path + ".broken";
                File.Copy(path, backup, true);
                Log.Warn("custom.json 解析失败，原文件已备份到 " + backup);
                return true;
            }
            catch (Exception e)
            {
                Log.Once("Load.Backup", e);
                return false;
            }
        }

        /// <summary>窗口拖动结束时记住位置（与规则同文件，避免再开一份 cfg）。</summary>
        internal void SaveUi(float x, float y)
        {
            UiX = x;
            UiY = y;
            if (!_broken) Save();
        }

        internal void SaveUiQuiet(float x, float y)
        {
            UiX = x;
            UiY = y;
        }

        private static void Field(StringBuilder sb, string key, string value)
        {
            sb.Append("      \"").Append(key).Append("\": \"").Append(CrJson.Escape(value)).Append("\",\n");
        }

        private static void BoolField(StringBuilder sb, string key, bool value)
        {
            sb.Append("      \"").Append(key).Append("\": ").Append(value ? "true" : "false").Append(",\n");
        }

        private static void NumberField(StringBuilder sb, string key, double value)
        {
            sb.Append("      \"").Append(key).Append("\": ").Append(NumText(value)).Append(",\n");
        }

        private static void NumberFieldLast(StringBuilder sb, string key, double value)
        {
            sb.Append("      \"").Append(key).Append("\": ").Append(NumText(value)).Append("\n");
        }

        private static string NumText(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) value = 0;
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static string Str(Dictionary<string, object> d, string key, string fallback)
        {
            object value;
            if (d != null && d.TryGetValue(key, out value) && value is string text) return text;
            return fallback;
        }

        private static double Num(Dictionary<string, object> d, string key, double fallback)
        {
            object value;
            if (d == null || !d.TryGetValue(key, out value)) return fallback;
            if (value is double number) return number;
            if (value is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                return parsed;
            return fallback;
        }

        private static bool Bool(Dictionary<string, object> d, string key, bool fallback)
        {
            object value;
            if (d == null || !d.TryGetValue(key, out value)) return fallback;
            if (value is bool flag) return flag;
            if (value is string text) return text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase);
            return fallback;
        }
    }

    /// <summary>
    /// custom.json 的最小 JSON 读取器（只读；写入由 CustomRuleStore 直接拼）。不引第三方库：
    /// csproj 不在本任务边界内，而 net48 自带库里没有可直接用的 JSON DOM。
    /// </summary>
    internal static class CrJson
    {
        internal static object Parse(string text)
        {
            if (text == null) throw new FormatException("空文件");
            Reader reader = new Reader(text);
            object value = reader.ReadValue();
            reader.SkipWhite();
            if (!reader.End) throw new FormatException("JSON 末尾有多余内容");
            return value;
        }

        internal static string Escape(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length + 8);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private sealed class Reader
        {
            private readonly string _text;
            private int _index;

            internal Reader(string text) { _text = text; }

            internal bool End => _index >= _text.Length;

            internal void SkipWhite()
            {
                while (!End && (char.IsWhiteSpace(_text[_index]) || _text[_index] == '\uFEFF')) _index++;
            }

            internal object ReadValue()
            {
                SkipWhite();
                if (End) throw new FormatException("意外结束");

                char c = _text[_index];
                switch (c)
                {
                    case '{': return ReadObject();
                    case '[': return ReadArray();
                    case '"': return ReadString();
                    case 't': Expect("true"); return true;
                    case 'f': Expect("false"); return false;
                    case 'n': Expect("null"); return null;
                    default: return ReadNumber();
                }
            }

            private Dictionary<string, object> ReadObject()
            {
                Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
                _index++; // {
                SkipWhite();
                if (!End && _text[_index] == '}') { _index++; return result; }

                while (true)
                {
                    SkipWhite();
                    if (End || _text[_index] != '"') throw new FormatException("对象键不是字符串");
                    string key = ReadString();
                    SkipWhite();
                    if (End || _text[_index] != ':') throw new FormatException("键后缺少冒号");
                    _index++;
                    result[key] = ReadValue();
                    SkipWhite();
                    if (End) throw new FormatException("对象未闭合");
                    char token = _text[_index++];
                    if (token == ',') continue;
                    if (token == '}') return result;
                    throw new FormatException("对象里缺少逗号/花括号");
                }
            }

            private List<object> ReadArray()
            {
                List<object> result = new List<object>();
                _index++; // [
                SkipWhite();
                if (!End && _text[_index] == ']') { _index++; return result; }

                while (true)
                {
                    result.Add(ReadValue());
                    SkipWhite();
                    if (End) throw new FormatException("数组未闭合");
                    char token = _text[_index++];
                    if (token == ',') continue;
                    if (token == ']') return result;
                    throw new FormatException("数组里缺少逗号/方括号");
                }
            }

            private string ReadString()
            {
                _index++; // opening quote
                StringBuilder sb = new StringBuilder(32);
                while (!End)
                {
                    char c = _text[_index++];
                    if (c == '"') return sb.ToString();
                    if (c != '\\') { sb.Append(c); continue; }

                    if (End) throw new FormatException("转义未闭合");
                    char escape = _text[_index++];
                    switch (escape)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                        {
                            if (_index + 4 > _text.Length) throw new FormatException("\\u 转义不完整");
                            int code;
                            if (!int.TryParse(_text.Substring(_index, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                                throw new FormatException("\\u 转义不是十六进制");
                            sb.Append((char)code);
                            _index += 4;
                            break;
                        }
                        default: throw new FormatException("未知转义: \\" + escape);
                    }
                }
                throw new FormatException("字符串未闭合");
            }

            private double ReadNumber()
            {
                int start = _index;
                while (!End)
                {
                    char c = _text[_index];
                    if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') _index++;
                    else break;
                }
                if (_index == start) throw new FormatException("无法识别的值");
                if (!double.TryParse(_text.Substring(start, _index - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    throw new FormatException("数字格式错误");
                return value;
            }

            private void Expect(string literal)
            {
                if (_index + literal.Length > _text.Length ||
                    string.CompareOrdinal(_text, _index, literal, 0, literal.Length) != 0)
                    throw new FormatException("期望 " + literal);
                _index += literal.Length;
            }
        }
    }

    /// <summary>
    /// 提示音播放：完全照 SoundPlayer 的已验证路径（Sound.Play 的 AudioClip 九参重载 +
    /// Resources.LoadAll("Sounds")），只是把音效表按名字缓存起来供规则引用。
    /// 不引用 UnityEngine.AudioModule 类型：csproj 没有该引用，AudioClip 类型从反射签名里取。
    /// </summary>
    internal static class CrSound
    {
        private static readonly ModuleLog Log = new ModuleLog("[CustomRules]");
        private static readonly Dictionary<string, UnityEngine.Object> Clips =
            new Dictionary<string, UnityEngine.Object>(StringComparer.OrdinalIgnoreCase);

        private static MethodInfo _play;
        private static bool _loaded;

        internal static bool Play(string name, Body body)
        {
            EnsureLoaded();
            if (_play == null || Clips.Count == 0) return false;

            UnityEngine.Object clip = null;
            if (!string.IsNullOrEmpty(name))
            {
                Clips.TryGetValue(name, out clip);
                if (clip == null)
                {
                    foreach (KeyValuePair<string, UnityEngine.Object> pair in Clips)
                    {
                        if (pair.Key.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        clip = pair.Value;
                        break;
                    }
                }
                // 不在已加载的 SFX 表里：按需从 Resources 取这一个（含 BGM 目录），取到后缓存。
                if (clip == null) clip = LoadOnDemand(name);
            }
            else
            {
                foreach (KeyValuePair<string, UnityEngine.Object> pair in Clips) { clip = pair.Value; break; }
            }
            if (clip == null) return false;

            try
            {
                Vector2 pos = body == null ? Vector2.zero : (Vector2)body.transform.position;
                _play.Invoke(null, new object[] { clip, pos, true, false, null, 1f, 1f, false, false });
                return true;
            }
            catch (TargetInvocationException e)
            {
                Log.Once("Sound.Invoke", e.InnerException ?? e);
                return false;
            }
            catch (Exception e)
            {
                Log.Once("Sound.Play", e);
                return false;
            }
        }

        private static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;

            try
            {
                _play = FindPlay();
                if (_play == null)
                {
                    Log.Info("Sound.Play(AudioClip…) 未找到，提示音不可用");
                    return;
                }

                Type clipType = _play.GetParameters()[0].ParameterType;
                // 只预载音效目录；Sounds/music 是游戏 BGM，LoadAll 一次会让几十 MB 音频常驻（L33），
                // 规则真点了 BGM 名字时由 LoadOnDemand 按需加载。
                AddClips(clipType, "Sounds");

                // 同名音效保第一个：与 SoundPlayer 的去重规则一致。
                List<string> names = new List<string>(Clips.Keys);
                names.Sort(StringComparer.OrdinalIgnoreCase);
                Log.Info("提示音已加载 " + Clips.Count + " 个");
            }
            catch (Exception e)
            {
                Log.Once("Sound.Load", e);
            }
        }

        /// <summary>按需加载：只为规则里点名的音频去 Resources 取一次并缓存。</summary>
        private static UnityEngine.Object LoadOnDemand(string name)
        {
            try
            {
                if (_play == null || string.IsNullOrEmpty(name)) return null;
                Type clipType = _play.GetParameters()[0].ParameterType;
                UnityEngine.Object clip = Resources.Load("Sounds/" + name, clipType);
                if (clip == null) clip = Resources.Load("Sounds/music/" + name, clipType);
                if (clip != null) Clips[name] = clip;
                return clip;
            }
            catch (Exception e)
            {
                Log.Once("Sound.OnDemand." + e.GetType().Name, e);
                return null;
            }
        }

        private static void AddClips(Type clipType, string path)
        {
            UnityEngine.Object[] loaded = Resources.LoadAll(path, clipType);
            if (loaded == null) return;
            for (int i = 0; i < loaded.Length; i++)
            {
                UnityEngine.Object clip = loaded[i];
                if (clip == null || string.IsNullOrEmpty(clip.name)) continue;
                if (!Clips.ContainsKey(clip.name)) Clips[clip.name] = clip;
            }
        }

        private static MethodInfo FindPlay()
        {
            MethodInfo[] methods = typeof(Sound).GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo method = methods[i];
                if (method.Name != "Play") continue;
                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length != 9) continue;
                if (parameters[0].ParameterType.Name != "AudioClip") continue;
                return method;
            }
            return null;
        }
    }
}
