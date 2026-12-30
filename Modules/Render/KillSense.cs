using System;
using System.Collections.Generic;
using System.Globalization;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using UnityEngine;
using GD = Live.GUI.Draw;
using UGUI = UnityEngine.GUI;

namespace Live.Modules.Render
{
    /// <summary>
    /// 杀意感知（KillSense）：把陷阱**真实的攻击判定范围**画在屏幕上（Render 分类，默认关）。
    ///
    /// 数据来源：EntityCache.Traps（0.5s 陷阱层，只读公开成员）＋ EntityCache.Crystals（0.5s 水晶层）。
    /// 本模块不扫场景、不改 EntityCache：每 0.5s 从两条快照里 GetComponentInChildren 绑定一次脚本，
    /// 之后每帧只做投影与绘制（不 FindObjectsOfType、不 GetComponent）。
    ///
    /// 判定参数逐条 AsmScan 取证（Assembly-CSharp.dll，IL 偏移 = 方法内偏移）：
    ///
    ///  ① 垂直向下直线 —— 钟乳石 stalactite / 冰锥 icestalactite / 碎颅者 skullcrusher（同一脚本）
    ///     StalactiteDropper::OnWillRenderObject IL_0000-0035：
    ///       Physics2D.Raycast(transform.position, Vector2.down, 40, LayerMask.GetMask("Body","Limb"))
    ///       → 命中且计数到 0 就 Drop（IL_008b-00a1）。⇒ 判定 = 正下方 40 m 的垂直射线（只判生物）。
    ///     绘制：从陷阱中心向下的直线，长度 min(40m, 首次 Ground 命中)；地面以下的部分不画。
    ///
    ///  ② 向上判定框 —— 尖刺 spikestabber（以及任何挂该脚本的穿刺类陷阱）
    ///     SpikeStabberScript::CheckStab IL_0000-0025：
    ///       Physics2D.RaycastAll(transform.position, transform.up, 6)（不设掩码）
    ///       → 对命中的 Limb 结算伤害（IL_005c-02aa）。IL_031b 另外的 OverlapCircleAll(pos, 15, Body|Limb)
    ///       只写 eyeScareTime/eyePanicTime（IL_0356-0392），是「吓」不是伤害，故不算判定范围。
    ///     ⇒ 判定 = 正上方 6 m 的射线。绘制：向上直线，长度 min(6m, 首次 Ground 命中)。
    ///
    ///  ③ 水平直线 —— 炮塔 turret
    ///     TurretScript::Update IL_0163-01c1 组装 FireInfo（pos = barrel.position，
    ///       dir = transform.right * transform.localScale.x），交 TurretScript::Shoot；
    ///     Shoot IL_0000-003c：Physics2D.RaycastAll(pos, dir, 200, Ground|Body|Limb|Descriptor)，
    ///       IL_0302-0317 命中 layer 6（Ground）即 break。⇒ 判定 = 枪口沿朝向 200 m 的即时命中线。
    ///     绘制：barrel.position 沿 transform.right * sign(localScale.x) 的直线，截断于 Ground。
    ///     遮挡（GroundReach）取证：世界地形每个 64×64 chunk 是**一个** Collider2D ——
    ///       WorldGeneration::<InstantiateWorld>d__223 IL_01cb-0232 建 "Chunk"（layer 6 / tag
    ///       BlockGround）挂 TilemapCollider2D + CompositeCollider2D。Unity2D 的 RaycastAll/
    ///       RaycastNonAlloc 对同一个 collider 只报一次（最近命中）；且游戏 Physics2DSettings
    ///       （UnityPy 读 globalgamemanagers）m_QueriesStartInColliders = True：起点落在方块内时
    ///       该 chunk 碰撞体以 fraction 0（distance 0）报出。所以旧代码 `hit.distance < 0.1` 跳过
    ///       等于把整个 chunk（连同里面所有墙）一起放过 —— 这就是炮口被方块盖住时红线穿墙 200m 的根因。
    ///
    ///  ④ 会转向的直线 —— 顶置炮塔 ceilingturret
    ///     CeilingTurret::OnWillRenderObject IL_0300-0311 把 gunAngle 钳到 [-80,80]（desiredAngle =
    ///       SignedAngle(down, player - turret)，IL_0113-014c），IL_03bb-0408 以
    ///       pos = lowerGun.position、dir = -lowerGun.up 交 TurretScript::Shoot（同样 200 m + Ground 截断）。
    ///     绘制：每帧读 lowerGun 的当前朝向 → 直线跟着炮管转。
    ///
    ///  ⑤ 枪雷 gunmine
    ///     GunmineScript::OnWillRenderObject IL_0020 先向 transform.up 打 1 m 的 Body|Limb 射线当扳机
    ///     （IL_0000-0040），开火时 IL_0105-0114 pos = position + up*0.25、dir = up，交 TurretScript::Shoot。
    ///     ⇒ 判定 = 枪口向上的 200 m 即时命中线（截断于 Ground）。
    ///     若同一预制体还挂 MineScript，则另画 ⑥ 的爆炸圆（两者互不替代）。
    ///
    ///  ⑥ 圆形（爆炸）—— 地雷 landmine（任何挂 MineScript 的装置）
    ///     MineScript::Update IL_0046-0076：new ExplosionParams() 后只改 position = transform.position + up
    ///       与 dismemberChance = 0.15 ⇒ range 取默认值；ExplosionParams::.ctor IL_0081-0087 写 range = 12。
    ///     WorldGeneration::CreateExplosion IL_01e1-01ed：Physics2D.OverlapCircleAll(position, range)
    ///       ⇒ 判定 = 以 (position + up) 为心、半径 12 m 的圆。
    ///     绘制：圆环，圆心 = transform.position + Vector2.up。
    ///
    ///  ⑦ 音波炮 soundcannon
    ///     SoundCannon::Update IL_0090-0096：Distance(cannon, player) &lt; maxDistance 且 IL_00a0 CanSeePos
    ///       （IL_0000-0024：到玩家的 Ground LinecastAll 无遮挡）才在 IL_01c0 结算伤害。
    ///       ⇒ 判定是「半径 = maxDistance 的圆 + 视线」，**不是**扇形/直线：脚本里唯一的转向代码
    ///       （IL_0129-0192）只是把子物体朝玩家拧过去做演出，伤害与角度无关。
    ///     绘制：圆环（半径 = 运行时读到的 SoundCannon.maxDistance；该字段 public，预制体值由游戏提供，
    ///       本模块不猜）。视线条件不画，因为它只让圆内的安全角变大，不会让圆外的人受伤。
    ///
    ///  ⑧ 辐射范围 —— 辐射桶 radbarrel / 废弃燃料 spentfuel / 带 CrystalIrradiated 的水晶
    ///     RadioactiveObject::Update IL_0025-004b：
    ///       d = 0.3 * Distance；dose = radAtZero / Mathf.Max(1, d*d)；IL_004c-0052 只有 dose &gt; 0.1 才结算。
    ///       ⇒ 剂量率随距离按 1/d² 衰减，**没有硬半径**；本模块画「dose = 0.1 的等剂量线」：
    ///       R = sqrt(max(1, radAtZero / 0.1)) / 0.3（radAtZero = 零距离剂量率，public 字段）。
    ///     水晶的剂量率是 CrystalIrradiated::Start IL_000b-0021：AddComponent&lt;RadioactiveObject&gt;()
    ///       后 radAtZero = 4 * crystalSize。⇒ 同一公式，不需要给水晶单独开参数。
    ///     发现路径有三条（按 RadioactiveObject 实例 id 去重）：陷阱层（GetComponentInChildren）/ 水晶层（同上）/
    ///       场景补扫 FindObjectsOfType&lt;RadioactiveObject&gt;（0.5s 一次）。第三条是必须的：陷阱层还受
    ///       TrapRules.IsTrap 的 health / indestructible / Body / 交互物 前置门槛约束，被挡掉的桶与燃料用前两条永远发现不了。
    ///     绘制：虚线圆环（虚线表示「没有硬边界」）+ 圆心十字（半径 20+ m 时整圈常在视野外，十字保证源头可见）。
    ///     诊断：世界就绪后写一次性日志（来源计数 / radAtZero 区间 / 半径区间 / 跳过数），见 LogRadiationOnce。
    ///
    ///  没有可画参数的陷阱（降级 = 不画，报告里列出）：捕兽夹 BearTrap / 风扇 FanTrap / 锯片 SawbladeScript /
    ///  激光无人机 LaserDroneScript / 线圈 CoilScript / 活塞 / 弹跳板 / 铁丝网 / 玻璃碎片 / 落盖菇的菌盖
    ///  （DamagingCrate）—— 它们的判定由碰撞体接触或逐帧动画事件驱动，脚本里没有距离/角度字段可读；
    ///  落盖菇本体（mushroomdropper）同理（掉落体本身是 DamagingCrate）。
    ///
    /// 每帧开销上界：
    ///   · 形状条数 ≤ MaxHazards(128) + 单个装置最多 3 条余量；
    ///   · 直线类每条 ≤ 1 次 Physics2D.RaycastNonAlloc，全帧预算 64 条；用完的帧直线画满射程，不再打射线；
    ///   · 圆环类按屏幕半径 12..72 段绘制，整圈在屏幕外时跳过圆环（圆心十字照画）；
    ///   · 射线命中缓冲与形状表复用，只有 0.5s 一次的重建往 List 里写 struct，稳态零每帧 GC。
    /// </summary>
    public sealed class KillSense : ModuleBase, IHudElement
    {
        private enum Kind
        {
            Drop,       // 向下直线
            Spike,      // 向上直线
            Turret,     // 沿 transform.right 的直线
            Ceiling,    // 沿 -lowerGun.up 的直线
            Gunmine,    // 枪雷：position + up*0.25 沿 up
            Blast,      // 地雷爆炸圆
            Sound,      // 音波炮圆（距离 + 视线）
            Radiation   // 辐射等剂量线（虚线）
        }

