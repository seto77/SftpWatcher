using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>設定の読み書きと検証を、画面を出さずに確かめる。</summary>
public sealed class SettingsTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string SettingsFile => _dir.File("settings.json");

    // 画面を作り直す前の版が書いていた設定ファイル (項目の名前と形を、そのまま写したもの)。
    private const string OldSettingsJson = """
        {
          "Host": "xhpcfep.hpc.spring8.or.jp",
          "Port": 2222,
          "UserName": "seto",
          "RemotePath": "/xustrg0/2026A8001/123456",
          "LocalSubfolder": false,
          "LocalDirectory": "D:\\SACLA\\Data",
          "FilePattern": "*.img;*.tif",
          "ScanIntervalSeconds": 7,
          "PrivateKeyPath": "C:\\keys\\id_ed25519",
          "StabilitySeconds": 3.5,
          "ExpectedFileSize": 29495296,
          "TreatEmptyAsIncomplete": false,
          "TransferConcurrency": 4,
          "TransferConnections": 2,
          "TransferOrder": "OldestFirst",
          "FastListing": false,
          "FollowSymlinks": false,
          "UniformFileSize": false,
          "ViewerPath": "C:\\tools\\viewer.exe",
          "TrustedHostKeys": {
            "xhpcfep.hpc.spring8.or.jp:2222": [ "SHA256:abcdefg" ]
          },
          "SavePassword": false,
          "ProtectedPassword": null,
          "PasswordTarget": null
        }
        """;

    [Fact]
    public void 旧い設定ファイルの全項目を読める()
    {
        File.WriteAllText(SettingsFile, OldSettingsJson);
        var store = new SettingsStore(SettingsFile);
        var result = store.Load();

        Assert.Equal(SettingsLoadKind.Loaded, result.Kind);
        Assert.Null(result.Problem);
        var s = store.Current;
        Assert.Equal("xhpcfep.hpc.spring8.or.jp", s.Host);
        Assert.Equal(2222, s.Port);
        Assert.Equal("seto", s.UserName);
        Assert.Equal("/xustrg0/2026A8001/123456", s.RemotePath);
        Assert.False(s.LocalSubfolder);
        Assert.Equal(@"D:\SACLA\Data", s.LocalDirectory);
        Assert.Equal("*.img;*.tif", s.FilePattern);
        Assert.Equal(string.Empty, s.ExcludePattern); // 項目が無い古い設定ファイル: 外すものは無い
        Assert.Equal(7, s.ScanIntervalSeconds);
        Assert.Equal(@"C:\keys\id_ed25519", s.PrivateKeyPath);
        Assert.Equal(3.5, s.StabilitySeconds);
        Assert.Equal(29495296, s.ExpectedFileSize);
        Assert.False(s.TreatEmptyAsIncomplete);
        Assert.Equal(4, s.TransferConcurrency);
        Assert.Equal(2, s.TransferConnections);
        Assert.Equal(TransferOrder.OldestFirst, s.TransferOrder);
        Assert.False(s.FastListing);
        Assert.False(s.FollowSymlinks);
        Assert.False(s.UniformFileSize);
        Assert.Equal(@"C:\tools\viewer.exe", s.ViewerPath);
        Assert.Equal(["SHA256:abcdefg"], s.TrustedFingerprintsForCurrentHost());

        // ホスト鍵の登録先は、大文字小文字を区別しない (JSON から読んだ後も)。
        Assert.True(s.TrustedHostKeys.ContainsKey("XHPCFEP.hpc.spring8.or.jp:2222"));

        // 旧い版に無かった項目は、既定値になる (自動の取り直しは、既定で有効)。
        Assert.False(s.AlwaysOnTop);
        Assert.True(s.AutoRefetchChanged);
        Assert.True(SettingsRules.BuildOptions(s, SettingsRules.BuildConnection(s, "pw", string.Empty, null)).AutoRefetchChanged);

        // 一覧が遅いときに早く見つける仕組みの 2 つも、項目の無い古いファイルでは有効 (監視の指定にも、そのまま渡る)。
        Assert.True(s.PredictNamesWhenListingSlow);
        Assert.True(s.NameOnlyListingWhenSlow);
        var oldOptions = SettingsRules.BuildOptions(s, SettingsRules.BuildConnection(s, "pw", string.Empty, null));
        Assert.True(oldOptions.PredictNamesWhenListingSlow);
        Assert.True(oldOptions.NameOnlyListingWhenSlow);
        Assert.Equal(AppSettings.CurrentFormatVersion, s.FormatVersion);
    }

    [Fact]
    public void 設定ファイルが無ければ初回として扱う()
    {
        var store = new SettingsStore(SettingsFile);
        var result = store.Load();
        Assert.Equal(SettingsLoadKind.FirstRun, result.Kind);
        Assert.Null(result.Problem);
        Assert.False(File.Exists(SettingsFile));
    }

    [Theory]
    [InlineData("{ \"Host\": \"a\", ")]          // 途中で切れている
    [InlineData("")]                              // 空 (書き込みの途中で電源が落ちた、など)
    [InlineData("null")]
    [InlineData("{ \"Port\": \"abc\" }")]        // 型が違う
    [InlineData("{ \"TransferOrder\": \"Sideways\" }")]
    public void 壊れた設定は初回と区別し_元のファイルを残す(string content)
    {
        File.WriteAllText(SettingsFile, content);
        var store = new SettingsStore(SettingsFile);
        var result = store.Load();

        Assert.Equal(SettingsLoadKind.Broken, result.Kind);
        Assert.False(string.IsNullOrWhiteSpace(result.Problem));
        Assert.Equal(content, File.ReadAllText(SettingsFile));

        // 既定値で動かせるが、まだファイルには何も書いていない。
        Assert.Equal(new AppSettings().Host, store.Current.Host);

        // 新しい設定を保存するときは、読めなかった元のファイルを別名で残してから書く。
        var draft = store.Current.Clone();
        draft.UserName = "new-user";
        var saved = store.Commit(draft);
        Assert.True(saved.Ok);
        Assert.NotNull(saved.BackupPath);
        Assert.Equal(content, File.ReadAllText(saved.BackupPath!));
        Assert.Equal("new-user", new SettingsStore(SettingsFile).Load().Settings.UserName);

        // 2 回目の保存では、もう退避しない。
        Assert.Null(store.Commit(draft).BackupPath);
    }

    [Fact]
    public void 新しい版の設定ファイルは読み込まずに知らせる()
    {
        File.WriteAllText(SettingsFile, "{ \"FormatVersion\": 99, \"UserName\": \"future\" }");
        var result = new SettingsStore(SettingsFile).Load();
        Assert.Equal(SettingsLoadKind.Broken, result.Kind);
        Assert.Contains("新しい版", result.Problem);
        Assert.Equal(string.Empty, result.Settings.UserName);
    }

    [Fact]
    public void 文字列の項目が_null_でも落ちない()
    {
        File.WriteAllText(SettingsFile, "{ \"Host\": null, \"UserName\": null, \"FilePattern\": null, \"ExcludePattern\": null, \"TrustedHostKeys\": null }");
        var result = new SettingsStore(SettingsFile).Load();
        Assert.Equal(SettingsLoadKind.Loaded, result.Kind);
        Assert.Equal(string.Empty, result.Settings.UserName);
        Assert.Equal("*", result.Settings.FilePattern);
        Assert.Equal(string.Empty, result.Settings.ExcludePattern);
        Assert.Empty(result.Settings.TrustedFingerprintsForCurrentHost());
        Assert.Equal("@" + result.Settings.HostKeyId.ToLowerInvariant(), result.Settings.CurrentTarget);
    }

    [Fact]
    public void 保存に失敗したら理由を返し_確定済みの設定は変えない()
    {
        // 設定ファイルを置くはずのフォルダの名前で、ファイルが在る (フォルダを作れない)。
        File.WriteAllText(_dir.File("blocked"), "x");
        var store = new SettingsStore(Path.Combine(_dir.File("blocked"), "settings.json"));
        Assert.Equal(SettingsLoadKind.FirstRun, store.Load().Kind);

        var draft = store.Current.Clone();
        draft.UserName = "changed";
        var result = store.Commit(draft);

        Assert.False(result.Ok);
        Assert.Contains("保存できませんでした", result.Problem);
        Assert.Equal(string.Empty, store.Current.UserName);
        Assert.True(store.CurrentIsSaved);

        // 利用者が「今回だけ使う」を選んだときだけ、保存せずに採用する。
        store.UseWithoutSaving(draft);
        Assert.Equal("changed", store.Current.UserName);
        Assert.False(store.CurrentIsSaved);
    }

    [Fact]
    public void 書き込めない設定ファイルへの保存は失敗として返す()
    {
        File.WriteAllText(SettingsFile, OldSettingsJson);
        var store = new SettingsStore(SettingsFile);
        store.Load();
        File.SetAttributes(SettingsFile, FileAttributes.ReadOnly);
        try
        {
            var draft = store.Current.Clone();
            draft.UserName = "changed";
            var result = store.Commit(draft);
            Assert.False(result.Ok);
            Assert.Equal("seto", store.Current.UserName);
            Assert.Equal("seto", new SettingsStore(SettingsFile).Load().Settings.UserName);
        }
        finally
        {
            File.SetAttributes(SettingsFile, FileAttributes.Normal);
        }
    }

    [Fact]
    public void 写しの編集_接続の組み立て_鍵の仮登録では設定ファイルが変わらない()
    {
        File.WriteAllText(SettingsFile, OldSettingsJson);
        var before = File.ReadAllBytes(SettingsFile);
        var stamp = File.GetLastWriteTimeUtc(SettingsFile);
        var store = new SettingsStore(SettingsFile);
        store.Load();

        // 設定画面でしていること: 写しを編集し、その値で接続と監視の指定を組み立て、初めてのホスト鍵を写しに仮登録する。
        var draft = store.Current.Clone();
        draft.Host = "other.example.org";
        draft.Port = 22;
        draft.RemotePath = "/data/run9";
        draft.LocalSubfolder = true;
        draft.TrustFingerprint("SHA256:draft-only");
        var connection = SettingsRules.BuildConnection(draft, "pw", "phrase", null);
        var options = SettingsRules.BuildOptions(draft, connection);

        Assert.Equal("other.example.org", connection.Host);
        Assert.Equal(["SHA256:draft-only"], connection.TrustedHostKeyFingerprints);
        Assert.Equal("/data/run9", options.RemoteDirectory);
        Assert.Equal(@"D:\SACLA\Data\run9", options.LocalDirectory);

        // キャンセル = 写しを捨てるだけ。確定済みの設定もファイルも、元のまま。
        Assert.Equal("xhpcfep.hpc.spring8.or.jp", store.Current.Host);
        Assert.False(store.Current.TrustedHostKeys.ContainsKey("other.example.org:22"));
        Assert.Equal(before, File.ReadAllBytes(SettingsFile));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(SettingsFile));
    }

    [Fact]
    public void 設定画面の外で照合したホスト鍵は_その鍵だけを足して保存する()
    {
        File.WriteAllText(SettingsFile, OldSettingsJson);
        var store = new SettingsStore(SettingsFile);
        store.Load();

        Assert.True(store.TrustHostKey("other.example.org:22", "SHA256:new").Ok);

        var reloaded = new SettingsStore(SettingsFile).Load().Settings;
        Assert.Equal(["SHA256:new"], reloaded.TrustedHostKeys["other.example.org:22"]);
        Assert.Equal(["SHA256:abcdefg"], reloaded.TrustedFingerprintsForCurrentHost());
        Assert.Equal("seto", reloaded.UserName);
        Assert.Equal(7, reloaded.ScanIntervalSeconds);
    }

    [Fact]
    public void パスワードは選んだときだけ保存し_接続先に結び付ける()
    {
        var settings = new AppSettings { Host = "host-a", Port = 22, UserName = "user" };

        settings.SavePassword = false;
        settings.SetPassword("secret-1");
        Assert.Null(settings.ProtectedPassword);
        Assert.Null(settings.PasswordTarget);
        Assert.Equal(string.Empty, settings.GetPassword());

        settings.SavePassword = true;
        settings.SetPassword("secret-1");
        Assert.NotNull(settings.ProtectedPassword);
        Assert.DoesNotContain("secret-1", settings.ToJson());
        Assert.Equal("user@host-a:22", settings.PasswordTarget);
        Assert.Equal("secret-1", settings.GetPassword());

        // 保存して読み直しても同じ接続先なら取り出せる。
        var store = new SettingsStore(SettingsFile);
        Assert.True(store.Commit(settings).Ok);
        var reloaded = new SettingsStore(SettingsFile).Load().Settings;
        Assert.Equal("secret-1", reloaded.GetPassword());

        // 接続先・ポート・ユーザー名のどれかが変わったら、保存してあるパスワードは使わない。
        reloaded.Host = "host-b";
        Assert.Equal(string.Empty, reloaded.GetPassword());
        reloaded.Host = "HOST-A";
        Assert.Equal("secret-1", reloaded.GetPassword());
        reloaded.Port = 2222;
        Assert.Equal(string.Empty, reloaded.GetPassword());
        reloaded.Port = 22;
        reloaded.UserName = "User";
        Assert.Equal(string.Empty, reloaded.GetPassword());

        // 保存をやめて確定したら、暗号文も結び付けも消える。
        reloaded.UserName = "user";
        reloaded.SavePassword = false;
        reloaded.SetPassword("secret-1");
        Assert.True(store.Commit(reloaded).Ok);
        var text = File.ReadAllText(SettingsFile);
        Assert.Contains("\"ProtectedPassword\": null", text);
        Assert.Contains("\"PasswordTarget\": null", text);
    }

    [Fact]
    public void 接続先を変えたら入力済みのパスワードを捨てる()
    {
        var binding = new PasswordBinding();
        binding.UserTyped("pw-a", "user@host-a:22");
        Assert.Equal("pw-a", binding.For("user@host-a:22"));
        Assert.Equal(string.Empty, binding.For("user@host-b:22"));

        Assert.False(binding.TargetChanged("user@host-a:22"));
        Assert.Equal("pw-a", binding.Password);

        Assert.True(binding.TargetChanged("user@host-b:22"));
        Assert.Equal(string.Empty, binding.Password);
        Assert.Null(binding.BoundTo);

        // 空のパスワードは、どの接続先にも結び付けない。
        binding.Restore(string.Empty, "user@host-a:22");
        Assert.Null(binding.BoundTo);
        Assert.False(binding.TargetChanged("user@host-c:22"));
    }

    [Theory]
    [InlineData(@"D:\Data", "/xustrg0/2026A8001/123456", true, @"D:\Data\123456")]
    [InlineData(@"D:\Data", "/xustrg0/2026A8001/123456/", true, @"D:\Data\123456")]
    [InlineData(@"D:\Data", "/xustrg0/2026A8001/123456", false, @"D:\Data")]
    [InlineData(@"D:\Data", "/", true, @"D:\Data")]
    [InlineData(@"D:\Data", "", true, @"D:\Data")]
    [InlineData(@"D:\Data", "/data/CON", true, @"D:\Data")]
    [InlineData(@"D:\Data", "/data/a:b", true, @"D:\Data")]
    [InlineData(@"D:\Data", "/data/trailing.", true, @"D:\Data")]
    [InlineData("", "/data/run1", true, "")]
    [InlineData(@"  D:\Data  ", "  /data/run1  ", true, @"D:\Data\run1")]
    public void 実際の保存先の決め方(string local, string remote, bool subfolder, string expected)
    {
        Assert.Equal(expected, SettingsRules.ResolveLocalDirectory(local, remote, subfolder));
    }

    [Fact]
    public void フォルダ名で分けられないときは知らせる()
    {
        Assert.Null(SettingsRules.SubfolderWarning(@"D:\Data", "/data/run1", true));
        Assert.Null(SettingsRules.SubfolderWarning(@"D:\Data", "/data/CON", false));
        Assert.Null(SettingsRules.SubfolderWarning(@"D:\Data", "", true));
        Assert.NotNull(SettingsRules.SubfolderWarning(@"D:\Data", "/data/CON", true));
        Assert.NotNull(SettingsRules.SubfolderWarning(@"D:\Data", "/", true));
    }

    [Theory]
    [InlineData("", true, null)]
    [InlineData("   ", true, null)]
    [InlineData("29495296", true, 29495296L)]
    [InlineData("29,495,296", true, 29495296L)]
    [InlineData("29495296 (16 bit)", true, 29495296L)]
    [InlineData("29.5 MB", false, null)]
    [InlineData("29 MB", false, null)]
    [InlineData("0", false, null)]
    [InlineData("-5", false, null)]
    [InlineData("abc", false, null)]
    public void 期待サイズの入力の読み方(string text, bool ok, long? expected)
    {
        Assert.Equal(ok, SettingsRules.TryParseExpectedSize(text, out var size));
        Assert.Equal(expected, size);
    }

    [Fact]
    public void 保存のときの検証は_空欄を許し_形のおかしい値だけを誤りにする()
    {
        // 初回の既定値 (ユーザー名もフォルダも空) は、そのまま保存できる。
        Assert.Empty(SettingsRules.ValidateForSave(new AppSettings()));

        Field(SettingsField.Host, s => s.Host = "sftp://example.org/data");
        Field(SettingsField.Port, s => s.Port = 0);
        Field(SettingsField.Port, s => s.Port = 70000);
        Field(SettingsField.PrivateKey, s => s.PrivateKeyPath = _dir.File("no-such-key"));
        Field(SettingsField.RemotePath, s => s.RemotePath = "data/run1");
        Field(SettingsField.LocalDirectory, s => s.LocalDirectory = "relative\\folder");
        Field(SettingsField.FilePattern, s => s.FilePattern = " ; ; ");
        Field(SettingsField.ExcludePattern, s => s.ExcludePattern = " ; ");
        Field(SettingsField.ExcludePattern, s => s.ExcludePattern = "*.tmp;*");  // すべてに合うので、何も取得しなくなる
        Field(SettingsField.ExcludePattern, s => s.ExcludePattern = "**");
        Field(SettingsField.ExpectedSize, s => s.ExpectedFileSize = 0);
        Field(SettingsField.Viewer, s => s.ViewerPath = _dir.File("no-such-viewer.exe"));

        static void Field(SettingsField field, Action<AppSettings> change)
        {
            var settings = new AppSettings();
            change(settings);
            var problem = Assert.Single(SettingsRules.ValidateForSave(settings));
            Assert.Equal(field, problem.Field);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("*.tmp")]
    [InlineData(" *.tmp ; *.bak ")]
    [InlineData("*_dark.img;run_????.log")]
    [InlineData("*.tmp;")]
    public void 取得しないファイルの名前は_ふつうの書き方なら保存できる(string exclude) =>
        Assert.Empty(SettingsRules.ValidateForSave(new AppSettings { ExcludePattern = exclude }));

    [Fact]
    public void 取得しないファイルの名前は_前後の空白を除いて監視の指定へ渡し_保存して読み戻せる()
    {
        var settings = new AppSettings { Host = "host", UserName = "user", RemotePath = "/data/run1", LocalDirectory = @"D:\Data", ExcludePattern = " *.tmp;*.bak " };
        var options = SettingsRules.BuildOptions(settings, SettingsRules.BuildConnection(settings, "pw", string.Empty, null));
        Assert.Equal("*.tmp;*.bak", options.ExcludePattern);
        Assert.Equal("*", options.FilePattern);

        Assert.Equal(" *.tmp;*.bak ", settings.Clone().ExcludePattern);
        Assert.Contains("\"ExcludePattern\": \" *.tmp;*.bak \"", settings.ToJson());

        // 既定は外さない。
        Assert.Equal(string.Empty, SettingsRules.BuildOptions(new AppSettings(), SettingsRules.BuildConnection(new AppSettings(), string.Empty, string.Empty, null)).ExcludePattern);
    }

    [Fact]
    public void 接続と監視に足りないものを挙げる()
    {
        var settings = new AppSettings { Host = " ", UserName = string.Empty };
        Assert.Equal(
            [SettingsField.Host, SettingsField.UserName],
            SettingsRules.ValidateForConnection(settings).Select(p => p.Field));
        Assert.Equal(
            [SettingsField.RemotePath, SettingsField.LocalDirectory],
            SettingsRules.ValidateForWatch(settings).Select(p => p.Field));

        settings.Host = "host";
        settings.UserName = "user";
        settings.RemotePath = "/data/run1";
        settings.LocalDirectory = @"D:\Data";
        Assert.Empty(SettingsRules.ValidateForConnection(settings));
        Assert.Empty(SettingsRules.ValidateForWatch(settings));
    }

    [Fact]
    public void パスワードも秘密鍵も空でも_接続に足りないとはしない()
    {
        // サーバーが、ログインのときの質問で尋ねてくる場合がある (ワンタイムコードだけで入るサーバーも)。
        var settings = new AppSettings { Host = "host", UserName = "user" };
        Assert.Empty(SettingsRules.ValidateForConnection(settings));

        // 空のままでも始められるが、何が起きるかは先に知らせる。
        Assert.Contains("開始すると、サーバーの質問に答える画面が出ます", SettingsRules.NoCredentialsNote(string.Empty, string.Empty));
        Assert.Null(SettingsRules.NoCredentialsNote("pw", string.Empty));
        Assert.Null(SettingsRules.NoCredentialsNote(string.Empty, @"C:\keys\id"));

        // 質問に答える手段を渡していれば、監視の本体も、パスワードも鍵も無い指定を受け付ける。
        var connection = SettingsRules.BuildConnection(settings, string.Empty, string.Empty, _ => null);
        settings.RemotePath = "/data/run1";
        settings.LocalDirectory = @"D:\Data";
        Assert.Empty(WatcherController.Validate(SettingsRules.BuildOptions(settings, connection)));
    }

    [Fact]
    public void 接続の本数と_質問への答えを覚える入れ物を_接続の指定へ渡す()
    {
        var settings = new AppSettings { Host = "host", UserName = "user", RemotePath = "/data/run1", LocalDirectory = @"D:\Data" };
        Assert.Equal(ConnectionSharing.Auto, SettingsRules.BuildOptions(settings, SettingsRules.BuildConnection(settings, "pw", string.Empty, null)).ConnectionSharing);

        settings.ConnectionSharing = ConnectionSharing.Single;
        var memory = new SftpWatcher.Core.Sftp.AuthenticationMemory();
        var notices = new List<AuthenticationNotice>();
        var connection = SettingsRules.BuildConnection(settings, "pw", string.Empty, _ => "code", notices.Add, memory);
        var options = SettingsRules.BuildOptions(settings, connection);
        Assert.Equal(ConnectionSharing.Single, options.ConnectionSharing);
        Assert.Same(memory, options.Connection.AuthenticationMemory);
        Assert.NotNull(options.Connection.AuthenticationNoticeHandler);
        Assert.Equal("code", options.Connection.InteractivePromptHandler!(new InteractivePrompt(string.Empty, "Code:", true)));

        // 設定ファイルに保存され、読み戻せる。
        Assert.Equal(ConnectionSharing.Single, settings.Clone().ConnectionSharing);
        Assert.Contains("\"ConnectionSharing\": \"Single\"", settings.ToJson());
    }

    [Fact]
    public void 設定から監視の指定を組み立てる()
    {
        var settings = new AppSettings
        {
            Host = " host ", UserName = " user ", RemotePath = " /data/run1 ", LocalDirectory = @"D:\Data", FilePattern = "  ",
            ScanIntervalSeconds = 7, StabilitySeconds = 3.5, ExpectedFileSize = 100, TreatEmptyAsIncomplete = false,
            TransferConcurrency = 4, TransferConnections = 2, TransferOrder = TransferOrder.OldestFirst,
            FastListing = false, FollowSymlinks = false, FollowFolderLinks = true, UniformFileSize = false, PrivateKeyPath = "  ", AutoRefetchChanged = false,
            PredictNamesWhenListingSlow = false, NameOnlyListingWhenSlow = false,
        };
        var options = SettingsRules.BuildOptions(settings, SettingsRules.BuildConnection(settings, "pw", "phrase", null));
        Assert.False(options.PredictNamesWhenListingSlow);
        Assert.False(options.NameOnlyListingWhenSlow);

        Assert.Equal("host", options.Connection.Host);
        Assert.Equal("user", options.Connection.UserName);
        Assert.Equal("pw", options.Connection.Password);
        Assert.Null(options.Connection.PrivateKeyPath);
        Assert.Equal("/data/run1", options.RemoteDirectory);
        Assert.Equal(@"D:\Data\run1", options.LocalDirectory);
        Assert.Equal("*", options.FilePattern); // 空欄はすべてのファイル (0.3.0 から。それまでは *.img)
        Assert.Equal(TimeSpan.FromSeconds(7), options.ScanInterval);
        Assert.Equal(TimeSpan.FromSeconds(3.5), options.StabilityInterval);
        Assert.Equal(100, options.ExpectedFileSize);
        Assert.False(options.TreatEmptyAsIncomplete);
        Assert.Equal(4, options.TransferConcurrency);
        Assert.Equal(2, options.TransferConnections);
        Assert.Equal(TransferOrder.OldestFirst, options.TransferOrder);
        Assert.Equal(1, options.ListPipelineDepth);
        Assert.False(options.FollowSymlinks);
        Assert.True(options.FollowFolderSymlinks);
        Assert.Equal(1, options.UnusualSizeStabilityFactor);
        Assert.False(options.AutoRefetchChanged);
        Assert.Empty(WatcherController.Validate(options));

        // 既定値は、高速な一覧取得・大きさがそろう想定。
        var defaults = SettingsRules.BuildOptions(new AppSettings(), SettingsRules.BuildConnection(new AppSettings(), string.Empty, string.Empty, null));
        Assert.Equal(16, defaults.ListPipelineDepth);
        Assert.Equal(5, defaults.UnusualSizeStabilityFactor);
        Assert.True(defaults.FollowSymlinks);
        Assert.False(defaults.FollowFolderSymlinks); // フォルダへのリンクの中は、既定では取得しない (2026-12-03 作者の決定)
        Assert.True(defaults.AutoRefetchChanged);
        Assert.True(defaults.PredictNamesWhenListingSlow);
        Assert.True(defaults.NameOnlyListingWhenSlow);
    }

    [Fact]
    public void 一覧が遅いときの2つの設定を_保存して読み戻し_前回の_Run_の記録にも引き継ぐ()
    {
        var store = new SettingsStore(SettingsFile);
        var settings = new AppSettings { Host = "h", UserName = "u", RemotePath = "/r", LocalDirectory = @"D:\Data", PredictNamesWhenListingSlow = false, NameOnlyListingWhenSlow = false };
        Assert.True(store.Commit(settings).Ok);
        var text = File.ReadAllText(SettingsFile);
        Assert.Contains("\"PredictNamesWhenListingSlow\": false", text);
        Assert.Contains("\"NameOnlyListingWhenSlow\": false", text);

        var loaded = new SettingsStore(SettingsFile);
        loaded.Load();
        Assert.False(loaded.Current.PredictNamesWhenListingSlow);
        Assert.False(loaded.Current.NameOnlyListingWhenSlow);

        // 前回の Run の再開でも、同じ値で始める (別の Run とはみなさない: 取得の結果は変えない)。
        var target = RunTarget.FromSettings(loaded.Current);
        var resumed = target.ApplyTo(new AppSettings());
        Assert.False(resumed.PredictNamesWhenListingSlow);
        Assert.False(resumed.NameOnlyListingWhenSlow);
        Assert.True(target.SameRunAs(RunTarget.FromSettings(new AppSettings { Host = "h", UserName = "u", RemotePath = "/r", LocalDirectory = @"D:\Data" })));
    }

    [Fact]
    public void 未保存の変更の判定は_暗号化し直しただけでは変わったとみなさない()
    {
        var a = new AppSettings { Host = "h", UserName = "u", SavePassword = true };
        a.SetPassword("pw");
        var b = a.Clone();
        b.SetPassword("pw"); // 同じパスワードでも、暗号文は毎回変わる
        Assert.NotEqual(a.ProtectedPassword, b.ProtectedPassword);
        Assert.True(SettingsRules.SameContent(a, b));

        b.TrustFingerprint("SHA256:x");
        Assert.False(SettingsRules.SameContent(a, b));
    }

    [Fact]
    public void 新しい設定の監視間隔は_5_秒で_保存してある値は変えない()
    {
        // 既定は 5 秒 (2026-11-26 の作者の決定)。
        Assert.Equal(5, new AppSettings().ScanIntervalSeconds);
        Assert.Equal(TimeSpan.FromSeconds(5), SettingsRules.BuildOptions(new AppSettings(), SettingsRules.BuildConnection(new AppSettings(), string.Empty, string.Empty, null)).ScanInterval);

        // 既に保存してある設定の値 (前の既定の 10 秒を含む) は、そのまま使う。
        Assert.Equal(10, AppSettings.Parse("{ \"ScanIntervalSeconds\": 10 }").ScanIntervalSeconds);
        Assert.Equal(30, AppSettings.Parse("{ \"ScanIntervalSeconds\": 30 }").ScanIntervalSeconds);
        var saved = new AppSettings { ScanIntervalSeconds = 10 };
        Assert.Equal(10, saved.Clone().ScanIntervalSeconds);
    }

    [Fact]
    public void 新しい設定の転送の順序は_古いものからで_保存してある値は変えない()
    {
        // 既定は古いものから (2026-11-26 の作者の決定。実験の順に届くように)。
        Assert.Equal(TransferOrder.OldestFirst, new AppSettings().TransferOrder);
        Assert.Equal(TransferOrder.OldestFirst, AppSettings.Parse("{ }").TransferOrder);
        Assert.Equal(TransferOrder.OldestFirst, SettingsRules.BuildOptions(new AppSettings(), SettingsRules.BuildConnection(new AppSettings(), string.Empty, string.Empty, null)).TransferOrder);

        // 既に保存してある設定の値 (前の既定の「新しいものを優先」を含む) は、そのまま使う。
        Assert.Equal(TransferOrder.NewestFirst, AppSettings.Parse("{ \"TransferOrder\": \"NewestFirst\" }").TransferOrder);
    }

    [Fact]
    public void 監視を始めるのに足りない項目を_欄ごとに挙げる()
    {
        var missing = SettingsForm.MissingForStart(new AppSettings { Host = string.Empty });
        Assert.Equal(
            [SettingsField.Host, SettingsField.UserName, SettingsField.RemotePath, SettingsField.LocalDirectory],
            missing.Select(p => p.Field));
        Assert.All(missing, p => Assert.False(string.IsNullOrWhiteSpace(p.Message)));
        Assert.Empty(SettingsForm.MissingForStart(new AppSettings { Host = "h", UserName = "u", RemotePath = "/d", LocalDirectory = @"D:\Data" }));
    }
}
