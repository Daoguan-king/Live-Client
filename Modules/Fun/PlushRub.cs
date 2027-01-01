using System;
using System.Collections.Generic;
using Live.Core;
using Live.Modules.Player;
using UnityEngine;

namespace Live.Modules.Fun
{
    /// <summary>
    /// 揉搓玩偶（好玩分类）：玩家随身物品里有玩偶（item id "plushie"）时，按可调间隔自动使用一次。
    ///
    /// 游戏事实（AsmScan 核对当前 Assembly-CSharp.dll）：
    ///   · Item::SetupItems 注册 "plushie"：usable = true、destroyAtZeroCondition = true，
    ///     useAction = Item/&lt;&gt;c::&lt;SetupItems&gt;b__44_164：item.GetComponent&lt;PlushScript&gt;().Squeak()；
    ///   · Body::UseItem(Item) 的 IL：if (item.Stats.usable) item.Stats.useAction.Invoke(this, item)；
    ///   · PlushScript::Squeak() 是 public，内部 Sound.Play(selectedSound, transform.position, ...)，
    ///     OnCollisionEnter2D 也走它；useAction 不写 item.condition，所以揉玩偶不会掉耐久。
    ///   · Body::FindByIdThorough 内部就是遍历 Body::GetAllItemsThorough()（同名 id 取第一个），
    ///     这里只取一次清单自己筛「id == plushie 且 condition &gt; 0」，同时覆盖槽位、穿着物与容器内容，
    ///     也避免清单被重复分配。
    ///
    /// 计时用 Time.time（受 timeScale 影响）：游戏暂停时不响。每次到间隔只揉一下；
    /// 玩家身体为空/已死亡/未就绪或身上没有玩偶时静默跳过，不写日志（异常才按 key 记一次）。
    /// </summary>
    public sealed class PlushRub : ModuleBase
    {
        private const string PlushieId = "plushie";

        private static readonly ModuleLog Log = new ModuleLog("[Fun]");

        private readonly SliderSetting _interval;

        private float _nextRub;

        public PlushRub()
        {
            _interval = Add(new SliderSetting("interval", L.K("plush_rub_interval"),
                2.0, 0.5, 30.0, 1, "s"));
        }

        public override string Name => "PlushRub";

        public override string DisplayName => L.K("plush_rub");

        public override string Description => L.K("tooltip_plush_rub");

        public override ModuleCategory Category => ModuleCategory.Fun;

        public override void OnEnable()
        {
            // 开启后先等一个间隔再响，避免刚点开关就立刻出声。
            _nextRub = Time.time + _interval.ValueF;
        }

        public override void OnUpdate()
        {
            float interval = _interval.ValueF;
            float now = Time.time;

            // 间隔被调短时不必等旧的长间隔走完：下一次不晚于「当前 + 新间隔」。
            if (_nextRub > now + interval) _nextRub = now + interval;
            if (now < _nextRub) return;
            _nextRub = now + interval;

            Body body = PlayerUtil.PlayerBody;
            if (body == null || !body.alive) return;

            Item item = FindPlushie(body);
            if (item == null) return;

            try
            {
                // 走游戏自己的 Body.UseItem → ItemInfo.useAction → PlushScript.Squeak()，
                // 吱吱声、音量和位置全由游戏播放；模块自己不造音效、不碰 durability。
                body.UseItem(item);
            }
            catch (Exception e)
            {
                Log.Once("PlushRub.UseItem", e);
            }
        }

        /// <summary>随身物品里找第一个「玩偶且 condition &gt; 0」；没有/清单为空返回 null（安静跳过）。</summary>
        private static Item FindPlushie(Body body)
        {
            try
            {
                List<Item> items = body.GetAllItemsThorough();
                if (items == null) return null;

                for (int i = 0; i < items.Count; i++)
                {
                    Item item = items[i];
                    if (item == null) continue;
                    if (!string.Equals(item.id, PlushieId, StringComparison.Ordinal)) continue;
                    if (item.condition <= 0f) continue;
                    return item;
                }
            }
            catch (Exception e)
            {
                Log.Once("PlushRub.FindPlushie", e);
            }
            return null;
        }
    }
}
