using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>
/// exe に内蔵した説明書 (PDF) と、第三者のソフトウェアの告知 (THIRD-PARTY-NOTICES.md)。配るのは exe 1 つ (作者の決定、2026-11-26)。
/// </summary>
/// <remarks>
/// 説明書は、開くときに <c>%LOCALAPPDATA%\SftpWatcher\</c> (試験では、記録の置き場所) へ版ごとの名前で書き出して、既定のアプリで開く。
/// 同じ版のものが既にあって中身が同じなら書き直さない。中身が違えば (壊れた・途中で切れた)、書き直す。
/// </remarks>
internal static class BundledDocs
{
    /// <summary>説明書 (PDF) の埋め込みの名前 (SftpWatcher.WinForms.csproj の LogicalName)。</summary>
    public const string ManualResource = "SftpWatcher.Manual.pdf";

    /// <summary>第三者のソフトウェアの告知の埋め込みの名前。</summary>
    public const string NoticesResource = "SftpWatcher.ThirdPartyNotices.md";

    /// <summary>埋め込んだものの中身 (無ければ null)。</summary>
    public static byte[]? Read(string resource)
    {
        using var stream = typeof(BundledDocs).Assembly.GetManifestResourceStream(resource);
        if (stream is null)
        {
            return null;
        }

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>第三者のソフトウェアの告知の全文。</summary>
    public static string Notices() =>
        Read(NoticesResource) is { } bytes ? Encoding.UTF8.GetString(bytes).TrimStart('﻿') : "(告知の文が、この exe に入っていません。配った人に知らせてください。)";

    /// <summary>
    /// 告知の Markdown を、画面に出す読みやすい文字にする ([このソフトについて] の欄は Markdown を描かないので、記号を外す)。
    /// 見出しの <c>#</c> を外す。表は 1 行を 1 件の箇条書きにし、2 列目からは「列の名前: 値」の行にする。リンクは文に戻して URL を添える。
    /// <c>```</c> の囲みは中身だけ残す。<c>`</c> と <c>**</c> を外す。<c>&lt;!-- --&gt;</c> の注記 (開発者向け) は出さない。
    /// </summary>
    internal static string PlainText(string markdown)
    {
        var text = Regex.Replace(markdown.ReplaceLineEndings("\n"), "<!--.*?-->", string.Empty, RegexOptions.Singleline);
        var lines = new List<string>();
        string[]? header = null;
        var inCode = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                continue;
            }

            if (inCode)
            {
                lines.Add(line);
                continue;
            }

            if (line.StartsWith('|'))
            {
                var cells = line.Trim().Trim('|').Split('|').Select(cell => cell.Trim()).ToArray();
                if (cells.All(cell => Regex.IsMatch(cell, "^:?-{3,}:?$")))
                {
                    continue;   // 表の見出しと中身の区切り
                }

                if (header is null)
                {
                    header = cells.Select(cell => Inline(cell, null)).ToArray();
                    continue;
                }

                var urls = new List<string>();
                var values = cells.Select(cell => Inline(cell, urls)).ToArray();
                lines.Add("・" + values[0]);
                for (var i = 1; i < values.Length; i++)
                {
                    lines.Add(i < header.Length && header[i].Length > 0 ? $"    {header[i]}: {values[i]}" : "    " + values[i]);
                }

                lines.AddRange(urls.Select(url => "    " + url));
                continue;
            }

            header = null;
            lines.Add(Inline(Regex.Replace(line, @"^#{1,6}\s+", string.Empty), null));
        }

