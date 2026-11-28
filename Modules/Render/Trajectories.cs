using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using UnityEngine;
using GD = Live.GUI.Draw;
using UGUI = UnityEngine.GUI;

namespace Live.Modules.Render
{
    /// <summary>
    /// 投掷/射击轨迹预测线。
    ///
    /// 三档预测方式（全部与游戏自己的计算同源，AsmScan + 预制体证据见下）：
    ///   · 枪械：**不再**从玩家脚下朝鼠标画射线，而是复刻 GunScript::Fire 的真实弹道：
    ///       起点 = GunScript.barrel.transform.position（GunScript::Fire IL_017c-01a1：suicide 为假时 pos 取 barrel）；
    ///       方向 = (transform.right + transform.up * Random.Range(-1,1) * verticalSpread) * 符号
    ///              （IL_01a7-01e8，符号 = body.isRight ? 1 : -1，见 IL_0006-0019 的 ldloc.0）；
    ///              HandleVisuals IL_0d99-0e22 每帧把枪的 eulerAngles.z 指向 targetLookPos，所以
    ///              transform.right * 符号 就是玩家这一枪的真实朝向（×符号是因为左向时枪体不镜像）。
    ///       终点 = 沿该方向第一处 Ground 命中（TurretScript::Shoot IL_0302-0317：hit.layer == 6 时
    ///              DamageBlock 后 br IL_06c1 退出；Body/Limb/Descriptor 上的命中只扣血、不挡弹）。
    ///       霰弹枪：shotsPerFire 个弹丸各自独立取 Random.Range 的散布（IL_0176-022d 的 for 循环），
    ///              散布半角 = atan(verticalSpread)，于是画出以枪口为顶点的扇形（边线 + 弧 + 半透明填充）。
    ///              填充与描边**同源**：弧的顶点表只建一次（_fanRim：leftEdge 端点 → 弧上各点 → rightEdge 端点，
    ///              段数取偶数使正中间一点落在平分线上），描边照它连折线，填充按同一组顶点分横条栅格化
    ///              （每行左界取边线 x = t·x_edge/|y_edge|、右界取该行所在段的弦，且都取本行范围内最靠内的值），
    ///              所以填充恒在描边内部、弧与描边重合。旧实现用「origin→弦中点的旋转矩形」近似楔形，
    ///              矩形在枪口处有半个弦宽的横向外扩、远端两角还可能越出弧，故整段作废。
    ///       枪械档不画反弹：游戏子弹不反弹（Shoot 里没有任何反射代码），反弹只是旧版近似。
    ///   · 投掷物（手里拿着非枪械道具）：真实抛物线积分，初速直接取游戏自己的
    ///     Body::ThrowVelocity(Item, Single force) —— 它的 IL 是
    ///       dir = (targetLookPos - item.transform.position).normalized;
    ///       vec = dir * (actualJumpSpeed * 2.5f) * (1 + skills.STRFrom10() * 0.1f);
    ///       factor = Mathf.Clamp(Mathf.Lerp(force, item.totalWeight, 0.6f), 0.8f, 3f);
    ///       return vec / factor + body.rb.velocity;
    ///     力度参数与游戏自己的预览 PlayerCamera::HandleThrowLine 一致：Mathf.Clamp01(timeHeldThrow * 2f)。
    ///     重力用 Physics2D.gravity（HandleThrowLine 的 IL 同样是 v += Physics2D.gravity * Time.fixedDeltaTime），
    ///     积分顺序也是「先位移后加速」（HandleThrowLine: pos += vel*dt; vel += g*dt）。
    ///     ⇒ 不是「直线」也不是本模块自己编的力度，而是游戏真实的投掷弹道；按住投掷键越久弧线越远。
    ///   · 空手：沿鼠标方向的即时射线（沿用原实现）。
    ///
    /// 我的模拟 vs 游戏 ThrowVelocity 的差异点（逐条 AsmScan 核对，改完后只剩标了「近似」的项）：
    ///   1) 步长：旧代码写死 0.02s，游戏用 Time.fixedDeltaTime（随 timeScale 变）。已改为 Time.fixedDeltaTime。
    ///   2) 起点：游戏预览 HandleThrowLine 用 body.slots[body.handSlot].transform.position（背包槽锚点，比手心低），
    ///      而道具真实起飞点是 Body::ThrowItem → DropItem（保持世界坐标）后的 item.transform.position。
    ///      旧代码照抄预览锚点 ⇒ 弧线整体偏低；现在用 item.transform.position（与真实投掷同一位置）。
    ///   3) 初速：body.ThrowVelocity(item, Mathf.Clamp01(timeHeldThrow*2f)) —— 与 HandleThrowLine、HandleInput 同式，
    ///      力度的方向（targetLookPos）与归一化在游戏方法内部完成，「漏 rb.velocity / 漏归一化」都不成立：
    ///      ThrowVelocity 的 IL 末尾就是 return vec/factor + body.rb.velocity（IL_0089-0099）。
    ///   4) 重力常量：Item 掷出时没有任何代码写 rb.gravityScale / rb.drag（AsmScan: set_gravityScale 9 处全在
    ///      Body::FixedUpdate 等其它脚本，set_drag/set_linearDamping TOTAL=0）⇒ 默认 gravityScale=1、drag=0，
    ///      用 Physics2D.gravity 正确。
    ///   5) 碰撞层：游戏预览不做碰撞（它只画 throwRenderer.positionCount 段），反弹是本模块的近似预测，
    ///      所以这一档用 _throwMask（Ground/Wall/BlockGround/BuildingHit）而不是枪械档的 Ground。
    ///
    /// 每帧成本：全模块每帧的 Physics2D.Raycast 总数受 RayBudgetPerFrame（默认 240）约束 —— 投掷档在这个预算内
    ///   打射线并画折线（改前是「最多 MaxSteps=800 步就最多 800 条」），预算见底就少画几段而不是拖慢帧；
    ///   枪械档 1 次 Raycast + 一条线
    ///   （霰弹多 2 条边线 + steps 段弧，填充是同一组顶点分 ≤360 个横条、上下各一条，屏幕上外的条直接跳过）。
    /// </summary>
    public sealed class Trajectories : ModuleBase
    {
        private const int MaxBounces = 4;
        private const float StartOffset = 0.35f;
        private const float Epsilon = 0.01f;
        // 步长跟游戏一致（PlayerCamera::HandleThrowLine 用 Time.fixedDeltaTime）；写死 0.02 时
        // timeScale 一变（超快速 / 慢动作）我们的弧线就和游戏预览错开。
        private const float MinStep = 1e-4f;
        private const float MaxStep = 0.05f;
        private const int MaxSteps = 800;

