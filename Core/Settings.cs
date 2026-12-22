using System;
using System.Globalization;
using UnityEngine;

namespace Live.Core
{
    /// <summary>
    /// 设置项基类：只保存数据并自带序列化，渲染由 GUI 层负责（GUI/SettingsPopup.cs）。
    /// </summary>
    public abstract class Setting
    {
        public string Key { get; }
        public string Label { get; set; }

        /// <summary>
        /// 调试项标记（默认 false）：为 true 的设置不进入模块普通设置弹层，
        /// 只在「模块调试」窗口（ModuleDebugWindow）里显示。由 ModuleManager 在注册模块时按 key 标定。
        /// </summary>
        public bool IsDebug { get; set; }

        /// <summary>
        /// 调试项可见性的总开关（默认 false）：只有「模块调试」窗口测量/绘制期间临时置 true
        /// （try/finally 还原），因此普通设置弹层永远看不到 IsDebug 的项。
        /// 它只影响可见性，不参与任何配置读写。
        /// </summary>
        public static bool IncludeDebug { get; internal set; }

        /// <summary>
        /// 可见性回调（默认 null = 恒可见）。由 GUI 设置面板在每次测量与绘制时求值：
        /// 返回 false 的项不占行高、不绘制、不参与命中判定（因此也点不到），但值照旧保存。
        /// </summary>
        public Func<bool> Visible { get; set; }

        /// <summary>可见性求值：调试项仅在 IncludeDebug 打开时可见；其余没有回调 = 恒可见，否则实时调用回调。</summary>
        public bool IsVisible()
        {
            if (IsDebug && !IncludeDebug) return false;
            return Visible == null || Visible();
        }

        /// <summary>
        /// 依赖声明（模块构造函数里 Add(...) 之后调用）：父开关为 false 时本项隐藏。
        /// 沿父链求值——父项自己被隐藏时，本项一并隐藏，所以子项只需声明直接父项。
        /// </summary>
        public void DependsOn(BoolSetting parent)
        {
            if (parent == null) return;
            Visible = () => parent.Value && parent.IsVisible();
        }

        /// <summary>GUI 修改值后触发，用于自动保存。</summary>
        public event Action Changed;

        /// <summary>false = 不参与配置读写（动作按钮这类"没有值"的设置项）。</summary>
        public virtual bool Persistent => true;

        protected Setting(string key, string label)
        {
            Key = key;
            Label = label;
        }

        protected void NotifyChanged() => Changed?.Invoke();

        public abstract string Serialize();
        public abstract void Deserialize(string raw);

        public override string ToString() => Key;
    }

    public sealed class BoolSetting : Setting
    {
        private bool _value;
        public bool Value
        {
            get => _value;
            set
            {
                if (_value == value) return;
                _value = value;
                NotifyChanged();
            }
        }

        public BoolSetting(string key, string label, bool value = false) : base(key, label) => _value = value;

        public override string Serialize() => _value ? "1" : "0";
        public override void Deserialize(string raw) => _value = IsTrue(raw);

        /// <summary>布尔配置文本的唯一解析规则（"1" 或 "true"，大小写不敏感）；其它一律视为 false。</summary>
        internal static bool IsTrue(string raw)
            => raw == "1" || (raw != null && raw.Equals("true", StringComparison.OrdinalIgnoreCase));
    }

    public sealed class SliderSetting : Setting
    {
        private double _value;

        public double Min { get; }
        public double Max { get; }
        public int Decimals { get; }
        public string Suffix { get; }

        public double Value
        {
            get => _value;
            set
            {
                double v = Math.Round(Math.Min(Max, Math.Max(Min, value)), Decimals);
                if (Math.Abs(_value - v) < 1e-9) return;
                _value = v;
                NotifyChanged();
            }
        }

        public float ValueF => (float)_value;

        public SliderSetting(string key, string label, double value, double min, double max,
            int decimals = 1, string suffix = "") : base(key, label)
        {
            Min = min;
            Max = max;
            Decimals = decimals;
            Suffix = suffix;
            _value = Math.Round(Math.Min(max, Math.Max(min, value)), decimals);
        }

        public string DisplayValue => _value.ToString("F" + Decimals, CultureInfo.InvariantCulture) + Suffix;

        /// <summary>手动输入的起始文本：裸数字（不带后缀），点开即全选，直接打字即可替换。</summary>
        public string EditText => _value.ToString("F" + Decimals, CultureInfo.InvariantCulture);

        /// <summary>
        /// 把输入框文本写回值：忽略首尾空白与可选后缀；非数字返回 false（保持原值），
        /// 越界由 Value 的 setter 钳到 [Min, Max] 并按 Decimals 取整。
        /// </summary>
        public bool SetFromText(string raw)
        {
            string text = raw == null ? string.Empty : raw.Trim();
            if (!string.IsNullOrEmpty(Suffix) && text.EndsWith(Suffix, StringComparison.Ordinal))
                text = text.Substring(0, text.Length - Suffix.Length).Trim();
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                return false;
            Value = v;
            return true;
        }

        public override string Serialize() => _value.ToString("R", CultureInfo.InvariantCulture);
        public override void Deserialize(string raw)
        {
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                _value = Math.Min(Max, Math.Max(Min, v));
        }
    }

    public sealed class EnumSetting : Setting
    {
        private int _index;

        public string[] Options { get; private set; }