        /// <summary>一条待画的判定范围：脚本实例 + 形状参数（0.5s 重建，绘制期只读）。</summary>
        private struct Hazard
        {
            internal Kind Kind;
            internal Transform Owner;    // 位置来源（陷阱/水晶根）
            internal Transform Muzzle;   // 直线起点（barrel / lowerGun），无则为 null
            internal float Length;       // 直线最大长度（米）
            internal float Radius;       // 圆半径（米），直线为 0
        }

        private const float MineBlastRadius = 12f;      // ExplosionParams::.ctor IL_0081-0087
        private const float DropReach = 40f;            // StalactiteDropper::OnWillRenderObject IL_0015
        private const float SpikeReach = 6f;            // SpikeStabberScript::CheckStab IL_0020
        private const float ShotReach = 200f;           // TurretScript::Shoot IL_000c / Update IL_0238
        private const float GunmineMuzzleOffset = 0.25f;// GunmineScript::OnWillRenderObject IL_0105
        private const float RadiationCut = 0.1f;        // RadioactiveObject::Update IL_004d
        private const float RadiationFalloff = 0.3f;    // RadioactiveObject::Update IL_002a
        private const int MaxHazards = 128;
        private const int RayBudgetPerFrame = 64;
        private const float RayStartShift = 0.02f;      // GroundReach：射线起点前移量（见 GroundReach）