        /// <summary>
        /// 每帧射线预算（默认 240）：本模块每帧 Physics2D.Raycast 的总条数上限。
        /// 改前投掷档的循环条件是 MaxSteps=800 步，即最坏一帧 800 条射线；现在弧线积分最多吃满 240 条，
        /// 枪械档 1 条、空手档 ≤ MaxBounces 条，所以单帧最坏射线数从 800 降到 240。
        /// 拿不到预算的调用点就地少画几段（弧线停在当前点），绝不为了画满而把这一帧拖长；
        /// 层掩码、步长、反弹逻辑都不动。每帧在 OnUpdate 开头重置（见 OnUpdate 注释）。
        /// </summary>
        private const int RayBudgetPerFrame = 240;
        private const float BounceDamping = 0.55f;
        private const float PointSpacing = 0.12f;

        /// <summary>扇形填充的不透明度：边线与弧用设定色，内部填充用同色压暗，避免糊住画面。</summary>
        private const float FanFillAlpha = 0.22f;

        private readonly ColorSetting _color;
        private readonly ColorSetting _spreadColor;
        private readonly SliderSetting _length;
        private readonly BoolSetting _bounce;
        private readonly SliderSetting _segments;
        private readonly BoolSetting _impact;
        private readonly SliderSetting _width;

        /// <summary>扇形描边的一段：散射扇形单独一张表；填充不用它，走 _fanRim 的顶点表。</summary>
        private struct FanSeg
        {
            public Vector2 A;
            public Vector2 B;
        }

        private readonly List<Vector2> _points = new List<Vector2>();
        private readonly List<FanSeg> _fan = new List<FanSeg>();

