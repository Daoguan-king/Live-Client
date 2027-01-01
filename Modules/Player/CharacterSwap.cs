using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Live.Core;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 切换角色（玩家类）：Experiment(0) / Milky(1) / Dune(2)。
    ///
    /// 取证（当前 Assembly-CSharp.dll AsmScan + 游戏 resources.assets，UnityPy 解包比对三套 prefab）：
    ///   · PlayerCamera::SpawnCharacter(int chr)（IL_0000-0047）：0 =&gt; Resources "Special/Characters/Experiment"、
    ///     1 =&gt; "Special/Characters/Milky"、_ =&gt; "Special/Characters/Dune"，经 Utils::Create（内部 Resources.Load + Instantiate）。
    ///   · PlayerCamera::Awake（IL_0016-0038）：PlayerPrefs "lastchar" = PreRunScript.characterSelected；
    ///     SpawnCharacter(PreRunScript.characterSelected) → GetComponentInChildren&lt;Body&gt;() → PlayerCamera.body；
    ///     只在场景 Awake 时生成一次，Body 是跨层常驻对象（RegenerateWorld 只换世界，不重建玩家）。
    ///   · 存档路线（第三方 emb0.decompiled.cs:6953-7035 SwapCharacter）要改 JSON 再重载场景，且硬编码 "save.sv"
    ///     与新版 SaveSystem.SaveGame（写 persistentDataPath + "\\" + Guid.NewGuid() + ".sv"，IL_07be-07ed）不符；
    ///     另外 PreRunScript.Awake（IL_002a-002b）会把 characterSelected 归零，重载时靠 Awake 顺序才碰巧能生成目标 prefab。
    ///     这里不改存档、不重载场景：在 WorldGeneration.RegenerateWorld 的入口（协程创建处）直接按 prefab 差量改实时 Body。
    ///   · 三套 prefab（Experiment=3455 / Milky=3561 / Dune=4568）层级完全相同（各 51 个 Transform，路径名一一对应），
    ///     差异只有：
    ///       - Body 与 Limb 的 serialized 字段（charType、heightMultiplier=[1.0,0.8,1.1]、Limb.baseMass 等）；
    ///       - 每根 Limb 的 Transform.localPosition（骨架比例：Milky 0.8×、Dune 1.1×）与 HingeJoint2D 的 anchor/connectedAnchor；
    ///       - Body 的 BoxCollider2D.size（5.0 / 4.25 / 5.2）；
    ///       - 各 Limb 及其子节点的 SpriteRenderer.sprite（experimentTail/milkytail/duneTail、Eyes、Head、四肢…）；
    ///       - Head 上 FacialExpression 的 sprite 集（eyeList / defaultHead* / disfiguredHead* / eyesGone*；raw 472/448/424 字节，
    ///         该组件每帧 Update 会把 eyes.sprite / head.sprite 写回自己的字段，所以只改 SpriteRenderer.sprite 会被下一帧覆盖）；
    ///       - Talker.talkTimeMult、PantSound 的 AudioClip[]、Light2D（EyeLight）颜色等组件字段。
    ///     Anim 子树（Animator 骨架与可见性关闭的 SpriteRenderer）三套完全相同，无需改。
    ///
    /// 做法：以「prefab[from] 与 prefab[to] 的值不同」为唯一判据，把这些字段在实时 Body 上改成 prefab[to] 的默认值；
    /// prefab 里本来就相同的字段（生命/伤势/饥饿/体温/技能数值/物品格内物品/负重…）一律不动，因此伤势、技能、物品全部保留。
    /// 技能只改成长倍率 Skills.BaseMultipliers(to)（与第三方只写 STRGainMult/RESGainMult/INTGainMult 一致），不动 STR/RES/INT 与经验。
    ///
    /// 生命周期：设置里选目标角色 → 与当前 body.charType 不同则记 Pending 并右下角提示「将在下一层启用」；
    /// 改回当前角色 → 取消 Pending；模块 OnDisable → 取消 Pending；下一层 RegenerateWorld 入口应用成功 → 清 Pending 并提示。
    /// 选择本身不改 body.charType（只在下一层生效）。
    /// </summary>
    public sealed class CharacterSwap : ModuleBase
    {
        /// <summary>模块是否运行（供前缀门禁；语言重建换实例时由 OnDisable/OnEnable 维护）。</summary>
        internal static bool Active;

        /// <summary>待切换的目标角色（-1 = 无）；只在本会话内有效，OnDisable / 应用成功后清空。</summary>
        internal static int Pending = -1;

        /// <summary>防重入：应用过程中前缀不再拦截（正常路径不会重入，留作保险）。</summary>
        internal static bool Applying;

        private const int CharacterCount = 3;
        private const BindingFlags InstancePublic = BindingFlags.Public | BindingFlags.Instance;
        private const BindingFlags InstanceAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        // Body.Awake（IL_0xxx）：baseMass = Σ limb.baseMass；origColSize = col.size。改完肢体质量/碰撞箱后同步这两个私有快照。
        private static readonly FieldInfo BodyBaseMass = typeof(Body).GetField("baseMass", InstanceAny);
        private static readonly FieldInfo BodyOrigColSize = typeof(Body).GetField("origColSize", InstanceAny);

        private readonly EnumSetting _target;
        private bool _suppress;
        private bool _bodySeen;
        private Body _seenBody;
        private int _notifiedTarget = -1;

        public CharacterSwap()
        {
            _target = Add(new EnumSetting("target", L.K("cs_target_label"), new[]
            {
                CharacterName(0), CharacterName(1), CharacterName(2)
            }, 0));
            _target.Changed += OnTargetChanged;
        }

        public override string Name => "CharacterSwap";

        public override string DisplayName => L.K("character_swap");

        public override string Description => L.K("tooltip_character_swap");

        public override ModuleCategory Category => ModuleCategory.Player;

        public override void OnEnable()
        {
            Active = true;
            Pending = -1;
            Applying = false;
            _notifiedTarget = -1;
            _bodySeen = false;
            _seenBody = null;
            // 默认显示当前角色，不产生待切换（配置里上次存的目标角色不当作本次的选择）。
            Body body = PlayerUtil.PlayerBody;
            if (body != null) SetTargetQuietly(Clamp(body.charType));
        }

        public override void OnDisable()
        {
            Active = false;
            Pending = -1;
            _notifiedTarget = -1;
            _bodySeen = false;
            _seenBody = null;
        }

        public override void OnUpdate()
        {
            Body body = PlayerUtil.PlayerBody;
            if (body == null)
            {
                // 曾经有过身体、现在没了（回主菜单/场景重载/换局）：上一局的待切换作废；主菜单里尚未见过身体的预选保留。
                if (_bodySeen)
                {
                    Pending = -1;
                    _notifiedTarget = -1;
                    _bodySeen = false;
                    _seenBody = null;
                }
                return;
            }

            int current = Clamp(body.charType);
            if (!_bodySeen || !ReferenceEquals(body, _seenBody))
            {
                // 身体第一次出现（或换了一具身体：新开一局/读档）。
                _bodySeen = true;
                _seenBody = body;
                if (Pending < 0) { SetTargetQuietly(current); return; }
                if (Pending == current) { Pending = -1; _notifiedTarget = -1; return; }
                NotifyPending(Pending);
                return;
            }

            if (Pending >= 0)
            {
                // 身体被其他途径改成目标角色了：待切换自动消解。
                if (Pending == current) { Pending = -1; _notifiedTarget = -1; }
                return;
            }

            // 没有待切换时，设置项始终跟随当前角色（外部改了 charType 也拉回来）。
            if (_target.Index != current) SetTargetQuietly(current);
        }

        /// <summary>设置里改选目标角色（GUI 点选 EnumSetting → Index setter → Changed）。</summary>
        private void OnTargetChanged()
        {
            if (_suppress || !Active) return;
            int chosen = _target.Index;
            Body body = PlayerUtil.PlayerBody;
            if (body == null)
            {
                // 还没有身体（主菜单等）：先记下，身体出现时再和当前角色比对（OnUpdate）。
                Pending = chosen;
                _notifiedTarget = -1;
                return;
            }

            int current = Clamp(body.charType);
            if (chosen == current)
            {
                bool hadPending = Pending >= 0;
                Pending = -1;
                _notifiedTarget = -1;
                if (hadPending) Notifications.ShowInfo(L.K("cs_cancelled_notice"));
                return;
            }

            Pending = chosen;
            NotifyPending(chosen);
        }

        private void SetTargetQuietly(int chr)
        {
            chr = Clamp(chr);
            if (_target.Index == chr) return;
            _suppress = true;
            try { _target.Index = chr; }
            finally { _suppress = false; }
        }

        private void NotifyPending(int target)
        {
            target = Clamp(target);
            if (_notifiedTarget == target) return;
            _notifiedTarget = target;
            Notifications.ShowInfo(L.Kf("cs_pending_notice", CharacterName(target)));
            LivePlugin.Log?.LogInfo("[Player] CharacterSwap: pending target=" + target + " (applies at the next layer)");
        }

        internal static int Clamp(int chr)
        {
            if (chr < 0) return 0;
            if (chr >= CharacterCount) return CharacterCount - 1;
            return chr;
        }

        private static string PrefabPath(int chr)
        {
            switch (chr)
            {
                case 0: return "Special/Characters/Experiment";
                case 1: return "Special/Characters/Milky";
                default: return "Special/Characters/Dune";
            }
        }

        /// <summary>角色显示名：优先游戏自身的本地化（Locale.GetOther("char{chr}name")），取不到时退回内置中英文名。</summary>
        internal static string CharacterName(int chr)
        {
            chr = Clamp(chr);
            string key = "char" + chr + "name";
            try
            {
                string localized = Locale.GetOther(key);
                if (!string.IsNullOrEmpty(localized) && !string.Equals(localized, key, StringComparison.Ordinal))
                    return localized;
            }
            catch (Exception e)
            {
                PlayerLog.Once("CharacterSwap.Locale", e);
            }
            switch (chr)
            {
                case 1: return L.T("米尔基 Milky", "Milky");
                case 2: return L.T("沙丘 Dune", "Dune");
                default: return L.T("实验体 Experiment", "Experiment");
            }
        }

        /// <summary>层级过渡时（RegenerateWorld 前缀）应用待切换：成功后清 Pending 并提示；异常时保持 Pending 只记日志。</summary>
        internal static void ApplyAtLayerTransition(Body body, int to)
        {
            to = Clamp(to);
            int from = Clamp(body.charType);
            int changes = SwapBody(body, from, to);
            Pending = -1;
            try { PreRunScript.characterSelected = to; }
            catch (Exception e) { PlayerLog.Once("CharacterSwap.characterSelected", e); }
            LivePlugin.Log?.LogInfo("[Player] CharacterSwap: applied " + from + " -> " + to + " (" + changes +
                " prefab-difference field(s) copied); inventory/injuries/skill values preserved");
            Notifications.ShowInfo(L.Kf("cs_applied_notice", CharacterName(to)));
        }

        /// <summary>
        /// 把实时 Body（含四肢、关节、碰撞箱、渲染器、角色专属组件字段）从角色 from 改成角色 to。
        /// 判据：prefab[from] 与 prefab[to] 的该字段值不同才写；相同的一律不动（生命/伤势/物品等运行时状态因此保留）。
        /// 目标 prefab 取不到时在任何写入之前抛 InvalidOperationException。
        /// </summary>
        internal static int SwapBody(Body body, int from, int to)
        {
            from = Clamp(from);
            to = Clamp(to);
            GameObject fromGo = Resources.Load(PrefabPath(from)) as GameObject;
            GameObject toGo = Resources.Load(PrefabPath(to)) as GameObject;
            Body fromPrefab = fromGo != null ? fromGo.GetComponentInChildren<Body>(true) : null;
            Body toPrefab = toGo != null ? toGo.GetComponentInChildren<Body>(true) : null;
            if (fromPrefab == null || toPrefab == null)
                throw new InvalidOperationException("character prefab not found: from=" + from + " to=" + to);

            int changes = SyncHierarchy(body, fromPrefab, toPrefab);

            // 肢体 baseMass 可能随 prefab 变：Body.Awake 里 baseMass = Σ limb.baseMass，重算私有快照；站姿时与 Stand() 一样同步 rb.mass。
            RecomputeBodyMass(body);

            // Body.Awake 里 origColSize = col.size（PlaceBody / FootStep / Update 都用它）：碰撞箱改完同步私有快照。
            try
            {
                if (BodyOrigColSize != null && body.col != null) BodyOrigColSize.SetValue(body, body.col.size);
            }
            catch (Exception e) { PlayerLog.Once("CharacterSwap.origColSize", e); }

            // 技能：只改成长倍率（Skills.BaseMultipliers：Experiment 1/1/1、Milky 0.5/0.5/1、Dune 1/1/0.5），技能等级与经验保留。
            Skills skills = body.skills;
            if (skills != null)
            {
                float[] mult = Skills.BaseMultipliers(to);
                if (mult != null && mult.Length >= 3)
                {
                    skills.STRGainMult = mult[0];
                    skills.RESGainMult = mult[1];
                    skills.INTGainMult = mult[2];
                }
            }

            body.charType = to;
            return changes;
        }

        private static void RecomputeBodyMass(Body body)
        {
            Limb[] limbs = body.limbs;
            if (limbs == null) return;
            float sum = 0f;
            for (int i = 0; i < limbs.Length; i++)
                if (limbs[i] != null) sum += limbs[i].baseMass;
            if (sum <= 0.0001f) return;
            try
            {
                if (BodyBaseMass != null) BodyBaseMass.SetValue(body, sum);
                if (body.standing && body.rb != null) body.rb.mass = sum;
            }
            catch (Exception e) { PlayerLog.Once("CharacterSwap.baseMass", e); }
        }

        /// <summary>按相对层级路径遍历目标 prefab 的 Body 子树，逐节点同步（现场节点由旧 prefab 实例化，路径名一一对应）。</summary>
        private static int SyncHierarchy(Body liveBody, Body fromPrefab, Body toPrefab)
        {
            Transform liveRoot = liveBody.transform;
            Transform fromRoot = fromPrefab.transform;
            Transform toRoot = toPrefab.transform;
            Transform[] all = toRoot.GetComponentsInChildren<Transform>(true);
            int changes = 0;
            for (int i = 0; i < all.Length; i++)
            {
                Transform toT = all[i];
                string rel = RelativePath(toRoot, toT);
                if (rel == null) continue;
                Transform liveT = FindRelative(liveRoot, rel);
                if (liveT == null)
                {
                    PlayerLog.Info("CharacterSwap: 现场缺少节点，跳过: " + (rel.Length == 0 ? "<Body>" : rel));
                    continue;
                }
                Transform fromT = FindRelative(fromRoot, rel);
                if (fromT == null) continue;

                changes += SyncTransform(liveT, fromT, toT);
                changes += SyncSpriteRenderer(liveT, fromT, toT);
                changes += SyncJoint(liveT, fromT, toT);
                changes += SyncBoxCollider(liveT, fromT, toT);
                changes += SyncCircleCollider(liveT, fromT, toT);
                changes += SyncComponents(liveT, fromT, toT);
            }
            return changes;
        }

        private static string RelativePath(Transform root, Transform t)
        {
            if (t == root) return string.Empty;
            string path = t.name;
            Transform p = t.parent;
            while (p != null && p != root)
            {
                path = p.name + "/" + path;
                p = p.parent;
            }
            if (p == null) return null;
            return path;
        }

        private static Transform FindRelative(Transform root, string rel)
        {
            if (string.IsNullOrEmpty(rel)) return root;
            return root.Find(rel);
        }

        /// <summary>骨架比例：Limb 的 resting localPosition（Milky 0.8×、Dune 1.1×）及子节点位置差异（如 Dune 的 Nosebleed）。</summary>
        private static int SyncTransform(Transform live, Transform from, Transform to)
        {
            int n = 0;
            if (from.localPosition != to.localPosition) { live.localPosition = to.localPosition; n++; }
            if (from.localRotation != to.localRotation) { live.localRotation = to.localRotation; n++; }
            if (from.localScale != to.localScale) { live.localScale = to.localScale; n++; }
            return n;
        }

        private static int SyncSpriteRenderer(Transform liveT, Transform fromT, Transform toT)
        {
            SpriteRenderer live = liveT.GetComponent<SpriteRenderer>();
            SpriteRenderer from = fromT.GetComponent<SpriteRenderer>();
            SpriteRenderer to = toT.GetComponent<SpriteRenderer>();
            if (live == null || from == null || to == null) return 0;
            int n = 0;
            if (from.sprite != to.sprite) { live.sprite = to.sprite; n++; }
            if (from.sortingOrder != to.sortingOrder) { live.sortingOrder = to.sortingOrder; n++; }
            if (from.color != to.color) { live.color = to.color; n++; }
            if (from.flipX != to.flipX) { live.flipX = to.flipX; n++; }
            if (from.flipY != to.flipY) { live.flipY = to.flipY; n++; }
            return n;
        }

        /// <summary>HingeJoint2D 的 anchor / connectedAnchor 决定骨架的关节位置（三套 prefab 的关节几何不同）。</summary>
        private static int SyncJoint(Transform liveT, Transform fromT, Transform toT)
        {
            HingeJoint2D live = liveT.GetComponent<HingeJoint2D>();
            HingeJoint2D from = fromT.GetComponent<HingeJoint2D>();
            HingeJoint2D to = toT.GetComponent<HingeJoint2D>();
            if (live == null || from == null || to == null) return 0;
            int n = 0;
            if (from.anchor != to.anchor) { live.anchor = to.anchor; n++; }
            if (from.connectedAnchor != to.connectedAnchor) { live.connectedAnchor = to.connectedAnchor; n++; }
            if (from.autoConfigureConnectedAnchor != to.autoConfigureConnectedAnchor)
            {
                live.autoConfigureConnectedAnchor = to.autoConfigureConnectedAnchor;
                n++;
            }
            return n;
        }

        private static int SyncBoxCollider(Transform liveT, Transform fromT, Transform toT)
        {
            BoxCollider2D live = liveT.GetComponent<BoxCollider2D>();
            BoxCollider2D from = fromT.GetComponent<BoxCollider2D>();
            BoxCollider2D to = toT.GetComponent<BoxCollider2D>();
            if (live == null || from == null || to == null) return 0;
            int n = 0;
            if (from.size != to.size) { live.size = to.size; n++; }
            if (from.offset != to.offset) { live.offset = to.offset; n++; }
            if (from.edgeRadius != to.edgeRadius) { live.edgeRadius = to.edgeRadius; n++; }
            return n;
        }

        private static int SyncCircleCollider(Transform liveT, Transform fromT, Transform toT)
        {
            CircleCollider2D live = liveT.GetComponent<CircleCollider2D>();
            CircleCollider2D from = fromT.GetComponent<CircleCollider2D>();
            CircleCollider2D to = toT.GetComponent<CircleCollider2D>();
            if (live == null || from == null || to == null) return 0;
            int n = 0;
            if (from.radius != to.radius) { live.radius = to.radius; n++; }
            if (from.offset != to.offset) { live.offset = to.offset; n++; }
            return n;
        }

        /// <summary>同节点上的 MonoBehaviour（Body / Limb / FacialExpression / Talker / PantSound / Light2D / InventorySlot…）逐个比对字段。</summary>
        private static int SyncComponents(Transform liveT, Transform fromT, Transform toT)
        {
            Component[] toComps = toT.GetComponents<Component>();
            int changes = 0;
            for (int i = 0; i < toComps.Length; i++)
            {
                Component tc = toComps[i];
                if (!(tc is MonoBehaviour)) continue;
                Type type = tc.GetType();
                Component fc = fromT.GetComponent(type);
                Component lc = liveT.GetComponent(type);
                if (fc == null || lc == null) continue;
                changes += SyncFields(lc, fc, tc);
            }
            return changes;
        }

        private static int SyncFields(Component live, Component from, Component to)
        {
            Type type = live.GetType();
            FieldInfo[] fields = type.GetFields(InstancePublic);
            int changes = 0;
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo field = fields[i];
                if (field.IsInitOnly || field.IsLiteral) continue;
                try
                {
                    object fromValue = field.GetValue(from);
                    object toValue = field.GetValue(to);
                    if (CopyIfCharacterDefault(field, live, fromValue, toValue)) changes++;
                }
                catch (Exception e)
                {
                    PlayerLog.Once("CharacterSwap.Field." + type.Name + "." + field.Name, e);
                }
            }

            // 公开属性同样做差量同步：Light2D（EyeLight，Unity.RenderPipelines.Universal）的 color/intensity 是属性，
            // 背后是 private 序列化字段（三套 prefab 的 EyeLight 颜色/强度不同：Experiment 1/0.702/0.325 强度 1.0，
            // Milky 0.722/0.919/1.0 强度 0.25，Dune 1/1/1 强度 0.2）。该程序集未被 Live 引用，只能反射。
            // 只碰「值类型/字符串/枚举」且 get/set 都公开的非索引属性；排除 UnityEngine.Object/Component/Behaviour
            // 自带的 name/tag/enabled/hideFlags 等内建属性。
            PropertyInfo[] props = type.GetProperties(InstancePublic);
            for (int i = 0; i < props.Length; i++)
            {
                PropertyInfo prop = props[i];
                if (prop.GetGetMethod(false) == null || prop.GetSetMethod(false) == null) continue;
                if (prop.GetIndexParameters().Length != 0) continue;
                if (IsUnityBuiltinProperty(prop)) continue;
                Type pt = prop.PropertyType;
                if (typeof(UnityEngine.Object).IsAssignableFrom(pt)) continue;
                if (!(pt.IsPrimitive || pt == typeof(string) || pt.IsEnum
                    || (pt.IsValueType && !pt.IsGenericType))) continue;
                try
                {
                    object fromValue = prop.GetValue(from, null);
                    object toValue = prop.GetValue(to, null);
                    if (object.Equals(fromValue, toValue)) continue;
                    prop.SetValue(live, toValue, null);
                    changes++;
                }
                catch (Exception e)
                {
                    PlayerLog.Once("CharacterSwap.Prop." + type.Name + "." + prop.Name, e);
                }
            }
            return changes;
        }

        /// <summary>UnityEngine.Object / Component / Behaviour 自带的属性（name/tag/enabled/hideFlags 等）不参与角色差量同步。</summary>
        private static bool IsUnityBuiltinProperty(PropertyInfo prop)
        {
            Type declaring = prop.DeclaringType;
            return declaring == typeof(UnityEngine.Object)
                || declaring == typeof(Component)
                || declaring == typeof(Behaviour);
        }

        /// <summary>
        /// 单个字段的差量复制。只处理能安全搬到现场的类型：
        ///   · 基元/字符串/枚举；
        ///   · 资源型 UnityEngine.Object（Sprite/AudioClip/AnimationCurve…，非 Component/GameObject）；
        ///   · 基元或资源型元素的数组（克隆目标数组）；
        ///   · FacialExpression.eyeList（List&lt;Eye&gt;：front/back/lightMult）；
        ///   · Gradient（furColors，读引用即可）；
        ///   · 其它值类型（Color/Vector2 等）。
        /// 指向 prefab 内部实例的组件/GameObject 引用一律不搬（现场引用必须保持指向现场对象）。
        /// </summary>
        private static bool CopyIfCharacterDefault(FieldInfo field, Component live, object fromValue, object toValue)
        {
            Type ft = field.FieldType;

            if (ft.IsPrimitive || ft == typeof(string) || ft.IsEnum)
            {
                if (object.Equals(fromValue, toValue)) return false;
                field.SetValue(live, toValue);
                return true;
            }

            if (typeof(UnityEngine.Object).IsAssignableFrom(ft))
            {
                UnityEngine.Object a = fromValue as UnityEngine.Object;
                UnityEngine.Object b = toValue as UnityEngine.Object;
                if (a == b) return false;
                if (b == null || IsSceneObject(b)) return false;
                field.SetValue(live, b);
                return true;
            }

            if (ft.IsArray)
            {
                Array fromArr = fromValue as Array;
                Array toArr = toValue as Array;
                if (toArr == null) return false;
                Type et = ft.GetElementType();
                if (et == null) return false;
                if (typeof(Component).IsAssignableFrom(et) || et == typeof(GameObject)) return false;
                bool assetElements = typeof(UnityEngine.Object).IsAssignableFrom(et);
                if (!(et.IsPrimitive || et == typeof(string) || et.IsEnum || assetElements)) return false;
                if (ArrayEquals(fromArr, toArr, assetElements)) return false;
                for (int i = 0; i < toArr.Length; i++)
                {
                    UnityEngine.Object uo = toArr.GetValue(i) as UnityEngine.Object;
                    if (IsSceneObject(uo)) return false;
                }
                Array copy = Array.CreateInstance(et, toArr.Length);
                Array.Copy(toArr, copy, toArr.Length);
                field.SetValue(live, copy);
                return true;
            }

            if (ft == typeof(List<Eye>))
            {
                List<Eye> toList = toValue as List<Eye>;
                if (toList == null) return false;
                List<Eye> liveList = field.GetValue(live) as List<Eye>;
                if (EyeListEquals(liveList, toList)) return false;
                if (liveList == null) field.SetValue(live, new List<Eye>(toList));
                else
                {
                    liveList.Clear();
                    liveList.AddRange(toList);
                }
                return true;
            }

            if (ft == typeof(Gradient))
            {
                if (ReferenceEquals(fromValue, toValue) || toValue == null) return false;
                field.SetValue(live, toValue);
                return true;
            }

            if (ft.IsValueType)
            {
                if (object.Equals(fromValue, toValue)) return false;
                field.SetValue(live, toValue);
                return true;
            }

            // 其余引用类型（组件、GameObject、Skills、Skill 等）：不搬。
            return false;
        }

        private static bool IsSceneObject(UnityEngine.Object o)
        {
            if (o == null) return false;
            if (o is Component) return true;
            if (o is GameObject) return true;
            return false;
        }

        private static bool ArrayEquals(Array a, Array b, bool unityObjects)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                object x = a.GetValue(i);
                object y = b.GetValue(i);
                if (unityObjects)
                {
                    UnityEngine.Object ux = x as UnityEngine.Object;
                    UnityEngine.Object uy = y as UnityEngine.Object;
                    if (ux == uy) continue;
                    return false;
                }
                if (!object.Equals(x, y)) return false;
            }
            return true;
        }

        private static bool EyeListEquals(List<Eye> a, List<Eye> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                Eye x = a[i];
                Eye y = b[i];
                if (x.front != y.front || x.back != y.back || !x.lightMult.Equals(y.lightMult)) return false;
            }
            return true;
        }
    }

    /// <summary>
    /// 层级过渡入口：WorldGeneration.RegenerateWorld(bool twice) 是游戏自己的换层协程
    /// （ContinueRun / 控制台 layer 命令 / 结局过场都走它；IL 里 IncreaseDepthByLayer、biomeDepth+1、Clear、
    /// InstantiateWorld(generate:true) 都在协程体里，前缀在协程创建时、协程第一段同步代码之前执行）。
    /// 此时 Body 仍是当前层那具常驻身体，把待切换应用到它身上，再放行原协程去生成下一层。
    /// 模块未运行 / 没有待切换 / 目标与当前相同 → 直接放行；异常时只记日志并放行（不阻塞游戏流程）。
    /// </summary>
    [HarmonyPatch(typeof(WorldGeneration), "RegenerateWorld")]
    internal static class CharacterSwapLayerPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            if (!CharacterSwap.Active || CharacterSwap.Applying) return true;
            int target = CharacterSwap.Pending;
            if (target < 0) return true;

            Body body = PlayerUtil.PlayerBody;
            if (body == null) return true;
            int from = CharacterSwap.Clamp(body.charType);
            if (from == CharacterSwap.Clamp(target))
            {
                CharacterSwap.Pending = -1;
                return true;
            }

            CharacterSwap.Applying = true;
            try
            {
                CharacterSwap.ApplyAtLayerTransition(body, target);
            }
            catch (Exception e)
            {
                // 保持 Pending：下一层再试；绝不把异常抛进游戏的换层流程。
                LivePlugin.Log?.LogError("[Player] CharacterSwap: swap failed, pending kept: " + e);
                Notifications.ShowInfo(L.K("cs_failed_notice"));
            }
            finally
            {
                CharacterSwap.Applying = false;
            }
            return true;
        }
    }
}