        private static readonly string[] GroundLayers = { "Ground" };
        private static readonly RaycastHit2D[] GroundHits = new RaycastHit2D[16];   // 静态复用；16 容纳 1 个 chunk 碰撞体 + 沿线多个陷阱

        private readonly ColorSetting _color;
        private readonly SliderSetting _width;
        private readonly SliderSetting _range;

        private readonly List<Hazard> _hazards = new List<Hazard>();
        private readonly HashSet<int> _boundScripts = new HashSet<int>();     // 嵌套陷阱时同一脚本只绑一次
        private readonly HashSet<int> _boundRadiation = new HashSet<int>();

        // 一次性诊断（每条来源各一个计数）：回答「辐射圈为什么没有」时不必再猜。
        private bool _radiationLogged;
        private int _radTraps;
        private int _radCrystals;
        private int _radScene;
        private int _radSkipped;
        private float _radDoseMin = float.MaxValue;
        private float _radDoseMax;
        private float _radRadiusMin = float.MaxValue;
        private float _radRadiusMax;
        private float _nextScan = float.NegativeInfinity;
        private int _raysLeft = RayBudgetPerFrame;
        private int _groundMask;

        // 圆环读数（「21.7m」）：半径 20+ m 的辐射圈在 10 m 高的视野里根本进不来，数字是唯一恒可见的尺度。
        private const int LabelFontBase = 10;
        private const float LabelWidthBase = 60f;
        private GUIStyle _labelStyle;
        private float _labelWidth;
        private float _labelHeight;

        public KillSense()
        {
            _color = Add(new ColorSetting("color", L.K("killsense_color"), Theme.Hex("#FF4B4B")));
            _width = Add(new SliderSetting("lineWidth", L.K("killsense_line_width"), 1.5, 1.0, 6.0, 1, " px"));
            _range = Add(new SliderSetting("range", L.K("killsense_range"), 80.0, 10.0, 150.0, 0, " m"));
        }

        public override string Name => "KillSense";

        public override string DisplayName => L.K("killsense");

        public override string Description => L.K("tooltip_killsense");

        public override ModuleCategory Category => ModuleCategory.Render;