        /// <summary>扇形填充的轮廓点（世界坐标）：_fanOrigin + 弧上从 −half 到 +half 的全部顶点，与描边同一组点。</summary>
        private readonly List<Vector2> _fanRim = new List<Vector2>();
        private Vector2 _fanOrigin;
        private bool _drawingThrow;
        private UnityEngine.LineRenderer _suppressedLine;
        private readonly List<Vector2> _impacts = new List<Vector2>();
        private int _mask;
        private int _throwMask;
        private int _stopMask;

        /// <summary>本帧还剩多少条射线（每帧 OnUpdate 开头重置为 RayBudgetPerFrame）。</summary>
        private int _raysLeft = RayBudgetPerFrame;

        /// <summary>每个弹种只打一条弹道取证日志（枪口来源 / 弹丸数 / 散布半角）。</summary>
        private static readonly HashSet<string> LoggedOnce = new HashSet<string>();

        public Trajectories()
        {
            _color = Add(new ColorSetting("color", L.T("线条颜色", "Line color"), Theme.Hex("#00D9FF")));
            _spreadColor = Add(new ColorSetting("spreadColor", L.T("散射范围颜色", "Spread fan color"), Theme.Hex("#FFB020")));
            _length = Add(new SliderSetting("length", L.T("最大射程", "Max range"), 40.0, 5.0, 120.0, 0, " m"));
            _bounce = Add(new BoolSetting("bounce", L.T("考虑反弹（投掷物）", "Consider bounces (throwables)"), true));
            _segments = Add(new SliderSetting("segments", L.T("反弹段数", "Bounce segments"), 2.0, 1.0, MaxBounces, 0));
            _impact = Add(new BoolSetting("impact", L.T("落点标记", "Impact marker"), true));
            _width = Add(new SliderSetting("width", L.T("线宽", "Line width"), 2.0, 1.0, 6.0, 0, "px"));

            _segments.Visible = () => _bounce.Value;
        }

        public override string Name => "Trajectories";

        public override string DisplayName => L.T("轨迹预测", "Trajectories");

        public override string Description => L.T(
            "持枪时按游戏真实枪口与朝向画弹道（霰弹枪额外画散射扇形）；手持投掷物时按游戏真实初速与重力画抛物线，标出落点，可选 1–4 段反弹。",
            "With a gun, draws the game's real muzzle-to-impact line (shotguns also get the spread fan); holding a throwable draws the game's real throw arc from its own launch velocity and gravity, with an impact marker and optional 1-4 bounce segments.");

        public override ModuleCategory Category => ModuleCategory.Render;

        public override void OnDisable()
        {
            _points.Clear();
            _fan.Clear();
            _fanRim.Clear();
            _impacts.Clear();
            _drawingThrow = false;
            RestoreGameThrowLine();
        }

        public override void OnUpdate()
        {
            // 每帧起点重置预算：Rebuild（射线全部由它发出）只在 OnUpdate 里跑，OnGui 只绘制、不打射线，故不在那里重置。
            _raysLeft = RayBudgetPerFrame;

            try { Rebuild(); }
            catch (Exception e) { RenderLog.Once("Trajectories.Update", e); }
        }

        private void Rebuild()
        {
            _points.Clear();
            _fan.Clear();
            _fanRim.Clear();
            _impacts.Clear();

            if (_mask == 0) _mask = LayerMask.GetMask("Ground", "Wall");
            // 掷出的道具会和 Body::Attack 用的那几层相撞（AsmScan 里 Body::Attack 的 LayerMask 字符串取证）。
            if (_throwMask == 0) _throwMask = LayerMask.GetMask("Ground", "Wall", "BlockGround", "BuildingHit");
            // 枪械弹道的终止层：TurretScript::Shoot IL_030c 的 ldc.i4.6（Ground）是唯一会 break 的分支。
            if (_stopMask == 0) _stopMask = LayerMask.GetMask("Ground");

            Camera cam = Camera.main;
            if (cam == null) return;

            Body player = EntityCache.PlayerBody;
            if (player == null) return;

            Item item = HeldItem(player);
            if (item != null)
            {
                GunScript gun = item.GetComponent<GunScript>();
                if (gun != null)
                {
                    _drawingThrow = false;
                    BuildGunLine(gun, player);
                    return;
                }

                if (BuildThrowArc(player, item))
                {
                    _drawingThrow = true;
                    return;
                }
            }

            _drawingThrow = false;
            BuildAimRay(cam, player);
        }

