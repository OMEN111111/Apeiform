using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class SetupWizard : Form
{
    private enum Page { Welcome, Location, Confirm, Installing, Complete, Failure }

    private readonly Label title = new Label();
    private readonly Panel content = new Panel();
    private readonly Button back = new Button { Name = "back" };
    private readonly Button next = new Button { Name = "next" };
    private readonly Button cancel = new Button { Name = "cancel" };
    private string target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Apeiform");
    private Page page;
    private TextBox destination;
    private Label status;
    private CheckBox shortcut;
    private CheckBox launch;
    private string failure;
    private bool upgrade;
    private bool failed;

    internal bool Installed { get; private set; }
    internal int ExitCode { get { return Installed ? 0 : failed ? 1 : 2; } }

    internal SetupWizard()
    {
        Text = Setup.Text("Apeiform 安装向导", "Apeiform Setup");
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(545, 350);
        MinimumSize = new Size(540, 370);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        var header = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(33, 53, 43), Padding = new Padding(24, 9, 24, 9), Margin = Padding.Empty };
        var brand = new Label { Text = "Apeiform", Dock = DockStyle.Top, Height = 20, ForeColor = Color.FromArgb(188, 218, 188), TextAlign = ContentAlignment.MiddleLeft };
        title.Font = new Font(Font.FontFamily, 15, FontStyle.Bold);
        title.ForeColor = Color.White;
        title.Dock = DockStyle.Fill;
        title.TextAlign = ContentAlignment.MiddleLeft;
        header.Controls.Add(title);
        header.Controls.Add(brand);
        layout.Controls.Add(header, 0, 0);

        content.Dock = DockStyle.Fill;
        content.BackColor = SystemColors.Window;
        content.Padding = new Padding(24, 17, 24, 10);
        content.Margin = Padding.Empty;
        layout.Controls.Add(content, 0, 1);

        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Padding = new Padding(15, 12, 15, 9), Margin = Padding.Empty };
        foreach (Button button in new[] { cancel, next, back })
        {
            button.Size = new Size(102, 29);
            button.Margin = new Padding(4, 1, 4, 1);
            button.UseVisualStyleBackColor = true;
            footer.Controls.Add(button);
        }
        layout.Controls.Add(footer, 0, 2);
        Controls.Add(layout);
        AcceptButton = next;
        CancelButton = cancel;
        next.Click += Next;
        back.Click += Back;
        cancel.Click += delegate { Close(); };
        ShowPage(Page.Welcome);
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        if (page == Page.Installing) args.Cancel = true;
        base.OnFormClosing(args);
    }

    private void ShowPage(Page current)
    {
        page = current;
        foreach (Control child in CopyChildren(content)) child.Dispose();
        back.Text = Setup.Text("上一步", "Back");
        next.Text = Setup.Text("下一步", "Next");
        cancel.Text = Setup.Text("取消", "Cancel");
        back.Visible = current == Page.Location || current == Page.Confirm || current == Page.Failure;
        cancel.Visible = current != Page.Complete;
        cancel.Enabled = current != Page.Installing;
        next.Enabled = current != Page.Installing;

        switch (current)
        {
            case Page.Welcome:
                title.Text = Setup.Text("欢迎使用安装向导", "Welcome to Setup");
                AddMessage(Setup.Text("此向导可安装 Apeiform，也可在原目录中升级已有安装。\n\n如需升级，请先从托盘菜单完全退出 Apeiform。",
                    "This wizard installs Apeiform or upgrades an existing copy in its current folder.\n\nBefore upgrading, exit Apeiform from the tray menu."));
                break;
            case Page.Location:
                title.Text = Setup.Text("选择安装位置", "Choose an installation folder");
                ShowLocation();
                break;
            case Page.Confirm:
                title.Text = upgrade ? Setup.Text("准备覆盖安装", "Ready to replace the installation") : Setup.Text("准备安装", "Ready to install");
                next.Text = upgrade ? Setup.Text("覆盖安装", "Replace") : Setup.Text("安装", "Install");
                AddMessage((upgrade ? Setup.Text("将替换此目录中的 Apeiform 程序文件。项目、设置和目录内的其他文件会保留。", "Setup will replace Apeiform program files in this folder and keep projects, settings, and other files.") :
                    Setup.Text("Apeiform 将安装到以下位置。", "Apeiform will be installed in this folder.")) + "\n\n" + target);
                break;
            case Page.Installing:
                title.Text = Setup.Text("正在安装", "Installing");
                status = AddMessage(Setup.Text("正在准备安装文件…", "Preparing installation files…"));
                var progress = new ProgressBar { Dock = DockStyle.Bottom, Height = 20, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 25 };
                content.Controls.Add(progress);
                break;
            case Page.Complete:
                title.Text = Setup.Text("安装完成", "Setup complete");
                next.Text = Setup.Text("完成", "Finish");
                var finished = AddMessage(Setup.Text("Apeiform 已安装在以下位置。", "Apeiform is installed in this folder.") + "\n\n" + target);
                shortcut = new CheckBox { Dock = DockStyle.Bottom, Height = 27, Text = Setup.Text("创建桌面快捷方式", "Create desktop shortcut"), Name = "shortcut", Checked = !upgrade };
                launch = new CheckBox { Dock = DockStyle.Bottom, Height = 27, Text = Setup.Text("运行 Apeiform", "Launch Apeiform"), Name = "launch" };
                content.Controls.Add(shortcut);
                content.Controls.Add(launch);
                finished.BringToFront();
                break;
            case Page.Failure:
                title.Text = Setup.Text("安装未完成", "Setup could not finish");
                next.Text = Setup.Text("重试", "Retry");
                AddMessage(failure);
                break;
        }
        if (current == Page.Location) destination.Focus();
        else if (next.Enabled) next.Focus();
    }

    private void ShowLocation()
    {
        var form = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4 };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 94));
        form.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
        form.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        form.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        form.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var label = new Label { Text = Setup.Text("安装文件夹", "Installation folder"), Dock = DockStyle.Fill };
        form.Controls.Add(label, 0, 0);
        form.SetColumnSpan(label, 2);
        destination = new TextBox { Text = target, Name = "destination", Dock = DockStyle.Top, Margin = new Padding(0, 4, 8, 0), AccessibleName = label.Text };
        destination.TextChanged += delegate { status.Text = string.Empty; };
        form.Controls.Add(destination, 0, 1);
        var browse = new Button { Text = Setup.Text("浏览…", "Browse…"), Name = "browse", Dock = DockStyle.Top, Height = 27 };
        browse.Click += Browse;
        form.Controls.Add(browse, 1, 1);
        var hint = new Label { Text = Setup.Text("可选择新文件夹、空文件夹或已有的 Apeiform 安装文件夹。", "Choose a new folder, an empty folder, or an existing Apeiform installation."), Dock = DockStyle.Fill };
        form.Controls.Add(hint, 0, 2);
        form.SetColumnSpan(hint, 2);
        status = new Label { Name = "locationError", Dock = DockStyle.Fill, ForeColor = Color.Firebrick };
        form.Controls.Add(status, 0, 3);
        form.SetColumnSpan(status, 2);
        content.Controls.Add(form);
    }

    private void Browse(object sender, EventArgs args)
    {
        using (var dialog = new FolderBrowserDialog())
        {
            dialog.Description = Setup.Text("选择 Apeiform 安装文件夹", "Choose the Apeiform installation folder");
            if (Directory.Exists(destination.Text)) dialog.SelectedPath = destination.Text;
            if (dialog.ShowDialog(this) == DialogResult.OK) destination.Text = dialog.SelectedPath;
        }
    }

    private async void Next(object sender, EventArgs args)
    {
        if (page == Page.Welcome) ShowPage(Page.Location);
        else if (page == Page.Location)
        {
            try
            {
                string path = SetupInstall.NormalizeTarget(destination.Text.Trim());
                upgrade = SetupInstall.IsUpgrade(path);
                target = path;
                ShowPage(Page.Confirm);
            }
            catch (Exception error) { status.Text = error.Message; }
        }
        else if (page == Page.Confirm || page == Page.Failure)
        {
            ShowPage(Page.Installing);
            var updates = new Progress<string>(message => { if (page == Page.Installing) status.Text = message; });
            IProgress<string> progress = updates;
            try
            {
                await Task.Run(() => SetupInstall.Install(target, progress.Report));
                Installed = true;
                ShowPage(Page.Complete);
            }
            catch (Exception error)
            {
                failure = error.Message;
                failed = true;
                ShowPage(Page.Failure);
            }
        }
        else if (page == Page.Complete)
        {
            if (shortcut != null && shortcut.Checked)
            {
                try { CreateDesktopShortcut(target); }
                catch (Exception error) { MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            }
            if (launch.Checked)
            {
                try { Process.Start(new ProcessStartInfo(Path.Combine(target, "Apeiform.exe")) { WorkingDirectory = target }); }
                catch (Exception error) { MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            }
            Close();
        }
    }

    private void Back(object sender, EventArgs args)
    {
        if (page == Page.Location) { target = destination.Text; ShowPage(Page.Welcome); }
        else if (page == Page.Confirm || page == Page.Failure) ShowPage(Page.Location);
    }

    private Label AddMessage(string message)
    {
        var label = new Label { Name = "pageMessage", Text = message, Dock = DockStyle.Fill, AutoEllipsis = true };
        content.Controls.Add(label);
        return label;
    }

    private static Control[] CopyChildren(Control parent)
    {
        var children = new Control[parent.Controls.Count];
        parent.Controls.CopyTo(children, 0);
        return children;
    }

    private static void CreateDesktopShortcut(string targetDirectory)
    {
        string exe = Path.Combine(targetDirectory, "Apeiform.exe");
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrEmpty(desktop) || !File.Exists(exe)) return;
        string linkPath = Path.Combine(desktop, "Apeiform.lnk");
        Type shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return;
        object shell = Activator.CreateInstance(shellType);
        try
        {
            object shortcutObj = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { linkPath });
            try
            {
                Type linkType = shortcutObj.GetType();
                linkType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcutObj, new object[] { exe });
                linkType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, shortcutObj, new object[] { targetDirectory });
                linkType.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, shortcutObj, new object[] { exe + ",0" });
                linkType.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, shortcutObj, new object[] { "Apeiform" });
                linkType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcutObj, null);
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcutObj); }
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }
}