        public override void OnEnable()
        {
            _nextScan = float.NegativeInfinity;
            _radiationLogged = false;      // 每次启用后重新写一条诊断（排查「看不见」时第一手数据）
            EntityCache.Acquire();
            HudLayer.Register(this);
        }

        public override void OnDisable()
        {
            HudLayer.Unregister(this);
            _hazards.Clear();
            _boundScripts.Clear();
            _boundRadiation.Clear();
            EntityCache.Release();
        }

        public override void OnUpdate()
        {
            try
            {
                EntityCache.Ensure();
                Rebuild();
            }
            catch (Exception e) { RenderLog.Once("KillSense.OnUpdate", e); }
        }

        public bool Visible => Enabled && _hazards.Count > 0;

        // ───────────────────────── 0.5s 重建：快照 → 脚本 → 形状 ─────────────────────────

        private void Rebuild()
        {
            float now = Time.unscaledTime;
            if (now < _nextScan) return;
            _nextScan = now + EntityCache.RefreshInterval;

            _hazards.Clear();
            _boundScripts.Clear();
            _boundRadiation.Clear();
            _radTraps = 0;
            _radCrystals = 0;
            _radScene = 0;
            _radSkipped = 0;
            _radDoseMin = float.MaxValue;
            _radDoseMax = 0f;
            _radRadiusMin = float.MaxValue;
            _radRadiusMax = 0f;

            // ① 陷阱层（EntityCache.Traps 已经是「按行为判定的陷阱」，本模块只读它的 Transform）。
            List<Entity> traps = EntityCache.Traps;
            for (int i = 0; i < traps.Count && _hazards.Count < MaxHazards; i++)
            {
                Transform t = traps[i].Transform;
                if (t == null) continue;
                BindTrap(t);
            }

            // ② 水晶层里带辐射效果的那些（CrystalIrradiated::Start 在运行时给水晶 AddComponent<RadioactiveObject>）。
            List<Entity> crystals = EntityCache.Crystals;
            for (int i = 0; i < crystals.Count && _hazards.Count < MaxHazards; i++)
            {
                Transform t = crystals[i].Transform;
                if (t == null) continue;

                RadioactiveObject rad = t.GetComponentInChildren<RadioactiveObject>(true);
                if (rad != null) AddRadiation(rad, RadiationSource.Crystal);
            }

            // ③ 场景补扫（0.5s 一次，只在本模块内）：辐射源不能只靠陷阱层发现 ——
            //    TrapRules.IsTrap 还有 health / indestructible / Body / 交互物 等前置门槛，被挡掉的桶与燃料就永远画不出来
            //    （UnityPy 组件表：radbarrel = BuildingEntity + DamagingCrate + RadioactiveObject，radAtZero 预制体值 4.25；
            //      spentfuel = BuildingEntity + RadioactiveObject，6.0）。直接按组件类型扫，与容器/交互判定无关；
            //    陷阱与水晶两条路径保留：它们能覆盖挂在「未激活子物体」上的组件（FindObjectsOfType 只返回激活对象）。
            RadioactiveObject[] found = UnityEngine.Object.FindObjectsOfType<RadioactiveObject>();
            for (int i = 0; i < found.Length; i++)
            {
                RadioactiveObject rad = found[i];
                if (rad == null) continue;
                AddRadiation(rad, RadiationSource.Scene);
            }

            LogRadiationOnce();
        }

        /// <summary>按「脚本 → 形状」绑定一个陷阱；同一装置可有多条（例如枪雷 + 地雷脚本）。</summary>
        private void BindTrap(Transform root)
        {
            if (_hazards.Count >= MaxHazards) return;   // 单个装置最多 4 条，这里保证硬上界

            StalactiteDropper dropper = root.GetComponentInChildren<StalactiteDropper>(true);
            if (BindOnce(dropper)) _hazards.Add(Line(Kind.Drop, dropper.transform, null, DropReach));

            SpikeStabberScript spikes = root.GetComponentInChildren<SpikeStabberScript>(true);
            if (BindOnce(spikes)) _hazards.Add(Line(Kind.Spike, spikes.transform, null, SpikeReach));

            CeilingTurret ceiling = root.GetComponentInChildren<CeilingTurret>(true);
            if (ceiling != null)
            {
                if (ceiling.lowerGun != null && BindOnce(ceiling))
                    _hazards.Add(Line(Kind.Ceiling, ceiling.transform, ceiling.lowerGun, ShotReach));
            }
            else
            {
                GunmineScript gunmine = root.GetComponentInChildren<GunmineScript>(true);
                if (gunmine != null)
                {
                    if (BindOnce(gunmine)) _hazards.Add(Line(Kind.Gunmine, gunmine.transform, null, ShotReach));
                }
                else
                {
                    TurretScript turret = root.GetComponentInChildren<TurretScript>(true);
                    if (turret != null && turret.barrel != null && BindOnce(turret))
                        _hazards.Add(Line(Kind.Turret, turret.transform, turret.barrel, ShotReach));
                }
            }

            MineScript mine = root.GetComponentInChildren<MineScript>(true);
            if (BindOnce(mine)) _hazards.Add(Circle(Kind.Blast, mine.transform, MineBlastRadius));

            SoundCannon cannon = root.GetComponentInChildren<SoundCannon>(true);
            if (cannon != null && BindOnce(cannon))
            {
                // maxDistance 是 public 字段：预制体配多少就是多少，绝不自己猜一个半径。
                float reach = cannon.maxDistance;
                if (reach > 0.05f) _hazards.Add(Circle(Kind.Sound, cannon.transform, reach));
            }

            RadioactiveObject rad = root.GetComponentInChildren<RadioactiveObject>(true);
            if (rad != null) AddRadiation(rad, RadiationSource.Trap);
        }