        /// <summary>手里拿的东西（有 Item 才算）；枪械与可投掷道具都在这里分流。</summary>
        private static Item HeldItem(Body body)
        {
            try
            {
                InventorySlot[] slots = body.slots;
                int hand = body.handSlot;
                if (slots == null || hand < 0 || hand >= slots.Length) return null;
                if (slots[hand] == null) return null;
                return body.GetItem(hand);
            }
            catch (Exception e)
            {
                RenderLog.Once("Trajectories.Held", e);
                return null;
            }
        }

        /// <summary>
        /// 枪械弹道：复刻 GunScript::Fire 的 pos / dir / 散布，不再自造一条「从脚下朝鼠标」的射线。
        /// 证据（GunScript::Fire）：
        ///   · IL_017c-01a1  pos = suicide ? body.transform.position : barrel.transform.position
        ///   · IL_01a7-01e8  dir = (transform.right + transform.up * Random.Range(-1,1) * verticalSpread) * 符号
        ///   · IL_0176-022d  for (i = 0; i < shotsPerFire; i++) 每颗弹丸各取一次随机散布
        /// </summary>
        private void BuildGunLine(GunScript gun, Body body)
        {
            if (gun == null) return;

            Transform barrel = gun.barrel;
            Vector2 origin = barrel != null ? (Vector2)barrel.transform.position : (Vector2)gun.transform.position;

            // 符号与 GunScript::Fire IL_0006-0019 一致：body.isRight 为假时整条向量取反（左向时枪体不镜像，
            // HandleVisuals 用 set_eulerAngles 把枪指向 targetLookPos，右向量恒为 +x 一侧）。
            float sign = body != null && !body.isRight ? -1f : 1f;
            Vector2 right = gun.transform.right;
            Vector2 up = gun.transform.up;
            Vector2 dir = right * sign;
            if (dir.sqrMagnitude < 1e-6f) return;
            dir.Normalize();

            float spread = Mathf.Max(0f, gun.verticalSpread);
            int pellets = Mathf.Max(1, gun.shotsPerFire);

            float reach = TraceGun(origin, dir, out bool hitGround);
            Vector2 end = origin + dir * reach;

            _points.Add(origin);
            _points.Add(end);
            if (hitGround && _impact.Value) _impacts.Add(end);

            // 散射扇形：多弹丸（霰弹枪）或弹种就是 Shotgun 时画。半角 = atan(verticalSpread)，
            // 与 IL_01bd-01d3 的 up * Random.Range(-1,1) * verticalSpread 严格等价。
            bool shotgun = gun.ammoType == GunScript.AmmoType.Shotgun;
            if ((pellets > 1 || shotgun) && spread > 0.0001f)
            {
                float half = Mathf.Atan(spread);
                // 两条边线直接用游戏原式（IL_01a7-01d3）：(right ± up * verticalSpread) * 符号 —— 即 rand = ∓1 的两颗弹丸。
                // normalize((1, ±s)) 的极角正好是 ±atan(s)，所以边线与下面的弧严格同角。
                Vector2 leftEdge = (right - up * spread) * sign;
                Vector2 rightEdge = (right + up * spread) * sign;
                leftEdge.Normalize();
                rightEdge.Normalize();

                // 段数取偶数 ⇒ 正中间必有一个弧顶点正好落在角平分线 dir 上（填充的行以它为对称轴）。
                float degrees = half * Mathf.Rad2Deg;
                int steps = Mathf.Clamp(Mathf.RoundToInt(degrees / 3f), 4, 24);
                if ((steps & 1) != 0) steps++;

                // 弧与填充共用这一组顶点：同一半径 reach、同一角域 [−half, +half]、同一段数 steps。
                _fanOrigin = origin;
                _fanRim.Clear();
                Vector2 prev = origin + leftEdge * reach;
                _fanRim.Add(prev);
                _fan.Add(new FanSeg { A = origin, B = prev });                                     // 左边线
                for (int i = 1; i < steps; i++)
                {
                    Vector2 p = origin + Rotate(dir, -half + 2f * half * i / steps) * reach;
                    _fanRim.Add(p);
                    _fan.Add(new FanSeg { A = prev, B = p });                                      // 弧线（第 i 段）
                    prev = p;
                }
                Vector2 last = origin + rightEdge * reach;
                _fanRim.Add(last);
                _fan.Add(new FanSeg { A = prev, B = last });                                       // 弧线最后一段 = 右边线端点
                _fan.Add(new FanSeg { A = origin, B = last });                                     // 右边线
            }

            NoteGun(gun, barrel != null, pellets, spread);
        }

