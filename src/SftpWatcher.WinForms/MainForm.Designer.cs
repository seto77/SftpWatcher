namespace SftpWatcher.WinForms;

partial class MainForm
{
    /// <summary>
    ///  Required designer variable.
    /// </summary>
    private System.ComponentModel.IContainer components = null;

    /// <summary>
    ///  Clean up any resources being used.
    /// </summary>
    /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && (components != null))
        {
            components.Dispose();
        }
        base.Dispose(disposing);
    }

    #region Windows Form Designer generated code

    /// <summary>
    ///  Required method for Designer support - do not modify
    ///  the contents of this method with the code editor.
    /// </summary>
    private void InitializeComponent()
    {
        components = new System.ComponentModel.Container();
        pnlCompact = new Panel();
        lblCState = new Label();
        lblCScan = new Label();
        lblCLatest = new Label();
        lblCSave = new Label();
        lblCCounts = new Label();
        lnkCAttention = new LinkLabel();
        btnExpand = new Button();
        lblCNotice = new Label();
        lnkCMore = new LinkLabel();
        btnCLogin = new Button();
        pnlNormal = new Panel();
        lblState = new Label();
        btnAbort = new Button();
        btnLogin = new Button();
        btnCompact = new Button();
        lblSourceCaption = new Label();
        lblSource = new Label();
        lblDestCaption = new Label();
        lblDest = new Label();
        lblScan = new Label();
        lblSave = new Label();
        lblLatestCaption = new Label();
        lblLatest = new Label();
        lblCounts = new Label();
        lnkAttention = new LinkLabel();
        lblNotice = new Label();
        lnkMoreNotices = new LinkLabel();
        lblSpeed = new Label();
        lblSpeedHelp = new Label();
        speedGraph = new SpeedGraph();
        pnlSpeedRange = new Panel();
        rdoSpeed20 = new RadioButton();
        rdoSpeed5 = new RadioButton();
        rdoSpeed1 = new RadioButton();
        flowButtons = new FlowLayoutPanel();
        btnStart = new Button();
        btnOpenLatest = new Button();
        btnOpenFolder = new Button();
        btnDetails = new Button();
        btnSettings = new Button();
        btnStop = new Button();
        pnlDetails = new Panel();
        txtLog = new LogTextBox();
        pnlDetailsBar = new Panel();
        btnOpenReplaced = new Button();
        btnCorrections = new Button();
        btnCopyHandover = new Button();
        lblReplaced = new Label();
        pnlLogBar = new Panel();
        btnBundleLogs = new Button();
        btnManual = new Button();
        btnAbout = new Button();
        lblBundle = new Label();
        txtDetails = new TextBox();
        timer = new System.Windows.Forms.Timer(components);
        toolTip = new ToolTip(components);
        pnlCompact.SuspendLayout();
        pnlNormal.SuspendLayout();
        flowButtons.SuspendLayout();
        pnlDetails.SuspendLayout();
        pnlDetailsBar.SuspendLayout();
        pnlLogBar.SuspendLayout();
        SuspendLayout();
        //
        // pnlCompact
        //
        pnlCompact.Controls.Add(lblCState);
        pnlCompact.Controls.Add(lblCScan);
        pnlCompact.Controls.Add(lblCLatest);
        pnlCompact.Controls.Add(lblCSave);
        pnlCompact.Controls.Add(lblCCounts);
        pnlCompact.Controls.Add(lnkCAttention);
        pnlCompact.Controls.Add(btnExpand);
        pnlCompact.Controls.Add(lblCNotice);
        pnlCompact.Controls.Add(lnkCMore);
        pnlCompact.Controls.Add(btnCLogin);
        pnlCompact.Dock = DockStyle.Top;
        pnlCompact.Location = new Point(0, 0);
        pnlCompact.Name = "pnlCompact";
        pnlCompact.Size = new Size(500, 96);
        pnlCompact.TabIndex = 0;
        pnlCompact.Visible = false;
        //
        // lblCState
        //
        lblCState.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        lblCState.AutoEllipsis = true;
        lblCState.Font = new Font("Yu Gothic UI", 9F, FontStyle.Bold);
        lblCState.Location = new Point(8, 6);
        lblCState.Name = "lblCState";
        lblCState.Size = new Size(326, 18);
        lblCState.TabIndex = 0;
        lblCState.Text = "■ 停止中";
        //
        // lblCScan
        //
        lblCScan.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        lblCScan.AutoEllipsis = true;
        lblCScan.Location = new Point(338, 7);
        lblCScan.Name = "lblCScan";
        lblCScan.Size = new Size(154, 16);
        lblCScan.TabIndex = 1;
        lblCScan.Text = "正常走査 -";
        lblCScan.TextAlign = ContentAlignment.TopRight;
        //
        // lblCLatest
        //
        lblCLatest.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        lblCLatest.AutoEllipsis = true;
        lblCLatest.Location = new Point(8, 29);
        lblCLatest.Name = "lblCLatest";
        lblCLatest.Size = new Size(326, 16);
        lblCLatest.TabIndex = 2;
        lblCLatest.Text = "最新 -";
        //
        // lblCSave
        //
        lblCSave.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        lblCSave.AutoEllipsis = true;
        lblCSave.Location = new Point(338, 29);
        lblCSave.Name = "lblCSave";
        lblCSave.Size = new Size(154, 16);
        lblCSave.TabIndex = 3;
        lblCSave.Text = "新着保存 -";
        lblCSave.TextAlign = ContentAlignment.TopRight;
        //
        // lblCCounts
        //
        lblCCounts.AutoSize = true;
        lblCCounts.Location = new Point(8, 52);
        lblCCounts.Name = "lblCCounts";
        lblCCounts.Size = new Size(110, 15);
        lblCCounts.TabIndex = 4;
        lblCCounts.Text = "取得済 -　待機 -";
        //
        // lnkCAttention
        //
        lnkCAttention.AutoSize = true;
        lnkCAttention.Location = new Point(150, 52);
        lnkCAttention.Name = "lnkCAttention";
        lnkCAttention.Size = new Size(50, 15);
        lnkCAttention.TabIndex = 5;
        lnkCAttention.TabStop = true;
        lnkCAttention.Text = "要確認 0";
        lnkCAttention.LinkClicked += lnkAttention_LinkClicked;
        //
        // btnExpand
        //
        btnExpand.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnExpand.Location = new Point(428, 48);
        btnExpand.Name = "btnExpand";
        btnExpand.Size = new Size(64, 24);
        btnExpand.TabIndex = 6;
        btnExpand.Text = "広げる";
        btnExpand.UseVisualStyleBackColor = true;
        btnExpand.Click += btnExpand_Click;
        //
        // lblCNotice
        //
        lblCNotice.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        lblCNotice.AutoEllipsis = true;
        lblCNotice.ForeColor = Color.Firebrick;
        lblCNotice.Location = new Point(8, 76);
        lblCNotice.Name = "lblCNotice";
        lblCNotice.Size = new Size(430, 16);
        lblCNotice.TabIndex = 7;
        //
        // lnkCMore
        //
        lnkCMore.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        lnkCMore.Location = new Point(442, 76);
        lnkCMore.Name = "lnkCMore";
        lnkCMore.Size = new Size(50, 16);
        lnkCMore.TabIndex = 8;
        lnkCMore.TabStop = true;
        lnkCMore.Text = "詳しく";
        lnkCMore.TextAlign = ContentAlignment.TopRight;
        lnkCMore.LinkClicked += lnkMore_LinkClicked;
        //
        // btnCLogin
        //
        btnCLogin.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnCLogin.Location = new Point(394, 72);
        btnCLogin.Name = "btnCLogin";
        btnCLogin.Size = new Size(98, 22);
        btnCLogin.TabIndex = 9;
        btnCLogin.Text = "入力して再開";
        btnCLogin.UseVisualStyleBackColor = true;
        btnCLogin.Visible = false;
        btnCLogin.Click += btnLogin_Click;
        //
        // pnlNormal
        //
        pnlNormal.Controls.Add(lblState);
        pnlNormal.Controls.Add(btnAbort);
        pnlNormal.Controls.Add(btnLogin);
        pnlNormal.Controls.Add(btnCompact);
        pnlNormal.Controls.Add(lblSourceCaption);
        pnlNormal.Controls.Add(lblSource);
        pnlNormal.Controls.Add(lblDestCaption);
        pnlNormal.Controls.Add(lblDest);
        pnlNormal.Controls.Add(lblScan);
        pnlNormal.Controls.Add(lblSave);
        pnlNormal.Controls.Add(lblLatestCaption);
        pnlNormal.Controls.Add(lblLatest);
        pnlNormal.Controls.Add(lblCounts);
        pnlNormal.Controls.Add(lnkAttention);
        pnlNormal.Controls.Add(lblNotice);
        pnlNormal.Controls.Add(lnkMoreNotices);
        pnlNormal.Controls.Add(lblSpeed);
        pnlNormal.Controls.Add(lblSpeedHelp);
        pnlNormal.Controls.Add(speedGraph);
        pnlNormal.Controls.Add(pnlSpeedRange);
        pnlNormal.Controls.Add(btnStop);
        pnlNormal.Controls.Add(flowButtons);
        pnlNormal.Dock = DockStyle.Top;
        pnlNormal.Location = new Point(0, 96);
        pnlNormal.Name = "pnlNormal";
        pnlNormal.Size = new Size(500, 300);
        pnlNormal.TabIndex = 1;
        //
        // lblState
        //
        lblState.AutoEllipsis = true;
        lblState.Font = new Font("Yu Gothic UI", 10F, FontStyle.Bold);
        lblState.Location = new Point(10, 8);
        lblState.Name = "lblState";
        lblState.Size = new Size(410, 20);
        lblState.TabIndex = 0;
        lblState.Text = "■ 停止中";
        //
        // btnAbort
        //
        btnAbort.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnAbort.Location = new Point(318, 5);
        btnAbort.Name = "btnAbort";
        btnAbort.Size = new Size(102, 24);
        btnAbort.TabIndex = 1;
        btnAbort.TabStop = false;
        btnAbort.Text = "今すぐ中断…";
        btnAbort.UseVisualStyleBackColor = true;
        btnAbort.Visible = false;
        btnAbort.Click += btnAbort_Click;
        //
        // btnLogin
        //
        btnLogin.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnLogin.Location = new Point(388, 123);
        btnLogin.Name = "btnLogin";
        btnLogin.Size = new Size(102, 26);
        btnLogin.TabIndex = 13;
        btnLogin.Text = "入力して再開";
        btnLogin.UseVisualStyleBackColor = true;
        btnLogin.Visible = false;
        btnLogin.Click += btnLogin_Click;
        //
        // btnCompact
        //
        btnCompact.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnCompact.Location = new Point(426, 5);
        btnCompact.Name = "btnCompact";
        btnCompact.Size = new Size(64, 24);
        btnCompact.TabIndex = 2;
        btnCompact.Text = "小さく";
        btnCompact.UseVisualStyleBackColor = true;
        btnCompact.Click += btnCompact_Click;
        //
        // lblSourceCaption
        //
        lblSourceCaption.AutoSize = true;
        lblSourceCaption.ForeColor = SystemColors.GrayText;
        lblSourceCaption.Location = new Point(10, 36);
        lblSourceCaption.Name = "lblSourceCaption";
        lblSourceCaption.Size = new Size(43, 15);
        lblSourceCaption.TabIndex = 3;
        lblSourceCaption.Text = "取得元";
        //
        // lblSource
        //
        lblSource.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        lblSource.AutoEllipsis = true;
        lblSource.Location = new Point(68, 36);
        lblSource.Name = "lblSource";
        lblSource.Size = new Size(422, 16);
        lblSource.TabIndex = 4;
        lblSource.Text = "-";
        //
        // lblDestCaption
        //
        lblDestCaption.AutoSize = true;
        lblDestCaption.ForeColor = SystemColors.GrayText;
        lblDestCaption.Location = new Point(10, 56);
        lblDestCaption.Name = "lblDestCaption";
        lblDestCaption.Size = new Size(43, 15);
        lblDestCaption.TabIndex = 5;
        lblDestCaption.Text = "保存先";
        //
        // lblDest
        //
        lblDest.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        lblDest.AutoEllipsis = true;
        lblDest.Location = new Point(68, 56);
        lblDest.Name = "lblDest";
        lblDest.Size = new Size(422, 16);
        lblDest.TabIndex = 6;
        lblDest.Text = "-";
        //
        // lblScan
        //
        lblScan.AutoEllipsis = true;
        lblScan.Location = new Point(10, 78);
        lblScan.Name = "lblScan";
        lblScan.Size = new Size(238, 16);
        lblScan.TabIndex = 7;
        lblScan.Text = "正常走査 -";
        //
        // lblSave
        //
        lblSave.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        lblSave.AutoEllipsis = true;
        lblSave.Location = new Point(252, 78);
        lblSave.Name = "lblSave";
        lblSave.Size = new Size(238, 16);
        lblSave.TabIndex = 8;
        lblSave.Text = "新着保存 -";
        //
        // lblLatestCaption
        //
        lblLatestCaption.AutoSize = true;
        lblLatestCaption.ForeColor = SystemColors.GrayText;
        lblLatestCaption.Location = new Point(10, 100);
        lblLatestCaption.Name = "lblLatestCaption";
        lblLatestCaption.Size = new Size(55, 15);
        lblLatestCaption.TabIndex = 9;
        lblLatestCaption.Text = "最新画像";
        //
        // lblLatest
        //
        lblLatest.AutoEllipsis = true;
        lblLatest.Location = new Point(68, 100);
        lblLatest.Name = "lblLatest";
        lblLatest.Size = new Size(180, 16);
        lblLatest.TabIndex = 10;
        lblLatest.Text = "-";
        //
        // lblCounts
        //
        lblCounts.AutoSize = true;
        lblCounts.Location = new Point(256, 100);
        lblCounts.Name = "lblCounts";
        lblCounts.Size = new Size(110, 15);
        lblCounts.TabIndex = 11;
        lblCounts.Text = "取得済 -　待機 -";
        //
        // lnkAttention
        //
        lnkAttention.AutoSize = true;
        lnkAttention.Location = new Point(420, 100);
        lnkAttention.Name = "lnkAttention";
        lnkAttention.Size = new Size(50, 15);
        lnkAttention.TabIndex = 12;
        lnkAttention.TabStop = true;
        lnkAttention.Text = "要確認 0";
        lnkAttention.LinkClicked += lnkAttention_LinkClicked;
        //
        // lblNotice
        //
        lblNotice.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        lblNotice.AutoEllipsis = true;
        lblNotice.ForeColor = Color.Firebrick;
        lblNotice.Location = new Point(10, 119);
        lblNotice.Name = "lblNotice";
        lblNotice.Size = new Size(412, 36);
        lblNotice.TabIndex = 13;
        //
        // lnkMoreNotices
        //
        lnkMoreNotices.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        lnkMoreNotices.Location = new Point(388, 119);
        lnkMoreNotices.Name = "lnkMoreNotices";
        lnkMoreNotices.Size = new Size(102, 16);
        lnkMoreNotices.TabIndex = 14;
        lnkMoreNotices.TabStop = true;
        lnkMoreNotices.Text = "ほか 1 件";
        lnkMoreNotices.TextAlign = ContentAlignment.TopRight;
        lnkMoreNotices.Visible = false;
        lnkMoreNotices.LinkClicked += lnkMore_LinkClicked;
        //
        // lblSpeed
        //
        lblSpeed.AutoEllipsis = true;
        lblSpeed.Location = new Point(10, 159);
        lblSpeed.Name = "lblSpeed";
        lblSpeed.Size = new Size(104, 16);
        lblSpeed.TabIndex = 17;
        lblSpeed.Text = "受信 -";
        //
        // lblSpeedHelp
        //
        lblSpeedHelp.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        lblSpeedHelp.AutoEllipsis = true;
        lblSpeedHelp.ForeColor = SystemColors.GrayText;
        lblSpeedHelp.Location = new Point(120, 159);
        lblSpeedHelp.Name = "lblSpeedHelp";
        lblSpeedHelp.Size = new Size(232, 16);
        lblSpeedHelp.TabIndex = 18;
        //
        // speedGraph
        //
        speedGraph.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        speedGraph.Location = new Point(10, 182);
        speedGraph.Name = "speedGraph";
        speedGraph.Size = new Size(480, 73);
        speedGraph.TabIndex = 19;
        speedGraph.TabStop = false;
        //
        // pnlSpeedRange (グラフの横軸の範囲の切り替え。グラフの右上、受信の速さの行の右端)
        //
        pnlSpeedRange.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        pnlSpeedRange.Controls.Add(rdoSpeed20);
        pnlSpeedRange.Controls.Add(rdoSpeed5);
        pnlSpeedRange.Controls.Add(rdoSpeed1);
        pnlSpeedRange.Location = new Point(360, 156);
        pnlSpeedRange.Name = "pnlSpeedRange";
        pnlSpeedRange.Size = new Size(130, 24);
        pnlSpeedRange.TabIndex = 20;
        //
        // rdoSpeed20
        //
        rdoSpeed20.Appearance = Appearance.Button;
        rdoSpeed20.FlatStyle = FlatStyle.Flat;
        rdoSpeed20.Location = new Point(0, 0);
        rdoSpeed20.Margin = new Padding(0);
        rdoSpeed20.Name = "rdoSpeed20";
        rdoSpeed20.Padding = new Padding(0);
        rdoSpeed20.Size = new Size(44, 24);
        rdoSpeed20.TabIndex = 0;
        rdoSpeed20.Text = "20 分";
        rdoSpeed20.TextAlign = ContentAlignment.MiddleCenter;
        //
        // rdoSpeed5
        //
        rdoSpeed5.Appearance = Appearance.Button;
        rdoSpeed5.FlatStyle = FlatStyle.Flat;
        rdoSpeed5.Location = new Point(43, 0);
        rdoSpeed5.Margin = new Padding(0);
        rdoSpeed5.Name = "rdoSpeed5";
        rdoSpeed5.Padding = new Padding(0);
        rdoSpeed5.Size = new Size(44, 24);
        rdoSpeed5.TabIndex = 1;
        rdoSpeed5.Text = "5 分";
        rdoSpeed5.TextAlign = ContentAlignment.MiddleCenter;
        //
        // rdoSpeed1
        //
        rdoSpeed1.Appearance = Appearance.Button;
        rdoSpeed1.FlatStyle = FlatStyle.Flat;
        rdoSpeed1.Location = new Point(86, 0);
        rdoSpeed1.Margin = new Padding(0);
        rdoSpeed1.Name = "rdoSpeed1";
        rdoSpeed1.Padding = new Padding(0);
        rdoSpeed1.Size = new Size(44, 24);
        rdoSpeed1.TabIndex = 2;
        rdoSpeed1.Text = "1 分";
        rdoSpeed1.TextAlign = ContentAlignment.MiddleCenter;
        //
        // flowButtons
        //
        flowButtons.Controls.Add(btnStart);
        flowButtons.Controls.Add(btnOpenLatest);
        flowButtons.Controls.Add(btnOpenFolder);
        flowButtons.Controls.Add(btnDetails);
        flowButtons.Controls.Add(btnSettings);
        flowButtons.Location = new Point(6, 261);
        flowButtons.Name = "flowButtons";
        flowButtons.Size = new Size(486, 34);
        flowButtons.TabIndex = 15;
        flowButtons.WrapContents = false;
        //
        // btnStart
        //
        btnStart.Location = new Point(4, 3);
        btnStart.Margin = new Padding(4, 3, 2, 3);
        btnStart.Name = "btnStart";
        btnStart.Size = new Size(116, 28);
        btnStart.TabIndex = 0;
        btnStart.Text = "監視開始";
        btnStart.UseVisualStyleBackColor = true;
        btnStart.Click += btnStart_Click;
        //
        // btnOpenLatest
        //
        btnOpenLatest.Enabled = false;
        btnOpenLatest.Location = new Point(126, 3);
        btnOpenLatest.Margin = new Padding(4, 3, 2, 3);
        btnOpenLatest.Name = "btnOpenLatest";
        btnOpenLatest.Size = new Size(104, 28);
        btnOpenLatest.TabIndex = 1;
        btnOpenLatest.Text = "最新画像を開く";
        btnOpenLatest.UseVisualStyleBackColor = true;
        btnOpenLatest.Click += btnOpenLatest_Click;
        //
        // btnOpenFolder
        //
        btnOpenFolder.Location = new Point(236, 3);
        btnOpenFolder.Margin = new Padding(4, 3, 2, 3);
        btnOpenFolder.Name = "btnOpenFolder";
        btnOpenFolder.Size = new Size(94, 28);
        btnOpenFolder.TabIndex = 2;
        btnOpenFolder.Text = "保存先を開く";
        btnOpenFolder.UseVisualStyleBackColor = true;
        btnOpenFolder.Click += btnOpenFolder_Click;
        //
        // btnDetails
        //
        btnDetails.Location = new Point(336, 3);
        btnDetails.Margin = new Padding(4, 3, 2, 3);
        btnDetails.Name = "btnDetails";
        btnDetails.Size = new Size(84, 28);
        btnDetails.TabIndex = 3;
        btnDetails.Text = "詳細・ログ";
        btnDetails.UseVisualStyleBackColor = true;
        btnDetails.Click += btnDetails_Click;
        //
        // btnSettings
        //
        btnSettings.Location = new Point(426, 3);
        btnSettings.Margin = new Padding(4, 3, 2, 3);
        btnSettings.Name = "btnSettings";
        btnSettings.Size = new Size(54, 28);
        btnSettings.TabIndex = 4;
        btnSettings.Text = "設定";
        btnSettings.UseVisualStyleBackColor = true;
        btnSettings.Click += btnSettings_Click;
        //
        // btnStop
        //
        btnStop.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnStop.Location = new Point(424, 264);
        btnStop.Name = "btnStop";
        btnStop.Size = new Size(66, 28);
        btnStop.TabIndex = 16;
        btnStop.Text = "停止…";
        btnStop.UseVisualStyleBackColor = true;
        btnStop.Visible = false;
        btnStop.Click += btnStop_Click;
        //
        // pnlDetails
        //
        pnlDetails.Controls.Add(txtLog);
        pnlDetails.Controls.Add(pnlLogBar);
        pnlDetails.Controls.Add(pnlDetailsBar);
        pnlDetails.Controls.Add(txtDetails);
        pnlDetails.Dock = DockStyle.Fill;
        pnlDetails.Location = new Point(0, 396);
        pnlDetails.Name = "pnlDetails";
        pnlDetails.Padding = new Padding(10, 2, 10, 10);
        pnlDetails.Size = new Size(500, 300);
        pnlDetails.TabIndex = 2;
        pnlDetails.Visible = false;
        //
        // txtLog
        //
        txtLog.BackColor = SystemColors.Window;
        txtLog.Dock = DockStyle.Fill;
        txtLog.Font = new Font("Consolas", 9F);
        txtLog.Location = new Point(10, 152);
        txtLog.MaxLength = 0;
        txtLog.Multiline = true;
        txtLog.Name = "txtLog";
        txtLog.ReadOnly = true;
        txtLog.ScrollBars = ScrollBars.Both;
        txtLog.Size = new Size(480, 138);
        txtLog.TabIndex = 1;
        txtLog.WordWrap = false;
        txtLog.Resize += txtLog_Resize;
        txtLog.UserScrolled += txtLog_UserScrolled;
        //
        // pnlDetailsBar
        //
        pnlDetailsBar.Controls.Add(btnOpenReplaced);
        pnlDetailsBar.Controls.Add(btnCorrections);
        pnlDetailsBar.Controls.Add(btnCopyHandover);
        pnlDetailsBar.Controls.Add(lblReplaced);
        pnlDetailsBar.Dock = DockStyle.Top;
        pnlDetailsBar.Location = new Point(10, 198);
        pnlDetailsBar.Name = "pnlDetailsBar";
        pnlDetailsBar.Size = new Size(480, 32);
        pnlDetailsBar.TabIndex = 2;
        //
        // btnOpenReplaced
        //
        btnOpenReplaced.Location = new Point(322, 3);
        btnOpenReplaced.Name = "btnOpenReplaced";
        btnOpenReplaced.Size = new Size(114, 26);
        btnOpenReplaced.TabIndex = 3;
        btnOpenReplaced.Text = "退避フォルダを開く";
        btnOpenReplaced.UseVisualStyleBackColor = true;
        btnOpenReplaced.Click += btnOpenReplaced_Click;
        //
        // btnCorrections
        //
        btnCorrections.Location = new Point(204, 3);
        btnCorrections.Name = "btnCorrections";
        btnCorrections.Size = new Size(114, 26);
        btnCorrections.TabIndex = 2;
        btnCorrections.Text = "訂正の一覧を開く";
        btnCorrections.UseVisualStyleBackColor = true;
        btnCorrections.Click += btnCorrections_Click;
        //
        // btnCopyHandover
        //
        btnCopyHandover.Location = new Point(0, 3);
        btnCopyHandover.Name = "btnCopyHandover";
        btnCopyHandover.Size = new Size(200, 26);
        btnCopyHandover.TabIndex = 0;
        btnCopyHandover.Text = "WinSCP に戻すための情報をコピー";
        btnCopyHandover.UseVisualStyleBackColor = true;
        btnCopyHandover.Click += btnCopyHandover_Click;
        //
        // lblReplaced
        //
        lblReplaced.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        lblReplaced.AutoEllipsis = true;
        lblReplaced.Location = new Point(440, 9);
        lblReplaced.Name = "lblReplaced";
        lblReplaced.Size = new Size(40, 16);
        lblReplaced.TabIndex = 1;
        //
        // pnlLogBar
        //
        pnlLogBar.Controls.Add(btnBundleLogs);
        pnlLogBar.Controls.Add(btnManual);
        pnlLogBar.Controls.Add(btnAbout);
        pnlLogBar.Controls.Add(lblBundle);
        pnlLogBar.Dock = DockStyle.Bottom;
        pnlLogBar.Location = new Point(10, 258);
        pnlLogBar.Name = "pnlLogBar";
        pnlLogBar.Size = new Size(480, 32);
        pnlLogBar.TabIndex = 3;
        //
        // btnBundleLogs
        //
        btnBundleLogs.Location = new Point(0, 4);
        btnBundleLogs.Name = "btnBundleLogs";
        btnBundleLogs.Size = new Size(104, 26);
        btnBundleLogs.TabIndex = 0;
        btnBundleLogs.Text = "ログをまとめる";
        btnBundleLogs.UseVisualStyleBackColor = true;
        btnBundleLogs.Click += btnBundleLogs_Click;
        //
        // btnManual
        //
        btnManual.Location = new Point(108, 4);
        btnManual.Name = "btnManual";
        btnManual.Size = new Size(96, 26);
        btnManual.TabIndex = 2;
        btnManual.Text = "説明書を開く";
        btnManual.UseVisualStyleBackColor = true;
        btnManual.Click += btnManual_Click;
        //
        // btnAbout
        //
        btnAbout.Location = new Point(208, 4);
        btnAbout.Name = "btnAbout";
        btnAbout.Size = new Size(118, 26);
        btnAbout.TabIndex = 3;
        btnAbout.Text = "このソフトについて";
        btnAbout.UseVisualStyleBackColor = true;
        btnAbout.Click += btnAbout_Click;
        //
        // lblBundle
        //
        lblBundle.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        lblBundle.AutoEllipsis = true;
        lblBundle.Location = new Point(332, 10);
        lblBundle.Name = "lblBundle";
        lblBundle.Size = new Size(148, 16);
        lblBundle.TabIndex = 1;
        //
        // txtDetails
        //
        txtDetails.BackColor = SystemColors.Control;
        txtDetails.Dock = DockStyle.Top;
        txtDetails.Location = new Point(10, 2);
        txtDetails.Multiline = true;
        txtDetails.Name = "txtDetails";
        txtDetails.ReadOnly = true;
        txtDetails.ScrollBars = ScrollBars.Vertical;
        txtDetails.Size = new Size(480, 196);
        txtDetails.TabIndex = 0;
        //
        // timer
        //
        timer.Interval = 500;
        timer.Tick += timer_Tick;
        //
        // MainForm
        //
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(500, 696);
        Controls.Add(pnlDetails);
        Controls.Add(pnlNormal);
        Controls.Add(pnlCompact);
        MaximizeBox = false;
        Name = "MainForm";
        StartPosition = FormStartPosition.CenterScreen;
        Text = "SftpWatcher";
        FormClosing += MainForm_FormClosing;
        FormClosed += MainForm_FormClosed;
        Load += MainForm_Load;
        pnlCompact.ResumeLayout(false);
        pnlCompact.PerformLayout();
        pnlNormal.ResumeLayout(false);
        pnlNormal.PerformLayout();
        flowButtons.ResumeLayout(false);
        pnlDetailsBar.ResumeLayout(false);
        pnlLogBar.ResumeLayout(false);
        pnlDetails.ResumeLayout(false);
        pnlDetails.PerformLayout();
        ResumeLayout(false);
    }

    #endregion

    private Panel pnlCompact;
    private Label lblCState;
    private Label lblCScan;
    private Label lblCLatest;
    private Label lblCSave;
    private Label lblCCounts;
    private LinkLabel lnkCAttention;
    private Button btnExpand;
    private Label lblCNotice;
    private LinkLabel lnkCMore;
    private Button btnCLogin;
    private Panel pnlNormal;
    private Label lblState;
    private Button btnAbort;
    private Button btnLogin;
    private Button btnCompact;
    private Label lblSourceCaption;
    private Label lblSource;
    private Label lblDestCaption;
    private Label lblDest;
    private Label lblScan;
    private Label lblSave;
    private Label lblLatestCaption;
    private Label lblLatest;
    private Label lblCounts;
    private LinkLabel lnkAttention;
    private Label lblNotice;
    private LinkLabel lnkMoreNotices;
    private Label lblSpeed;
    private Label lblSpeedHelp;
    private SpeedGraph speedGraph;
    private Panel pnlSpeedRange;
    private RadioButton rdoSpeed20;
    private RadioButton rdoSpeed5;
    private RadioButton rdoSpeed1;
    private FlowLayoutPanel flowButtons;
    private Button btnStart;
    private Button btnOpenLatest;
    private Button btnOpenFolder;
    private Button btnDetails;
    private Button btnSettings;
    private Button btnStop;
    private Panel pnlDetails;
    private LogTextBox txtLog;
    private Panel pnlDetailsBar;
    private Button btnOpenReplaced;
    private Button btnCorrections;
    private Button btnCopyHandover;
    private Label lblReplaced;
    private Panel pnlLogBar;
    private Button btnBundleLogs;
    private Button btnManual;
    private Button btnAbout;
    private Label lblBundle;
    private TextBox txtDetails;
    private System.Windows.Forms.Timer timer;
    private ToolTip toolTip;
}