        /// <summary>辐射源的发现路径：只用于诊断日志，不影响几何。</summary>
        private enum RadiationSource { Trap = 0, Crystal = 1, Scene = 2 }

        /// <summary>辐射等剂量线：R = sqrt(max(1, radAtZero / 0.1)) / 0.3（推导见类注释 ⑧）。</summary>
        private void AddRadiation(RadioactiveObject rad, RadiationSource source)
        {
            if (rad == null) return;
            if (!_boundRadiation.Add(rad.GetInstanceID())) return;   // 同一实例只画一次（陷阱/水晶/场景三条路径会重叠）

            float dose = rad.radAtZero;
            if (dose < _radDoseMin) _radDoseMin = dose;
            if (dose > _radDoseMax) _radDoseMax = dose;

            if (source == RadiationSource.Trap) _radTraps++;
            else if (source == RadiationSource.Crystal) _radCrystals++;
            else _radScene++;

            float radius = RadiationRadius(dose);
            if (radius <= 0.05f || _hazards.Count >= MaxHazards) { _radSkipped++; return; }
            if (radius < _radRadiusMin) _radRadiusMin = radius;
            if (radius > _radRadiusMax) _radRadiusMax = radius;

            _hazards.Add(Circle(Kind.Radiation, rad.transform, radius));
        }

        /// <summary>
        /// 一次性诊断：世界就绪且本模块至少收到过一条形状后写一行日志，回答「辐射圈为什么没有/有多远」——
        /// 三个来源各多少、被跳过的（radAtZero ≤ 0.1，游戏本身不结算）、radAtZero 与半径的区间。
        /// 同一会话只写一次（OnEnable 复位）；世界还没加载完（一条形状都没有）时留到下一拍。
        /// </summary>
        private void LogRadiationOnce()
        {
            if (_radiationLogged) return;
            int total = _radTraps + _radCrystals + _radScene;
            if (total == 0 && _hazards.Count == 0) return;
            _radiationLogged = true;

            string dose = total == 0 ? "-" : _radDoseMin.ToString("0.###") + ".." + _radDoseMax.ToString("0.###");
            string radius = _radRadiusMax <= 0f
                ? "-"
                : _radRadiusMin.ToString("0.0") + ".." + _radRadiusMax.ToString("0.0");
            RenderLog.Info("KillSense 辐射源 " + total + "（陷阱层 " + _radTraps + " / 水晶层 " + _radCrystals +
                           " / 场景补扫 " + _radScene + "，跳过 " + _radSkipped + "）；radAtZero " + dose +
                           "；等剂量线半径 " + radius + " m；形状合计 " + _hazards.Count);
        }

        private static float RadiationRadius(float radAtZero)
        {
            // radAtZero <= 0.1 ⇒ 任何距离的剂量率都 ≤ 0.1，游戏根本不会结算（IL_004c-0052）：没有可画的边界。
            if (radAtZero <= RadiationCut) return 0f;
            return Mathf.Sqrt(Mathf.Max(1f, radAtZero / RadiationCut)) / RadiationFalloff;
        }

        /// <summary>同一脚本实例只绑一条形状（嵌套 BuildingEntity 的 GetComponentInChildren 会重复找到子物体）。</summary>
        private bool BindOnce(MonoBehaviour component)
        {
            return component != null && _boundScripts.Add(component.GetInstanceID());
        }