        /// <summary>
        /// 真实弹道终点：沿真实方向的第一处 Ground 命中。
        /// TurretScript::Shoot IL_0302-0317 只在 hit.collider.gameObject.layer == 6（Ground）时
        /// 结束循环（br IL_06c1）；Body(9)/Limb(8)/Descriptor(10) 上的命中只扣血，不挡弹。
        /// </summary>
        private float TraceGun(Vector2 origin, Vector2 dir, out bool hitGround)
        {
            hitGround = false;
            float max = _length.ValueF;
            if (_stopMask == 0) return max;

            // 预算见底就按「没打中」画满射程（枪械档每帧只 1 条，预算在 OnUpdate 刚重置，实际走不到这里）。
            if (!TakeRay()) return max;

            RaycastHit2D hit = Physics2D.Raycast(origin, dir, max, _stopMask);
            if (hit.collider == null) return max;

            hitGround = true;
            return Mathf.Max(hit.distance, Epsilon);
        }

        /// <summary>取一条射线预算；返回 false 表示这一帧的射线已经用完，调用点应少画一段而不是继续打射线。</summary>
        private bool TakeRay()
        {
            if (_raysLeft <= 0) return false;
            _raysLeft--;
            return true;
        }

        private static Vector2 Rotate(Vector2 v, float radians)
        {
            float c = Mathf.Cos(radians);
            float s = Mathf.Sin(radians);
            return new Vector2(v.x * c - v.y * s, v.x * s + v.y * c);
        }

        /// <summary>每弹种一条取证日志：枪口来自 barrel、弹丸数、散布半角 —— 也是「扇形对不对」的核对依据。</summary>
        private static void NoteGun(GunScript gun, bool hasBarrel, int pellets, float spread)
        {
            string key = "gun" + gun.ammoType;
            if (!LoggedOnce.Add(key)) return;
            LivePlugin.Log?.LogInfo("[Render] Trajectories: ammo=" + gun.ammoType +
                                    " muzzle=" + (hasBarrel ? "barrel" : "gun root (barrel 未赋值)") +
                                    " pellets=" + pellets +
                                    " spread=" + spread.ToString("0.###") +
                                    " half=" + (Mathf.Atan(spread) * Mathf.Rad2Deg).ToString("0.0") + "°");
        }