        /// <summary>
        /// 运行时替换选项（例如先选物品分类、再按分类重建物品列表）。
        /// index &lt; 0 时尽量保留当前序号，越界自动收敛。
        /// </summary>
        public void SetOptions(string[] options, int index = -1)
        {
            Options = options == null || options.Length == 0 ? new[] { "" } : options;
            int i = index >= 0 ? index : _index;
            _index = Math.Max(0, Math.Min(Options.Length - 1, i));
            NotifyChanged();
        }

        public int Index
        {
            get => _index;
            set
            {
                int i = Math.Max(0, Math.Min(Options.Length - 1, value));
                if (i == _index) return;
                _index = i;
                NotifyChanged();
            }
        }

        public string Value => Options[_index];

        public EnumSetting(string key, string label, string[] options, int index = 0) : base(key, label)
        {
            Options = options == null || options.Length == 0 ? new[] { "" } : options;
            _index = Math.Max(0, Math.Min(Options.Length - 1, index));
        }

        // M3：以选项文本为身份（选项增删/重排后仍指向同一项），并附带序号作为语言切换等
        // 文本对不上时的回退（选项文本由 L.K 生成，切换语言后文本会变）。
        private const char IndexSeparator = '\u001F';

        public override string Serialize()
            => Options[_index] + IndexSeparator + _index.ToString(CultureInfo.InvariantCulture);

        public override void Deserialize(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return;

            string text = raw;
            int fallback = -1;
            int sep = raw.LastIndexOf(IndexSeparator);
            if (sep >= 0)
            {
                if (int.TryParse(raw.Substring(sep + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int stored))
                    fallback = stored;
                text = raw.Substring(0, sep);
            }
            else
            {
                // 兼容旧版：纯序号（没有任何分隔符且不是已有选项文本时按序号解析）。
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int legacy))
                {
                    _index = Math.Max(0, Math.Min(Options.Length - 1, legacy));
                    return;
                }
            }

            int byText = Array.IndexOf(Options, text);
            if (byText >= 0)
            {
                _index = byText;
                return;
            }
            if (fallback >= 0) _index = Math.Max(0, Math.Min(Options.Length - 1, fallback));
        }
    }

    public sealed class TextSetting : Setting
    {
        private string _value;

        public string Value
        {
            get => _value;
            set
            {
                if (_value == value) return;
                _value = value;
                NotifyChanged();
            }
        }

        public TextSetting(string key, string label, string value = "") : base(key, label) => _value = value ?? "";

        public override string Serialize() => _value ?? "";
        public override void Deserialize(string raw) => _value = raw ?? "";
    }

    /// <summary>
    /// 动作按钮：点一下执行一次（刷物品、播放音效这类即时操作），没有可保存的值。
    /// 按钮文字由 getText 动态取，便于随其它设置变化（例如"生成：手枪"）。
    /// </summary>
    public sealed class ActionSetting : Setting
    {
        private readonly Func<string> _getText;

        public Action Invoke { get; }

        public ActionSetting(string key, Func<string> getText, Action invoke) : base(key, null)
        {
            _getText = getText;
            Invoke = invoke;
        }

        public string Text
        {
            get
            {
                string t = _getText != null ? _getText() : null;
                return string.IsNullOrEmpty(t) ? Key : t;
            }
        }

        public override bool Persistent => false;

        public override string Serialize() => "";
        public override void Deserialize(string raw) { }
    }

    public sealed class KeybindSetting : Setting
    {
        private KeyCode _value;

        public KeyCode Value
        {
            get => _value;
            set
            {
                if (_value == value) return;
                _value = value;
                NotifyChanged();
            }
        }

        public KeybindSetting(string key, string label, KeyCode value = KeyCode.None) : base(key, label) => _value = value;

        public string DisplayValue => _value == KeyCode.None ? L.K("none") : KeyName(_value);

        public static string KeyName(KeyCode k)
        {
            switch (k)
            {
                case KeyCode.RightShift: return "RSHIFT";
                case KeyCode.LeftShift: return "LSHIFT";
                case KeyCode.RightControl: return "RCTRL";
                case KeyCode.LeftControl: return "LCTRL";
                case KeyCode.RightAlt: return "RALT";
                case KeyCode.LeftAlt: return "LALT";
                case KeyCode.Escape: return "ESC";
                case KeyCode.Return: return "ENTER";
                case KeyCode.Backspace: return "BACK";
                case KeyCode.Delete: return "DEL";
                case KeyCode.Insert: return "INS";
                case KeyCode.PageUp: return "PGUP";
                case KeyCode.PageDown: return "PGDN";
                case KeyCode.UpArrow: return "UP";
                case KeyCode.DownArrow: return "DOWN";
                case KeyCode.LeftArrow: return "LEFT";
                case KeyCode.RightArrow: return "RIGHT";
                case KeyCode.Space: return "SPACE";
                case KeyCode.Tab: return "TAB";
                default: return k.ToString().ToUpperInvariant();
            }
        }

        public override string Serialize() => ((int)_value).ToString(CultureInfo.InvariantCulture);

        public override void Deserialize(string raw)
        {
            if (int.TryParse(raw, out int i) && Enum.IsDefined(typeof(KeyCode), i))
                _value = (KeyCode)i;
        }
    }

    public sealed class ColorSetting : Setting
    {
        private Color _value;

        public Color Value
        {
            get => _value;
            set
            {
                if (_value == value) return;
                _value = value;
                NotifyChanged();
            }
        }

        public ColorSetting(string key, string label, Color value) : base(key, label) => _value = value;

        public override string Serialize() => "#" + ColorUtility.ToHtmlStringRGBA(_value);

        public override void Deserialize(string raw)
        {
            if (ColorUtility.TryParseHtmlString(raw, out Color c)) _value = c;
        }
    }
}
