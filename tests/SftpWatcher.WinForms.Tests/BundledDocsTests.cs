using System.Text;
using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>exe に内蔵した説明書 (PDF) と、第三者のソフトウェアの告知 (配るのは exe 1 つ)。</summary>
public sealed class BundledDocsTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private static readonly BuildInfo Build = new("SftpWatcher", "0.1.0", "1a2b3c4d5e6f", false, null);

    /// <summary>リポジトリの最上位 (SftpWatcher.slnx のあるフォルダ)。</summary>
    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SftpWatcher.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("リポジトリの場所が分かりません。");
    }

    [Fact]
    public void 説明書と告知は_リポジトリの最新のものが_exe_に入っている()
    {
        var root = RepositoryRoot();
        Assert.Equal(File.ReadAllBytes(Path.Combine(root, "docs", "manual", "SftpWatcher-manual.pdf")), BundledDocs.Read(BundledDocs.ManualResource));
        Assert.Equal(File.ReadAllBytes(Path.Combine(root, "THIRD-PARTY-NOTICES.md")), BundledDocs.Read(BundledDocs.NoticesResource));
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(BundledDocs.Read(BundledDocs.ManualResource)!, 0, 4));
    }

    [Fact]
    public void 説明書の困ったときの表は_小窓の状態の一覧と同じ文を載せている()
    {
        // 小窓の文 (StatusHelp) を変えたのに、説明書の表を直し忘れる、を防ぐ (表は HTML に手で写している)。
        var html = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "manual", "SftpWatcher-manual.html"));
        static string Sentence(string text) => text.EndsWith('。') ? text : text + "。";
        static string Buttons(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\[([^\]]+)\]", "<span class=\"btn\">$1</span>");
        // HTML では、知らせと知らせの間の空白 2 つ (StatusHelp.Gap) は詰める。起きたこととすることを一文にまとめたもの (「どうすればよいか」が空) は、2 つの欄をまたぐ。
        static string Html(string text) => Buttons(text.Replace(StatusHelp.Gap, string.Empty, StringComparison.Ordinal));
        var missing = StatusHelp.All
            .Select(entry => entry.Action.Length == 0
                ? $"<tr><td>{entry.Shown.Replace('　', ' ')}</td><td colspan=\"2\">{Html(Sentence(entry.What))}</td></tr>"
                : $"<tr><td>{entry.Shown.Replace('　', ' ')}</td><td>{Html(Sentence(entry.What))}</td><td>{Html(entry.Action)}</td></tr>")
            .Where(row => !html.Contains(row, StringComparison.Ordinal))
            .ToList();
        Assert.True(missing.Count == 0, "説明書の 5 章に無い行:\n" + string.Join("\n", missing));
    }

    [Fact]
    public void 説明書は版ごとの名前で書き出し_同じ中身なら書き直さず_壊れていれば書き直す()
    {
        var directory = _dir.File("state");
        var (path, written) = BundledDocs.ExtractManual(directory, Build);
        Assert.True(written);
        Assert.True(Path.IsPathFullyQualified(path));
        Assert.Equal(Path.Combine(Path.GetFullPath(directory), "SftpWatcher-説明書-0.1.0-1a2b3c4.pdf"), path);
        Assert.Equal(BundledDocs.Read(BundledDocs.ManualResource), File.ReadAllBytes(path));

        // 同じ版・同じ中身: 書き直さない。
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, stamp);
        var again = BundledDocs.ExtractManual(directory, Build);
        Assert.Equal((path, false), again);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));

        // 壊れている (途中で切れた): 書き直す。
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Equal((path, true), BundledDocs.ExtractManual(directory, Build));
        Assert.Equal(BundledDocs.Read(BundledDocs.ManualResource), File.ReadAllBytes(path));

        // 壊れたものを PDF のアプリが開いたままで置き換えられない: 別の名前で書き出す。
        File.WriteAllBytes(path, [4, 5, 6]);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var (other, wrote) = BundledDocs.ExtractManual(directory, Build);
            Assert.True(wrote);
            Assert.NotEqual(path, other);
            Assert.Equal(BundledDocs.Read(BundledDocs.ManualResource), File.ReadAllBytes(other));

            // 別の名前の方も開いたまま、同じ秒にもう一度押した: さらに別の名前で書き出す (秒の粒度で重ならない)。
            using (new FileStream(other, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var (third, _) = BundledDocs.ExtractManual(directory, Build);
                Assert.NotEqual(other, third);
                Assert.NotEqual(path, third);
                Assert.Equal(BundledDocs.Read(BundledDocs.ManualResource), File.ReadAllBytes(third));
            }
        }

        // 一時のファイルは残さない。
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));

        // コミットの分からない版でも、名前に使えない文字を残さない。
        Assert.Equal("SftpWatcher-説明書-0.1.0.pdf", BundledDocs.ManualFileName(Build with { Commit = BuildInfo.UnknownCommit }));
        Assert.Equal("SftpWatcher-説明書-1_2.pdf", BundledDocs.ManualFileName(Build with { Version = "1/2", Commit = BuildInfo.UnknownCommit }));
    }

    [Fact]
    public void 説明書を開くボタンは_記録の置き場所に書き出して_関連付けられたアプリで開く() => Sta.Run(() =>
    {
        var remote = new FakeRemote();
        using var form = new MainForm(remote, new SettingsStore(_dir.File("settings.json")), new RunRecordStore(_dir.File("runtime.json")), _dir.File("logs"));
        var launched = new List<string>();
        form.LaunchFile = path =>
        {
            launched.Add(path);
            return null;
        };

        var opened = form.OpenManual();
        Assert.NotNull(opened);
        Assert.Equal([opened!], launched);
        Assert.Equal(Path.GetFullPath(_dir.Path), Path.GetDirectoryName(opened));
        Assert.True(File.Exists(opened));
        Assert.Equal("説明書を開く", form.Find<Button>("btnManual").Text);
        Assert.Equal("このソフトについて", form.Find<Button>("btnAbout").Text);
    });

    [Fact]
    public void このソフトについての画面に_版と_自身のライセンスと_告知の全文を読み取り専用で出す() => Sta.Run(() =>
    {
        using var about = new AboutDialog();
        Assert.Contains(AppDiagnostics.Build.Short, about.HeadingText);
        Assert.True(about.NoticesReadOnly);
        var notices = Encoding.UTF8.GetString(BundledDocs.Read(BundledDocs.NoticesResource)!).TrimStart('﻿');
        Assert.Equal(BundledDocs.PlainText(notices).ReplaceLineEndings("\r\n"), about.NoticesText);
        Assert.Contains("MIT", AboutDialog.OwnLicense);
        Assert.Contains(about.Controls.OfType<Label>(), label => label.Text == AboutDialog.OwnLicense);

        // 告知は Markdown の記号を外して出す (作者の指摘、2026-11-28)。中身 (名前・版・著作権者・URL・使用許諾の全文) は全部残す。
        var shown = about.NoticesText;
        foreach (var symbol in new[] { "|", "](", "```", "`", "# ", "**", "<!--", "-->", "---" })
        {
            Assert.DoesNotContain(symbol, shown, StringComparison.Ordinal);
        }

        Assert.StartsWith("第三者のソフトウェア\r\n", shown, StringComparison.Ordinal);
        Assert.Contains("・SSH.NET\r\n    バージョン: 2026.0.1\r\n    著作権者: Renci, Oleg Kapeljushnik, Gert Driesen and contributors\r\n    ライセンス: MIT\r\n    https://github.com/sshnet/SSH.NET\r\n", shown, StringComparison.Ordinal);
        Assert.Contains("・.NET ランタイム・Windows Forms (自己完結型の配布に同梱)\r\n", shown, StringComparison.Ordinal);
        Assert.Contains("(SftpWatcher.exe)", shown, StringComparison.Ordinal);
        Assert.Contains("Permission is hereby granted, free of charge, to any person obtaining a copy\r\n", shown, StringComparison.Ordinal);
        Assert.EndsWith("SOFTWARE.\r\n", shown, StringComparison.Ordinal);

        // 開発者向けの注記は、利用者の画面に出さない。
        Assert.Contains("dotnet list", notices, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet list", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("開発者", shown, StringComparison.Ordinal);
    });

    [Fact]
    public void 告知の_Markdown_を画面の文字にするとき_表とリンクと囲みと注記を整える()
    {
        var markdown = string.Join("\r\n",
            "# 見出し",
            "",
            "本文の [リンク](https://example.com/a) と `コード` と **太字**。",
            "",
            "| 名前 | 版 |",
            "| :--- | ---: |",
            "| [甲](https://example.com/k) (補足) | 1.0 |",
            "| 乙 | 2.0 |",
            "",
            "## 次の見出し",
            "",
            "```text",
            "| そのまま | [残す](x) |",
            "```",
            "",
            "<!-- 注記",
            "2 行目 -->",
            "",
            "");
        Assert.Equal(
            "見出し\n\n本文の リンク (https://example.com/a) と コード と 太字。\n\n"
            + "・甲 (補足)\n    版: 1.0\n    https://example.com/k\n・乙\n    版: 2.0\n\n"
            + "次の見出し\n\n| そのまま | [残す](x) |\n",
            BundledDocs.PlainText(markdown));
    }
}