        /// <summary>用游戏自己的 ThrowVelocity + Physics2D.gravity 积分出真实抛物线；失败返回 false 交给射线档。</summary>
        private bool BuildThrowArc(Body body, Item item)
        {
            PlayerCamera camera = PlayerCamera.main;
            if (camera == null) return false;

            InventorySlot slot = body.slots[body.handSlot];
            if (slot == null) return false;

            float force = Mathf.Clamp01(camera.timeHeldThrow * 2f);
            Vector2 velocity = body.ThrowVelocity(item, force);
            if (velocity.sqrMagnitude < 1e-6f) return false;

            // 真实起飞点：Body::ThrowItem 里 DropItem 保持世界坐标，紧接着写 item.rb.velocity = ThrowVelocity(...)。
            // 游戏预览 HandleThrowLine 用的 slots[hand].transform 是背包槽锚点（在手心之下），照抄会整体偏低。
            Vector2 position = item.transform != null ? (Vector2)item.transform.position : (Vector2)slot.transform.position;
            _points.Add(position);

            float maxDistance = _length.ValueF;
            float travelled = 0f;
            int bounces = _bounce.Value ? Mathf.Clamp(Mathf.RoundToInt(_segments.ValueF), 1, MaxBounces) : 0;
            Vector2 lastPoint = position;

            float dt = Mathf.Clamp(Time.fixedDeltaTime, MinStep, MaxStep);

            for (int step = 0; step < MaxSteps && travelled < maxDistance; step++)
            {
                Vector2 next = position + velocity * dt;
                velocity += Physics2D.gravity * dt;

                Vector2 delta = next - position;
                float distance = delta.magnitude;
                if (distance < 1e-5f) break;

                // 预算见底：这条弧画到当前点为止（少画几段），物理层与步长不变。
                if (!TakeRay()) break;

                RaycastHit2D hit = Physics2D.Raycast(position, delta / distance, distance, _throwMask != 0 ? _throwMask : _mask);
                if (hit.collider == null)
                {
                    position = next;
                    travelled += distance;
                    if ((position - lastPoint).sqrMagnitude >= PointSpacing * PointSpacing)
                    {
                        _points.Add(position);
                        lastPoint = position;
                    }
                    continue;
                }

                _points.Add(hit.point);
                _impacts.Add(hit.point);
                travelled += hit.distance;

                if (bounces <= 0 || travelled >= maxDistance) return true;

                velocity = Vector2.Reflect(velocity, hit.normal) * BounceDamping;
                if (velocity.sqrMagnitude < 0.01f) return true;

                bounces--;
                position = hit.point + velocity.normalized * Epsilon;
                _points.Add(position);
                lastPoint = position;
            }

            _points.Add(position);
            return true;
        }

        /// <summary>空手：沿鼠标方向的即时射线，沿用原实现。</summary>
        private void BuildAimRay(Camera cam, Body player)
        {
            Vector3 mouse = Input.mousePosition;
            Vector3 world = cam.ScreenToWorldPoint(new Vector3(mouse.x, mouse.y, -cam.transform.position.z));

            Vector2 origin = player.transform.position;
            Vector2 dir = new Vector2(world.x, world.y) - origin;
            if (dir.sqrMagnitude < 1e-4f) return;
            dir.Normalize();

            float remaining = _length.ValueF;
            Vector2 start = origin + dir * StartOffset;

            if (!_bounce.Value)
            {
                _points.Add(start);
                _points.Add(start + dir * Mathf.Max(0f, remaining - StartOffset));
                return;
            }

            int segments = Mathf.Clamp(Mathf.RoundToInt(_segments.ValueF), 1, MaxBounces);
            for (int i = 0; i < segments && remaining > Epsilon; i++)
            {
                _points.Add(start);

                if (!TakeRay()) break;

                RaycastHit2D hit = Physics2D.Raycast(start, dir, remaining, _mask);
                if (hit.collider == null)
                {
                    _points.Add(start + dir * remaining);
                    return;
                }

                _points.Add(hit.point);
                remaining -= hit.distance;
                if (remaining <= Epsilon) return;

                dir = Vector2.Reflect(dir, hit.normal);
                start = hit.point + dir * Epsilon;
            }
        }

        public override void OnGui()
        {
            // 我们画的是游戏自己的真实投掷弧线，两边同时画会出现两条重叠的线。
            // OnGUI 在 Update 之后、相机渲染之前，这里关掉游戏的 LineRenderer 才会生效（游戏每帧在 HandleThrowLine 里自己置位）。
            try { SuppressGameThrowLine(); }
            catch (Exception e) { RenderLog.Once("Trajectories.Suppress", e); }

            try { RenderLines(); }
            catch (Exception e) { RenderLog.Once("Trajectories.Gui", e); }
        }

        /// <summary>画自己的投掷弧线时压掉游戏自带的预览线；不画的时候立刻放回去。</summary>
        private void SuppressGameThrowLine()
        {
            PlayerCamera camera = PlayerCamera.main;
            UnityEngine.LineRenderer line = camera != null ? camera.throwRenderer : null;
            if (line == null) return;

            if (_drawingThrow)
            {
                _suppressedLine = line;
                if (line.enabled) line.enabled = false;
                return;
            }

            RestoreGameThrowLine();
        }

        private void RestoreGameThrowLine()
        {
            UnityEngine.LineRenderer line = _suppressedLine;
            _suppressedLine = null;
            if (line != null && !line.enabled) line.enabled = true;
        }

