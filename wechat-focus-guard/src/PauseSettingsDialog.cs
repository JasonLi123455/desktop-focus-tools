using System;
using System.Drawing;
using System.Windows.Forms;

internal sealed class PauseSettingsDialog : Form
{
    internal PauseSettingsDialog(PauseSchedule schedule, Func<decimal, decimal, bool> save)
    {
        Text = "暂停设置";
        Font = new Font("Microsoft YaHei UI", 10F);
        AutoScaleMode = AutoScaleMode.Font;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var layout = new TableLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 4, Dock = DockStyle.Fill, Padding = new Padding(16)
        };
        Controls.Add(layout);

        var pause = AddDuration(layout, 0, "暂停时长（分钟）", schedule.PauseMinutes);
        var cooldown = AddDuration(layout, 1, "冷却时长（分钟）", schedule.CooldownMinutes);
        var note = new Label {
            Text = "改动从下一次暂停起生效。", AutoSize = true, Margin = new Padding(3, 9, 3, 8)
        };
        layout.Controls.Add(note, 0, 2);
        layout.SetColumnSpan(note, 2);

        var buttons = new FlowLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft, WrapContents = false
        };
        var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        var confirm = new Button { Text = "保存", AutoSize = true };
        confirm.Click += (sender, e) => {
            if (save(pause.Value, cooldown.Value)) DialogResult = DialogResult.OK;
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(confirm);
        layout.Controls.Add(buttons, 0, 3);
        layout.SetColumnSpan(buttons, 2);
        AcceptButton = confirm;
        CancelButton = cancel;
        ActiveControl = pause;
    }

    private static NumericUpDown AddDuration(TableLayoutPanel layout, int row, string label, decimal value)
    {
        layout.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        var input = new NumericUpDown {
            AccessibleName = label, Minimum = PauseSchedule.MinimumMinutes,
            Maximum = PauseSchedule.MaximumMinutes, DecimalPlaces = 1, Increment = 0.5m,
            Value = value, Width = 110, Anchor = AnchorStyles.Left
        };
        layout.Controls.Add(input, 1, row);
        return input;
    }
}