        private static Hazard Line(Kind kind, Transform owner, Transform muzzle, float length)
        {
            return new Hazard { Kind = kind, Owner = owner, Muzzle = muzzle, Length = length };
        }

        private static Hazard Circle(Kind kind, Transform owner, float radius)
        {
            return new Hazard { Kind = kind, Owner = owner, Radius = radius };
        }

        // ───────────────────────── 每帧绘制 ─────────────────────────

        public void Draw()
        {
            if (!Enabled || _hazards.Count == 0) return;

            // OnGUI 每帧会来多趟（Layout/Repaint…），只有 Repaint 真正出像素：射线与投影只跑一趟。
            Event current = Event.current;
            if (current != null && current.type != EventType.Repaint) return;

            Camera cam = Camera.main;
            if (cam == null) return;

            try { Render(cam); }
            catch (Exception e) { RenderLog.Once("KillSense.Draw", e); }
        }

        private void Render(Camera cam)
        {
            if (_groundMask == 0) _groundMask = LayerMask.GetMask(GroundLayers);
            _raysLeft = RayBudgetPerFrame;

            Body player = EntityCache.PlayerBody;
            Vector2 from = player != null ? (Vector2)player.transform.position : (Vector2)cam.transform.position;

            float range = _range.ValueF;
            float rangeSqr = range * range;
            float width = Mathf.Max(1f, _width.ValueF * Theme.Scale);
            Color color = _color.Value;
            Matrix4x4 saved = UGUI.matrix;

            int font = Mathf.Max(6, Mathf.RoundToInt(LabelFontBase * Theme.Scale));
            _labelStyle = GuiStyles.Get(TextAnchor.MiddleCenter, font);
            _labelWidth = LabelWidthBase * Theme.Scale;
            _labelHeight = GuiStyles.LineHeightFor(font);

            try
            {
                for (int i = 0; i < _hazards.Count; i++)
                {
                    Hazard h = _hazards[i];
                    Transform t = h.Owner;
                    if (t == null) continue;

                    // 距离粗筛：圆心/陷阱离玩家太远就不画（圆环额外放宽一个半径，避免边缘进了视野却整圈消失）。
                    Vector2 anchor = t.position;
                    Vector2 delta = anchor - from;
                    float limit = range + h.Radius;
                    if (delta.sqrMagnitude > limit * limit) continue;

                    switch (h.Kind)
                    {
                        case Kind.Drop:
                            DrawLine(t, t.position, Vector2.down, h.Length, color, width, cam, saved);
                            break;

                        case Kind.Spike:
                            DrawLine(t, t.position, Up(t), h.Length, color, width, cam, saved);
                            break;

                        case Kind.Gunmine:
                            DrawLine(t, (Vector2)t.position + Vector2.up * GunmineMuzzleOffset,
                                     Up(t), h.Length, color, width, cam, saved);
                            break;

                        case Kind.Turret:
                        {
                            Transform muzzle = h.Muzzle != null ? h.Muzzle : t;
                            // TurretScript::Update IL_0184-019f：dir = right * localScale.x（负缩放即反向炮塔）。
                            Vector2 dir = (Vector2)t.right * (t.localScale.x < 0f ? -1f : 1f);
                            DrawLine(t, muzzle.position, dir, h.Length, color, width, cam, saved);
                            break;
                        }

                        case Kind.Ceiling:
                        {
                            Transform muzzle = h.Muzzle != null ? h.Muzzle : t;
                            // CeilingTurret::OnWillRenderObject IL_03d7-03ec：dir = -lowerGun.up（随炮管角度实时转）。
                            DrawLine(t, muzzle.position, -(Vector2)muzzle.up, h.Length, color, width, cam, saved);
                            break;
                        }

                        case Kind.Blast:
                            // MineScript::Update IL_004d-0061：爆炸点 = transform.position + Vector3.up。
                            DrawRing((Vector2)t.position + Vector2.up, h.Radius, false, color, width, cam, saved);
                            break;

                        case Kind.Sound:
                            DrawRing(t.position, h.Radius, false, color, width, cam, saved);
                            break;

                        default:
                            DrawRing(t.position, h.Radius, true, color, width, cam, saved);
                            break;
                    }
                }
            }
            finally
            {
                UGUI.matrix = saved;
                UGUI.color = Color.white;
            }
        }

        private static Vector2 Up(Transform t)
        {
            Vector2 up = t.up;
            return up.sqrMagnitude < 1e-6f ? Vector2.up : up.normalized;
        }