        private void RenderLines()
        {
            Camera cam = Camera.main;
            if (cam == null) return;

            float width = Mathf.Max(1f, _width.ValueF * Theme.Scale);
            Color color = _color.Value;
            Color spread = _spreadColor.Value;

            Matrix4x4 saved = UGUI.matrix;
            try
            {
                // 先把散射扇形铺在底下，弹道线压在上面。填充先铺（它只在自己的扇形内部），
                // 描边后画，所以弧线/边线永远压在填充之上，不会出现「填充盖住描边」的假缝。
                if (_fanRim.Count >= 3)
                {
                    Color fill = spread;
                    fill.a = Mathf.Clamp01(spread.a * FanFillAlpha);
                    FillFan(cam, _fanOrigin, _fanRim, fill, saved);
                }

                for (int i = 0; i < _fan.Count; i++)
                {
                    FanSeg seg = _fan[i];
                    DrawSegment(cam, seg.A, seg.B, width, spread, saved);
                }

                for (int i = 0; i + 1 < _points.Count; i++)
                    DrawSegment(cam, _points[i], _points[i + 1], width, color, saved);

                if (_impact.Value && _impacts.Count > 0)
                {
                    float radius = Mathf.Max(5f, 7f * Theme.Scale);
                    for (int i = 0; i < _impacts.Count; i++) DrawRing(cam, _impacts[i], radius, color, saved);
                }
            }
            finally
            {
                UGUI.matrix = saved;
                UGUI.color = Color.white;
            }
        }

        /// <summary>
        /// 扇形填充：把 _fanRim 围成的圆扇形按横条栅格化（IMGUI 只有矩形，三角形/楔形只能自己扫）。
        ///
        /// 坐标系：u = 平分线方向（O→左右端点连线的中点），v ⊥ u，行 = 直线 v = ±t。
        /// 对 |y| = t 这一行，扇形内的 x 区间是「边线 x_edge(t) = t·s」到「弧 x_rim(t) = R·cos(φ)」：
        ///   · s = x_end/|y_end| 用真实端点（leftEdge 端点）在屏幕上量出来，所以左界就是两条描边边线本身；
        ///   · 右界查弧顶点表（t 单调递增）里的相邻两点线性插值，得到的就是描边折线在该行的位置。
        /// 每行取 tLo..tHi 区间，左界用 tHi·s、右界用 x_rim(tHi) —— 两边界都取该区间内**最靠内**的值，
        /// 因此条带恒在「边线 + 弦」围成的扇形内部：填充不会越过描边的弧，也不会越过两条边线。
        /// 行高 = 1px；扇形大到 >360 行时才加粗（此时最大偏差就是行高本身，仍是向内偏差）。
        /// 段数/半径沿用 _fanRim：弧与填充是同一组顶点，没有第二套几何。
        /// </summary>
        private static void FillFan(Camera cam, Vector2 origin, List<Vector2> rim, Color color, Matrix4x4 saved)
        {
            int n = rim.Count;
            if (n < 3) return;

            // 改前：扇形原点 + 两个端点各自 WorldToScreenPoint，任一点 z<=0 整块填充放弃 —— 即 TryProject + TryProjectPair。
            if (!WorldProject.TryProject(cam, origin, out Vector2 o)) return;
            if (!WorldProject.TryProjectPair(cam, rim[0], rim[n - 1], out Vector2 a, out Vector2 b)) return;

            Vector2 axis = (a + b) * 0.5f - o;
            if (axis.sqrMagnitude < 1f) return;

            Vector2 u = axis.normalized;
            Vector2 v = new Vector2(-u.y, u.x);

            // 把顶点表折成「|y| 单调递增」的半张表：正中间的顶点落在平分线上（steps 为偶数保证这一点）。
            int m = (n - 1) / 2;
            float[] ts = new float[m + 1];
            float[] xs = new float[m + 1];
            float prevT = 0f;
            for (int j = 0; j <= m; j++)
            {
                if (!WorldProject.TryProject(cam, rim[m - j], out Vector2 s)) return;
                Vector2 d = s - o;
                float t = Mathf.Abs(Vector2.Dot(d, v));
                if (t < prevT) t = prevT;   // 浮点噪声不许破坏单调性（插值需要它）
                prevT = t;
                ts[j] = t;
                xs[j] = Vector2.Dot(d, u);
            }
            if (ts[m] < 1f || xs[0] < 2f) return;   // 屏幕上是退化扇形（比一个像素还细 / 枪口贴脸）：不填

            float slope = xs[m] / ts[m];            // 边线斜率 x/|y|：索引 m 就是描边边线的端点
            float h = ts[m];
            float pitch = Mathf.Max(1f, h / 360f);

            float top = Screen.height;
            float right = Screen.width;
            for (float tLo = 0f; tLo < h; tLo += pitch)
            {
                float tHi = Mathf.Min(h, tLo + pitch);
                float tMid = (tLo + tHi) * 0.5f;
                float x0 = tHi * slope;                                  // 左界：边线（取区间内最靠内）
                float x1 = RimX(ts, xs, m, tHi);                         // 右界：弧折线（同上）
                if (x1 - x0 < 0.5f) continue;

                Vector2 mid = o + u * ((x0 + x1) * 0.5f);
                Vector2 halfSpan = u * ((x1 - x0) * 0.5f);
                for (int side = -1; side <= 1; side += 2)
                {
                    Vector2 c = mid + v * (side * tMid);
                    // 屏幕外的条带直接跳过（长射程时扇形大半在视野外，这一步省掉大量绘制）。
                    float ex = Mathf.Abs(halfSpan.x) + pitch;
                    float ey = Mathf.Abs(halfSpan.y) + pitch;
                    if (c.x + ex < 0f || c.x - ex > right || c.y + ey < 0f || c.y - ey > top) continue;
                    DrawScreenSegment(c - halfSpan, c + halfSpan, pitch, color, saved);
                }
            }
        }

