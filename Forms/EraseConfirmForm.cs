using System;
using System.Drawing;
using System.Windows.Forms;

namespace iDeviceInfo.Forms
{
    /// <summary>
    /// Confirmation shown before erasing a device. The Erase button stays disabled
    /// until the user ticks the acknowledgement box; Cancel is the default action.
    /// </summary>
    public sealed class EraseConfirmForm : Form
    {
        private static readonly Color Bg        = Color.FromArgb(30, 30, 30);
        private static readonly Color HeaderBg  = Color.FromArgb(20, 20, 20);
        private static readonly Color Danger    = Color.FromArgb(215, 58, 58);
        private static readonly Color DangerHov = Color.FromArgb(235, 80, 80);
        private static readonly Color TextFg    = Color.White;
        private static readonly Color SubFg     = Color.FromArgb(160, 160, 160);
        private static readonly Color BtnBg     = Color.FromArgb(55, 55, 55);
        private static readonly Color BtnHover  = Color.FromArgb(75, 75, 75);
        private static readonly Color Disabled  = Color.FromArgb(70, 45, 45);

        public EraseConfirmForm(DeviceInfo device)
        {
            Text            = "Erase Device";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox     = false;
            MinimizeBox     = false;
            ShowInTaskbar   = true;
            StartPosition   = FormStartPosition.CenterScreen;
            ClientSize      = new Size(400, 262);
            BackColor       = Bg;
            TopMost         = true;
            Icon            = MainForm.LoadAppIcon();

            var header = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = HeaderBg };
            header.Controls.Add(new Label
            {
                Text      = "⚠  Erase All Data?",
                Font      = new Font("Segoe UI Semibold", 11f),
                ForeColor = Danger,
                Dock      = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding   = new Padding(16, 0, 0, 0)
            });

            var deviceLbl = new Label
            {
                Text         = $"{device.DeviceName}  ·  {device.FullModelName}\nSerial: {device.SerialNumber}",
                Font         = new Font("Segoe UI Semibold", 9f),
                ForeColor    = TextFg,
                Bounds       = new Rectangle(16, 56, 368, 36),
                AutoEllipsis = true
            };

            var msg = new Label
            {
                Text      = "All content and settings on this device will be permanently erased " +
                            "and it will restart to the setup screen. This cannot be undone.\n\n" +
                            "If Find My is on, the Apple ID password will be needed to set it up again.",
                Font      = new Font("Segoe UI", 9f),
                ForeColor = SubFg,
                Bounds    = new Rectangle(16, 96, 368, 84)
            };

            var ack = new CheckBox
            {
                Text      = "I understand all data will be lost",
                Font      = new Font("Segoe UI", 9f),
                ForeColor = TextFg,
                Bounds    = new Rectangle(16, 182, 368, 24),
                Cursor    = Cursors.Hand
            };

            var cancelBtn = MakeButton("Cancel", new Point(184, 216), 96);
            var eraseBtn  = MakeButton("Erase", new Point(288, 216), 96);
            eraseBtn.Enabled   = false;
            eraseBtn.BackColor = Disabled;
            eraseBtn.FlatAppearance.BorderColor = Disabled;
            eraseBtn.MouseEnter += (_, _) => { if (eraseBtn.Enabled) eraseBtn.BackColor = DangerHov; };
            eraseBtn.MouseLeave += (_, _) => { if (eraseBtn.Enabled) eraseBtn.BackColor = Danger; };

            ack.CheckedChanged += (_, _) =>
            {
                eraseBtn.Enabled   = ack.Checked;
                eraseBtn.BackColor = ack.Checked ? Danger : Disabled;
                eraseBtn.FlatAppearance.BorderColor = eraseBtn.BackColor;
            };

            cancelBtn.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
            eraseBtn.Click  += (_, _) => { if (ack.Checked) { DialogResult = DialogResult.OK; Close(); } };

            Controls.Add(deviceLbl);
            Controls.Add(msg);
            Controls.Add(ack);
            Controls.Add(cancelBtn);
            Controls.Add(eraseBtn);
            Controls.Add(header);

            AcceptButton = cancelBtn;
            CancelButton = cancelBtn;
            Shown += (_, _) => cancelBtn.Focus();
        }

        private static Button MakeButton(string text, Point location, int width)
        {
            var b = new Button
            {
                Text      = text,
                Location  = location,
                Size      = new Size(width, 30),
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = BtnBg,
                Font      = new Font("Segoe UI", 9f),
                Cursor    = Cursors.Hand
            };
            b.FlatAppearance.BorderColor = BtnBg;
            if (text == "Cancel")
            {
                b.MouseEnter += (_, _) => b.BackColor = BtnHover;
                b.MouseLeave += (_, _) => b.BackColor = BtnBg;
            }
            return b;
        }
    }
}