        // 注記を外した跡の空行は、続けて 2 行以上にしない。
        return Regex.Replace(string.Join("\n", lines), @"\n{3,}", "\n\n").Trim('\n') + "\n";
    }

    /// <summary>行の中の記号を外す。リンクは、<paramref name="urls"/> があれば文だけにして URL をそこへ集め、無ければ「文 (URL)」にする。</summary>
    private static string Inline(string text, List<string>? urls)
    {
        text = Regex.Replace(text, @"\[([^\]]+)\]\(([^)\s]+)\)", match =>
        {
            if (urls is null)
            {
                return $"{match.Groups[1].Value} ({match.Groups[2].Value})";
            }

            urls.Add(match.Groups[2].Value);
            return match.Groups[1].Value;
        });
        return text.Replace("**", string.Empty, StringComparison.Ordinal).Replace("`", string.Empty, StringComparison.Ordinal);
    }

    /// <summary>説明書を書き出すときの名前 (版とコミットごと。例: <c>SftpWatcher-説明書-0.1.0-1a2b3c4.pdf</c>)。</summary>
    public static string ManualFileName(BuildInfo build)
    {
        var commit = build.Commit == BuildInfo.UnknownCommit ? string.Empty : "-" + build.Commit[..Math.Min(7, build.Commit.Length)];
        var name = $"SftpWatcher-説明書-{build.Version}{commit}.pdf";
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        return name;
    }

    /// <summary>
    /// 説明書を、指定のフォルダ (絶対パスにして使う) へ書き出す。同じ中身のものが既にあれば、書かずにその場所を返す。
    /// </summary>
    /// <returns>書き出した (または、既にあった) ファイルの絶対パスと、今回書いたか。</returns>
    /// <exception cref="InvalidOperationException">説明書が exe に入っていない。</exception>
    /// <exception cref="IOException">書き出せなかった。</exception>
    /// <exception cref="UnauthorizedAccessException">書き出せなかった。</exception>
    public static (string Path, bool Written) ExtractManual(string directory, BuildInfo build)
    {
        var bytes = Read(ManualResource) ?? throw new InvalidOperationException("説明書が、この exe に入っていません。");
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ManualFileName(build));
        if (SameContent(path, bytes))
        {
            return (path, false);
        }

        // 一時の名前で書いてから置き換える (途中で止まっても、壊れたファイルを開かせない)。書いている途中で失敗したとき
        // (容量切れなど) も、書きかけの一時ファイルを残さない (書き込みも try の中)。
        var temp = Path.Combine(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temp, bytes);
            try
            {
                File.Move(temp, path, overwrite: true);
                return (path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 前の (中身の違う) ものを、PDF のアプリが開いたままで置き換えられない。別の名前で書き出す
                // (同じ秒に何度押しても、開いたままのものと重ならないよう、名前は毎回別にする)。
                var other = AlternateName(path);
                File.Move(temp, other, overwrite: false);
                return (other, true);
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>置き換えられないときの別の名前 (時刻と、毎回違う短い印。例: <c>…-20261126-201530-1a2b3c4d.pdf</c>)。</summary>
    internal static string AlternateName(string path) =>
        Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}.pdf");

    private static bool SameContent(string path, byte[] bytes)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == bytes.Length && SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(SHA256.HashData(bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>ファイルを、Windows で関連付けられたアプリで開く。開けなければ、その理由を返す。</summary>
    public static Exception? Launch(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException or PlatformNotSupportedException)
        {
            return ex;
        }
    }

    /// <summary>
    /// 説明書を書き出して開く ([説明書を開く] のボタン)。開けなかったら、書き出した場所を示し、好きな場所へ保存できるようにする。
    /// </summary>
    /// <param name="owner">確認の画面の持ち主。</param>
    /// <param name="directory">書き出すフォルダ (ふつうは <c>%LOCALAPPDATA%\SftpWatcher</c>)。</param>
    /// <param name="log">ログ。</param>
    /// <param name="launch">開き方 (試験で差し替える)。</param>
    /// <returns>書き出した説明書の場所 (書き出せなかったら null)。</returns>
    public static string? OpenManual(IWin32Window owner, string directory, IWatcherLog log, Func<string, Exception?>? launch = null)
    {
        string path;
        try
        {
            path = ExtractManual(directory, AppDiagnostics.Build).Path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log.Warn($"説明書を書き出せませんでした ({directory}): {ex.Message}");
            var saveAs = new TaskDialogButton("保存先を選んで保存...");
            var close = new TaskDialogButton("閉じる");
            var choice = UiLog.Ask(owner, new TaskDialogPage
            {
                Caption = "SftpWatcher",
                Heading = "説明書を開けませんでした",
                Text = $"説明書を、この PC に書き出せませんでした。\r\n\r\n{ex.Message}\r\n\r\n[保存先を選んで保存...] を押すと、好きな場所 (デスクトップなど) に保存できます。",
                Icon = TaskDialogIcon.Warning,
                Buttons = { saveAs, close },
                DefaultButton = saveAs,
                AllowCancel = true,
            }, log, "説明書を書き出せなかったとき");
            if (choice == saveAs)
            {
                SaveManualAs(owner, null, log);
            }

            return null;
        }

        log.Info($"利用者の操作: [説明書を開く] ({path})");
        if ((launch ?? Launch)(path) is not { } failure)
        {
            return path;
        }

        log.Warn($"説明書を開けませんでした ({path}): {failure.Message}");
        var save = new TaskDialogButton("保存先を選んで保存...");
        var folder = new TaskDialogButton("書き出した場所を開く");
        var cancel = new TaskDialogButton("閉じる");
        var picked = UiLog.Ask(owner, new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = "説明書 (PDF) を開けませんでした",
            Text = "PDF を開くアプリが、この PC に無いのかもしれません。説明書は、次の場所に書き出してあります。\r\n\r\n"
                   + $"{path}\r\n\r\nエッジ (Microsoft Edge) などのブラウザーに、このファイルをドラッグしても読めます。",
            Icon = TaskDialogIcon.Warning,
            Buttons = { save, folder, cancel },
            DefaultButton = folder,
            AllowCancel = true,
        }, log, "説明書を開けなかったとき");
        if (picked == save)
        {
            SaveManualAs(owner, path, log);
        }
        else if (picked == folder)
        {
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", ArgumentList = { "/select,", path }, UseShellExecute = false })?.Dispose();
        }

        return path;
    }

    private static void SaveManualAs(IWin32Window owner, string? extracted, IWatcherLog log)
    {
        using var dialog = new SaveFileDialog
        {
            Title = "説明書 (PDF) を保存する場所を選んでください",
            FileName = ManualFileName(AppDiagnostics.Build),
            Filter = "PDF (*.pdf)|*.pdf",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        if (dialog.ShowDialog(owner) != DialogResult.OK)
        {
            return;
        }

        var target = Path.GetFullPath(dialog.FileName);
        try
        {
            if (extracted is not null)
            {
                File.Copy(extracted, target, overwrite: true);
            }
            else
            {
                File.WriteAllBytes(target, Read(ManualResource) ?? throw new InvalidOperationException("説明書が、この exe に入っていません。"));
            }

            log.Info($"説明書を保存しました: {target}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log.Warn($"説明書を保存できませんでした ({target}): {ex.Message}");
            MessageBox.Show(owner, $"保存できませんでした。\r\n\r\n{ex.Message}", "SftpWatcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}

/// <summary>[このソフトについて] の画面: 版、このアプリ自身のライセンス、第三者のソフトウェアの告知の全文 (読み取り専用で、コピーできる)。</summary>
internal sealed class AboutDialog : Form
{
    /// <summary>このアプリ自身のライセンスの表記 (作者がまだ決めていない)。</summary>
    internal const string OwnLicense = "このアプリ自身のライセンス: 未定 (作者がまだ決めていません)";

    private readonly TextBox _notices = new();

    public AboutDialog(Action? openManual = null)
    {
        Text = "このソフトについて — SftpWatcher";
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(640, 460);
        MinimumSize = new Size(420, 300);

        HeadingText = $"SftpWatcher  版 {AppDiagnostics.Build.Short}";
        var heading = new Label { AutoSize = true, Location = new Point(12, 12), Text = HeadingText, UseMnemonic = false };
        heading.Font = new Font(Font, FontStyle.Bold);
        var license = new Label { AutoSize = true, Location = new Point(12, 36), Text = OwnLicense, UseMnemonic = false };
        var caption = new Label
        {
            AutoSize = true,
            Location = new Point(12, 62),
            ForeColor = SystemColors.GrayText,
            Text = "このアプリが使っている、ほかの人が作ったソフトウェアと、その使用許諾の全文 (選択してコピーできます):",
            UseMnemonic = false,
        };

        NoticesText = BundledDocs.PlainText(BundledDocs.Notices()).ReplaceLineEndings("\r\n");
        _notices.Multiline = true;
        _notices.ReadOnly = true;
        // 右端で折り返す (長い名前を横に送らなくても読めるように。使用許諾の全文は元から行を区切ってある)。
        _notices.ScrollBars = ScrollBars.Vertical;
        _notices.WordWrap = true;
        _notices.BackColor = SystemColors.Window;
        _notices.Font = new Font("Consolas", 9F);
        _notices.Location = new Point(12, 84);
        _notices.Size = new Size(616, 326);
        _notices.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _notices.Text = NoticesText;
        _notices.TabStop = true;

        var close = new Button { Text = "閉じる", Size = new Size(96, 28), Location = new Point(532, 422), Anchor = AnchorStyles.Bottom | AnchorStyles.Right, DialogResult = DialogResult.Cancel };
        Controls.AddRange([heading, license, caption, _notices, close]);
        if (openManual is not null)
        {
            var manual = new Button { Text = "説明書を開く", Size = new Size(110, 28), Location = new Point(12, 422), Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
            manual.Click += (_, _) => openManual();
            Controls.Add(manual);
        }

        CancelButton = close;
        AcceptButton = close;
    }

    /// <summary>見出し (版) の文 (試験用)。</summary>
    internal string HeadingText { get; }

    /// <summary>告知の欄に出している全文 (試験用)。</summary>
    internal string NoticesText { get; }

    /// <summary>告知の欄が、読み取り専用か (試験用)。</summary>
    internal bool NoticesReadOnly => _notices.ReadOnly;

    /// <summary>開発用の撮影のときは、開いてもフォーカスを取らない。</summary>
    protected override bool ShowWithoutActivation => Screenshot.Active;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _notices.Select(0, 0);
    }
}