        /// <summary>直线：先按 Ground 截断（地形挡住的判定打不到人），再投影成一条屏幕线段 + 末端刻度。</summary>
        private void DrawLine(Transform owner, Vector2 origin, Vector2 dir, float maxLen,
                              Color color, float width, Camera cam, Matrix4x4 saved)
        {
            if (dir.sqrMagnitude < 1e-6f) return;
            dir.Normalize();

            float reach = GroundReach(owner, origin, dir, maxLen);
            Vector2 end = origin + dir * reach;

            if (!WorldProject.TryProjectPair(cam, origin, end, out Vector2 a, out Vector2 b)) return;
            if (OffScreen(a, b)) return;

            DrawScreenSegment(a, b, width, color, saved);
            DrawTick(a, b, width, color, saved);
        }

        /// <summary>
        /// Ground 截断：与 Esp/Aim 同一条掩码（LayerMask.GetMask("Ground")），只排除陷阱自己的层级
        /// （本体 / 子树 / 父链），否则装置自己的碰撞体（预制作证：炮塔 2×2、天花板炮塔 2.5×2、枪雷
        /// 1.75×1.5、尖刺 3×1、钟乳石 r=1，全在 layer 6）会把起点算成 distance 0。
        ///
        /// 不再跳过 distance &lt; 0.1：
        ///   · 游戏 Physics2DSettings m_QueriesStartInColliders = True（UnityPy 读 globalgamemanagers；
        ///     全程序集无 set_queriesStartInColliders 调用）⇒ 起点在碰撞体内时 Raycast 以 fraction 0、
        ///     distance 0 报出该碰撞体（Unity 文档：RaycastNonAlloc 同样检测起点处 Collider）。
        ///   · 地形是「每个 64×64 chunk 一个 TilemapCollider2D」（InstantiateWorld IL_01cb-0232，layer 6），
        ///     RaycastAll 对同一 collider 只返回一次命中（最近处）。起点在方块里时 chunk 的唯一命中
        ///     就是 distance 0：旧代码 &lt; 0.1 跳过 → 整个 chunk（含其后的所有墙）被放过 → 红线穿墙 200m。
        ///     游戏自己的 Shoot 不跳过 distance 0（layer 6 即 DamageBlock 并 break，IL_0302-0317），
        ///     所以方块确实挡炮。
        ///   · 安装面豁免改用「起点沿 dir 前移 RayStartShift」实现：安装面总在射线**后方**（贴地尖刺
        ///     原点正好在格顶面 —— DistributeEntities spawnYOffset=0；Dropper 在顶面下方 1.0/1.5 m；
        ///     Gunmine 原点在自身根 +0.25 且在自身 collider 内；Ceiling 的根在顶面下方 1.25 m，
        ///     lowerGun 的预制体局部位置比根低 2.75 m，运行时由 barrelAnimCurve 重设 localPosition），
        ///     前移 2 cm 后起点离开安装面边界（边界在 Box2D 里算「在内」），不会误截成 0；而真正盖住
        ///     炮口的方块（起点在其内部，或起点外 2 cm 内贴面）在前方包住新起点，distance 0 → 截到 0.02。
        /// 每帧射线数仍由 RayBudgetPerFrame 约束（一条直线一次 RaycastNonAlloc）。
        /// </summary>
        private float GroundReach(Transform owner, Vector2 origin, Vector2 dir, float maxLen)
        {
            if (_groundMask == 0 || !TakeRay()) return maxLen;

            float shift = Mathf.Min(RayStartShift, maxLen);
            Vector2 start = origin + dir * shift;
            int count = Physics2D.RaycastNonAlloc(start, dir, GroundHits, maxLen - shift, _groundMask);
            float best = maxLen;
            for (int i = 0; i < count; i++)
            {
                RaycastHit2D hit = GroundHits[i];
                if (hit.collider == null) continue;

                Transform ht = hit.collider.transform;
                if (owner != null && (ht == owner || ht.IsChildOf(owner) || owner.IsChildOf(ht))) continue;
                // 起点前移后仍在碰撞体内（distance 0）的是真正挡在前方的方块/陷阱，不能跳过。
                float reach = hit.distance + shift;
                if (reach < best) best = reach;
            }

            return Mathf.Max(0.02f, best);
        }

        private bool TakeRay()
        {
            if (_raysLeft <= 0) return false;
            _raysLeft--;
            return true;
        }

        /// <summary>两端点同在屏幕某一侧 ⇒ 整段在屏幕外（跨屏的长线仍会画）。</summary>
        private static bool OffScreen(Vector2 a, Vector2 b)
        {
            float w = Screen.width;
            float h = Screen.height;
            if ((a.x < 0f && b.x < 0f) || (a.x > w && b.x > w)) return true;
            if ((a.y < 0f && b.y < 0f) || (a.y > h && b.y > h)) return true;
            return false;
        }

