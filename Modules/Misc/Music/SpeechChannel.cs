using System;

namespace Live.Modules.Misc.Music
{
    /// <summary>歌词送进的通道当前处于哪种状态（UI 必须原样标出，不能静默降级）。</summary>
    internal enum SpeechStatus
    {
        /// <summary>走游戏自己的说话通道：角色气泡 + PlayerCamera 的屏幕字幕。</summary>
        Game,
        /// <summary>当前没有角色（主菜单 / 世界生成中）。</summary>
        NoBody,
        /// <summary>角色昏迷：Talker.Talk 的公开实现会直接 return，不会显示任何字。</summary>
        Unconscious,
        /// <summary>脑子受损（brainHealth &lt;= 50）或正在被 Mindwipe：Talk 同样会拒绝。</summary>
        BrainDamaged,
        /// <summary>世界生成中 / 剧情过场：Talker.Update 直接 return，文本不会显示。</summary>
        Cutscene,
        /// <summary>调用游戏接口时抛异常（已记一条日志）。</summary>
        Error,
        /// <summary>用户关掉了「让角色说歌词」：不调用 Talk，只由 HUD 字幕显示。</summary>
        VoiceDisabled
    }

    /// <summary>
    /// 歌词的「游戏语音/字幕通道」。
    ///
    /// 取证（AsmScan，Assembly-CSharp）：
    ///   · Body::talker 是 public 字段（Talker）；Talker::Talk(String, Limb, Boolean, Boolean)
    ///     与 Talk(List, Limb, Boolean, Boolean) 是 public 方法 —— 游戏里所有台词（Item 使用、
    ///     受伤、商人、剧情）都走它。
    ///   · Talk 把文本写进 Talker.text（world-space TextMeshPro），并由
    ///     PlayerCamera::LateUpdate -> PlayerCamera::HandleOnscreenCharacterTalkText 每帧把
    ///     Talker.text.text 复制到 PlayerCamera::charTalkText（public TextMeshProUGUI）——
    ///     也就是说这条通路同时产生「角色头顶气泡」和「屏幕下方字幕」，正是需求要的那条。
    ///   · 没有独立的 Subtitle/Speech 公开类型；find "Subtitle|Caption|SpeechBubble|ShowSubtitle"
    ///     在全部类型/字段/属性/方法上 TOTAL=0。Talker 就是唯一入口。
    ///
    /// 拒绝条件与 Talk 的 IL 一致（IL_006a..IL_00c9）：body 为空、!conscious、brainHealth &lt;= 50、
    /// mindWipe 非空时 Talk 直接 ret，文本不会出现。这里提前判定，好让 UI 明确显示「已降级为
    /// HUD 字幕」并给出原因，而不是发出去以后一片空白。
    /// </summary>
    internal sealed class SpeechChannel
    {
        private bool _errorLogged;
        private bool _lineActive;

        internal SpeechStatus Status { get; private set; } = SpeechStatus.NoBody;

        internal bool UsingFallback { get { return Status != SpeechStatus.Game; } }

        internal bool Speak(string text)
        {
            return Speak(text, true);
        }

        /// <summary>把一句歌词交给游戏说话通道；返回 false 表示这一句必须由调用方用 HUD 字幕兜底。</summary>
        internal bool Speak(string text, bool allowVoice)
        {
            if (string.IsNullOrEmpty(text)) return false;

            if (!allowVoice)
            {
                Status = SpeechStatus.VoiceDisabled;
                _lineActive = false;
                return false;
            }

            try
            {
                PlayerCamera camera = PlayerCamera.main;
                Body body = camera == null ? null : camera.body;
                if (body == null)
                {
                    Status = SpeechStatus.NoBody;
                    return false;
                }

                Talker talker = body.talker;
                if (talker == null)
                {
                    Status = SpeechStatus.NoBody;
                    return false;
                }

                if (!body.conscious)
                {
                    Status = SpeechStatus.Unconscious;
                    return false;
                }

                if (body.brainHealth <= 50f || body.mindWipe != null)
                {
                    Status = SpeechStatus.BrainDamaged;
                    return false;
                }

                // Talker.Update 开头就是这两条早退（WorldGeneration.world.generatingWorld / cutsceneActive），
                // 此时 Talk 能写 currentString，但一个字也不会显示。
                WorldGeneration world = WorldGeneration.world;
                if (world != null && (world.generatingWorld || world.cutsceneActive))
                {
                    Status = SpeechStatus.Cutscene;
                    return false;
                }

                // force=true：心情/创伤不拦歌词；resetTalkTimer=true：newTalkTime 归零，
                // 避免游戏在歌词第一句刚出现时插一句「我饿了」把字幕顶掉。
                talker.Talk(text, null, true, true);
                Status = SpeechStatus.Game;
                _lineActive = true;
                return true;
            }
            catch (Exception exception)
            {
                Status = SpeechStatus.Error;
                _lineActive = false;
                if (!_errorLogged)
                {
                    _errorLogged = true;
                    MiscLog.Once("SpeechChannel.Speak", exception);
                }
                return false;
            }
        }

        /// <summary>停止当前这句：Skip() 把 timeSinceTalked 推到 999，下一帧 Talker.Update 会清文本。</summary>
        internal void Silence()
        {
            if (!_lineActive) return;
            _lineActive = false;

            try
            {
                PlayerCamera camera = PlayerCamera.main;
                Body body = camera == null ? null : camera.body;
                Talker talker = body == null ? null : body.talker;
                if (talker == null) return;

                // Skip() 把 timeSinceTalked 推到 999；Talker.Update 下一次跑就会清空 text，
                // 不直接碰 Talker.text（TextMeshPro 程序集未引用，访问会 CS0012）。
                talker.Skip();
            }
            catch (Exception exception)
            {
                if (!_errorLogged)
                {
                    _errorLogged = true;
                    MiscLog.Once("SpeechChannel.Silence", exception);
                }
            }
        }

        /// <summary>UI 用的一句话说明（语言键由窗口解析）。</summary>
        internal string StatusKey()
        {
            switch (Status)
            {
                case SpeechStatus.Game: return "music_channel_game";
                case SpeechStatus.NoBody: return "music_channel_no_body";
                case SpeechStatus.Unconscious: return "music_channel_unconscious";
                case SpeechStatus.BrainDamaged: return "music_channel_brain";
                case SpeechStatus.Cutscene: return "music_channel_cutscene";
                case SpeechStatus.VoiceDisabled: return "music_channel_voice_off";
                default: return "music_channel_error";
            }
        }
    }
}
