using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Security;
using System.Windows.Forms;

internal sealed class AllowlistEditor : Form
{
    private readonly TextBox publisherNames;
    private readonly Action<IEnumerable<string>> save;

    internal AllowlistEditor(string[] publishers, Action<IEnumerable<string>> save)
    {
        if (publishers == null) throw new ArgumentNullException("publishers");
        if (save == null) throw new ArgumentNullException("save");
        this.save = save;

        Text = "编辑公众号白名单";
        AutoScaleMode = AutoScaleMode.Font;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(440, 350);
        MinimumSize = new Size(340, 280);

        var layout = new TableLayoutPanel {
            ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill, Padding = new Padding(14)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        layout.Controls.Add(new Label {
            Text = "每行填写一个公众号名称。\r\n清空后保存会移除全部白名单。",
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 8)
        }, 0, 0);

        publisherNames = new TextBox {
            AccessibleName = "公众号名称，每行一个",
            AcceptsReturn = true,
            Dock = DockStyle.Fill,
            Multiline = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            TabIndex = 0,
            Margin = new Padding(0),
            Lines = publishers
        };
        layout.Controls.Add(publisherNames, 0, 1);

        var footer = new FlowLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft, WrapContents = false,
            TabIndex = 1, Margin = new Padding(0, 8, 0, 0)
        };
        var cancelButton = new Button { Text = "取消", DialogResult = DialogResult.Cancel, TabIndex = 1 };
        var saveButton = new Button { Text = "保存", TabIndex = 0 };
        saveButton.Click += (sender, args) => Save();
        footer.Controls.Add(cancelButton);
        footer.Controls.Add(saveButton);
        layout.Controls.Add(footer, 0, 2);

        AcceptButton = saveButton;
        CancelButton = cancelButton;
        ActiveControl = publisherNames;
    }

    private void Save()
    {
        try {
            save(publisherNames.Lines);
            DialogResult = DialogResult.OK;
        } catch (ArgumentException error) {
            ShowSaveError(error.Message);
        } catch (InvalidDataException error) {
            ShowSaveError(error.Message);
        } catch (IOException) {
            ShowWriteError();
        } catch (UnauthorizedAccessException) {
            ShowWriteError();
        } catch (SecurityException) {
            ShowWriteError();
        }
    }

    private void ShowWriteError()
    {
        ShowSaveError("无法写入白名单。请确认配置位置可写后重试。");
    }

    private void ShowSaveError(string message)
    {
        MessageBox.Show(this, message, "白名单未保存", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        publisherNames.Focus();
    }
}
