namespace SftpWatcher.WinForms;

partial class SettingsForm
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
        lblBanner = new Label();
        tabControl = new TabControl();
        tabConnection = new TabPage();
        lblHost = new Label();
        txtHost = new TextBox();
        lblPort = new Label();
        numPort = new NumericUpDown();
        lblUser = new Label();
        txtUser = new TextBox();
        lblPassword = new Label();
        txtPassword = new TextBox();
        chkSavePassword = new CheckBox();
        lblPasswordNote = new Label();
        lblKey = new Label();
        txtKey = new TextBox();
        btnKeyBrowse = new Button();
        lblPassphrase = new Label();
        txtPassphrase = new TextBox();
        lblPassphraseNote = new Label();
        lblKeyNote = new Label();
        lblHostKeys = new Label();
        txtHostKeys = new TextBox();
        lblHostKeysNote = new Label();
        lblNoCredentials = new Label();
        grpRare = new GroupBox();
        lblSharing = new Label();
        cmbSharing = new ComboBox();
        lblSharingNote = new Label();
        lblPrompts = new Label();
        lblPromptsCount = new Label();
        btnForgetPrompts = new Button();
        tabFolders = new TabPage();
        lblRemote = new Label();
        txtRemote = new TextBox();
        btnBrowseRemote = new Button();
        lblLocal = new Label();
        txtLocal = new TextBox();
        btnBrowseLocal = new Button();
        chkSubfolder = new CheckBox();
        lblEffective = new Label();
        txtEffective = new TextBox();
        lblEffectiveWarning = new Label();
        lblPattern = new Label();
        txtPattern = new TextBox();
        lblPatternNote = new Label();
        lblExclude = new Label();
        txtExclude = new TextBox();
        lblExcludeNote = new Label();
        chkFollowLinks = new CheckBox();
        chkFollowFolderLinks = new CheckBox();
        btnTest = new Button();
        lblTestNote = new Label();
        tabWatch = new TabPage();
        lblInterval = new Label();
        numInterval = new NumericUpDown();
        lblSeconds = new Label();
        lblIntervalNote = new Label();
        grpComplete = new GroupBox();
        lblStability = new Label();
        numStability = new NumericUpDown();
        lblStabilityUnit = new Label();
        lblExpected = new Label();
        cmbExpected = new ComboBox();
        lblExpectedUnit = new Label();
        chkEmpty = new CheckBox();
        chkUniform = new CheckBox();
        chkAutoRefetch = new CheckBox();
        lblAutoRefetchNote = new Label();
        grpTransfer = new GroupBox();
        lblOrder = new Label();
        cmbOrder = new ComboBox();
        lblConcurrency = new Label();
        numConcurrency = new NumericUpDown();
        lblConnections = new Label();
        numConnections = new NumericUpDown();
        lblTotal = new Label();
        lblConnectionsNote = new Label();
        grpWatchRare = new GroupBox();
        chkFastListing = new CheckBox();
        chkPredictNames = new CheckBox();
        chkNameOnlyListing = new CheckBox();
        tabDisplay = new TabPage();
        lblViewer = new Label();
        txtViewer = new TextBox();
        btnViewerBrowse = new Button();
        lblViewerNote = new Label();
        chkAlwaysOnTop = new CheckBox();
        lblAlwaysOnTopNote = new Label();
        chkPreventSleep = new CheckBox();
        lblPreventSleepNote = new Label();
        btnSave = new Button();
        btnCancel = new Button();
        btnManual = new Button();
        lblHostNote = new Label();
        lblPortNote = new Label();
        lblUserNote = new Label();
        lblRemoteNote = new Label();
        lblLocalNote = new Label();
        lblSubfolderNote = new Label();
        lblFollowLinksNote = new Label();
        lblFollowFolderLinksNote = new Label();
        chkSince = new CheckBox();
        dtpSince = new DateTimePicker();
        lblSinceNote = new Label();
        lblStabilityNote = new Label();
        lblExpectedNote = new Label();
        lblEmptyNote = new Label();
        lblUniformNote = new Label();
        lblOrderNote = new Label();
        lblWatchRareNote = new Label();
        toolTip = new ToolTip(components);
        openFileDialog = new OpenFileDialog();
        folderBrowserDialog = new FolderBrowserDialog();
        tabControl.SuspendLayout();
        tabConnection.SuspendLayout();
        ((System.ComponentModel.ISupportInitialize)numPort).BeginInit();
        grpRare.SuspendLayout();
        tabFolders.SuspendLayout();
        tabWatch.SuspendLayout();
        ((System.ComponentModel.ISupportInitialize)numInterval).BeginInit();
        grpComplete.SuspendLayout();
        ((System.ComponentModel.ISupportInitialize)numStability).BeginInit();
        grpTransfer.SuspendLayout();
        grpWatchRare.SuspendLayout();
        ((System.ComponentModel.ISupportInitialize)numConcurrency).BeginInit();
        ((System.ComponentModel.ISupportInitialize)numConnections).BeginInit();
        tabDisplay.SuspendLayout();
        SuspendLayout();
        //
        // lblBanner
        //
        lblBanner.Location = new Point(14, 8);
        lblBanner.Name = "lblBanner";
        lblBanner.Size = new Size(692, 36);
        lblBanner.TabIndex = 0;
        lblBanner.Text = "設定は、[保存] を押したときに確定します。";
        //
        // tabControl
        //
        tabControl.Controls.Add(tabConnection);
        tabControl.Controls.Add(tabFolders);
        tabControl.Controls.Add(tabWatch);
        tabControl.Controls.Add(tabDisplay);
        tabControl.Location = new Point(12, 50);
        tabControl.Name = "tabControl";
        tabControl.SelectedIndex = 0;
        tabControl.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        tabControl.Size = new Size(696, 557);
        tabControl.TabIndex = 1;
        //
        // tabConnection
        //
        tabConnection.Controls.Add(lblHost);
        tabConnection.Controls.Add(txtHost);
        tabConnection.Controls.Add(lblPort);
        tabConnection.Controls.Add(numPort);
        tabConnection.Controls.Add(lblUser);
        tabConnection.Controls.Add(txtUser);
        tabConnection.Controls.Add(lblPassword);
        tabConnection.Controls.Add(txtPassword);
        tabConnection.Controls.Add(chkSavePassword);
        tabConnection.Controls.Add(lblPasswordNote);
        tabConnection.Controls.Add(lblKey);
        tabConnection.Controls.Add(txtKey);
        tabConnection.Controls.Add(btnKeyBrowse);
        tabConnection.Controls.Add(lblPassphrase);
        tabConnection.Controls.Add(txtPassphrase);
        tabConnection.Controls.Add(lblPassphraseNote);
        tabConnection.Controls.Add(lblKeyNote);
        tabConnection.Controls.Add(lblHostKeys);
        tabConnection.Controls.Add(txtHostKeys);
        tabConnection.Controls.Add(lblHostKeysNote);
        tabConnection.Controls.Add(lblNoCredentials);
        tabConnection.Controls.Add(grpRare);
        tabConnection.Controls.Add(lblHostNote);
        tabConnection.Controls.Add(lblPortNote);
        tabConnection.Controls.Add(lblUserNote);
        tabConnection.Location = new Point(4, 24);
        tabConnection.Name = "tabConnection";
        tabConnection.AutoScroll = true;
        tabConnection.Padding = new Padding(3);
        tabConnection.Size = new Size(588, 450);
        tabConnection.TabIndex = 0;
        tabConnection.Text = "接続と認証";
        tabConnection.UseVisualStyleBackColor = true;
        //
        // lblHost
        //
        lblHost.AutoSize = true;
        lblHost.Location = new Point(16, 21);
        lblHost.Name = "lblHost";
        lblHost.Size = new Size(50, 15);
        lblHost.TabIndex = 0;
        lblHost.Text = "サーバー:";
        //
        // txtHost
        //
        txtHost.Location = new Point(136, 18);
        txtHost.Name = "txtHost";
        txtHost.Size = new Size(270, 23);
        txtHost.TabIndex = 1;
        txtHost.TextChanged += target_Changed;
        //
        // lblPort
        //
        lblPort.AutoSize = true;
        lblPort.Location = new Point(424, 21);
        lblPort.Name = "lblPort";
        lblPort.Size = new Size(40, 15);
        lblPort.TabIndex = 2;
        lblPort.Text = "ポート:";
        //
        // numPort
        //
        numPort.Location = new Point(474, 18);
        numPort.Maximum = new decimal(new int[] { 65535, 0, 0, 0 });
        numPort.Minimum = new decimal(new int[] { 1, 0, 0, 0 });
        numPort.Name = "numPort";
        numPort.Size = new Size(70, 23);
        numPort.TabIndex = 3;
        numPort.Value = new decimal(new int[] { 22, 0, 0, 0 });
        numPort.ValueChanged += target_Changed;
        //
        // lblUser
        //
        lblUser.AutoSize = true;
        lblUser.Location = new Point(16, 73);
        lblUser.Name = "lblUser";
        lblUser.Size = new Size(62, 15);
        lblUser.TabIndex = 4;
        lblUser.Text = "ユーザー名:";
        //
        // txtUser
        //
        txtUser.Location = new Point(136, 70);
        txtUser.Name = "txtUser";
        txtUser.Size = new Size(200, 23);
        txtUser.TabIndex = 5;
        txtUser.TextChanged += target_Changed;
        //
        // lblPassword
        //
        lblPassword.AutoSize = true;
        lblPassword.Location = new Point(16, 105);
        lblPassword.Name = "lblPassword";
        lblPassword.Size = new Size(57, 15);
        lblPassword.TabIndex = 6;
        lblPassword.Text = "パスワード:";
        //
        // txtPassword
        //
        txtPassword.Location = new Point(136, 102);
        txtPassword.Name = "txtPassword";
        txtPassword.Size = new Size(200, 23);
        txtPassword.TabIndex = 7;
        txtPassword.UseSystemPasswordChar = true;
        txtPassword.TextChanged += txtPassword_TextChanged;
        txtPassword.TextChanged += credentials_Changed;
        //
        // chkSavePassword
        //
        chkSavePassword.AutoSize = true;
        chkSavePassword.Location = new Point(350, 104);
        chkSavePassword.Name = "chkSavePassword";
        chkSavePassword.Size = new Size(110, 19);
        chkSavePassword.TabIndex = 8;
        chkSavePassword.Text = "この PC に保存する";
        chkSavePassword.UseVisualStyleBackColor = true;
        //
        // lblPasswordNote
        //
        lblPasswordNote.AutoSize = true;
        lblPasswordNote.ForeColor = SystemColors.GrayText;
        lblPasswordNote.Location = new Point(136, 128);
        lblPasswordNote.Name = "lblPasswordNote";
        lblPasswordNote.Size = new Size(520, 15);
        lblPasswordNote.TabIndex = 9;
        lblPasswordNote.Text = "空欄なら監視開始時に問い合わせます。";
        //
        // lblKey
        //
        lblKey.AutoSize = true;
        lblKey.Location = new Point(16, 177);
        lblKey.Name = "lblKey";
        lblKey.Size = new Size(90, 15);
        lblKey.TabIndex = 10;
        lblKey.Text = "秘密鍵のファイル:";
        //
        // txtKey
        //
        txtKey.Location = new Point(136, 174);
        txtKey.Name = "txtKey";
        txtKey.PlaceholderText = "パスワードだけで接続するときは空欄のまま";
        txtKey.Size = new Size(440, 23);
        txtKey.TabIndex = 11;
        txtKey.TextChanged += credentials_Changed;
        //
        // btnKeyBrowse
        //
        btnKeyBrowse.Location = new Point(582, 172);
        btnKeyBrowse.Name = "btnKeyBrowse";
        btnKeyBrowse.Size = new Size(82, 27);
        btnKeyBrowse.TabIndex = 12;
        btnKeyBrowse.Text = "参照...";
        btnKeyBrowse.UseVisualStyleBackColor = true;
        btnKeyBrowse.Click += btnKeyBrowse_Click;
        //
        // lblPassphrase
        //
        lblPassphrase.AutoSize = true;
        lblPassphrase.Location = new Point(16, 227);
        lblPassphrase.Name = "lblPassphrase";
        lblPassphrase.Size = new Size(98, 15);
        lblPassphrase.TabIndex = 13;
        lblPassphrase.Text = "鍵のパスフレーズ:";
        //
        // txtPassphrase
        //
        txtPassphrase.Location = new Point(136, 224);
        txtPassphrase.Name = "txtPassphrase";
        txtPassphrase.Size = new Size(200, 23);
        txtPassphrase.TabIndex = 14;
        txtPassphrase.UseSystemPasswordChar = true;
        //
        // lblPassphraseNote
        //
        lblPassphraseNote.AutoSize = true;
        lblPassphraseNote.ForeColor = SystemColors.GrayText;
        lblPassphraseNote.Location = new Point(344, 227);
        lblPassphraseNote.Name = "lblPassphraseNote";
        lblPassphraseNote.Size = new Size(300, 15);
        lblPassphraseNote.TabIndex = 15;
        lblPassphraseNote.Text = "鍵にパスフレーズを付けたときだけ入力します (保存しません)。";
        //
        // lblKeyNote
        //
        lblKeyNote.AutoSize = true;
        lblKeyNote.ForeColor = SystemColors.GrayText;
        lblKeyNote.Location = new Point(136, 200);
        lblKeyNote.Name = "lblKeyNote";
        lblKeyNote.Size = new Size(420, 15);
        lblKeyNote.TabIndex = 16;
        lblKeyNote.Text = "通常は空欄 (施設から鍵のファイルを渡されたときだけ指定します)。";
        //
        // lblHostKeys
        //
        lblHostKeys.Location = new Point(16, 265);
        lblHostKeys.Name = "lblHostKeys";
        lblHostKeys.Size = new Size(116, 34);
        lblHostKeys.TabIndex = 17;
        lblHostKeys.Text = "サーバーの身元の確認 (ホスト鍵):";
        //
        // txtHostKeys
        //
        txtHostKeys.Font = new Font("Consolas", 9F);
        txtHostKeys.Location = new Point(136, 262);
        txtHostKeys.Multiline = true;
        txtHostKeys.Name = "txtHostKeys";
        txtHostKeys.Size = new Size(528, 40);
        txtHostKeys.TabIndex = 18;
        //
        // lblHostKeysNote
        //
        lblHostKeysNote.ForeColor = SystemColors.GrayText;
        lblHostKeysNote.Location = new Point(136, 306);
        lblHostKeysNote.Name = "lblHostKeysNote";
        lblHostKeysNote.Size = new Size(528, 32);
        lblHostKeysNote.TabIndex = 19;
        lblHostKeysNote.Text = "通常は空欄。最初の接続で確認の画面が出て、照合した値をここに入れます。";
        //
        // lblNoCredentials
        //
        lblNoCredentials.ForeColor = SystemColors.GrayText;
        lblNoCredentials.Location = new Point(136, 148);
        lblNoCredentials.Name = "lblNoCredentials";
        lblNoCredentials.Size = new Size(530, 17);
        lblNoCredentials.TabIndex = 20;
        lblNoCredentials.Text = "パスワードも秘密鍵も空のままです。開始すると、サーバーの質問に答える画面が出ます。";
        lblNoCredentials.Visible = false;
        //
        // grpRare
        //
        grpRare.Controls.Add(lblSharing);
        grpRare.Controls.Add(cmbSharing);
        grpRare.Controls.Add(lblSharingNote);
        grpRare.Controls.Add(lblPrompts);
        grpRare.Controls.Add(lblPromptsCount);
        grpRare.Controls.Add(btnForgetPrompts);
        grpRare.Location = new Point(12, 344);
        grpRare.Name = "grpRare";
        grpRare.Size = new Size(664, 106);
        grpRare.TabIndex = 21;
        grpRare.TabStop = false;
        grpRare.Text = "ふだんは変えない設定";
        //
        // lblSharing
        //
        lblSharing.AutoSize = true;
        lblSharing.Location = new Point(12, 27);
        lblSharing.Name = "lblSharing";
        lblSharing.Size = new Size(70, 15);
        lblSharing.TabIndex = 0;
        lblSharing.Text = "接続の本数:";
        //
        // cmbSharing
        //
        cmbSharing.DropDownStyle = ComboBoxStyle.DropDownList;
        cmbSharing.FormattingEnabled = true;
        cmbSharing.Items.AddRange(new object[] { "自動 (既定)", "分ける", "1 本にまとめる" });
        cmbSharing.Location = new Point(124, 24);
        cmbSharing.Name = "cmbSharing";
        cmbSharing.Size = new Size(130, 23);
        cmbSharing.TabIndex = 1;
        cmbSharing.SelectedIndexChanged += cmbSharing_SelectedIndexChanged;
        //
        // lblSharingNote
        //
        lblSharingNote.ForeColor = SystemColors.GrayText;
        lblSharingNote.Location = new Point(264, 20);
        lblSharingNote.Name = "lblSharingNote";
        lblSharingNote.Size = new Size(390, 34);
        lblSharingNote.TabIndex = 2;
        lblSharingNote.Text = "コードなどを入力してログインしたときだけ、監視と転送を 1 本の接続で行います。";
        //
        // lblPrompts
        //
        lblPrompts.AutoSize = true;
        lblPrompts.Location = new Point(12, 70);
        lblPrompts.Name = "lblPrompts";
        lblPrompts.Size = new Size(70, 15);
        lblPrompts.TabIndex = 3;
        lblPrompts.Text = "覚えた質問:";
        //
        // lblPromptsCount
        //
        lblPromptsCount.Location = new Point(124, 62);
        lblPromptsCount.Name = "lblPromptsCount";
        lblPromptsCount.Size = new Size(380, 34);
        lblPromptsCount.TabIndex = 4;
        lblPromptsCount.Text = "ありません";
        lblPromptsCount.TextAlign = ContentAlignment.MiddleLeft;
        //
        // btnForgetPrompts
        //
        btnForgetPrompts.Location = new Point(510, 65);
        btnForgetPrompts.Name = "btnForgetPrompts";
        btnForgetPrompts.Size = new Size(140, 27);
        btnForgetPrompts.TabIndex = 5;
        btnForgetPrompts.Text = "覚えた質問を消す";
        btnForgetPrompts.UseVisualStyleBackColor = true;
        btnForgetPrompts.Click += btnForgetPrompts_Click;
        //
        // tabFolders
        //
        tabFolders.Controls.Add(lblRemote);
        tabFolders.Controls.Add(txtRemote);
        tabFolders.Controls.Add(btnBrowseRemote);
        tabFolders.Controls.Add(lblLocal);
        tabFolders.Controls.Add(txtLocal);
        tabFolders.Controls.Add(btnBrowseLocal);
        tabFolders.Controls.Add(chkSubfolder);
        tabFolders.Controls.Add(lblEffective);
        tabFolders.Controls.Add(txtEffective);
        tabFolders.Controls.Add(lblEffectiveWarning);
        tabFolders.Controls.Add(lblPattern);
        tabFolders.Controls.Add(txtPattern);
        tabFolders.Controls.Add(lblPatternNote);
        tabFolders.Controls.Add(lblExclude);
        tabFolders.Controls.Add(txtExclude);
        tabFolders.Controls.Add(lblExcludeNote);
        tabFolders.Controls.Add(chkFollowLinks);
        tabFolders.Controls.Add(chkFollowFolderLinks);
        tabFolders.Controls.Add(chkSince);
        tabFolders.Controls.Add(dtpSince);
        tabFolders.Controls.Add(lblSinceNote);
        tabFolders.Controls.Add(btnTest);
        tabFolders.Controls.Add(lblTestNote);
        tabFolders.Controls.Add(lblRemoteNote);
        tabFolders.Controls.Add(lblLocalNote);
        tabFolders.Controls.Add(lblSubfolderNote);
        tabFolders.Controls.Add(lblFollowLinksNote);
        tabFolders.Controls.Add(lblFollowFolderLinksNote);
        tabFolders.Location = new Point(4, 24);
        tabFolders.Name = "tabFolders";
        tabFolders.AutoScroll = true;
        tabFolders.Padding = new Padding(3);
        tabFolders.Size = new Size(588, 404);
        tabFolders.TabIndex = 1;
        tabFolders.Text = "取得元と保存先";
        tabFolders.UseVisualStyleBackColor = true;
        //
        // lblRemote
        //
        lblRemote.AutoSize = true;
        lblRemote.Location = new Point(16, 16);
        lblRemote.Name = "lblRemote";
        lblRemote.Size = new Size(300, 15);
        lblRemote.TabIndex = 0;
        lblRemote.Text = "取得元: サーバー側の、実験のフォルダ";
        //
        // txtRemote
        //
        txtRemote.Location = new Point(16, 36);
        txtRemote.Name = "txtRemote";
        txtRemote.PlaceholderText = "例: /xustrg0/2026A8001   (右の「サーバーを参照」で選べます)";
        txtRemote.Size = new Size(520, 23);
        txtRemote.TabIndex = 1;
        txtRemote.TextChanged += pathInput_Changed;
        //
        // btnBrowseRemote
        //
        btnBrowseRemote.Location = new Point(542, 34);
        btnBrowseRemote.Name = "btnBrowseRemote";
        btnBrowseRemote.Size = new Size(130, 27);
        btnBrowseRemote.TabIndex = 2;
        btnBrowseRemote.Text = "サーバーを参照...";
        btnBrowseRemote.UseVisualStyleBackColor = true;
        btnBrowseRemote.Click += btnBrowseRemote_Click;
        //
        // lblLocal
        //
        lblLocal.AutoSize = true;
        lblLocal.Location = new Point(16, 88);
        lblLocal.Name = "lblLocal";
        lblLocal.Size = new Size(300, 15);
        lblLocal.TabIndex = 3;
        lblLocal.Text = "保存先: この PC の、取得したファイルを保存するフォルダ";
        //
        // txtLocal
        //
        txtLocal.Location = new Point(16, 108);
        txtLocal.Name = "txtLocal";
        txtLocal.PlaceholderText = "例: D:\\SACLA\\Data   (右の「参照」で選べます)";
        txtLocal.Size = new Size(520, 23);
        txtLocal.TabIndex = 4;
        txtLocal.TextChanged += pathInput_Changed;
        //
        // btnBrowseLocal
        //
        btnBrowseLocal.Location = new Point(542, 106);
        btnBrowseLocal.Name = "btnBrowseLocal";
        btnBrowseLocal.Size = new Size(130, 27);
        btnBrowseLocal.TabIndex = 5;
        btnBrowseLocal.Text = "参照...";
        btnBrowseLocal.UseVisualStyleBackColor = true;
        btnBrowseLocal.Click += btnBrowseLocal_Click;
        //
        // chkSubfolder
        //
        chkSubfolder.AutoSize = true;
        chkSubfolder.Checked = true;
        chkSubfolder.CheckState = CheckState.Checked;
        chkSubfolder.Location = new Point(16, 158);
        chkSubfolder.Name = "chkSubfolder";
        chkSubfolder.Size = new Size(420, 19);
        chkSubfolder.TabIndex = 6;
        chkSubfolder.Text = "保存先の中に、サーバー側のフォルダと同じ名前のフォルダを作って分ける";
        chkSubfolder.UseVisualStyleBackColor = true;
        chkSubfolder.CheckedChanged += pathInput_Changed;
        //
        // lblEffective
        //
        lblEffective.AutoSize = true;
        lblEffective.Location = new Point(16, 207);
        lblEffective.Name = "lblEffective";
        lblEffective.Size = new Size(140, 15);
        lblEffective.TabIndex = 7;
        lblEffective.Text = "ファイルが入るフォルダ:";
        //
        // txtEffective
        //
        txtEffective.Location = new Point(162, 204);
        txtEffective.Name = "txtEffective";
        txtEffective.ReadOnly = true;
        txtEffective.Size = new Size(510, 23);
        txtEffective.TabIndex = 8;
        txtEffective.TabStop = false;
        //
        // lblEffectiveWarning
        //
        lblEffectiveWarning.ForeColor = Color.Firebrick;
        lblEffectiveWarning.Location = new Point(162, 229);
        lblEffectiveWarning.Name = "lblEffectiveWarning";
        lblEffectiveWarning.Size = new Size(510, 32);
        lblEffectiveWarning.TabIndex = 9;
        //
        // lblPattern
        //
        lblPattern.AutoSize = true;
        lblPattern.Location = new Point(16, 267);
        lblPattern.Name = "lblPattern";
        lblPattern.Size = new Size(130, 15);
        lblPattern.TabIndex = 10;
        lblPattern.Text = "取得するファイルの名前:";
        //
        // txtPattern
        //
        txtPattern.Location = new Point(160, 264);
        txtPattern.Name = "txtPattern";
        txtPattern.Size = new Size(160, 23);
        txtPattern.TabIndex = 11;
        txtPattern.Text = "*";
        //
        // lblPatternNote
        //
        lblPatternNote.AutoSize = true;
        lblPatternNote.ForeColor = SystemColors.GrayText;
        lblPatternNote.Location = new Point(328, 267);
        lblPatternNote.Name = "lblPatternNote";
        lblPatternNote.Size = new Size(300, 15);
        lblPatternNote.TabIndex = 12;
        lblPatternNote.Text = "通常は * (すべて)。絞るときは *.img のように書きます。";
        //
        // lblExclude
        //
        lblExclude.AutoSize = true;
        lblExclude.Location = new Point(16, 298);
        lblExclude.Name = "lblExclude";
        lblExclude.Size = new Size(138, 15);
        lblExclude.TabIndex = 13;
        lblExclude.Text = "取得しないファイルの名前:";
        //
        // txtExclude
        //
        txtExclude.Location = new Point(160, 295);
        txtExclude.Name = "txtExclude";
        txtExclude.Size = new Size(160, 23);
        txtExclude.TabIndex = 14;
        //
        // lblExcludeNote
        //
        lblExcludeNote.AutoSize = true;
        lblExcludeNote.ForeColor = SystemColors.GrayText;
        lblExcludeNote.Location = new Point(328, 298);
        lblExcludeNote.Name = "lblExcludeNote";
        lblExcludeNote.Size = new Size(300, 15);
        lblExcludeNote.TabIndex = 15;
        lblExcludeNote.Text = "通常は空欄。外すときは *.tmp のように書きます。";
        //
        // chkFollowLinks
        //
        chkFollowLinks.AutoSize = true;
        chkFollowLinks.Checked = true;
        chkFollowLinks.CheckState = CheckState.Checked;
        chkFollowLinks.Location = new Point(16, 326);
        chkFollowLinks.Name = "chkFollowLinks";
        chkFollowLinks.Size = new Size(420, 19);
        chkFollowLinks.TabIndex = 16;
        chkFollowLinks.Text = "シンボリックリンク (別の場所にあるファイルへの参照) も取得する";
        chkFollowLinks.UseVisualStyleBackColor = true;
        //
        // chkFollowFolderLinks
        //
        chkFollowFolderLinks.AutoSize = true;
        chkFollowFolderLinks.Location = new Point(16, 377);
        chkFollowFolderLinks.Name = "chkFollowFolderLinks";
        chkFollowFolderLinks.Size = new Size(420, 19);
        chkFollowFolderLinks.TabIndex = 17;
        chkFollowFolderLinks.Text = "フォルダへのシンボリックリンク (別の場所にあるフォルダへの参照) の中も取得する";
        chkFollowFolderLinks.UseVisualStyleBackColor = true;
        //
        // chkSince
        //
        chkSince.AutoSize = true;
        chkSince.Location = new Point(16, 428);
        chkSince.Name = "chkSince";
        chkSince.Size = new Size(260, 19);
        chkSince.TabIndex = 18;
        chkSince.Text = "指定した日時以降のファイルだけ取得する";
        chkSince.UseVisualStyleBackColor = true;
        chkSince.CheckedChanged += chkSince_CheckedChanged;
        //
        // dtpSince
        //
        dtpSince.CustomFormat = "yyyy/MM/dd HH:mm";
        dtpSince.Enabled = false;
        dtpSince.Format = DateTimePickerFormat.Custom;
        dtpSince.Location = new Point(300, 425);
        dtpSince.Name = "dtpSince";
        dtpSince.Size = new Size(150, 23);
        dtpSince.TabIndex = 19;
        dtpSince.ValueChanged += dtpSince_ValueChanged;
        //
        // lblSinceNote
        //
        lblSinceNote.AutoSize = true;
        lblSinceNote.ForeColor = SystemColors.GrayText;
        lblSinceNote.Location = new Point(34, 451);
        lblSinceNote.MaximumSize = new Size(638, 0);
        lblSinceNote.Name = "lblSinceNote";
        lblSinceNote.Size = new Size(638, 15);
        lblSinceNote.TabIndex = 90;
        lblSinceNote.Text = "通常はチェックなし (チェックすると、サーバーの更新日時が指定の日時以降のファイルだけを取得します)。";
        lblSinceNote.UseMnemonic = false;
        //
        // btnTest
        //
        btnTest.Location = new Point(16, 492);
        btnTest.Name = "btnTest";
        btnTest.Size = new Size(170, 30);
        btnTest.TabIndex = 20;
        btnTest.Text = "接続と保存先をテスト";
        btnTest.UseVisualStyleBackColor = true;
        btnTest.Click += btnTest_Click;
        //
        // lblTestNote
        //
        lblTestNote.ForeColor = SystemColors.GrayText;
        lblTestNote.Location = new Point(196, 491);
        lblTestNote.Name = "lblTestNote";
        lblTestNote.Size = new Size(476, 34);
        lblTestNote.TabIndex = 21;
        lblTestNote.Text = "いまの入力で、サーバーにつながるか、保存先に書けるかを確かめます (設定は保存しません)。";
        //
        // tabWatch
        //
        tabWatch.Controls.Add(lblInterval);
        tabWatch.Controls.Add(numInterval);
        tabWatch.Controls.Add(lblSeconds);
        tabWatch.Controls.Add(lblIntervalNote);
        tabWatch.Controls.Add(grpComplete);
        tabWatch.Controls.Add(grpTransfer);
        tabWatch.Controls.Add(grpWatchRare);
        tabWatch.Location = new Point(4, 24);
        tabWatch.Name = "tabWatch";
        tabWatch.AutoScroll = true;
        tabWatch.Padding = new Padding(3);
        tabWatch.Size = new Size(588, 404);
        tabWatch.TabIndex = 2;
        tabWatch.Text = "監視と転送";
        tabWatch.UseVisualStyleBackColor = true;
        //
        // lblInterval
        //
        lblInterval.AutoSize = true;
        lblInterval.Location = new Point(24, 19);
        lblInterval.Name = "lblInterval";
        lblInterval.Size = new Size(58, 15);
        lblInterval.TabIndex = 0;
        lblInterval.Text = "監視間隔:";
        //
        // numInterval
        //
        numInterval.Location = new Point(108, 16);
        numInterval.Maximum = new decimal(new int[] { 3600, 0, 0, 0 });
        numInterval.Minimum = new decimal(new int[] { 1, 0, 0, 0 });
        numInterval.Name = "numInterval";
        numInterval.Size = new Size(70, 23);
        numInterval.TabIndex = 1;
        numInterval.Value = new decimal(new int[] { 5, 0, 0, 0 });
        //
        // lblSeconds
        //
        lblSeconds.AutoSize = true;
        lblSeconds.Location = new Point(184, 19);
        lblSeconds.Name = "lblSeconds";
        lblSeconds.Size = new Size(250, 15);
        lblSeconds.TabIndex = 2;
        lblSeconds.Text = "秒ごとに、サーバー側のフォルダを調べ直す";
        //
        // lblIntervalNote
        //
        lblIntervalNote.ForeColor = SystemColors.GrayText;
        lblIntervalNote.Location = new Point(440, 19);
        lblIntervalNote.Name = "lblIntervalNote";
        lblIntervalNote.Size = new Size(236, 17);
        lblIntervalNote.TabIndex = 20;
        lblIntervalNote.Text = "通常は 5 秒 (短いほど早く届きます)";
        //
        // grpComplete
        //
        grpComplete.Controls.Add(lblStability);
        grpComplete.Controls.Add(numStability);
        grpComplete.Controls.Add(lblStabilityUnit);
        grpComplete.Controls.Add(lblExpected);
        grpComplete.Controls.Add(cmbExpected);
        grpComplete.Controls.Add(lblExpectedUnit);
        grpComplete.Controls.Add(chkEmpty);
        grpComplete.Controls.Add(chkUniform);
        grpComplete.Controls.Add(chkAutoRefetch);
        grpComplete.Controls.Add(lblAutoRefetchNote);
        grpComplete.Controls.Add(lblStabilityNote);
        grpComplete.Controls.Add(lblExpectedNote);
        grpComplete.Controls.Add(lblEmptyNote);
        grpComplete.Controls.Add(lblUniformNote);
        grpComplete.Location = new Point(12, 46);
        grpComplete.Name = "grpComplete";
        grpComplete.Size = new Size(664, 186);
        grpComplete.TabIndex = 3;
        grpComplete.TabStop = false;
        grpComplete.Text = "書き込みが終わったファイルの見分け方";
        //
        // lblStability
        //
        lblStability.AutoSize = true;
        lblStability.Location = new Point(12, 27);
        lblStability.Name = "lblStability";
        lblStability.Size = new Size(58, 15);
        lblStability.TabIndex = 0;
        lblStability.Text = "安定待ち:";
        //
        // numStability
        //
        numStability.DecimalPlaces = 1;
        numStability.Increment = new decimal(new int[] { 5, 0, 0, 65536 });
        numStability.Location = new Point(96, 24);
        numStability.Maximum = new decimal(new int[] { 600, 0, 0, 0 });
        numStability.Name = "numStability";
        numStability.Size = new Size(70, 23);
        numStability.TabIndex = 1;
        numStability.Value = new decimal(new int[] { 2, 0, 0, 0 });
        //
        // lblStabilityUnit
        //
        lblStabilityUnit.AutoSize = true;
        lblStabilityUnit.Location = new Point(172, 27);
        lblStabilityUnit.Name = "lblStabilityUnit";
        lblStabilityUnit.Size = new Size(312, 15);
        lblStabilityUnit.TabIndex = 2;
        lblStabilityUnit.Text = "秒 (サイズと更新日時がこの間変わらなければ完成とみなす)";
        //
        // lblExpected
        //
        lblExpected.AutoSize = true;
        lblExpected.Location = new Point(12, 58);
        lblExpected.Name = "lblExpected";
        lblExpected.Size = new Size(66, 15);
        lblExpected.TabIndex = 3;
        lblExpected.Text = "期待サイズ:";
        //
        // cmbExpected
        //
        cmbExpected.FormattingEnabled = true;
        cmbExpected.Items.AddRange(new object[] { "", "14749696 (8 bit)", "29495296 (16 bit)", "58986496 (32 bit)" });
        cmbExpected.Location = new Point(96, 55);
        cmbExpected.Name = "cmbExpected";
        cmbExpected.Size = new Size(150, 23);
        cmbExpected.TabIndex = 4;
        cmbExpected.TextChanged += dependency_Changed;
        cmbExpected.SelectedIndexChanged += dependency_Changed;
        //
        // lblExpectedUnit
        //
        lblExpectedUnit.AutoSize = true;
        lblExpectedUnit.Location = new Point(254, 58);
        lblExpectedUnit.Name = "lblExpectedUnit";
        lblExpectedUnit.Size = new Size(140, 15);
        lblExpectedUnit.TabIndex = 5;
        lblExpectedUnit.Text = "バイト (空欄 = 指定しない)";
        //
        // chkEmpty
        //
        chkEmpty.AutoSize = true;
        chkEmpty.Checked = true;
        chkEmpty.CheckState = CheckState.Checked;
        chkEmpty.Location = new Point(96, 86);
        chkEmpty.Name = "chkEmpty";
        chkEmpty.Size = new Size(280, 19);
        chkEmpty.TabIndex = 6;
        chkEmpty.Text = "空 (0 バイト) のファイルは、書き込み前とみなして待つ";
        chkEmpty.UseVisualStyleBackColor = true;
        //
        // chkUniform
        //
        chkUniform.AutoSize = true;
        chkUniform.Checked = true;
        chkUniform.CheckState = CheckState.Checked;
        chkUniform.Location = new Point(96, 111);
        chkUniform.Name = "chkUniform";
        chkUniform.Size = new Size(350, 19);
        chkUniform.TabIndex = 7;
        chkUniform.Text = "ファイルの大きさがそろっている (小さいものは途中とみて長く待つ)";
        chkUniform.UseVisualStyleBackColor = true;
        //
        // chkAutoRefetch
        //
        chkAutoRefetch.AutoSize = true;
        chkAutoRefetch.Checked = true;
        chkAutoRefetch.CheckState = CheckState.Checked;
        chkAutoRefetch.Location = new Point(96, 136);
        chkAutoRefetch.Name = "chkAutoRefetch";
        chkAutoRefetch.Size = new Size(400, 19);
        chkAutoRefetch.TabIndex = 8;
        chkAutoRefetch.Text = "取得した後でサーバー側の内容が変わった画像を、自動で取り直す";
        chkAutoRefetch.UseVisualStyleBackColor = true;
        //
        // lblAutoRefetchNote
        //
        lblAutoRefetchNote.AutoSize = true;
        lblAutoRefetchNote.ForeColor = SystemColors.GrayText;
        lblAutoRefetchNote.Location = new Point(114, 159);
        lblAutoRefetchNote.Name = "lblAutoRefetchNote";
        lblAutoRefetchNote.Size = new Size(520, 15);
        lblAutoRefetchNote.TabIndex = 9;
        lblAutoRefetchNote.Text = "通常はチェック (古いファイルは消さずに退避します)。外すと、知らせるだけにします。";
        //
        // grpTransfer
        //
        grpTransfer.Controls.Add(lblOrder);
        grpTransfer.Controls.Add(cmbOrder);
        grpTransfer.Controls.Add(lblConcurrency);
        grpTransfer.Controls.Add(numConcurrency);
        grpTransfer.Controls.Add(lblConnections);
        grpTransfer.Controls.Add(numConnections);
        grpTransfer.Controls.Add(lblTotal);
        grpTransfer.Controls.Add(lblConnectionsNote);
        grpTransfer.Controls.Add(lblOrderNote);
        grpTransfer.Location = new Point(12, 238);
        grpTransfer.Name = "grpTransfer";
        grpTransfer.Size = new Size(664, 126);
        grpTransfer.TabIndex = 4;
        grpTransfer.TabStop = false;
        grpTransfer.Text = "転送";
        //
        // grpWatchRare
        //
        grpWatchRare.Controls.Add(chkFastListing);
        grpWatchRare.Controls.Add(chkPredictNames);
        grpWatchRare.Controls.Add(chkNameOnlyListing);
        grpWatchRare.Controls.Add(lblWatchRareNote);
        grpWatchRare.Location = new Point(12, 370);
        grpWatchRare.Name = "grpWatchRare";
        grpWatchRare.Size = new Size(664, 114);
        grpWatchRare.TabIndex = 5;
        grpWatchRare.TabStop = false;
        grpWatchRare.Text = "ふだんは変えない設定";
        //
        // chkPredictNames
        //
        chkPredictNames.AutoSize = true;
        chkPredictNames.Checked = true;
        chkPredictNames.CheckState = CheckState.Checked;
        chkPredictNames.Location = new Point(12, 42);
        chkPredictNames.Name = "chkPredictNames";
        chkPredictNames.Size = new Size(640, 19);
        chkPredictNames.TabIndex = 1;
        chkPredictNames.Text = "サーバーのフォルダの確認が遅いときは、名前を予測して新しい画像を先に探す";
        chkPredictNames.UseVisualStyleBackColor = true;
        //
        // chkNameOnlyListing
        //
        chkNameOnlyListing.Checked = true;
        chkNameOnlyListing.CheckAlign = ContentAlignment.TopLeft;
        chkNameOnlyListing.CheckState = CheckState.Checked;
        chkNameOnlyListing.Location = new Point(12, 64);
        chkNameOnlyListing.Name = "chkNameOnlyListing";
        chkNameOnlyListing.Size = new Size(640, 20);
        chkNameOnlyListing.TabIndex = 2;
        chkNameOnlyListing.Text = "サーバーのフォルダの確認が遅いときは、サーバーで名前だけの一覧を取り出すコマンド (ls など、読み取りだけ) を使う";
        chkNameOnlyListing.TextAlign = ContentAlignment.TopLeft;
        chkNameOnlyListing.UseVisualStyleBackColor = true;
        //
        // lblOrder
        //
        lblOrder.AutoSize = true;
        lblOrder.Location = new Point(12, 27);
        lblOrder.Name = "lblOrder";
        lblOrder.Size = new Size(70, 15);
        lblOrder.TabIndex = 0;
        lblOrder.Text = "転送の順序:";
        //
        // cmbOrder
        //
        cmbOrder.DropDownStyle = ComboBoxStyle.DropDownList;
        cmbOrder.FormattingEnabled = true;
        cmbOrder.Items.AddRange(new object[] { "古いものを優先 (おすすめ)", "新しいものを優先" });
        cmbOrder.Location = new Point(96, 24);
        cmbOrder.Name = "cmbOrder";
        cmbOrder.Size = new Size(190, 23);
        cmbOrder.TabIndex = 1;
        cmbOrder.SelectedIndexChanged += dependency_Changed;
        //
        // lblConcurrency
        //
        lblConcurrency.AutoSize = true;
        lblConcurrency.Location = new Point(12, 62);
        lblConcurrency.Name = "lblConcurrency";
        lblConcurrency.Size = new Size(150, 15);
        lblConcurrency.TabIndex = 2;
        lblConcurrency.Text = "1 接続あたりの同時転送数:";
        //
        // numConcurrency
        //
        numConcurrency.Location = new Point(176, 59);
        numConcurrency.Maximum = new decimal(new int[] { 64, 0, 0, 0 });
        numConcurrency.Minimum = new decimal(new int[] { 1, 0, 0, 0 });
        numConcurrency.Name = "numConcurrency";
        numConcurrency.Size = new Size(56, 23);
        numConcurrency.TabIndex = 3;
        numConcurrency.Value = new decimal(new int[] { 1, 0, 0, 0 });
        numConcurrency.ValueChanged += transfer_Changed;
        //
        // lblConnections
        //
        lblConnections.AutoSize = true;
        lblConnections.Location = new Point(250, 62);
        lblConnections.Name = "lblConnections";
        lblConnections.Size = new Size(110, 15);
        lblConnections.TabIndex = 4;
        lblConnections.Text = "× 転送用の接続数:";
        //
        // numConnections
        //
        numConnections.Location = new Point(368, 59);
        numConnections.Maximum = new decimal(new int[] { 8, 0, 0, 0 });
        numConnections.Minimum = new decimal(new int[] { 1, 0, 0, 0 });
        numConnections.Name = "numConnections";
        numConnections.Size = new Size(50, 23);
        numConnections.TabIndex = 5;
        numConnections.Value = new decimal(new int[] { 1, 0, 0, 0 });
        numConnections.ValueChanged += transfer_Changed;
        //
        // lblTotal
        //
        lblTotal.AutoSize = true;
        lblTotal.Location = new Point(428, 62);
        lblTotal.Name = "lblTotal";
        lblTotal.Size = new Size(110, 15);
        lblTotal.TabIndex = 6;
        lblTotal.Text = "= 最大 1 件を同時に";
        //
        // lblConnectionsNote
        //
        lblConnectionsNote.AutoSize = true;
        lblConnectionsNote.ForeColor = SystemColors.GrayText;
        lblConnectionsNote.Location = new Point(12, 88);
        lblConnectionsNote.Name = "lblConnectionsNote";
        lblConnectionsNote.Size = new Size(640, 34);
        lblConnectionsNote.TabIndex = 7;
        lblConnectionsNote.Text = "このほかに監視用の接続を 1 本使います。サーバーの接続数の制限に従ってください。";
        //
        // chkFastListing
        //
        chkFastListing.AutoSize = true;
        chkFastListing.Checked = true;
        chkFastListing.CheckState = CheckState.Checked;
        chkFastListing.Location = new Point(12, 20);
        chkFastListing.Name = "chkFastListing";
        chkFastListing.Size = new Size(300, 19);
        chkFastListing.TabIndex = 0;
        chkFastListing.Text = "一覧取得を高速化する (うまく動かないときは外す)";
        chkFastListing.UseVisualStyleBackColor = true;
        //
        // tabDisplay
        //
        tabDisplay.Controls.Add(lblViewer);
        tabDisplay.Controls.Add(txtViewer);
        tabDisplay.Controls.Add(btnViewerBrowse);
        tabDisplay.Controls.Add(lblViewerNote);
        tabDisplay.Controls.Add(chkAlwaysOnTop);
        tabDisplay.Controls.Add(lblAlwaysOnTopNote);
        tabDisplay.Controls.Add(chkPreventSleep);
        tabDisplay.Controls.Add(lblPreventSleepNote);
        tabDisplay.Location = new Point(4, 24);
        tabDisplay.Name = "tabDisplay";
        tabDisplay.AutoScroll = true;
        tabDisplay.Padding = new Padding(3);
        tabDisplay.Size = new Size(588, 404);
        tabDisplay.TabIndex = 3;
        tabDisplay.Text = "表示";
        tabDisplay.UseVisualStyleBackColor = true;
        //
        // lblViewer
        //
        lblViewer.AutoSize = true;
        lblViewer.Location = new Point(16, 21);
        lblViewer.Name = "lblViewer";
        lblViewer.Size = new Size(98, 15);
        lblViewer.TabIndex = 0;
        lblViewer.Text = "画像を開くアプリ:";
        //
        // txtViewer
        //
        txtViewer.Location = new Point(136, 18);
        txtViewer.Name = "txtViewer";
        txtViewer.PlaceholderText = "空欄なら、Windows で関連付けられたアプリで開きます";
        txtViewer.Size = new Size(334, 23);
        txtViewer.TabIndex = 1;
        //
        // btnViewerBrowse
        //
        btnViewerBrowse.Location = new Point(476, 16);
        btnViewerBrowse.Name = "btnViewerBrowse";
        btnViewerBrowse.Size = new Size(82, 27);
        btnViewerBrowse.TabIndex = 2;
        btnViewerBrowse.Text = "参照...";
        btnViewerBrowse.UseVisualStyleBackColor = true;
        btnViewerBrowse.Click += btnViewerBrowse_Click;
        //
        // lblViewerNote
        //
        lblViewerNote.AutoSize = true;
        lblViewerNote.ForeColor = SystemColors.GrayText;
        lblViewerNote.Location = new Point(136, 46);
        lblViewerNote.Name = "lblViewerNote";
        lblViewerNote.Size = new Size(520, 15);
        lblViewerNote.TabIndex = 3;
        lblViewerNote.Text = "通常は空欄。小窓の [最新画像を開く] で使うアプリを指定します。";
        //
        // chkAlwaysOnTop
        //
        chkAlwaysOnTop.AutoSize = true;
        chkAlwaysOnTop.Location = new Point(16, 90);
        chkAlwaysOnTop.Name = "chkAlwaysOnTop";
        chkAlwaysOnTop.Size = new Size(300, 19);
        chkAlwaysOnTop.TabIndex = 4;
        chkAlwaysOnTop.Text = "小窓を、ほかのウィンドウより常に手前に表示する";
        chkAlwaysOnTop.UseVisualStyleBackColor = true;
        //
        // lblAlwaysOnTopNote
        //
        lblAlwaysOnTopNote.AutoSize = true;
        lblAlwaysOnTopNote.ForeColor = SystemColors.GrayText;
        lblAlwaysOnTopNote.Location = new Point(34, 113);
        lblAlwaysOnTopNote.Name = "lblAlwaysOnTopNote";
        lblAlwaysOnTopNote.Size = new Size(400, 15);
        lblAlwaysOnTopNote.TabIndex = 5;
        lblAlwaysOnTopNote.Text = "小窓が測定ソフトの上に重なって見えます。邪魔なときは外してください。";
        //
        // chkPreventSleep
        //
        chkPreventSleep.AutoSize = true;
        chkPreventSleep.Checked = true;
        chkPreventSleep.CheckState = CheckState.Checked;
        chkPreventSleep.Location = new Point(16, 148);
        chkPreventSleep.Name = "chkPreventSleep";
        chkPreventSleep.Size = new Size(260, 19);
        chkPreventSleep.TabIndex = 6;
        chkPreventSleep.Text = "監視中は PC をスリープさせない";
        chkPreventSleep.UseVisualStyleBackColor = true;
        //
        // lblPreventSleepNote
        //
        lblPreventSleepNote.ForeColor = SystemColors.GrayText;
        lblPreventSleepNote.Location = new Point(34, 171);
        lblPreventSleepNote.Name = "lblPreventSleepNote";
        lblPreventSleepNote.Size = new Size(640, 34);
        lblPreventSleepNote.TabIndex = 7;
        lblPreventSleepNote.Text = "通常はチェック。PC の自動スリープを防ぎます (ふたを閉じたときや電源ボタンでのスリープは防げません)。";
        //
        // lblHostNote
        //
        lblHostNote.AutoSize = true;
        lblHostNote.ForeColor = SystemColors.GrayText;
        lblHostNote.Location = new Point(136, 44);
        lblHostNote.MaximumSize = new Size(330, 0);
        lblHostNote.Name = "lblHostNote";
        lblHostNote.Size = new Size(330, 15);
        lblHostNote.TabIndex = 90;
        lblHostNote.Text = "施設から案内された名前 (例: xhpcfep.hpc.spring8.or.jp)";
        lblHostNote.UseMnemonic = false;
        //
        // lblPortNote
        //
        lblPortNote.AutoSize = true;
        lblPortNote.ForeColor = SystemColors.GrayText;
        lblPortNote.Location = new Point(474, 44);
        lblPortNote.MaximumSize = new Size(200, 0);
        lblPortNote.Name = "lblPortNote";
        lblPortNote.Size = new Size(200, 15);
        lblPortNote.TabIndex = 90;
        lblPortNote.Text = "通常は 22";
        lblPortNote.UseMnemonic = false;
        //
        // lblUserNote
        //
        lblUserNote.AutoSize = true;
        lblUserNote.ForeColor = SystemColors.GrayText;
        lblUserNote.Location = new Point(344, 73);
        lblUserNote.MaximumSize = new Size(340, 0);
        lblUserNote.Name = "lblUserNote";
        lblUserNote.Size = new Size(340, 15);
        lblUserNote.TabIndex = 90;
        lblUserNote.Text = "WinSCP と同じユーザー名 (大文字と小文字を区別します)";
        lblUserNote.UseMnemonic = false;
        //
        // lblRemoteNote
        //
        lblRemoteNote.AutoSize = true;
        lblRemoteNote.ForeColor = SystemColors.GrayText;
        lblRemoteNote.Location = new Point(16, 62);
        lblRemoteNote.MaximumSize = new Size(656, 0);
        lblRemoteNote.Name = "lblRemoteNote";
        lblRemoteNote.Size = new Size(656, 15);
        lblRemoteNote.TabIndex = 90;
        lblRemoteNote.Text = "まだ無いフォルダも指定できます。できるまで待ちます。";
        lblRemoteNote.UseMnemonic = false;
        //
        // lblLocalNote
        //
        lblLocalNote.AutoSize = true;
        lblLocalNote.ForeColor = SystemColors.GrayText;
        lblLocalNote.Location = new Point(16, 134);
        lblLocalNote.MaximumSize = new Size(656, 0);
        lblLocalNote.Name = "lblLocalNote";
        lblLocalNote.Size = new Size(656, 15);
        lblLocalNote.TabIndex = 90;
        lblLocalNote.Text = "空き容量の多いドライブを選んでください (30 MB の画像が 3 秒に 1 枚なら、1 時間で約 36 GB)。";
        lblLocalNote.UseMnemonic = false;
        //
        // lblSubfolderNote
        //
        lblSubfolderNote.AutoSize = true;
        lblSubfolderNote.ForeColor = SystemColors.GrayText;
        lblSubfolderNote.Location = new Point(34, 179);
        lblSubfolderNote.MaximumSize = new Size(638, 0);
        lblSubfolderNote.Name = "lblSubfolderNote";
        lblSubfolderNote.Size = new Size(638, 15);
        lblSubfolderNote.TabIndex = 90;
        lblSubfolderNote.Text = "通常はチェック (取得元ごとにフォルダを分け、別の取得元の画像と混ぜません)。";
        lblSubfolderNote.UseMnemonic = false;
        //
        // lblFollowLinksNote
        //
        lblFollowLinksNote.AutoSize = true;
        lblFollowLinksNote.ForeColor = SystemColors.GrayText;
        lblFollowLinksNote.Location = new Point(34, 347);
        lblFollowLinksNote.MaximumSize = new Size(638, 0);
        lblFollowLinksNote.Name = "lblFollowLinksNote";
        lblFollowLinksNote.Size = new Size(638, 15);
        lblFollowLinksNote.TabIndex = 90;
        lblFollowLinksNote.Text = "通常はチェック (フォルダの中身がシンボリックリンクでも取得します)。";
        lblFollowLinksNote.UseMnemonic = false;
        //
        // lblFollowFolderLinksNote
        //
        lblFollowFolderLinksNote.AutoSize = true;
        lblFollowFolderLinksNote.ForeColor = SystemColors.GrayText;
        lblFollowFolderLinksNote.Location = new Point(34, 398);
        lblFollowFolderLinksNote.MaximumSize = new Size(638, 0);
        lblFollowFolderLinksNote.Name = "lblFollowFolderLinksNote";
        lblFollowFolderLinksNote.Size = new Size(638, 15);
        lblFollowFolderLinksNote.TabIndex = 90;
        lblFollowFolderLinksNote.Text = "通常はチェックなし (チェックすると、フォルダへのシンボリックリンクの中のファイルも取得します)。";
        lblFollowFolderLinksNote.UseMnemonic = false;
        //
        // lblStabilityNote
        //
        lblStabilityNote.AutoSize = true;
        lblStabilityNote.ForeColor = SystemColors.GrayText;
        lblStabilityNote.Location = new Point(492, 27);
        lblStabilityNote.MaximumSize = new Size(160, 0);
        lblStabilityNote.Name = "lblStabilityNote";
        lblStabilityNote.Size = new Size(160, 15);
        lblStabilityNote.TabIndex = 90;
        lblStabilityNote.Text = "通常は 2 秒";
        lblStabilityNote.UseMnemonic = false;
        //
        // lblExpectedNote
        //
        lblExpectedNote.AutoSize = true;
        lblExpectedNote.ForeColor = SystemColors.GrayText;
        lblExpectedNote.Location = new Point(402, 58);
        lblExpectedNote.MaximumSize = new Size(250, 0);
        lblExpectedNote.Name = "lblExpectedNote";
        lblExpectedNote.Size = new Size(250, 15);
        lblExpectedNote.TabIndex = 90;
        lblExpectedNote.Text = "画像の大きさが決まっているときだけ入力します。";
        lblExpectedNote.UseMnemonic = false;
        //
        // lblEmptyNote
        //
        lblEmptyNote.AutoSize = true;
        lblEmptyNote.ForeColor = SystemColors.GrayText;
        lblEmptyNote.Location = new Point(420, 88);
        lblEmptyNote.MaximumSize = new Size(232, 0);
        lblEmptyNote.Name = "lblEmptyNote";
        lblEmptyNote.Size = new Size(232, 15);
        lblEmptyNote.TabIndex = 90;
        lblEmptyNote.Text = "通常はチェック";
        lblEmptyNote.UseMnemonic = false;
        //
        // lblUniformNote
        //
        lblUniformNote.AutoSize = true;
        lblUniformNote.ForeColor = SystemColors.GrayText;
        lblUniformNote.Location = new Point(452, 113);
        lblUniformNote.MaximumSize = new Size(206, 0);
        lblUniformNote.Name = "lblUniformNote";
        lblUniformNote.Size = new Size(206, 15);
        lblUniformNote.TabIndex = 90;
        lblUniformNote.Text = "通常はチェック (まちまちなら外します)";
        lblUniformNote.UseMnemonic = false;
        //
        // lblOrderNote
        //
        lblOrderNote.ForeColor = SystemColors.GrayText;
        lblOrderNote.Location = new Point(296, 20);
        lblOrderNote.Name = "lblOrderNote";
        lblOrderNote.Size = new Size(360, 34);
        lblOrderNote.TabIndex = 90;
        lblOrderNote.Text = "";
        lblOrderNote.UseMnemonic = false;
        //
        // lblWatchRareNote
        //
        lblWatchRareNote.AutoSize = true;
        lblWatchRareNote.ForeColor = SystemColors.GrayText;
        lblWatchRareNote.Location = new Point(12, 90);
        lblWatchRareNote.MaximumSize = new Size(640, 0);
        lblWatchRareNote.Name = "lblWatchRareNote";
        lblWatchRareNote.Size = new Size(640, 15);
        lblWatchRareNote.TabIndex = 90;
        lblWatchRareNote.Text = "どれも通常はチェック (うまく動かないときだけ外します)。";
        lblWatchRareNote.UseMnemonic = false;
        //
        // btnSave
        //
        btnSave.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        btnSave.Location = new Point(510, 617);
        btnSave.Name = "btnSave";
        btnSave.Size = new Size(96, 28);
        btnSave.TabIndex = 2;
        btnSave.Text = "保存";
        btnSave.UseVisualStyleBackColor = true;
        btnSave.Click += btnSave_Click;
        //
        // btnCancel
        //
        btnCancel.DialogResult = DialogResult.Cancel;
        btnCancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        btnCancel.Location = new Point(612, 617);
        btnCancel.Name = "btnCancel";
        btnCancel.Size = new Size(96, 28);
        btnCancel.TabIndex = 3;
        btnCancel.Text = "キャンセル";
        btnCancel.UseVisualStyleBackColor = true;
        //
        // btnManual
        //
        btnManual.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        btnManual.Location = new Point(12, 617);
        btnManual.Name = "btnManual";
        btnManual.Size = new Size(110, 28);
        btnManual.TabIndex = 4;
        btnManual.Text = "説明書を開く";
        btnManual.UseVisualStyleBackColor = true;
        btnManual.Click += btnManual_Click;
        //
        // folderBrowserDialog
        //
        folderBrowserDialog.Description = "取得した画像を保存するフォルダを選んでください";
        folderBrowserDialog.UseDescriptionForTitle = true;
        //
        // SettingsForm
        //
        AcceptButton = btnSave;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        CancelButton = btnCancel;
        ClientSize = new Size(720, 657);
        Controls.Add(lblBanner);
        Controls.Add(tabControl);
        Controls.Add(btnSave);
        Controls.Add(btnCancel);
        Controls.Add(btnManual);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        Name = "SettingsForm";
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        Text = "設定 — SftpWatcher";
        FormClosing += SettingsForm_FormClosing;
        tabControl.ResumeLayout(false);
        tabConnection.ResumeLayout(false);
        tabConnection.PerformLayout();
        ((System.ComponentModel.ISupportInitialize)numPort).EndInit();
        grpRare.ResumeLayout(false);
        grpRare.PerformLayout();
        tabFolders.ResumeLayout(false);
        tabFolders.PerformLayout();
        tabWatch.ResumeLayout(false);
        tabWatch.PerformLayout();
        ((System.ComponentModel.ISupportInitialize)numInterval).EndInit();
        grpComplete.ResumeLayout(false);
        grpComplete.PerformLayout();
        ((System.ComponentModel.ISupportInitialize)numStability).EndInit();
        grpTransfer.ResumeLayout(false);
        grpTransfer.PerformLayout();
        grpWatchRare.ResumeLayout(false);
        grpWatchRare.PerformLayout();
        ((System.ComponentModel.ISupportInitialize)numConcurrency).EndInit();
        ((System.ComponentModel.ISupportInitialize)numConnections).EndInit();
        tabDisplay.ResumeLayout(false);
        tabDisplay.PerformLayout();
        ResumeLayout(false);
    }

    #endregion

    private Label lblBanner;
    private TabControl tabControl;
    private TabPage tabConnection;
    private Label lblHost;
    private TextBox txtHost;
    private Label lblPort;
    private NumericUpDown numPort;
    private Label lblUser;
    private TextBox txtUser;
    private Label lblPassword;
    private TextBox txtPassword;
    private CheckBox chkSavePassword;
    private Label lblPasswordNote;
    private Label lblKey;
    private TextBox txtKey;
    private Button btnKeyBrowse;
    private Label lblPassphrase;
    private TextBox txtPassphrase;
    private Label lblPassphraseNote;
    private Label lblKeyNote;
    private Label lblHostKeys;
    private TextBox txtHostKeys;
    private Label lblHostKeysNote;
    private Label lblNoCredentials;
    private GroupBox grpRare;
    private Label lblSharing;
    private ComboBox cmbSharing;
    private Label lblSharingNote;
    private Label lblPrompts;
    private Label lblPromptsCount;
    private Button btnForgetPrompts;
    private TabPage tabFolders;
    private Label lblRemote;
    private TextBox txtRemote;
    private Button btnBrowseRemote;
    private Label lblLocal;
    private TextBox txtLocal;
    private Button btnBrowseLocal;
    private CheckBox chkSubfolder;
    private Label lblEffective;
    private TextBox txtEffective;
    private Label lblEffectiveWarning;
    private Label lblPattern;
    private TextBox txtPattern;
    private Label lblPatternNote;
    private Label lblExclude;
    private TextBox txtExclude;
    private Label lblExcludeNote;
    private CheckBox chkFollowLinks;
    private CheckBox chkFollowFolderLinks;
    private Button btnTest;
    private Label lblTestNote;
    private TabPage tabWatch;
    private Label lblInterval;
    private NumericUpDown numInterval;
    private Label lblSeconds;
    private Label lblIntervalNote;
    private GroupBox grpComplete;
    private Label lblStability;
    private NumericUpDown numStability;
    private Label lblStabilityUnit;
    private Label lblExpected;
    private ComboBox cmbExpected;
    private Label lblExpectedUnit;
    private CheckBox chkEmpty;
    private CheckBox chkUniform;
    private CheckBox chkAutoRefetch;
    private Label lblAutoRefetchNote;
    private GroupBox grpTransfer;
    private Label lblOrder;
    private ComboBox cmbOrder;
    private Label lblConcurrency;
    private NumericUpDown numConcurrency;
    private Label lblConnections;
    private NumericUpDown numConnections;
    private Label lblTotal;
    private Label lblConnectionsNote;
    private CheckBox chkFastListing;
    private GroupBox grpWatchRare;
    private CheckBox chkPredictNames;
    private CheckBox chkNameOnlyListing;
    private TabPage tabDisplay;
    private Label lblViewer;
    private TextBox txtViewer;
    private Button btnViewerBrowse;
    private Label lblViewerNote;
    private CheckBox chkAlwaysOnTop;
    private Label lblAlwaysOnTopNote;
    private CheckBox chkPreventSleep;
    private Label lblPreventSleepNote;
    private Button btnSave;
    private Button btnCancel;
    private Button btnManual;
    private ToolTip toolTip;
    private OpenFileDialog openFileDialog;
    private FolderBrowserDialog folderBrowserDialog;
    private Label lblHostNote;
    private Label lblPortNote;
    private Label lblUserNote;
    private Label lblRemoteNote;
    private Label lblLocalNote;
    private Label lblSubfolderNote;
    private Label lblFollowLinksNote;
    private Label lblFollowFolderLinksNote;
    private CheckBox chkSince;
    private DateTimePicker dtpSince;
    private Label lblSinceNote;
    private Label lblStabilityNote;
    private Label lblExpectedNote;
    private Label lblEmptyNote;
    private Label lblUniformNote;
    private Label lblOrderNote;
    private Label lblWatchRareNote;
}