        /// <summary>末端刻度：让「判定到这里为止」看得见（屏幕空间的短垂线）。</summary>
        private static void DrawTick(Vector2 a, Vector2 b, float width, Color color, Matrix4x4 saved)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 8f) return;

            Vector2 n = new Vector2(-d.y, d.x) / len;
            float half = Mathf.Max(3f, 4f * Theme.Scale);
            DrawScreenSegment(b - n * half, b + n * half, Mathf.Max(1f, width * 0.75f), color, saved);
        }

        /// <summary>
        /// 圆环：圆心投影后，用「圆心 + 世界半径」的投影差换算屏幕半径（正交相机下两轴同尺度；
        /// 游戏是 2D 正交视角，这也是 Trajectories.DrawRing / WorldProject.HalfCellPixels 的同一做法）。
        /// 段数随屏幕半径走（12..72），屏幕外整圈跳过；虚线用于没有硬边界的辐射等剂量线。
        /// </summary>
        private void DrawRing(Vector2 center, float radius, bool dashed,
                              Color color, float width, Camera cam, Matrix4x4 saved)
        {
            if (radius <= 0.05f) return;
            if (!WorldProject.TryProject(cam, center, out Vector2 c)) return;

            // 主相机是正交 size 5（画面高 10 m），而辐射等剂量线半径 21.7 m / 25.8 m —— 站在桶边上时整圈落在视野外，
            // 以前就表现为「什么都没画」。所以圆心标记与读数画在整圈裁剪之前：源头永远可见，尺度写成数字。
            float cross = Mathf.Max(3f, 4f * Theme.Scale);
            DrawScreenSegment(new Vector2(c.x - cross, c.y), new Vector2(c.x + cross, c.y), width, color, saved);
            DrawScreenSegment(new Vector2(c.x, c.y - cross), new Vector2(c.x, c.y + cross), width, color, saved);

            if (_labelStyle != null)
            {
                string text = radius.ToString("0.#", CultureInfo.InvariantCulture) + "m";
                GD.Text(new Rect(c.x - _labelWidth * 0.5f, c.y + cross + 1f, _labelWidth, _labelHeight),
                        text, _labelStyle, color);
            }

            if (!WorldProject.TryProject(cam, center + new Vector2(radius, 0f), out Vector2 edge)) return;

            float r = Vector2.Distance(c, edge);
            if (r < 2f) return;

            // 斜向短线（≤3 m）：圈在视野外时也能看出「这里在往外辐射」，而不是只有一个孤立的十字。
            float ppm = r / radius;
            float tick = Mathf.Min(radius, 3f) * ppm;
            for (int k = 0; k < 4; k++)
            {
                float a = (45f + 90f * k) * Mathf.Deg2Rad;
                Vector2 dir = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
                DrawScreenSegment(c + dir * (cross + 1f), c + dir * (cross + 1f + tick), width, color, saved);
            }

            if (c.x + r < 0f || c.x - r > Screen.width || c.y + r < 0f || c.y - r > Screen.height) return;

            int segments = Mathf.Clamp(Mathf.RoundToInt(r * 6.2831853f / 12f), 12, 72);
            float step = Mathf.PI * 2f / segments;
            float prevX = c.x + r;
            float prevY = c.y;

            for (int i = 1; i <= segments; i++)
            {
                float angle = i * step;
                float x = c.x + Mathf.Cos(angle) * r;
                float y = c.y + Mathf.Sin(angle) * r;

                if (!dashed || (i & 1) == 0)
                    DrawScreenSegment(new Vector2(prevX, prevY), new Vector2(x, y), width, color, saved);

                prevX = x;
                prevY = y;
            }
        }

        /// <summary>屏幕像素坐标（IMGUI，y 向下）下的一条线：旋转矩形（同 Trajectories.DrawScreenSegment）。</summary>
        private static void DrawScreenSegment(Vector2 a, Vector2 b, float width, Color color, Matrix4x4 saved)
        {
            Vector2 delta = b - a;
            float len = delta.magnitude;
            if (len < 0.5f) return;

            UGUI.matrix = saved;
            GUIUtility.RotateAroundPivot(WorldProject.ScreenAngle(a, b), a);
            UGUI.color = color;
            UGUI.DrawTexture(new Rect(a.x, a.y - width * 0.5f, len, width), GD.White, ScaleMode.StretchToFill, true);
        }
    }
}
