using System;
using System.Linq;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;

namespace TxTools.AutoRecorder
{
    // The native controls remain the shared settings source for both workspaces.
    internal static class RecorderWebField
    {
        internal static object Read(Control control, bool visible = true, bool warning = false)
        {
            var combo = control as ComboBox;
            var number = control as NumericUpDown;
            var check = control as CheckBox;
            object value = control.Text;
            if (combo != null) value = combo.SelectedIndex;
            if (number != null) value = number.Value;
            if (check != null) value = check.Checked;
            return new
            {
                value,
                enabled = control.Enabled,
                visible,
                warning,
                options = combo?.Items.Cast<object>().Select(item => item.ToString()).ToArray(),
                min = number?.Minimum,
                max = number?.Maximum,
                step = number?.Increment
            };
        }

        internal static void Write(Control control, JToken value)
        {
            if (!control.Enabled || value == null) return;
            switch (control)
            {
                case ComboBox combo when value.Type == JTokenType.Integer:
                    int? index = (int?)value;
                    if (index >= 0 && index < combo.Items.Count) combo.SelectedIndex = index.Value;
                    break;
                case CheckBox check when value.Type == JTokenType.Boolean:
                    check.Checked = (bool)value;
                    break;
                case NumericUpDown number when value.Type == JTokenType.Integer || value.Type == JTokenType.Float:
                    number.Value = Math.Max(number.Minimum, Math.Min(number.Maximum, (decimal)value));
                    break;
                case TextBox input when value.Type == JTokenType.String:
                    input.Text = (string)value;
                    break;
            }
        }
    }
}
