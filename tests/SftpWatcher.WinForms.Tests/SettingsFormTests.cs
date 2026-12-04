using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>画面の部品は、作ったスレッド (STA) の上でだけ触れる。</summary>
internal static class Sta
{
    public static void Run(Action body, int timeoutSeconds = 20)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(timeoutSeconds)), "時間内に終わりませんでした。");
        if (error is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    public static T Find<T>(this Control root, string name) where T : Control => (T)root.Controls.Find(name, searchAllChildren: true).Single();
}

/// <summary>設定画面を、表示せずに (部品を直接操作して) 確かめる。</summary>
public sealed class SettingsFormTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();

    public void Dispose() => _dir.Dispose();

    private string SettingsFile => _dir.File("settings.json");

    private SettingsStore StoreWith(Action<AppSettings>? configure = null)
    {
        var settings = new AppSettings
        {
            Host = "host-a", Port = 22, UserName = "user", RemotePath = "/data/run1", LocalDirectory = @"D:\Data",
            ScanIntervalSeconds = 7, StabilitySeconds = 3.5, ExpectedFileSize = 29495296, TreatEmptyAsIncomplete = false,
            UniformFileSize = false, TransferConcurrency = 4, TransferConnections = 2, TransferOrder = TransferOrder.OldestFirst,
            FastListing = false, FollowSymlinks = false, FollowFolderLinks = true, LocalSubfolder = false, FilePattern = "*.tif", ExcludePattern = "*.tmp", AlwaysOnTop = true,
            AutoRefetchChanged = false,
        };
        settings.TrustedHostKeys["host-a:22"] = ["SHA256:aaa"];
        settings.TrustedHostKeys["host-b:22"] = ["SHA256:bbb"];
        configure?.Invoke(settings);
        var store = new SettingsStore(SettingsFile);
        Assert.True(store.Commit(settings).Ok);
        return store;
    }

    private SettingsForm Open(SettingsStore store, SessionSecrets secrets, bool watching = false, IWatcherLog? log = null) =>
        new(store, secrets, _remote, log ?? NullLog.Instance, watching);

    [Fact]
    public void 全項目が画面との間で往復する() => Sta.Run(() =>
    {
        var store = StoreWith();
        var before = store.Current.Clone();
        using var form = Open(store, new SessionSecrets());

        // 既定値と違う値が、画面に出ている。
        Assert.False(form.Find<CheckBox>("chkAutoRefetch").Checked);
        Assert.True(form.Find<CheckBox>("chkFollowFolderLinks").Checked);

        // 何も触らなければ、読み出した内容は開いたときの設定と同じで、未保存の変更も無い。
        Assert.True(SettingsRules.SameContent(before, form.ReadDraft(out var problems)));
        Assert.Empty(problems);
        Assert.False(form.IsDirty());

        // そのまま保存しても、設定の中身は変わらない (落とした項目が無い)。
        var result = form.TrySave(out var saveProblems);
        Assert.Empty(saveProblems);
        Assert.True(result!.Ok);
        Assert.True(SettingsRules.SameContent(before, new SettingsStore(SettingsFile).Load().Settings));
    });

    [Fact]
    public void 自動の取り直しのスイッチを切り替えて保存できる() => Sta.Run(() =>
    {
        // 既定は有効。
        var store = new SettingsStore(SettingsFile);
        store.Load();
        using (var form = Open(store, new SessionSecrets()))
        {
            var check = form.Find<CheckBox>("chkAutoRefetch");
            Assert.True(check.Checked);
            check.Checked = false;
            Assert.True(form.IsDirty());
            Assert.True(form.TrySave(out _)!.Ok);
        }

        Assert.False(new SettingsStore(SettingsFile).Load().Settings.AutoRefetchChanged);
        Assert.Contains("\"AutoRefetchChanged\": false", File.ReadAllText(SettingsFile));

        using (var form = Open(store, new SessionSecrets()))
        {
            var check = form.Find<CheckBox>("chkAutoRefetch");
            Assert.False(check.Checked);
            check.Checked = true;
            Assert.True(form.TrySave(out _)!.Ok);
        }

        Assert.True(new SettingsStore(SettingsFile).Load().Settings.AutoRefetchChanged);
    });

    [Fact]
    public void 転送の順序は_古いものを優先が既定で先頭にあり_新しいものを優先に変えて保存できる() => Sta.Run(() =>
    {
        var store = new SettingsStore(SettingsFile);
        store.Load();
        using (var form = Open(store, new SessionSecrets()))
        {
            var order = form.Find<ComboBox>("cmbOrder");
            Assert.Equal(0, order.SelectedIndex);
            Assert.Equal("古いものを優先 (おすすめ)", order.Text);
            order.SelectedIndex = 1;
            Assert.Equal("新しいものを優先", order.Text);
            Assert.True(form.IsDirty());
            Assert.True(form.TrySave(out _)!.Ok);
        }

        Assert.Equal(TransferOrder.NewestFirst, new SettingsStore(SettingsFile).Load().Settings.TransferOrder);
        using (var form = Open(store, new SessionSecrets()))
        {
            Assert.Equal(1, form.Find<ComboBox>("cmbOrder").SelectedIndex);
        }
    });

    [Fact]
    public void 意味の無い欄は無効にし_値は消さずに残して保存する() => Sta.Run(() =>
    {
        var store = StoreWith(s =>
        {
            s.SavePassword = true;
            s.ExpectedFileSize = null;
            s.TreatEmptyAsIncomplete = false;
            s.UniformFileSize = false;
            s.ConnectionSharing = ConnectionSharing.Auto;
        });
        using var form = Open(store, new SessionSecrets());
        var password = form.Find<TextBox>("txtPassword");
        var save = form.Find<CheckBox>("chkSavePassword");
        var key = form.Find<TextBox>("txtKey");
        var passphrase = form.Find<TextBox>("txtPassphrase");
        var sharing = form.Find<ComboBox>("cmbSharing");
        var connections = form.Find<NumericUpDown>("numConnections");
        var expected = form.Find<ComboBox>("cmbExpected");
        var empty = form.Find<CheckBox>("chkEmpty");
        var uniform = form.Find<CheckBox>("chkUniform");

        // パスワードが空: 「この PC に保存する」は選べない (選んであった値は残る)。入れると選べる。
        Assert.Equal(string.Empty, password.Text);
        Assert.False(save.Enabled);
        Assert.True(save.Checked);
        password.Text = "pw";
        Assert.True(save.Enabled);
        password.Text = string.Empty;
        Assert.False(save.Enabled);

        // 秘密鍵のファイルが空: パスフレーズは入れられない。説明も、そう言う。
        Assert.False(passphrase.Enabled);
        Assert.Equal("秘密鍵のファイルを指定すると入力できます", form.Find<Label>("lblPassphraseNote").Text);
        key.Text = @"C:\keys\id_ed25519";
        Assert.True(passphrase.Enabled);
        Assert.Contains("パスフレーズを付けたとき", form.Find<Label>("lblPassphraseNote").Text);
        key.Text = "   ";
        Assert.False(passphrase.Enabled);

        // 鍵を取り替えた・外した: 前の鍵のためのパスフレーズは引き継がない。
        key.Text = @"C:\keys\id_ed25519";
        passphrase.Text = "phrase-for-ed25519";
        key.Text = @"C:\keys\other_key";
        Assert.Equal(string.Empty, passphrase.Text);
        passphrase.Text = "phrase-for-other";
        key.Text = string.Empty;
        Assert.Equal(string.Empty, passphrase.Text);

        // 接続を 1 本にまとめる: 転送用の接続数は使わない (同時の転送は 2 件まで)。値は残る。
        Assert.True(connections.Enabled);
        sharing.SelectedIndex = 2;
        Assert.False(connections.Enabled);
        Assert.Equal(2, connections.Value);
        Assert.Equal("= 最大 2 件を同時に", form.Find<Label>("lblTotal").Text);
        Assert.Contains("転送用の接続数は使いません", form.Find<Label>("lblConnectionsNote").Text);

        // 期待サイズを指定: 「空のファイルは待つ」「大きさがそろっている」は効かないので無効。読めない値のうちは、まだ有効。
        Assert.True(empty.Enabled && uniform.Enabled);
        expected.Text = "29.5 MB";
        Assert.True(empty.Enabled && uniform.Enabled);
        expected.Text = "29495296 (16 bit)";
        Assert.False(empty.Enabled);
        Assert.False(uniform.Enabled);
        Assert.Equal(SettingsForm.ExpectedSizeMakesUnused, form.Find<Label>("lblEmptyNote").Text);

        // 無効にした欄の値は、そのまま保存する (検証の規則とも食い違わない)。
        Assert.True(form.TrySave(out var problems)!.Ok);
        Assert.Empty(problems);
        var saved = new SettingsStore(SettingsFile).Load().Settings;
        Assert.True(saved.SavePassword);
        Assert.Null(saved.ProtectedPassword);
        Assert.Equal(ConnectionSharing.Single, saved.ConnectionSharing);
        Assert.Equal(2, saved.TransferConnections);
        Assert.Equal(29495296, saved.ExpectedFileSize);
        Assert.False(saved.TreatEmptyAsIncomplete);
        Assert.False(saved.UniformFileSize);

        // 監視中は、関係にかかわらず読み取り専用のまま。
        using var watching = Open(store, new SessionSecrets(), watching: true);
        Assert.False(watching.Find<CheckBox>("chkSavePassword").Enabled);
        Assert.False(watching.Find<NumericUpDown>("numConnections").Enabled);
        Assert.False(watching.Find<CheckBox>("chkEmpty").Enabled);
    });

    [Fact]
    public void どの欄にも灰色の説明があり_部品は重ならず_タブの中に収まる() => Sta.Run(() =>
    {
        var store = StoreWith(s => s.PrivateKeyPath = string.Empty);
        using var form = Open(store, new SessionSecrets());
        form.CreateControl();

        // いつ使うのか・空でよいのはどんなときかの説明 (ツールチップだけに頼らない)。
        var notes = new[]
        {
            "lblHostNote", "lblPortNote", "lblUserNote", "lblPasswordNote", "lblKeyNote", "lblPassphraseNote", "lblHostKeysNote", "lblSharingNote",
            "lblRemoteNote", "lblLocalNote", "lblSubfolderNote", "lblPatternNote", "lblExcludeNote", "lblFollowLinksNote", "lblFollowFolderLinksNote", "lblSinceNote", "lblTestNote",
            "lblIntervalNote", "lblStabilityNote", "lblExpectedNote", "lblEmptyNote", "lblUniformNote", "lblAutoRefetchNote", "lblOrderNote",
            "lblConnectionsNote", "lblWatchRareNote", "lblViewerNote", "lblAlwaysOnTopNote", "lblPreventSleepNote",
        };
        foreach (var name in notes)
        {
            var note = form.Find<Label>(name);
            Assert.Equal(SystemColors.GrayText, note.ForeColor);
            Assert.False(string.IsNullOrWhiteSpace(note.Text), $"{name} が空です。");
        }

        // タブの中身の大きさは、選んでいないタブでは更新されないことがあるので、タブの枠の内側の大きさで比べる。
        var tabs = form.Find<TabControl>("tabControl");
        foreach (var tab in tabs.TabPages.Cast<TabPage>())
        {
            Check(tab, tabs.DisplayRectangle.Size);
        }

        // 文字の欄は、上下に 2 画素ずつの余白を持つ (行の高さのぶん)。その余白どうしが触れるのは、重なりに数えない。
        static Rectangle Ink(Control control) => control is Label ? Rectangle.Inflate(control.Bounds, 0, -2) : control.Bounds;

        static void Check(Control container, Size area)
        {
            var children = container.Controls.Cast<Control>().Where(c => c.Visible || !c.IsHandleCreated).Where(c => c.Name != "lblNoCredentials" || c.Visible).ToList();
            foreach (var child in children)
            {
                Assert.True(child.Right <= area.Width && child.Bottom <= area.Height, $"{child.Name} が {container.Name} からはみ出しています ({child.Bounds} / {area})。");
                if (child is GroupBox group)
                {
                    Check(group, group.ClientSize);
                }
            }

            for (var i = 0; i < children.Count; i++)
            {
                for (var j = i + 1; j < children.Count; j++)
                {
                    var a = children[i];
                    var b = children[j];
                    if (a.Text.Length == 0 && a is Label || b.Text.Length == 0 && b is Label)
                    {
                        continue; // 空の知らせの欄 (保存先の警告など) は、出たときだけ場所を取る。
                    }

                    Assert.False(Ink(a).IntersectsWith(Ink(b)), $"{a.Name} と {b.Name} が重なっています ({a.Bounds} / {b.Bounds})。");
                }
            }
        }
    });

    [Fact]
    public void 一覧が遅いときの2つのスイッチは_監視と転送のふだんは変えない設定にあり_切り替えて保存できる() => Sta.Run(() =>
    {
        var store = new SettingsStore(SettingsFile);
        store.Load();
        using (var form = Open(store, new SessionSecrets()))
        {
            var predict = form.Find<CheckBox>("chkPredictNames");
            var names = form.Find<CheckBox>("chkNameOnlyListing");
            Assert.True(predict.Checked);
            Assert.True(names.Checked);
            Assert.Equal("grpWatchRare", predict.Parent!.Name);
            Assert.Equal("ふだんは変えない設定", predict.Parent.Text);
            Assert.Equal("tabWatch", predict.Parent.Parent!.Name);
            Assert.Same(predict.Parent, names.Parent);
            Assert.Equal("サーバーのフォルダの確認が遅いときは、名前を予測して新しい画像を先に探す", predict.Text);
            Assert.Equal("サーバーのフォルダの確認が遅いときは、サーバーで名前だけの一覧を取り出すコマンド (ls など、読み取りだけ) を使う", names.Text);
            predict.Checked = false;
            names.Checked = false;
            Assert.True(form.IsDirty());
            Assert.True(form.TrySave(out _)!.Ok);
        }

        var saved = new SettingsStore(SettingsFile).Load().Settings;
        Assert.False(saved.PredictNamesWhenListingSlow);
        Assert.False(saved.NameOnlyListingWhenSlow);
        using (var form = Open(store, new SessionSecrets()))
        {
            Assert.False(form.Find<CheckBox>("chkPredictNames").Checked);
            Assert.False(form.Find<CheckBox>("chkNameOnlyListing").Checked);
        }

        // 監視中は、ほかの項目と同じく変えられない。
        using (var watching = Open(store, new SessionSecrets(), watching: true))
        {
            Assert.False(watching.Find<CheckBox>("chkPredictNames").Enabled);
            Assert.False(watching.Find<CheckBox>("chkNameOnlyListing").Enabled);
        }
    });

    [Fact]
    public void 編集しただけ_キャンセルしただけでは設定ファイルが変わらない() => Sta.Run(() =>
    {
        var store = StoreWith();
        var bytes = File.ReadAllBytes(SettingsFile);
        var stamp = File.GetLastWriteTimeUtc(SettingsFile);

        using (var form = Open(store, new SessionSecrets()))
        {
            form.Find<TextBox>("txtRemote").Text = "/data/run2";
            form.Find<TextBox>("txtUser").Text = "someone";
            form.Find<CheckBox>("chkAlwaysOnTop").Checked = false;
            Assert.True(form.IsDirty());

            // 参照・接続テストがしているのと同じ「編集中の値の読み出し」をしても、ファイルも確定済みの設定も変わらない。
            var draft = form.ReadDraft(out _);
            Assert.Equal("/data/run2", draft.RemotePath);
            Assert.Equal("/data/run1", store.Current.RemotePath);
        }

        Assert.Equal(bytes, File.ReadAllBytes(SettingsFile));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(SettingsFile));
        Assert.Equal("user", store.Current.UserName);
    });

    [Fact]
    public void 保存で確定し_入力の誤りがあれば保存しない() => Sta.Run(() =>
    {
        var store = StoreWith();
        var bytes = File.ReadAllBytes(SettingsFile);
        using var form = Open(store, new SessionSecrets());

        form.Find<TextBox>("txtRemote").Text = "data/relative";
        form.Find<ComboBox>("cmbExpected").Text = "29.5 MB";
        Assert.Null(form.TrySave(out var problems));
        Assert.Equal([SettingsField.ExpectedSize, SettingsField.RemotePath], problems.Select(p => p.Field));
        Assert.Equal(bytes, File.ReadAllBytes(SettingsFile));

        // 入力は残っている。直して保存すると確定する。
        Assert.Equal("data/relative", form.Find<TextBox>("txtRemote").Text);
        form.Find<TextBox>("txtRemote").Text = "/data/run2";
        form.Find<ComboBox>("cmbExpected").Text = "58986496 (32 bit)";
        Assert.True(form.TrySave(out problems)!.Ok);
        Assert.Empty(problems);

        var saved = new SettingsStore(SettingsFile).Load().Settings;
        Assert.Equal("/data/run2", saved.RemotePath);
        Assert.Equal(58986496, saved.ExpectedFileSize);
        Assert.Equal("/data/run2", store.Current.RemotePath);
    });

    [Fact]
    public void 取得しないファイルの名前は_取得元のタブの1つの欄で書き_誤りがあれば保存しない() => Sta.Run(() =>
    {
        var store = StoreWith();
        using var form = Open(store, new SessionSecrets());
        var box = form.Find<TextBox>("txtExclude");
        Assert.Equal("*.tmp", box.Text);
        Assert.Same(form.Find<TabPage>("tabFolders"), box.Parent);
        Assert.Equal("取得しないファイルの名前:", form.Find<Label>("lblExclude").Text);

        // * だけの条件は、どのファイルも取得しなくなるので、保存しない。入力は残す。
        var bytes = File.ReadAllBytes(SettingsFile);
        box.Text = "*.bak;*";
        Assert.Null(form.TrySave(out var problems));
        Assert.Equal(SettingsField.ExcludePattern, Assert.Single(problems).Field);
        Assert.Equal(bytes, File.ReadAllBytes(SettingsFile));
        Assert.Equal("*.bak;*", box.Text);

        // 直して保存すると確定する (前後の空白は除く)。空欄にすれば外すものは無い。
        box.Text = " *.bak;*_dark.img ";
        Assert.True(form.IsDirty());
        Assert.True(form.TrySave(out problems)!.Ok);
        Assert.Empty(problems);
        Assert.Equal("*.bak;*_dark.img", new SettingsStore(SettingsFile).Load().Settings.ExcludePattern);
        box.Text = string.Empty;
        Assert.True(form.TrySave(out _)!.Ok);
        Assert.Equal(string.Empty, store.Current.ExcludePattern);

        var tip = (ToolTip)typeof(SettingsForm).GetField("toolTip", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(form)!;
        Assert.Contains("フォルダの名前では外しません", tip.GetToolTip(box));
        Assert.Contains("ファイルを右クリックして足すこともできます", tip.GetToolTip(box));
        Assert.Contains("取得しないファイルとして登録できます", tip.GetToolTip(form.Find<Button>("btnBrowseRemote")));
    });

    [Fact]
    public void サーバーの参照で右クリックして足した名前は_欄に入れ_保存するまで確定しない() => Sta.Run(() =>
    {
        var store = StoreWith();
        var log = new ListLog();
        using var form = Open(store, new SessionSecrets(), log: log);
        var box = form.Find<TextBox>("txtExclude");
        var remote = form.Find<TextBox>("txtRemote");
        var note = form.Find<Label>("lblExcludeNote");
        var before = note.Text;
        var source = remote.Text;

        // 何も足さずに、フォルダも選ばずに閉じたなら、欄も知らせも変えない。
        form.ApplyBrowseResult(null, [], "*.tmp;x");
        Assert.Equal("*.tmp", box.Text);
        Assert.Equal(source, remote.Text);
        Assert.Equal(before, note.Text);
        Assert.False(form.IsDirty());

        // フォルダを選ばずに閉じても、足した後の条件を欄に入れ、保存するまでは確定しないことを、欄の横に出す。取得元は変えない。
        form.ApplyBrowseResult(null, ["run.log"], "*.tmp;run.log");
        Assert.Equal("*.tmp;run.log", box.Text);
        Assert.Equal(source, remote.Text);
        Assert.Equal("サーバーの参照で足しました。[保存] で確定します。", note.Text);
        Assert.True(form.IsDirty());
        Assert.Equal("*.tmp", new SettingsStore(SettingsFile).Load().Settings.ExcludePattern);
        Assert.Contains(log.Entries, e => e.Message.Contains("取得しないファイルの名前に足しました (まだ保存していません): run.log", StringComparison.Ordinal));

        // フォルダを選んで閉じたら、取得元にも入れる。何も足していなければ、取得しないファイルの名前は、欄に書いてあるまま。
        form.ApplyBrowseResult("/xustrg0/2026A8001", [], "*.tmp");
        Assert.Equal("/xustrg0/2026A8001", remote.Text);
        Assert.Equal("*.tmp;run.log", box.Text);

        Assert.True(form.TrySave(out var problems)!.Ok);
        Assert.Empty(problems);
        Assert.Equal("*.tmp;run.log", new SettingsStore(SettingsFile).Load().Settings.ExcludePattern);
    });

    [Fact]
    public void 保存に失敗したら入力を残し_確定済みの設定は変えない() => Sta.Run(() =>
    {
        var store = StoreWith();
        using var form = Open(store, new SessionSecrets());
        form.Find<TextBox>("txtRemote").Text = "/data/run2";

        File.SetAttributes(SettingsFile, FileAttributes.ReadOnly);
        try
        {
            var result = form.TrySave(out var problems);
            Assert.Empty(problems);
            Assert.False(result!.Ok);
            Assert.Contains("保存できませんでした", result.Problem);
        }
        finally
        {
            File.SetAttributes(SettingsFile, FileAttributes.Normal);
        }

        Assert.Equal("/data/run2", form.Find<TextBox>("txtRemote").Text);
        Assert.True(form.IsDirty());
        Assert.Equal("/data/run1", store.Current.RemotePath);
        Assert.Equal("/data/run1", new SettingsStore(SettingsFile).Load().Settings.RemotePath);
    });

    [Fact]
    public void 鍵を指定していなければ_パスフレーズを接続に渡さない()
    {
        var settings = new AppSettings { Host = "h", UserName = "u", PrivateKeyPath = "  " };
        Assert.Equal(string.Empty, SettingsRules.BuildConnection(settings, "pw", "left-over-phrase", null).PrivateKeyPassphrase);
        Assert.Null(SettingsRules.BuildConnection(settings, "pw", "left-over-phrase", null).PrivateKeyPath);

        settings.PrivateKeyPath = @"C:\keys\id_ed25519";
        Assert.Equal("phrase", SettingsRules.BuildConnection(settings, "pw", "phrase", null).PrivateKeyPassphrase);
    }

    [Fact]
    public void 接続先を変えると入力済みのパスワードを消し_ホスト鍵の欄を切り替える() => Sta.Run(() =>
    {
        var store = StoreWith(s => s.SavePassword = true);
        var secrets = new SessionSecrets();
        secrets.SetPassword("pw-a", "user@host-a:22");
        using var form = Open(store, secrets);
        var password = form.Find<TextBox>("txtPassword");
        var hostKeys = form.Find<TextBox>("txtHostKeys");
        Assert.Equal("pw-a", password.Text);
        Assert.Equal("SHA256:aaa", hostKeys.Text);

        // 別のサーバーへ切り替える: 前のサーバー用のパスワードは消え、ホスト鍵はそのサーバーの登録に変わる。
        Assert.True(form.Find<CheckBox>("chkSavePassword").Enabled);
        form.Find<TextBox>("txtHost").Text = "host-b";
        Assert.Equal(string.Empty, password.Text);
        Assert.Equal("SHA256:bbb", hostKeys.Text);

        // パスワードが消えたので、「この PC に保存する」も選べなくなる (消した直後だけ選べたままになる、を残さない)。
        Assert.False(form.Find<CheckBox>("chkSavePassword").Enabled);

        // 新しい接続先のためのパスワードを入れて保存すると、その接続先に結び付けて保存される。
        password.Text = "pw-b";
        Assert.True(form.TrySave(out _)!.Ok);
        Assert.Equal("user@host-b:22", store.Current.PasswordTarget);
        Assert.Equal("pw-b", store.Current.GetPassword());
        Assert.Equal("pw-b", secrets.PasswordFor("user@host-b:22"));
        Assert.Equal(string.Empty, secrets.PasswordFor("user@host-a:22"));

        // 切り替える前のサーバーのホスト鍵の登録は、消えていない。
        Assert.Equal(["SHA256:aaa"], store.Current.TrustedHostKeys["host-a:22"]);
        Assert.Equal(["SHA256:bbb"], store.Current.TrustedHostKeys["host-b:22"]);
    });

    [Fact]
    public void パスワードの保存を選ばなければ_設定ファイルには書かない() => Sta.Run(() =>
    {
        var store = StoreWith();
        var secrets = new SessionSecrets();
        using var form = Open(store, secrets);
        form.Find<TextBox>("txtPassword").Text = "typed-secret";
        form.Find<TextBox>("txtPassphrase").Text = "key-phrase";
        Assert.True(form.TrySave(out _)!.Ok);

        var text = File.ReadAllText(SettingsFile);
        Assert.Contains("\"ProtectedPassword\": null", text);
        Assert.DoesNotContain("typed-secret", text);
        Assert.DoesNotContain("key-phrase", text);

        // この起動の間は覚えている。
        Assert.Equal("typed-secret", secrets.PasswordFor("user@host-a:22"));
        Assert.Equal("key-phrase", secrets.Passphrase);
    });

    [Fact]
    public void 監視中は表示の項目だけを変えられる() => Sta.Run(() =>
    {
        var store = StoreWith();
        var secrets = new SessionSecrets();
        secrets.SetPassword("pw-a", "user@host-a:22");
        using var form = Open(store, secrets, watching: true);

        // 接続・取得元・保存先・取得条件は読み取り専用。
        Assert.True(form.Find<TextBox>("txtHost").ReadOnly);
        Assert.True(form.Find<TextBox>("txtRemote").ReadOnly);
        Assert.True(form.Find<TextBox>("txtLocal").ReadOnly);
        Assert.True(form.Find<TextBox>("txtExclude").ReadOnly);
        Assert.False(form.Find<NumericUpDown>("numInterval").Enabled);
        Assert.False(form.Find<NumericUpDown>("numConcurrency").Enabled);
        Assert.False(form.Find<Button>("btnBrowseRemote").Enabled);
        Assert.False(form.Find<Button>("btnTest").Enabled);
        Assert.False(form.Find<CheckBox>("chkFollowLinks").Enabled);
        Assert.False(form.Find<CheckBox>("chkFollowFolderLinks").Enabled);
        Assert.False(form.Find<CheckBox>("chkAutoRefetch").Enabled);
        Assert.True(form.Find<CheckBox>("chkAlwaysOnTop").Enabled);
        Assert.False(form.Find<TextBox>("txtViewer").ReadOnly);

        // 読み取り専用の欄を (プログラムから) 書き換えても、保存されるのは「表示」の項目だけ。
        form.Find<TextBox>("txtRemote").Text = "/data/other";
        Assert.False(form.IsDirty());
        form.Find<CheckBox>("chkAlwaysOnTop").Checked = false;
        Assert.True(form.IsDirty());
        Assert.True(form.TrySave(out _)!.Ok);

        Assert.False(store.Current.AlwaysOnTop);
        Assert.Equal("/data/run1", store.Current.RemotePath);
        Assert.Equal("pw-a", secrets.PasswordFor("user@host-a:22"));
    });
}