        /// <summary>弧折线在 |y| = t 处的 x（ts 单调递增，线性插值即弦）。</summary>
        private static float RimX(float[] ts, float[] xs, int m, float t)
        {
            if (t <= ts[0]) return xs[0];
            for (int i = 1; i <= m; i++)
            {
                if (ts[i] < t) continue;
                float span = ts[i] - ts[i - 1];
                return span > 1e-3f ? Mathf.Lerp(xs[i - 1], xs[i], (t - ts[i - 1]) / span) : xs[i];
            }
            return xs[m];
        }

        private static void DrawSegment(Camera cam, Vector2 from, Vector2 to, float width, Color color, Matrix4x4 saved)
        {
            // 改前：两个投影 + 「任一点 z<=0 整段不画」+ 各自 y 翻转 —— 即 WorldProject.TryProjectPair。
            if (!WorldProject.TryProjectPair(cam, from, to, out Vector2 a, out Vector2 b)) return;
            DrawScreenSegment(a, b, width, color, saved);
        }

        /// <summary>屏幕像素坐标（IMGUI，y 向下）下的一条线：旋转矩形。</summary>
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

        /// <summary>落点圆圈：用 16 段旋转四边形拼出来，不引入新纹理。</summary>
        private static void DrawRing(Camera cam, Vector2 world, float radius, Color color, Matrix4x4 saved)
        {
            if (!WorldProject.TryProject(cam, world, out Vector2 center)) return;
            float thickness = Mathf.Max(1f, radius * 0.3f);
            const int sides = 16;

            UGUI.color = color;
            for (int i = 0; i < sides; i++)
            {
                float a0 = i * Mathf.PI * 2f / sides;
                float a1 = (i + 1) * Mathf.PI * 2f / sides;
                Vector2 p0 = center + new Vector2(Mathf.Cos(a0), Mathf.Sin(a0)) * radius;
                Vector2 p1 = center + new Vector2(Mathf.Cos(a1), Mathf.Sin(a1)) * radius;
                Vector2 delta = p1 - p0;
                float len = delta.magnitude;
                if (len < 0.5f) continue;

                UGUI.matrix = saved;
                GUIUtility.RotateAroundPivot(WorldProject.ScreenAngle(p0, p1), p0);
                UGUI.color = color;
                UGUI.DrawTexture(new Rect(p0.x, p0.y - thickness * 0.5f, len, thickness), GD.White, ScaleMode.StretchToFill, true);
            }
        }
    }
}
